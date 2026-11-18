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
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Threading.Channels;
using System.Threading;

namespace BareProx.Controllers;

/// <summary>
/// Automated migration orchestration. Each VM receives its own VMID-specific
/// NetApp snapshot immediately before its guest staging. No VM is staged when
/// its safety snapshot cannot be created. A separate post-shutdown snapshot
/// remains part of AutomatedMigrationExecutionService.
/// </summary>

[Route("Migration/Automation/Queue")]
[Authorize]
public sealed class MigrationAutomationQueueStageController : Controller
{
    private static int _running;
    // Only StagePending may schedule a native worker. This protects the
    // narrow gap before the exclusive workflow itself claims NativeRunning.
    // It is not a replacement for the persistent global migration lease.
    private static int _nativeDispatchScheduled;
    public static bool IsRunning => Volatile.Read(ref _running) != 0;
    public static bool IsNativeDispatchScheduled =>
        Volatile.Read(ref _nativeDispatchScheduled) != 0;

    // Paused shutdown cutovers continue to own the original durable batch
    // lease until all paused items have been independently reconciled.
    private static Guid _pausedLeaseToken = Guid.Empty;
    private static int[] _pausedBatchItems = Array.Empty<int>();

    // Read-only UI hint. ContinuePaused independently repeats these
    // checks under MigrationQueueControlGate.Sync and compares the
    // current durable SQLite owner. A process restart cannot reuse the
    // vanished in-memory owner token for a paused cutover.
    private static bool IsOriginalLocalPausedOwner(string? owner)
    {
        if (string.IsNullOrWhiteSpace(owner)) return false;
        var prefix = "auto-" + Environment.MachineName + "-" +
            Environment.ProcessId + "-";
        return owner.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(owner[prefix.Length..], "N", out _);
    }

    private static bool HasOriginalPausedBatchLease(
        int queueId, Guid leaseToken, string? leaseOwner) =>
        queueId > 0 && leaseToken != Guid.Empty &&
        IsOriginalLocalPausedOwner(leaseOwner) &&
        _pausedLeaseToken == leaseToken &&
        _pausedBatchItems.Contains(queueId) &&
        !IsNativeDispatchScheduled &&
        !MigrationQueueControlGate.NativeRunning &&
        !OperatorStopRequested;

    // Read-only hint; the POST has already set IsRunning=true when it
    // verifies the same original batch ownership under the sync gate.
    public static bool CanContinuePausedWithLease(
        int queueId, Guid leaseToken, string? leaseOwner) =>
        !IsRunning && HasOriginalPausedBatchLease(queueId, leaseToken, leaseOwner);


    // Explicit operator stop for background native/legacy workers. A cancelled
    // generation cannot be reused while its former workers may still run.
    private static readonly object OperatorStopLock = new();
    private static CancellationTokenSource _operatorStop = new();
    public static bool OperatorStopRequested => _operatorStop.IsCancellationRequested;

    public static bool RequestOperatorStop()
    {
        lock (OperatorStopLock)
        {
            // The stop barrier applies to ALL migration admission in this
            // process, even if only the manual runner is currently active.
            var active = IsRunning || IsNativeDispatchScheduled ||
                MigrationQueueControlGate.NativeRunning || MigrationQueuePlayback.ReadState().Active;
            MigrationQueuePlayback.Stop();
            _operatorStop.Cancel();
            return active;
        }
    }

    // Called after verified stopped-owner retirement, with the queue gate held.
    internal static bool ResetOperatorStopAfterQueueRecovery(IMigrationQueueRunner manualRunner)
    {
        lock (OperatorStopLock)
        {
            if (MigrationQueueControlGate.Sync.CurrentCount != 0 ||
                IsRunning || IsNativeDispatchScheduled || manualRunner.IsRunning ||
                MigrationQueueControlGate.NativeRunning)
                return false;
            if (_operatorStop.IsCancellationRequested)
            {
                var previous = _operatorStop;
                _operatorStop = new CancellationTokenSource();
                previous.Dispose();
            }
            _pausedLeaseToken = Guid.Empty;
            _pausedBatchItems = Array.Empty<int>();
            return true;
        }
    }

    private static CancellationTokenSource BeginOperatorStopScope(CancellationToken hostStopping)
    {
        lock (OperatorStopLock)
        {
            // Fail closed: a stop request cannot be reset while any work
            // may still own the original batch lease.
            return CancellationTokenSource.CreateLinkedTokenSource(
                hostStopping, _operatorStop.Token);
        }
    }

    [HttpPost("StagePending")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StagePending(
        [FromServices] MigrationStoreDbContext store,
        [FromServices] BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService databaseLease,
        [FromServices] IMigrationQueueRunner manualRunner,
        [FromServices] IServiceScopeFactory scopeFactory,
        [FromServices] IHostApplicationLifetime lifetime,
        [FromServices] ILogger<MigrationAutomationQueueStageController> logger,
        CancellationToken ct)
    {
        if (MigrationQueuePlayback.ReadState().Active && !MigrationQueuePlayback.IsDispatching)
            return Conflict(new { ok = false, error = "Use Run queue to include VMs in the current Play session." });
        bool parallelNativeEnabled = false;
        var db = store.Db;
        // Native and legacy requests enter through this SAME action.
        // Resolve native choice before registering the legacy worker flag:
        // the exclusive native workflow acquires NativeRunning itself,
        // and must never run concurrently with legacy StagePending.
        int[] nativeQueueIds = Array.Empty<int>();
        int[] deferredLegacyIds = Array.Empty<int>();
        int? manualCloneSelectionId = null;
        // Preserve the saved operator VM wave size; cutover uses that same limit.
        BareProx.Services.Migration.Planning.Scheduling.NativeMigrationConcurrencyPlan?
            nativeConcurrency = null;
        BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService.Lease?
            nativeBatchLease = null;
        // A requested stop blocks admission until workers drain and the
        // automatic stopped-owner check retires that exact execution lease.
        if (_operatorStop.IsCancellationRequested)
            return Conflict(new { ok = false,
                error = "Cancellation is still draining or stopped ownership could not be verified. Stopped execution locks are checked automatically; inspect Recovery if this persists." });
        if (Volatile.Read(ref _nativeDispatchScheduled) != 0)
            return Conflict(new { ok = false,
                error = "An exclusive native queue dispatch is already scheduled." });
        await MigrationQueueControlGate.Sync.WaitAsync(ct);
        try
        {
            if (IsRunning || manualRunner.IsRunning ||
                MigrationQueueControlGate.NativeRunning ||
                Volatile.Read(ref _nativeDispatchScheduled) != 0)
                return Conflict(new { ok = false,
                    error = "Another manual, native or legacy migration owns queue execution." });

            var admission = new
                BareProx.Services.Migration.OntapNative.NativeQcow2SingleDispatcherAdmissionService(db);
            // An active Play session is the only authority for which
            // pending IDs may enter the next automated batch. A VM
            // excluded after initial power-state failure must NOT be
            // silently pulled back in by another route or later batch.
            var accepted = MigrationQueuePlayback.ReadState();
            var planned = await admission.PlanPendingBatchAsync(
                ct, accepted.Active ? accepted.AcceptedIds : null,
                allowMixedNativeSelections: accepted.Active);
            var nativeSelection = planned.Selection;
            MigrationQueuePlayback.MarkDeferredToNextDispatch(planned.DeferredQueueIds ?? Array.Empty<int>());
            if (accepted.Active && planned.HasNativeCandidates)
                MigrationQueuePlayback.MarkDeferredToNextDispatch(planned.LegacyQueueIds);
            if (planned.HasWork && planned.Selection is not null)
                logger.LogInformation("Next dispatch: anchored at datastore {Datastore}, {Jobs} jobs in the shared scheduler; {Waiting} deferred jobs wait for the next dispatch.",
                    planned.Selection.StorageIdentifier, planned.Candidates.Count, planned.WaitingOtherSelections);
            if (!planned.HasWork && accepted.Active)
            {
                var manualClone = await db.Set<MigrationQueueItem>().AsNoTracking()
                    .Where(x => accepted.AcceptedIds.Contains(x.Id) && x.Status == "Queued" &&
                        (x.OutputDiskModeAtQueue == 2 || x.OutputDiskModeAtQueue == 3))
                    .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                    .Select(x => new { x.MigrationSelectionIdAtQueue, x.NativeQcow2SelectedAtQueue })
                    .FirstOrDefaultAsync(ct);
                if (manualClone is not null)
                {
                    if (manualClone.NativeQcow2SelectedAtQueue)
                        throw new InvalidOperationException("Manual QCOW2/RAW has conflicting queued automation settings. Review and requeue the VM.");
                    manualCloneSelectionId = manualClone.MigrationSelectionIdAtQueue;
                    if (manualCloneSelectionId is not > 0)
                        throw new InvalidOperationException("Manual QCOW2/RAW requires saved migration settings. Review and requeue the VM.");
                    nativeSelection = await db.Set<MigrationSelection>().AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == manualCloneSelectionId, ct)
                        ?? throw new InvalidOperationException("The saved migration settings for manual QCOW2/RAW are missing.");
                }
            }
            if (planned.HasNativeCandidates || manualCloneSelectionId.HasValue)
            {
                // Native work runs first. Legacy opt-outs retain their
                // untouched queued status and are handed the SAME singleton
                // database lease after all native VMs verify Done.
                if (Interlocked.CompareExchange(ref _nativeDispatchScheduled, 1, 0) != 0)
                    return Conflict(new { ok = false,
                        error = "Another native migration admission is in progress." });
                try
                {
                    // Resolve and validate the immutable native worker
                    // capacity BEFORE acquiring the persistent global
                    // owner. Invalid or missing settings must not strand
                    // a newly-created lease with no worker scheduled.
                    var selection = nativeSelection ?? throw new InvalidOperationException(
                        "Native batch is missing its persisted migration settings.");
                    // Worker capacity is cluster-wide, not a per-datastore allowance.
                    // Use the same canonical row as Settings, without changing
                    // the actual pinned source/destination settings.
                    var concurrencySettings = await db.Set<MigrationSelection>().AsNoTracking()
                        .Where(x => x.ClusterId == selection.ClusterId)
                        .OrderBy(x => x.Id).FirstAsync(ct);
                    nativeQueueIds = planned.NativeQueueIds;
                    deferredLegacyIds = planned.LegacyQueueIds;
                    nativeConcurrency = BareProx.Services.Migration.Planning.Scheduling
                        .NativeMigrationConcurrencyPlan.FromSelection(
                            concurrencySettings,
                            MigrationQueuePlayback.ReadState().Active ? 256 : nativeQueueIds.Length);
                    parallelNativeEnabled = nativeConcurrency.RequestedMigrationWorkers > 1;

                    // INSERT the one persistent claim under the same gate
                    // BEFORE any worker or HTTP response can run. This
                    // lease remains present between sequential native VMs.
                    nativeBatchLease = await databaseLease.AcquireAsync(
                        "NativeBatch", Environment.MachineName + ":" + Environment.ProcessId + ":nativebatch-" + Guid.NewGuid().ToString("N"), ct);
                }
                catch
                {
                    // If acquisition was ambiguous, its persisted lease is
                    // still authoritative and must be reconciled manually.
                    Interlocked.Exchange(ref _nativeDispatchScheduled, 0);
                    throw;
                }
            }
        }
        catch (InvalidOperationException e)
        {
            return Conflict(new { ok = false, error = e.Message });
        }
        finally
        {
            MigrationQueueControlGate.Sync.Release();
        }
        if (nativeQueueIds.Length != 0 || manualCloneSelectionId.HasValue)
        {
            var idsToRun = nativeQueueIds;
            var legacyToRunAfterNative = deferredLegacyIds;
            var concurrency = nativeConcurrency ??
                throw new InvalidOperationException(
                    "Native concurrency limits must be resolved from saved settings.");
            var readinessParallelism = concurrency.ReadinessWorkers;
            var diskParallelism = concurrency.DiskWorkersPerVm;
            var inheritedBatch = nativeBatchLease ??
                throw new InvalidOperationException(
                    "Native queue cannot run without its persisted batch lease.");
            var nativeStopScope = BeginOperatorStopScope(lifetime.ApplicationStopping);
            var stoppingNative = nativeStopScope.Token;
            _ = Task.Run(async () =>
            {
                int? failedNativeId = null;
                try
                {
                    // Non-mutating VMware source identity and VMX checks can
                    // safely overlap. Each check uses its own scoped DbContext,
                    // while the already-acquired NativeBatch lease prevents
                    // competing dispatchers from accepting migration work.
                    // Guest preparation and cutover remain exclusive below.
                    var readinessFailures = new ConcurrentDictionary<int, Exception>();
                    using (var readinessSlots = new SemaphoreSlim(
                        readinessParallelism, readinessParallelism))
                    {
                        await Task.WhenAll(idsToRun.Select(async id =>
                        {
                            await readinessSlots.WaitAsync(stoppingNative);
                            try
                            {
                                using var playbackWorker = MigrationQueuePlayback.EnterWorker(id);
                                await MigrationQueuePlayback.WaitIfPausedAsync(stoppingNative);
                                using var scope = scopeFactory.CreateScope();
                                var readinessWorker = scope.ServiceProvider.GetRequiredService<
                                    BareProx.Services.Migration.OntapNative.NativeQcow2ExclusiveQueueWorker>();
                                await readinessWorker.CheckReadOnlyReadinessAsync(
                                    id, stoppingNative);
                            }
                            catch (Exception error) when (!stoppingNative.IsCancellationRequested)
                            {
                                readinessFailures[id] = error;
                                logger.LogWarning(error,
                                    "Native queue {QueueId} failed read-only batch readiness; other VMs may proceed.",
                                    id);
                            }
                            finally
                            {
                                readinessSlots.Release();
                            }
                        }));
                    }
                    // Persist failed preflights sequentially, before ANY VM
                    // begins guest preparation, shutdown or ONTAP operations.
                    // Do not retry a source whose identity failed inspection.
                    var powerStateDeferred = new HashSet<int>();
                    if (!readinessFailures.IsEmpty)
                    {
                        using var failureScope = scopeFactory.CreateScope();
                        var failureDb = failureScope.ServiceProvider
                            .GetRequiredService<MigrationStoreDbContext>().Db;
                        // Only a confirmed WRONG live vCenter power state,
                        // BEFORE any immutable native admission or source
                        // operation, may be excluded for an operator Play
                        // retry. All ambiguous HTTP/identity/Tools failures
                        // retain the original fail-closed handling.
                        foreach (var failure in readinessFailures.OrderBy(x => x.Key))
                        {
                            if (!BareProx.Services.Migration.OntapNative
                                    .NativeQcow2ExclusiveQueueWorker
                                    .IsInitialPowerStateMismatch(failure.Value) ||
                                !await BareProx.Services.Migration.OntapNative
                                    .NativeQcow2ExclusiveQueueWorker
                                    .DeferUnstartedPowerMismatchAsync(failureDb,
                                        failure.Key, inheritedBatch, stoppingNative))
                                continue;
                            powerStateDeferred.Add(failure.Key);
                            if (!MigrationQueuePlayback.ExcludeUnstartedPowerMismatch(failure.Key))
                                logger.LogWarning(
                                    "Deferred native VM {QueueId} was not present in the current Play selection.",
                                    failure.Key);
                            logger.LogWarning(
                                "Native VM {QueueId} rejected from this Play run due to initial power state; remains Pending for explicit Play.",
                                failure.Key);
                        }
                        // A tracked SaveChanges UPDATE would overwrite a
                        // concurrent CancelPending status after the earlier
                        // read. Protect all readiness status/journal writes
                        // with SQLite serializable ownership and status CAS.
                        await using var failureTx = await failureDb.Database
                            .BeginTransactionAsync(System.Data.IsolationLevel.Serializable,
                                stoppingNative);
                        foreach (var failure in readinessFailures.OrderBy(x => x.Key))
                        {
                            if (powerStateDeferred.Contains(failure.Key)) continue;
                            var item = await failureDb.Set<MigrationQueueItem>()
                                .AsNoTracking().SingleAsync(x => x.Id == failure.Key, stoppingNative);
                            if (item.Status == "Canceled")
                                continue;
                            if (item.Status != "AutomationPending")
                                throw new InvalidOperationException(
                                    "Native queue state changed during read-only readiness; batch must stop.");
                            var failed = await failureDb.Set<MigrationQueueItem>()
                                .Where(x => x.Id == failure.Key &&
                                    x.Status == "AutomationPending" &&
                                    !failureDb.Set<MigrationNativeAttemptLease>().Any(claim =>
                                        claim.QueueItemId == x.Id) &&
                                    !failureDb.Set<MigrationNativeExecutionLease>().Any(ex =>
                                        ex.QueueItemId == x.Id))
                                .ExecuteUpdateAsync(x => x.SetProperty(
                                    row => row.Status, "Failed"), stoppingNative);
                            if (failed != 1)
                                throw new InvalidOperationException(
                                    "Native readiness lost its unstarted queue owner; preserve recovery and stop the batch.");
                            // Expose only fixed, reviewed non-secret
                            // configuration diagnostics. Unknown upstream
                            // exception messages may contain API payloads,
                            // paths or credentials and stay in server logs.
                            var reason = (failure.Value as MigrationInventoryConflictException)?.Message
                                ?? NativeQcow2QueuedSourceEvidenceService
                                    .DescribeHardwareChange(failure.Value, canRequeue: true)
                                ?? (failure.Value is InvalidOperationException &&
                                    (failure.Value.Message ==
                                        "The queued native destination or ONTAP volume is not pinned." ||
                                     failure.Value.Message ==
                                        "Native migration has no frozen destination or pinned ONTAP volume.")
                                    ? "The queued destination or ONTAP volume is not pinned. Verify migration storage settings and requeue this VM."
                                    : "Native VMware source readiness failed with " +
                                        failure.Value.GetType().Name +
                                        ". Check the server log before requeueing.");
                            failureDb.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                            {
                                ItemId = failure.Key,
                                ServerName = item.Name,
                                Utc = DateTime.UtcNow,
                                Step = "NativeReadiness",
                                Level = "Error",
                                Message = reason + " Other queued VMs remain eligible."
                            });
                        }
                        await failureDb.SaveChangesAsync(stoppingNative);
                        await failureTx.CommitAsync(stoppingNative);
                    }
                    // Deferred power-state-only items are NOT batch members:
                    // they remain AutomationPending, have no immutable native
                    // admission or external intent, and must not be counted
                    // in the final terminal audit or silently retried.
                    idsToRun = idsToRun.Except(powerStateDeferred).ToArray();
                    // The same independently owned VM lifecycle also handles
                    // concurrency=1, so one serial failure cannot strand later VMs.
                    var executedIds = await BareProx.Services.Migration.Planning.NativeParallelQueueRunner.RunAsync(
                        scopeFactory, idsToRun.Where(id => !readinessFailures.ContainsKey(id)).ToArray(),
                        inheritedBatch, concurrency, stoppingNative, idsToRun, manualCloneSelectionId);
                    idsToRun = idsToRun.Concat(executedIds).Distinct().ToArray();

                    // A deliberately stopped batch is NOT a successful native
                    // completion. Normal release explicitly rejects the exact
                    // durable Stop receipt. It also cannot audit Canceled
                    // workers before the matching dispatcher-exit receipt
                    // has been written. Route Stop to the post-drain finalizer
                    // in finally, after RecordDispatcherExitAsync.
                    var originalStopTag = BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.LeaseTag(inheritedBatch.Token);
                    bool stoppingOriginalBatch = stoppingNative.IsCancellationRequested;
                    if (!stoppingOriginalBatch)
                    {
                        using var stopCheckScope = scopeFactory.CreateScope();
                        var stopCheckDb = stopCheckScope.ServiceProvider
                            .GetRequiredService<MigrationStoreDbContext>().Db;
                        stoppingOriginalBatch = await stopCheckDb.Set<MigrationQueueLog>()
                            .AsNoTracking().AnyAsync(log =>
                                log.Step == BareProx.Services.Migration
                                    .MigrationDistributedStopWatcher.RequestStep &&
                                log.DataJson == originalStopTag, CancellationToken.None);
                    }
                    if (stoppingOriginalBatch)
                    {
                        logger.LogInformation(
                            "Native batch Stop observed after worker drain. Deferring global lock retirement to the original dispatcher exit receipt; individual VM recovery claims are preserved.");
                    }
                    else
                    {
                    // Verify every queued record is terminal before releasing
                    // the one global owner. Unknown guest/storage outcomes
                    // retain the original lease for manual reconciliation.
                    using (var finalScope = scopeFactory.CreateScope())
                    {
                        var finalDb = finalScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                        var finalLease = finalScope.ServiceProvider.GetRequiredService<
                            BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService>();
                        async Task<bool> OriginalStopArrivedAsync() =>
                            stoppingNative.IsCancellationRequested ||
                            await finalDb.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(log =>
                                log.Step == BareProx.Services.Migration
                                    .MigrationDistributedStopWatcher.RequestStep &&
                                log.DataJson == originalStopTag, CancellationToken.None);
                        var finalStatuses = await finalDb.Set<MigrationQueueItem>().AsNoTracking()
                            .Where(x => idsToRun.Contains(x.Id))
                            .Select(x => new { x.Id, x.Status })
                            .ToListAsync(CancellationToken.None);
                        var owner = await finalLease.ReadAsync(CancellationToken.None);
                        if (finalStatuses.Count != idsToRun.Length ||
                            finalStatuses.Any(x =>
                                x.Status != "Done" &&
                                x.Status != "Canceled" &&
                                !(x.Status?.EndsWith("Failed", StringComparison.OrdinalIgnoreCase) ?? false)) ||
                            owner is null || owner.Token != inheritedBatch.Token ||
                            owner.Mode != "NativeBatch" ||
                            owner.Owner != inheritedBatch.Owner)
                        {
                            // A late Stop invalidates the normal completion
                            // audit; the original stop-exit finalizer will
                            // separately prove all identities and state.
                            if (await OriginalStopArrivedAsync())
                                return;
                            throw new InvalidOperationException(
                                "The native batch did not verify terminal Done/Failed/Canceled results and exact batch owner; operator review is required.");
                        }

                        var settledNativeFailures = new HashSet<int>();
                        foreach (var row in finalStatuses.Where(x => x.Status == "Canceled" ||
                                x.Status.EndsWith("Failed", StringComparison.OrdinalIgnoreCase)))
                                if (await BareProx.Services.Migration.Planning.NativeParallelOwnership.HasExitedFailureAsync(
                                        finalDb, row.Id, inheritedBatch, CancellationToken.None))
                                    settledNativeFailures.Add(row.Id);

                        // The final global lease release is NEVER justified
                        // by Canceled/Failed labels alone. Canceled native
                        // VMs require the exact immutable operator receipt
                        // and absence of any native attempt, OS lease or
                        // irreversible cutover evidence. Failed VMs cannot
                        // carry unresolved route/clone/cleanup intents.
                        foreach (var canceledId in finalStatuses
                            .Where(x => x.Status == "Canceled").Select(x => x.Id))
                        {
                            if (!settledNativeFailures.Contains(canceledId) &&
                                !await BareProx.Services.Migration.OntapNative
                                .NativeMigrationAttemptClaimService.IsProvenUnstartedCanceledAsync(
                                    finalDb, canceledId, inheritedBatch, CancellationToken.None))
                            {
                                if (await OriginalStopArrivedAsync())
                                    return;
                                throw new InvalidOperationException(
                                    "Native batch contains a Canceled VM with unproven ownership. Retain the original batch lease for recovery.");
                            }
                        }
                        var failedIds = finalStatuses
                            .Where(x => x.Status?.EndsWith("Failed",
                                StringComparison.OrdinalIgnoreCase) == true)
                            .Select(x => x.Id).Where(id => !settledNativeFailures.Contains(id)).ToArray();
                        if (failedIds.Length != 0 &&
                            (await BareProx.Services.Migration.Recovery
                                .MigrationRecoveryEvidence.QueueIdsRequiringRetention(finalDb)
                                .AnyAsync(id => failedIds.Contains(id), CancellationToken.None) ||
                             await finalDb.Set<MigrationQueueLog>().AsNoTracking()
                                .AnyAsync(log => failedIds.Contains(log.ItemId) &&
                                    (log.Step == BareProx.Services.Migration
                                        .MigrationDistributedStopWatcher.NativeAttemptRequestStep ||
                                     log.Step == "OperatorPendingCancel"),
                                    CancellationToken.None)))
                        {
                            if (await OriginalStopArrivedAsync())
                                return;
                            throw new InvalidOperationException(
                                "Native batch contains a Failed VM with irreversible or inconsistent cancellation/stop evidence. Retain the original batch lease.");
                        }

                        if (legacyToRunAfterNative.Length == 0 ||
                            MigrationQueuePlayback.ReadState().Active ||
                            idsToRun.Length == 0)
                        {
                            // The original dispatcher has awaited EVERY worker and
                            // audited each frozen VM. A failed worker's independently
                            // fenced attempt/OS/cutover claims must NOT monopolize
                            // the singleton batch lease after its local exit.
                            // The release routine repeats owner, terminal-status,
                            // stop and exact failed-exit proofs in one SQLite transaction.
                            var normalRelease = await finalLease.ReleaseSettledNativeBatchAsync(
                                inheritedBatch.Token, inheritedBatch.Owner,
                                idsToRun, CancellationToken.None);
                            if (!normalRelease)
                            {
                                // A concurrent Stop may be committed after
                                // our first read but before the atomic normal
                                // release. Never report this expected race as
                                // a corrupted owner or skip post-exit cleanup.
                                var stoppedDuringAudit = await OriginalStopArrivedAsync();
                                if (!stoppedDuringAudit)
                                    throw new InvalidOperationException(
                                        "Native batch owner or settled-failure proofs changed; the global lease stays held.");
                                logger.LogInformation(
                                    "Native batch Stop arrived during normal terminal audit. Exact owner remains for the stop-specific exit finalizer.");
                                return; // finally records the original dispatcher exit and reconciles Stop.
                            }
                            if (normalRelease && settledNativeFailures.Count != 0)
                                logger.LogWarning(
                                    "Native batch completed with {FailedCount} exited failed VM(s). " +
                                    "Their source/VMID recovery claims remain; unrelated native queues may start.",
                                    settledNativeFailures.Count);
                        }
                        else
                        {
                            // Never transfer a stopped native owner into an
                            // independent legacy worker. The original batch
                            // Stop finalizer must audit the same identity.
                            if (await OriginalStopArrivedAsync())
                                return;
                            // No SQLite delete/insert boundary between
                            // native completion and existing legacy opt-outs.
                            // The first legacy stage can only claim untouched
                            // pending items under this same durable owner.
                            var legacyOwner = "auto-" + Environment.MachineName + "-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
                            if (!await finalLease.TransferOwnedAsync(
                                    inheritedBatch.Token, "NativeBatch", inheritedBatch.Owner,
                                    "LegacyWindows", legacyOwner, CancellationToken.None,
                                    settledNativeFailureIds: settledNativeFailures.ToArray()))
                                throw new InvalidOperationException(
                                    "Native-to-legacy owner transfer was not verified. Manual recovery required.");
                            var originalLegacyLease =
                                new BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService.Lease(
                                    inheritedBatch.Token, "LegacyWindows",
                                    legacyOwner, inheritedBatch.AcquiredUtc);
                            // A fresh controller instance is used only to
                            // invoke the original internal legacy pipeline;
                            // this is NOT a second HTTP endpoint or scheduler.
                            var nextStage = new MigrationAutomationQueueStageController();
                            var legacyResult = await nextStage.StartLegacyBatchAsync(
                                finalDb, finalLease,
                                finalScope.ServiceProvider.GetRequiredService<IMigrationQueueRunner>(),
                                scopeFactory, lifetime, logger, stoppingNative,
                                originalLegacyLease, legacyToRunAfterNative);
                            if (legacyResult is not ObjectResult { StatusCode: 202 })
                                throw new InvalidOperationException(
                                    "Native-to-legacy handoff did not start the original Windows pipeline; global lease retained.");
                        }
                    }
                    } // End non-stopped native completion branch.
                }
                catch (Exception error)
                {
                    if (error is OperationCanceledException && stoppingNative.IsCancellationRequested)
                        logger.LogInformation(
                            "Native dispatcher received cooperative cancellation. Original workers are draining; Stop receipt and verified lock retirement are handled in the finalizer.");
                    else
                        logger.LogError(error,
                            "Native automated dispatch stopped; no subsequent queued VMs will start.");
                    // The worker has returned, so its local execution has exited.
                    // A terminal Failed status must not strand the queue mutex.
                    // This does not remove recovery logs or external snapshots.
                    if (failedNativeId.HasValue && !stoppingNative.IsCancellationRequested)
                    {
                        try
                        {
                            using var failedScope = scopeFactory.CreateScope();
                            var failedDb = failedScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                            var failedRow = await failedDb.Set<MigrationQueueItem>().AsNoTracking()
                                .Where(x => x.Id == failedNativeId.Value)
                                .Select(x => x.Status)
                                .SingleOrDefaultAsync(CancellationToken.None);
                            if (failedRow is not null &&
                                failedRow.EndsWith("Failed", StringComparison.OrdinalIgnoreCase))
                            {
                                var leaseService = failedScope.ServiceProvider.GetRequiredService<
                                    BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService>();
                                if (!await leaseService.ReleaseFailedNativeDispatchAsync(
                                    inheritedBatch.Token, inheritedBatch.Owner, CancellationToken.None))
                                    logger.LogWarning("Failed native queue {QueueId} ended, but exact lease release was rejected.",
                                        failedNativeId.Value);
                            }
                        }
                        catch (Exception releaseError)
                        {
                            logger.LogError(releaseError,
                                "Cannot release native batch lease after terminal failure for queue {QueueId}.",
                                failedNativeId.Value);
                        }
                    }
                }
                finally
                {
                    try
                    {
                        await BareProx.Services.Migration.MigrationDistributedStopWatcher
                            .RecordDispatcherExitAsync(scopeFactory, inheritedBatch.Token,
                                "OperatorDistributedNativeWorkerExited");
                    }
                    catch (Exception receiptError)
                    {
                        logger.LogWarning(receiptError, "Native dispatcher exit receipt unavailable; do not assume cancellation completed.");
                    }
                    nativeStopScope.Dispose();
                    Interlocked.Exchange(ref _nativeDispatchScheduled, 0);
                    // Release STOPPED batch lock only after all original
                    // child tasks exited and the exact dispatcher exit journal
                    // was recorded. Do not clear per-VM recovery claims.
                    try
                    {
                        await MigrationQueueControlGate.Sync.WaitAsync(CancellationToken.None);
                        try
                        {
                            using var stoppedScope = scopeFactory.CreateScope();
                            var stoppedLease = stoppedScope.ServiceProvider.GetRequiredService<
                                BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService>();
                            if (await stoppedLease.ReleaseStoppedNativeBatchAfterExitAsync(
                                    inheritedBatch.Token, inheritedBatch.Owner,
                                    CancellationToken.None))
                            {
                                var localStopReset = MigrationAutomationQueueStageController
                                    .ResetOperatorStopAfterQueueRecovery(manualRunner);
                                logger.LogInformation(
                                    "Migration Stop complete: all original batch workers exited, global queue lock released. Per-VM recovery claims are retained. Local Stop barrier reset: {Reset}.",
                                    localStopReset);
                            }
                            else if (stoppingNative.IsCancellationRequested ||
                                await stoppedScope.ServiceProvider
                                    .GetRequiredService<MigrationStoreDbContext>().Db
                                    .Set<MigrationQueueLog>().AsNoTracking().AnyAsync(log =>
                                        log.Step == BareProx.Services.Migration
                                            .MigrationDistributedStopWatcher.RequestStep &&
                                        log.DataJson == BareProx.Services.Migration
                                            .MigrationDistributedStopWatcher.LeaseTag(inheritedBatch.Token),
                                        CancellationToken.None))
                            {
                                logger.LogWarning(
                                    "The original Stop was observed, but exact post-exit queue-lock retirement was not verified. Inspect the per-VM ownership and stopped external operations; no lock was force-cleared.");
                            }
                        }
                        finally { MigrationQueueControlGate.Sync.Release(); }
                    }
                    catch (Exception stopError)
                    {
                        logger.LogWarning(stopError,
                            "Stopped batch exit recorded but original queue lock cannot yet be released. No source/target recovery claims were deleted.");
                    }
                }
            }, CancellationToken.None);
            if (manualCloneSelectionId.HasValue)
                return Ok(new { ok = true, route = "NativeManualClone",
                    message = "Scheduled manual QCOW2/RAW migration through shared ONTAP snapshot waves." });
            return Ok(new { ok = true, route = parallelNativeEnabled ? "NativeParallel" : "NativeExclusive",
                count = idsToRun.Length, deferredLegacyCount = legacyToRunAfterNative.Length,
                configuredMigrationLimit = concurrency.ConfiguredMigrationLimit,
                requestedMigrationWorkers = concurrency.RequestedMigrationWorkers,
                readinessWorkers = concurrency.ReadinessWorkers,
                migrationWorkers = concurrency.ActiveNativeMigrationWorkers,
                diskWorkersPerVm = concurrency.DiskWorkersPerVm,
                nativeVmStartIntervalSeconds = (int)BareProx.Services.Migration.Planning.Scheduling.NativeMigrationStartPacer.StartInterval.TotalSeconds,
                waveSize = concurrency.ActiveNativeMigrationWorkers,
                message = $"Accepted {idsToRun.Length} native VM(s) in waves of up to {concurrency.ActiveNativeMigrationWorkers}. Each wave finishes preparation before cutover; all cutover/conversion and verification tasks must finish before the next wave prepares. Starts are at least {BareProx.Services.Migration.Planning.Scheduling.NativeMigrationStartPacer.StartInterval.TotalSeconds:0} seconds apart. Each VM retains independent source, storage and recovery ownership. {legacyToRunAfterNative.Length} legacy VM(s) wait for native completion." });
        }

        return await StartLegacyBatchAsync(
            db, databaseLease, manualRunner, scopeFactory, lifetime, logger, ct);
    }

    /// <summary>
    /// The original legacy Windows queue pipeline, now reusable only by
    /// the same StagePending dispatcher after an exact NativeBatch to
    /// LegacyWindows SQL ownership handoff. No new route is exposed.
    /// </summary>
    private async Task<IActionResult> StartLegacyBatchAsync(
        DbContext db,
        BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService databaseLease,
        IMigrationQueueRunner manualRunner,
        IServiceScopeFactory scopeFactory,
        IHostApplicationLifetime lifetime,
        ILogger<MigrationAutomationQueueStageController> logger,
        CancellationToken ct,
        BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService.Lease?
            inheritedLease = null, int[]? onlyIds = null)
    {
        if (_operatorStop.IsCancellationRequested)
            return Conflict(new { ok = false,
                error = "Operator cancellation is pending. Restart BareProx and inspect recovery evidence before another migration." });
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            return Conflict(new { ok = false, error = "Automated migration is already running." });

        Guid? databaseLeaseToken = null;
        try
        {
            // This is the ONLY automated dispatcher. Its route-intent
            // planner and final atomic legacy claim share the same gate.
            // Native-selected jobs must never enter the Windows importer.
            var dispatcher = new
                BareProx.Services.Migration.OntapNative.NativeQcow2SingleDispatcherAdmissionService(db);
            BareProx.Services.Migration.OntapNative.NativeQcow2SingleDispatcherAdmissionService.Result admitted;
            int parallelStaging = 1;
            int admittedSelectionId = 0;
            int? admittedPinnedSelectionId = null;
            // Clear Queue already takes this gate. The entire admitted batch
            // becomes visible as AutomationStaging before the gate is released
            // and before the original workers are scheduled.
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                // Native reservation holds the same in-process gate for
                // its entire start operation. Legacy must not admit work
                // once an exclusive native owner was acquired.
                if (MigrationQueueControlGate.NativeRunning ||
                    (IsNativeDispatchScheduled && inheritedLease is null) ||
                    manualRunner.IsRunning)
                {
                    Interlocked.Exchange(ref _running, 0);
                    return Conflict(new { ok = false,
                        error = "A native or manual migration already owns automated execution." });
                }
                var playback = MigrationQueuePlayback.ReadState();
                var plan = await dispatcher.PlanPendingBatchAsync(ct,
                    onlyIds ?? (playback.Active ? playback.AcceptedIds : null));
                if (!plan.HasWork)
                {
                    if (inheritedLease is not null)
                        throw new InvalidOperationException(
                            "Native-to-legacy transfer has no remaining legacy job; reconciliation required.");
                    Interlocked.Exchange(ref _running, 0);
                    return Ok(new { ok = true, count = 0,
                        message = "No automated VMs awaiting preparation." });
                }
                if (plan.HasNativeCandidates || plan.Selection is null)
                    throw new InvalidOperationException(
                        "Native or unresolved migration routing cannot be started by the Windows legacy executor.");
                // Concurrency settings belong to the same original saved
                // migration target. ClaimLegacyBatchAsync revalidates the
                // identities and route in its own serializable transaction.
                var selection = plan.Selection;
                admittedSelectionId = selection.Id;
                admittedPinnedSelectionId = await db.Set<MigrationQueueItem>().AsNoTracking()
                    .Where(x => x.Id == plan.LegacyQueueIds[0])
                    .Select(x => x.MigrationSelectionIdAtQueue).SingleAsync(ct);
                var concurrencySettings = await db.Set<MigrationSelection>().AsNoTracking()
                    .Where(x => x.ClusterId == selection.ClusterId)
                    .OrderBy(x => x.Id).FirstAsync(ct);
                parallelStaging = Math.Clamp(concurrencySettings.MaxParallelMigrations, 1, 50);
                // Acquire durable ownership BEFORE changing any queue row.
                // Other BareProx instances share the same singleton SQL PK.
                if (inheritedLease is null)
                {
                    var claim = await databaseLease.AcquireAsync(
                        "LegacyWindows", "auto-" + Environment.MachineName + "-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"), ct);
                    databaseLeaseToken = claim.Token;
                }
                else
                {
                    var exact = await databaseLease.ReadAsync(ct);
                    if (inheritedLease.Token == Guid.Empty ||
                        inheritedLease.Mode != "LegacyWindows" ||
                        exact is null || exact.Token != inheritedLease.Token ||
                        exact.Mode != "LegacyWindows" || exact.Owner != inheritedLease.Owner)
                        throw new InvalidOperationException(
                            "Original native-to-legacy lease was changed; legacy queue cannot start.");
                    databaseLeaseToken = inheritedLease.Token;
                }
                admitted = await dispatcher.ClaimLegacyBatchAsync(selection, ct, plan.LegacyQueueIds, databaseLeaseToken.Value);
            }
            catch (InvalidOperationException ex)
            {
                // No worker has launched, so failed admission may release
                // its exact DB claim. Unknown persistence failures still
                // require operator reconciliation rather than guessing.
                if (databaseLeaseToken.HasValue && inheritedLease is null)
                {
                    try
                    {
                        if (!await databaseLease.ReleaseOwnedAsync(
                                databaseLeaseToken.Value, CancellationToken.None))
                            logger.LogError("Cannot release durable migration lease after rejected automated admission.");
                    }
                    catch (Exception releaseError)
                    {
                        logger.LogError(releaseError,
                            "Failed to release database lease after automated admission error.");
                    }
                }
                Interlocked.Exchange(ref _running, 0);
                return Conflict(new { ok = false, error = ex.Message });
            }
            finally
            {
                MigrationQueueControlGate.Sync.Release();
            }
            var ids = admitted.QueueIds;
            if (ids.Length == 0)
            {
                if (inheritedLease is not null)
                    throw new InvalidOperationException(
                        "No opted-out legacy rows remained after the native batch; exact lease retained for manual review.");
                if (databaseLeaseToken.HasValue &&
                    !await databaseLease.ReleaseOwnedAsync(
                        databaseLeaseToken.Value, CancellationToken.None))
                    throw new InvalidOperationException(
                        "Empty automated queue cannot release its owned database lease.");
                Interlocked.Exchange(ref _running, 0);
                return Ok(new { ok = true, count = 0,
                    message = "No automated VMs awaiting preparation." });
            }
            if (!databaseLeaseToken.HasValue)
                throw new InvalidOperationException("Automated worker lacks its global lease token.");
            var activeLeaseToken = databaseLeaseToken.Value;
            var legacyStopScope = BeginOperatorStopScope(lifetime.ApplicationStopping);
            var stopping = legacyStopScope.Token;

            _ = Task.Run(async () =>
            {
                bool allJobsVerifiedDone = false;
                try
                {
                    // A worker takes the safety snapshot FOR ITS OWN VM before
                    // uploading any GuestPrep payload. No shared/batch snapshot.
                    var stageQueue = new ConcurrentQueue<int>(ids);
                    // MaxParallelMigrations covers each VM's ENTIRE lifetime,
                    // from first staging operation through cutover/verification.
                    // Separate stage and cutover worker counts must not add up
                    // to more simultaneously migrating VMs.
                    using var migrationSlots = new SemaphoreSlim(parallelStaging, parallelStaging);
                    var migrationSlotOwners = new ConcurrentDictionary<int, byte>();
                    // Legacy VMs keep their existing two worker pools, but
                    // stage admission is divided into COMPLETE waves. A
                    // failed staged VM completes its wave slot just like a
                    // converted/verified VM, without blocking other members.
                    // No new wave may prepare while an earlier wave still
                    // has any in-flight shutdown, conversion or verification.
                    var waveSync = new object();
                    var waveById = new Dictionary<int, int>();
                    var waveMembers = new List<int>();
                    var waveStaged = new List<int>();
                    var wavePrepared = new List<TaskCompletionSource<bool>>();
                    var waveFinished = new List<int>();
                    var waveReleased = new List<TaskCompletionSource<bool>>();
                    void RegisterWaveMembers(IReadOnlyList<int> queueIds)
                    {
                        lock (waveSync)
                        {
                            for (var offset = 0; offset < queueIds.Count; offset += parallelStaging)
                            {
                                var count = Math.Min(parallelStaging, queueIds.Count - offset);
                                var waveIndex = waveMembers.Count;
                                waveMembers.Add(count);
                                waveStaged.Add(0);
                                wavePrepared.Add(new TaskCompletionSource<bool>(
                                    TaskCreationOptions.RunContinuationsAsynchronously));
                                waveFinished.Add(0);
                                waveReleased.Add(new TaskCompletionSource<bool>(
                                    TaskCreationOptions.RunContinuationsAsynchronously));
                                for (var i = 0; i < count; i++)
                                {
                                    if (!waveById.TryAdd(queueIds[offset + i], waveIndex))
                                        throw new InvalidOperationException("Duplicate legacy migration wave member.");
                                }
                            }
                        }
                    }
                    Task WaitForWaveAsync(int queueId, CancellationToken token)
                    {
                        lock (waveSync)
                        {
                            if (!waveById.TryGetValue(queueId, out var index))
                                throw new InvalidOperationException("Legacy migration wave membership changed.");
                            return index == 0 ? Task.CompletedTask :
                                waveReleased[index - 1].Task.WaitAsync(token);
                        }
                    }
                    void MarkWaveStageDone(int queueId)
                    {
                        lock (waveSync)
                        {
                            if (!waveById.TryGetValue(queueId, out var index))
                                throw new InvalidOperationException("Unrecognized staged migration wave member.");
                            waveStaged[index]++;
                            if (waveStaged[index] == waveMembers[index])
                                wavePrepared[index].TrySetResult(true);
                        }
                    }
                    Task WaitForWavePreparedAsync(int queueId, CancellationToken token)
                    {
                        lock (waveSync)
                        {
                            if (!waveById.TryGetValue(queueId, out var index))
                                throw new InvalidOperationException("Legacy preparation wave identity changed.");
                            return wavePrepared[index].Task.WaitAsync(token);
                        }
                    }
                    void ReleaseMigrationSlot(int queueId)
                    {
                        if (!migrationSlotOwners.TryRemove(queueId, out _)) return;
                        migrationSlots.Release();
                        lock (waveSync)
                        {
                            if (!waveById.TryGetValue(queueId, out var index))
                                throw new InvalidOperationException("Released legacy VM has no wave owner.");
                            waveFinished[index]++;
                            if (waveFinished[index] == waveMembers[index])
                                waveReleased[index].TrySetResult(true);
                        }
                    }
                    RegisterWaveMembers(ids);
                    // Each VM enters the existing cutover channel after staging;
                    // wave admission keeps later-wave stages behind the prior
                    // wave's complete cutover/conversion/verification drain.
                    var readyForCutover = Channel.CreateUnbounded<int>(new UnboundedChannelOptions
                    {
                        SingleReader = false,
                        SingleWriter = false
                    });
                    async Task StageWorkerAsync()
                    {
                        while (!stopping.IsCancellationRequested && stageQueue.TryDequeue(out var id))
                        {
                            // Before reserving a staging slot, wait for the
                            // PRIOR wave's entire conversion/verification drain.
                            await WaitForWaveAsync(id, stopping);
                            // Do not take a snapshot, upload GuestPrep or mark a
                            // migration started until a full-lifetime slot is free.
                            await migrationSlots.WaitAsync(stopping);
                            if (!migrationSlotOwners.TryAdd(id, 0))
                            {
                                migrationSlots.Release();
                                throw new InvalidOperationException("Duplicate legacy VM migration slot owner.");
                            }
                            var handedToCutover = false;
                            var stageReported = false;
                            try
                            {
                                using var playbackWorker = MigrationQueuePlayback.EnterWorker(id);
                                await MigrationQueuePlayback.WaitIfPausedAsync(stopping);
                                using var scope = scopeFactory.CreateScope();
                                var context = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                                try
                                {
                                    var item = await context.Set<MigrationQueueItem>()
                                        .FirstOrDefaultAsync(x => x.Id == id, stopping);
                                    if (item == null || (item.Status != "AutomationStaging" && item.Status != "AutomationStaged"))
                                        continue;

                                    // Never start staging/safety snapshots for a
                                    // VM which is now off or whose VMware Tools
                                    // are unavailable. The check is per-VM and
                                    // fresh, including Play-accepted additions.
                                    var vmwareSessions = scope.ServiceProvider.GetRequiredService<
                                        BareProx.Services.Migration.OntapNative.NativeQcow2AuthenticatedVcenterSessionFactory>();
                                    await using (var vmware = await vmwareSessions.OpenAsync(stopping))
                                    {
                                        var sourceVmId = await vmware.RequireExactPoweredOnVmAsync(item, stopping);
                                        await vmware.RequireRunningToolsAsync(sourceVmId, stopping);
                                    }
                                    context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                                    {
                                        ItemId = id, Utc = DateTime.UtcNow,
                                        Step = "AutomaticPowerPreflight", Level = "Info",
                                        Message = "Live VMware POWERED_ON and VMware Tools RUNNING verified before migration."
                                    });
                                    await context.SaveChangesAsync(stopping);

                                    context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                                    {
                                        ItemId = id, Utc = DateTime.UtcNow, Step = "Timing", Level = "Info",
                                        Message = "Execution started: staging"
                                    });
                                    await context.SaveChangesAsync(stopping);

                                    // The first guest login and actual release must be verified before
                                    // the initial snapshot and upload. Already staged jobs keep the
                                    // original safety snapshot path and do not replay guest preparation.
                                    async Task PreserveSafetySnapshotAsync(CancellationToken snapshotToken)
                                    {
                                        if (item.VmId is null or < 100)
                                            throw new InvalidOperationException("Destination Proxmox VMID is missing or invalid; snapshot and migration blocked.");
                                        // Source/destination settings can change after batch
                                        // admission. Re-resolve this VM's exact pinned
                                        // Proxmox/ONTAP target immediately before the
                                        // first potentially source-visible snapshot.
                                        // Historical fully unpinned queues retain the
                                        // existing resolver compatibility behavior.
                                        var pinnedTarget = await MigrationQueuedTargetResolver
                                            .ReadAsync(context, item, snapshotToken);
                                        var snapper = scope.ServiceProvider.GetRequiredService<IStorageSnapshotCoordinator>();
                                        if (pinnedTarget.SelectedNetappVolumeId.HasValue)
                                            await snapper.EnsureSnapshotsByVolumeIdsAsync(
                                                new[] { pinnedTarget.SelectedNetappVolumeId.Value },
                                                snapshotToken, item.VmId.Value);
                                        else if (!string.IsNullOrWhiteSpace(pinnedTarget.StorageIdentifier))
                                            await snapper.EnsureSnapshotsAsync(
                                                new[] { pinnedTarget.StorageIdentifier },
                                                snapshotToken, item.VmId.Value);
                                        else
                                            throw new InvalidOperationException(
                                                "The queued VM has no verified ONTAP volume for its safety snapshot.");

                                        context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                                        {
                                            ItemId = id, Utc = DateTime.UtcNow, Step = "Snapshot", Level = "Info",
                                            Message = $"Initial VMID {item.VmId} NetApp safety snapshot created before staging/cutover."
                                        });
                                        await context.SaveChangesAsync(snapshotToken);
                                    }

                                    if (item.Status == "AutomationStaging")
                                    {
                                        var stage = ActivatorUtilities.CreateInstance<AutomatedGuestStageService>(scope.ServiceProvider);
                                        var result = await stage.StageAsync(id, stopping, PreserveSafetySnapshotAsync);
                                        item.Status = "AutomationStaged";
                                        context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                                        {
                                            ItemId = id, Utc = DateTime.UtcNow, Step = "Stage", Level = "Info",
                                            Message = $"Uploaded {result.FileCount} files ({result.UploadedBytes} bytes)."
                                        });
                                        await context.SaveChangesAsync(stopping);
                                    }
                                    else
                                    {
                                        await PreserveSafetySnapshotAsync(stopping);
                                    }
                                    context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                                    {
                                        ItemId = id, Utc = DateTime.UtcNow, Step = "Timing", Level = "Info",
                                        Message = "Execution finished: staging"
                                    });
                                    await context.SaveChangesAsync(stopping);
                                    // The entire wave must finish GuestPrep or fail
                                    // before ANY surviving VM starts cutover.
                                    // Report stage completion before waiting on the
                                    // barrier to avoid a circular stage dependency.
                                    MarkWaveStageDone(id);
                                    stageReported = true;
                                    await WaitForWavePreparedAsync(id, stopping);
                                    // Publish only after AutomationStaged is committed.
                                    await readyForCutover.Writer.WriteAsync(id, stopping);
                                    handedToCutover = true;
                                }
                                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
                                catch (Exception ex)
                                {
                                    await RecordFailureAsync(context, id, ex, logger, stopping);
                                    context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                                    {
                                        ItemId = id, Utc = DateTime.UtcNow, Step = "Timing", Level = "Info",
                                        Message = "Execution finished: staging"
                                    });
                                    await context.SaveChangesAsync(stopping);
                                }
                            }
                            finally
                            {
                                // Failed/skipped staging counts toward the wave's
                                // preparation barrier, but does not enter cutover.
                                if (!stageReported) MarkWaveStageDone(id);
                                if (!handedToCutover) ReleaseMigrationSlot(id);
                            }
                        }
                    }
                    async Task CutoverWorkerAsync()
                    {
                        await foreach (var id in readyForCutover.Reader.ReadAllAsync(stopping))
                        {
                            try
                            {
                                using var playbackWorker = MigrationQueuePlayback.EnterWorker(id);
                                await MigrationQueuePlayback.WaitIfPausedAsync(stopping);
                                using var scope = scopeFactory.CreateScope();
                                var context = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                                try
                                {
                                    var item = await context.Set<MigrationQueueItem>().AsNoTracking()
                                        .FirstOrDefaultAsync(x => x.Id == id, stopping);
                                    if (item?.Status != "AutomationStaged") continue;
                                    context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                                    {
                                        ItemId = id, Utc = DateTime.UtcNow, Step = "Timing", Level = "Info",
                                        Message = "Execution started: cutover"
                                    });
                                    await context.SaveChangesAsync(stopping);
                                    var execution = ActivatorUtilities.CreateInstance<AutomatedMigrationExecutionService>(scope.ServiceProvider);
                                    await execution.ExecuteAsync(id, stopping);
                                    // A returned executor is not by itself proof of success.
                                    // Only a persisted Done state may produce a Done log.
                                    var finalStatus = await context.Set<MigrationQueueItem>().AsNoTracking()
                                        .Where(x => x.Id == id).Select(x => x.Status)
                                        .SingleOrDefaultAsync(stopping);
                                    context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                                    {
                                        ItemId = id, Utc = DateTime.UtcNow,
                                        Step = finalStatus == "Done" ? "Done" : "Timing",
                                        Level = "Info",
                                        Message = finalStatus == "Done"
                                            ? "Migration completed successfully; cutover and guest verification finished."
                                            : "Execution finished: cutover (final queue state: " +
                                              (finalStatus ?? "unknown") + ")."
                                    });
                                    await context.SaveChangesAsync(stopping);
                                }
                                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
                                catch (Exception ex)
                                {
                                    await RecordFailureAsync(context, id, ex, logger, stopping);
                                    context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                                    {
                                        ItemId = id, Utc = DateTime.UtcNow, Step = "Timing", Level = "Info",
                                        Message = "Execution finished: cutover"
                                    });
                                    await context.SaveChangesAsync(stopping);
                                }
                            }
                            finally
                            {
                                // A VM's migration slot is released only after
                                // its cutover/verification task exits. In-flight
                                // cutovers and newly staging VMs share one cap.
                                ReleaseMigrationSlot(id);
                            }
                        }
                    }
                    // Start both worker pools together. A cutover worker is
                    // immediately awakened when any stage worker completes a VM.
                    // Finishing the producer closes the channel; consumers drain it
                    // and exit. Staging failures never enter the cutover channel.
                    var cutoverTasks = Enumerable.Range(0, parallelStaging)
                        .Select(_ => CutoverWorkerAsync()).ToArray();
                    try
                    {
                        while (true)
                        {
                            await Task.WhenAll(Enumerable.Range(0, Math.Min(parallelStaging, ids.Length))
                                .Select(_ => StageWorkerAsync()));
                            if (!MigrationQueuePlayback.ReadState().Active) break;
                            await MigrationQueuePlayback.WaitIfPausedAsync(stopping);
                            using var extraScope = scopeFactory.CreateScope();
                            var extraDb = extraScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                            var accepted = MigrationQueuePlayback.ReadState().AcceptedIds.Except(ids).ToArray();
                            var additionalIds = await extraDb.Set<MigrationQueueItem>().AsNoTracking()
                                .Where(x => accepted.Contains(x.Id) &&
                                    (x.Status == "AutomationPending" || x.Status == "AutomationStaged") &&
                                    x.MigrationSelectionIdAtQueue == admittedPinnedSelectionId &&
                                    !x.NativeQcow2SelectedAtQueue && x.NativeQcow2Override != true)
                                .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                                .Take(Math.Max(0, 256 - ids.Length)).Select(x => x.Id).ToArrayAsync(stopping);
                            if (additionalIds.Length > 0)
                            {
                                var extraDispatcher = new BareProx.Services.Migration.OntapNative.NativeQcow2SingleDispatcherAdmissionService(extraDb);
                                var extraPlan = await extraDispatcher.PlanPendingBatchAsync(stopping, additionalIds);
                                if (!extraPlan.HasWork) continue; // Explicitly canceled before admission.
                                var exact = await extraDb.Set<MigrationRunLease>().AsNoTracking()
                                    .SingleOrDefaultAsync(x => x.Id == 1, stopping);
                                if (extraPlan.Selection?.Id != admittedSelectionId || extraPlan.HasNativeCandidates ||
                                    exact is null || exact.Token != activeLeaseToken || exact.Mode != "LegacyWindows")
                                    throw new InvalidOperationException("Additional legacy VMs do not match the original live queue owner/settings.");
                                var claimed = await extraDispatcher.ClaimLegacyBatchAsync(extraPlan.Selection!, stopping, extraPlan.LegacyQueueIds, activeLeaseToken);
                                RegisterWaveMembers(claimed.QueueIds);
                                ids = ids.Concat(claimed.QueueIds).Distinct().ToArray();
                                foreach (var id in claimed.QueueIds) stageQueue.Enqueue(id);
                                if (claimed.QueueIds.Length > 0) continue;
                            }
                            // Keep the producer open while cutovers run, so Play
                            // can add legacy work without waiting for their batch.
                            var outstanding = await extraDb.Set<MigrationQueueItem>().AsNoTracking()
                                .AnyAsync(x => ids.Contains(x.Id) && x.Status != "Done" && x.Status != "AutomationShutdownPaused" &&
                                    !x.Status.EndsWith("Failed") && x.Status != "Canceled" &&
                                    x.Status != "AutomationCanceled", stopping);
                            if (!outstanding) break;
                            await Task.Delay(250, stopping);
                        }
                    }
                    finally
                    {
                        readyForCutover.Writer.TryComplete();
                        // Even rejected additions/cancellation must drain all
                        // already accepted cutovers before retiring this owner.
                        await Task.WhenAll(cutoverTasks);
                    }

                    // A returned Task is not sufficient: all frozen items
                    // must still exist and have durable successful status.
                    // Retain the global lease on any failure or ambiguity.
                    using (var auditScope = scopeFactory.CreateScope())
                    {
                        var audit = auditScope.ServiceProvider
                            .GetRequiredService<MigrationStoreDbContext>().Db;
                        var results = await audit.Set<MigrationQueueItem>().AsNoTracking()
                            .Where(x => ids.Contains(x.Id))
                            .Select(x => new { x.Id, x.Status })
                            .ToListAsync(CancellationToken.None);
                        allJobsVerifiedDone = results.Count == ids.Length &&
                            results.All(x => x.Status == "Done");
                        // A failed GuestPrep/stage on ONE VM must not strand
                        // other, explicitly shutdown-paused VMs in this same
                        // fully awaited batch. Preserve the exact lease owner
                        // when every item has reached a terminal status OR is
                        // explicitly paused. Never authorize continuation if
                        // any sibling still has outstanding execution.
                        bool settledOrPaused = results.Count == ids.Length &&
                            results.All(x =>
                            {
                                var status = (x.Status ?? "").Trim();
                                return status == "AutomationShutdownPaused" ||
                                    status is "Done" or "Completed" or "Failed" or
                                        "Canceled" or "Cancelled" or
                                        "AutomationCanceled" or "AutomationCancelled" ||
                                    status.EndsWith("Failed", StringComparison.Ordinal);
                            });
                        if (!allJobsVerifiedDone && settledOrPaused &&
                            !stopping.IsCancellationRequested &&
                            results.Any(x => x.Status == "AutomationShutdownPaused"))
                        {
                            _pausedLeaseToken = activeLeaseToken;
                            _pausedBatchItems = results
                                .Where(x => x.Status == "AutomationShutdownPaused")
                                .Select(x => x.Id).ToArray();
                        }
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    logger.LogWarning("Automated migration stopped during application shutdown; inspect unfinished VMs before retrying.");
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Automated migration worker orchestration failed.");
                    try
                    {
                        using var scope = scopeFactory.CreateScope();
                        var context = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                        foreach (var id in ids)
                        {
                            var item = await context.Set<MigrationQueueItem>().FindAsync(new object[] { id }, CancellationToken.None);
                            if (item?.Status is "AutomationStaging" or "AutomationStaged")
                            {
                                item.Status = "AutomationStageFailed";
                                context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                                {
                                    ItemId = id, Utc = DateTime.UtcNow, Step = "Snapshot", Level = "Error",
                                    Message = "Automated migration stopped before cutover: " + ex.GetType().Name
                                });
                            }
                        }
                        await context.SaveChangesAsync(CancellationToken.None);
                    }
                    catch (Exception persistEx)
                    {
                        logger.LogError(persistEx, "Failed to record automated orchestration error.");
                    }
                }
                finally
                {
                    // All child tasks have unwound by this finally block. A failed
                    // batch may release its exact lease when NO waiting/running
                    // queue item remains; keep it if more work still owns this run.
                    bool safelyTerminal = allJobsVerifiedDone;
                    if (!safelyTerminal && !stopping.IsCancellationRequested)
                    {
                        using var stateScope = scopeFactory.CreateScope();
                        var stateDb = stateScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                        var states = await stateDb.Set<MigrationQueueItem>().AsNoTracking()
                            .Where(x => x.Status != "Archived")
                            .Select(x => x.Status).ToListAsync(CancellationToken.None);
                        safelyTerminal = states.All(status =>
                        {
                            var value = (status ?? "").Trim().ToLowerInvariant();
                            return value is "done" or "completed" or "failed" or "canceled"
                                or "cancelled" or "automationcanceled" or "automationcancelled"
                                || value.EndsWith("failed", StringComparison.Ordinal);
                        });
                    }
                    if (safelyTerminal)
                    {
                        try
                        {
                            using var finalScope = scopeFactory.CreateScope();
                            var finalLease = finalScope.ServiceProvider
                                .GetRequiredService<
                                    BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService>();
                            var released = inheritedLease is not null
                                ? await finalLease.ReleaseSettledNativeBatchAsync(
                                    activeLeaseToken, inheritedLease.Owner,
                                    ids, CancellationToken.None,
                                    expectedMode: "LegacyWindows")
                                : await finalLease.ReleaseOwnedAsync(
                                    activeLeaseToken, CancellationToken.None);
                            if (!released)
                                logger.LogError(
                                    "Automated migration database ownership or failed-native exit proof changed; manual review required.");
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex,
                                "Cannot release verified automated run lease.");
                        }
                    }
                    else
                        logger.LogWarning(
                            "Automated migration database lease retained because a staged/cutover item is failed or incomplete. Manual recovery required.");
                    try
                    {
                        await BareProx.Services.Migration.MigrationDistributedStopWatcher
                            .RecordDispatcherExitAsync(scopeFactory, activeLeaseToken,
                                "OperatorDistributedAutomatedWorkerExited");
                    }
                    catch (Exception receiptError)
                    {
                        logger.LogWarning(receiptError, "Automated dispatcher exit receipt unavailable; recovery stays unverified.");
                    }
                    legacyStopScope.Dispose();
                    Interlocked.Exchange(ref _running, 0);
                }
            }, CancellationToken.None);

            return Accepted(new
            {
                ok = true, count = ids.Length, parallelStaging,
                message = "Automated migration waves started. Every VM in a wave prepares before cutover, and the next wave waits for completed cutover/conversion/verification."
            });
        }
        catch
        {
            Interlocked.Exchange(ref _running, 0);
            throw;
        }
    }

    /// <summary>
    /// Continue an automatic migration that timed out waiting for VMware shutdown.
    /// This never repeats GuestPrep or requests shutdown a second time.
    /// Only one automated runner/continuation is active in this process at once.
    /// </summary>
    [HttpPost("{id:int}/Continue")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ContinuePaused(
        int id,
        [FromServices] MigrationStoreDbContext store,
        [FromServices] BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService databaseLease,
        [FromServices] IMigrationQueueRunner manualRunner,
        [FromServices] IServiceScopeFactory scopeFactory,
        [FromServices] IHostApplicationLifetime lifetime,
        [FromServices] ILogger<MigrationAutomationQueueStageController> logger,
        CancellationToken ct)
    {
        var db = store.Db;
        if (_operatorStop.IsCancellationRequested)
            return Conflict(new { ok = false,
                error = "Operator cancellation is pending. Restart BareProx and inspect recovery evidence before another migration." });
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            return Conflict(new { ok = false, error = "Another automatic migration/continuation is running. Try again after it completes." });
        try
        {
            // A paused resume also owns the shared dispatch semaphore.
            // It must never bypass another native or manual runner.
            int claimed;
            Guid resumeToken = Guid.Empty;
            bool inheritedPausedOwner = false;
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                if (MigrationQueueControlGate.NativeRunning ||
                    IsNativeDispatchScheduled || manualRunner.IsRunning)
                {
                    Interlocked.Exchange(ref _running, 0);
                    return Conflict(new { ok = false,
                        error = "Manual/native migration is active; paused cutover cannot resume." });
                }
                // Read the exact persisted lease below. A retained
                // LegacyWindows lease may be reused ONLY by this same
                // still-running process with its in-memory owned token and
                // the specific paused VMID in the original batch.
                // Other processes must fail closed, not steal it.
                // A leftover global lease must not be stolen. Only the
                // same still-running BareProx process that created the
                // paused batch retains its private token/batch membership.
                var held = await databaseLease.ReadAsync(ct);
                if (held is not null)
                {
                    if (held.Mode != "LegacyWindows" ||
                        !HasOriginalPausedBatchLease(id, held.Token, held.Owner) ||
                        _pausedLeaseToken == Guid.Empty ||
                        held.Token != _pausedLeaseToken ||
                        !_pausedBatchItems.Contains(id))
                    {
                        Interlocked.Exchange(ref _running, 0);
                        return Conflict(new { ok = false,
                            error = "Existing migration lease requires manual infrastructure reconciliation; paused continuation was not authorized." });
                    }
                    resumeToken = held.Token;
                    inheritedPausedOwner = true;
                }
                else
                {
                    // A persisted Paused state with no original live batch
                    // owner is not sufficient evidence to restart cutover.
                    // In particular, after BareProx has restarted it cannot
                    // reconstruct the original worker's source/shutdown
                    // checkpoints by simply acquiring a NEW lease token.
                    // Never mint a LegacyResume owner for this orphaned
                    // attempt; preserve it for read-only recovery.
                    Interlocked.Exchange(ref _running, 0);
                    return Conflict(new { ok = false,
                        error = "The original shutdown-paused batch lease is missing. " +
                            "Automatic continuation after restart or lease loss is blocked. " +
                            "Inspect VMware shutdown, ONTAP snapshots/clones and Proxmox before manual recovery." });
                }
                claimed = await db.Set<MigrationQueueItem>()
                    .Where(x => x.Id == id && x.Status == "AutomationShutdownPaused")
                    .ExecuteUpdateAsync(x => x.SetProperty(
                        i => i.Status, "AutomationShutdownResuming"), ct);
            }
            finally
            {
                MigrationQueueControlGate.Sync.Release();
            }
            if (claimed != 1)
            {
                if (resumeToken != Guid.Empty && !inheritedPausedOwner)
                    await databaseLease.ReleaseOwnedAsync(resumeToken, CancellationToken.None);
                Interlocked.Exchange(ref _running, 0);
                return Conflict(new { ok = false, error = "This VM is no longer paused waiting for shutdown." });
            }
            _ = Task.Run(async () =>
            {
                using var scope = scopeFactory.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                using var resumeStopScope = BeginOperatorStopScope(lifetime.ApplicationStopping);
                var stopping = resumeStopScope.Token;
                bool verifiedResumeDone = false;
                try
                {
                    context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                    {
                        ItemId = id, Utc = DateTime.UtcNow, Step = "Timing", Level = "Info",
                        Message = "Execution started: cutover"
                    });
                    await context.SaveChangesAsync(stopping);
                    var service = ActivatorUtilities.CreateInstance<AutomatedMigrationExecutionService>(scope.ServiceProvider);
                    await service.ResumePausedAsync(id, stopping);
                    context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                    {
                        ItemId = id, Utc = DateTime.UtcNow, Step = "Timing", Level = "Info",
                        Message = "Execution finished: cutover"
                    });
                    await context.SaveChangesAsync(stopping);
                    var finished = await context.Set<MigrationQueueItem>().AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == id, CancellationToken.None);
                    verifiedResumeDone = finished?.Status == "Done";
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    // A restart/interruption must never trigger a blind GuestPrep retry.
                    try
                    {
                        await context.Set<MigrationQueueItem>()
                            .Where(x => x.Id == id && x.Status == "AutomationShutdownResuming")
                            .ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, "AutomationShutdownPaused"), CancellationToken.None);
                    }
                    catch (Exception ex) { logger.LogError(ex, "Could not preserve pause after shutdown for item {Id}", id); }
                }
                catch (Exception ex)
                {
                    await RecordFailureAsync(context, id, ex, logger, CancellationToken.None);
                    try
                    {
                        context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                        {
                            ItemId = id, Utc = DateTime.UtcNow, Step = "Timing", Level = "Info",
                            Message = "Execution finished: cutover"
                        });
                        await context.SaveChangesAsync(CancellationToken.None);
                    }
                    catch (Exception logEx) { logger.LogWarning(logEx, "Could not save timing for item {Id}", id); }
                }
                finally
                {
                    if (verifiedResumeDone)
                    {
                        try
                        {
                            // If this is one of several paused machines,
                            // continue holding the ORIGINAL batch lease until
                            // every paused machine has passed cutover.
                            if (inheritedPausedOwner)
                                _pausedBatchItems = _pausedBatchItems
                                    .Where(x => x != id).ToArray();
                            if (!inheritedPausedOwner || _pausedBatchItems.Length == 0)
                            {
                                using var releaseScope = scopeFactory.CreateScope();
                                var finalLease = releaseScope.ServiceProvider
                                    .GetRequiredService<
                                        BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService>();
                                if (await finalLease.ReleaseOwnedAsync(
                                        resumeToken, CancellationToken.None))
                                {
                                    if (inheritedPausedOwner)
                                    {
                                        _pausedLeaseToken = Guid.Empty;
                                        _pausedBatchItems = Array.Empty<int>();
                                    }
                                }
                                else
                                    logger.LogError("Paused run lease token mismatch after verified completion.");
                            }
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Paused cutover DB lease release failed; manual review required.");
                        }
                    }
                    else
                        logger.LogWarning(
                            "Paused cutover retains its exact database lease after interruption or incomplete verification.");
                    try
                    {
                        var exitToken = inheritedPausedOwner ? _pausedLeaseToken : resumeToken;
                        if (exitToken != Guid.Empty)
                            await BareProx.Services.Migration.MigrationDistributedStopWatcher
                                .RecordDispatcherExitAsync(scopeFactory, exitToken,
                                    "OperatorDistributedResumeWorkerExited");
                    }
                    catch (Exception receiptError)
                    {
                        logger.LogWarning(receiptError, "Paused resume exit receipt unavailable; recovery remains unverified.");
                    }
                    Interlocked.Exchange(ref _running, 0);
                }
            }, CancellationToken.None);
            return Accepted(new { ok = true, id, message = "Continue accepted. Rechecking VMware shutdown without repeating GuestPrep." });
        }
        catch
        {
            Interlocked.Exchange(ref _running, 0);
            throw;
        }
    }

    /// <summary>
    /// Cancel the remaining BareProx cutover work for a paused VM. This does NOT
    /// reverse GuestPrep or cancel a Windows shutdown already requested.
    /// </summary>
    [HttpPost("{id:int}/Cancel")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelPaused(int id,
        [FromServices] MigrationStoreDbContext store,
        [FromServices] IMigrationQueueRunner manualRunner,
        CancellationToken ct)
    {
        var db = store.Db;
        // Cancel is a strictly local persisted queue-state change: it never
        // resumes GuestPrep, powers off VMware, deletes disk/snapshot evidence
        // or releases a migration lease. Unlike Continue, Cancel must work
        // after BareProx restarts and loses its in-memory paused batch token.
        // Serialize with local admissions and require a conditional update
        // from the exact persisted AutomationShutdownPaused state. If another
        // runner already claimed resume, the update affects zero rows.
        await MigrationQueueControlGate.Sync.WaitAsync(ct);
        try
        {
            if (IsRunning || IsNativeDispatchScheduled ||
                manualRunner.IsRunning || MigrationQueueControlGate.NativeRunning)
                return Conflict(new { ok = false,
                    error = "A migration runner is active; the paused item cannot be cancelled during execution." });

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var held = await db.Set<MigrationRunLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == 1, ct);
            // A retained lease can carry a legacy batch owner, a
            // native-to-legacy handoff name, or an unverified historical
            // owner. Do not attempt to identify or steal it to cancel a
            // paused row. The lease remains in the migration database
            // unmodified, preventing new admission until reconciliation.
            // Cancelling this row asserts nothing about external activity.

            var changed = await db.Set<MigrationQueueItem>()
                .Where(x => x.Id == id && x.Status == "AutomationShutdownPaused")
                .ExecuteUpdateAsync(x => x
                    .SetProperty(i => i.Status, "AutomationCanceled")
                    .SetProperty(i => i.EncryptedGuestPassword, (string?)null), ct);
            if (changed != 1)
                return Conflict(new { ok = false,
                    error = "Only a paused shutdown can be cancelled; no queue state was changed." });

            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = id, Utc = DateTime.UtcNow, Step = "Shutdown", Level = "Warning",
                Message = "Operator cancelled paused migration; no further BareProx import will run. " +
                    "An earlier Windows shutdown may still complete. Verify the VMware VM and ONTAP/Proxmox state. " +
                    (held is null ? "No active migration lease was present." :
                        "The existing migration database lease remains unchanged; ownership and external state must be reconciled separately.")
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            // Do NOT clear the original batch token or membership on cancel:
            // VMware shutdown may already have been requested, and only an
            // independently verified manual recovery can free ownership.
            return Ok(new { ok = true, id, databaseLeaseRetained = held is not null,
                message = held is null
                    ? "Cancelled. Verify VMware manually; a prior shutdown may still complete."
                    : "Cancelled. The migration database lease remains held pending manual infrastructure reconciliation." });
        }
        finally
        {
            MigrationQueueControlGate.Sync.Release();
        }
    }

    private static async Task RecordFailureAsync(
        DbContext context, int id, Exception ex,
        ILogger<MigrationAutomationQueueStageController> logger, CancellationToken ct)
    {
        logger.LogError(ex, "Automated migration item {ItemId} failed.", id);
        try
        {
            context.ChangeTracker.Clear();
            var item = await context.Set<MigrationQueueItem>().FindAsync(new object[] { id }, ct);
            var prior = item?.Status ?? "Unknown";
            if (item is not null && prior == "AutomationStaging" &&
                ex is GuestQueueVerificationReceipt.CredentialsRejectedException)
            {
                GuestQueueVerificationReceipt.Clear(item);
                item.Status = "Failed";
                context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = id, Utc = DateTime.UtcNow, Step = GuestQueueVerificationReceipt.RejectedStep,
                    Level = "Error", Message = GuestQueueVerificationReceipt.RejectedMessage
                });
                await context.SaveChangesAsync(ct);
                return;
            }
            if (item != null)
            {
                item.Status = prior switch
                {
                    "AutomationStaging" => "AutomationStageFailed",
                    "AutomationImporting" => "AutomationImportFailed",
                    "AutomationStarting" => "AutomationStartFailed",
                    "AutomationVerifyingBoot" => "AutomationBootVerifyFailed",
                    "AutomationPoweredOff" or "AutomationSnapshot" => "AutomationPostShutdownFailed",
                    "AutomationCutover" or "AutomationWaitingForShutdown" or "AutomationShutdownResuming" => "AutomationCutoverFailed",
                    _ => "AutomationPrepFailed"
                };
            }
            context.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = id, Utc = DateTime.UtcNow, Step = prior == "AutomationStaging" ? "Snapshot/Stage" : "Automation", Level = "Error",
                Message = $"Stopped during {prior}: " +
                    (ex is AutomatedGuestStageService.StageDiagnosticException ? ex.Message : ex.GetType().Name) +
                    ". Check VMware and Proxmox states BEFORE recovery. No automatic retry."
            });
            await context.SaveChangesAsync(ct);
        }
        catch (Exception logError)
        {
            logger.LogError(logError, "Could not save automated migration failure for {ItemId}", id);
        }
    }
}

