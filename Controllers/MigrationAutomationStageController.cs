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
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration;
using BareProx.Services.Migration.OntapNative;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BareProx.Controllers;

[Route("Migration/Automation")]
[Authorize]
public sealed class MigrationAutomationStageController : Controller
{
    /// <summary>
    /// Operator-initiated staging still uses the original route, but may not
    /// bypass a NetApp safety snapshot, durable queue ownership or the
    /// legacy-only migration route check. The normal StagePending pipeline
    /// remains the preferred way to stage and cut over multiple queued VMs.
    /// </summary>
    [HttpPost("Stage/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Stage(int id,
        [FromServices] MigrationStoreDbContext store,
        [FromServices] IMigrationQueueRunner manualRunner,
        [FromServices] NativeQcow2DatabaseRunLeaseService databaseLease,
        [FromServices] IStorageSnapshotCoordinator snapshots,
        [FromServices] IHostApplicationLifetime lifetime,
        [FromServices] ILogger<MigrationAutomationStageController> logger,
        CancellationToken ct)
    {
        var db = store.Db;
        Guid? leaseToken = null;
        bool queueClaimed = false;
        MigrationQueueItem? item = null;
        MigrationSelection? target = null;

        await MigrationQueueControlGate.Sync.WaitAsync(ct);
        try
        {
            if (manualRunner.IsRunning ||
                MigrationAutomationQueueStageController.IsRunning ||
                MigrationQueueControlGate.NativeRunning)
                return Conflict(new { ok = false, error =
                    "A migration worker already owns this process; standalone staging is blocked." });

            item = await db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == id && x.Status == "AutomationPending", ct);
            if (item is null)
                return Conflict(new { ok = false, error =
                    "Only a new AutomationPending item may be staged independently." });
            if (item.VmId is not >= 100 ||
                string.IsNullOrWhiteSpace(item.Uuid) ||
                string.IsNullOrWhiteSpace(item.VmxPath))
                return Conflict(new { ok = false, error =
                    "The queued VMware source identity or destination VMID is incomplete." });

            target = await MigrationQueuedTargetResolver.ReadAsync(db, item, ct);
            var routeError = NativeQcow2LegacyOnlyAdmissionGuard
                .RejectNativeRequests(new[] { item });
            if (routeError is not null)
                return Conflict(new { ok = false, error = routeError });

            // This singleton INSERT excludes other BareProx instances.
            // The request token is used only until durable admission;
            // browser disconnects must not cancel guest staging mid-copy.
            var lease = await databaseLease.AcquireAsync(
                "LegacyWindows", "standalone-stage-" + Guid.NewGuid().ToString("N"), ct);
            leaseToken = lease.Token;

            await using var tx = await db.Database.BeginTransactionAsync(
                IsolationLevel.Serializable, ct);
            var identities = await db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.Status != "Done" && x.Status != "Failed" && x.Status != "Archived" &&
                    x.Status != "Completed" && x.Status != "Canceled" &&
                    x.Status != "Cancelled" && x.Status != "AutomationCanceled")
                .Select(x => new { x.Id, x.Uuid, x.VmxPath, x.VmId })
                .ToListAsync(ct);
            NativeQcow2SourceCollisionGuard.AssertUncontested(
                new[] { new NativeQcow2SourceCollisionGuard.Identity(
                    item.Id, item.Uuid, item.VmxPath) },
                identities.Select(x => new NativeQcow2SourceCollisionGuard.Identity(
                    x.Id, x.Uuid, x.VmxPath)).ToArray());
            if (identities.Any(x => x.Id != item.Id && x.VmId == item.VmId))
                return Conflict(new { ok = false, error =
                    "Another active or pending migration already targets this Proxmox VMID." });

            var updated = await db.Set<MigrationQueueItem>()
                .Where(x => x.Id == item.Id && x.Status == "AutomationPending" &&
                    x.VmId == item.VmId && x.Uuid == item.Uuid &&
                    x.VmxPath == item.VmxPath &&
                    x.DisksJson == item.DisksJson && x.NicsJson == item.NicsJson &&
                    x.MigrationSelectionIdAtQueue == item.MigrationSelectionIdAtQueue &&
                    x.ClusterIdAtQueue == item.ClusterIdAtQueue &&
                    x.ProxmoxHostIdAtQueue == item.ProxmoxHostIdAtQueue &&
                    x.StorageIdentifierAtQueue == item.StorageIdentifierAtQueue &&
                    x.SelectedNetappVolumeIdAtQueue == item.SelectedNetappVolumeIdAtQueue &&
                    !x.NativeQcow2SelectedAtQueue && x.NativeQcow2Override != true)
                .ExecuteUpdateAsync(u => u.SetProperty(
                    x => x.Status, "AutomationStaging"), ct);
            if (updated != 1)
                return Conflict(new { ok = false, error =
                    "Queue identity or ownership changed while staging was being admitted." });

            // A failed/ambiguous transaction after this point must retain
            // the lease for manual reconciliation. Never auto-retry GuestPrep.
            queueClaimed = true;
            await tx.CommitAsync(ct);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Standalone staging admission blocked for queue {QueueId}", id);
            return Conflict(new { ok = false, error =
                "Standalone staging was blocked by queue ownership or source validation. Inspect the queue and migration lease." });
        }
        finally
        {
            MigrationQueueControlGate.Sync.Release();
            if (leaseToken.HasValue && !queueClaimed)
            {
                try
                {
                    if (!await databaseLease.ReleaseOwnedAsync(
                        leaseToken.Value, CancellationToken.None))
                        logger.LogError("Unclaimed standalone staging lease could not be released for queue {QueueId}", id);
                }
                catch (Exception releaseEx)
                {
                    logger.LogError(releaseEx,
                        "Could not release rejected staging claim for queue {QueueId}", id);
                }
            }
        }

        if (!queueClaimed || !leaseToken.HasValue || item is null || target is null)
            throw new InvalidOperationException("Standalone staging lacked durable admission.");

        var stopping = lifetime.ApplicationStopping;
        try
        {
            // Match queued staging: attest the guest before taking the
            // safety snapshot, and require the snapshot before any upload.
            async Task PreserveSafetySnapshotAsync(CancellationToken snapshotToken)
            {
                var pinnedTarget = await MigrationQueuedTargetResolver.ReadAsync(db, item, snapshotToken);
                if (pinnedTarget.SelectedNetappVolumeId.HasValue)
                    await snapshots.EnsureSnapshotsByVolumeIdsAsync(
                        new[] { pinnedTarget.SelectedNetappVolumeId.Value }, snapshotToken, item.VmId);
                else if (!string.IsNullOrWhiteSpace(pinnedTarget.StorageIdentifier))
                    await snapshots.EnsureSnapshotsAsync(
                        new[] { pinnedTarget.StorageIdentifier }, snapshotToken, item.VmId);
                else
                    throw new InvalidOperationException(
                        "No configured NetApp volume exists for the staging safety snapshot.");
            }

            var stage = ActivatorUtilities.CreateInstance<AutomatedGuestStageService>(
                HttpContext.RequestServices);
            var result = await stage.StageAsync(id, stopping, PreserveSafetySnapshotAsync);
            db.ChangeTracker.Clear();
            var promoted = await db.Set<MigrationQueueItem>()
                .Where(x => x.Id == id && x.Status == "AutomationStaging")
                .ExecuteUpdateAsync(x => x.SetProperty(
                    q => q.Status, "AutomationStaged"), CancellationToken.None);
            if (promoted != 1)
                throw new InvalidOperationException(
                    "Guest files were uploaded, but the owned queue state changed.");

            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = id, Utc = DateTime.UtcNow, Step = "Stage", Level = "Info",
                Message = "Standalone staging completed after VMID-specific ONTAP safety snapshot. No guest preparation process was started."
            });
            await db.SaveChangesAsync(CancellationToken.None);
            var finished = await db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == id, CancellationToken.None);
            if (finished?.Status != "AutomationStaged" ||
                !await databaseLease.ReleaseOwnedAsync(leaseToken.Value, CancellationToken.None))
                throw new InvalidOperationException(
                    "Stage result or original database lease release could not be verified.");

            return Ok(new { ok = true, queueId = result.QueueId, result.Vm,
                result.StageDirectory, result.FileCount, result.UploadedBytes,
                note = "VMID-specific ONTAP safety snapshot created; guest files staged. No guest preparation process was started." });
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Standalone staging failed for queue {QueueId}; durable lease retained for manual recovery", id);
            try
            {
                await db.Set<MigrationQueueItem>()
                    .Where(x => x.Id == id && x.Status == "AutomationStaging")
                    .ExecuteUpdateAsync(x => x.SetProperty(
                        q => q.Status, "AutomationStageFailed"), CancellationToken.None);
                db.ChangeTracker.Clear();
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = id, Utc = DateTime.UtcNow, Step = "Stage", Level = "Error",
                    Message = "Standalone staging failed or was interrupted. Check VMware guest, ONTAP snapshot and migration ownership before manual recovery. No automatic retry."
                });
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception persistError)
            {
                logger.LogError(persistError,
                    "Cannot persist standalone staging failure for queue {QueueId}", id);
            }
            return StatusCode(500, new { ok = false,
                error = "Staging stopped. The database migration lease is retained pending manual infrastructure reconciliation." });
        }
    }
}
