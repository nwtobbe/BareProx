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

using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration;
using BareProx.Services.Migration.Recovery;
using BareProx.Services.Proxmox.Helpers;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;

namespace BareProx.Services.Restore;

public partial class RestoreService
{
    internal sealed class RestoreVmidConflictException(string message) : InvalidOperationException(message) { }

    // VmId is the queue's intended target; native leases additionally pin
    // TargetVmId even when queue status or the queue row is no longer reliable.
    internal static async Task RequireRestoreVmidUnclaimedAsync(IServiceProvider services,
        int clusterId, int vmid, int? ownJobId, CancellationToken ct)
    {
        using var migrationScope = services.CreateScope();
        var migration = migrationScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        var item = await MigrationRecoveryEvidence.QueueRowsHoldingSourceOrTarget(migration)
            .Where(q => q.VmId == vmid &&
                (q.ClusterIdAtQueue == null || q.ClusterIdAtQueue == clusterId))
            .OrderBy(q => q.Id).Select(q => new { q.Id, q.Name, q.Status }).FirstOrDefaultAsync(ct);
        if (item != null)
            throw new RestoreVmidConflictException($"VMID {vmid} is reserved by migration queue item #{item.Id} ('{item.Name}', {item.Status}). Resolve that migration before restoring.");

        var attempt = await migration.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .Where(x => x.TargetVmId == vmid).Select(x => (int?)x.QueueItemId).FirstOrDefaultAsync(ct);
        var cutover = migration is MigrationDbContext
            ? await migration.Set<MigrationNativeCutoverLease>().AsNoTracking()
                .Where(x => x.TargetVmId == vmid && x.ClusterId == clusterId)
                .Select(x => (int?)x.QueueItemId).FirstOrDefaultAsync(ct)
            : null;
        if ((attempt ?? cutover) is int queueId)
        {
            var name = await migration.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.Id == queueId).Select(x => x.Name).FirstOrDefaultAsync(ct);
            throw new RestoreVmidConflictException($"VMID {vmid} is reserved by migration queue item #{queueId} ('{name ?? "recovery-retained"}'); resolve the retained migration ownership first.");
        }

        if (IsRestoreVmidReserved(clusterId, vmid, ownJobId))
            throw new RestoreVmidConflictException($"VMID {vmid} is reserved by a queued or running restore.");
    }

    internal static async Task RequireNewPrimaryImageDirectoryAbsentAsync(IServiceProvider services,
        ProxmoxCluster cluster, ProxmoxHost host, BackupRecord backup, int vmid, CancellationToken ct)
    {
        var sections = ReadRestoreConfig(backup.ConfigurationJson, services.GetRequiredService<IProxmoxHelpersService>());
        var refs = sections.SelectMany(s => ReadRestoreVolumes(s.Settings, backup.VMID)).Distinct().ToArray();
        if (refs.Length == 0 || refs.Select(x => x.Storage).Distinct(StringComparer.Ordinal).Count() != 1)
            throw new InvalidOperationException("Cannot verify the selected primary datastore.");
        using var ssh = new SshClient(host.HostAddress, cluster.Username.Split('@')[0],
            services.GetRequiredService<IEncryptionService>().Decrypt(cluster.PasswordHash));
        await ssh.ConnectAsync(ct);
        if (!string.Equals(await RunRestoreCommandAsync(ssh, "hostname -s", ct), host.Hostname,
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Target SSH identity does not match the selected Proxmox node.");
        var first = refs[0];
        var path = await RunRestoreCommandAsync(ssh, $"pvesm path {QuoteRestoreArg(first.Id)}", ct);
        var suffix = $"/images/{backup.VMID}/{first.FileName}";
        if (!path.StartsWith('/') || !path.EndsWith(suffix, StringComparison.Ordinal))
            throw new InvalidOperationException("Cannot resolve the selected primary datastore.");
        var root = path[..^suffix.Length];
        var images = root + "/images";
        var q = QuoteRestoreArg($"{images}/{vmid}");
        var result = await RunRestoreCommandAsync(ssh,
            $"test -d {QuoteRestoreArg(images)} && test \"$(realpath -e -- {QuoteRestoreArg(images)})\" = {QuoteRestoreArg(images)} && " +
            $"test \"$(findmnt -n -o TARGET -T {QuoteRestoreArg(images)})\" = {QuoteRestoreArg(root)} || " +
            "{ echo 'The primary datastore is not mounted as expected; VMID availability cannot be verified.' >&2; exit 1; }; " +
            $"if [ -e {q} ] || [ -L {q} ]; then echo occupied; else echo absent; fi", ct);
        if (result == "occupied")
            throw new RestoreVmidConflictException($"VMID {vmid} is unavailable: an image directory already exists on primary datastore '{first.Storage}'.");
        if (result != "absent")
            throw new InvalidOperationException("Could not verify the selected primary image directory.");
    }
}
