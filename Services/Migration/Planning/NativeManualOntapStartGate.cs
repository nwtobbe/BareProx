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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BareProx.Services.Migration.Planning;

/// <summary>Initial read-only ONTAP readiness for an unstarted manual wave worker.
/// Does not authorize a snapshot POST, modify VMware or borrow cleanup ownership.
/// The snapshot coordinator MUST independently repeat its guards at POST time.</summary>
internal static class NativeManualOntapStartGate
{
    internal static async Task WaitAsync(IServiceProvider services, int queueId, CancellationToken ct)
    {
        var store = services.GetRequiredService<MigrationStoreDbContext>();
        var db = store.Db;
        var item = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct);
        if (item.SelectedNetappVolumeIdAtQueue is not > 0)
            throw new InvalidDataException("Manual migration requires a pinned ONTAP volume before starting.");
        var main = services.GetRequiredService<ApplicationDbContext>();
        var volume = await main.SelectedNetappVolumes.AsNoTracking()
            .SingleAsync(x => x.Id == item.SelectedNetappVolumeIdAtQueue.Value, ct);
        if (volume.Disabled == true || volume.NetappControllerId <= 0 ||
            !Guid.TryParse(volume.Uuid, out var uuid) || uuid == Guid.Empty)
            throw new InvalidDataException("Manual migration ONTAP volume is disabled or lacks an exact UUID.");
        using var ontap = await services.GetRequiredService<NativeOntapControllerSessionFactory>()
            .OpenAsync(volume.NetappControllerId, ct);
        // Polling changes one progress row rather than appending an audit
        // entry per minute. The previous-wave gate may clear EF tracking,
        // therefore all later writes target the exact inserted row ID.
        int? ontapProgressLogId = null;
        async Task ReportAsync(string reason, CancellationToken token)
        {
            var text = "Waiting on ONTAP (manual initial preflight): " + reason;
            var now = DateTime.UtcNow;
            if (ontapProgressLogId is null)
            {
                var progress = new MigrationQueueLog
                {
                    ItemId = item.Id, ServerName = item.Name, Utc = now,
                    Step = "NativeOntapSnapshotWaiting", Level = "Info",
                    Message = text
                };
                db.Set<MigrationQueueLog>().Add(progress);
                await db.SaveChangesAsync(token);
                ontapProgressLogId = progress.Id;
            }
            else
            {
                var updated = await db.Set<MigrationQueueLog>()
                    .Where(x => x.Id == ontapProgressLogId.Value &&
                        x.ItemId == item.Id && x.Step == "NativeOntapSnapshotWaiting")
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.Utc, now)
                        .SetProperty(x => x.Message, text), token);
                if (updated != 1)
                    throw new InvalidOperationException(
                        "Manual ONTAP wait progress row changed during this migration attempt.");
            }
        }
        int? initialSplitCount = null;
        int? lastSplitCount = null;
        await new NativeMigrationSnapshotService().WaitUntilReadyAsync(ontap, uuid,
            (status, token) =>
            {
                if (status.Reason == NativeMigrationSnapshotService.WaitReason.SisCloneOwners)
                    return ReportAsync(status.Count + " snapshot(s) owned by SIS Clone. Waiting before starting migration; rechecking in 60 seconds.", token);
                int count = status.Count;
                var eta = status.Eta;
                if (!initialSplitCount.HasValue ||
                    (lastSplitCount.HasValue && count > lastSplitCount.Value))
                    initialSplitCount = count;
                lastSplitCount = count;
                int percentage = initialSplitCount is > 0
                    ? Math.Clamp((int)Math.Floor(100d *
                        (initialSplitCount.Value - count) / initialSplitCount.Value), 0, 100)
                    : 0;
                return ReportAsync("Split progress: " + percentage +
                    "% by file count since this wait began; " +
                    count + " pending clone splits. " +
                    NativeOntapSnapshotSplitWait.EtaLabel(eta), token);
            }, ct, priorWave: token => NativePriorWaveSnapshotGate.WaitAsync(store, ontap, uuid,
                (count, reason, inner) => ReportAsync(count + " previous-wave snapshot(s) awaiting verified deletion. " + reason, inner), token));
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = "NativeOntapSnapshotReady", Level = "Info",
            Message = "Initial ONTAP clone, SIS ownership and previous-wave checks passed; manual source verification may begin."
        });
        await db.SaveChangesAsync(ct);
    }
}
