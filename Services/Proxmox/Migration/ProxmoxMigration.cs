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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using BareProx.Services.Migration;
using BareProx.Services.Helpers;                 // ProxmoxSshException
using BareProx.Services.Proxmox.Authentication;
using BareProx.Services.Proxmox.Helpers;
using BareProx.Services.Proxmox.Ops;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace BareProx.Services.Proxmox.Migration
{
    public sealed class ProxmoxMigration : IProxmoxMigration
    {
        private readonly IProxmoxHelpersService _helpers;
        private readonly IProxmoxOpsService _ops;
        private readonly IEncryptionService _enc;
        private readonly ILogger<ProxmoxMigration> _log;
        private readonly MigrationCapabilityInventory _capabilities;

        public ProxmoxMigration(
            IProxmoxHelpersService helpers,
            IProxmoxOpsService ops,
            IEncryptionService enc,
            ILogger<ProxmoxMigration> log,
            MigrationCapabilityInventory capabilities)
        {
            _helpers = helpers;
            _ops = ops;
            _enc = enc;
            _log = log;
            _capabilities = capabilities;
        }

        // ───────────────────── VMID availability (API + config and storage) ─────────────────────
        public async Task<bool> IsVmidAvailableAsync(string node, int vmid,
            CancellationToken ct = default, int? expectedClusterId = null,
            string? destinationStorageId = null)
        {
            ValidateVmidLookup(vmid, destinationStorageId);
            using var ssh = await CreateVmidLookupClientAsync(node, expectedClusterId, ct);
            ct.ThrowIfCancellationRequested();
            ssh.Connect();
            ct.ThrowIfCancellationRequested();

            if (!IsClusterVmidFree(ssh, vmid, ct))
                return false;
            ProxmoxHaOwnershipGuard.RequireUnmanagedBeforeStart(ssh, vmid, ct);
            if (!IsVmidConfigFree(ssh, vmid, ct))
                return false;
            if (destinationStorageId is null)
                return true;

            RequireVmidStorageReady(ssh, destinationStorageId, ct);
            return IsVmidStorageFree(ssh, vmid, destinationStorageId, ct);
        }

        public async Task<bool> IsVmidAbsentAsync(string node, int vmid,
            CancellationToken ct = default, int? expectedClusterId = null)
        {
            ValidateVmidLookup(vmid, null);
            using var ssh = await CreateVmidLookupClientAsync(node, expectedClusterId, ct);
            await ssh.ConnectAsync(ct);
            // Do not call nextid: with Unique+Enforce it rejects a historically
            // used ID even when no VM/CT exists. Revert never creates this ID.
            const string script = """
                PVE::Cluster::cfs_update();
                PVE::Cluster::check_cfs_quorum();
                my $list = PVE::Cluster::get_vmlist();
                die "Cluster guest list unavailable\n" unless ref($list->{ids}) eq 'HASH';
                print exists($list->{ids}->{$ARGV[0]}) ? "USED" : "FREE";
                """;
            using var check = ssh.CreateCommand(
                $"perl -MPVE::Cluster -e {EscapeBash(script)} -- {vmid}");
            check.CommandTimeout = TimeSpan.FromSeconds(30);
            var answer = check.Execute().Trim();
            ct.ThrowIfCancellationRequested();
            if (check.ExitStatus != 0 || answer is not ("USED" or "FREE"))
                throw new System.IO.InvalidDataException("Proxmox cluster VMID absence could not be verified.");
            if (answer == "USED") return false;
            ProxmoxHaOwnershipGuard.RequireUnmanagedBeforeStart(ssh, vmid, ct);
            using var paths = ssh.CreateCommand(
                "test -d /etc/pve/nodes && find /etc/pve/nodes -mindepth 3 -maxdepth 3 " +
                $"\\( -path '*/qemu-server/{vmid}.conf' -o -path '*/lxc/{vmid}.conf' \\) -print");
            paths.CommandTimeout = TimeSpan.FromSeconds(30);
            var configs = paths.Execute();
            ct.ThrowIfCancellationRequested();
            if (paths.ExitStatus != 0)
                throw new System.IO.InvalidDataException("Cluster guest configuration absence could not be verified.");
            return string.IsNullOrWhiteSpace(configs);
        }

        public async Task<int[]> ReadOccupiedMigrationVmidsAsync(
            string node, int clusterId, string storage, CancellationToken ct)
        {
            ValidateVmidLookup(100, storage);
            using var ssh = await CreateVmidLookupClientAsync(node, clusterId, ct);
            ct.ThrowIfCancellationRequested();
            ssh.Connect();
            var used = ReadClusterVmids(ssh, ct);
            used.UnionWith(ProxmoxHaOwnershipGuard.ReadManagedVmids(ssh, 100, ct));
            RequireVmidStorageReady(ssh, storage, ct);

            var root = EscapeBash("/mnt/pve/" + storage);
            var images = EscapeBash("/mnt/pve/" + storage + "/images");
            using var command = ssh.CreateCommand(
                $"root={root}; images={images}; " +
                "if ! test -d /etc/pve/qemu-server || ! test -d \"$root\" || test -L \"$root\" " +
                "|| test -L \"$images\" || { test -e \"$images\" && ! test -d \"$images\"; }; then exit 2; fi; " +
                "find -L /etc/pve/qemu-server -mindepth 1 -maxdepth 1 -name '*.conf' -printf '%f\\n' || exit 2; " +
                "if test -d \"$images\"; then find \"$images\" -mindepth 1 -maxdepth 1 -printf '%f\\n'; fi");
            command.CommandTimeout = TimeSpan.FromSeconds(30);
            var output = command.Execute();
            ct.ThrowIfCancellationRequested();
            if (command.ExitStatus != 0)
                throw new System.IO.IOException("Proxmox migration VMID paths could not be inventoried.");
            foreach (var name in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var id = name.EndsWith(".conf", StringComparison.Ordinal) ? name[..^5] : name;
                if (int.TryParse(id, out var vmid) && vmid is >= 100 and <= 999999999)
                    used.Add(vmid);
            }
            return used.Order().ToArray();
        }

        public async Task<ProxmoxVmidPolicy> ReadVmidPolicyAsync(string node, int clusterId, CancellationToken ct)
        {
            using var ssh = await CreateVmidLookupClientAsync(node, clusterId, ct);
            ct.ThrowIfCancellationRequested();
            await ssh.ConnectAsync(ct);
            return ReadVmidPolicy(ssh, ct);
        }

        private static ProxmoxVmidPolicy ReadVmidPolicy(SshClient ssh, CancellationToken ct)
        {
            using var versionCommand = ssh.CreateCommand("pveversion");
            versionCommand.CommandTimeout = TimeSpan.FromSeconds(15);
            var version = versionCommand.Execute().Trim();
            ct.ThrowIfCancellationRequested();
            var match = Regex.Match(version, @"\Apve-manager/(\d+)\.(\d+)(?:[.\-/]|\z)");
            if (versionCommand.ExitStatus != 0 || !match.Success ||
                !int.TryParse(match.Groups[1].Value, out var major) ||
                !int.TryParse(match.Groups[2].Value, out var minor))
                throw new System.IO.InvalidDataException("Proxmox version could not be verified for VMID allocation.");
            if (major < 9 || (major == 9 && minor < 3)) return ProxmoxVmidPolicy.Legacy;

            // Read only: use PVE's registered cluster-file parser. Do not edit
            // datacenter.cfg or the used-ID history, or reserve IDs here.
            const string script = """
                PVE::Cluster::cfs_update();
                PVE::Cluster::check_cfs_quorum();
                my $cfg = PVE::Cluster::cfs_read_file('datacenter.cfg')->{'next-id'} // {};
                my $ranges = $cfg->{unique} ? PVE::Cluster::cfs_read_file('virtual-guest/used-guest-ids') : [];
                die "Guest ID history unavailable\n" unless ref($ranges) eq 'ARRAY';
                print JSON::encode_json({
                    lower => 0 + ($cfg->{lower} // 100),
                    upper => 0 + ($cfg->{upper} // 1000000),
                    unique => $cfg->{unique} ? 1 : 0,
                    enforce => $cfg->{enforce} ? 1 : 0,
                    ranges => $ranges,
                });
                """;
            using var command = ssh.CreateCommand("perl -MPVE::Cluster -MPVE::DataCenterConfig -MPVE::GuestID -MJSON -e " + EscapeBash(script));
            command.CommandTimeout = TimeSpan.FromSeconds(30);
            var json = command.Execute();
            ct.ThrowIfCancellationRequested();
            if (command.ExitStatus != 0 || string.IsNullOrWhiteSpace(json) || json.Length > 4 * 1024 * 1024)
                throw new System.IO.InvalidDataException("Proxmox 9.3+ VMID policy or used-ID history could not be verified.");
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            int lower = root.GetProperty("lower").GetInt32(), upper = root.GetProperty("upper").GetInt32();
            int unique = root.GetProperty("unique").GetInt32(), enforce = root.GetProperty("enforce").GetInt32();
            if (lower is < 100 or > 999999999 || upper is < 100 or > 1000000000 ||
                unique is not (0 or 1) || enforce is not (0 or 1))
                throw new System.IO.InvalidDataException("Proxmox VMID policy returned invalid bounds or flags.");
            var ranges = new List<int[]>();
            foreach (var range in root.GetProperty("ranges").EnumerateArray())
            {
                if (range.ValueKind != JsonValueKind.Array || range.GetArrayLength() != 2)
                    throw new System.IO.InvalidDataException("Invalid Proxmox used guest ID range.");
                // PVE's parser can return the numeric endpoints as strings.
                if (!int.TryParse(range[0].ToString(), out int first) ||
                    !int.TryParse(range[1].ToString(), out int last) ||
                    first is < 100 or > 999999999 || last < first || last > 999999999 ||
                    (ranges.Count > 0 && first < ranges[^1][0]))
                    throw new System.IO.InvalidDataException("Invalid Proxmox used guest ID history.");
                if (ranges.Count > 0 && first <= ranges[^1][1] + 1)
                    ranges[^1][1] = Math.Max(ranges[^1][1], last);
                else
                    ranges.Add(new[] { first, last });
            }
            return new(true, lower, upper, unique == 1, enforce == 1, ranges.ToArray());
        }

        public async IAsyncEnumerable<int> FindAvailableVmidsAsync(string node, int startingVmid,
            IReadOnlySet<int> reservedVmids, int expectedClusterId, string destinationStorageId,
            int batchSize, [EnumeratorCancellation] CancellationToken ct = default)
        {
            ValidateVmidLookup(startingVmid, destinationStorageId);
            if (batchSize is < 2 or > 100)
                throw new ArgumentOutOfRangeException(nameof(batchSize));
            using var ssh = await CreateVmidLookupClientAsync(node, expectedClusterId, ct);
            ct.ThrowIfCancellationRequested();
            ssh.Connect();
            ct.ThrowIfCancellationRequested();

            var used = new HashSet<int>(reservedVmids);
            used.UnionWith(ProxmoxHaOwnershipGuard.ReadManagedVmids(ssh, startingVmid, ct));
            used.UnionWith(ReadClusterVmids(ssh, ct));
            RequireVmidStorageReady(ssh, destinationStorageId, ct);

            var policy = ReadVmidPolicy(ssh, ct);
            int vmid = policy.NextSuggested(startingVmid);
            const int maximumPathChecks = 256;
            int checkedPaths = 0;
            while (vmid < policy.Upper && checkedPaths < maximumPathChecks)
            {
                var candidates = new List<int>(batchSize);
                while (vmid < policy.Upper && candidates.Count < batchSize && checkedPaths < maximumPathChecks)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!used.Contains(vmid))
                    {
                        candidates.Add(vmid);
                        checkedPaths++;
                    }
                    vmid = policy.NextSuggested(vmid + 1);
                }
                if (candidates.Count == 0)
                    yield break;
                foreach (int free in ReadVmidsWithFreePaths(ssh, candidates, destinationStorageId, ct))
                    yield return free;
            }
        }

        private static int[] ReadVmidsWithFreePaths(SshClient ssh, IReadOnlyList<int> candidates,
            string storage, CancellationToken ct)
        {
            // One read-only command checks the bounded set of candidate paths.
            var root = EscapeBash("/mnt/pve/" + storage);
            var images = EscapeBash("/mnt/pve/" + storage + "/images");
            using var command = ssh.CreateCommand(
                $"root={root}; images={images}; " +
                "if ! test -d /etc/pve/qemu-server || ! test -d \"$root\" || test -L \"$root\" " +
                "|| { test -e \"$images\" && ! test -d \"$images\"; } || test -L \"$images\"; then exit 2; fi; " +
                $"for vmid in {string.Join(" ", candidates)}; do " +
                "if test -e \"/etc/pve/qemu-server/$vmid.conf\" || test -L \"/etc/pve/qemu-server/$vmid.conf\" " +
                "|| test -e \"$images/$vmid\" || test -L \"$images/$vmid\"; then continue; fi; " +
                "printf '%s\\n' \"$vmid\"; done");
            command.CommandTimeout = TimeSpan.FromSeconds(30);
            var output = command.Execute();
            ct.ThrowIfCancellationRequested();
            if (command.ExitStatus != 0)
                throw new System.IO.IOException("Proxmox VMID configuration or storage paths could not be verified.");

            var free = new HashSet<int>();
            foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (!int.TryParse(line, out int vmid) || !candidates.Contains(vmid) || !free.Add(vmid))
                    throw new System.IO.InvalidDataException("Proxmox VMID path check returned an invalid response.");
            return candidates.Where(free.Contains).ToArray();
        }

        private async Task<SshClient> CreateVmidLookupClientAsync(
            string node, int? expectedClusterId, CancellationToken ct)
        {
            var (cluster, host) = await ResolveClusterAndHostAsync(node, ct, expectedClusterId)
                ?? throw new InvalidOperationException($"Node '{node}' not found in any configured cluster.");
            return new SshClient(host.HostAddress, cluster.Username.Split('@')[0], _enc.Decrypt(cluster.PasswordHash));
        }

        private static void ValidateVmidLookup(int vmid, string? destinationStorageId)
        {
            if (vmid is < 100 or > 999999999)
                throw new ArgumentOutOfRangeException(nameof(vmid), "Proxmox VMID must be between 100 and 999999999.");
            if (destinationStorageId is not null &&
                !Regex.IsMatch(destinationStorageId, "^[A-Za-z][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant))
                throw new System.IO.InvalidDataException(
                    "The destination storage ID is invalid; VMID availability was not verified.");
        }

        private static bool IsClusterVmidFree(SshClient ssh, int vmid, CancellationToken ct)
        {
            // An explicit nextid request checks this VM/CT ID in the cluster
            // registry and applies any enforced Proxmox guest-ID policy.
            using var command = ssh.CreateCommand($"pvesh get /cluster/nextid --vmid {vmid} --output-format json");
            command.CommandTimeout = TimeSpan.FromSeconds(30);
            var output = command.Execute();
            ct.ThrowIfCancellationRequested();
            if (command.ExitStatus != 0)
            {
                var errors = (command.Error ?? "").Split('\n', StringSplitOptions.TrimEntries);
                if (errors.Any(line => line.StartsWith("vmid: ", StringComparison.Ordinal)))
                    return false;
                throw new System.IO.IOException("The Proxmox API could not check the requested VMID.");
            }

            if (string.IsNullOrWhiteSpace(output) || output.Length > 128)
                throw new System.IO.InvalidDataException("Proxmox returned an invalid VMID response.");
            using var document = JsonDocument.Parse(output);
            var value = document.RootElement;
            bool matches = value.ValueKind == JsonValueKind.Number
                ? value.TryGetInt32(out int candidate) && candidate == vmid
                : value.ValueKind == JsonValueKind.String && value.GetString() == vmid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!matches)
                throw new System.IO.InvalidDataException("Proxmox did not confirm the requested VMID.");
            return true;
        }

        private static HashSet<int> ReadClusterVmids(SshClient ssh, CancellationToken ct)
        {
            string inventoryJson;
            using (var inventory = ssh.CreateCommand(
                "pvesh get /cluster/resources --type vm --output-format json"))
            {
                inventory.CommandTimeout = TimeSpan.FromSeconds(30);
                inventoryJson = inventory.Execute();
                ct.ThrowIfCancellationRequested();
                if (inventory.ExitStatus != 0)
                    throw new System.IO.InvalidDataException(
                        "Proxmox cluster VM inventory could not be read on the selected node.");
            }
            if (string.IsNullOrWhiteSpace(inventoryJson) ||
                inventoryJson.Length > 8 * 1024 * 1024)
                throw new System.IO.InvalidDataException(
                    "Proxmox cluster VM inventory response is empty or oversized.");
            try
            {
                using var inventoryDoc = JsonDocument.Parse(inventoryJson,
                    new JsonDocumentOptions { MaxDepth = 24 });
                var resources = inventoryDoc.RootElement;
                // pvesh emits the raw JSON array, whereas the REST API used
                // to wrap the same array in { "data": [...] }.
                if (resources.ValueKind == JsonValueKind.Object &&
                    resources.TryGetProperty("data", out var wrapped))
                    resources = wrapped;
                if (resources.ValueKind != JsonValueKind.Array ||
                    resources.GetArrayLength() > 100000)
                    throw new System.IO.InvalidDataException(
                        "Proxmox cluster VM inventory has an invalid response shape.");
                var vmids = new HashSet<int>();
                foreach (var resource in resources.EnumerateArray())
                {
                    if (resource.ValueKind != JsonValueKind.Object)
                        throw new System.IO.InvalidDataException(
                            "Proxmox cluster VM inventory contains an invalid resource.");

                    int found = 0;
                    if (resource.TryGetProperty("vmid", out var id))
                    {
                        if (id.ValueKind == JsonValueKind.Number)
                            id.TryGetInt32(out found);
                        else if (id.ValueKind == JsonValueKind.String)
                            int.TryParse(id.GetString(), out found);
                    }
                    if (found <= 0 &&
                        resource.TryGetProperty("id", out var resourceId) &&
                        resourceId.ValueKind == JsonValueKind.String)
                    {
                        var parts = (resourceId.GetString() ?? "").Split('/');
                        if (parts.Length == 2 &&
                            parts[0] is "qemu" or "lxc" or "vm")
                            int.TryParse(parts[1], out found);
                    }
                    if (found is < 100 or > 999999999)
                        throw new System.IO.InvalidDataException(
                            "Proxmox cluster VM inventory contains an unverifiable VMID.");
                    vmids.Add(found);
                }
                return vmids;
            }
            catch (JsonException error)
            {
                throw new System.IO.InvalidDataException(
                    "Proxmox cluster VM inventory response is malformed.", error);
            }
        }

        private static bool IsVmidConfigFree(SshClient ssh, int vmid, CancellationToken ct)
        {
            using var check = ssh.CreateCommand("test -d /etc/pve/qemu-server || exit 2; " +
                "if test -e " + EscapeBash($"/etc/pve/qemu-server/{vmid}.conf") +
                "; then printf USED; else printf FREE; fi");
            check.CommandTimeout = TimeSpan.FromSeconds(20);
            var answer = check.Execute().Trim();
            ct.ThrowIfCancellationRequested();
            if (check.ExitStatus != 0 || answer is not ("USED" or "FREE"))
                throw new System.IO.IOException("Proxmox VMID configuration availability could not be verified.");
            return answer == "FREE";
        }

        private static void RequireVmidStorageReady(SshClient ssh, string storage, CancellationToken ct) =>
            BareProx.Services.Migration.OntapNative.Guards.NativeQcow2DestinationStoragePreflight
                .RequireReady(ssh, storage, ct);

        private static bool IsVmidStorageFree(SshClient ssh, int vmid, string destinationStorageId,
            CancellationToken ct)
        {
            // Files, directories and symlinks at images/<VMID> all occupy
            // the name. Reject invalid parent paths and storage read failures.
            string root = "/mnt/pve/" + destinationStorageId;
            string images = root + "/images";
            string target = images + "/" + vmid;
            using var directory = ssh.CreateCommand(
                "if ! test -d " + EscapeBash(root) +
                " || test -L " + EscapeBash(root) +
                " || { test -e " + EscapeBash(images) +
                " && ! test -d " + EscapeBash(images) + "; }" +
                " || test -L " + EscapeBash(images) +
                "; then printf INVALID; exit 2; " +
                "elif test -e " + EscapeBash(target) +
                " || test -L " + EscapeBash(target) +
                "; then printf USED; else printf FREE; fi");
            directory.CommandTimeout = TimeSpan.FromSeconds(20);
            string directoryResult = directory.Execute().Trim();
            ct.ThrowIfCancellationRequested();
            if (directory.ExitStatus != 0 || directoryResult is not ("USED" or "FREE"))
                throw new System.IO.IOException(
                    "Proxmox migration storage directory availability could not be verified.");
            return directoryResult == "FREE";
        }

        // ───────────────────── File/dir helpers (SSH; node-scoped) ─────────────────────
        public async Task EnsureDirectoryAsync(string node, string absPath, CancellationToken ct = default)
        {
            var (cluster, host, sshUser, sshPass) = await GetSshTargetAsync(node, ct);
            using var ssh = new SshClient(host.HostAddress, sshUser, sshPass);
            ssh.Connect();
            var cmd = ssh.CreateCommand($"mkdir -p -- {EscapeBash(absPath)}");
            var _ = cmd.Execute();
            if (cmd.ExitStatus != 0) throw new ProxmoxSshException(cmd.CommandText, cmd.ExitStatus, cmd.Error);
            ssh.Disconnect();
        }

        public async Task<string> ReadTextFileAsync(string node, string absPath, CancellationToken ct = default)
        {
            var (cluster, host, sshUser, sshPass) = await GetSshTargetAsync(node, ct);
            using var ssh = new SshClient(host.HostAddress, sshUser, sshPass);
            ssh.Connect();
            using var cmd = ssh.CreateCommand($"cat -- {EscapeBash(absPath)}");
            var text = cmd.Execute();
            ssh.Disconnect();
            return text ?? string.Empty;
        }

        public async Task<string> PublishMigrationVmConfigAsync(string node, int clusterId, int vmid,
            string configuration, CancellationToken ct = default)
        {
            ValidateVmidLookup(vmid, null);
            var (cluster, host) = await ResolveClusterAndHostAsync(node, ct, clusterId)
                ?? throw new InvalidOperationException("The selected migration destination is unavailable.");
            var user = cluster.Username.Split('@')[0];
            var password = _enc.Decrypt(cluster.PasswordHash);
            using var ssh = new SshClient(host.HostAddress, user, password);
            await ssh.ConnectAsync(ct);
            if (!IsClusterVmidFree(ssh, vmid, ct))
                throw new InvalidOperationException("The destination VMID is occupied or violates the enforced Proxmox guest ID policy.");
            ProxmoxHaOwnershipGuard.RequireUnmanagedBeforeStart(ssh, vmid, ct);
            if (!IsVmidConfigFree(ssh, vmid, ct))
                throw new InvalidOperationException("The destination VM configuration already exists.");
            return ProxmoxMigrationRegistration.Publish(ssh, host.Hostname, vmid, configuration, () =>
            {
                var sftp = new SftpClient(host.HostAddress, user, password);
                try { sftp.Connect(); return sftp; }
                catch { sftp.Dispose(); throw; }
            }, ct);
        }

        public async Task RequireMigrationVmIdentityAsync(string node, int clusterId, MigrationQueueItem item,
            CancellationToken ct = default)
        {
            if (item.DestinationRegistrationReceipt?.EndsWith("|legacy", StringComparison.Ordinal) == true)
                return;
            using var ssh = await CreateVmidLookupClientAsync(node, clusterId, ct);
            await ssh.ConnectAsync(ct);
            ProxmoxMigrationRegistration.RequireIdentity(ssh, item, ct);
        }

        public async Task WriteTextFileAsync(string node, string absPath, string content, CancellationToken ct = default)
        {
            var (cluster, host, sshUser, sshPass) = await GetSshTargetAsync(node, ct);

            absPath = ToPosix(absPath);
            var dir = GetDirPosix(absPath);

            var conn = new PasswordConnectionInfo(host.HostAddress, sshUser, sshPass) { Timeout = TimeSpan.FromSeconds(30) };
            using var ssh = new SshClient(conn) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
            ssh.Connect();

            ExecOrThrow(ssh, $"mkdir -p -- {EscapeBash(dir)} && : > {EscapeBash(absPath)}");

            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(content ?? string.Empty));
            const int chunkSize = 4096;
            for (int i = 0; i < b64.Length; i += chunkSize)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = b64.Substring(i, Math.Min(chunkSize, b64.Length - i));
                ExecOrThrow(ssh, $"printf %s {EscapeBash(chunk)} | base64 -d >> {EscapeBash(absPath)}");
            }
            ExecOrThrow(ssh, "sync || true");
            ssh.Disconnect();
        }

        public async Task RequirePublishedRawDiskAsync(string node, string path,
            long expectedBytes, CancellationToken ct = default)
        {
            if (expectedBytes <= 0 || expectedBytes % 512 != 0)
                throw new System.IO.InvalidDataException("RAW receipt has invalid virtual size.");
            var (_, host, user, password) = await GetSshTargetAsync(node, ct);
            using var ssh = new SshClient(host.HostAddress, user, password);
            using var sftp = new SftpClient(host.HostAddress, user, password);
            ct.ThrowIfCancellationRequested();
            ssh.Connect();
            sftp.Connect();
            ct.ThrowIfCancellationRequested();
            if (!sftp.Exists(path))
                throw new System.IO.FileNotFoundException("Published RAW disk is missing; import stopped.");
            BareProx.Services.Migration.OntapNative.Guards.NativeQcow2CanonicalPathGuard
                .RequireCanonicalExistingPath(ssh, path);
            var attributes = sftp.GetAttributes(path);
            if (!attributes.IsRegularFile || attributes.Size != expectedBytes)
                throw new System.IO.InvalidDataException("RAW disk is not a regular file of the expected exact size.");
        }

        public async Task<bool> FileExistsAsync(string node, string absPath, CancellationToken ct = default)
        {
            var (cluster, host, sshUser, sshPass) = await GetSshTargetAsync(node, ct);
            using var ssh = new SshClient(host.HostAddress, sshUser, sshPass);
            ssh.Connect();
            using var cmd = ssh.CreateCommand($"test -e {EscapeBash(absPath)} && echo OK || echo NO");
            var result = cmd.Execute();
            ssh.Disconnect();
            return result.Trim().Equals("OK", StringComparison.OrdinalIgnoreCase);
        }

        // ───────────────────── QEMU helpers (SSH/API mix; node-scoped) ─────────────────────
        public async Task<int?> FirstFreeVirtioSlotAsync(string node, int vmid, CancellationToken ct = default)
        {
            var text = await ReadTextFileAsync(node, $"/etc/pve/qemu-server/{vmid}.conf", ct);
            var used = new HashSet<int>();
            foreach (Match m in Regex.Matches(text ?? string.Empty, @"^\s*virtio(?<n>\d+):", RegexOptions.Multiline))
                if (int.TryParse(m.Groups["n"]?.Value, out var n)) used.Add(n);
            for (int i = 0; i <= 15; i++) if (!used.Contains(i)) return i;
            return null;
        }

        public async Task AddDummyDiskAsync(string node, int vmid, string storage, int slot, int sizeGiB, CancellationToken ct = default)
        {
            var (cluster, host, sshUser, sshPass) = await GetSshTargetAsync(node, ct);
            var cmdText = $"qm set {vmid} --scsi{slot} {EscapeBash($"{storage}:{sizeGiB}")}";
            using var ssh = new SshClient(host.HostAddress, sshUser, sshPass);
            ssh.Connect();
            using var cmd = ssh.CreateCommand(cmdText);
            var _ = cmd.Execute();
            var rc = cmd.ExitStatus;
            var err = cmd.Error;
            ssh.Disconnect();
            if (rc != 0) throw new ProxmoxSshException(cmdText, rc, err);
        }

        // Retained for callers that use the original VMDK importer.
        // New migration paths MUST select the EFI disk format explicitly.
        public Task AddEfiDiskAsync(string node, int vmid, string storage,
            CancellationToken ct = default)
            => AddEfiDiskAsync(node, vmid, storage, "vmdk", ct);

        public async Task AddEfiDiskAsync(string node, int vmid, string storage,
            string format, CancellationToken ct = default)
        {
            // Never pass an unchecked format into qm (or let Proxmox silently
            // allocate its storage-default RAW image for a VMDK/QCOW2 VM).
            if (format is not ("vmdk" or "qcow2" or "raw"))
                throw new ArgumentOutOfRangeException(nameof(format),
                    "EFI disk format must match the queued VMDK, QCOW2 or RAW output.");
            if (vmid is < 100 or > 999999999)
                throw new ArgumentOutOfRangeException(nameof(vmid));
            if (string.IsNullOrWhiteSpace(storage) ||
                !Regex.IsMatch(storage, @"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z"))
                throw new ArgumentException("Invalid Proxmox EFI disk storage identifier.", nameof(storage));

            var (_, host, sshUser, sshPass) = await GetSshTargetAsync(node, ct);
            var target = $"{storage}:0,format={format}";
            var cmdText = $"qm set {vmid} --efidisk0 {EscapeBash(target)}";
            using var ssh = new SshClient(host.HostAddress, sshUser, sshPass);
            ssh.Connect();
            using var cmd = ssh.CreateCommand(cmdText);
            var _ = cmd.Execute();
            var rc = cmd.ExitStatus;
            var err = cmd.Error;
            ssh.Disconnect();
            if (rc != 0)
            {
                // The old constructor's third argument is Host, NOT stderr:
                // passing err as argument #3 hid the real cause from logs.
                // Keep stderr bounded to avoid multiline flooding. These qm
                // commands contain no credentials.
                var detail = string.IsNullOrWhiteSpace(err) ? "No Proxmox stderr returned."
                    : err.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (detail.Length > 1000) detail = detail[..1000] + "…";
                throw new ProxmoxSshException(
                    $"EFI disk allocation failed on {node} for VMID {vmid} " +
                    $"(storage {storage}, format {format}, exit {rc}): {detail}",
                    rc, host.HostAddress, cmdText);
            }
        }

        public async Task SetCdromAsync(string node, int vmid, string volidOrName, CancellationToken ct = default)
        {
            var resolved = await ResolveClusterAndHostAsync(node, ct)
                ?? throw new InvalidOperationException($"Node '{node}' not found in any configured cluster.");

            var (cluster, host) = resolved;

            // Accept plain ISO name or full volid
            var volid = volidOrName.Contains(':', StringComparison.Ordinal) ? volidOrName : $"local:iso/{volidOrName}";

            var url = $"https://{host.HostAddress}:8006/api2/json/nodes/{host.Hostname}/qemu/{vmid}/config";
            var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["cdrom"] = volid });
            await _ops.SendWithRefreshAsync(cluster, HttpMethod.Post, url, form, ct);
        }

        // SetOsTypeAsync sets the ostype field in the VM config via API.
        public async Task SetOsTypeAsync(string node, int vmid, string osType, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(osType))
            {
                _log.LogDebug("SetOsTypeAsync: no osType specified for vmid {Vmid} on node {Node}; skipping.", vmid, node);
                return;
            }

            var resolved = await ResolveClusterAndHostAsync(node, ct)
                ?? throw new InvalidOperationException($"Node '{node}' not found in any configured cluster.");

            var (cluster, host) = resolved;

            // IMPORTANT: key must be exactly "ostype" for Proxmox to accept it
            var url = $"https://{host.HostAddress}:8006/api2/json/nodes/{host.Hostname}/qemu/{vmid}/config";
            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["ostype"] = osType.Trim()
            });

            _log.LogInformation("SetOsTypeAsync: setting ostype={OsType} on {Node}/{Vmid}", osType, node, vmid);
            await _ops.SendWithRefreshAsync(cluster, HttpMethod.Post, url, form, ct);
        }


        /// <summary>
        /// Read-only CPU baseline check across every node in the selected
        /// Proxmox cluster. A missing/offline node never counts as compatible.
        /// </summary>
        public async Task<ClusterCpuRecommendation> GetClusterCpuRecommendationAsync(
            string node, int clusterId, CancellationToken ct = default)
        {
            var resolved = await ResolveClusterAndHostAsync(node, ct, clusterId)
                ?? throw new InvalidOperationException("Selected Proxmox node is not configured in the exact migration cluster.");
            var (cluster, host) = resolved;
            return await _capabilities.GetCpuAsync(cluster.Id, CapabilityIdentity(cluster),
                token => InspectClusterCpuAsync(cluster, host, token), ct);
        }

        private async Task<ClusterCpuRecommendation> InspectClusterCpuAsync(
            ProxmoxCluster cluster, ProxmoxHost host, CancellationToken ct)
        {
            using var response = await _ops.SendWithRefreshAsync(
                cluster, HttpMethod.Get,
                $"https://{host.HostAddress}:8006/api2/json/cluster/status", null, ct);
            response.EnsureSuccessStatusCode();
            using var status = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct));
            if (!status.RootElement.TryGetProperty("data", out var entries) ||
                entries.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Proxmox cluster node inventory is unavailable.");

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in entries.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("type", out var type) ||
                    type.ValueKind != JsonValueKind.String || type.GetString() != "node")
                    continue;
                if (!item.TryGetProperty("name", out var name) ||
                    name.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(name.GetString()) ||
                    !Regex.IsMatch(name.GetString()!, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z"))
                    throw new InvalidOperationException("Invalid Proxmox node identity.");
                if (!item.TryGetProperty("online", out var online) ||
                    !(online.ValueKind == JsonValueKind.Number &&
                      online.TryGetInt32(out var available) && available == 1 ||
                      online.ValueKind == JsonValueKind.True))
                    throw new InvalidOperationException("A Proxmox node is offline or its state is unknown.");
                if (!names.Add(name.GetString()!))
                    throw new InvalidOperationException("Duplicate Proxmox node in cluster inventory.");
            }
            if (names.Count is < 1 or > 64)
                throw new InvalidOperationException("Cluster CPU inventory has an invalid node count.");
            var selectedName = string.IsNullOrWhiteSpace(host.Hostname)
                ? host.HostAddress : host.Hostname!;
            if (!names.Contains(selectedName))
                throw new InvalidOperationException("Selected host is not in the Proxmox cluster inventory.");

            // Match nodes only within the resolved cluster. Never probe an
            // unrelated cluster or ignore an unconfigured cluster member.
            var targets = new List<ProxmoxHost>();
            foreach (var name in names)
            {
                var matches = cluster.Hosts.Where(h =>
                    string.Equals(h.Hostname, name, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].HostAddress))
                    throw new InvalidOperationException("A Proxmox cluster node has no unique saved SSH address.");
                targets.Add(matches[0]);
            }

            var sshUser = cluster.Username.Split('@')[0];
            var sshPassword = _enc.Decrypt(cluster.PasswordHash);
            // All-CPU intersection, not just the first processor. Include
            // a bounded CPU vendor class so an Intel/AMD mixed cluster gets
            // an explicit live-migration warning. Never expose raw CPU data.
            const string cpuProbe = """
                LC_ALL=C awk '
                BEGIN {
                    count=0; all2=1; all3=1; all4=1; vendor=""; mixedVendor=0;
                    n2=split("pni cx16 lahf_lm popcnt ssse3 sse4_1 sse4_2 aes", r2, " ");
                    n3=split("avx avx2 bmi1 bmi2 f16c fma movbe xsave abm", r3, " ");
                    n4=split("avx512f avx512bw avx512cd avx512dq avx512vl", r4, " ");
                }
                $1 == "vendor_id" && $2 == ":" {
                    if (vendor=="") vendor=$3;
                    else if (vendor!=$3) mixedVendor=1;
                }
                $1 == "flags" && $2 == ":" {
                    count++;
                    delete flags;
                    for (i=3; i<=NF; i++) flags[$i]=1;
                    for (i=1; i<=n2; i++) if (!(r2[i] in flags)) all2=0;
                    for (i=1; i<=n3; i++) if (!(r3[i] in flags)) all3=0;
                    for (i=1; i<=n4; i++) if (!(r4[i] in flags)) all4=0;
                }
                END {
                    if (count==0) level="UNKNOWN";
                    else if (all2 && all3 && all4) level="V4";
                    else if (all2 && all3) level="V3";
                    else if (all2) level="V2";
                    else level="LOW";
                    if (mixedVendor) vendor="MIXED";
                    else if (vendor=="AuthenticAMD") vendor="AMD";
                    else if (vendor=="GenuineIntel") vendor="INTEL";
                    else vendor="OTHER";
                    print level "/" vendor;
                }' /proc/cpuinfo
                """;

            using var limit = new SemaphoreSlim(4);
            async Task<(string Tier, string Vendor)> InspectAsync(ProxmoxHost target)
            {
                await limit.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    return await Task.Run(() =>
                    {
                        ct.ThrowIfCancellationRequested();
                        using var ssh = new SshClient(new PasswordConnectionInfo(
                            target.HostAddress, sshUser, sshPassword)
                        { Timeout = TimeSpan.FromSeconds(4) });
                        ssh.Connect();
                        ct.ThrowIfCancellationRequested();
                        using var query = ssh.CreateCommand(cpuProbe);
                        query.CommandTimeout = TimeSpan.FromSeconds(4);
                        var answer = query.Execute().Trim();
                        ct.ThrowIfCancellationRequested();
                        var pieces = answer.Split('/');
                        if (query.ExitStatus != 0 || pieces.Length != 2 ||
                            pieces[0] is not ("V4" or "V3" or "V2" or "LOW") ||
                            pieces[1] is not ("INTEL" or "AMD" or "OTHER" or "MIXED"))
                            throw new InvalidOperationException("Proxmox CPU feature evidence is unavailable.");
                        return (pieces[0], pieces[1]);
                    }, ct).ConfigureAwait(false);
                }
                finally { limit.Release(); }
            }

            var results = await Task.WhenAll(targets.Select(InspectAsync)).ConfigureAwait(false);
            var vendors = results.Select(x => x.Vendor).Distinct(StringComparer.Ordinal).ToArray();
            bool sameKnownVendor = vendors.Length == 1 &&
                vendors[0] is "INTEL" or "AMD";
            string vendorNote = sameKnownVendor
                ? vendors[0] == "AMD" ? "AMD cluster." : "Intel cluster."
                : "Mixed or unknown CPU vendors: cross-vendor live migration is not guaranteed. Review manually.";
            if (results.All(x => x.Tier == "V4"))
                return new ClusterCpuRecommendation("x86-64-v4", sameKnownVendor, results.Length,
                    $"All {results.Length} cluster hosts expose the x86-64-v4 AVX-512 baseline. {vendorNote}");
            if (results.All(x => x.Tier is "V4" or "V3"))
                return new ClusterCpuRecommendation("x86-64-v3", sameKnownVendor, results.Length,
                    $"All {results.Length} cluster hosts expose x86-64-v3. One or more lack v4. {vendorNote}");
            if (results.All(x => x.Tier is "V4" or "V3" or "V2"))
                return new ClusterCpuRecommendation("x86-64-v2-AES", sameKnownVendor, results.Length,
                    $"All {results.Length} cluster hosts expose x86-64-v2-AES. One or more lack v3. {vendorNote}");
            return new ClusterCpuRecommendation("x86-64-v2-AES", false, results.Length,
                $"A cluster host lacks x86-64-v2-AES. This fallback is not verified safe. {vendorNote}");
        }

        /// <summary>
        /// Resolves the latest explicit Q35 machine ID supported by every node in
        /// the selected node's Proxmox cluster. Fail closed if any node cannot
        /// be queried (including an offline node).
        /// </summary>
        public async Task<string> GetLatestCommonQ35MachineAsync(string node, CancellationToken ct = default,
            int? expectedClusterId = null)
        {
            var resolved = await ResolveClusterAndHostAsync(node, ct, expectedClusterId)
                ?? throw new InvalidOperationException($"Node '{node}' not found in the migration cluster.");
            var (cluster, host) = resolved;
            return await _capabilities.GetQ35Async(cluster.Id, CapabilityIdentity(cluster),
                token => InspectCommonQ35Async(cluster, host, token), ct);
        }

        private async Task<string> InspectCommonQ35Async(ProxmoxCluster cluster, ProxmoxHost host, CancellationToken ct)
        {
            var origin = $"https://{host.HostAddress}:8006/api2/json";

            using var statusResponse = await _ops.SendWithRefreshAsync(
                cluster, HttpMethod.Get, $"{origin}/cluster/status", null, ct);
            statusResponse.EnsureSuccessStatusCode();
            using var statusDoc = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync(ct));
            if (!statusDoc.RootElement.TryGetProperty("data", out var statusData) ||
                statusData.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Invalid Proxmox cluster/status response.");

            var nodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in statusData.EnumerateArray())
            {
                if (!entry.TryGetProperty("type", out var type) || type.GetString() != "node")
                    continue;
                if (!entry.TryGetProperty("name", out var name))
                    throw new InvalidOperationException("A Proxmox cluster node has no name.");
                var nodeName = name.GetString();
                if (string.IsNullOrWhiteSpace(nodeName))
                    throw new InvalidOperationException("A Proxmox cluster node has an empty name.");
                if (!nodes.Add(nodeName))
                    throw new InvalidOperationException("Duplicate node in the Q35 cluster inventory.");
            }
            if (nodes.Count == 0)
                throw new InvalidOperationException("No Proxmox nodes returned by cluster/status.");
            if (string.IsNullOrWhiteSpace(host.Hostname) || !nodes.Contains(host.Hostname))
                throw new InvalidOperationException($"Selected node '{host.Hostname}' is not listed in cluster/status.");

            HashSet<string>? common = null;
            foreach (var nodeName in nodes)
            {
                ct.ThrowIfCancellationRequested();
                var url = $"{origin}/nodes/{Uri.EscapeDataString(nodeName)}/capabilities/qemu/machines";
                using var response = await _ops.SendWithRefreshAsync(cluster, HttpMethod.Get, url, null, ct);
                response.EnsureSuccessStatusCode();
                using var machinesDoc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (!machinesDoc.RootElement.TryGetProperty("data", out var machines) ||
                    machines.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException($"Invalid QEMU machines response for '{nodeName}'.");

                var supported = new HashSet<string>(StringComparer.Ordinal);
                foreach (var machine in machines.EnumerateArray())
                {
                    if (!machine.TryGetProperty("type", out var family) || family.GetString() != "q35" ||
                        !machine.TryGetProperty("id", out var idValue))
                        continue;
                    var id = idValue.GetString();
                    if (id != null && Q35IdPattern.IsMatch(id))
                        supported.Add(id);
                }
                if (supported.Count == 0)
                    throw new InvalidOperationException($"Node '{nodeName}' returned no explicit Q35 versions.");

                if (common == null)
                    common = supported;
                else
                    common.IntersectWith(supported);

                _log.LogInformation("Node {Node} reports {Count} explicit Q35 machines; {Common} remain common",
                    nodeName, supported.Count, common.Count);
                if (common.Count == 0)
                    throw new InvalidOperationException("No Q35 machine version is common to all Proxmox cluster nodes checked.");
            }

            var selected = common!
                .OrderByDescending(x => ParseQ35Version(x).major)
                .ThenByDescending(x => ParseQ35Version(x).minor)
                .ThenByDescending(x => ParseQ35Version(x).patch)
                .ThenByDescending(x => ParseQ35Version(x).pveRevision)
                .First();
            _log.LogInformation("Selected Q35 machine {Machine} across {Count} cluster nodes", selected, nodes.Count);
            return selected;
        }

        private static readonly Regex Q35IdPattern = new(
            @"^pc-q35-(?<major>\d+)\.(?<minor>\d+)(?:\.(?<patch>\d+))?(?:\+pve(?<pve>\d+))?$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static (int major, int minor, int patch, int pveRevision) ParseQ35Version(string id)
        {
            var match = Q35IdPattern.Match(id);
            if (!match.Success) throw new FormatException($"Invalid Q35 machine ID: '{id}'.");
            return (
                int.Parse(match.Groups["major"].Value),
                int.Parse(match.Groups["minor"].Value),
                match.Groups["patch"].Success ? int.Parse(match.Groups["patch"].Value) : 0,
                match.Groups["pve"].Success ? int.Parse(match.Groups["pve"].Value) : 0);
        }

        public async Task<MigrationCapabilities> GetMigrationCapabilitiesAsync(string node, int clusterId,
            bool isosOnly, bool refresh, CancellationToken ct)
        {
            var (cluster, host) = await ResolveClusterAndHostAsync(node, ct, clusterId)
                ?? throw new InvalidOperationException("Migration capability target is unavailable.");
            var caps = new MigrationCapabilities();
            string target = CapabilityIdentity(cluster, host.Id);
            string topology = CapabilityIdentity(cluster);

            async Task<T?> ReadAsync<T>(string name, Task<T> lookup)
            {
                try { return await lookup; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    _log.LogDebug("Migration {Capability} unavailable for node {NodeId} ({ErrorType}).",
                        name, host.Id, error.GetType().Name);
                    return default;
                }
            }

            var isos = ReadAsync("VirtIO ISO", _capabilities.GetVirtioIsosAsync(clusterId, target,
                token => InspectVirtioIsosAsync(cluster, host, token), ct, refresh));
            if (!isosOnly)
            {
                var cpu = ReadAsync("CPU", _capabilities.GetCpuAsync(clusterId, topology,
                    token => InspectClusterCpuAsync(cluster, host, token), ct, refresh));
                var ha = ReadAsync("HA", ReadHaAsync());
                async Task<bool?> ReadHaAsync() => await _capabilities.GetHaAsync(clusterId, topology,
                    token => InspectHaAsync(cluster, host, token), ct, refresh);
                var network = ReadAsync("network",
                    _capabilities.GetNetworkAsync(clusterId, target,
                        token => InspectNetworkAsync(cluster, host, token), ct, refresh));
                var machine = refresh
                    ? ReadAsync("Q35", _capabilities.GetQ35Async(clusterId, topology,
                        token => InspectCommonQ35Async(cluster, host, token), ct, refresh: true))
                    : Task.FromResult<string?>("");
                await Task.WhenAll(cpu, ha, network, isos, machine);
                caps.RefreshIncomplete = refresh &&
                    (await cpu is null || await ha is null || await network is null || await machine is null);
                var recommendation = await cpu;
                if (recommendation is not null)
                {
                    caps.DefaultCpuType = recommendation.CpuType;
                    caps.CpuDefaultVerified = recommendation.Verified;
                    caps.CpuHostsChecked = recommendation.NodesChecked;
                    caps.CpuDefaultNote = recommendation.Note;
                }
                caps.HaAvailable = await ha == true;
                if (await network is { } networks)
                {
                    caps.Bridges = networks.Bridges;
                    caps.Vlans = networks.Vlans;
                }
            }
            var isoOptions = await isos;
            caps.VirtioIsoDiscoveryAvailable = isoOptions is not null;
            caps.RefreshIncomplete |= refresh && isoOptions is null;
            caps.VirtioIsos = isoOptions ?? [];
            return caps;
        }

        private static Dictionary<string, string> ReadTagProperties(JsonElement data, string name)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!data.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
                return result;
            // PVE returns parsed property objects/arrays on current releases,
            // but older API representations may use the config-file string.
            if (property.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in property.EnumerateObject())
                    result[entry.Name] = entry.Value.ValueKind == JsonValueKind.Array
                        ? ReadTagList(entry.Value) : entry.Value.ToString();
                return result;
            }
            if (property.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Invalid Proxmox tag policy property.");
            var value = property.GetString() ?? "";
            foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var i = part.IndexOf('=');
                if (i <= 0) throw new InvalidDataException("Invalid Proxmox tag policy property.");
                result[part[..i]] = part[(i + 1)..];
            }
            return result;
        }

        private static string ReadTagList(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? "";
            if (value.ValueKind == JsonValueKind.Null) return "";
            if (value.ValueKind != JsonValueKind.Array ||
                value.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                throw new InvalidDataException("Invalid Proxmox tag list.");
            return string.Join(';', value.EnumerateArray().Select(x => x.GetString()));
        }

        // Presence of a privilege is significant even when propagation is false.
        private async Task<HashSet<string>> ReadTagPermissionsAsync(ProxmoxCluster cluster,
            string endpoint, string path, CancellationToken ct)
        {
            using var response = await _ops.SendWithRefreshAsync(cluster, HttpMethod.Get,
                $"{endpoint}/access/permissions?path={Uri.EscapeDataString(path)}", null, ct);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var data = document.RootElement.GetProperty("data");
            if (data.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Proxmox effective permissions could not be verified.");
            if (!data.TryGetProperty(path, out var grants)) return new(StringComparer.Ordinal);
            if (grants.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Proxmox effective permissions could not be verified.");
            return grants.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        }

        public async Task<ProxmoxTagPolicy> GetVmTagPolicyAsync(string node, int clusterId,
            CancellationToken ct = default)
        {
            var (cluster, host) = await ResolveClusterAndHostAsync(node, ct, clusterId)
                ?? throw new InvalidOperationException("The Proxmox migration target is unavailable.");
            var endpoint = $"https://{host.HostAddress}:8006/api2/json";
            var grants = await ReadTagPermissionsAsync(cluster, endpoint, "/", ct);
            using var response = await _ops.SendWithRefreshAsync(cluster, HttpMethod.Get,
                $"{endpoint}/cluster/options", null, ct);
            response.EnsureSuccessStatusCode();
            using var options = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var data = options.RootElement.GetProperty("data");
            if (data.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Proxmox tag policy could not be verified.");
            var style = ReadTagProperties(data, "tag-style");
            var access = ReadTagProperties(data, "user-tag-access");
            bool sensitive = style.GetValueOrDefault("case-sensitive")?.ToLowerInvariant() is "1" or "true";
            bool alphabetical = style.GetValueOrDefault("ordering") != "config";
            string Canonical(string tag) => sensitive ? tag : tag.ToLowerInvariant();
            string[] ParseTags(string? value) => (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(ProxmoxVmTags.IsValid).Distinct(StringComparer.Ordinal).ToArray();
            var registered = ParseTags(data.TryGetProperty("registered-tags", out var registeredValue)
                ? ReadTagList(registeredValue) : null);
            // Sys.Modify grants visibility, not an override of the configured
            // user tag policy in BareProx. The API identity may be privileged
            // while the actual BareProx operator is not.
            bool fullPolicy = grants.Contains("Sys.Audit") || grants.Contains("Sys.Modify");
            var mode = fullPolicy ? access.GetValueOrDefault("user-allow", "free") : "restricted";
            if (mode is not ("free" or "existing" or "list" or "none" or "restricted"))
                throw new InvalidDataException("Unknown Proxmox user tag access mode.");
            var tags = new HashSet<string>(StringComparer.Ordinal);
            if (data.TryGetProperty("allowed-tags", out var allowed))
            {
                if (allowed.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Proxmox allowed tags could not be verified.");
                tags.UnionWith(ParseTags(ReadTagList(allowed)));
            }
            else
            {
                if (!fullPolicy) throw new InvalidDataException("Proxmox allowed tags could not be verified.");
                if (mode != "none") tags.UnionWith(ParseTags(access.GetValueOrDefault("user-allow-list")));
                if (mode is "existing" or "free")
                {
                    using var guests = await ReadCapabilityListAsync(cluster, host, "cluster/resources?type=vm", ct);
                    foreach (var guest in guests.RootElement.GetProperty("data").EnumerateArray())
                        tags.UnionWith(ParseTags(ReadString(guest, "tags")));
                }
            }
            // A privileged API catalog can also contain administrator-only
            // registered tags or tags outside the configured list. Do not
            // expose either through the BareProx user tag picker.
            tags.RemoveWhere(tag => registered.Any(r => Canonical(r) == Canonical(tag)));
            if (mode == "none") tags.Clear();
            if (mode == "list")
            {
                var permitted = ParseTags(access.GetValueOrDefault("user-allow-list"))
                    .Select(Canonical).ToHashSet(StringComparer.Ordinal);
                tags.RemoveWhere(tag => !permitted.Contains(Canonical(tag)));
            }
            var colors = new Dictionary<string, ProxmoxTagColor>(StringComparer.Ordinal);
            foreach (var entry in (style.GetValueOrDefault("color-map") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = entry.Split(':');
                if (parts.Length is < 2 or > 3 || !ProxmoxVmTags.IsValid(parts[0]) ||
                    !Regex.IsMatch(parts[1], @"\A[0-9a-fA-F]{6}\z") ||
                    (parts.Length == 3 && !Regex.IsMatch(parts[2], @"\A[0-9a-fA-F]{6}\z"))) continue;
                colors[Canonical(parts[0])] = new("#" + parts[1], parts.Length == 3 ? "#" + parts[2] : null);
            }
            return new(mode, mode == "free", sensitive, alphabetical,
                tags.OrderBy(t => t, StringComparer.Ordinal).ToArray(), registered, colors);
        }

        public async Task<string?> ValidateVmTagsAsync(string node, int clusterId, int vmid, string? tags,
            CancellationToken ct = default) =>
            (await ValidateVmTagsWithPolicyAsync(node, clusterId, vmid, tags, ct)).Requested;

        private async Task<(string? Requested, bool CaseSensitive)> ValidateVmTagsWithPolicyAsync(
            string node, int clusterId, int vmid, string? tags, CancellationToken ct)
        {
            var normalized = ProxmoxVmTags.Normalize(tags);
            if (normalized is null) return (null, false);
            if (vmid is < 100 or > 999999999) throw new InvalidDataException("A valid destination VMID is required for tags.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var token = deadline.Token;
            var policy = await GetVmTagPolicyAsync(node, clusterId, token);
            var requested = policy.Validate(normalized);
            var (cluster, host) = await ResolveClusterAndHostAsync(node, token, clusterId)
                ?? throw new InvalidOperationException("The Proxmox migration target is unavailable.");
            var grants = await ReadTagPermissionsAsync(cluster, $"https://{host.HostAddress}:8006/api2/json",
                $"/vms/{vmid}", token);
            if (!grants.Contains("VM.Config.Options"))
                throw new InvalidDataException("The configured Proxmox API identity lacks VM.Config.Options on the destination VMID.");
            return (requested, policy.CaseSensitive);
        }

        public async Task SetVmTagsAsync(string node, int clusterId, int vmid, string tags,
            CancellationToken ct = default)
        {
            if (vmid is < 100 or > 999999999) throw new ArgumentOutOfRangeException(nameof(vmid));
            var (requested, caseSensitive) = await ValidateVmTagsWithPolicyAsync(node, clusterId, vmid, tags, ct);
            if (requested is null) return;
            var (cluster, host) = await ResolveClusterAndHostAsync(node, ct, clusterId)
                ?? throw new InvalidOperationException("The Proxmox migration target is unavailable.");
            var destination = Uri.EscapeDataString(node);
            var url = $"https://{host.HostAddress}:8006/api2/json/nodes/{destination}/qemu/{vmid}/config";
            using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["tags"] = requested });
            using var response = await _ops.SendWithRefreshAsync(cluster, HttpMethod.Put, url, form, ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Proxmox rejected the requested VM tags (HTTP {(int)response.StatusCode}). Check the tag policy and VM.Config.Options for the configured Proxmox account.");

            using var readback = await _ops.SendWithRefreshAsync(cluster, HttpMethod.Get, url + "?current=1", null, ct);
            readback.EnsureSuccessStatusCode();
            using var config = JsonDocument.Parse(await readback.Content.ReadAsStringAsync(ct));
            var actual = ProxmoxVmTags.Normalize(ReadString(config.RootElement.GetProperty("data"), "tags"));
            // PVE checks the raw tag spelling for permissions before normalizing
            // it for storage. Verify the stored spelling under the observed policy.
            var expectedTags = requested.Split(';')
                .Select(tag => caseSensitive ? tag : tag.ToLowerInvariant());
            var actualTags = (actual ?? "").Split(';');
            if (!expectedTags.ToHashSet(StringComparer.Ordinal).SetEquals(actualTags))
                throw new InvalidDataException("Proxmox did not retain the requested VM tags.");
        }

        private async Task<MigrationCapabilityInventory.NetworkOptions> InspectNetworkAsync(
            ProxmoxCluster cluster, ProxmoxHost host, CancellationToken ct)
        {
            var node = Uri.EscapeDataString(string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname);
            using var networks = await ReadCapabilityListAsync(cluster, host, $"nodes/{node}/network", ct);
            var bridges = networks.RootElement.GetProperty("data").EnumerateArray()
                .Where(x => ReadString(x, "type") == "bridge").Select(x => ReadString(x, "iface"))
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList();
            var vlans = new HashSet<int>();
            // Some Proxmox installations do not expose the optional SDN endpoint.
            using var vnets = await ReadCapabilityListAsync(cluster, host, "cluster/sdn/vnets", ct, optional: true);
            foreach (var vnet in vnets.RootElement.GetProperty("data").EnumerateArray())
            {
                if (ReadString(vnet, "vnet") is { Length: > 0 } name)
                    bridges.Add(name + " (SDN)");
                if (vnet.TryGetProperty("tag", out var value) && int.TryParse(value.ToString(), out var tag))
                    vlans.Add(tag);
            }
            return new(bridges.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Select(x => new BridgeOption(x)).ToArray(),
                vlans.OrderBy(x => x).Select(x => new VlanOption(x.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray());
        }

        private async Task<JsonDocument> ReadCapabilityListAsync(ProxmoxCluster cluster, ProxmoxHost host,
            string route, CancellationToken ct, bool optional = false)
        {
            using var response = await _ops.SendWithRefreshAsync(cluster, HttpMethod.Get,
                $"https://{host.HostAddress}:8006/api2/json/{route}", null, ct);
            if (optional && response.StatusCode is (System.Net.HttpStatusCode.NotFound or
                System.Net.HttpStatusCode.NotImplemented or System.Net.HttpStatusCode.Forbidden))
                return JsonDocument.Parse("""{"data":[]}""");
            response.EnsureSuccessStatusCode();
            var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                return document;
            document.Dispose();
            throw new InvalidDataException("Proxmox returned an invalid capability list.");
        }

        private static string? ReadString(JsonElement entry, string name) =>
            entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;

        private static string CapabilityIdentity(ProxmoxCluster cluster, int? hostId = null)
        {
            return MigrationCapabilityInventory.Identity(new { cluster.Name, HostId = hostId,
                Hosts = cluster.Hosts.OrderBy(x => x.Id).Select(x => new { x.Id, x.Hostname, x.HostAddress }) });
        }

        // GET /api2/json/nodes/{node}/storage/{storage}/content/{volume}
        // Display only (disk size= in VM configs); any failure returns null.
        public async Task<long?> GetVolumeVirtualSizeAsync(string node, string storage, string volid,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(storage) || string.IsNullOrWhiteSpace(volid) ||
                !volid.StartsWith(storage + ":", StringComparison.Ordinal))
                return null;
            try
            {
                var resolved = await ResolveClusterAndHostAsync(node, ct);
                if (resolved == null) return null;
                var (cluster, host) = resolved.Value;
                var url =
                    $"https://{host.HostAddress}:8006/api2/json/nodes/{host.Hostname}/storage/{Uri.EscapeDataString(storage)}/content/{Uri.EscapeDataString(volid)}";
                var resp = await _ops.SendWithRefreshAsync(cluster, HttpMethod.Get, url, null, ct);
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("data", out var data) ||
                    data.ValueKind != JsonValueKind.Object ||
                    !data.TryGetProperty("size", out var size))
                    return null;
                long bytes;
                if (size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out bytes)) { }
                else if (size.ValueKind == JsonValueKind.String && long.TryParse(size.GetString(), out bytes)) { }
                else return null;
                return bytes > 0 ? bytes : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Display only: never let a size lookup fail a migration.
                return null;
            }
        }

        private async Task<IsoOption[]> InspectVirtioIsosAsync(ProxmoxCluster cluster, ProxmoxHost host,
            CancellationToken ct)
        {
            var node = Uri.EscapeDataString(string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname);
            using var storages = await ReadCapabilityListAsync(cluster, host, $"nodes/{node}/storage", ct);
            var newest = new Dictionary<string, (long Created, IsoOption Option)>(StringComparer.OrdinalIgnoreCase);
            foreach (var storage in storages.RootElement.GetProperty("data").EnumerateArray())
            {
                string? id = ReadString(storage, "storage");
                var content = ReadString(storage, "content");
                if (string.IsNullOrWhiteSpace(id) ||
                    (content is not null && !content.Split(',', StringSplitOptions.TrimEntries).Contains("iso", StringComparer.OrdinalIgnoreCase)))
                    continue;
                if (storage.TryGetProperty("active", out var active) && active.ToString() == "0")
                    continue;
                using var items = await ReadCapabilityListAsync(cluster, host,
                    $"nodes/{node}/storage/{Uri.EscapeDataString(id)}/content?content=iso", ct);
                foreach (var item in items.RootElement.GetProperty("data").EnumerateArray())
                {
                    var volumeId = ReadString(item, "volid") ?? ReadString(item, "volId") ?? ReadString(item, "volume");
                    var name = ReadString(item, "name");
                    if (string.IsNullOrWhiteSpace(name) && volumeId is not null)
                        name = volumeId[(volumeId.LastIndexOf('/') + 1)..];
                    if (string.IsNullOrWhiteSpace(name) || !name.StartsWith("virtio", StringComparison.OrdinalIgnoreCase) ||
                        !name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                        continue;
                    long created = item.TryGetProperty("ctime", out var time) && long.TryParse(time.ToString(), out var parsed)
                        ? parsed : 0;
                    if (!newest.TryGetValue(name, out var current) || created > current.Created)
                        newest[name] = (created, new IsoOption(volumeId ?? $"{id}:iso/{name}", $"{id}:{name}"));
                }
            }
            return newest.Values.OrderByDescending(x => x.Created)
                .ThenBy(x => x.Option.Label, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Option).ToArray();
        }

        public async Task<bool> HasHaAsync(string node, int clusterId, CancellationToken ct = default)
        {
            var (cluster, host) = await ResolveClusterAndHostAsync(node, ct, clusterId)
                ?? throw new InvalidOperationException("Queued HA target is unavailable.");
            return await _capabilities.GetHaAsync(clusterId, CapabilityIdentity(cluster),
                token => InspectHaAsync(cluster, host, token), ct);
        }

        private async Task<bool> InspectHaAsync(ProxmoxCluster cluster, ProxmoxHost host, CancellationToken ct)
        {
            using var status = await ReadCapabilityListAsync(cluster, host, "cluster/status", ct);
            var entries = status.RootElement.GetProperty("data");
            if (!entries.EnumerateArray().Any(x =>
                ReadString(x, "type") == "cluster" && x.TryGetProperty("quorate", out var quorum) &&
                quorum.ValueKind == JsonValueKind.Number && quorum.GetInt32() == 1))
                return false;
            using var resources = await ReadCapabilityListAsync(cluster, host, "cluster/ha/resources", ct);
            return true;
        }

        public async Task EnableHaAsync(string node, int clusterId, int vmid, CancellationToken ct = default)
        {
            if (vmid < 100)
                throw new ArgumentOutOfRangeException(nameof(vmid));
            var (cluster, host) = await ResolveClusterAndHostAsync(node, ct, clusterId)
                ?? throw new InvalidOperationException("Queued HA target is unavailable.");
            // HA enrollment changes live state and requires current quorum.
            if (!await InspectHaAsync(cluster, host, ct))
                throw new InvalidOperationException("Proxmox HA is not available on the queued cluster.");
            using var ssh = new SshClient(host.HostAddress, cluster.Username.Split('@')[0], _enc.Decrypt(cluster.PasswordHash));
            ssh.Connect();
            string Run(string command)
            {
                ct.ThrowIfCancellationRequested();
                using var cmd = ssh.CreateCommand(command);
                cmd.CommandTimeout = TimeSpan.FromSeconds(30);
                var text = cmd.Execute();
                ct.ThrowIfCancellationRequested();
                if (cmd.ExitStatus != 0) throw new InvalidOperationException("Proxmox HA command did not succeed; inspect HA configuration before recovery.");
                return text;
            }
            if (Run("qm status " + vmid).Trim() != "status: running")
                throw new InvalidOperationException("HA registration requires the migrated target to be running.");
            bool Registered()
            {
                using var doc = JsonDocument.Parse(Run("pvesh get /cluster/ha/resources --output-format json"));
                var matches = doc.RootElement.EnumerateArray().Where(x => x.GetProperty("sid").GetString() == "vm:" + vmid).ToArray();
                if (matches.Length == 0) return false;
                if (matches.Length != 1 || matches[0].GetProperty("state").GetString() != "started")
                    throw new InvalidOperationException("Existing HA resource differs from requested state; BareProx will not overwrite it.");
                return true;
            }
            if (Registered()) return;
            // Exactly one write. No retry after a transport timeout or
            // uncertain result; the queue journal retains the original intent.
            Run("ha-manager add vm:" + vmid + " --state started");
            if (!Registered()) throw new InvalidOperationException("HA registration could not be read back.");
        }


        /// <summary>Resolve cluster+host by node string (matches Hostname or HostAddress). Returns null if not found.</summary>
        private async Task<(ProxmoxCluster Cluster, ProxmoxHost Host)?> ResolveClusterAndHostAsync(string node, CancellationToken ct, int? expectedClusterId = null)
        {
            var clusters = await _helpers.LoadAllClustersAsync(ct);
            foreach (var c in clusters.Where(c => !expectedClusterId.HasValue || c.Id == expectedClusterId.Value))
            {
                var h = c.Hosts.FirstOrDefault(x =>
                    string.Equals(x.Hostname, node, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(x.HostAddress, node, StringComparison.OrdinalIgnoreCase));
                if (h != null) return (c, h);
            }
            return null;
        }

        /// <summary>
        /// Returns SSH connection tuple (cluster, host, sshUser, sshPass) for the specified node.
        /// Throws if node cannot be resolved.
        /// </summary>
        private async Task<(ProxmoxCluster Cluster, ProxmoxHost Host, string SshUser, string SshPass)> GetSshTargetAsync(string node, CancellationToken ct)
        {
            var resolved = await ResolveClusterAndHostAsync(node, ct)
                ?? throw new InvalidOperationException($"Node '{node}' not found in any configured cluster.");

            var (cluster, host) = resolved;
            var sshUser = cluster.Username.Split('@')[0];
            var sshPass = _enc.Decrypt(cluster.PasswordHash);
            return (cluster, host, sshUser, sshPass);
        }

        private static void ExecOrThrow(SshClient ssh, string command)
        {
            using var cmd = ssh.CreateCommand(command);
            cmd.CommandTimeout = TimeSpan.FromMinutes(2);
            var _ = cmd.Execute();
            if (cmd.ExitStatus != 0)
                throw new ProxmoxSshException(cmd.CommandText, cmd.ExitStatus, cmd.Error);
        }

        private static string ToPosix(string p) => (p ?? "").Replace('\\', '/');

        private static string GetDirPosix(string p)
        {
            p = ToPosix(p);
            var i = p.LastIndexOf('/');
            if (i < 0) return "/";
            return i == 0 ? "/" : p[..i];
        }

        private static string EscapeBash(string s) => "'" + (s ?? string.Empty).Replace("'", "'\"'\"'") + "'";
    }
}

