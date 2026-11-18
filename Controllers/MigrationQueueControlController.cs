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
using BareProx.Services.Migration.Planning;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Controllers;

/// <summary>Reports actual runner activity; guarded administration of persisted migration queue records.</summary>

[Route("Migration/QueueControl")]
[Authorize]
public sealed class MigrationQueueControlController : Controller
{
    [HttpGet("TimeoutPaused")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult TimeoutPaused() =>
        Ok(new { paused = NativeVerificationTimeoutPause.Current() });

    [HttpPost("ResumeTimeout/{queueId:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ResumeTimeout(int queueId, CancellationToken ct)
    {
        if (queueId <= 0 || !NativeVerificationTimeoutPause.IsWaiting(queueId))
            return Conflict(new { ok = false,
                error = "No live original verification worker is paused for this VM." });
        var status = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => x.Id == queueId).Select(x => x.Status).SingleOrDefaultAsync(ct);
        // APT Resume is a pre-mutation in-process checkpoint, never a
        // second attempt after a failed PID, an offline-install exit 91 or
        // a BareProx restart. The exact native source/VMID/attempt and
        // singleton batch must still be owned by the ORIGINAL worker.
        var aptAttempt = NativeVerificationTimeoutPause.AptLockAttempt(queueId);
        if (aptAttempt is Guid aptToken)
        {
            var run = await _db.Set<MigrationRunLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == 1, ct);
            var claim = await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == queueId, ct);
            var worker = await _db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == queueId, ct);
            if (status != "AutomationNativeLinuxPreparationRunning" ||
                run is null || run.Mode != "NativeBatch" || run.Token == Guid.Empty ||
                claim is null || claim.Token != aptToken ||
                claim.State != "Running" || claim.Owner != run.Owner ||
                worker is null || worker.Mode != "NativeLinux" ||
                string.IsNullOrWhiteSpace(worker.WorkerOwner) ||
                worker.AttemptToken != aptToken ||
                worker.RunLeaseToken != run.Token ||
                MigrationAutomationQueueStageController.OperatorStopRequested ||
                await _db.Set<MigrationNativeCutoverLease>().AsNoTracking()
                    .AnyAsync(x => x.QueueItemId == queueId, ct) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking()
                    .AnyAsync(x => x.ItemId == queueId &&
                        (x.Step == NativeQcow2LinuxPreparationCoordinator.ProcessStartedStep ||
                         x.Step == NativeQcow2LinuxPreparationCoordinator.ProcessCompletedStep ||
                         x.Step == NativeQcow2LinuxGracefulShutdownService.ShutdownIntentStep),
                        ct) ||
                !await NativeParallelOwnership.OwnsAsync(_db, queueId, aptToken,
                    run.Token, "NativeLinux", worker.WorkerOwner, ct,
                    requireCutover: false))
                return Conflict(new { ok = false,
                    error = "Cannot resume APT lock wait without the original live Linux worker and pre-GuestPrep lease. Prior GuestPrep PID or cutover evidence requires manual recovery." });
            if (!NativeVerificationTimeoutPause.Resume(queueId, aptToken, "Linux APT lock"))
                return Conflict(new { ok = false,
                    error = "The original APT checkpoint was already resumed, stopped or lost." });
            await RecordVmResumeAsync(queueId, "Linux APT lock");
            return Ok(new { ok = true,
                message = "Original Linux worker resumed read-only APT lock verification. No GuestPrep process was repeated." });
        }

        // Before the original shutdown launch, Resume can recheck inhibitors.
        // After launch, Resume can only recheck power on the same live attempt.
        var inhibitorAttempt = NativeVerificationTimeoutPause.ShutdownInhibitorAttempt(queueId);
        var shutdownAttempt = inhibitorAttempt ?? NativeVerificationTimeoutPause.ShutdownAttempt(queueId);
        if (shutdownAttempt is Guid attempt)
        {
            var mode = status switch
            {
                "AutomationNativeLinuxPrepared" when inhibitorAttempt.HasValue => "NativeLinux",
                "AutomationNativeLinuxShutdownPaused" when !inhibitorAttempt.HasValue => "NativeLinux",
                "AutomationNativeWindowsShutdownPaused" when !inhibitorAttempt.HasValue => "NativeWindows",
                _ => null
            };
            var run = await _db.Set<MigrationRunLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == 1, ct);
            var claim = await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == queueId, ct);
            var worker = await _db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == queueId, ct);
            var cutover = await _db.Set<MigrationNativeCutoverLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == queueId, ct);
            if (mode is null || run is null || claim is null || worker is null ||
                cutover is null || run.Mode is not ("NativeBatch" or "NativeLinux" or "NativeWindows") ||
                claim.Token != attempt || claim.State != "Running" ||
                worker.AttemptToken != attempt || worker.RunLeaseToken != run.Token ||
                worker.Mode != mode || cutover.AttemptToken != attempt ||
                cutover.BatchRunLeaseToken != run.Token ||
                cutover.Owner != worker.WorkerOwner ||
                MigrationAutomationQueueStageController.OperatorStopRequested ||
                (inhibitorAttempt.HasValue && await _db.Set<MigrationQueueLog>().AsNoTracking()
                    .AnyAsync(x => x.ItemId == queueId &&
                        x.Step == NativeQcow2LinuxGracefulShutdownService.ShutdownIntentStep, ct)) ||
                !await NativeParallelOwnership.OwnsAsync(_db, queueId, attempt,
                    run.Token, mode, worker.WorkerOwner, ct))
                return Conflict(new { ok = false,
                    error = "Exact original native shutdown worker, cutover or stop ownership is not active. Inspect recovery." });
            if (!NativeVerificationTimeoutPause.Resume(queueId, attempt, inhibitorAttempt.HasValue
                    ? NativeVerificationTimeoutPause.LinuxShutdownInhibitor : "VMware shutdown"))
                return Conflict(new { ok = false, error = "Original shutdown checkpoint already resumed or canceled." });
            await RecordVmResumeAsync(queueId, inhibitorAttempt.HasValue ? "Linux shutdown blocker" : "VMware shutdown");
            return Ok(new { ok = true, message = inhibitorAttempt.HasValue
                ? "Original Linux worker resumed shutdown inhibitor checks."
                : "Original worker resumed VMware POWERED_OFF polling; shutdown was not reissued." });
        }

        // Retain the existing first-boot/QGA timeout action, which is only
        // valid in the original native cutover phase.
        if (status != "AutomationNativeCutover" ||
            !await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                .AnyAsync(x => x.QueueItemId == queueId, ct) ||
            !await _db.Set<MigrationRunLease>().AsNoTracking()
                .AnyAsync(x => x.Id == 1 && x.Mode == "NativeBatch", ct) ||
            MigrationAutomationQueueStageController.OperatorStopRequested)
            return Conflict(new { ok = false,
                error = "Original native VM/batch ownership is not active; inspect recovery." });
        if (!NativeVerificationTimeoutPause.Resume(queueId))
            return Conflict(new { ok = false, error = "Checkpoint already resumed or canceled." });
        await RecordVmResumeAsync(queueId, "first-boot verification");
        return Ok(new { ok = true });
    }

    private async Task RecordVmResumeAsync(int queueId, string checkpoint)
    {
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, Utc = DateTime.UtcNow, Level = "Info",
            Step = "OperatorVmResume",
            Message = "Operator pressed Resume for " + checkpoint + "."
        });
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private readonly DbContext _db;
    private readonly IMigrationQueueRunner _runner;

    public MigrationQueueControlController(MigrationStoreDbContext store, IMigrationQueueRunner runner)
    {
        _db = store.Db;
        _runner = runner;
    }

    /// <summary>
    /// Explicit single-host SQLite lease reconciliation after a crash.
    /// No automatic lease expiry and no destructive queue or disk cleanup.
    /// Requires operator verification that external work is inactive.
    /// </summary>
    [HttpPost("ReconcileStoppedLocalLease")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReconcileStoppedLocalLease(
        [FromForm] string? confirmation,
        [FromForm] bool externalOperationsReviewed,
        [FromForm] bool allLocalInstancesStopped,
        CancellationToken ct)
    {
        if (confirmation?.Trim() != "RELEASE FAILED LEASE" ||
            !externalOperationsReviewed || !allLocalInstancesStopped)
            return BadRequest(new { ok = false,
                error = "Confirm local workers are stopped and VMware/ONTAP/Proxmox tasks independently reviewed, then enter RELEASE FAILED LEASE." });
        if (_db.Database.ProviderName != "Microsoft.EntityFrameworkCore.Sqlite")
            return Conflict(new { ok = false,
                error = "This recovery action is available only for a local SQLite database." });

        await MigrationQueueControlGate.Sync.WaitAsync(ct);
        try
        {
            if (_runner.IsRunning || MigrationAutomationQueueStageController.IsRunning ||
                MigrationQueueControlGate.NativeRunning ||
                MigrationAutomationQueueStageController.IsNativeDispatchScheduled)
                return Conflict(new { ok = false, error = "A local migration worker is still active." });

            await using var tx = await _db.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.Serializable, ct);
            var lease = await _db.Set<MigrationRunLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == 1, ct);
            if (lease is null) return Ok(new { ok = true, released = false, message = "No lease held." });

            var ownerParts = (lease.Owner ?? "").Split(':');
            if (ownerParts.Length != 3 ||
                !string.Equals(ownerParts[0], Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(ownerParts[1], out var ownerPid) || ownerPid <= 0)
                return Conflict(new { ok = false, error =
                    "Lease does not identify an old process on this host; reconciliation refused." });
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(ownerPid);
                if (!process.HasExited)
                    return Conflict(new { ok = false, error =
                        "The original lease-owner PID still exists. Inspect it before reconciliation." });
            }
            catch (ArgumentException) { /* PID no longer exists on this machine */ }
            catch (InvalidOperationException) { /* process exited while inspected */ }

            // Do not unlock while any persisted task is in an ambiguous,
            // nonterminal state. Pending and terminal failures may remain
            // in queue; no attempt is retried by this endpoint.
            var statuses = await _db.Set<MigrationQueueItem>().AsNoTracking()
                .Select(x => new { x.Id, x.Status }).ToListAsync(ct);
            var unsafeRows = statuses.Where(x => {
                var status = (x.Status ?? "").Trim().ToLowerInvariant();
                return status is not ("queued" or "automationpending" or "done" or
                    "archived" or "completed" or "canceled" or "cancelled" or
                    "automationcanceled" or "automationcancelled") &&
                    !status.EndsWith("failed", StringComparison.Ordinal);
            }).Select(x => x.Id).Take(20).ToArray();
            if (unsafeRows.Length != 0)
                return Conflict(new { ok = false,
                    error = "Nonterminal queue records still require recovery; lease not released.",
                    queueIds = unsafeRows });

            // A native VM claim is an independent durable admission fence.
            // An old process ID and terminal queue status do NOT prove that
            // its VMware/ONTAP/Proxmox work is quiescent. Keep the original
            // global lease until every claim was explicitly reconciled
            // through its separate recovery procedure. Never discard claims
            // as a side effect of unlocking a failed local dispatcher.
            var retainedAttempts = await _db.Set<MigrationNativeAttemptLease>()
                .AsNoTracking().OrderBy(x => x.QueueItemId)
                .Select(x => x.QueueItemId).Take(21).ToArrayAsync(ct);
            if (retainedAttempts.Length != 0)
                return Conflict(new { ok = false,
                    error = "Native VM attempt claims remain. Verify and reconcile every source, ONTAP task and destination before releasing the global lease.",
                    queueIds = retainedAttempts.Take(20).ToArray(),
                    truncated = retainedAttempts.Length > 20 });

            var retainedExecution = await _db.Set<MigrationNativeExecutionLease>()
                .AsNoTracking().OrderBy(x => x.QueueItemId)
                .Select(x => x.QueueItemId).Take(21).ToArrayAsync(ct);
            if (retainedExecution.Length != 0)
                return Conflict(new { ok = false,
                    error = "Native VM execution leases remain. Verify and reconcile each OS cutover before releasing the global lease.",
                    queueIds = retainedExecution.Take(20).ToArray(),
                    truncated = retainedExecution.Length > 20 });

            // A cutover slot is independent of the VM attempt/OS lease and
            // may survive a failed dispatcher. Never unlock its batch merely
            // because the other claims are absent.
            if (await MigrationRecoveryEvidence.HasRetainedCutoverSlotsAsync(_db, ct))
                return Conflict(new { ok = false,
                    error = "Native cutover slots remain. Reconcile their exact VM and remote cutover state before releasing the global lease." });

            // Exact lease identity predicate prevents releasing a lease
            // replaced since inspection. Keep queue rows, audit and snapshots.
            int removed = await _db.Set<MigrationRunLease>()
                .Where(x => x.Id == 1 && x.Token == lease.Token &&
                    x.Owner == lease.Owner && x.Mode == lease.Mode &&
                    !_db.Set<MigrationNativeAttemptLease>().Any() &&
                    !_db.Set<MigrationNativeExecutionLease>().Any())
                .ExecuteDeleteAsync(ct);
            if (removed != 1)
                return Conflict(new { ok = false, error = "Lease ownership changed; nothing released." });
            _db.Set<MigrationQueueLog>().Add(new BareProx.Models.MigrationQueueLog {
                ItemId = 0, Utc = DateTime.UtcNow, Step = "Recovery",
                Level = "Warning",
                Message = "Operator explicitly reconciled an exited local SQLite lease owner. " +
                    "External infrastructure and local workers attested reviewed. " +
                    "No queue rows, VMware snapshots, ONTAP snapshots, or Proxmox disks were deleted."
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Ok(new { ok = true, released = true,
                message = "Old local lease released. Terminal failed attempts remain available for archive." });
        }
        finally { MigrationQueueControlGate.Sync.Release(); }
    }

    [HttpGet("State")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> State(CancellationToken ct)
    {
        var manual = _runner.IsRunning;
        var automated = MigrationAutomationQueueStageController.IsRunning;
        var native = MigrationQueueControlGate.NativeRunning;
        var nativeScheduled = MigrationAutomationQueueStageController.IsNativeDispatchScheduled;
        // A held DB lease may mean an ACTIVE worker on another instance,
        // or an abandoned/failed run requiring manual reconciliation.
        // Never infer that a held lease proves that a process is alive.
        var currentLeaseToken = await _db.Set<MigrationRunLease>().AsNoTracking()
            .Where(x => x.Id == 1)
            .Select(x => (Guid?)x.Token)
            .SingleOrDefaultAsync(ct);
        var leaseHeld = currentLeaseToken.HasValue;
        // A stop recorded on another instance is a recovery barrier even
        // before this instance's polling watcher has observed it.
        var currentLeaseTag = currentLeaseToken.HasValue
            ? BareProx.Services.Migration.MigrationDistributedStopWatcher.LeaseTag(currentLeaseToken.Value)
            : null;
        var durableStopRequested = currentLeaseTag is not null &&
            await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(log =>
                log.Step == BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep &&
                log.DataJson == currentLeaseTag, ct);
        var retainedQueueIds = MigrationRecoveryEvidence.QueueIdsRequiringRetention(_db);
        var incompleteNativeCutover = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .AnyAsync(q => q.Status != "Done" && q.Status != "Archived" &&
                retainedQueueIds.Contains(q.Id), ct);
        // A retained native claim is independent durable migration ownership.
        // An absent singleton lease does not prove that these VM reservations
        // can be cleared or reused; require explicit recovery.
        var nativeAttemptClaimsHeld = await _db.Set<MigrationNativeAttemptLease>()
            .AsNoTracking().AnyAsync(ct);
        var nativeExecutionLeasesHeld = await _db.Set<MigrationNativeExecutionLease>()
            .AsNoTracking().AnyAsync(ct);
        var nativeCutoverLeasesHeld = await MigrationRecoveryEvidence
            .HasRetainedCutoverSlotsAsync(_db, ct);
        return Ok(new
        {
            running = manual || automated || native || nativeScheduled,
            manualRunning = manual,
            automatedRunning = automated,
            nativeRunning = native,
            nativeDispatchScheduled = nativeScheduled,
            databaseLeaseHeld = leaseHeld,
            durableStopRequested,
            incompleteNativeRecoveryBlocked = incompleteNativeCutover,
            nativeAttemptClaimsHeld,
            nativeExecutionLeasesHeld,
            nativeCutoverLeasesHeld,
            operatorStopRequested = MigrationAutomationQueueStageController.OperatorStopRequested,
            clearAllowed = !(manual || automated || native || nativeScheduled || leaseHeld ||
                MigrationAutomationQueueStageController.OperatorStopRequested || durableStopRequested ||
                incompleteNativeCutover || nativeAttemptClaimsHeld || nativeExecutionLeasesHeld ||
                nativeCutoverLeasesHeld)
        });
    }

    /// <summary>
    /// Read-only operator recovery inventory. A retained lease may belong
    /// to a running worker on another instance OR to an interrupted job.
    /// There is intentionally no stale-lease expiry or release action.
    /// Never return the secret ownership token or guest credentials.
    /// </summary>
    [HttpGet("RecoveryState")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> RecoveryState(CancellationToken ct)
    {
        var lease = await _db.Set<MigrationRunLease>().AsNoTracking()
            .Where(x => x.Id == 1)
            .Select(x => new { x.Mode, x.AcquiredUtc })
            .SingleOrDefaultAsync(ct);
        // Read exact durable cancellation state for the current owner.
        // Do not expose its secret token in the API response.
        var leaseToken = await _db.Set<MigrationRunLease>().AsNoTracking()
            .Where(x => x.Id == 1)
            .Select(x => (Guid?)x.Token)
            .SingleOrDefaultAsync(ct);
        var leaseTag = leaseToken.HasValue
            ? BareProx.Services.Migration.MigrationDistributedStopWatcher.LeaseTag(leaseToken.Value)
            : null;
        var durableStopRequested = leaseTag is not null &&
            await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(log =>
                log.Step == BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep &&
                log.DataJson == leaseTag, ct);
        var unfinished = _db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => x.Status != "Done" && x.Status != "Completed" &&
                x.Status != "Canceled" && x.Status != "Cancelled" &&
                x.Status != "AutomationCanceled" && x.Status != "Archived");
        var total = await unfinished.CountAsync(ct);
        var entries = await unfinished
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Take(100)
            .Select(x => new { queueId = x.Id, vmid = x.VmId, status = x.Status })
            .ToListAsync(ct);
        // A conversion Done row is intentionally not considered closed by
        // database-only inspection: its VMware source, ONTAP snapshot,
        // converted disks and Proxmox/QGA state still require independent audit.
        // Include a bounded inventory of completed conversion records
        // so operators cannot overlook them merely because
        // their queue status is terminal.
        var retainedQueueIds = MigrationRecoveryEvidence.QueueIdsRequiringRetention(_db);
        var nativeAudit = _db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(q => (q.Status == "Done" || q.Status == "Archived") &&
                retainedQueueIds.Contains(q.Id));
        var nativeAuditCount = await nativeAudit.CountAsync(ct);
        var nativeAuditEntries = await nativeAudit
            .OrderBy(q => q.Id).Take(100)
            .Select(q => new { queueId = q.Id, vmid = q.VmId, status = q.Status })
            .ToListAsync(ct);

        // Operator diagnostics expose only bounded, non-secret per-VM
        // attempt metadata. Do not return raw claim tokens, source VMX
        // paths, BIOS UUIDs or lease-owner process identities.
        var claimCount = await _db.Set<MigrationNativeAttemptLease>()
            .AsNoTracking().CountAsync(ct);
        var claimRecords = await _db.Set<MigrationNativeAttemptLease>()
            .AsNoTracking().OrderBy(x => x.QueueItemId).Take(100)
            .Select(x => new
            {
                x.QueueItemId, x.TargetVmId, x.State, x.AcquiredUtc, x.Token
            }).ToListAsync(ct);
        // Resolve request receipts only for the bounded active attempt
        // tokens. A stop from an older attempt on the same VMID must not
        // be misreported as a stop of the current owner.
        var claimIds = claimRecords.Select(x => x.QueueItemId).ToArray();
        var claimStopTags = claimRecords
            .Select(x => MigrationDistributedStopWatcher.NativeAttemptTag(x.Token))
            .ToArray();
        var stopReceiptsForClaims = await _db.Set<MigrationQueueLog>()
            .AsNoTracking().Where(x =>
                x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                claimIds.Contains(x.ItemId) &&
                claimStopTags.Contains(x.DataJson))
            .Select(x => new { x.ItemId, x.DataJson }).ToListAsync(ct);
        var stopPairs = stopReceiptsForClaims
            .Where(x => x.DataJson is not null)
            .Select(x => (x.ItemId, Tag: x.DataJson!)).ToHashSet();
        var claimEntries = claimRecords.Select(x => new
        {
            queueId = x.QueueItemId,
            targetVmid = x.TargetVmId,
            state = x.State,
            acquiredUtc = x.AcquiredUtc,
            cooperativeStopRequested = stopPairs.Contains((
                x.QueueItemId,
                MigrationDistributedStopWatcher.NativeAttemptTag(x.Token)))
        }).ToArray();

        var nativeExecutionLeaseCount = await _db.Set<MigrationNativeExecutionLease>()
            .AsNoTracking().CountAsync(ct);
        var nativeExecutionLeasePreview = await _db.Set<MigrationNativeExecutionLease>()
            .AsNoTracking().OrderBy(x => x.QueueItemId).Take(100)
            .Select(x => new { queueId = x.QueueItemId, mode = x.Mode,
                acquiredUtc = x.AcquiredUtc }).ToArrayAsync(ct);
        var nativeCutoverLeaseCount = _db is MigrationDbContext
            ? await _db.Set<MigrationNativeCutoverLease>().AsNoTracking().CountAsync(ct)
            : 0;
        return Ok(new
        {
            databaseLeaseHeld = lease is not null,
            durableStopRequested,
            remoteStopAndExitVerified = false,
            databaseLeaseMode = lease?.Mode,
            databaseLeaseAcquiredUtc = lease?.AcquiredUtc,
            localManualRunning = _runner.IsRunning,
            localAutomatedRunning = MigrationAutomationQueueStageController.IsRunning,
            localNativeRunning = MigrationQueueControlGate.NativeRunning,
            nativeDispatchScheduled = MigrationAutomationQueueStageController.IsNativeDispatchScheduled,
            unfinishedCount = total,
            unfinishedTruncated = total > entries.Count,
            unfinished = entries,
            nativeDoneAuditCount = nativeAuditCount,
            nativeDoneAuditTruncated = nativeAuditCount > nativeAuditEntries.Count,
            nativeDoneAudit = nativeAuditEntries,
            activeNativeAttemptClaimCount = claimCount,
            activeNativeAttemptClaimsTruncated = claimCount > claimEntries.Length,
            activeNativeAttemptClaims = claimEntries,
            nativeExecutionLeaseCount,
            nativeExecutionLeasesTruncated = nativeExecutionLeaseCount > nativeExecutionLeasePreview.Length,
            nativeExecutionLeasePreview,
            nativeCutoverLeaseCount,
            guidance = lease is null
                ? "No global migration lease is currently held."
                : "Check ALL BareProx instances and VMware/ONTAP/Proxmox state before any operator-controlled lease reconciliation. A held lease does not prove a worker is still running."
        });
    }

    /// <summary>
    /// Read-only recovery triage for all migration routes, including legacy
    /// Windows and manual imports. A queue state is NOT infrastructure proof
    /// and this endpoint never unlocks, retries, deletes or changes power.
    /// </summary>
    [HttpGet("QueueRecovery/{queueId:int}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> QueueRecovery(int queueId, CancellationToken ct)
    {
        if (queueId <= 0)
            return BadRequest(new { ok = false, error = "A valid queue ID is required." });
        var job = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueId, ct);
        if (job is null)
            return NotFound(new { ok = false, error = "Queue entry no longer exists; immutable logs may still require recovery." });

        var lease = await _db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        var nativeClaim = await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .Where(x => x.QueueItemId == queueId)
            .Select(x => new { x.State, x.Token }).SingleOrDefaultAsync(ct);
        var osLease = await _db.Set<MigrationNativeExecutionLease>().AsNoTracking()
            .Where(x => x.QueueItemId == queueId)
            .Select(x => new { x.Mode }).SingleOrDefaultAsync(ct);
        var cutoverSlotHeld = await MigrationRecoveryEvidence
            .HasRetainedCutoverSlotForQueueAsync(_db, queueId, ct);

        // Recovery diagnosis must distinguish the operator's settings
        // from actual safe native concurrency. This is read-only SQLite
        // evidence, not proof that the OS worker is alive or remote jobs
        // have completed. Never expose execution tokens or worker owners.
        var selectedConcurrency = job.MigrationSelectionIdAtQueue is int selectionId
            ? await _db.Set<MigrationSelection>().AsNoTracking()
                .Where(x => x.Id == selectionId)
                .Select(x => new
                {
                    x.MaxParallelMigrations
                }).SingleOrDefaultAsync(ct)
            : null;
        var nativeRunningClaimCount = await _db.Set<MigrationNativeAttemptLease>()
            .AsNoTracking().CountAsync(x => x.State == "Running", ct);
        var nativeReservedClaimCount = await _db.Set<MigrationNativeAttemptLease>()
            .AsNoTracking().CountAsync(x => x.State == "Reserved", ct);
        var nativeExecutionClaimCount = await _db.Set<MigrationNativeExecutionLease>()
            .AsNoTracking().CountAsync(ct);
        var pendingCleanup = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .AnyAsync(p => p.ItemId == queueId && p.DataJson != null &&
                (p.Step == BareProx.Services.Migration.OntapNative
                    .NativeOntapSnapshotCleanupWorker.PendingStep &&
                    !_db.Set<MigrationQueueLog>().Any(d =>
                        d.ItemId == queueId &&
                        d.Step == BareProx.Services.Migration.OntapNative
                            .NativeOntapSnapshotCleanupWorker.DeletedStep &&
                        d.DataJson == p.DataJson) ||
                 p.Step == BareProx.Services.Migration.Planning
                    .NativeSharedCutoverWaveJournal.SnapshotStep &&
                    !_db.Set<MigrationQueueLog>().Any(d =>
                        d.ItemId == queueId &&
                        d.Step == BareProx.Services.Migration.Planning
                            .NativeSharedWaveSnapshotCleanupWorker.DeletedStep &&
                        d.DataJson == p.DataJson)), ct);
        var recoveryEvidence = await MigrationRecoveryEvidence
            .QueueIdsRequiringRetention(_db).AnyAsync(id => id == queueId, ct);
        // Show a bounded, reverse-chronological diagnostic timeline, not
        // just the last status. Do NOT include DataJson: immutable receipts
        // may hold exact attempt identifiers or remote recovery metadata.
        // SQLite UTC DateTime values can be materialized with unspecified
        // Kind, so normalize after EF has completed the SQL projection.
        var recentLogs = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId)
            .OrderByDescending(x => x.Utc).ThenByDescending(x => x.Id)
            .Take(12)
            .Select(x => new { x.Utc, x.Step, x.Level, x.Message })
            .ToListAsync(ct);
        var lastLog = recentLogs.FirstOrDefault();

        // Stop receipts are scoped to the CURRENT exact VM attempt. A
        // request from an older attempt on the same queue identity must
        // never be presented as an active stop request; do not serialize
        // the actual claim token or its hash to the browser.
        var nativeStopTag = nativeClaim?.Token is Guid nativeToken &&
            nativeToken != Guid.Empty
                ? MigrationDistributedStopWatcher.NativeAttemptTag(nativeToken)
                : null;
        var nativeStopRequested = nativeStopTag is not null &&
            await _db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(log => log.ItemId == queueId &&
                    log.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                    log.DataJson == nativeStopTag, ct);

        var paused = job.Status == "AutomationShutdownPaused";
        var untouched = job.Status is "Queued" or "AutomationPending";
        var terminal = job.Status is "Done" or "Completed" or "Canceled" or
            "Cancelled" or "AutomationCanceled" or "AutomationCancelled" ||
            job.Status.EndsWith("Failed", StringComparison.OrdinalIgnoreCase);
        var heldOwner = nativeClaim is not null || osLease is not null ||
            cutoverSlotHeld;
        // When the shared lease is in a native OS mode, a different VM
        // must actually retain its matching execution lease. A stale
        // orphaned singleton OS label alone is not an active native batch.
        var matchingOtherOsOwner = lease is not null &&
            lease.Mode is ("NativeWindows" or "NativeLinux") &&
            await _db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                .AnyAsync(ex => ex.QueueItemId != queueId &&
                    ex.RunLeaseToken == lease.Token &&
                    ex.WorkerOwner == lease.Owner &&
                    ex.Mode == lease.Mode, ct);
        var canCancelPendingDuringNativeBatch =
            job.Status == "AutomationPending" &&
            job.NativeQcow2SelectedAtQueue && !heldOwner &&
            !recoveryEvidence && !pendingCleanup &&
            lease is not null &&
            (lease.Mode == "NativeBatch" || matchingOtherOsOwner);
        var localWorkerActive = _runner.IsRunning ||
            MigrationAutomationQueueStageController.IsRunning ||
            MigrationAutomationQueueStageController.IsNativeDispatchScheduled ||
            MigrationQueueControlGate.NativeRunning;
        var removalBlockers = new List<string>();
        if (!terminal && !untouched)
            removalBlockers.Add(
                "The migration has started or is paused. Request stop or inspect recovery before removal.");
        if (localWorkerActive)
            removalBlockers.Add(
                "A migration dispatcher or worker is still active in this BareProx process.");
        if (lease is not null)
            removalBlockers.Add(
                "The shared migration database lease remains held (" + lease.Mode + ").");
        if (nativeClaim is not null)
            removalBlockers.Add(
                "The native source/VMID attempt claim remains in state " + nativeClaim.State + ".");
        if (osLease is not null)
            removalBlockers.Add(
                "An independently persisted native OS execution lease remains (" + osLease.Mode + ").");
        if (cutoverSlotHeld)
            removalBlockers.Add(
                "A durable native cutover slot remains reserved; reconcile its exact attempt before removing this VM.");
        if (pendingCleanup)
            removalBlockers.Add(
                "The exact ONTAP cutover snapshot cleanup has not been confirmed.");
        if (terminal && job.Status is not ("Done" or "Completed") && recoveryEvidence)
            removalBlockers.Add(
                "A failed or canceled cutover has immutable recovery receipts requiring operator reconciliation.");
        // Read-only diagnosis; no claim that a remote task is stopped.
        // Every destructive request has to recheck its own CAS predicate.
        var databaseOnlyRemovalCandidate = removalBlockers.Count == 0;
        var canContinueOriginalPause = paused && lease is not null &&
            lease.Mode == "LegacyWindows" && !localWorkerActive &&
            MigrationAutomationQueueStageController.CanContinuePausedWithLease(
                queueId, lease.Token, lease.Owner);
        var continuationPolicy = canContinueOriginalPause
            ? "Exact original in-process shutdown owner is present. Continue may recheck VMware shutdown without repeating GuestPrep; the POST still revalidates ownership."
            : paused
            ? "The original paused LegacyWindows process owner cannot be verified. Do not resume automatically after restart or missing lease; use Cancel cutover or infrastructure recovery."
            : canCancelPendingDuringNativeBatch
            ? "This future native VM remains unstarted while another VM owns the native batch. Its individual Cancel action is available without canceling the active worker. Resume is not applicable."
            : untouched
            ? "This attempt has not started. Use Run queue, not Resume, after any owner conflicts have been resolved."
            : "General native retry/resume after GuestPrep, shutdown, ONTAP cloning or Proxmox import is not implemented. Manual infrastructure reconciliation is required before any new attempt.";
        var actionGuidance = paused
            ? "Continue is available only while this process still owns the exact original LegacyWindows batch lease and paused queue membership. After BareProx restarts or the owner lease is missing, Continue is blocked: do not silently repeat shutdown or import. Cancel cutover records a terminal state without undoing VMware shutdown, and recovery receipts remain."
            : canCancelPendingDuringNativeBatch
            ? "Cancel may stop only this untouched future native VM. The server serializes its status, exact batch lease and recovery evidence, and the dispatcher skips it. Remove remains blocked while the shared lease exists."
            : untouched
            ? "An unstarted queue item may be canceled or removed only when its database owner and recovery evidence permit it. The server rechecks ownership atomically."
            : heldOwner
            ? "This attempt has retained durable native ownership. Request stop if the exact attempt is still active, then inspect VMware, ONTAP jobs/snapshots and Proxmox before any recovery. Do not re-run GuestPrep or clone."
            : terminal && lease is null && !pendingCleanup && !recoveryEvidence
            ? "The database reports a terminal job without retained ownership or cutover receipts. Removal may be requested; the server will recheck ownership and state."
            : "Request Stop queue for an active legacy job, or inspect the retained lease, ONTAP clones/snapshots and Proxmox. A terminal state or stopped BareProx process does not by itself authorize retry, deletion or lease release.";

        NativeParallelOwnership.Plan? parallelPlan = null;
        if (lease is not null && lease.Mode == "NativeBatch")
        {
            var batchIdentity = new NativeQcow2DatabaseRunLeaseService.Lease(
                lease.Token, lease.Mode, lease.Owner, lease.AcquiredUtc);
            if (await NativeParallelOwnership.IsAdmittedAsync(_db, queueId, batchIdentity, ct))
            {
                try { parallelPlan = await NativeParallelOwnership.ReadPlanAsync(_db, job, batchIdentity, ct); }
                catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException)
                {
                    // Diagnostic only: invalid metadata never authorizes work.
                    removalBlockers.Add("The frozen parallel native plan is inconsistent; retain ownership for review.");
                }
            }
        }

        return Ok(new
        {
            ok = true,
            queueId,
            queueStatus = job.Status,
            outputDiskMode = job.OutputDiskModeAtQueue,
            nativeRequested = job.NativeQcow2SelectedAtQueue,
            databaseLeaseHeld = lease is not null,
            databaseLeaseMode = lease?.Mode,
            nativeClaimState = nativeClaim?.State,
            nativeStopRequested,
            nativeExecutionMode = osLease?.Mode,
            nativeCutoverSlotHeld = cutoverSlotHeld,
            configuredMigrationWorkers = selectedConcurrency?.MaxParallelMigrations,
            effectiveNativeMigrationWorkers = parallelPlan?.MigrationLimit ?? 1,
            nativeRunningClaimCount,
            nativeReservedClaimCount,
            nativeExecutionClaimCount,
            nativeConcurrencyLimitedBySingleton = parallelPlan is null,
            pendingSnapshotCleanup = pendingCleanup,
            durableRecoveryEvidence = recoveryEvidence,
            shutdownPaused = paused,
            isTerminal = terminal,
            databaseOnlyRemovalCandidate,
            removalBlockers,
            canCancelPendingDuringNativeBatch,
            canContinueOriginalPause,
            continuationPolicy,
            // SQLite often materializes UTC DateTime values with
            // Kind=Unspecified. Emit an explicit UTC offset so the
            // browser's local 24-hour timestamp is not shifted twice
            // or interpreted as if it originated in the local zone.
            lastJournalUtc = lastLog is null ? (DateTime?)null :
                DateTime.SpecifyKind(lastLog.Utc, DateTimeKind.Utc),
            lastJournalStep = lastLog?.Step,
            lastJournalLevel = lastLog?.Level,
            lastJournalMessage = lastLog?.Message,
            // Read-only, bounded log excerpt. All original log rows and
            // opaque receipt payloads remain untouched in the database.
            recentJournal = recentLogs.Select(log => new
            {
                utc = DateTime.SpecifyKind(log.Utc, DateTimeKind.Utc),
                step = log.Step,
                level = log.Level,
                message = log.Message
            }).ToArray(),
            actionGuidance,
            guidance = "Read-only database triage only. No live vCenter, ONTAP or Proxmox verification was performed; external tasks may still be running."
        });
    }

    /// <summary>
    /// Read-only, bounded native attempt recovery classification from
    /// persisted queue and receipt evidence. A queue's Done status alone
    /// is NEVER proof that VMware, ONTAP and the Proxmox guest are healthy.
    /// This API never releases leases or retries operations.
    /// </summary>
    [HttpGet("NativeRecovery/{queueId:int}")]

    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> NativeRecovery(
        int queueId,
        [FromServices] BareProx.Services.Migration.OntapNative.NativeQcow2ExclusiveQueueRecoveryInspector inspector,
        CancellationToken ct)
    {
        if (queueId <= 0)
            return BadRequest(new
            {
                ok = false,
                error = "Positive migration queue ID is required."
            });
        var result = await inspector.InspectAsync(queueId, ct);
        // Do not include serialized reservations, guest secrets, route
        // tokens, credentials or potentially sensitive raw journal bodies.
        return Ok(new
        {
            queueId = result.QueueId,
            queueStatus = result.QueueStatus,
            // AttemptId is also the exact durable claim token. The
            // Recovery endpoint is read-only and must not expose owner
            // secrets to the browser, even to a logged-in operator.
            route = result.Route?.ToString(),
            state = result.State.ToString(),
            requiresManualReview = result.RequiresManualReview,
            missingEvidence = result.MissingEvidence,
            explanation = result.Explanation,
            guidance = "Database-only recovery classification. Verify actual VMware power, ONTAP snapshot/clone state, QCOW2 publication and Proxmox/QGA guest identity before any manual recovery."
        });
    }

    /// <summary>
    /// Durable request to fence ONE native queue attempt at its next guarded
    /// boundary. Unlike RequestStop, this does not cancel the entire batch.
    /// It is not proof that VMware, ONTAP or Proxmox has stopped accepted work.
    /// </summary>
    [HttpPost("RequestNativeAttemptStop/{queueId:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RequestNativeAttemptStop(int queueId, CancellationToken ct)
    {
        if (queueId <= 0)
            return BadRequest(new { ok = false, error = "A valid queue ID is required." });

        await using var tx = await _db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        var claim = await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueId, ct);
        if (claim is null || claim.Token == Guid.Empty ||
            claim.State is not ("Reserved" or "Running"))
            return Conflict(new { ok = false,
                error = "There is no exact reserved/running native VM attempt to stop." });

        var queued = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueId, ct);
        if (queued is null || !queued.NativeQcow2SelectedAtQueue ||
            queued.Status is "Done" or "Archived" ||
            queued.VmId != claim.TargetVmId ||
            !string.Equals(queued.VmxPath, claim.SourceVmxPath, StringComparison.Ordinal) ||
            BareProx.Services.Migration.OntapNative.NativeVmwarePowerGuard
                .NormalizeBiosUuid(queued.Uuid) != claim.SourceBiosUuid)
            return Conflict(new { ok = false,
                error = "The native VM claim and frozen source/target identity do not match." });

        // Bind the request to the exact attempt, never a reusable VMID or
        // timestamp. A later attempt is unaffected by this journal entry.
        var tag = MigrationDistributedStopWatcher.NativeAttemptTag(claim.Token);
        var alreadyRequested = await _db.Set<MigrationQueueLog>()
            .AsNoTracking().AnyAsync(x => x.ItemId == queueId &&
                x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                x.DataJson == tag, ct);
        if (!alreadyRequested)
        {
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId,
                ServerName = queued.Name,
                Utc = DateTime.UtcNow,
                Step = MigrationDistributedStopWatcher.NativeAttemptRequestStep,
                Level = "Warning",
                DataJson = tag,
                Message = "Operator requested a cooperative stop for this exact native VM attempt. " +
                    "The next guarded source/destination boundary will reject new work. " +
                    "Already accepted remote operations and worker exit are not verified."
            });
            await _db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);

        // DO NOT signal the old batch-wide cancellation token here: it
        // would stop unrelated VMs in a future concurrent native batch.
        return Accepted(new
        {
            ok = true,
            queueId,
            targetVmid = claim.TargetVmId,
            attemptState = claim.State,
            durableRequestWritten = true,
            alreadyRequested,
            localWorkerCanceled = false,
            remoteAcknowledged = false,
            terminationVerified = false,
            externalStateVerified = false,
            databaseLeaseReleased = false,
            recordsDeleted = false,
            message = "Attempt-specific stop fence saved. Active operations may still run " +
                "until the next guarded boundary; VMware, ONTAP and Proxmox must be inspected " +
                "before recovery or lease release."
        });
    }

    /// <summary>
    /// Request a cooperative stop for the current migration run.
    /// This request signals cancellation; the original native dispatcher
    /// retires verified-stopped execution locks after worker drain. Unknown
    /// remote jobs keep their per-VM recovery claims until separately checked.
    /// </summary>
    [HttpPost("RequestStop")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RequestStop(CancellationToken ct)
    {
        await MigrationQueueControlGate.Sync.WaitAsync(ct);
        try
        {
            var playback = MigrationQueuePlayback.ReadState().Active;
            var manual = _runner.IsRunning;
            var automated = MigrationAutomationQueueStageController.IsRunning;
            var native = MigrationQueueControlGate.NativeRunning ||
                MigrationAutomationQueueStageController.IsNativeDispatchScheduled;
            // Persist a request for the current singleton lease BEFORE
            // signaling local runners. Other instances poll this journal.
            // The signal is bound to the exact lease identity, and no row
            // or lease is ever removed by this endpoint.
            var durableRequestWritten = await TryPersistStopForCurrentLeaseAsync(ct);

            // A failed journal write must never prevent local cancellation.
            // When there is no local worker and no recorded durable request,
            // do not falsely report cross-instance signal delivery.
            if (!playback && !manual && !automated && !native && !durableRequestWritten)
                return Conflict(new
                {
                    ok = false,
                    stopRequested = false,
                    durableRequestWritten = false,
                    localWorkersActive = false,
                    remoteAcknowledged = false,
                    error = "No local runner could be signaled and durable stop delivery is NOT confirmed. Inspect the retained lease and all instances manually."
                });

            MigrationAutomationQueueStageController.RequestOperatorStop();
            var manualSignaled = manual && _runner.RequestStop();
            string? leaseOwner = null;
            try
            {
                leaseOwner = await _db.Set<MigrationRunLease>().AsNoTracking()
                    .Where(x => x.Id == 1)
                    .Select(x => x.Owner)
                    .SingleOrDefaultAsync(ct);
            }
            catch (Exception ex)
            {
                var logger = HttpContext?.RequestServices?.GetService(
                    typeof(ILogger<MigrationQueueControlController>))
                    as ILogger<MigrationQueueControlController>;
                logger?.LogWarning(ex,
                    "Stop requested locally but current durable lease owner could not be read.");
            }
            return Accepted(new
            {
                ok = true,
                stopRequested = durableRequestWritten || playback || manual || automated || native,
                localStopSignaled = playback || manualSignaled || automated || native,
                durableRequestWritten,
                remoteAcknowledged = false,
                leaseOwner,
                manualSignaled,
                automatedSignaled = automated,
                nativeSignaled = native,
                terminationVerified = false,
                externalStateVerified = false,
                databaseLeaseReleased = false,
                recordsDeleted = false,
                message = (playback || manual || automated || native
                    ? "Local cooperative stop was requested. "
                    : "No local worker was active; the owner on another instance must observe the durable request. ") +
                    "Distributed stop journal: " + (durableRequestWritten ? "recorded, observation pending" : "NOT CONFIRMED") +
                    ". The original native dispatcher releases verified stopped queue locks after its worker exit audit. Remote operations are not assumed stopped, and uncertain per-VM claims remain protected."
            });
        }
        finally
        {
            MigrationQueueControlGate.Sync.Release();
        }
    }

    // Durable stop delivery for a held lease. Called only while the
    // process-local migration admission gate is owned. The operator-facing
    // endpoint reports delivery, never remote worker termination.
    // A database outage must not prevent signalling an already-running
    // local worker. The returned false explicitly means cross-instance
    // journal delivery was NOT confirmed.
    private async Task<bool> TryPersistStopForCurrentLeaseAsync(CancellationToken ct)
    {
        try
        {
            return await PersistStopForCurrentLeaseAsync(ct);
        }
        catch (Exception ex)
        {
            var logger = HttpContext?.RequestServices?.GetService(
                typeof(Microsoft.Extensions.Logging.ILogger<MigrationQueueControlController>))
                as Microsoft.Extensions.Logging.ILogger<MigrationQueueControlController>;
            logger?.LogError(ex,
                "Durable migration stop journal write failed. Local cooperative stop must still be attempted.");
            return false;
        }
    }

    private async Task<bool> PersistStopForCurrentLeaseAsync(CancellationToken ct)
    {
        // Serialize the exact-owner proof with the stop receipt. A lease
        // replaced between the first read and SaveChanges must not acquire
        // a stale stop journal or be reported as successfully signaled.
        await using var tx = await _db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        var token = await _db.Set<MigrationRunLease>().AsNoTracking()
            .Where(x => x.Id == 1)
            .Select(x => (Guid?)x.Token)
            .SingleOrDefaultAsync(ct);
        if (!token.HasValue || token.Value == Guid.Empty) return false;

        var tag = BareProx.Services.Migration.MigrationDistributedStopWatcher.LeaseTag(token.Value);
        if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(log =>
            log.Step == BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep &&
            log.DataJson == tag, ct))
            return true; // Exact owner was read within this transaction.

        // The global lease can outlive every visible queue row after an
        // interrupted removal/restart. MigrationQueueLog has no queue FK;
        // ItemId=0 is the existing global-journal convention.
        var anchorId = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .OrderBy(x => x.Id).Select(x => (int?)x.Id)
            .FirstOrDefaultAsync(ct) ?? 0;

        _db.Set<MigrationQueueLog>().Add(new BareProx.Models.MigrationQueueLog
        {
            ItemId = anchorId,
            Utc = DateTime.UtcNow,
            Step = BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep,
            DataJson = tag,
            Level = "Warning",
            Message = "Operator requested cooperative stop for this exact global lease. Worker termination and external jobs are not verified."
        });
        await _db.SaveChangesAsync(ct);
        // Roll back the journal if the exact lease disappeared before commit.
        // SQLite's write transaction prevents a competing lease replacement
        // from committing between this check and our commit.
        if (!await _db.Set<MigrationRunLease>().AsNoTracking()
                .AnyAsync(x => x.Id == 1 && x.Token == token.Value, ct))
            return false;
        await tx.CommitAsync(ct);
        return true;
    }

    // Queue removal is handled by the Migration controller.
}
