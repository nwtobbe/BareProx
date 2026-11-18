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


using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Netapp;
using BareProx.Services.Proxmox.Helpers;
using BareProx.Services.Proxmox.Ops;
using BareProx.Services.Proxmox.Snapshots;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;

namespace BareProx.Services.Restore;

public partial class RestoreService
{
    private static readonly Regex RestoreDiskKey = new(
        @"^(?:(?:ide|sata|scsi|virtio|efidisk|tpmstate|unused)\d+|vmstate)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed record FileRestoreOutcome(int Vmid, bool RestoredRaw);

    private async Task<FileRestoreOutcome?> TryRestorePrimaryFilesAsync(
        IServiceProvider services, ApplicationDbContext db, BackupRecord backup,
        RestoreFormViewModel model, ProxmoxCluster cluster, ProxmoxHost host, ProxmoxHost? originalHost, int jobId,
        Action markReplacementStarted, Func<string, string, Task> log, CancellationToken ct)
    {
        if (string.Equals(model.Target, "Secondary", StringComparison.OrdinalIgnoreCase))
            return null;

        if (model.SnapshotName != backup.SnapshotName || model.VolumeName != backup.StorageName ||
            (backup.ControllerId > 0 && model.ControllerId != backup.ControllerId))
            throw new InvalidOperationException("The selected primary source does not match the backup record.");

        var controller = await db.NetappControllers.AsNoTracking()
            .SingleAsync(c => c.Id == model.ControllerId, ct);
        using var ontap = services.GetRequiredService<INetappAuthService>()
            .CreateAuthenticatedClient(controller, out var baseUrl);
        ontap.BaseAddress = new Uri(baseUrl);

        const string fields = "uuid,name,style,type,state,clone.is_flexclone";
        var volumePath = Guid.TryParse(backup.VolumeUuid, out var recordedVolume) && recordedVolume != Guid.Empty
            ? $"storage/volumes/{recordedVolume:D}?fields={fields}"
            : $"storage/volumes?name={Uri.EscapeDataString(backup.StorageName)}&fields={fields}&max_records=2";
        using var volume = await ReadOntapAsync(ontap, volumePath, ct);
        var details = volume.RootElement;
        if (details.TryGetProperty("records", out var records))
        {
            if (records.GetArrayLength() != 1 || details.TryGetProperty("_links", out var links) &&
                links.TryGetProperty("next", out _))
                throw new InvalidOperationException("The primary backup volume could not be resolved uniquely.");
            details = records[0];
        }

        var volumeId = details.GetProperty("uuid").GetGuid();
        if (volumeId == Guid.Empty || (recordedVolume != Guid.Empty && volumeId != recordedVolume) ||
            details.GetProperty("name").GetString() != backup.StorageName)
            throw new InvalidOperationException("ONTAP returned a different primary volume than the backup record.");

        var style = details.GetProperty("style").GetString();
        if (style == "flexgroup" ||
            (style == "flexvol" && details.TryGetProperty("clone", out var clone) &&
                clone.TryGetProperty("is_flexclone", out var isClone) && isClone.GetBoolean()))
            return null;
        if (style != "flexvol" || details.GetProperty("type").GetString() != "rw" ||
            details.GetProperty("state").GetString() != "online")
            throw new InvalidOperationException("File restore requires a verified online read/write primary FlexVol.");

        if (backup.ControllerId <= 0)
        {
            var mappings = await db.SelectedNetappVolumes.AsNoTracking()
                .Where(v => v.Disabled != true && v.VolumeName == backup.StorageName)
                .Select(v => new { v.NetappControllerId, v.Uuid })
                .Distinct().OrderBy(v => v.NetappControllerId).ThenBy(v => v.Uuid).Take(2).ToListAsync(ct);
            if (mappings.Count != 1 || mappings[0].NetappControllerId != model.ControllerId ||
                !Guid.TryParse(mappings[0].Uuid, out var mapped) || mapped != volumeId)
                throw new InvalidOperationException("This older backup lacks a unique configured primary volume mapping.");
        }

        if (!cluster.Hosts.Any(h => string.Equals(h.Hostname, backup.HostName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The selected Proxmox cluster does not contain the backup's original node.");
        if (!IsSafeFileName(backup.SnapshotName))
            throw new InvalidOperationException("The saved snapshot name cannot be used as a file path.");

        var snapshotPath = $"storage/volumes/{volumeId:D}/snapshots?name={Uri.EscapeDataString(backup.SnapshotName)}&fields=uuid,name";
        var snapshotId = await ReadRestoreSnapshotAsync(ontap, snapshotPath, backup.SnapshotName, ct);
        var mounts = await services.GetRequiredService<INetappVolumeService>()
            .GetVolumesWithMountInfoByUuidAsync(model.ControllerId, volumeId.ToString("D"), ct);

        using var targetSsh = await ConnectRestoreHaAsync(services, cluster, host, ct);
        // The original owner must hold the local VM lock. The same primary
        // NFS volume must be verified on both nodes for cross-node publication.
        using var ownerSsh = originalHost != null && originalHost.Id != host.Id
            ? await ConnectRestoreHaAsync(services, cluster, originalHost, ct) : null;
        var ssh = ownerSsh ?? targetSsh;

        var helpers = services.GetRequiredService<IProxmoxHelpersService>();
        var sections = ReadRestoreConfig(backup.ConfigurationJson, helpers);
        var savedVolumes = sections.SelectMany(section => ReadRestoreVolumes(section.Settings, backup.VMID)).Distinct().ToArray();
        var storageIds = savedVolumes.Select(v => v.Storage).Distinct(StringComparer.Ordinal).ToArray();
        if (storageIds.Length != 1)
            throw new InvalidOperationException("The selected backup must contain all VM disks on one verified NFS storage.");
        var storage = storageIds[0];

        var first = savedVolumes[0];
        var path = await RunRestoreCommandAsync(ssh, $"pvesm path {QuoteRestoreArg(first.Id)}", ct);
        var suffix = $"/images/{backup.VMID}/{first.FileName}";
        if (!path.StartsWith('/') || !path.EndsWith(suffix, StringComparison.Ordinal))
            throw new InvalidOperationException("Proxmox did not resolve the backup disk to its VM image directory.");
        var root = path[..^suffix.Length];
        await RequireRestoreMountAsync(ssh, root, mounts, ct);
        if (ownerSsh != null)
        {
            var targetPath = await RunRestoreCommandAsync(targetSsh, $"pvesm path {QuoteRestoreArg(first.Id)}", ct);
            if (targetPath != path)
                throw new InvalidOperationException("Primary storage resolves to different paths on the live and selected nodes.");
            await RequireRestoreMountAsync(targetSsh, root, mounts, ct);
        }

        // When the original VM is absent, reuse its original ID but take the
        // create-and-lock path (never the destructive Replace path).
        var keepingOriginalId = model.RestoreType == RestoreType.ReplaceOriginal;
        var replacing = keepingOriginalId && !model.OriginalVmMissing;
        int vmid = keepingOriginalId ? backup.VMID : await GetRestoreVmidAsync(ssh, ct, model.NewVmId);
        await RequireRestoreVmidUnclaimedAsync(services, cluster.Id, vmid, jobId, ct);
        var source = $"{root}/.snapshot/{backup.SnapshotName}/images/{backup.VMID}";
        var destination = $"{root}/images/{vmid}";
        var conf = $"/etc/pve/qemu-server/{vmid}.conf";
        var stageName = $".bareprox-restore-{jobId}-{Guid.NewGuid():N}";
        var stage = $"{root}/images/{stageName}";
        var stagedFiles = $"{stage}/files";
        var previous = $"{stage}/original";

        // NUL framing preserves filenames containing whitespace or line breaks.
        // Do not reject unrelated regular files (e.g. NFS temporary files) before
        // deciding whether they belong to the restore set.
        var snapshotFiles = await RunRestoreCommandAsync(ssh,
            $"test \"$(realpath -e -- {QuoteRestoreArg(source)})\" = {QuoteRestoreArg(source)} || " +
            "{ echo 'The VM image directory in the selected ONTAP snapshot is not accessible over NFS.' >&2; exit 1; }; " +
            $"find {QuoteRestoreArg(source)} -mindepth 1 -maxdepth 1 -type f -printf '%f\\0%s\\0'", ct, trimOutput: false);
        var fieldsOnDisk = snapshotFiles.Split('\0');
        if (fieldsOnDisk.Length % 2 != 1 || fieldsOnDisk[^1] != "")
            throw new InvalidDataException("The snapshot file inventory is incomplete or malformed.");
        var files = new Dictionary<string, (string Destination, long Size)>(StringComparer.Ordinal);
        var configuredNames = savedVolumes.Select(v => v.FileName).ToHashSet(StringComparer.Ordinal);
        for (int i = 0; i < fieldsOnDisk.Length - 1; i += 2)
        {
            var fileName = fieldsOnDisk[i];
            if (fileName.StartsWith($"base-{backup.VMID}-", StringComparison.Ordinal))
                throw new InvalidOperationException($"File restore of a Proxmox base image is unsupported: {JsonSerializer.Serialize(fileName)}.");
            var ownedName = Regex.IsMatch(fileName, $@"(^|-)vm-{backup.VMID}-", RegexOptions.CultureInvariant);
            if (!ownedName && !configuredNames.Contains(fileName))
                continue;
            if (!ownedName || !IsSafeFileName(fileName) ||
                !long.TryParse(fieldsOnDisk[i + 1], out var size) || size < 0)
                throw new InvalidOperationException($"The snapshot contains an unsupported VM image filename or size: {JsonSerializer.Serialize(fileName)}.");
            var newName = Regex.Replace(fileName, $@"(^|-)vm-{backup.VMID}-", $"$1vm-{vmid}-");
            files.Add(fileName, (newName, size));
        }
        var missing = savedVolumes.Select(v => v.FileName).Distinct(StringComparer.Ordinal)
            .Where(name => !files.ContainsKey(name)).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException($"Disk or VM-state files from the saved configuration are missing in the snapshot: {JsonSerializer.Serialize(missing)}.");

        sections[0].Settings.TryGetValue("smbios1", out var savedSmbios);
        var backupMeta = sections[0].Settings.GetValueOrDefault("meta") ?? "";
        var savedGuestUid = ReadRestoreGuestUid(backupMeta);
        if (replacing)
        {
            await RequireRestoreHaStoppedAsync(ssh, vmid, ct);
            RequireCurrentVmStorage(await RunRestoreCommandAsync(ssh, $"cat -- {QuoteRestoreArg(conf)}", ct),
                storage, vmid, savedSmbios, savedGuestUid);
        }
        else if (keepingOriginalId && model.OriginalVmMissing)
        {
            // Existing files are allowed only after independent ownership
            // verification. The check is repeated after staging, with
            // a fingerprint recheck under the reservation lock.
            if (await HasOrphanRestoreDirectoryAsync(ssh, root, destination, ct))
            {
                await RequireOrphanRestoreUnusedAsync(services, cluster, host, ssh, root, destination, vmid, ct);
                await log("Info", $"Existing image directory '{destination}' has no verified guest references; restored filenames may be overwritten.");
            }
        }
        else
        {
            await RunRestoreCommandAsync(ssh,
                $"test ! -e {QuoteRestoreArg(destination)} && test ! -L {QuoteRestoreArg(destination)} || " +
                "{ echo 'The newly allocated VMID already has an image directory; select another VMID.' >&2; exit 1; }", ct);
        }
        var cloneSources = new Dictionary<string, string>(StringComparer.Ordinal);
        if (RetainedVmdkBackupLayout.HasVmdk(backup.ConfigurationJson))
        {
            var flats = await RetainedVmdkBackupLayout.InspectAsync(ssh, root,
                $"{root}/.snapshot/{backup.SnapshotName}", root, backup.ConfigurationJson,
                backup.VMID, storage, ct);
            if (flats.Length != 0 && model.RollbackSnapshot)
                throw new InvalidOperationException("Retained VMDK backups have no Proxmox snapshot to roll back.");
            if (flats.Length != 0)
            {
                // A retained-disk VM is snapshot-free; only its configured
                // files are needed, not stale descriptors or unowned files.
                var configured = savedVolumes.Select(v => v.FileName).ToHashSet(StringComparer.Ordinal);
                foreach (var name in files.Keys.Where(name => !configured.Contains(name)).ToArray())
                    files.Remove(name);
            }
            foreach (var flat in flats)
            {
                var rawName = files[flat.Descriptor].Destination[..^5] + ".raw";
                var relativeInImages = $"images/{backup.VMID}/";
                if (flat.RelativeExtent.StartsWith(relativeInImages, StringComparison.Ordinal))
                    files.Remove(flat.RelativeExtent[relativeInImages.Length..]);
                if (files.Values.Any(file => file.Destination == rawName))
                    throw new InvalidOperationException("A restored RAW disk filename collides with another backup file.");
                files[flat.Descriptor] = (rawName, flat.Bytes);
                cloneSources.Add(flat.Descriptor, flat.RelativeExtent);
            }
        }
        // Restore the exact configuration closure, not every file whose
        // name happens to contain the saved VMID.
        await SelectRequiredRestoreFilesAsync(ssh, root, backup.SnapshotName, backup.VMID,
            configuredNames, files, cloneSources, ct);
        var restoredConfig = BuildFileRestoreConfig(sections, model, vmid, backup.VMID, files);
        await log("Info", $"Primary FlexVol file restore from '{backup.SnapshotName}' ({snapshotId:D}) to VMID {vmid}. Staging at '{stage}'.");
        await RunRestoreCommandAsync(ssh,
            $"umask 077; mkdir -- {QuoteRestoreArg(stage)} && mkdir -- {QuoteRestoreArg(stagedFiles)}" +
            (replacing ? $" {QuoteRestoreArg(previous)}" : ""), ct);

        bool locked = false;
        bool publishing = false;
        bool released = false;
        try
        {
            foreach (var (sourceFile, target) in files)
            {
                var stagedPath = $"{stagedFiles}/{target.Destination}";
                var relativeSource = cloneSources.GetValueOrDefault(sourceFile) ?? $"images/{backup.VMID}/{sourceFile}";
                var snapshotFile = $"./.snapshot/{backup.SnapshotName}/{relativeSource}";
                await log("Info", $"Cloning '{sourceFile}' to staged file '{target.Destination}'.");
                await NetappFileClone.CloneWholeFileAsync(ontap, volumeId, snapshotFile,
                    $"images/{stageName}/files/{target.Destination}",
                    id => log("Info", $"ONTAP file clone job {id:D} for '{sourceFile}'."), ct);
                await RunRestoreCommandAsync(ssh, $$"""
                    for i in $(seq 1 45); do
                        if [ -e {{QuoteRestoreArg(stagedPath)}} ]; then
                            test -f {{QuoteRestoreArg(stagedPath)}} &&
                            test ! -L {{QuoteRestoreArg(stagedPath)}} &&
                            test "$(stat -c %s -- {{QuoteRestoreArg(stagedPath)}})" = {{target.Size}}
                            exit $?
                        fi
                        sleep 1
                    done
                    echo 'The staged ONTAP clone did not become visible over NFS.' >&2
                    exit 1
                    """, ct);
            }

            await VerifyRestoreBackingFilesAsync(ssh, files, stagedFiles, $"{root}/images/{backup.VMID}", ct);
            if (await ReadRestoreSnapshotAsync(ontap, snapshotPath, backup.SnapshotName, ct) != snapshotId)
                throw new InvalidOperationException("The selected ONTAP snapshot changed during staging.");
            await RequireRestoreMountAsync(ssh, root, mounts, ct);

            // VMID ownership must still match immediately before publishing
            // any file or acquiring a new/original config lock.
            if (keepingOriginalId)
            {
                bool existsNow = await OriginalVmExistsAndMatchesAsync(
                    services, cluster, originalHost ?? host, backup, ct);
                if (existsNow != replacing)
                    throw new InvalidOperationException(
                        "Original VMID ownership changed during clone staging. Restore stopped without replacing a VM.");
            }

            string? orphanFingerprint = null;
            string[] orphanEntries = [];
            if (keepingOriginalId && model.OriginalVmMissing &&
                await HasOrphanRestoreDirectoryAsync(ssh, root, destination, ct))
            {
                orphanFingerprint = await RequireOrphanRestoreUnusedAsync(services, cluster, host, ssh, root, destination, vmid, ct);
                orphanEntries = await ReadOrphanRestoreEntriesAsync(ssh, root, destination, ct);
                await log("Info", $"Verified existing files in '{destination}' are not referenced by another guest. Overwriting restored files and removing unused files.");
            }

            await RequireRestoreVmidUnclaimedAsync(services, cluster.Id, vmid, jobId, ct);
            string reservationBytes = "";
            if (replacing)
            {
                await RequireRestoreHaStoppedAsync(ssh, vmid, ct);
                if (await RunRestoreCommandAsync(ssh, $"qm status {vmid}", ct) != "status: stopped")
                    await RunRestoreCommandAsync(ssh, $"qm shutdown {vmid} --timeout 120", ct);
                const string acquire = """
                    my $id = $ARGV[0];
                    PVE::QemuConfig->lock_config($id, sub {
                        my $conf = PVE::QemuConfig->load_config($id);
                        PVE::QemuConfig->check_lock($conf);
                        die "VM is running\n" if PVE::QemuServer::check_running($id);
                        $conf->{lock} = 'create';
                        PVE::QemuConfig->write_config($id, $conf);
                    });
                    """;
                await RunRestoreCommandAsync(ssh,
                    $"perl -MPVE::QemuConfig -MPVE::QemuServer -e {QuoteRestoreArg(acquire)} -- {vmid}", ct);
            }
            else
            {
                // Proxmox creates the cluster-wide VMID reservation and the config lock together.
                reservationBytes = await ReserveRestoreConfigAsync(ssh, vmid, model.UseGuestIdentity, ct);
            }
            locked = true;

            if (await RunRestoreCommandAsync(ssh, $"qm status {vmid}", ct) != "status: stopped")
                throw new InvalidOperationException($"VM {vmid} must be stopped before publishing a file restore.");

            if (replacing)
            {
                await RequireRestoreHaStoppedAsync(ssh, vmid, ct);
                var lockedConfig = await RunRestoreCommandAsync(ssh, $"cat -- {QuoteRestoreArg(conf)}", ct);
                RequireCurrentVmStorage(lockedConfig, storage, vmid, savedSmbios, savedGuestUid);
                await RunRestoreCommandAsync(ssh,
                    $"test \"$(realpath -e -- {QuoteRestoreArg(destination)})\" = {QuoteRestoreArg(destination)} && " +
                    $"test \"$(findmnt -n -o TARGET -T {QuoteRestoreArg(destination)})\" = {QuoteRestoreArg(root)} && " +
                    $"cp -- {QuoteRestoreArg(conf)} {QuoteRestoreArg($"{previous}/vm.conf")}", ct);
                foreach (var target in files.Values)
                {
                    var liveFile = $"{destination}/{target.Destination}";
                    await RunRestoreCommandAsync(ssh,
                        $"test ! -L {QuoteRestoreArg(liveFile)} && " +
                        $"if [ -e {QuoteRestoreArg(liveFile)} ]; then " +
                        $"test -f {QuoteRestoreArg(liveFile)} && ln -- {QuoteRestoreArg(liveFile)} " +
                        $"{QuoteRestoreArg($"{previous}/{target.Destination}")}; fi", ct);
                }
            }

            await log("Info", $"Publishing the verified files and saved config for VMID {vmid}." +
                (replacing ? $" Temporary recovery files are in '{previous}'." : ""));
            var publish = new StringBuilder();
            if (replacing)
            {
                // Preserve the old descriptor separately so a future RAW
                // backup cannot accidentally include an orphaned VMDK alias.
                // Never rename or remove its original VMware flat extent.
                foreach (var descriptor in cloneSources.Keys)
                {
                    var old = $"{destination}/{descriptor}";
                    var preserved = $"{previous}/{descriptor}";
                    publish.AppendLine($"test ! -L {QuoteRestoreArg(old)} && " +
                        $"if [ -e {QuoteRestoreArg(old)} ]; then test -f {QuoteRestoreArg(old)} && " +
                        $"test ! -e {QuoteRestoreArg(preserved)} && mv -nT -- {QuoteRestoreArg(old)} {QuoteRestoreArg(preserved)} && " +
                        $"test ! -e {QuoteRestoreArg(old)}; fi");
                }
                foreach (var target in files.Values)
                {
                    await log("Info", $"Queued replacement of '{destination}/{target.Destination}'.");
                    publish.AppendLine(
                        $"mv -fT -- {QuoteRestoreArg($"{stagedFiles}/{target.Destination}")} " +
                        QuoteRestoreArg($"{destination}/{target.Destination}"));
                }
            }
            else if (orphanFingerprint != null)
            {
                // Recheck both the cluster fingerprint and exact directory
                // inventory under the target lock, before touching any file.
                publish.AppendLine(OrphanRestoreScanCommand("verify-reserved", host.Hostname!, vmid, destination, "", orphanFingerprint,
                    reservationBytes: reservationBytes));
                publish.AppendLine(BuildOrphanRestoreEntriesCheck(root, destination, orphanEntries));
                var requiredNames = files.Values.Select(f => f.Destination).ToHashSet(StringComparer.Ordinal);
                foreach (var target in files.Values)
                    publish.AppendLine($"mv -fT -- {QuoteRestoreArg($"{stagedFiles}/{target.Destination}")} {QuoteRestoreArg($"{destination}/{target.Destination}")}");
                // Only remove verified files within this orphan directory.
                // Never traverse directories or touch external VMware extents.
                foreach (var name in orphanEntries.Where(name => !requiredNames.Contains(name)))
                    publish.AppendLine($"rm -- {QuoteRestoreArg($"{destination}/{name}")}");
                publish.AppendLine(BuildOrphanRestoreEntriesCheck(root, destination, requiredNames.ToArray()));
            }
            else
            {
                publish.AppendLine(
                    $"mv -nT -- {QuoteRestoreArg(stagedFiles)} {QuoteRestoreArg(destination)} && " +
                    $"test ! -d {QuoteRestoreArg(stagedFiles)} || " +
                    "{ echo 'The destination image directory appeared during restore; no overwrite was authorized.' >&2; exit 1; }");
            }

            const string install = RestoreIdentityFunctions + "\n" + """
                my ($id, $raw, $publish, $original, $target, $reservation, $mode, $backup_meta, $adopt) = @ARGV;
                PVE::QemuConfig->lock_config($id, sub {
                    my $conf = PVE::QemuConfig->load_config($id);
                    die "VM restore lock is missing\n" if ($conf->{lock} // '') ne 'create';
                    die "VM is running\n" if PVE::QemuServer::check_running($id);
                    my $path = PVE::QemuConfig->config_file($id);
                    my $current = PVE::Tools::file_get_contents($path);
                    die "VM config changed before publication\n"
                        if length($original) && $current ne PVE::Tools::file_get_contents($original);
                    die "Unexpected reserved configuration\n"
                        if !length($original) && $current ne MIME::Base64::decode_base64($reservation);
                    my ($restored, $assigned, $uid) = bp_identity_config(
                        MIME::Base64::decode_base64($raw), $current, $mode, $backup_meta, length($original), $target);
                    my $target_path = "/etc/pve/nodes/$target/qemu-server/$id.conf";
                    die "Target configuration already exists or target node is unavailable\n"
                        if length($target) && (-e $target_path || -l $target_path || !-d "/etc/pve/nodes/$target/qemu-server");
                    system('/bin/bash', '-ec', $publish) == 0 or die "File publication failed\n";
                    PVE::Tools::file_set_contents($path, $restored);
                    bp_adopt_restore_uid($id, $mode, $adopt, $assigned, $uid);
                    if (length($target)) {
                        die "Target config appeared during restore\n" if -e $target_path || -l $target_path;
                        rename($path, $target_path) or die "Could not transfer locked restored config: $!\n";
                    }
                });
                """;
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(restoredConfig));
            if (ownerSsh != null)
            {
                await RequireRestoreMountAsync(targetSsh, root, mounts, ct);
                await RequireRestoreConfigDestinationAsync(targetSsh, host, vmid, ct);
            }
            await RequireRestoreVmidUnclaimedAsync(services, cluster.Id, vmid, jobId, ct);
            publishing = true;
            if (replacing) markReplacementStarted();
            var identityOutcome = await RunRestoreCommandAsync(ssh,
                $"perl -MPVE::QemuConfig -MPVE::QemuServer -MPVE::Tools -MMIME::Base64 -e {QuoteRestoreArg(install)} -- " +
                $"{vmid} {QuoteRestoreArg(encoded)} {QuoteRestoreArg(publish.ToString())} " +
                QuoteRestoreArg(replacing ? $"{previous}/vm.conf" : "") + " " +
                QuoteRestoreArg(ownerSsh != null ? host.Hostname! : "") + " " +
                QuoteRestoreArg(reservationBytes) + $" {(model.UseGuestIdentity ? 1 : 0)} " +
                QuoteRestoreArg(backupMeta) + $" {(keepingOriginalId && !replacing ? 1 : 0)}", ct);
            if (!string.IsNullOrWhiteSpace(identityOutcome))
                await log("Info", identityOutcome);
            await RequireRestoredConfigOwnerAsync(targetSsh, host, vmid, ct);
            await RunRestoreCommandAsync(targetSsh, $"qm config {vmid} >/dev/null && qm unlock {vmid}", ct);
            released = true;

            if (orphanFingerprint != null)
            {
                var requiredNames = files.Values.Select(f => f.Destination).ToHashSet(StringComparer.Ordinal);
                var removedCount = orphanEntries.Count(name => !requiredNames.Contains(name));
                if (removedCount > 0)
                    await log("Info", $"Removed {removedCount} unused file(s) from the original VM image directory.");
            }

            if (model.RollbackSnapshot)
                await RollbackFileRestoreSnapshotAsync(services, cluster, host, vmid, log, ct);

            if (replacing && cloneSources.Count != 0)
            {
                await log("Info", $"Retained original configuration and descriptors at '{previous}'. Original VMware flat extents remain untouched.");
                var receipt = new RetainedRestoreCleanupReceipt(jobId, cluster.Id, host.Id, model.ControllerId,
                    volumeId.ToString("D"), storage, root, stage, vmid,
                    files.Values.Select(x => x.Destination).Concat(cloneSources.Keys).Append("vm.conf")
                        .Distinct(StringComparer.Ordinal).ToArray());
                await log("Info", RetainedRestoreCleanupReceipt.Prefix + JsonSerializer.Serialize(receipt));
                return new FileRestoreOutcome(vmid, true);
            }

            try
            {
                // All paths are under the exclusively created staging directory.
                if (replacing)
                {
                    var saved = files.Values.Select(f => QuoteRestoreArg($"{previous}/{f.Destination}"));
                    await RunRestoreCommandAsync(ssh,
                        $"rm -f -- {QuoteRestoreArg($"{previous}/vm.conf")} {string.Join(' ', saved)} && " +
                        $"rmdir -- {QuoteRestoreArg(stagedFiles)} {QuoteRestoreArg(previous)} {QuoteRestoreArg(stage)}", ct);
                }
                else
                    await RunRestoreCommandAsync(ssh,
                        (orphanFingerprint != null ? $"rmdir -- {QuoteRestoreArg(stagedFiles)} && " : "") +
                        $"rmdir -- {QuoteRestoreArg(stage)}", ct);
            }
            catch (Exception ex)
            {
                await log("Warning", $"Restore succeeded. Staging cleanup at '{stage}' failed: {ex.Message}");
            }
            return new FileRestoreOutcome(vmid, cloneSources.Count != 0);
        }
        catch
        {
            if (locked && !publishing && replacing)
            {
                try
                {
                    await RunRestoreCommandAsync(ssh, $"qm unlock {vmid}", CancellationToken.None);
                    released = true;
                }
                catch (Exception ex)
                {
                    await log("Warning", $"Could not release VM {vmid}'s restore lock: {ex.Message}");
                }
            }
            await log("Warning", $"Restore interrupted for VMID {vmid}. Staging and any saved originals are retained at '{stage}'." +
                (locked && !released ? " Verify the VM config and its files before unlocking it." : ""));
            throw;
        }
    }

    private static async Task<JsonDocument> ReadOntapAsync(HttpClient ontap, string path, CancellationToken ct)
    {
        using var response = await ontap.GetAsync(path, ct);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    private static async Task<Guid> ReadRestoreSnapshotAsync(HttpClient ontap, string path, string name, CancellationToken ct)
    {
        using var result = await ReadOntapAsync(ontap, path, ct);
        var rows = result.RootElement.GetProperty("records");
        if (rows.GetArrayLength() != 1 || rows[0].GetProperty("name").GetString() != name ||
            !rows[0].GetProperty("uuid").TryGetGuid(out var id) || id == Guid.Empty)
            throw new InvalidOperationException("The exact primary backup snapshot was not found on ONTAP.");
        return id;
    }

    internal static async Task RequireRestoreMountAsync(
        SshClient ssh, string root, IReadOnlyCollection<NetappMountInfo> mounts, CancellationToken ct)
    {
        if (root.Length == 0)
            throw new InvalidOperationException("The VM storage must be a dedicated NFS mount.");
        var mount = await RunRestoreCommandAsync(ssh,
            $"test \"$(realpath -e -- {QuoteRestoreArg($"{root}/images")})\" = {QuoteRestoreArg($"{root}/images")} || " +
            "{ echo 'The datastore images directory is missing or has an unexpected canonical path.' >&2; exit 1; }; " +
            $"test \"$(findmnt -n -o TARGET -T {QuoteRestoreArg($"{root}/images")})\" = {QuoteRestoreArg(root)} || " +
            "{ echo 'The datastore images directory is not on the expected mount.' >&2; exit 1; }; " +
            $"findmnt -rn -o FSTYPE,SOURCE --mountpoint {QuoteRestoreArg(root)}", ct);
        var match = Regex.Match(mount, @"^nfs4? (.+):(/.*)$");
        if (match.Success)
        {
            var server = match.Groups[1].Value.Trim('[', ']');
            var junction = match.Groups[2].Value.TrimEnd('/');
            var endpoints = mounts.Where(m => m.JunctionPath?.TrimEnd('/') == junction).ToArray();
            if (endpoints.Any(m => string.Equals(m.MountIp, server, StringComparison.OrdinalIgnoreCase)))
                return;
            if (endpoints.Length > 0)
            {
                var resolved = await RunRestoreCommandAsync(ssh,
                    $"getent ahosts {QuoteRestoreArg(server)} | awk '{{print $1}}'", ct);
                if (endpoints.Any(m => resolved.Split('\n').Contains(m.MountIp, StringComparer.OrdinalIgnoreCase)))
                    return;
            }
        }
        throw new InvalidOperationException("The selected node's storage mount does not match the primary ONTAP volume junction and NFS endpoints.");
    }

    internal static bool IsValidNewRestoreVmid(int id) => id is >= 100 and <= 999999999;

    internal static async Task<int> CheckNewRestoreVmidAsync(IServiceProvider services, IProxmoxOpsService ops,
        ProxmoxCluster cluster, string hostAddress, int? requested, CancellationToken ct, int? ownJobId = null)
    {
        if (requested.HasValue && !IsValidNewRestoreVmid(requested.Value))
            throw new InvalidOperationException("VMID must be between 100 and 999999999.");
        if (requested.HasValue)
            await RequireRestoreVmidUnclaimedAsync(services, cluster.Id, requested.Value, ownJobId, ct);
        var url = $"https://{hostAddress}:8006/api2/json/cluster/nextid" +
            (requested.HasValue ? $"?vmid={requested.Value}" : "");
        using var response = await ops.SendWithRefreshAsync(cluster, HttpMethod.Get, url, null, ct);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!result.RootElement.TryGetProperty("data", out var value) ||
            !int.TryParse(value.ToString(), out var id) || !IsValidNewRestoreVmid(id) ||
            (requested.HasValue && id != requested.Value))
            throw new InvalidOperationException("Proxmox did not confirm the requested new VMID.");
        if (!requested.HasValue)
            await RequireRestoreVmidUnclaimedAsync(services, cluster.Id, id, ownJobId, ct);
        return id;
    }

    private static async Task<int> GetRestoreVmidAsync(SshClient ssh, CancellationToken ct, int? requested)
    {
        if (!requested.HasValue || !IsValidNewRestoreVmid(requested.Value))
            throw new InvalidOperationException("A valid new VMID is required.");
        var json = await RunRestoreCommandAsync(ssh,
            $"pvesh get /cluster/nextid --vmid {requested.Value} --output-format json", ct);
        using var result = JsonDocument.Parse(json);
        if (!int.TryParse(result.RootElement.ToString(), out var id) || id != requested.Value)
            throw new InvalidOperationException($"Proxmox did not confirm availability of VMID {requested.Value}.");
        return id;
    }

    private static async Task RequireRestoreHaStoppedAsync(SshClient ssh, int vmid, CancellationToken ct)
    {
        using var resources = JsonDocument.Parse(await RunRestoreCommandAsync(
            ssh, "pvesh get /cluster/ha/resources --output-format json", ct));
        foreach (var resource in resources.RootElement.EnumerateArray())
        {
            if (resource.GetProperty("sid").GetString() == $"vm:{vmid}" &&
                (!resource.TryGetProperty("state", out var state) || state.GetString() is not ("stopped" or "disabled")))
                throw new InvalidOperationException($"Set the Proxmox HA resource vm:{vmid} to stopped or disabled before restoring it in place.");
        }
    }

    private static void RequireCurrentVmStorage(string config, string storage, int vmid, string? savedSmbios,
        string? savedGuestUid)
    {
        if (savedGuestUid != null &&
            !string.Equals(savedGuestUid, ReadRestoreGuestUid(ReadCurrentRestoreMeta(config)), StringComparison.Ordinal))
            throw new InvalidOperationException("Existing Proxmox guest UID differs from the backup; replacement refused.");
        var rows = config.Split('\n')
            .Select(line => line.Split(':', 2, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2).ToArray();
        var currentSmbios = rows.FirstOrDefault(parts => parts[0] == "smbios1")?[1];
        var savedUuid = ReadSmbiosUuid(savedSmbios);
        if (savedUuid != null && !string.Equals(savedUuid, ReadSmbiosUuid(currentSmbios), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The existing VM's SMBIOS UUID does not match the backup.");
        var volumes = ReadRestoreVolumes(rows.Select(parts => KeyValuePair.Create(parts[0], parts[1])), vmid).ToArray();
        if (volumes.Length == 0 || volumes.Any(v => v.Storage != storage))
            throw new InvalidOperationException("The existing VM's disks no longer match the primary backup storage.");
    }

    private static string? ReadSmbiosUuid(string? value) =>
        value?.Split(',').FirstOrDefault(p => p.StartsWith("uuid=", StringComparison.OrdinalIgnoreCase))?[5..];

    private static async Task SelectRequiredRestoreFilesAsync(SshClient ssh, string root, string snapshot,
        int sourceVmid, IReadOnlySet<string> configured, Dictionary<string, (string Destination, long Size)> files,
        IReadOnlyDictionary<string, string> cloneSources, CancellationToken ct)
    {
        var required = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>(configured);
        var view = $"{root}/.snapshot/{snapshot}";
        var liveSource = $"{root}/images/{sourceVmid}";
        while (pending.TryDequeue(out var name))
        {
            if (!required.Add(name)) continue;
            if (!files.TryGetValue(name, out var file))
                throw new InvalidDataException($"Required restore file '{name}' is missing from the selected snapshot.");
            // Converted flat VMDKs already have their exact extent verified.
            if (cloneSources.ContainsKey(name)) continue;
            var path = $"{view}/images/{sourceVmid}/{name}";
            if (await RetainedVmdkBackupLayout.RequireFileAsync(ssh, root, path, ct, view) != file.Size)
                throw new InvalidDataException($"Required restore file '{name}' changed size.");
            if (!name.EndsWith(".qcow2", StringComparison.OrdinalIgnoreCase)) continue;
            // Inspect metadata without traversing a backing chain that could
            // resolve against live storage; check each parent in the snapshot.
            using var image = JsonDocument.Parse(await RunRestoreCommandAsync(ssh,
                $"qemu-img info -U -f qcow2 --output=json -- {QuoteRestoreArg(path)}", ct));
            var data = image.RootElement.GetProperty("format-specific").GetProperty("data");
            if (data.TryGetProperty("data-file", out _))
                throw new InvalidOperationException($"QCOW2 '{name}' uses an external data file.");
            if (!image.RootElement.TryGetProperty("backing-filename", out var backing)) continue;
            var parent = backing.GetString() ?? "";
            if (parent.StartsWith(liveSource + "/", StringComparison.Ordinal))
                parent = parent[(liveSource.Length + 1)..];
            else if (parent.StartsWith("./", StringComparison.Ordinal))
                parent = parent[2..];
            if (!IsSafeFileName(parent) || parent == name || !files.ContainsKey(parent) ||
                !image.RootElement.TryGetProperty("backing-filename-format", out var format) ||
                format.GetString() is not ("qcow2" or "raw"))
                throw new InvalidOperationException($"The backing file for '{name}' is outside the verified restore set.");
            pending.Enqueue(parent);
        }
        foreach (var name in files.Keys.Where(name => !required.Contains(name)).ToArray())
            files.Remove(name);
    }

    private static async Task<string[]> ReadOrphanRestoreEntriesAsync(SshClient ssh, string root,
        string destination, CancellationToken ct)
    {
        var result = await RunRestoreCommandAsync(ssh,
            OrphanRestoreDirectoryCheck(root, destination) + "; " +
            $"find {QuoteRestoreArg(destination)} -mindepth 1 -maxdepth 1 -printf '%f\\0'", ct, trimOutput: false);
        if (result.Length != 0 && !result.EndsWith('\0'))
            throw new InvalidDataException("Existing image directory inventory is incomplete.");
        var names = result.Length == 0 ? Array.Empty<string>() : result[..^1].Split('\0');
        if (names.Any(name => string.IsNullOrEmpty(name) || name is "." or ".." ||
                name.Contains('/') || name.Any(char.IsControl) || name.StartsWith(".nfs", StringComparison.Ordinal)) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new InvalidDataException("The existing image directory contains an unsafe or active NFS entry; no files were removed.");
        await RunRestoreCommandAsync(ssh, "/bin/bash -ec " + QuoteRestoreArg(
            BuildOrphanRestoreEntriesCheck(root, destination, names)), ct);
        return names;
    }

    private static string BuildOrphanRestoreEntriesCheck(string root, string destination, IReadOnlyCollection<string> names)
    {
        var script = new StringBuilder();
        script.AppendLine(OrphanRestoreDirectoryCheck(root, destination));
        script.AppendLine("set -o pipefail");
        script.AppendLine($"entry_count=$(find {QuoteRestoreArg(destination)} -mindepth 1 -maxdepth 1 -printf x | wc -c)");
        script.AppendLine($"test \"$entry_count\" -eq {names.Count} || " +
            "{ echo 'The VM image directory changed during restore; retry.' >&2; exit 1; }");
        foreach (var name in names)
        {
            var q = QuoteRestoreArg($"{destination}/{name}");
            script.AppendLine($"test -f {q} && test ! -L {q} && " +
                $"test \"$(realpath -e -- {q})\" = {q} && " +
                $"test \"$(findmnt -n -o TARGET -T {q})\" = {QuoteRestoreArg(root)} || " +
                "{ echo " + QuoteRestoreArg($"Cannot safely overwrite or remove image directory entry '{name}'; expected a regular file on the verified datastore.") +
                " >&2; exit 1; }");
        }
        return script.ToString();
    }

    private static async Task VerifyRestoreBackingFilesAsync(
        SshClient ssh, IReadOnlyDictionary<string, (string Destination, long Size)> files,
        string stagedFiles, string liveSource, CancellationToken ct)
    {
        foreach (var target in files.Values.Where(f =>
            f.Destination.EndsWith(".qcow2", StringComparison.OrdinalIgnoreCase) ||
            f.Destination.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase)))
        {
            var file = $"{stagedFiles}/{target.Destination}";
            var expectedFormat = target.Destination.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase) ? "vmdk" : "qcow2";
            using var image = JsonDocument.Parse(await RunRestoreCommandAsync(ssh,
                $"qemu-img info -f {expectedFormat} --output=json -- {QuoteRestoreArg(file)}", ct));
            var data = image.RootElement.GetProperty("format-specific").GetProperty("data");
            if (expectedFormat == "vmdk")
            {
                var extents = data.GetProperty("extents");
                if (image.RootElement.TryGetProperty("backing-filename", out _) ||
                    extents.GetArrayLength() != 1 || extents[0].GetProperty("filename").GetString() != file)
                    throw new InvalidOperationException($"VMDK '{target.Destination}' must be a self-contained file for this restore.");
                continue;
            }
            if (data.TryGetProperty("data-file", out _))
                throw new InvalidOperationException($"QCOW2 '{target.Destination}' uses an external data file.");
            if (!image.RootElement.TryGetProperty("backing-filename", out var backing))
                continue;
            var name = backing.GetString() ?? "";
            if (name.StartsWith(liveSource + "/", StringComparison.Ordinal))
                name = name[(liveSource.Length + 1)..];
            else if (name.StartsWith("./", StringComparison.Ordinal))
                name = name[2..];
            if (!files.TryGetValue(name, out var parent) || parent.Destination == target.Destination ||
                !image.RootElement.TryGetProperty("backing-filename-format", out var format) ||
                format.GetString() is not ("qcow2" or "raw"))
                throw new InvalidOperationException($"The backing file for '{target.Destination}' is outside the verified restore set.");
            await RunRestoreCommandAsync(ssh,
                $"cd -- {QuoteRestoreArg(stagedFiles)} && qemu-img rebase -u -f qcow2 " +
                $"-F {QuoteRestoreArg(format.GetString()!)} -b {QuoteRestoreArg(parent.Destination)} -- {QuoteRestoreArg(target.Destination)}", ct);
        }
        foreach (var target in files.Values.Where(f => f.Destination.EndsWith(".qcow2", StringComparison.OrdinalIgnoreCase)))
            await RunRestoreCommandAsync(ssh,
                $"qemu-img info --backing-chain --output=json -- {QuoteRestoreArg($"{stagedFiles}/{target.Destination}")} >/dev/null", ct);
    }

    private async Task RollbackFileRestoreSnapshotAsync(
        IServiceProvider services, ProxmoxCluster cluster, ProxmoxHost host, int vmid,
        Func<string, string, Task> log, CancellationToken ct)
    {
        var snapshots = services.GetRequiredService<IProxmoxSnapshotsService>();
        var list = await snapshots.GetSnapshotListAsync(cluster, host.Hostname!, host.HostAddress, vmid, ct);
        var ordered = (list ?? []).Where(s => !string.Equals(s.Name, "current", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.Snaptime).ToArray();
        var target = ordered.FirstOrDefault(s => s.Name?.StartsWith("BareProx-", StringComparison.OrdinalIgnoreCase) == true)
            ?? ordered.FirstOrDefault();
        await CompleteRestoreSnapshotRollbackAsync(snapshots,
            services.GetRequiredService<IProxmoxOpsService>(), cluster, host.Hostname!,
            host.HostAddress, vmid, target?.Name, _logger, log, ct);
    }

    // Shared by primary file-clone and ordinary FlexClone restores. Rollback
    // must succeed. Subsequent deletion is attempted once; failure or
    // uncertainty is a warning on the already restored VM.
    // Do not delete the rollback point if rollback failed or is uncertain.
    internal static async Task CompleteRestoreSnapshotRollbackAsync(
        IProxmoxSnapshotsService snapshots, IProxmoxOpsService ops,
        ProxmoxCluster cluster, string node, string hostAddress, int vmid,
        string? snapshotName, Microsoft.Extensions.Logging.ILogger logger,
        Func<string, string, Task>? log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(snapshotName) ||
            string.Equals(snapshotName, "current", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The VM was restored, but no Proxmox snapshot was found for the requested rollback.");

        async Task ProgressAsync(string message)
        {
            logger.LogInformation("{RestoreSnapshotProgress}", message);
            if (log is not null) await log("Info", message);
        }

        await ProgressAsync($"Rolling back Proxmox snapshot '{snapshotName}'...");
        if (!await snapshots.RollbackSnapshotAsync(
            cluster, node, hostAddress, vmid, snapshotName, false, logger, ct))
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException(
                $"The VM was restored, but rollback of Proxmox snapshot '{snapshotName}' did not complete successfully. Snapshot deletion was not attempted.");
        }

        ct.ThrowIfCancellationRequested();
        await ProgressAsync($"Rollback of Proxmox snapshot '{snapshotName}' completed.");
        try
        {
            await ProgressAsync($"Deleting Proxmox snapshot '{snapshotName}'...");
            var upid = await snapshots.DeleteSnapshotAsync(cluster, node, hostAddress, vmid, snapshotName, ct);
            if (string.IsNullOrWhiteSpace(upid) || !upid.StartsWith("UPID:", StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Deletion of Proxmox snapshot '{snapshotName}' returned no valid task ID. Completion could not be verified; inspect the Proxmox task and snapshot before retrying.");

            if (!await ops.WaitForTaskCompletionAsync(cluster, node, hostAddress,
                upid, TimeSpan.FromMinutes(20), logger, ct))
                throw new InvalidOperationException(
                    $"Deletion of Proxmox snapshot '{snapshotName}' did not complete successfully within the task wait. Inspect the Proxmox task and snapshot before retrying.");

            if (await snapshots.SnapshotExistsAsync(cluster, node, hostAddress, vmid, snapshotName, ct))
                throw new InvalidOperationException(
                    $"Proxmox snapshot '{snapshotName}' is still present after the deletion task completed.");

            await ProgressAsync($"Proxmox snapshot '{snapshotName}' deleted.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var message = $"VM restored and rollback of Proxmox snapshot '{snapshotName}' completed, but snapshot deletion failed or is unconfirmed. Inspect the Proxmox task and snapshot before retrying. {ex.Message}";
            logger.LogWarning(ex, "{RestoreSnapshotProgress}", message);
            if (log is not null) await log("Warning", message);
        }
    }

    private static List<(string? Name, Dictionary<string, string> Settings)> ReadRestoreConfig(
        string json, IProxmoxHelpersService helpers)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var config = root.TryGetProperty("config", out var saved) ? saved : root.GetProperty("data");
        var sections = new List<(string?, Dictionary<string, string>)> { (null, helpers.FlattenConfig(config)) };
        if (root.TryGetProperty("snapshots", out var snapshots))
            foreach (var snapshot in snapshots.EnumerateObject())
                sections.Add((snapshot.Name, helpers.FlattenConfig(snapshot.Value)));
        return sections;
    }

    private static IEnumerable<(string Key, string Id, string Storage, string FileName)> ReadRestoreVolumes(
        IEnumerable<KeyValuePair<string, string>> settings, int vmid)
    {
        foreach (var (key, value) in settings)
        {
            if (!RestoreDiskKey.IsMatch(key))
                continue;
            var id = value.Split(',', 2)[0];
            var volumeId = id.StartsWith("file=", StringComparison.Ordinal) ? id[5..] : id;
            if (volumeId == "none" || (value.Split(',').Contains("media=cdrom") &&
                !volumeId.Contains("cloudinit", StringComparison.OrdinalIgnoreCase)))
                continue;
            var match = Regex.Match(volumeId, $@"^([A-Za-z0-9_.-]+):{vmid}/([A-Za-z0-9_][A-Za-z0-9_.-]*)\z");
            if (!match.Success)
                throw new InvalidOperationException($"'{key}' references a disk outside VM {vmid}'s file-backed image directory.");
            yield return (key, volumeId, match.Groups[1].Value, match.Groups[2].Value);
        }
    }

    private static string BuildFileRestoreConfig(
        List<(string? Name, Dictionary<string, string> Settings)> sections, RestoreFormViewModel model,
        int vmid, int sourceVmid, IReadOnlyDictionary<string, (string Destination, long Size)> files,
        string? destinationStorage = null)
    {
        var createNew = model.RestoreType == RestoreType.CreateNew;
        var newName = model.NewVmName.Trim();
        if (createNew && !Regex.IsMatch(newName, @"^[A-Za-z0-9][A-Za-z0-9.-]{0,252}\z"))
            throw new InvalidOperationException("Enter a valid Proxmox VM name.");
        var newUuid = createNew && model.GenerateNewUuid ? Guid.NewGuid().ToString("D") : null;
        var newVmGenId = newUuid != null ? Guid.NewGuid().ToString("D") : null;
        var macs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = new StringBuilder("lock: create\n");
        foreach (var (name, settings) in sections)
        {
            if (name != null)
            {
                if (!IsSafeFileName(name) || name == "fleecing")
                    throw new InvalidOperationException("The backup contains an unsupported Proxmox config section.");
                result.Append('[').Append(name).Append("]\n");
            }
            settings.Remove("lock");
            settings.Remove("digest");
            if (settings.ContainsKey("args"))
                throw new InvalidOperationException("File restore cannot verify disk paths in custom QEMU arguments.");
            if (createNew && (name == null || settings.ContainsKey("name")))
                settings["name"] = newName;
            if (createNew && name == null)
                settings["protection"] = "0";
            if (newUuid != null && name != "PENDING")
            {
                settings.TryGetValue("smbios1", out var smbios);
                var parts = (smbios ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Where(p => !p.StartsWith("uuid=", StringComparison.OrdinalIgnoreCase));
                settings["smbios1"] = string.Join(',', parts.Append($"uuid={newUuid}"));
                settings["vmgenid"] = newVmGenId!;
            }
            foreach (var disk in ReadRestoreVolumes(settings, sourceVmid).ToArray())
            {
                var definition = settings[disk.Key];
                var optionsAt = definition.IndexOf(',');
                var options = optionsAt >= 0 ? definition[optionsAt..] : "";
                settings[disk.Key] = $"{destinationStorage ?? disk.Storage}:{vmid}/{files[disk.FileName].Destination}{options}";
            }

            foreach (var key in settings.Keys.Where(k => Regex.IsMatch(k, @"^net\d+$")).ToArray())
            {
                var options = settings[key].Split(',').ToList();
                if (model.StartDisconnected)
                {
                    options.RemoveAll(p => p.StartsWith("link_down=", StringComparison.OrdinalIgnoreCase));
                    options.Add("link_down=1");
                }
                if (createNew && model.GenerateNewMacAddresses)
                {
                    if (!macs.TryGetValue(key, out var mac))
                    {
                        mac = "02:" + string.Join(':', RandomNumberGenerator.GetBytes(5).Select(b => b.ToString("X2")));
                        macs.Add(key, mac);
                    }
                    options[0] = $"{options[0].Split('=', 2)[0]}={mac}";
                }
                settings[key] = string.Join(',', options);
            }
            foreach (var (key, value) in settings)
            {
                if (!Regex.IsMatch(key, @"^[A-Za-z0-9_-]+$") || value.IndexOfAny(['\r', '\n', '\0']) >= 0)
                    throw new InvalidOperationException("The saved VM configuration contains an invalid line.");
                result.Append(key).Append(": ").Append(value).Append('\n');
            }
        }
        return result.ToString();
    }

    private static bool IsSafeFileName(string name) =>
        Regex.IsMatch(name, @"^[A-Za-z0-9_][A-Za-z0-9_.-]*\z");

    internal static string QuoteRestoreArg(string value) => "'" + value.Replace("'", "'\\''") + "'";

    internal static async Task<string> RunRestoreCommandAsync(SshClient ssh, string script, CancellationToken ct, bool trimOutput = true,
        TimeSpan? commandTimeout = null)
    {
        using var command = ssh.CreateCommand(script.Replace("\r\n", "\n", StringComparison.Ordinal));
        command.CommandTimeout = commandTimeout ?? TimeSpan.FromMinutes(3);
        await command.ExecuteAsync(ct);
        if (command.ExitStatus != 0)
            throw new InvalidOperationException($"Proxmox restore command failed ({command.ExitStatus}). {command.Error.Trim()}");
        return trimOutput ? command.Result.Trim() : command.Result;
    }
}
