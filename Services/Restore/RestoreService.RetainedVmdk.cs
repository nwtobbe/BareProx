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

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BareProx.Models;
using BareProx.Services.Proxmox.Helpers;
using Renci.SshNet;

namespace BareProx.Services.Restore;

public partial class RestoreService
{
    /// <summary>
    /// For secondary or FlexGroup restore, keep the mounted FlexClone and
    /// relocate flat extents ONLY inside that clone. Never register a VM
    /// whose descriptor still references the original datastore. Replacing
    /// a VM changes its config under a lock, rather than destroying its
    /// original disks with qm destroy.
    /// </summary>
    private async Task<int?> TryRestoreRetainedCloneAsync(IServiceProvider services,
        BackupRecord backup, RestoreFormViewModel model, ProxmoxCluster cluster,
        ProxmoxHost host, ProxmoxHost? originalHost, string cloneStorage, string cloneUuid, int jobId,
        Action markReplacementStarted, Func<string, string, Task> log, CancellationToken ct)
    {
        if (!RetainedVmdkBackupLayout.HasVmdk(backup.ConfigurationJson))
            return null;
        var refs = RetainedVmdkBackupLayout.ReadDisks(backup.ConfigurationJson, backup.VMID);
        var storage = refs.Select(d => d.Storage).Distinct(StringComparer.Ordinal).Single();
        var mounts = await services.GetRequiredService<INetappVolumeService>()
            .GetVolumesWithMountInfoByUuidAsync(model.ControllerId, cloneUuid, ct);
        using var ssh = new SshClient(host.HostAddress, cluster.Username.Split('@')[0],
            services.GetRequiredService<IEncryptionService>().Decrypt(cluster.PasswordHash));
        await ssh.ConnectAsync(ct);
        if (!string.Equals(await RunRestoreCommandAsync(ssh, "hostname -s", ct), host.Hostname,
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Restore SSH host differs from the selected node.");
        var first = refs[0];
        var path = await RunRestoreCommandAsync(ssh,
            $"pvesm path {QuoteRestoreArg($"{cloneStorage}:{backup.VMID}/{first.Name}")}", ct);
        var suffix = $"/images/{backup.VMID}/{first.Name}";
        if (!path.StartsWith('/') || !path.EndsWith(suffix, StringComparison.Ordinal))
            throw new InvalidDataException("The cloned datastore does not resolve to its image directory.");
        var root = path[..^suffix.Length];
        await RequireRestoreMountAsync(ssh, root, mounts, ct);
        // Keep-VMDKs uses /mnt/pve/<storage> when writing the absolute
        // extent. Interpret that saved path within the clone, not the live
        // mount (which might not even exist on a secondary restore node).
        var originalRoot = "/mnt/pve/" + storage;
        var flats = await RetainedVmdkBackupLayout.InspectAsync(ssh, root, root,
            originalRoot, backup.ConfigurationJson, backup.VMID, storage, ct);
        if (flats.Length == 0) return null;
        if (model.RollbackSnapshot)
            throw new InvalidOperationException("Retained VMDK backups have no Proxmox snapshot to roll back.");

        bool originalId = model.RestoreType == RestoreType.ReplaceOriginal;
        bool replacing = originalId && !model.OriginalVmMissing;
        // The cloned disks are accessible on the chosen target; the old
        // VM's configuration lock must be acquired on its live owner.
        using var ownerSsh = replacing && originalHost != null && originalHost.Id != host.Id
            ? await ConnectRestoreHaAsync(services, cluster, originalHost, ct) : null;
        var configSsh = ownerSsh ?? ssh;
        string originalConfigBytes = "";
        int vmid = originalId ? backup.VMID : await GetRestoreVmidAsync(ssh, ct, model.NewVmId);
        await RequireRestoreVmidUnclaimedAsync(services, cluster.Id, vmid, jobId, ct);
        var sourceDir = $"{root}/images/{backup.VMID}";
        var destination = $"{root}/images/{vmid}";
        var stage = $"{root}/images/.bareprox-retained-{jobId}-{Guid.NewGuid():N}";
        var stagedFiles = $"{stage}/files";
        var conf = $"/etc/pve/nodes/{(originalHost ?? host).Hostname}/qemu-server/{vmid}.conf";
        var savedConfig = $"{stage}/original.conf";
        var files = new Dictionary<string, (string Destination, long Size)>(StringComparer.Ordinal);
        foreach (var disk in refs)
        {
            if (!Regex.IsMatch(disk.Name, $@"(^|-)vm-{backup.VMID}-", RegexOptions.CultureInvariant))
                throw new InvalidDataException("The retained VM has a disk outside its owned image filename set.");
            var name = Regex.Replace(disk.Name, $@"(^|-)vm-{backup.VMID}-", $"$1vm-{vmid}-");
            files.Add(disk.Name, (name, await RetainedVmdkBackupLayout.RequireFileAsync(
                ssh, root, $"{sourceDir}/{disk.Name}", ct)));
        }
        var extraNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var flat in flats)
        {
            var name = files[flat.Descriptor].Destination[..^5] + "-flat.vmdk";
            if (files.Values.Any(f => f.Destination == name) || extraNames.ContainsValue(name))
                throw new InvalidDataException("The restored VMDK extent filename collides with another disk.");
            extraNames.Add(flat.Descriptor, name);
        }
        if (vmid != backup.VMID)
            await RunRestoreCommandAsync(ssh,
                $"test ! -e {QuoteRestoreArg(destination)} && test ! -L {QuoteRestoreArg(destination)}", ct);

        var helpers = services.GetRequiredService<IProxmoxHelpersService>();
        var sections = ReadRestoreConfig(backup.ConfigurationJson, helpers);
        var backupMeta = sections[0].Settings.GetValueOrDefault("meta") ?? "";
        var savedGuestUid = ReadRestoreGuestUid(backupMeta);
        var restoredConfig = BuildFileRestoreConfig(sections, model, vmid, backup.VMID, files, cloneStorage);
        await RunRestoreCommandAsync(ssh,
            $"umask 077; mkdir -- {QuoteRestoreArg(stage)} && mkdir -- {QuoteRestoreArg(stagedFiles)}", ct);
        await log("Info", $"Preparing retained VMDK files inside FlexClone '{cloneStorage}' for VMID {vmid}.");

        // This operation is a same-volume metadata rename, not a disk copy.
        // Every source and target is inside the verified clone mount.
        async Task MoveAsync(string from, string to)
        {
            await RetainedVmdkBackupLayout.RequireFileAsync(ssh, root, from, ct);
            await RunRestoreCommandAsync(ssh,
                $"test ! -e {QuoteRestoreArg(to)} && test ! -L {QuoteRestoreArg(to)} && " +
                $"mv -nT -- {QuoteRestoreArg(from)} {QuoteRestoreArg(to)} && test ! -e {QuoteRestoreArg(from)}", ct);
        }

        foreach (var (name, target) in files)
            await MoveAsync($"{sourceDir}/{name}", $"{stagedFiles}/{target.Destination}");
        foreach (var flat in flats)
        {
            var name = extraNames[flat.Descriptor];
            var extentPath = $"{stagedFiles}/{name}";
            await MoveAsync($"{root}/{flat.RelativeExtent}", extentPath);
            var descriptorPath = $"{stagedFiles}/{files[flat.Descriptor].Destination}";
            var rewritten = RetainedVmdkBackupLayout.Rewrite(flat, name);
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(rewritten));
            await RunRestoreCommandAsync(ssh,
                $"printf %s {QuoteRestoreArg(encoded)} | base64 -d > {QuoteRestoreArg(descriptorPath)}", ct);
            if (await RetainedVmdkBackupLayout.RequireFileAsync(ssh, root, extentPath, ct) != flat.Bytes)
                throw new InvalidDataException("The relocated VMDK extent length changed.");
            using var image = JsonDocument.Parse(await RunRestoreCommandAsync(ssh,
                $"qemu-img info -f vmdk --output=json -- {QuoteRestoreArg(descriptorPath)}", ct));
            var data = image.RootElement.GetProperty("format-specific").GetProperty("data");
            var extents = data.GetProperty("extents");
            if (image.RootElement.TryGetProperty("backing-filename", out _) ||
                image.RootElement.GetProperty("virtual-size").GetInt64() != flat.Bytes ||
                extents.GetArrayLength() != 1 ||
                extents[0].GetProperty("filename").GetString() != extentPath)
                throw new InvalidDataException("The restored VMDK does not resolve solely to its relocated extent.");
        }
        var ordinary = files.Where(f => !extraNames.ContainsKey(f.Key))
            .ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
        await VerifyRestoreBackingFilesAsync(ssh, ordinary, stagedFiles, $"{originalRoot}/images/{backup.VMID}", ct);
        await RequireRestoreMountAsync(ssh, root, mounts, ct);

        await RequireRestoreVmidUnclaimedAsync(services, cluster.Id, vmid, jobId, ct);
        // Publish inside the clone first; no live original VM or its disks
        // have been touched at this point.
        if (vmid != backup.VMID)
        {
            await RunRestoreCommandAsync(ssh,
                $"mv -nT -- {QuoteRestoreArg(stagedFiles)} {QuoteRestoreArg(destination)} && test ! -d {QuoteRestoreArg(stagedFiles)}", ct);
        }
        else
        {
            foreach (var name in files.Values.Select(f => f.Destination).Concat(extraNames.Values))
                await MoveAsync($"{stagedFiles}/{name}", $"{destination}/{name}");
        }

        // Reserve or lock exactly the requested VMID. In-place restore
        // never calls the legacy destructive VM removal path.
        if (originalId && await OriginalVmExistsAndMatchesAsync(services, cluster, originalHost ?? host, backup, ct) != replacing)
            throw new InvalidOperationException("Original VM ownership changed during FlexClone staging.");
        await RequireRestoreVmidUnclaimedAsync(services, cluster.Id, vmid, jobId, ct);
        string reservationBytes = "";
        if (replacing)
        {
            await RequireRestoreHaStoppedAsync(configSsh, vmid, ct);
            if (await RunRestoreCommandAsync(configSsh, $"qm status {vmid}", ct) != "status: stopped")
                await RunRestoreCommandAsync(configSsh, $"qm shutdown {vmid} --timeout 120", ct);
            const string acquire = """
                my ($id, $mode, $uid) = @ARGV;
                PVE::QemuConfig->lock_config($id, sub {
                    my $conf = PVE::QemuConfig->load_config($id);
                    if ($mode && length($uid)) {
                        require PVE::GuestIdentity;
                        my $current = PVE::GuestIdentity::parse_identity_from_raw_config(
                            PVE::Tools::file_get_contents(PVE::QemuConfig->config_file($id)));
                        die "Guest UID mismatch; replacement refused\n" unless $current && $current->{uid} eq $uid;
                    }
                    PVE::QemuConfig->check_lock($conf);
                    die "VM is running\n" if PVE::QemuServer::check_running($id);
                    $conf->{lock} = 'create';
                    PVE::QemuConfig->write_config($id, $conf);
                });
                """;
            await RunRestoreCommandAsync(configSsh,
                $"perl -MPVE::QemuConfig -MPVE::QemuServer -MPVE::Tools -e {QuoteRestoreArg(acquire)} -- {vmid} {(model.UseGuestIdentity ? 1 : 0)} {QuoteRestoreArg(savedGuestUid ?? "")}", ct);
            try
            {
                await RunRestoreCommandAsync(ssh,
                    $"cp -- {QuoteRestoreArg(conf)} {QuoteRestoreArg(savedConfig)}", ct);
                originalConfigBytes = await RunRestoreCommandAsync(ssh, $"base64 -w0 -- {QuoteRestoreArg(savedConfig)}", ct);
                if (string.IsNullOrWhiteSpace(originalConfigBytes))
                    throw new InvalidOperationException("Could not read the saved original configuration.");
                if (ownerSsh != null)
                    await RequireRestoreConfigDestinationAsync(ssh, host, vmid, ct);
                await RequireRestoreVmidUnclaimedAsync(services, cluster.Id, vmid, jobId, ct);
            }
            catch
            {
                // We acquired this existing VM's lock, but have not yet
                // installed any restored configuration. Release it before
                // the outer HA recovery attempts to resume the original VM.
                try
                {
                    using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await RunRestoreCommandAsync(configSsh, $"qm unlock {vmid}", recovery.Token);
                }
                catch (Exception unlockError)
                {
                    await log("Warning", $"Could not release VM {vmid}'s pre-publication restore lock: {unlockError.Message}");
                }
                throw;
            }
        }
        else
        {
            reservationBytes = await ReserveRestoreConfigAsync(ssh, vmid, model.UseGuestIdentity, ct);
        }

        // Retain clone and lock on an uncertain publication. Original data
        // remains untouched and the pre-replacement config is preserved.
        const string install = RestoreIdentityFunctions + "\n" + """
            my ($id, $raw, $original, $target, $reservation, $mode, $backup_meta, $adopt) = @ARGV;
            PVE::QemuConfig->lock_config($id, sub {
                my $conf = PVE::QemuConfig->load_config($id);
                die "VM restore lock is missing\n" if ($conf->{lock} // '') ne 'create';
                die "VM is running\n" if PVE::QemuServer::check_running($id);
                my $path = PVE::QemuConfig->config_file($id);
                my $current = PVE::Tools::file_get_contents($path);
                die "VM config changed before publication\n"
                    if length($original) && $current ne MIME::Base64::decode_base64($original);
                die "Unexpected reserved configuration\n"
                    if !length($original) && $current ne MIME::Base64::decode_base64($reservation);
                my ($restored, $assigned, $uid) = bp_identity_config(
                    MIME::Base64::decode_base64($raw), $current, $mode, $backup_meta, length($original), $target);
                my $target_path = "/etc/pve/nodes/$target/qemu-server/$id.conf";
                die "Target configuration already exists or target node is unavailable\n"
                    if length($target) && (-e $target_path || -l $target_path || !-d "/etc/pve/nodes/$target/qemu-server");
                PVE::Tools::file_set_contents($path, $restored);
                bp_adopt_restore_uid($id, $mode, $adopt, $assigned, $uid);
                if (length($target)) {
                    die "Target config appeared during restore\n" if -e $target_path || -l $target_path;
                    rename($path, $target_path) or die "Could not transfer locked restored config: $!\n";
                }
            });
            """;
        // Existing-VM ownership was rechecked immediately after saving the
        // locked config above; new-VM ownership is checked after reservation.
        if (!replacing)
            await RequireRestoreVmidUnclaimedAsync(services, cluster.Id, vmid, jobId, ct);
        if (replacing) markReplacementStarted();
        var identityOutcome = await RunRestoreCommandAsync(configSsh,
            $"perl -MPVE::QemuConfig -MPVE::QemuServer -MPVE::Tools -MMIME::Base64 -e {QuoteRestoreArg(install)} -- " +
            $"{vmid} {QuoteRestoreArg(Convert.ToBase64String(Encoding.UTF8.GetBytes(restoredConfig)))} " +
            QuoteRestoreArg(originalConfigBytes) + " " + QuoteRestoreArg(ownerSsh != null ? host.Hostname! : "") + " " +
            QuoteRestoreArg(reservationBytes) + $" {(model.UseGuestIdentity ? 1 : 0)} " +
            QuoteRestoreArg(backupMeta) + $" {(originalId && !replacing ? 1 : 0)}", ct);
        if (!string.IsNullOrWhiteSpace(identityOutcome))
            await log("Info", identityOutcome);
        // Recheck final relative extent resolution before releasing the VM lock.
        foreach (var flat in flats)
        {
            var descriptorPath = $"{destination}/{files[flat.Descriptor].Destination}";
            var extentPath = $"{destination}/{extraNames[flat.Descriptor]}";
            using var image = JsonDocument.Parse(await RunRestoreCommandAsync(ssh,
                $"qemu-img info -f vmdk --output=json -- {QuoteRestoreArg(descriptorPath)}", ct));
            var extents = image.RootElement.GetProperty("format-specific").GetProperty("data").GetProperty("extents");
            if (extents.GetArrayLength() != 1 || extents[0].GetProperty("filename").GetString() != extentPath ||
                image.RootElement.TryGetProperty("backing-filename", out _) ||
                image.RootElement.GetProperty("virtual-size").GetInt64() != flat.Bytes)
                throw new InvalidDataException("Published VMDK extent verification failed; keep the restore lock for review.");
        }
        await RequireRestoredConfigOwnerAsync(ssh, host, vmid, ct);
        await RunRestoreCommandAsync(ssh, $"qm config {vmid} >/dev/null && qm unlock {vmid}", ct);
        await log("Info", $"Restored VMDK descriptors and flat extents under '{destination}'. Original live disk data was not removed.");
        return vmid;
    }
}
