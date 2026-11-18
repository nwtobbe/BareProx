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
using BareProx.Controllers;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.Recovery;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

/// <summary>Remove queue rows, stopped reservations and unreferenced Guest Prep data, preserving logs.
/// Call under the queue gate. Any requested ONTAP deletion runs separately after removal.</summary>
internal static class MigrationQueueRemovalService
{
    internal const string DeferredUntilSnapshotCleanupStep = "OperatorQueueRemoveAfterSnapshotCleanup";
    internal sealed record Result(bool Found, bool Removed, string Message, bool Scheduled = false, bool RequiresLegacyManualReview = false);

    internal static async Task<Result> RemoveAsync(DbContext db, IMigrationQueueRunner runner,
        int id, CancellationToken ct, bool legacyManualReviewed = false, Guid? deleteSafetySnapshotUuid = null)
    {
        if (MigrationQueueControlGate.Sync.CurrentCount != 0)
            throw new InvalidOperationException("Queue removal requires the queue gate.");
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var item = await db.Set<MigrationQueueItem>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (item is null) return new(false, false, "Queue item not found.");
        var state = (item.Status ?? "").Trim().ToLowerInvariant();
        var pending = state is "queued" or "automationpending";
        var success = state is "done" or "completed";
        var failed = state.EndsWith("failed", StringComparison.Ordinal) || state is
            "canceled" or "cancelled" or "automationcanceled" or "automationcancelled";
        if (!pending && !success && !failed)
            return new(true, false, "This migration has started or its state is unknown. Stop it before removing its queue record.");

        var requestedSnapshot = deleteSafetySnapshotUuid.HasValue && !pending
            ? await MigrationSafetySnapshotRemoval.ReadAsync(db, item, ct)
            : null;
        if (deleteSafetySnapshotUuid.HasValue &&
            (requestedSnapshot is null || requestedSnapshot.SnapshotUuid != deleteSafetySnapshotUuid.Value))
            return new(true, false, "The recorded safety snapshot changed or could not be verified. Reopen Remove and review the current choice.");

        var held = await db.Set<MigrationRunLease>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        var legacyWaveFailure = failed && await MigrationQueueRemovalEvidence
            .IsLegacyManualWaveRoutingFailureAsync(db, item, held, ct);
        var localBusy = MigrationStoppedJobReleaseService.LocalBusy(runner);
        var noActiveVmdksFailure = failed && !localBusy && held is { Mode: "Manual" } &&
            !await MigrationQueueRemovalEvidence.CanReleaseBatchAsync(db, held, ct) &&
            await MigrationQueueRemovalEvidence.IsLegacyManualNoActiveVmdksFailureAsync(db, item, held, ct);
        if (noActiveVmdksFailure && !legacyManualReviewed)
            return new(true, false,
                "This manual migration found no active VMDK attachments before Proxmox import. An ONTAP safety snapshot may have been created. Confirm that the original BareProx run and its external jobs have stopped before releasing the queue lock. VM disks and logs are kept.",
                RequiresLegacyManualReview: true);
        var reviewedLegacyManual = legacyWaveFailure || noActiveVmdksFailure;
        var stoppedManual = failed && !localBusy &&
            await MigrationQueueRemovalEvidence
                .IsStoppedManualWaveFailureAsync(db, item, held, ct);
        var reviewedStoppedManual = stoppedManual &&
            (legacyManualReviewed || await db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(x => x.ItemId == id &&
                    x.Step == MigrationQueueRemovalEvidence.StoppedManualReviewedStep, ct));
        if (stoppedManual && !reviewedStoppedManual)
            return new(true, false,
                "This idle Failed/Canceled manual QCOW2/RAW job has retained migration locks. Confirm that every original BareProx process and ONTAP clone/VMware/Proxmox job is stopped, and that destination files are safe before releasing the queue and VM locks. The selected safety snapshot option still applies. VM disks and logs are kept.",
                RequiresLegacyManualReview: true);
        if (legacyWaveFailure && !legacyManualReviewed)
            return new(true, false,
                "A legacy manual conversion failed before disk conversion, after taking a safety snapshot. Confirm all BareProx instances and ONTAP jobs have stopped. The selected safety snapshot option still applies. VM disks and logs are kept.",
                RequiresLegacyManualReview: true);
        if (pending)
        {
            var playback = MigrationQueuePlayback.ReadState();
            if ((playback.Active && playback.AcceptedIds.Contains(id)) ||
                await MigrationRecoveryEvidence.QueueIdsRequiringRetention(db).AnyAsync(x => x == id, ct) ||
                await db.Set<MigrationQueueLog>().AnyAsync(x => x.ItemId == id && x.Step == "NativeParallelAdmission", ct))
                return new(true, false, "This job was admitted or retains execution ownership. Cancel it and wait for its workers to stop before removing it.");
        }
        else
        {
            if (localBusy)
                return new(true, false, "Migration workers are still active. Wait for them to finish draining, then remove this job. It has not been hidden or deleted.");
            if (failed)
            {
                if (!reviewedLegacyManual && !reviewedStoppedManual &&
                    !await MigrationQueueRemovalEvidence.CanReleaseReservationsAsync(db, id, held, ct))
                    return new(true, false, "Original worker ownership or external completion remains unverified. Check Logs and the stopped ONTAP/VMware/Proxmox operations before removing this migration.");
            }
            else if ((held is not null &&
                    !await MigrationQueueRemovalEvidence.CanReleaseBatchAsync(db, held, ct) &&
                    !(held.Mode == "Manual" && held.Token != Guid.Empty &&
                        await MigrationQueueRemovalEvidence.CompletedIdsOutsideManualRun(db, held)
                            .AnyAsync(queueId => queueId == id, ct))) ||
                await db.Set<MigrationNativeAttemptLease>().AnyAsync(x => x.QueueItemId == id, ct) ||
                await db.Set<MigrationNativeExecutionLease>().AnyAsync(x => x.QueueItemId == id, ct) ||
                await MigrationRecoveryEvidence.HasRetainedCutoverSlotForQueueAsync(db, id, ct))
                return new(true, false, "The completed job still has active or unverified migration ownership. Inspect Recovery before removing it.");

            if (reviewedStoppedManual &&
                !await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                    x.ItemId == id && x.Step ==
                        MigrationQueueRemovalEvidence.StoppedManualReviewedStep, ct))
            {
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = id, ServerName = item.Name, Utc = DateTime.UtcNow,
                    Step = MigrationQueueRemovalEvidence.StoppedManualReviewedStep,
                    Level = "Warning",
                    Message = "Operator confirmed the stopped manual QCOW2/RAW attempt's remote ONTAP/VMware/Proxmox work was independently reviewed. Database removal authorized; snapshots, VM files and original logs remain. No remote completion was inferred from the stopped worker."
                });
                await db.SaveChangesAsync(ct);
            }

            // Shared-wave cleanup needs every original member's queue plan,
            // including failed/canceled VMs. Preserve it until the exact wave
            // snapshot is gone. Older failed runs without terminal-clone
            // evidence keep their existing manual-cleanup/removal behavior.
            var preserveSharedCleanup = success || await db.Set<MigrationQueueLog>().AnyAsync(x =>
                x.ItemId == id && x.Step == BareProx.Services.Migration.Planning.NativeSharedWaveCleanupExitJournal.ExitStep, ct);
            if ((success &&
                await db.Set<MigrationQueueLog>().AnyAsync(p => p.ItemId == id &&
                    p.Step == NativeOntapSnapshotCleanupWorker.PendingStep && p.DataJson != null &&
                    !db.Set<MigrationQueueLog>().Any(d => d.ItemId == id &&
                        d.Step == NativeOntapSnapshotCleanupWorker.DeletedStep && d.DataJson == p.DataJson), ct)) ||
                (preserveSharedCleanup && await db.Set<MigrationQueueLog>().AnyAsync(p => p.ItemId == id &&
                    p.Step == BareProx.Services.Migration.Planning.NativeSharedCutoverWaveJournal.SnapshotStep &&
                    p.DataJson != null &&
                    !db.Set<MigrationQueueLog>().Any(d => d.ItemId == id &&
                        d.Step == BareProx.Services.Migration.Planning.NativeSharedWaveSnapshotCleanupWorker.DeletedStep &&
                        d.DataJson == p.DataJson), ct)))
            {
                if (requestedSnapshot is not null)
                    await MigrationSafetySnapshotRemoval.StageRequestAsync(db, item, requestedSnapshot, ct);
                // A terminal migration can request Remove immediately.
                // Keep its original immutable queue plan and snapshot receipt
                // so the independent ONTAP cleanup worker can delete the exact
                // cutover snapshot. The idle reconciler will physically delete
                // this row AFTER cleanup confirms absence. No hiding/archiving.
                if (!await db.Set<MigrationQueueLog>().AnyAsync(x => x.ItemId == id &&
                    x.Step == DeferredUntilSnapshotCleanupStep, ct))
                {
                    db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                        ItemId = id, ServerName = item.Name, Utc = DateTime.UtcNow,
                        Step = DeferredUntilSnapshotCleanupStep, Level = "Info",
                        Message = "Operator requested queue removal. Queue record retained until required ONTAP cutover snapshot cleanup is confirmed; automatic removal will follow. Failed-job recovery records, safety snapshots, disks and logs are preserved until normal stopped-job removal."
                    });
                }
                await db.SaveChangesAsync(ct);
                // For a reviewed SINGLE failed Manual batch, cleanup runs
                // independently. Do not hold the entire global queue mutex
                // during a potentially lengthy ONTAP snapshot deletion.
                // The original failed VM's attempt/VMID reservation remains
                // until this deferred Remove can safely finish.
                var reviewedOwnerUnlocked = reviewedStoppedManual && held is not null;
                if (reviewedOwnerUnlocked)
                    await RetireReviewedIdleGlobalOwnerAsync(db, item, held!, ct);
                await tx.CommitAsync(ct);
                // The operator stop generation is process-local and must not
                // strand a future Play once its exact global lease was retired.
                if (reviewedOwnerUnlocked)
                    MigrationAutomationQueueStageController
                        .ResetOperatorStopAfterQueueRecovery(runner);
                return new(true, false,
                    reviewedOwnerUnlocked
                        ? "Remove scheduled. The stopped queue lock was released."
                        : "Remove scheduled.",
                    Scheduled: true);
            }
        }

        if (requestedSnapshot is not null)
            await MigrationSafetySnapshotRemoval.StageRequestAsync(db, item, requestedSnapshot, ct);
        if (legacyWaveFailure)
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                ItemId = id, ServerName = item.Name, Utc = DateTime.UtcNow,
                Step = "LegacyManualWaveRoutingFailureReviewed", Level = "Warning",
                Message = "Operator reviewed stopped BareProx instances and external ONTAP work. Exact pre-conversion manual QCOW2/RAW routing failure verified. Database reservations removed. VM files and logs are kept. The selected safety snapshot option is recorded separately."
            });
        if (noActiveVmdksFailure)
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                ItemId = id, ServerName = item.Name, Utc = DateTime.UtcNow,
                Step = MigrationQueueRemovalEvidence.LegacyManualNoActiveVmdksReviewedStep, Level = "Warning",
                DataJson = MigrationDistributedStopWatcher.LeaseTag(held!.Token),
                Message = "Operator confirmed the stopped Manual run and its external work were reviewed. The original run found no active VMDKs before Proxmox import. VM files and logs are kept." });
        if (failed)
        {
            if (db is MigrationDbContext)
                await db.Set<MigrationNativeCutoverLease>().Where(x => x.QueueItemId == id).ExecuteDeleteAsync(ct);
            await db.Set<MigrationNativeExecutionLease>().Where(x => x.QueueItemId == id).ExecuteDeleteAsync(ct);
            await db.Set<MigrationNativeAttemptLease>().Where(x => x.QueueItemId == id).ExecuteDeleteAsync(ct);
        }
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog { ItemId = id, ServerName = item.Name,
            Utc = DateTime.UtcNow, Step = MigrationSafetySnapshotRemoval.QueueRemovedStep, Level = "Info",
            // Preserve identity for historical logs without keeping an active
            // source/VMID reservation or copying any saved guest credentials.
            DataJson = JsonSerializer.Serialize(new { QueueId = id, item.Name, item.Status,
                item.VmId, item.Uuid, item.VmxPath, item.ClusterIdAtQueue }),
            Message = "Operator removed the queue database row and its stopped source/VMID/execution reservations. Migration logs and VM disks were kept. Any requested safety snapshot deletion is handled separately. New queue attempts still require live destination/source validation." });
        await db.SaveChangesAsync(ct);
        if (await db.Set<MigrationQueueItem>().Where(x => x.Id == id && x.Status == item.Status).ExecuteDeleteAsync(ct) != 1)
            throw new InvalidOperationException("Queue state changed during removal. All changes were rolled back.");

        var noOwners = !await db.Set<MigrationNativeAttemptLease>().AnyAsync(ct) &&
            !await db.Set<MigrationNativeExecutionLease>().AnyAsync(ct) &&
            !await MigrationRecoveryEvidence.HasRetainedCutoverSlotsAsync(db, ct);
        var statuses = await db.Set<MigrationQueueItem>().AsNoTracking().Select(x => x.Status).ToArrayAsync(ct);
        var noStarted = statuses.All(s => s is "Queued" or "AutomationPending" or "Done" or "Completed" or
            "Archived" or "Canceled" or "Cancelled" or "AutomationCanceled" or "AutomationCancelled" ||
            s.EndsWith("Failed", StringComparison.OrdinalIgnoreCase));
        if (!MigrationStoppedJobReleaseService.LocalBusy(runner) && noOwners && noStarted && held is not null &&
            (reviewedLegacyManual || reviewedStoppedManual ||
             await MigrationQueueRemovalEvidence.CanReleaseBatchAsync(db, held, ct)))
        {
            if (await db.Set<MigrationRunLease>().Where(x => x.Id == 1 && x.Token == held.Token &&
                x.Owner == held.Owner && x.Mode == held.Mode).ExecuteDeleteAsync(ct) != 1)
                throw new InvalidOperationException("Migration owner changed. Queue removal was rolled back.");
        }
        var resetStop = !MigrationStoppedJobReleaseService.LocalBusy(runner) && noOwners && noStarted &&
            !await db.Set<MigrationRunLease>().AnyAsync(ct);
        await MigrationGuestPrepQueueCleanup.DeleteOrphansAfterQueueRemovalAsync(db, new[] { id }, ct);
        await tx.CommitAsync(ct);
        if (requestedSnapshot is not null)
            MigrationSafetySnapshotRemoval.RequestSweep();
        if (resetStop) MigrationAutomationQueueStageController.ResetOperatorStopAfterQueueRecovery(runner);
        return new(true, true, "");
    }

    // A single, terminal, explicitly reviewed manual QCOW2/RAW owner
    // must not keep the entire queue locked while shared ONTAP cleanup
    // finishes. The per-VM source/target reservations are NOT retired here.
    // Call only under the queue gate + caller's SQLite write transaction.
    private static async Task RetireReviewedIdleGlobalOwnerAsync(
        DbContext db, MigrationQueueItem item, MigrationRunLease held, CancellationToken ct)
    {
        if (db is not MigrationDbContext || held.Mode != "NativeBatch" ||
            !MigrationQueueControlGate.IsStoppedLocalOwner(held.Owner, held.AcquiredUtc) ||
            await db.Set<MigrationQueueItem>().AsNoTracking()
                .CountAsync(x => x.Status != "Archived", ct) != 1)
            throw new InvalidOperationException(
                "The original failed Manual queue owner is not independently idle. Global lock retained.");

        // Admission and exact persisted attempt/source/target were already
        // checked by IsStoppedManualWaveFailureAsync. Recheck against
        // current SQLite contents before making any durable state change.
        if (!await MigrationQueueRemovalEvidence
                .IsStoppedManualWaveFailureAsync(db, item, held, ct))
            throw new InvalidOperationException(
                "Manual batch identity changed. Deferred Remove kept its recovery lock.");
        var claim = await db.Set<MigrationNativeAttemptLease>()
            .SingleAsync(x => x.QueueItemId == item.Id, ct);
        if (claim.State != BareProx.Services.Migration.Planning.NativeParallelOwnership.FailedRetainedState &&
            claim.State != "Running")
            throw new InvalidOperationException("Manual attempt state cannot be retired after Stop.");
        claim.State = BareProx.Services.Migration.Planning.NativeParallelOwnership.FailedRetainedState;
        var tag = MigrationDistributedStopWatcher.LeaseTag(held.Token);
        var attemptTag = MigrationDistributedStopWatcher.NativeAttemptTag(claim.Token);
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(log =>
            log.ItemId == item.Id &&
            log.Step == BareProx.Services.Migration.Planning.NativeParallelOwnership.FailedExitStep &&
            log.DataJson == attemptTag, ct))
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow,
                Step = BareProx.Services.Migration.Planning.NativeParallelOwnership.FailedExitStep,
                DataJson = attemptTag, Level = "Warning",
                Message = "Operator verified the original Manual batch and external jobs have exited. Deferred Remove preserves failed VM ownership until ONTAP snapshot cleanup finishes."
            });
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
            ItemId = 0, Utc = DateTime.UtcNow,
            Step = MigrationQueueRemovalEvidence.ReviewedIdleBatchExitedStep,
            DataJson = tag, Level = "Warning",
            Message = "Original single failed Manual NativeBatch reviewed and inactive. Global mutex released while independent wave cleanup continues; per-VM source/VMID claims still retained."
        });
        await db.SaveChangesAsync(ct);
        if (!await BareProx.Services.Migration.Planning.NativeParallelOwnership
                .OnlyExitedFailedOwnersRemainAsync(db, ct))
            throw new InvalidOperationException(
                "Failed Manual batch claim audit did not pass; original queue lock remains.");
        if (await db.Set<MigrationRunLease>().Where(run =>
            run.Id == 1 && run.Token == held.Token &&
            run.Owner == held.Owner && run.Mode == "NativeBatch")
            .ExecuteDeleteAsync(ct) != 1)
            throw new InvalidOperationException("Original Manual batch changed while unlocking; rollback.");
    }

    // Older Remove acknowledged success by writing OperatorQueueHidden while
    // leaving the row/identity behind. Finish those already-requested removals
    // automatically once the same stopped-owner checks succeed.
    internal static async Task<int> RemovePreviouslyHiddenAsync(DbContext db,
        IMigrationQueueRunner runner, CancellationToken ct)
    {
        if (db is not MigrationDbContext || !db.Database.IsSqlite() ||
            MigrationStoppedJobReleaseService.LocalBusy(runner)) return 0;
        var ids = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => db.Set<MigrationQueueLog>().Any(log => log.ItemId == x.Id &&
                (log.Step == MigrationQueueRemovalEvidence.HiddenStep ||
                 log.Step == DeferredUntilSnapshotCleanupStep)))
            .OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync(ct);
        var removed = 0;
        foreach (var id in ids)
            if ((await RemoveAsync(db, runner, id, ct)).Removed) removed++;
        return removed;
    }
}
