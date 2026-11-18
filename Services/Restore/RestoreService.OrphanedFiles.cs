/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 *
 * Copyright (C) 2025-2026 Tobias Modig
 *
 * This file is part of BareProx.
 *
 * BareProx is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * BareProx is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with BareProx. If not, see <https://www.gnu.org/licenses/>.
 */

using System.Text.Json;
using System.Text.RegularExpressions;
using BareProx.Models;
using Microsoft.Extensions.Configuration;
using Renci.SshNet;

namespace BareProx.Services.Restore;

public partial class RestoreService
{
    private static string OrphanRestoreDirectoryCheck(string root, string destination)
    {
        var q = QuoteRestoreArg(destination);
        return $"test -d {q} && test ! -L {q} && " +
            $"test \"$(realpath -e -- {q})\" = {q} && " +
            $"test \"$(findmnt -n -o TARGET -T {q})\" = {QuoteRestoreArg(root)} || " +
            "{ echo 'Existing VM image directory is not a real directory on the verified datastore.' >&2; exit 1; }";
    }

    private static async Task<bool> HasOrphanRestoreDirectoryAsync(SshClient ssh, string root,
        string destination, CancellationToken ct)
    {
        var q = QuoteRestoreArg(destination);
        var result = await RunRestoreCommandAsync(ssh,
            $"if [ -e {q} ] || [ -L {q} ]; then {OrphanRestoreDirectoryCheck(root, destination)}; " +
            "echo present; else echo absent; fi", ct);
        return result switch
        {
            "present" => true,
            "absent" => false,
            _ => throw new InvalidDataException("Could not verify the destination image directory.")
        };
    }

    // The scanner is executed on the owner of each VM/CT, not just the
    // selected restore node: local disks and node-specific storage aliases
    // must be interpreted on their actual node.
    private static async Task<string> RequireOrphanRestoreUnusedAsync(IServiceProvider services,
        ProxmoxCluster cluster, ProxmoxHost targetHost, SshClient targetSsh, string root,
        string destination, int vmid, CancellationToken ct)
    {
        if (!await HasOrphanRestoreDirectoryAsync(targetSsh, root, destination, ct))
            throw new InvalidOperationException("The existing image directory changed during restore verification.");
        var mount = await RunRestoreCommandAsync(targetSsh,
            $"findmnt -rn -o SOURCE --mountpoint {QuoteRestoreArg(root)}", ct);
        var export = Regex.Match(mount, @"^.+:(/.*)$");
        if (!export.Success)
            throw new InvalidOperationException("Could not verify the NFS export for the existing image directory.");
        var exportDir = export.Groups[1].Value.TrimEnd('/') + $"/images/{vmid}";
        var scanMinutes = services.GetRequiredService<IConfiguration>()
            .GetValue("Restore:OrphanOwnershipScanTimeoutMinutes", 15);
        if (scanMinutes is < 1 or > 1440)
            throw new InvalidOperationException("Restore:OrphanOwnershipScanTimeoutMinutes must be between 1 and 1440.");
        var scanSeconds = scanMinutes * 60;
        var commandTimeout = TimeSpan.FromSeconds(scanSeconds + 30);
        using var inventory = JsonDocument.Parse(await RunRestoreCommandAsync(targetSsh,
            OrphanRestoreScanCommand("inventory", targetHost.Hostname!, vmid, destination, exportDir, ""), ct));
        var fingerprint = inventory.RootElement.GetProperty("fingerprint").GetString()
            ?? throw new InvalidDataException("Missing cluster configuration fingerprint.");
        var owners = inventory.RootElement.GetProperty("nodes").EnumerateArray()
            .Select(x => x.GetString() ?? "").Distinct(StringComparer.Ordinal).ToArray();

        foreach (var owner in owners)
        {
            ct.ThrowIfCancellationRequested();
            var node = cluster.Hosts.SingleOrDefault(h =>
                string.Equals(h.Hostname, owner, StringComparison.Ordinal));
            if (node == null || string.IsNullOrWhiteSpace(node.HostAddress))
                throw new InvalidOperationException($"Cannot verify disk ownership: Proxmox node '{owner}' is not configured.");
            var command = OrphanRestoreScanCommand("scan", owner, vmid, destination, exportDir, fingerprint, scanSeconds);
            try
            {
                if (string.Equals(owner, targetHost.Hostname, StringComparison.Ordinal))
                    await RunRestoreCommandAsync(targetSsh, command, ct, commandTimeout: commandTimeout);
                else
                {
                    using var ssh = new SshClient(node.HostAddress, cluster.Username.Split('@')[0],
                        services.GetRequiredService<IEncryptionService>().Decrypt(cluster.PasswordHash));
                    await ssh.ConnectAsync(ct);
                    await RunRestoreCommandAsync(ssh, command, ct, commandTimeout: commandTimeout);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException($"Cannot overwrite existing disks for VM {vmid}: ownership verification on '{owner}' failed. {ex.Message}", ex);
            }
        }

        await RunRestoreCommandAsync(targetSsh,
            OrphanRestoreScanCommand("verify", targetHost.Hostname!, vmid, destination, exportDir, fingerprint), ct);
        return fingerprint;
    }

    private static string OrphanRestoreScanCommand(string mode, string node, int vmid,
        string destination, string exportDir, string fingerprint, int timeoutSeconds = 150,
        string reservationBytes = "")
    {
        var duration = timeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // The longer per-node scan has its own SSH budget. Inventory and
        // fingerprint-only checks remain within the ordinary command budget.
        return $"timeout -k 10 {duration} python3 -c " + QuoteRestoreArg(OrphanRestoreScanner) + " " +
            string.Join(' ', new[] { mode, node, vmid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                destination, exportDir, fingerprint, reservationBytes }.Select(QuoteRestoreArg)) +
            " || { rc=$?; if [ \"$rc\" = 124 ] || [ \"$rc\" = 137 ]; then echo " +
            QuoteRestoreArg($"Disk ownership verification ({mode}) on '{node}' timed out after {duration} seconds; retry the restore when storage is responsive.") +
            " >&2; fi; exit \"$rc\"; }";
    }

    // Read-only ownership scan. No configuration, disk or storage is mutated.
    // Unknown disk references, unreadable configurations/images, and config
    // changes fail closed. All paths are passed as subprocess arguments.
    private const string OrphanRestoreScanner = """
        import os, sys, re, json, hashlib, stat, subprocess, base64

        mode, node, vmid, destination, export_dir, expected, reservation = sys.argv[1:]
        vmid = int(vmid)
        config_pattern = re.compile(r'/etc/pve/nodes/([^/]+)/(qemu-server|lxc)/([0-9]+)\.conf$')
        disk_pattern = re.compile(r'^(?:(?:ide|sata|scsi|virtio|efidisk|tpmstate|unused)\d+|vmstate)$', re.I)
        mount_pattern = re.compile(r'^(?:rootfs|mp\d+|unused\d+)$', re.I)
        vm_dir_pattern = re.compile(r'(?:^|/)images/' + str(vmid) + r'(?:/|$)')
        vol_pattern = re.compile(r':' + str(vmid) + r'/')

        def run(*args):
            # subprocess.run/check_output waits for the killed child on
            # timeout. An NFS task in uninterruptible kernel sleep may not
            # exit promptly even after SIGKILL. Do not wait for it here.
            process = subprocess.Popen(args, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            try:
                output, error = process.communicate(timeout=30)
            except subprocess.TimeoutExpired:
                try:
                    process.kill()
                except ProcessLookupError:
                    pass
                process.stdout.close()
                process.stderr.close()
                process.poll()
                raise RuntimeError('Storage/ownership command timed out after 30 seconds: ' +
                                   args[0] + ' ' + args[-1] + '; retry the restore when storage is responsive.')
            if process.returncode:
                raise subprocess.CalledProcessError(process.returncode, args, output=output, stderr=error)
            return output.strip()

        def inventory(allow_reserved=False):
            run('mountpoint', '-q', '/etc/pve')
            run('perl', '-MPVE::Cluster', '-e', 'PVE::Cluster::check_cfs_quorum();')
            # Explicit enumeration rather than glob: glob can silently ignore
            # permission errors or an unavailable directory.
            paths = []
            for owner in os.listdir('/etc/pve/nodes'):
                for kind in ('qemu-server', 'lxc'):
                    directory = os.path.join('/etc/pve/nodes', owner, kind)
                    for name in os.listdir(directory):
                        if name.endswith('.conf'):
                            paths.append(os.path.join(directory, name))
            paths.sort()
            digest = hashlib.sha256()
            configs = []
            reserved = False
            for path in ['/etc/pve/storage.cfg'] + paths:
                with open(path, 'rb') as f:
                    data = f.read()
                if path != '/etc/pve/storage.cfg':
                    match = config_pattern.fullmatch(path)
                    if not match or not data:
                        raise RuntimeError('Unverifiable guest configuration: ' + path)
                    owner, kind, ident = match.group(1), match.group(2), int(match.group(3))
                    content = data.decode('utf-8')
                    if allow_reserved and (owner, kind, ident) == (node, 'qemu-server', vmid):
                        if not reservation or data != base64.b64decode(reservation, validate=True):
                            raise RuntimeError('The reserved target VMID has unexpected configuration')
                        reserved = True
                        continue
                    configs.append((owner, kind, ident, content))
                digest.update(path.encode('utf-8') + b'\0' + data + b'\0')
            if allow_reserved and not reserved:
                raise RuntimeError('The target VMID reservation is missing')
            # Compare the cluster inventory against pmxcfs, including guests
            # on other nodes. An incomplete view is never proof of absence.
            entries = json.loads(run('pvesh', 'get', '/cluster/resources', '--type', 'vm', '--output-format', 'json'))
            if not isinstance(entries, list):
                raise RuntimeError('Incomplete cluster guest inventory')
            configured = {(c[0], 'qemu' if c[1] == 'qemu-server' else 'lxc', c[2]) for c in configs}
            listed_rows = [(e['node'], e['type'], int(e['vmid'])) for e in entries]
            if len(set(listed_rows)) != len(listed_rows):
                raise RuntimeError('Duplicate cluster guest inventory entry')
            listed = set(listed_rows)
            if allow_reserved:
                listed.discard((node, 'qemu', vmid))
            if len(configured) != len(configs) or configured != listed:
                raise RuntimeError('Cluster guest inventory and configuration files differ; retry restore')
            return digest.hexdigest(), configs

        def overlaps(path, directory, is_dir=False):
            path = os.path.normpath(path)
            directory = os.path.normpath(directory)
            return path == directory or path.startswith(directory + '/') or (
                is_dir and (path == '/' or directory.startswith(path + '/')))

        def check_path(path, base, guest):
            if not path or path == 'none':
                return None
            if not os.path.isabs(path):
                if ':' in path:
                    raise RuntimeError(guest + ': unsupported image reference ' + path)
                path = os.path.join(base, path)
            path = os.path.normpath(path)
            if overlaps(path, destination) or vm_dir_pattern.search(path):
                raise RuntimeError(guest + ' references the existing VM image directory: ' + path)
            # Both stat and realpath may block on a remote filesystem. Keep
            # all guest-storage filesystem queries in bounded subprocesses.
            try:
                file_mode = int(run('stat', '-L', '-c', '%f', '--', path), 16)
                canonical = run('realpath', '-e', '--', path)
            except (subprocess.CalledProcessError, RuntimeError, ValueError) as error:
                detail = error.stderr.strip() if isinstance(error, subprocess.CalledProcessError) and error.stderr else str(error)
                raise RuntimeError(guest + ': cannot inspect disk ' + path + ': ' + detail) from error
            is_dir = stat.S_ISDIR(file_mode)
            if overlaps(canonical, destination, is_dir) or vm_dir_pattern.search(canonical):
                raise RuntimeError(guest + ' references the existing VM image directory: ' + canonical)
            if stat.S_ISBLK(file_mode):
                return None
            if not (stat.S_ISREG(file_mode) or is_dir):
                raise RuntimeError(guest + ': unsupported disk object ' + canonical)
            mounts = json.loads(run('findmnt', '-J', '-o', 'TARGET,SOURCE,FSTYPE', '-T', canonical))['filesystems']
            if len(mounts) != 1:
                raise RuntimeError(guest + ': cannot verify storage mount for ' + canonical)
            mount = mounts[0]
            if mount['fstype'] in ('nfs', 'nfs4'):
                match = re.fullmatch(r'.+:(/.*)', mount['source'])
                if not match:
                    raise RuntimeError(guest + ': unknown NFS source for ' + canonical)
                rel = os.path.relpath(canonical, mount['target'])
                if rel == '..' or rel.startswith('../'):
                    raise RuntimeError(guest + ': invalid NFS relative path')
                exported = os.path.normpath(os.path.join(match.group(1), rel))
                # Compare export paths even across different LIFs or storage IDs.
                if overlaps(exported, export_dir, is_dir):
                    raise RuntimeError(guest + ' references the existing VM image directory through NFS: ' + path)
            return None if is_dir else canonical

        def inspect_image(path, guest):
            images = json.loads(run('qemu-img', 'info', '-U', '--backing-chain', '--output=json', '--', path))
            if not isinstance(images, list) or not images:
                raise RuntimeError(guest + ': incomplete backing chain for ' + path)

            def walk(obj, base):
                if isinstance(obj, dict):
                    for key, value in obj.items():
                        if key in ('filename', 'backing-filename', 'full-backing-filename', 'data-file', 'full-data-file') and isinstance(value, str):
                            check_path(value, base, guest)
                        elif isinstance(value, (dict, list)):
                            walk(value, base)
                elif isinstance(obj, list):
                    for value in obj:
                        walk(value, base)

            base = os.path.dirname(path)
            for image in images:
                if image.get('format') not in ('raw', 'qcow2', 'vmdk'):
                    raise RuntimeError(guest + ': cannot certify image format ' + str(image.get('format')))
                name = image.get('filename')
                if not isinstance(name, str) or not name:
                    raise RuntimeError(guest + ': backing-chain filename missing')
                full = check_path(name, base, guest)
                if not full:
                    raise RuntimeError(guest + ': backing chain is not a regular image file')
                base = os.path.dirname(full)
                walk(image, base)

        def read_storage_config():
            definitions = {}
            current = None
            with open('/etc/pve/storage.cfg', encoding='utf-8') as f:
                for line in f:
                    if not line.strip() or line.lstrip().startswith('#'):
                        continue
                    header = re.fullmatch(r'([A-Za-z0-9_-]+):[ \t]+([A-Za-z0-9_.-]+)[ \t]*', line.rstrip('\r\n'))
                    if header:
                        kind, storage = header.groups()
                        current = {'type': kind}
                        definitions[storage] = current
                    elif current is not None and line[0].isspace():
                        fields = line.strip().split(None, 1)
                        if len(fields) == 2:
                            current[fields[0]] = fields[1]
            return definitions

        def resolve_volume_path(volume, definitions):
            storage, name = volume.split(':', 1)
            definition = definitions.get(storage, {})
            kind = definition.get('type')
            root = definition.get('path')
            # Only standard image volume IDs with an explicit absolute
            # storage path are resolved locally. Custom content directories,
            # restricted/disabled storage and other volume types fall back
            # to Proxmox's own resolver, not a guessed path.
            image = re.fullmatch(r'([0-9]+)/([A-Za-z0-9_][A-Za-z0-9_.-]*)', name)
            if (kind in ('dir', 'nfs', 'cifs', 'glusterfs') and root and os.path.isabs(root)
                    and image and 'content-dirs' not in definition
                    and definition.get('disable', '0') == '0'
                    and ('nodes' not in definition or node in definition['nodes'].split(','))):
                return os.path.join(root, 'images', image.group(1), image.group(2))
            return run('pvesm', 'path', volume)

        def scan(configs):
            seen = set()
            definitions = read_storage_config()
            block_types = {'lvm', 'lvmthin', 'zfspool', 'rbd', 'iscsi', 'iscsidirect'}
            for owner, kind, ident, config in configs:
                if owner != node:
                    continue
                guest = ('VM ' if kind == 'qemu-server' else 'CT ') + str(ident) + ' on ' + owner
                if ident == vmid:
                    raise RuntimeError(guest + ': destination VMID is occupied')
                for line in config.splitlines():
                    line = line.strip()
                    if not line or line.startswith(('#', '[')):
                        continue
                    key, sep, value = line.partition(':')
                    if not sep:
                        raise RuntimeError(guest + ': malformed configuration')
                    key, value = key.strip(), value.strip()
                    if vol_pattern.search(value) or vm_dir_pattern.search(value) or destination in value:
                        raise RuntimeError(guest + ' references the existing VM image directory (' + key + ')')
                    if key == 'lock':
                        raise RuntimeError(guest + ': lock type "' + value +
                                           '" blocks disk ownership verification; retry the restore after the guest operation finishes.')
                    if key == 'args' or key.startswith(('lxc.mount.', 'lxc.rootfs.')):
                        raise RuntimeError(guest + ': custom or in-progress configuration prevents safe disk ownership verification (' + key + ')')
                    if not (disk_pattern.fullmatch(key) if kind == 'qemu-server' else mount_pattern.fullmatch(key)):
                        continue
                    parts = value.split(',')
                    explicit = [p.split('=', 1)[1] for p in parts if p.startswith(('file=', 'volume='))]
                    if len(explicit) > 1:
                        raise RuntimeError(guest + ': ambiguous disk reference')
                    volume = explicit[0] if explicit else parts[0]
                    if volume in ('none', 'cdrom'):
                        continue
                    # An LXC bind mount or absolute QEMU disk is also checked.
                    if volume.startswith('/'):
                        path = volume
                    elif re.fullmatch(r'[A-Za-z0-9_.-]+:.+', volume):
                        storage = volume.split(':', 1)[0]
                        # Native block storage has no NFS file backing and
                        # inactive LVs/zvols need not be activated for this scan.
                        if definitions.get(storage, {}).get('type') in block_types:
                            continue
                        path = resolve_volume_path(volume, definitions)
                    else:
                        raise RuntimeError(guest + ': unknown disk reference ' + volume)
                    if '\n' in path or not path:
                        raise RuntimeError(guest + ': invalid resolved disk path')
                    if not path.startswith('/'):
                        raise RuntimeError(guest + ': unsupported storage path ' + path)
                    # Host CD-ROM devices may not be present; their device
                    # path is not a file-backed guest disk.
                    if path in ('/dev/cdrom', '/dev/dvd') and 'media=cdrom' in parts:
                        continue
                    resolved = check_path(path, '/', guest)
                    if resolved and kind == 'qemu-server' and (resolved, kind) not in seen:
                        inspect_image(resolved, guest)
                        seen.add((resolved, kind))

        try:
            if run('hostname', '-s') != node:
                raise RuntimeError('SSH node identity does not match ' + node)
            fingerprint, configs = inventory(mode == 'verify-reserved')
            if mode == 'inventory':
                print(json.dumps({'fingerprint': fingerprint, 'nodes': sorted(set(c[0] for c in configs))}))
            elif mode in ('scan', 'verify', 'verify-reserved'):
                if fingerprint != expected:
                    raise RuntimeError("Another guest's configuration (for example, a backup snapshot), or the storage configuration, changed during ownership verification; the restore can be retried.")
                if mode == 'scan':
                    scan(configs)
                    if inventory()[0] != fingerprint:
                        raise RuntimeError("Another guest's configuration (for example, a backup snapshot), or the storage configuration, changed during ownership verification; the restore can be retried.")
            else:
                raise RuntimeError('Unknown ownership verification mode')
        except Exception as error:
            print(str(error), file=sys.stderr)
            if isinstance(error, subprocess.CalledProcessError) and error.stderr:
                print(error.stderr.strip(), file=sys.stderr)
            sys.exit(1)
        """;
}
