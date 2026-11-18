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

// BareProx — consolidated migration configuration and recovery evidence.
// Original declarations and per-file namespaces remain independently scoped.


// ===== MigrationRecoveryEvidence.cs (original declarations) =====
namespace BareProx.Services.Migration.Recovery
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// Database-only evidence that a queue identity must survive removal/recovery.
/// This query never proves that infrastructure is idle or cleanup is safe.
/// </summary>
public static class MigrationRecoveryEvidence
{
    // Keep this composable so callers filter/count on the database. Duplicate
    // log rows are harmless for Contains/Any; bounded inventories use Distinct.
    public static IQueryable<int> QueueIdsRequiringRetention(DbContext db)
    {
        var logged = db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(log =>
                log.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep ||
                log.Step == "RawCutoverIntent" ||
                log.Step == "VmdkCutoverIntent" ||
                log.Step == NativeManualDiskExecutionService.StartedStep ||
                // Verified stopped-job retirement releases execution locks, not
                // the original source/VMID recovery identity.
                log.Step == MigrationStoppedJobReleaseService.RetainedStep ||
                log.Step == NativeOntapSnapshotCleanupWorker.PendingStep ||
                // A native attempt-specific stop fence is durable evidence
                // of an uncertain worker, even if a route receipt is absent
                // or an operator changed the visible status to Failed.
                log.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep)
            .Select(log => log.ItemId);

        // The independent cutover table exists ONLY in the dedicated
        // migration database. Do not query an unmapped entity against the
        // legacy ApplicationDbContext during the guarded store transition.
        // A cutover claim retains its queue identity even when its visible
        // status was reset or a historical log is absent.
        return db is MigrationDbContext
            ? logged
                .Union(db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                    .Select(x => x.QueueItemId))
                .Union(db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                    .Select(x => x.QueueItemId))
                .Union(db.Set<MigrationNativeCutoverLease>().AsNoTracking()
                    .Select(x => x.QueueItemId))
            : logged;
    }

    public static Task<bool> HasRetainedCutoverSlotsAsync(
        DbContext db, CancellationToken ct = default) =>
        db is MigrationDbContext
            ? db.Set<MigrationNativeCutoverLease>().AsNoTracking().AnyAsync(ct)
            : Task.FromResult(false);

    public static Task<bool> HasRetainedCutoverSlotForQueueAsync(
        DbContext db, int queueId, CancellationToken ct = default) =>
        db is MigrationDbContext
            ? db.Set<MigrationNativeCutoverLease>().AsNoTracking()
                .AnyAsync(x => x.QueueItemId == queueId, ct)
            : Task.FromResult(false);

    /// <summary>
    /// Active queue identities, plus failed/canceled attempts with durable
    /// route, disk or snapshot recovery intent, must continue to exclude
    /// competing VMware sources and target VMIDs. Centralizing this
    /// composable filter keeps queue add/edit, batch planning and final
    /// route admission on the same fail-closed policy.
    ///
    /// Done/Completed and Archived remain historical/terminal according to
    /// the existing migration admission policy. Their actual Proxmox target
    /// availability is checked again by the remote destination preflight;
    /// this database query is not infrastructure proof.
    /// </summary>
    public static IQueryable<MigrationQueueItem> QueueRowsHoldingSourceOrTarget(
        DbContext db)
    {
        var retained = QueueIdsRequiringRetention(db);
        var activeOrRecoverable = db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => x.Status != "Done" && x.Status != "Completed" &&
                x.Status != "Archived" &&
                (!x.Status.EndsWith("Failed") && x.Status != "Canceled" &&
                 x.Status != "Cancelled" && x.Status != "AutomationCanceled" &&
                 x.Status != "AutomationCancelled" ||
                 retained.Contains(x.Id)));

        // A terminal label is not proof that a durable native cutover owner
        // was retired. Even Done/Completed/Archived rows must keep excluding
        // their source and target while an exact cutover slot survives. This
        // dedicated-store-only union avoids querying an unmapped cutover
        // entity against the legacy MainDB context during migration cutover.
        if (db is MigrationDbContext)
        {
            var terminalWithCutoverOwner = db.Set<MigrationQueueItem>()
                .AsNoTracking().Where(item =>
                    db.Set<MigrationNativeCutoverLease>().Any(slot =>
                        slot.QueueItemId == item.Id));
            return activeOrRecoverable.Union(terminalWithCutoverOwner);
        }

        return activeOrRecoverable;
    }
}
}

// ===== MigrationQueueRemovalEvidence.cs (original declarations) =====
namespace BareProx.Services.Migration.Recovery
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// Stopped-owner retirement and terminal removal use original dispatcher/attempt exit
/// receipts across restarts. These attest scoped task exit, never successful
/// migration or remote job completion. Unknown owners keep their reservations.
/// Call only under the queue gate and the caller's serializable transaction.
/// </summary>
internal static class MigrationQueueRemovalEvidence
{
    // Historical soft-removal receipt. New removals delete the row; the idle
    // reconciler finishes old requests after the original owner has stopped.
    internal const string HiddenStep = "OperatorQueueHidden";

    internal static async Task<bool> CanReleaseBatchAsync(DbContext db,
        MigrationRunLease? held, CancellationToken ct) => held is null ||
        (held.Token != Guid.Empty && held.Mode is
            ("NativeBatch" or "NativeWindows" or "NativeLinux" or "LegacyWindows" or "Manual" or "LegacyResume") &&
         (MigrationQueueControlGate.IsStoppedLocalOwner(held.Owner, held.AcquiredUtc) ||
          await DispatcherExitedAsync(db, held.Token, held.Mode, ct)));

    // The standalone Manual runner writes an Item receipt before source work
    // and atomically with its terminal status. A historical completion with
    // no such activity during the held run is outside that run's batch audit.
    internal static IQueryable<int> CompletedIdsOutsideManualRun(
        DbContext db, MigrationRunLease held)
    {
        var runActivity = db.Set<MigrationQueueLog>().AsNoTracking().Where(log =>
            log.Step == "Item" && log.Utc >= held.AcquiredUtc);
        return db.Set<MigrationQueueItem>().AsNoTracking().Where(item =>
            (item.Status == "Done" || item.Status == "Completed") &&
            item.CreatedAtUtc < held.AcquiredUtc &&
            !runActivity.Any(log => log.ItemId == item.Id))
            .Select(item => item.Id);
    }

    internal static async Task<bool> CanReleaseReservationsAsync(DbContext db,
        int id, MigrationRunLease? held, CancellationToken ct)
    {
        if (!await CanReleaseBatchAsync(db, held, ct))
            return false;

        var claim = await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == id, ct);
        var execution = await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == id, ct);
        MigrationNativeCutoverLease? slot = db is MigrationDbContext
            ? await db.Set<MigrationNativeCutoverLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == id, ct) : null;
        var queue = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id, ct);
        if (queue is null || (claim is not null && (claim.Token == Guid.Empty ||
                string.IsNullOrWhiteSpace(claim.Owner) || claim.TargetVmId != queue.VmId ||
                claim.SourceVmxPath != queue.VmxPath || claim.SourceBiosUuid !=
                    NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid))) ||
            (slot is not null && (slot.TargetVmId != queue.VmId || slot.ClusterId != queue.ClusterIdAtQueue)))
            return false;
        // A receipt for a different attempt/batch must never retire this VM.
        if ((execution is not null && (claim is null || execution.AttemptToken != claim.Token ||
                execution.RunLeaseToken == Guid.Empty || execution.Mode is not ("NativeWindows" or "NativeLinux") ||
                !NativeDiskCutoverOwnership.IsAttemptOwner(execution.WorkerOwner, claim.Token))) ||
            (slot is not null && (execution is null || slot.AttemptToken != execution.AttemptToken ||
                slot.BatchRunLeaseToken != execution.RunLeaseToken || slot.Owner != execution.WorkerOwner)))
            return false;

        bool exactAttemptExited = false;
        if (claim is not null && claim.Token != Guid.Empty && claim.State == NativeParallelOwnership.FailedRetainedState)
        {
            var tag = MigrationDistributedStopWatcher.NativeAttemptTag(claim.Token);
            exactAttemptExited = await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.ItemId == id && x.Step == NativeParallelOwnership.FailedExitStep &&
                x.DataJson == tag && x.Level == "Warning", ct);
        }
        var executionExited = execution is null ||
            MigrationQueueControlGate.IsStoppedLocalOwner(execution.WorkerOwner, execution.AcquiredUtc) ||
            exactAttemptExited || await DispatcherExitedAsync(db, execution.RunLeaseToken, execution.Mode, ct);
        if (!executionExited) return false;

        if (claim is not null &&
            !MigrationQueueControlGate.IsStoppedLocalOwner(claim.Owner, claim.AcquiredUtc) &&
            !exactAttemptExited &&
            !(execution is not null && executionExited) &&
            !(held is not null && claim.Owner == held.Owner &&
                await DispatcherExitedAsync(db, held.Token, held.Mode, ct)))
            return false;
        if (slot is not null && !MigrationQueueControlGate.IsStoppedLocalOwner(slot.Owner, slot.AcquiredUtc) &&
            !(execution is not null && executionExited))
            return false;
        return true;
    }

    // An older standalone Manual runner took a safety snapshot, then failed
    // at the FIRST statement of the converter because a wave was missing.
    // Only an explicit operator-reviewed Remove can reconcile this exact
    // pre-conversion failure. No generic Failed/idle/expired lease shortcut.
    internal static async Task<bool> IsLegacyManualWaveRoutingFailureAsync(
        DbContext db, MigrationQueueItem item, MigrationRunLease? held, CancellationToken ct)
    {
        const string ownerPrefix = "manual-";
        const string failureSuffix = "): Manual QCOW2/RAW requires the common ONTAP wave snapshot; per-VM cutover snapshots are retired.";
        if (item.Status != "Failed" || item.OutputDiskModeAtQueue is not (2 or 3) ||
            held is null || held.Mode != "Manual" || held.Token == Guid.Empty ||
            held.Owner is null || !held.Owner.StartsWith(ownerPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(held.Owner[ownerPrefix.Length..], "N", out _))
            return false;

        // Other workers, claims and retained intents must never be unlocked
        // by a legacy one-VM recovery exception.
        if (await db.Set<MigrationNativeAttemptLease>().AsNoTracking().AnyAsync(ct) ||
            await db.Set<MigrationNativeExecutionLease>().AsNoTracking().AnyAsync(ct) ||
            (db is MigrationDbContext &&
             await db.Set<MigrationNativeCutoverLease>().AsNoTracking().AnyAsync(ct)) ||
            await MigrationRecoveryEvidence.QueueIdsRequiringRetention(db).AnyAsync(ct) ||
            await db.Set<MigrationQueueItem>().AsNoTracking().AnyAsync(q =>
                q.Id != item.Id && q.Status != "Queued" &&
                q.Status != "AutomationPending" && q.Status != "Done" &&
                q.Status != "Completed" && q.Status != "Archived", ct))
            return false;

        // The successful safety-snapshot receipt must precede the exact
        // synchronous pre-conversion exception in the SAME lease lifetime.
        // Snapshot itself is never removed or assumed to be quiescent.
        var logs = db.Set<MigrationQueueLog>().AsNoTracking().Where(x => x.ItemId == item.Id);
        var failures = await logs.CountAsync(x => x.Utc >= held.AcquiredUtc &&
            x.Step == "Item" && x.Level == "Error" && x.Message != null &&
            x.Message.StartsWith("Processing failed (run ") &&
            x.Message.EndsWith(failureSuffix), ct);
        if (failures != 1 || !await logs.AnyAsync(x =>
                x.Utc >= held.AcquiredUtc && x.Step == "Snapshot" && x.Level == "Info", ct))
            return false;
        return !await logs.AnyAsync(x =>
            x.Step == NativeManualDiskExecutionService.StartedStep ||
            x.Step == NativeManualDiskExecutionService.ReadyStep ||
            x.Step == "RawCutoverIntent" || x.Step == "VmdkCutoverIntent" ||
            x.Step == NativeMixedManualCloneAdmission.AdmissionStep ||
            x.Step == NativeMixedManualCloneWorker.SafetyIntentStep, ct);
    }

    internal const string LegacyManualNoActiveVmdksReviewedStep = "LegacyManualNoActiveVmdksFailureReviewed";

    // The standalone runner can fail while reading the safety snapshot's VMX
    // after power verification. The snapshot POST may already have succeeded.
    // Require the original run's exact trace and explicit operator review.
    internal static async Task<bool> IsLegacyManualNoActiveVmdksFailureAsync(
        DbContext db, MigrationQueueItem item, MigrationRunLease held, CancellationToken ct)
    {
        const string ownerPrefix = "manual-";
        const string failurePrefix = "Processing failed (run ";
        const string failureSuffix = "): No active VMDK attachments found in powered-off VMware VMX.";
        const string powerPrefix = "Manual source confirmed safe for powered-off migration using ";
        if (item.Status != "Failed" || item.NativeQcow2SelectedAtQueue ||
            item.OutputDiskModeAtQueue is not (null or 0) ||
            held.Mode != "Manual" || held.Token == Guid.Empty ||
            held.Owner is null || !held.Owner.StartsWith(ownerPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(held.Owner[ownerPrefix.Length..], "N", out _))
            return false;

        var allLogs = db.Set<MigrationQueueLog>().AsNoTracking();
        var logs = allLogs.Where(x => x.ItemId == item.Id && x.Utc >= held.AcquiredUtc);
        var failure = await logs.Where(x => x.Step == "Item" && x.Level == "Error" &&
                x.Message.StartsWith(failurePrefix) && x.Message.EndsWith(failureSuffix))
            .OrderBy(x => x.Id).Select(x => new { x.Id, x.Message }).Take(2).ToArrayAsync(ct);
        if (failure.Length != 1 ||
            !Guid.TryParseExact(failure[0].Message[failurePrefix.Length..^failureSuffix.Length], "N", out var runId))
            return false;

        var startPrefix = "Processing start (run " + runId.ToString("N") + ", worker ";
        var starts = await logs.Where(x => x.Step == "Item" && x.Level == "Info" &&
                x.Message.StartsWith("Processing start (run "))
            .OrderBy(x => x.Id).Select(x => new { x.Id, x.Message }).Take(2).ToArrayAsync(ct);
        if (starts.Length != 1 || starts[0].Id >= failure[0].Id ||
            !starts[0].Message.StartsWith(startPrefix, StringComparison.Ordinal))
            return false;

        if (!await logs.AnyAsync(x => x.Id > starts[0].Id && x.Id < failure[0].Id &&
                x.Step == "ManualPowerPreflight" && x.Level == "Info" &&
                x.Message.StartsWith(powerPrefix), ct) ||
            await logs.AnyAsync(x =>
                (x.Id > starts[0].Id && (x.Step == "Snapshot" ||
                    x.Step == MigrationSourceManifestService.Step)) ||
                (x.Id > failure[0].Id && x.Step == "Item"), ct))
            return false;

        // Older terminal failures are irrelevant to this run. Another
        // current failure or nonterminal worker may still need the singleton.
        var otherRunActivity = allLogs.Where(log => log.Step == "Item" &&
            log.Utc >= held.AcquiredUtc);
        return !await MigrationRecoveryEvidence.QueueIdsRequiringRetention(db).AnyAsync(id => id == item.Id, ct) &&
            !await db.Set<MigrationNativeAttemptLease>().AnyAsync(ct) &&
            !await db.Set<MigrationNativeExecutionLease>().AnyAsync(ct) &&
            !await MigrationRecoveryEvidence.HasRetainedCutoverSlotsAsync(db, ct) &&
            !await db.Set<MigrationQueueItem>().AsNoTracking().AnyAsync(q =>
                q.Id != item.Id && q.Status != "Archived" && q.Status != "Done" && q.Status != "Completed" &&
                (otherRunActivity.Any(log => log.ItemId == q.Id) ||
                 !(q.Status == "Queued" || q.Status == "AutomationPending" ||
                    q.Status.EndsWith("Failed") || q.Status == "Canceled" || q.Status == "Cancelled" ||
                    q.Status == "AutomationCanceled" || q.Status == "AutomationCancelled")), ct);
    }

    // An interrupted manual native wave MAY have accepted ONTAP clone work.
    // Only the explicitly reviewed Remove action can retire that attempt's
    // claims, and only after exact Stop, original dispatcher exit and global
    // mutex release are durably proven. This does not infer remote completion.
    internal const string StoppedManualReviewedStep = "OperatorStoppedManualWaveExternallyReviewed";
    internal const string ReviewedIdleBatchExitedStep = "OperatorReviewedIdleBatchExited";

    internal static async Task<bool> IsStoppedManualWaveFailureAsync(
        DbContext db, MigrationQueueItem item, MigrationRunLease? held, CancellationToken ct)
    {
        if (db is not MigrationDbContext ||
            item.NativeQcow2SelectedAtQueue ||
            item.OutputDiskModeAtQueue is not (2 or 3) ||
            item.Status is not ("Canceled" or "Failed"))
            return false;
        // Support three guarded cases: an already stopped NativeBatch,
        // a restarted local NativeBatch whose global mutex was retired, or
        // ONE terminal failed job with an idle, stopped local batch owner.
        // The last case requires explicit remote-operations review in Remove.
        bool idleSingleton = held is not null &&
            held.Mode == "NativeBatch" &&
            MigrationQueueControlGate.IsStoppedLocalOwner(held.Owner, held.AcquiredUtc) &&
            await db.Set<MigrationQueueItem>().AsNoTracking()
                .CountAsync(x => x.Status != "Archived", ct) == 1;
        var claim = await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == item.Id, ct);
        var execution = await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == item.Id, ct);
        var slot = await db.Set<MigrationNativeCutoverLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == item.Id, ct);
        if (claim is null || claim.Token == Guid.Empty ||
            (claim.State != NativeParallelOwnership.FailedRetainedState &&
             !(idleSingleton && claim.State == "Running")) ||
            execution is null || execution.Mode != "Manual" ||
            execution.AttemptToken != claim.Token ||
            execution.RunLeaseToken == Guid.Empty ||
            !NativeDiskCutoverOwnership.IsAttemptOwner(execution.WorkerOwner, claim.Token) ||
            item.VmId != claim.TargetVmId || item.VmxPath != claim.SourceVmxPath ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid) != claim.SourceBiosUuid ||
            (slot is not null && (slot.AttemptToken != claim.Token ||
                slot.BatchRunLeaseToken != execution.RunLeaseToken ||
                slot.Owner != execution.WorkerOwner ||
                slot.TargetVmId != claim.TargetVmId ||
                slot.ClusterId != item.ClusterIdAtQueue)))
            return false;

        var original = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == item.Id &&
                x.Step == NativeMixedManualCloneAdmission.AdmissionStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct);
        if (original.Length != 1 || string.IsNullOrWhiteSpace(original[0]))
            return false;
        NativeMixedManualCloneAdmission.Receipt? receipt;
        try { receipt = JsonSerializer.Deserialize<NativeMixedManualCloneAdmission.Receipt>(original[0]!); }
        catch (JsonException) { return false; }
        if (receipt is null || receipt.QueueId != item.Id ||
            receipt.WorkerMode != "Manual" || receipt.DiskMode != item.OutputDiskModeAtQueue ||
            receipt.AttemptToken != claim.Token ||
            receipt.BatchToken != execution.RunLeaseToken ||
            receipt.TargetVmId != claim.TargetVmId ||
            receipt.SourceVmxPath != claim.SourceVmxPath ||
            receipt.SourceBiosUuid != claim.SourceBiosUuid ||
            receipt.QueueSha256 != NativeVmdkQueueReceipt.Fingerprint(item))
            return false;

        var logs = db.Set<MigrationQueueLog>().AsNoTracking();
        var batchTag = MigrationDistributedStopWatcher.LeaseTag(execution.RunLeaseToken);
        var attemptTag = MigrationDistributedStopWatcher.NativeAttemptTag(claim.Token);
        if (idleSingleton && held is not null &&
            held.Token == execution.RunLeaseToken &&
            held.Owner == claim.Owner &&
            await logs.CountAsync(x => x.ItemId == item.Id &&
                x.Step == NativeMixedManualCloneAdmission.AdmissionStep, ct) == 1)
            return true;
        if (held is not null) return false;
        var exactAttemptExited = await logs.CountAsync(x =>
            x.ItemId == item.Id && x.Step == NativeParallelOwnership.FailedExitStep &&
            x.DataJson == attemptTag && x.Level == "Warning", ct) == 1;
        if (!exactAttemptExited) return false;
        var stoppedBatch = await logs.CountAsync(x =>
                x.Step == MigrationDistributedStopWatcher.RequestStep &&
                x.DataJson == batchTag, ct) == 1 &&
            await logs.CountAsync(x =>
                x.Step == "OperatorDistributedNativeWorkerExited" &&
                x.DataJson == batchTag && x.Level == "Warning", ct) == 1 &&
            await logs.CountAsync(x =>
                x.Step == "OperatorStoppedNativeBatchReleased" &&
                x.DataJson == batchTag, ct) == 1;
        var restartedBatch = await logs.CountAsync(x =>
            x.Step == MigrationStartupRecoveryService.RestartExitedStep &&
            x.DataJson == batchTag && x.Level == "Warning", ct) == 1;
        var reviewedIdleBatch = await logs.CountAsync(x =>
            x.Step == ReviewedIdleBatchExitedStep &&
            x.DataJson == batchTag && x.Level == "Warning", ct) == 1 &&
            await logs.AnyAsync(x => x.ItemId == item.Id &&
                x.Step == StoppedManualReviewedStep, ct);
        if (stoppedBatch || restartedBatch || reviewedIdleBatch)
            return true;

        // Normal NativeBatch settlement can retire only the global singleton
        // after the dispatcher has drained all failed workers, without writing
        // a distributed-Stop/dispatcher-exit receipt. A failed Manual worker
        // still retains its exact per-VM claim and has the original, unique
        // failed-exit and immutable admission proofs checked above. With no
        // global owner, these proofs permit only an explicitly operator-
        // reviewed Remove; they never certify ONTAP clone/VMware/Proxmox work
        // or allow automated cleanup/replay of the source/VMID.
        //
        // If a distributed Stop was requested for this original batch, its
        // dispatcher-exit and stopped-release proofs remain mandatory. Never
        // use the normal-settlement path to bypass a partial/unknown Stop.
        return !await logs.AnyAsync(x =>
            x.Step == MigrationDistributedStopWatcher.RequestStep &&
            x.DataJson == batchTag, ct);
    }

    private static async Task<bool> DispatcherExitedAsync(DbContext db, Guid token,
        string mode, CancellationToken ct)
    {
        if (token == Guid.Empty) return false;
        var step = mode switch {
            "NativeBatch" or "NativeWindows" or "NativeLinux" => "OperatorDistributedNativeWorkerExited",
            "LegacyWindows" => "OperatorDistributedAutomatedWorkerExited",
            "LegacyResume" => "OperatorDistributedResumeWorkerExited",
            "Manual" => "OperatorDistributedManualWorkerExited",
            _ => null
        };
        if (step is null) return false;
        var tag = MigrationDistributedStopWatcher.LeaseTag(token);
        return await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(exit =>
                exit.Step == step && exit.DataJson == tag && exit.Level == "Warning" &&
                db.Set<MigrationQueueLog>().Any(request =>
                    request.Step == MigrationDistributedStopWatcher.RequestStep &&
                    request.DataJson == tag && request.Id < exit.Id), ct);
    }
}
}
