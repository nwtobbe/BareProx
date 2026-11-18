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

using System.Data;
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// The singleton remains NativeBatch for the entire parallel run. Each VM
/// consumes its own non-expiring attempt, OS execution and cutover reservations.
/// Admission journals pin batch membership and settings without a schema change.
/// No clock-based expiry, automatic retry or replacement of retained claims.
/// </summary>
internal static class NativeParallelOwnership
{
    internal const string AdmissionStep = "NativeParallelAdmission";
    internal const string PlanStep = "NativeParallelPlan";
    internal const string RetiredStep = "NativeParallelOwnershipRetired";
    internal const string FailedExitStep = "NativeParallelFailedWorkerExited";
    internal const string DisksReadyStep = "NativeParallelDisksReady";
    internal const string FailedRetainedState = "FailedRetained";
    internal sealed record Plan(string BatchTag, string QueueSha256,
        int MigrationLimit, int CutoverLimit, int[] QueueIds);

    internal static string Owner(Guid attempt) => NativeDiskCutoverOwnership.LinuxOwner(attempt);

    /// <summary>
    /// Only a failed VM whose ORIGINAL scoped worker has durably exited may
    /// coexist with a later independent native batch. This is NOT remote
    /// success or permission to reuse its source, target or recovery files.
    /// Every surviving attempt, execution and cutover row must belong to the
    /// SAME exited failure; orphaned/active/canceled/stop-requested claims
    /// continue to fence ALL admission. Call inside an SQLite transaction at
    /// batch admission and at original-owner retirement.
    /// </summary>
    internal static async Task<bool> OnlyExitedFailedOwnersRemainAsync(
        DbContext db, CancellationToken ct)
    {
        if (db is not MigrationDbContext) return false;

        // Read the three small ownership inventories once. Never infer
        // recovery safety from a Failed label without an exact exited owner.
        var attempts = await db.Set<MigrationNativeAttemptLease>()
            .AsNoTracking().ToListAsync(ct);
        var workers = await db.Set<MigrationNativeExecutionLease>()
            .AsNoTracking().ToListAsync(ct);
        var slots = await db.Set<MigrationNativeCutoverLease>()
            .AsNoTracking().ToListAsync(ct);
        if (attempts.Count == 0)
            return workers.Count == 0 && slots.Count == 0;
        if (workers.Count != attempts.Count ||
            attempts.Select(x => x.QueueItemId).Distinct().Count() != attempts.Count ||
            workers.Select(x => x.QueueItemId).Distinct().Count() != workers.Count ||
            slots.Select(x => x.QueueItemId).Distinct().Count() != slots.Count)
            return false;

        // Previously each failed VM performed a separate queue SELECT and
        // two log EXISTS queries. Batch only the relevant queue identities
        // and exact stop/exit receipts; history unrelated to these attempts
        // does not need to be materialized.
        var ids = attempts.Select(x => x.QueueItemId).ToArray();
        var batchTags = workers.Where(x => x.RunLeaseToken != Guid.Empty)
            .Select(x => MigrationDistributedStopWatcher.LeaseTag(x.RunLeaseToken))
            .Distinct().ToArray();
        var rows = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.Status, x.VmId, x.VmxPath, x.Uuid, x.ClusterIdAtQueue })
            .ToListAsync(ct);
        if (rows.Count != attempts.Count) return false;
        var byId = rows.ToDictionary(x => x.Id);
        var workerById = workers.ToDictionary(x => x.QueueItemId);
        var slotById = slots.ToDictionary(x => x.QueueItemId);
        var receipts = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(log =>
                (ids.Contains(log.ItemId) &&
                    (log.Step == FailedExitStep ||
                     log.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep ||
                     log.Step == "OperatorPendingCancel")) ||
                ((log.Step == MigrationDistributedStopWatcher.RequestStep ||
                  log.Step == "OperatorDistributedNativeWorkerExited" ||
                  log.Step == MigrationStartupRecoveryService.RestartExitedStep ||
                  log.Step == MigrationQueueRemovalEvidence.ReviewedIdleBatchExitedStep) &&
                    batchTags.Contains(log.DataJson!)))
            .Select(log => new { log.ItemId, log.Step, log.DataJson })
            .ToListAsync(ct);
        var exited = receipts.Where(x => x.Step == FailedExitStep)
            .Select(x => (x.ItemId, x.DataJson)).ToHashSet();
        var stoppedIds = receipts.Where(x =>
                x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep ||
                x.Step == "OperatorPendingCancel")
            .Select(x => x.ItemId).ToHashSet();
        var stoppedBatches = receipts.Where(x =>
                x.Step == MigrationDistributedStopWatcher.RequestStep)
            .Select(x => x.DataJson).ToHashSet(StringComparer.Ordinal);
        var exitedBatches = receipts.Where(x =>
                x.Step == "OperatorDistributedNativeWorkerExited" ||
                x.Step == MigrationStartupRecoveryService.RestartExitedStep ||
                x.Step == MigrationQueueRemovalEvidence.ReviewedIdleBatchExitedStep)
            .Select(x => x.DataJson).ToHashSet(StringComparer.Ordinal);

        foreach (var claim in attempts)
        {
            if (claim.State != FailedRetainedState ||
                claim.Token == Guid.Empty || string.IsNullOrWhiteSpace(claim.Owner) ||
                claim.TargetVmId < 100 ||
                !workerById.TryGetValue(claim.QueueItemId, out var execution) ||
                execution.AttemptToken != claim.Token ||
                execution.RunLeaseToken == Guid.Empty ||
                !NativeDiskCutoverOwnership.IsAttemptOwner(execution.WorkerOwner, claim.Token) ||
                execution.Mode is not ("NativeWindows" or "NativeLinux" or "Manual"))
                return false;

            var batchTag = MigrationDistributedStopWatcher.LeaseTag(execution.RunLeaseToken);
            var stopped = stoppedBatches.Contains(batchTag);
            var dispatcherExited = exitedBatches.Contains(batchTag);
            // A stopped original batch may retire its mutex ONLY after its
            // dispatcher/worker exit or a verified previous LOCAL process
            // death. Never infer external task completion from either case.
            if (stopped && !dispatcherExited) return false;
            // A local worker can receive cancellation from its owning
            // scheduler even without a GLOBAL operator Stop (for example a
            // failed wave barrier drains its original child tasks). Canceled
            // is then terminal only when the original attempt remains
            // FailedRetained and its exact per-VM worker-exit receipt exists.
            // This releases ONLY the singleton after the dispatcher drains;
            // source/VMID, ONTAP and clone reservations remain fenced.
            // Global Stop still requires the independent dispatcher exit.
            if (!byId.TryGetValue(claim.QueueItemId, out var queue) ||
                queue.Status is not ("Failed" or "Canceled") ||
                queue.VmId != claim.TargetVmId ||
                !string.Equals(queue.VmxPath, claim.SourceVmxPath, StringComparison.Ordinal) ||
                NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid) != claim.SourceBiosUuid)
                return false;

            var stopTag = MigrationDistributedStopWatcher.NativeAttemptTag(claim.Token);
            if (!exited.Contains((claim.QueueItemId, stopTag)) ||
                // A Failed (rather than Canceled) result accompanied by an
                // attempt-specific Stop is inconsistent unless its batch
                // has also been explicitly stopped and drained. A genuine
                // Canceled attempt has already attested its own worker exit.
                (stoppedIds.Contains(claim.QueueItemId) &&
                    queue.Status != "Canceled" && !stopped && !dispatcherExited))
                return false;

            if (slotById.TryGetValue(claim.QueueItemId, out var slot) &&
                (slot.AttemptToken != claim.Token ||
                 slot.BatchRunLeaseToken != execution.RunLeaseToken ||
                 slot.Owner != execution.WorkerOwner ||
                 slot.TargetVmId != claim.TargetVmId ||
                 slot.ClusterId != queue.ClusterIdAtQueue))
                return false;
        }

        // A Manual failure must carry the exact pinned clone-wave admission,
        // never an automatic OS claim or an orphaned Manual execution lease.
        var manualIds = attempts.Where(x =>
            workerById[x.QueueItemId].Mode == "Manual").Select(x => x.QueueItemId).ToArray();
        if (manualIds.Length != 0)
        {
            var receiptsById = await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => manualIds.Contains(x.ItemId) &&
                    x.Step == NativeMixedManualCloneAdmission.AdmissionStep)
                .Select(x => new { x.ItemId, x.DataJson }).ToArrayAsync(ct);
            foreach (var id in manualIds)
            {
                var found = receiptsById.Where(x => x.ItemId == id).ToArray();
                if (found.Length != 1 || string.IsNullOrWhiteSpace(found[0].DataJson))
                    return false;
                NativeMixedManualCloneAdmission.Receipt? manual;
                try { manual = JsonSerializer.Deserialize<NativeMixedManualCloneAdmission.Receipt>(found[0].DataJson!); }
                catch (JsonException) { return false; }
                if (manual is null || manual.QueueId != id ||
                    manual.AttemptToken != attempts.Single(x => x.QueueItemId == id).Token ||
                    manual.BatchToken != workerById[id].RunLeaseToken ||
                    manual.WorkerMode != "Manual" || manual.DiskMode is not (2 or 3))
                    return false;
            }
        }
        // No unrelated execution or cutover row may borrow a failed VM's
        // exit witness, source identity, or Proxmox VMID reservation.
        return workers.All(x => attempts.Any(a =>
                   a.QueueItemId == x.QueueItemId && a.Token == x.AttemptToken)) &&
               slots.All(x => attempts.Any(a =>
                   a.QueueItemId == x.QueueItemId && a.Token == x.AttemptToken));
    }

    internal static async Task AdmitBatchAsync(DbContext db, int[] ids,
        NativeQcow2DatabaseRunLeaseService.Lease batch,
        NativeMigrationConcurrencyPlan limits, CancellationToken ct, bool append = false)
    {
        if (db is not MigrationDbContext || !db.Database.IsSqlite() ||
            ids.Length is < 1 or > 256 || ids.Distinct().Count() != ids.Length ||
            limits.ActiveNativeMigrationWorkers != limits.RequestedMigrationWorkers)
            throw new InvalidOperationException("Parallel native admission requires migration SQLite and a bounded frozen batch.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await RequireBatchAsync(db, batch, ct);
        if (!append && !await OnlyExitedFailedOwnersRemainAsync(db, ct))
            throw new InvalidOperationException(
                "Unsettled native recovery ownership prevents a new parallel batch.");
        if (append)
        {
            // Only the original still-running dispatcher may extend its own
            // batch. Each old VM keeps its immutable fingerprint/plan. New
            // plans must use exactly the original bounded capacities.
            var tagForAppend = MigrationDistributedStopWatcher.LeaseTag(batch.Token);
            var payloads = await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.Step == PlanStep && x.Level == "Info" &&
                    db.Set<MigrationQueueLog>().Any(a => a.ItemId == x.ItemId &&
                        a.Step == AdmissionStep && a.DataJson == tagForAppend))
                .Select(x => x.DataJson).ToListAsync(ct);
            var plans = payloads.Select(x => x is null ? null : JsonSerializer.Deserialize<Plan>(x)).ToArray();
            if (plans.Length == 0 || plans.Any(x => x is null || x.BatchTag != tagForAppend ||
                    x.MigrationLimit != limits.RequestedMigrationWorkers || x.CutoverLimit != limits.RequestedMigrationWorkers))
                throw new InvalidOperationException("Cannot extend a native batch whose original capacities are unknown or changed.");
        }
        var rows = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        if (rows.Count != ids.Length || rows.Any(x => (x.Status != "AutomationPending" && x.Status != "Canceled") ||
                !x.NativeQcow2SelectedAtQueue || x.NativeQcow2Override == false) ||
            await db.Set<MigrationQueueLog>().AnyAsync(x => ids.Contains(x.ItemId) &&
                (x.Step == PlanStep || x.Step == AdmissionStep), ct))
            throw new InvalidOperationException("Parallel batch membership changed or was already admitted; no replay is permitted.");
        string tag = MigrationDistributedStopWatcher.LeaseTag(batch.Token);
        foreach (var row in rows)
        {
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                ItemId = row.Id, ServerName = row.Name, Utc = DateTime.UtcNow,
                Step = AdmissionStep, Level = "Info", DataJson = tag,
                Message = "Native VM admitted to the current parallel batch."
            });
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                ItemId = row.Id, ServerName = row.Name, Utc = DateTime.UtcNow,
                Step = PlanStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(new Plan(tag,
                    NativeVmdkQueueReceipt.Fingerprint(row), limits.RequestedMigrationWorkers,
                    limits.RequestedMigrationWorkers, ids)),
                Message = "Native worker admitted with immutable queue identity and configured shared slot capacity; automatic ONTAP snapshot cohort is frozen separately after preparation."
            });
            // The batch owns these queue IDs but only the bounded scheduler
            // can give this VM a full-lifetime execution slot. Journal this
            // distinction before any worker starts (also for Play additions).
            if (row.Status == "AutomationPending")
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                    ItemId = row.Id, ServerName = row.Name, Utc = DateTime.UtcNow,
                    Step = "MigrationSlot", Level = "Info",
                    Message = "Waiting for a slot to start"
                });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    internal static async Task<Plan> ReadPlanAsync(DbContext db, MigrationQueueItem item,
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        // Read up to two plans in a stable order: a duplicate admission is
        // unsafe even if the database happens to return one preferred row.
        // Explicit OrderBy also prevents EF's undefined Take(2) ordering warning.
        var payloads = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == item.Id && x.Step == PlanStep && x.Level == "Info")
            .OrderBy(x => x.Id)
            .Select(x => x.DataJson).Take(2).ToListAsync(ct);
        if (payloads.Count != 1 || string.IsNullOrWhiteSpace(payloads[0]))
            throw new InvalidDataException(
                "Native VM no longer matches its frozen parallel batch: exactly one saved plan is required.");
        Plan? plan;
        try { plan = JsonSerializer.Deserialize<Plan>(payloads[0]!); }
        catch (JsonException error)
        {
            throw new InvalidDataException(
                "Native VM no longer matches its frozen parallel batch: saved plan is malformed.", error);
        }
        if (plan is null || plan.BatchTag != MigrationDistributedStopWatcher.LeaseTag(batch.Token))
            throw new InvalidDataException(
                "Native VM no longer matches its frozen parallel batch: batch ownership token changed.");
        if (plan.QueueSha256 != NativeVmdkQueueReceipt.Fingerprint(item))
            throw new InvalidDataException(
                "Native VM no longer matches its frozen parallel batch: queued source or destination settings changed.");
        if (await db.Set<MigrationQueueLog>().CountAsync(x => x.ItemId == item.Id &&
                x.Step == AdmissionStep && x.DataJson == plan.BatchTag, ct) != 1)
            throw new InvalidDataException(
                "Native VM no longer matches its frozen parallel batch: admission receipt is missing or duplicated.");
        // Admission, the public MaxParallelMigrations setting, and the parallel
        // coordinator all allow 1..50. This stale >8 guard rejected every VM
        // in an otherwise valid frozen wave whose requested capacity was 9..50.
        // Keep the bounds and legacy mirrored cutover-field consistency strict.
        if (plan.MigrationLimit is < 1 or > 50 ||
            plan.CutoverLimit < 1 || plan.CutoverLimit > plan.MigrationLimit)
            throw new InvalidDataException(
                "Native VM no longer matches its frozen parallel batch: parallel capacity receipt is invalid.");
        if (plan.QueueIds is null || plan.QueueIds.Length is < 1 or > 256 ||
            plan.QueueIds.Distinct().Count() != plan.QueueIds.Length ||
            !plan.QueueIds.Contains(item.Id))
            throw new InvalidDataException(
                "Native VM no longer matches its frozen parallel batch: frozen membership is invalid.");
        return plan;
    }

    internal static Task<bool> IsAdmittedAsync(DbContext db, int queueId,
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        string tag = MigrationDistributedStopWatcher.LeaseTag(batch.Token);
        return db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(run =>
            run.Id == 1 && run.Token == batch.Token && run.Mode == "NativeBatch" &&
            run.Owner == batch.Owner && db.Set<MigrationQueueLog>().Any(log =>
                log.ItemId == queueId && log.Step == AdmissionStep && log.DataJson == tag), ct);
    }

    internal static async Task RequireBatchAsync(DbContext db,
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        string tag = MigrationDistributedStopWatcher.LeaseTag(batch.Token);
        if (batch.Token == Guid.Empty || batch.Mode != "NativeBatch" ||
            !await db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.Token == batch.Token && x.Mode == "NativeBatch" &&
                x.Owner == batch.Owner && !db.Set<MigrationQueueLog>().Any(log =>
                    log.Step == MigrationDistributedStopWatcher.RequestStep && log.DataJson == tag), ct))
            throw new InvalidOperationException("Original native batch was lost or stopped.");
    }

    /// <summary>
    /// Resolve the exact OS worker. Only an admitted VM with matching durable
    /// execution and source/target claims can use a retained NativeBatch owner.
    /// Legacy/manual/standalone callers keep their original singleton checks.
    /// </summary>
    internal static async Task<MigrationRunLease?> ReadOsLeaseAsync(DbContext db,
        int queueId, Guid attempt, CancellationToken ct)
    {
        var run = await db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (run?.Mode != "NativeBatch") return run;
        var worker = await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueId && x.AttemptToken == attempt &&
                x.RunLeaseToken == run.Token, ct);
        if (worker is null || !await OwnsAsync(db, queueId, attempt, run.Token,
                worker.Mode, worker.WorkerOwner, ct, requireCutover: false))
            return null;
        return new MigrationRunLease { Id = 1, Token = run.Token, Mode = worker.Mode,
            Owner = worker.WorkerOwner, AcquiredUtc = worker.AcquiredUtc };
    }

    internal static Task<bool> OwnsAsync(DbContext db, int queueId, Guid attempt,
        Guid runToken, string mode, string? owner, CancellationToken ct,
        bool requireCutover = true)
    {
        string batchTag = MigrationDistributedStopWatcher.LeaseTag(runToken);
        string attemptTag = MigrationDistributedStopWatcher.NativeAttemptTag(attempt);
        bool nativeMode = mode is "NativeWindows" or "NativeLinux";
        // Manual clone jobs have their own immutable admission receipt and
        // must never impersonate an automatic OS worker. This only extends
        // exact native-batch claim VALIDATION, not automatic dispatch.
        bool manualCloneMode = mode == "Manual";
        // Dedicated cutover tables are absent from legacy MainDB.
        if (db is not MigrationDbContext)
            return db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.Token == runToken && x.Mode == mode &&
                (owner == null || x.Owner == owner), ct);
        return db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(run =>
            run.Id == 1 && run.Token == runToken &&
            !db.Set<MigrationQueueLog>().Any(log =>
                log.Step == MigrationDistributedStopWatcher.RequestStep && log.DataJson == batchTag) &&
            !db.Set<MigrationQueueLog>().Any(log => log.ItemId == queueId &&
                log.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep && log.DataJson == attemptTag) &&
            ((run.Mode == mode && (owner == null || run.Owner == owner)) ||
             ((nativeMode || manualCloneMode) && run.Mode == "NativeBatch" &&
              (nativeMode
                  ? db.Set<MigrationQueueLog>().Any(log => log.ItemId == queueId &&
                      log.Step == AdmissionStep && log.DataJson == batchTag)
                  : db.Set<MigrationQueueLog>().Any(log => log.ItemId == queueId &&
                      log.Step == NativeMixedManualCloneAdmission.AdmissionStep) &&
                    (!requireCutover ||
                     db.Set<MigrationQueueLog>().Any(log => log.ItemId == queueId &&
                         log.Step == NativeMixedManualCloneAdmission.CutoverClaimStep)) &&
                    db.Set<MigrationQueueItem>().Any(job => job.Id == queueId &&
                        !job.NativeQcow2SelectedAtQueue &&
                        (job.OutputDiskModeAtQueue == 2 || job.OutputDiskModeAtQueue == 3))) &&
              db.Set<MigrationNativeAttemptLease>().Any(claim =>
                  claim.QueueItemId == queueId && claim.Token == attempt &&
                  claim.Owner == run.Owner && claim.State == "Running" &&
                  db.Set<MigrationQueueItem>().Any(job => job.Id == queueId &&
                      job.VmId == claim.TargetVmId && job.VmxPath == claim.SourceVmxPath)) &&
              db.Set<MigrationNativeExecutionLease>().Any(ex => ex.QueueItemId == queueId &&
                  ex.AttemptToken == attempt && ex.RunLeaseToken == runToken &&
                  ex.Mode == mode && ex.WorkerOwner == owner) &&
              (!requireCutover || db.Set<MigrationNativeCutoverLease>().Any(slot =>
                  slot.QueueItemId == queueId && slot.AttemptToken == attempt &&
                  slot.BatchRunLeaseToken == runToken && slot.Owner == owner &&
                  db.Set<MigrationQueueItem>().Any(job => job.Id == queueId &&
                      job.VmId == slot.TargetVmId && job.ClusterIdAtQueue == slot.ClusterId))))), ct);
    }

    /// <summary>
    /// The exact original attempt remains owned during first-boot verification,
    /// but a verified disks-ready receipt returns its *capacity* to the next
    /// wave. Parse stored GUIDs as GUIDs, never compare SQLite's textual GUID
    /// formatting/casing to a LINQ-translated Guid.ToString() expression.
    /// The caller holds a SERIALIZABLE migration SQLite transaction.
    /// </summary>
    internal static async Task<int> CountBusyDiskSlotsAsync(
        DbContext db, bool cutover, CancellationToken ct, Guid? batchToken = null)
    {
        if (db is not MigrationDbContext)
            throw new InvalidOperationException("Native disk capacity requires migration SQLite.");
        // Only this live batch's scheduler may reuse a parked slot. Match the
        // original execution and keep every durable ownership fence in place.
        var parked = batchToken.HasValue ? MigrationQueuePlayback.ParkedMigrationSlots() : Array.Empty<int>();
        var parkedAttempts = new HashSet<(int QueueId, Guid Attempt)>();
        if (parked.Length != 0)
        {
            var executions = await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                .Where(x => x.RunLeaseToken == batchToken && parked.Contains(x.QueueItemId))
                .Select(x => new { x.QueueItemId, x.AttemptToken }).ToListAsync(ct);
            parkedAttempts.UnionWith(executions.Select(x => (x.QueueItemId, x.AttemptToken)));
        }
        var claims = await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .Select(x => new { x.QueueItemId, x.Token, x.State }).ToListAsync(ct);
        var active = new List<(int QueueId, Guid Attempt)>();
        if (cutover)
        {
            var slots = await db.Set<MigrationNativeCutoverLease>().AsNoTracking()
                .Select(x => new { x.QueueItemId, x.AttemptToken, x.BatchRunLeaseToken }).ToListAsync(ct);
            foreach (var slot in slots)
            {
                if (slot.BatchRunLeaseToken == batchToken &&
                    parkedAttempts.Contains((slot.QueueItemId, slot.AttemptToken))) continue;
                if (!claims.Any(a => a.QueueItemId == slot.QueueItemId &&
                    a.Token == slot.AttemptToken && a.State == FailedRetainedState))
                    active.Add((slot.QueueItemId, slot.AttemptToken));
            }
        }
        else
        {
            // Manual RAW/QCOW2 admission reserves source and target identities
            // before the FIFO grants a slot. It consumes capacity at Running.
            var waitingManual = (await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                .Where(claim => claim.State == "Reserved" &&
                    db.Set<MigrationNativeExecutionLease>().Any(execution =>
                        execution.QueueItemId == claim.QueueItemId &&
                        execution.AttemptToken == claim.Token && execution.Mode == "Manual" &&
                        db.Set<MigrationRunLease>().Any(run => run.Id == 1 &&
                            run.Mode == "NativeBatch" && run.Token == execution.RunLeaseToken &&
                            run.Owner == claim.Owner)) &&
                    !db.Set<MigrationNativeCutoverLease>().Any(slot => slot.QueueItemId == claim.QueueItemId))
                .Select(claim => new { claim.QueueItemId, claim.Token }).ToListAsync(ct))
                .Select(claim => (claim.QueueItemId, claim.Token)).ToHashSet();
            foreach (var claim in claims)
                if (claim.State != FailedRetainedState && !waitingManual.Contains((claim.QueueItemId, claim.Token)) &&
                    !parkedAttempts.Contains((claim.QueueItemId, claim.Token)))
                    active.Add((claim.QueueItemId, claim.Token));
        }
        if (active.Count == 0) return 0;
        var ids = active.Select(x => x.QueueId).Distinct().ToArray();
        var logs = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => ids.Contains(x.ItemId) &&
                x.Step == DisksReadyStep && x.Level == "Info")
            .Select(x => new { x.ItemId, x.DataJson }).ToListAsync(ct);
        var receipts = new Dictionary<(int QueueId, Guid Attempt), int>();
        foreach (var log in logs)
        {
            if (!Guid.TryParse(log.DataJson, out var id)) continue;
            var key = (log.ItemId, id);
            receipts.TryGetValue(key, out var existing);
            receipts[key] = existing + 1;
        }
        // Exactly one original completion receipt is needed to return a slot;
        // duplicates or a different attempt token do not release capacity.
        return active.Count(key => !receipts.TryGetValue(key, out var count) || count != 1);
    }

    internal static async Task ReserveCutoverAsync(DbContext db, int queueId, Guid attempt,
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await RequireBatchAsync(db, batch, ct);
        var item = await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == queueId, ct);
        var plan = await ReadPlanAsync(db, item, batch, ct);
        string mode = item.OsType == "l26" ? "NativeLinux" : "NativeWindows";
        if (!await OwnsAsync(db, queueId, attempt, batch.Token, mode, Owner(attempt), ct, false) ||
            await db.Set<MigrationNativeCutoverLease>().AnyAsync(x => x.QueueItemId == queueId, ct) ||
            await CountBusyDiskSlotsAsync(db, cutover: true, ct, batch.Token) >= plan.CutoverLimit ||
            item.ClusterIdAtQueue is not > 0 || item.VmId is not >= 100)
            throw new InvalidOperationException("Native cutover ownership or durable capacity is unavailable.");
        db.Set<MigrationNativeCutoverLease>().Add(new MigrationNativeCutoverLease {
            QueueItemId = queueId, AttemptToken = attempt, BatchRunLeaseToken = batch.Token,
            Owner = Owner(attempt), ClusterId = item.ClusterIdAtQueue.Value,
            TargetVmId = item.VmId.Value, AcquiredUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
    /// <summary>
    /// Persist the exact disk-completion handoff before returning a cutover
    /// capacity token to the next wave. This is NOT queue Done, an attempt
    /// release or an authorization to delete its ONTAP wave snapshot.
    /// </summary>
    internal static async Task RecordDisksReadyAsync(DbContext db, int queueId,
        Guid attempt, NativeQcow2DatabaseRunLeaseService.Lease batch,
        CancellationToken ct)
    {
        if (db is not MigrationDbContext || !db.Database.IsSqlite() ||
            queueId <= 0 || attempt == Guid.Empty || batch.Mode != "NativeBatch")
            throw new InvalidOperationException("Disk-ready milestone requires the original native SQLite batch.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await RequireBatchAsync(db, batch, ct);
        var row = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct);
        // Pin the entire queued disk and target plan, not only the current
        // VMID or route, before releasing the scheduler's conversion capacity.
        await ReadPlanAsync(db, row, batch, ct);
        if (row.Status != "AutomationNativeCutover" ||
            row.OutputDiskModeAtQueue is not (null or 0 or 2 or 3) ||
            row.VmId is not >= 100)
            throw new InvalidOperationException("Disk-ready checkpoint requires a running supported native cutover.");
        string mode = row.OsType == "l26" ? "NativeLinux" : "NativeWindows";
        if (!await OwnsAsync(db, queueId, attempt, batch.Token, mode, Owner(attempt), ct) ||
            !await db.Set<MigrationNativeCutoverLease>().AsNoTracking().AnyAsync(slot =>
                slot.QueueItemId == queueId && slot.AttemptToken == attempt &&
                slot.BatchRunLeaseToken == batch.Token && slot.TargetVmId == row.VmId, ct) ||
            await db.Set<MigrationQueueLog>().AnyAsync(log =>
                log.ItemId == queueId && log.Step == DisksReadyStep, ct))
            throw new InvalidOperationException("Disk-ready owner or unique completion checkpoint is missing.");
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId,
            ServerName = row.Name,
            Utc = DateTime.UtcNow,
            Step = DisksReadyStep,
            Level = "Info",
            DataJson = attempt.ToString("D"),
            Message = "Disks and destination VM configuration verified; disk-conversion slot returned to the next wave. First-boot and network verification continue."
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    internal static async Task<bool> HasExitedFailureAsync(DbContext db, int id,
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        var claim = await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == id && x.Owner == batch.Owner &&
                x.State == FailedRetainedState, ct);
        if (claim is null) return false;
        string tag = MigrationDistributedStopWatcher.NativeAttemptTag(claim.Token);
        bool exactExecution = await db.Set<MigrationNativeExecutionLease>().AnyAsync(ex => ex.QueueItemId == id &&
            ex.AttemptToken == claim.Token && ex.RunLeaseToken == batch.Token, ct);
        bool provenPreRoute = !await db.Set<MigrationNativeExecutionLease>().AnyAsync(ex => ex.QueueItemId == id, ct) &&
            !await db.Set<MigrationQueueLog>().AnyAsync(log => log.ItemId == id &&
                log.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep, ct);
        return (exactExecution || provenPreRoute) &&
            await db.Set<MigrationQueueLog>().AnyAsync(log => log.ItemId == id &&
                log.Step == FailedExitStep && log.DataJson == tag, ct);
    }

    // This attests LOCAL task/scope exit only, never remote termination.
    // Keep source/target and OS claims as recovery fences. Their explicit
    // FailedRetained state no longer consumes active worker/cutover capacity.
    internal static async Task RetainFailedWorkerAsync(DbContext db, int id, Guid? attempt,
        NativeQcow2DatabaseRunLeaseService.Lease batch, bool canceled, CancellationToken ct,
        Exception? originalFailure = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        // The distributed Stop fence forbids new external work but may not
        // prevent the exited worker from persisting Canceled/Failed. Keep
        // requiring this exact original singleton owner and attempt.
        if (batch.Token == Guid.Empty || batch.Mode != "NativeBatch" ||
            !await db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.Token == batch.Token &&
                x.Mode == batch.Mode && x.Owner == batch.Owner, ct))
            throw new InvalidOperationException(
                "Original native batch owner changed before failure journaling.");
        var item = await db.Set<MigrationQueueItem>().SingleAsync(x => x.Id == id, ct);
        if (item.Status == "Archived") throw new InvalidOperationException("A live batch member was removed unexpectedly.");
        bool cleanCredentialRejection = false;
        if (attempt.HasValue)
        {
            var claim = await db.Set<MigrationNativeAttemptLease>().SingleOrDefaultAsync(x =>
                x.QueueItemId == id && x.Token == attempt.Value && x.Owner == batch.Owner, ct);
            if (claim is null) throw new InvalidOperationException("Failed VM lost its original source/target claim.");
            bool executionExists = await db.Set<MigrationNativeExecutionLease>()
                .AnyAsync(x => x.QueueItemId == id && x.AttemptToken == attempt.Value &&
                    x.RunLeaseToken == batch.Token, ct);
            if (!executionExists)
            {
                if (claim.State != "Reserved" || await db.Set<MigrationQueueLog>().AnyAsync(log => log.ItemId == id &&
                        (log.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep ||
                         log.Step == "RawCutoverIntent" || log.Step == "VmdkCutoverIntent" ||
                         log.Step == NativeOntapSnapshotCleanupWorker.PendingStep), ct))
                    throw new InvalidOperationException("Failed source has inconsistent irreversible ownership; retain the batch for recovery.");
                if (originalFailure is GuestQueueVerificationReceipt.CredentialsRejectedException)
                {
                    var attemptTag = MigrationDistributedStopWatcher.NativeAttemptTag(attempt.Value);
                    var batchTag = MigrationDistributedStopWatcher.LeaseTag(batch.Token);
                    if (canceled || await db.Set<MigrationNativeExecutionLease>().AnyAsync(x => x.QueueItemId == id, ct) ||
                        await db.Set<MigrationNativeCutoverLease>().AnyAsync(x => x.QueueItemId == id, ct) ||
                        await db.Set<MigrationQueueLog>().AnyAsync(x =>
                            (x.ItemId == id && (x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep ||
                             x.Step == "OperatorPendingCancel" || x.Step == "NativeFailure")) ||
                            (x.Step == MigrationDistributedStopWatcher.RequestStep && x.DataJson == batchTag), ct))
                        throw new InvalidOperationException("Guest login rejection overlapped an ownership or Stop fence; retaining recovery evidence.");
                    cleanCredentialRejection = true;
                    GuestQueueVerificationReceipt.Clear(item);
                }
                if (canceled) claim.State = FailedRetainedState;
                else db.Set<MigrationNativeAttemptLease>().Remove(claim); // Proven read-only pre-route failure.
            }
            else claim.State = FailedRetainedState;
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                ItemId = id, ServerName = item.Name, Utc = DateTime.UtcNow, Step = FailedExitStep,
                Level = "Warning", DataJson = MigrationDistributedStopWatcher.NativeAttemptTag(attempt.Value),
                Message = cleanCredentialRejection
                    ? "Guest login rejected before any route reservation, snapshot or guest modification. Original pre-route claim released after worker exit."
                    : "This VM's local worker and scoped connections exited. Its recovery claims remain; other independent jobs may continue. Remote operations are not certified stopped."
            });
        }
        item.Status = canceled ? "Canceled" : "Failed";
        if (cleanCredentialRejection)
        {
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog { ItemId = id,
                ServerName = item.Name, Utc = DateTime.UtcNow, Step = GuestQueueVerificationReceipt.RejectedStep,
                Level = "Error", Message = GuestQueueVerificationReceipt.RejectedMessage });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return;
        }
        // A genuine cancellation is a terminal Warning, not a fatal
        // exception log. Failures keep their root cause in the final Error
        // row even when earlier details are outside the visible log window.
        // Never put raw stack traces or credentials into queue responses.
        string reason = originalFailure is null ? "Cause not captured by the worker." :
            originalFailure.GetType().Name + ": " + originalFailure.Message;
        reason = System.Text.RegularExpressions.Regex.Replace(
            reason, @"(?i)\b(password|secret|token|authorization)\s*[:=]\s*\S+",
            "$1=[redacted]");
        reason = reason.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        if (reason.Length > 600) reason = reason[..600] + "…";
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
            ItemId = id, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = canceled ? "Canceled" : "Failure",
            Level = canceled ? "Warning" : "Error",
            Message = canceled
                ? "Migration worker canceled and exited locally. Other independent jobs may continue; source/VMID recovery claims remain until verified safe, and remote operations are not assumed stopped."
                : "Migration failed: " + reason +
                  ". Other independent jobs may continue; inspect the original stage logs before retrying."
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

}
