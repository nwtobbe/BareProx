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

using System.Collections.Concurrent;
using BareProx.Data;
using BareProx.Services.Migration;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Adapter between the bounded scheduler and the existing guarded workflow.
/// Each VM owns an async DI scope for its complete lifetime. The original
/// guest-preparation stage reserves its durable per-VM cutover slot and
/// dispatches the guest's own shutdown immediately. The shared ONTAP
/// cohort is attached separately; only its snapshot requires the later
/// powered-off roster barrier. No live scope is disposed while a worker runs.
/// </summary>
internal static class NativeParallelQueueRunner
{
    internal sealed record WaveDisplayRoster(Guid BatchToken, int[] QueueIds, int[] StagedManualCloneIds);

    private static WaveDisplayRoster? currentWaveDisplayRoster;
    // The singleton batch can have several datastore cohorts active at once.
    // Retain their display coordinators until batch exit (at most 256 IDs).
    private static readonly ConcurrentDictionary<int, NativeSharedWaveCutoverCoordinator> sharedWavesByQueue = new();

    internal static NativeSharedWaveCutoverCoordinator.DisplayGroup[] ReadSharedWaveDisplay(Guid batchToken) =>
        sharedWavesByQueue.Values.Distinct().SelectMany(x => x.ReadDisplay(batchToken)).ToArray();

    internal static MigrationWaitProgress.Snapshot? ReadSharedWaveBarrierWait(long queueId) =>
        queueId is > 0 and <= int.MaxValue && sharedWavesByQueue.TryGetValue((int)queueId, out var wave)
            ? wave.ReadBarrierWait(queueId) : null;

    internal static WaveDisplayRoster? ReadWaveDisplayRoster(Guid batchToken)
    {
        var roster = Volatile.Read(ref currentWaveDisplayRoster);
        return roster?.BatchToken == batchToken ? roster : null;
    }

    private static void ClearWaveDisplayRoster(Guid batchToken)
    {
        var roster = ReadWaveDisplayRoster(batchToken);
        if (roster is not null)
            Interlocked.CompareExchange(ref currentWaveDisplayRoster, null, roster);
    }

    internal static async Task<int[]> RunAsync(IServiceScopeFactory scopes, int[] ids,
        NativeQcow2DatabaseRunLeaseService.Lease batch,
        NativeMigrationConcurrencyPlan limits, CancellationToken ct,
        int[]? accountedQueueIds = null, int? manualCloneSelectionId = null)
    {
        if (ids.Length == 0 && !manualCloneSelectionId.HasValue) return Array.Empty<int>();
        await using var admission = scopes.CreateAsyncScope();
        var logger = admission.ServiceProvider.GetRequiredService<ILoggerFactory>()
            .CreateLogger(typeof(NativeParallelQueueRunner).FullName!);
        using var processOwner = await MigrationQueueControlGate.AcquireNativeRunAsync(
            admission.ServiceProvider.GetRequiredService<IMigrationQueueRunner>(), ct);
        var admissionDb = admission.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        if (ids.Length != 0)
            await NativeParallelOwnership.AdmitBatchAsync(admissionDb, ids, batch, limits, ct);
        logger.LogInformation(
            "Migration batch scheduler started with {InitialCount} initial native jobs and {SlotLimit} migration slots.",
            ids.Length, limits.RequestedMigrationWorkers);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var runs = new ConcurrentDictionary<int, VmRun>();
        var volumeGates = new ConcurrentDictionary<Guid, NativeSharedWaveCutoverCoordinator.VolumeGate>();
        var manualCloneRuns = new ConcurrentDictionary<int, NativeMixedManualCloneWorker>();
        var manualVmdkRuns = new ConcurrentDictionary<int, NativeMixedManualVmdkWorker>();
        // A verified pre-start power deferral is retried only after Play
        // adds the job back. Other admission errors stay out of this batch.
        var rejectedManual = new HashSet<int>();
        var allIds = ids.Concat(accountedQueueIds ?? Array.Empty<int>()).ToHashSet();
        var originalSelectionId = manualCloneSelectionId ?? await admissionDb.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => x.Id == ids[0]).Select(x => x.MigrationSelectionIdAtQueue).SingleAsync(ct);
        var pinnedBatch = originalSelectionId.HasValue;
        var originalClusterId = pinnedBatch
            ? await admissionDb.Set<MigrationSelection>().AsNoTracking()
                .Where(x => x.Id == originalSelectionId.Value).Select(x => x.ClusterId).SingleAsync(ct)
            : 0;
        var allowedSelections = pinnedBatch
            ? await admissionDb.Set<MigrationSelection>().AsNoTracking()
                .Where(x => x.ClusterId == originalClusterId).Select(x => (int?)x.Id).ToArrayAsync(ct)
            : new int?[] { null };
        // A native scheduler has one cluster-wide capacity and per-VM
        // immutable targets. Legacy/unpinned rows never enter its pinned roster.
        if (await admissionDb.Set<MigrationQueueItem>().AsNoTracking().AnyAsync(x =>
            ids.Contains(x.Id) && (!allowedSelections.Contains(x.MigrationSelectionIdAtQueue) ||
                (pinnedBatch && x.ClusterIdAtQueue != originalClusterId)), ct))
            throw new InvalidOperationException("Native batch contains a job outside its original cluster or pinning cohort.");

        async Task<int[]> ReceiveAdditionalAsync(
            CancellationToken token, bool initialManualOnly = false)
        {
            var playback = MigrationQueuePlayback.ReadState();
            if (!playback.Active || playback.PauseRequested || allIds.Count >= 256)
                return Array.Empty<int>();
            await using var extra = scopes.CreateAsyncScope();
            var db = extra.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
            var accepted = playback.AcceptedIds.Except(allIds).ToArray();
            var deferredByRoute = await db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => accepted.Contains(x.Id) &&
                    (x.Status == "Queued" || x.Status == "AutomationPending" || x.Status == "AutomationStaged") &&
                    (!allowedSelections.Contains(x.MigrationSelectionIdAtQueue) ||
                     (pinnedBatch && x.ClusterIdAtQueue != originalClusterId) ||
                     x.Status == "AutomationStaged" ||
                     (x.Status == "AutomationPending" &&
                        (manualCloneSelectionId.HasValue ||
                         (!x.NativeQcow2SelectedAtQueue && x.NativeQcow2Override != true))) ||
                     (x.Status == "Queued" && x.OutputDiskModeAtQueue != 0 &&
                        x.OutputDiskModeAtQueue != 2 && x.OutputDiskModeAtQueue != 3)))
                .Select(x => x.Id).ToArrayAsync(token);
            MigrationQueuePlayback.MarkDeferredToNextDispatch(deferredByRoute);
            if (initialManualOnly)
            {
                // Compare manual jobs with the already admitted automatic
                // jobs in one FIFO. A pending automatic job does not take a
                // slot merely because it already has a batch receipt.
                var first = await db.Set<MigrationQueueItem>().AsNoTracking()
                    .Where(x => (ids.Contains(x.Id) && x.Status == "AutomationPending") ||
                        (accepted.Contains(x.Id) && x.Status == "Queued" &&
                         !x.NativeQcow2SelectedAtQueue &&
                         allowedSelections.Contains(x.MigrationSelectionIdAtQueue) &&
                         (!pinnedBatch || x.ClusterIdAtQueue == originalClusterId) &&
                         (x.OutputDiskModeAtQueue == 0 ||
                          x.OutputDiskModeAtQueue == 2 ||
                          x.OutputDiskModeAtQueue == 3)))
                    .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                    .Take(limits.RequestedMigrationWorkers)
                    .Select(x => new { x.Id, x.Status })
                    .ToArrayAsync(token);
                accepted = first.Where(x => x.Status == "Queued").Select(x => x.Id).ToArray();
            }
            // All Manual jobs own independent source-power and recovery
            // receipts. Manual QCOW2/RAW joins the same volume's snapshot
            // wave as Automatic clones; only existing-VMDK references do not.
            // The admission pump can accept later jobs as slots free.
            var manualCloneCandidates = await db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => accepted.Contains(x.Id) && !rejectedManual.Contains(x.Id) &&
                    x.Status == "Queued" && !x.NativeQcow2SelectedAtQueue &&
                    allowedSelections.Contains(x.MigrationSelectionIdAtQueue) &&
                    (!pinnedBatch || x.ClusterIdAtQueue == originalClusterId) &&
                    (x.OutputDiskModeAtQueue == 2 || x.OutputDiskModeAtQueue == 3))
                .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                .Take(Math.Min(limits.RequestedMigrationWorkers, Math.Max(0, 256 - allIds.Count)))
                .Select(x => x.Id).ToArrayAsync(token);

            async Task<int[]> AdmitManualCloneAsync()
            {
                var added = new List<int>();
                foreach (int id in manualCloneCandidates)
                {
                    if (allIds.Count >= 256) break;
                    try
                    {
                        var row = await db.Set<MigrationQueueItem>().AsNoTracking()
                            .SingleAsync(x => x.Id == id, token);
                        if (!allowedSelections.Contains(row.MigrationSelectionIdAtQueue) ||
                            (pinnedBatch && row.ClusterIdAtQueue != originalClusterId))
                            throw new InvalidOperationException(
                                "Manual clone must belong to the original native batch's cluster and pinning cohort.");
                        var preflight = new ManualCloneWaveSourcePreflight(
                            extra.ServiceProvider.GetRequiredService<MigrationStoreDbContext>(),
                            extra.ServiceProvider.GetRequiredService<ManualVmPowerPreflight>(),
                            extra.ServiceProvider.GetRequiredService<IProxmoxFileScanner>());
                        await preflight.VerifyQueuedAsync(row, token);
                        await NativeMixedManualCloneAdmission.ReserveAsync(
                            (MigrationDbContext)db, [id], batch, token);
                        added.Add(id);
                        allIds.Add(id);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        db.ChangeTracker.Clear();
                        if ((error is MigrationInventoryConflictException ||
                             ManualVmPowerPreflight.IsInitialPowerStateMismatch(error)) &&
                            await ManualVmPowerPreflight.DeferUnstartedPowerMismatchAsync(
                                db, id, batch.Token, token, error as MigrationInventoryConflictException))
                        {
                            MigrationQueuePlayback.ExcludeUnstartedPowerMismatch(id);
                            logger.LogWarning("Manual migration queue {QueueId} excluded from Play: {Reason}",
                                id, error.Message);
                            continue;
                        }
                        logger.LogWarning(error,
                            "Manual QCOW2/RAW queue {QueueId} not admitted to this wave. No snapshot or disk operation started.", id);
                        rejectedManual.Add(id);
                        // A failed read-only candidate should not prevent
                        // unrelated VMs from joining or completing this wave.
                        // This warning does NOT imply external operations or
                        // change queue eligibility for a subsequent Play.
                        try
                        {
                            var untouched = await db.Set<MigrationQueueItem>().AsNoTracking()
                                .SingleOrDefaultAsync(x => x.Id == id && x.Status == "Queued", token);
                            if (untouched is not null)
                            {
                                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                                {
                                    ItemId = id, ServerName = untouched.Name,
                                    Utc = DateTime.UtcNow, Step = "NativeMixedManualCloneAdmissionDeferred",
                                    Level = "Warning",
                                    Message = "Independent manual QCOW2/RAW could not join the dynamic migration queue (" +
                                        error.GetType().Name +
                                        "). No ONTAP snapshot or disk write started. Check source readiness or saved selection and press Play again."
                                });
                                await db.SaveChangesAsync(token);
                            }
                        }
                        catch (Exception logError) when (!token.IsCancellationRequested)
                        {
                            logger.LogWarning(logError,
                                "Manual clone admission failure could not be logged for queue {QueueId}.", id);
                        }
                        // Prevent this same Play from later invoking the
                        // separate Manual runner and silently creating a
                        // per-VM cutover snapshot. Never exclude a claimed
                        // attempt; it belongs to native recovery.
                        if (!await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                                .AnyAsync(x => x.QueueItemId == id, token))
                            MigrationQueuePlayback.ExcludeUnstartedCloneWaveAdmission(id);
                    }
                }
                return added.ToArray();
            }

            async Task<int[]> AdmitManualAndCloneAsync()
            {
                // Admit existing VMDKs separately under the same original
                // singleton batch. Their original importer is *not* a
                // shared-wave ONTAP clone participant.
                var existingVmdk = await db.Set<MigrationQueueItem>().AsNoTracking()
                    .Where(x => accepted.Contains(x.Id) && !rejectedManual.Contains(x.Id) &&
                        x.Status == "Queued" && !x.NativeQcow2SelectedAtQueue &&
                        allowedSelections.Contains(x.MigrationSelectionIdAtQueue) &&
                        (!pinnedBatch || x.ClusterIdAtQueue == originalClusterId) &&
                        x.OutputDiskModeAtQueue == 0)
                    .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                    .Take(Math.Min(limits.RequestedMigrationWorkers, Math.Max(0, 256 - allIds.Count)))
                    .Select(x => x.Id).ToArrayAsync(token);
                var acceptedVmdk = new List<int>();
                foreach (var id in existingVmdk)
                {
                    try
                    {
                        var row = await db.Set<MigrationQueueItem>().AsNoTracking()
                            .SingleAsync(x => x.Id == id, token);
                        if (!allowedSelections.Contains(row.MigrationSelectionIdAtQueue) ||
                            (pinnedBatch && row.ClusterIdAtQueue != originalClusterId))
                            throw new InvalidOperationException(
                                "Manual existing-VMDK job is outside the original batch's cluster and pinning cohort.");
                        await extra.ServiceProvider.GetRequiredService<ManualVmPowerPreflight>()
                            .CheckQueuedAsync(row, token);
                        await NativeMixedManualVmdkWorker.AdmitAsync(
                            (MigrationDbContext)db, [id], batch, token);
                        acceptedVmdk.Add(id);
                        allIds.Add(id);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        db.ChangeTracker.Clear();
                        if ((error is MigrationInventoryConflictException ||
                             ManualVmPowerPreflight.IsInitialPowerStateMismatch(error)) &&
                            await ManualVmPowerPreflight.DeferUnstartedPowerMismatchAsync(
                                db, id, batch.Token, token, error as MigrationInventoryConflictException))
                        {
                            MigrationQueuePlayback.ExcludeUnstartedPowerMismatch(id);
                            logger.LogWarning("Manual migration queue {QueueId} excluded from Play: {Reason}",
                                id, error.Message);
                            continue;
                        }
                        logger.LogWarning(error,
                            "Existing-VMDK queue {QueueId} could not join this dynamic migration session.", id);
                        rejectedManual.Add(id);
                        var untouched = await db.Set<MigrationQueueItem>().AsNoTracking()
                            .SingleOrDefaultAsync(x => x.Id == id && x.Status == "Queued", token);
                        if (untouched is not null)
                        {
                            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                            {
                                ItemId = id, ServerName = untouched.Name,
                                Utc = DateTime.UtcNow,
                                Step = "NativeMixedManualAdmissionDeferred",
                                Level = "Warning",
                                Message = "Existing-VMDK migration was not admitted to the current native batch (" +
                                    error.GetType().Name +
                                    "). No disk import or VMware power action started. Inspect source/target readiness and press Play again."
                            });
                            await db.SaveChangesAsync(token);
                        }
                        // This entry must not silently fall through to the
                        // standalone manual dispatcher in the same Play run.
                        MigrationQueuePlayback.ExcludeUnstartedCloneWaveAdmission(id);
                    }
                }
                var cloneIds = await AdmitManualCloneAsync();
                var admittedManualIds = acceptedVmdk.Concat(cloneIds).ToArray();
                if (admittedManualIds.Length == 0) return admittedManualIds;
                // Preserve the operator's original queue order across both
                // manual disk modes, not "existing VMDKs first" by category.
                return await db.Set<MigrationQueueItem>().AsNoTracking()
                    .Where(x => admittedManualIds.Contains(x.Id))
                    .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                    .Select(x => x.Id).ToArrayAsync(token);
            }

            if (manualCloneSelectionId.HasValue || initialManualOnly)
                return await AdmitManualAndCloneAsync();

            var candidates = await db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => accepted.Contains(x.Id) && x.Status == "AutomationPending" &&
                    allowedSelections.Contains(x.MigrationSelectionIdAtQueue) &&
                    (!pinnedBatch || x.ClusterIdAtQueue == originalClusterId) &&
                    (x.NativeQcow2SelectedAtQueue || x.NativeQcow2Override == true))
                .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                .Take(Math.Max(0, 256 - allIds.Count - manualCloneCandidates.Length))
                .Select(x => x.Id).ToArrayAsync(token);
            if (candidates.Length == 0) return await AdmitManualAndCloneAsync();
            async Task RejectUnstartedAsync(int[] rejectedIds, string message)
            {
                if (rejectedIds.Length == 0) return;
                db.ChangeTracker.Clear();
                await using var rejection = await db.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, token);
                foreach (var id in rejectedIds)
                {
                    var rejected = await db.Set<MigrationQueueItem>()
                        .Where(x => x.Id == id && x.Status == "AutomationPending" &&
                            !db.Set<MigrationNativeAttemptLease>().Any(a => a.QueueItemId == id) &&
                            !db.Set<MigrationNativeExecutionLease>().Any(a => a.QueueItemId == id) &&
                            !db.Set<MigrationNativeCutoverLease>().Any(a => a.QueueItemId == id) &&
                            !db.Set<MigrationQueueLog>().Any(l => l.ItemId == id && l.Step == NativeParallelOwnership.PlanStep))
                        .ExecuteUpdateAsync(x => x.SetProperty(q => q.Status, "Failed"), token);
                    if (rejected != 1)
                    {
                        if (await NativeMigrationAttemptClaimService.IsProvenUnstartedCanceledAsync(db, id, batch, token))
                            continue;
                        throw new InvalidOperationException("Unstarted native queue ownership changed during readiness rejection.");
                    }
                    db.Set<MigrationQueueLog>().Add(new MigrationQueueLog { ItemId = id,
                        Utc = DateTime.UtcNow, Step = "NativeReadiness", Level = "Error",
                        Message = message });
                }
                await db.SaveChangesAsync(token);
                await rejection.CommitAsync(token);
                allIds.UnionWith(rejectedIds);
            }

            try
            {
                var plan = await new NativeQcow2SingleDispatcherAdmissionService(db)
                    .PlanPendingBatchAsync(token, candidates, allowMixedNativeSelections: true);
                var deferred = plan.DeferredQueueIds ?? Array.Empty<int>();
                if (deferred.Length != 0)
                {
                    MigrationQueuePlayback.MarkDeferredToNextDispatch(deferred);
                    logger.LogInformation("{Count} pending native jobs are deferred to the next dispatch; existing Play acceptance is preserved.", deferred.Length);
                }
                candidates = candidates.Except(deferred).ToArray();
                var canceled = candidates.Except(plan.NativeQueueIds).ToArray();
                foreach (var id in canceled)
                    if (!await NativeMigrationAttemptClaimService.IsProvenUnstartedCanceledAsync(db, id, batch, token))
                        throw new InvalidOperationException("Additional native membership changed without an exact unstarted cancellation.");
                allIds.UnionWith(canceled);
                candidates = plan.NativeQueueIds;
                if (candidates.Length == 0) return await AdmitManualAndCloneAsync();
                if (plan.Selection is null ||
                    await db.Set<MigrationQueueItem>().AsNoTracking().AnyAsync(x =>
                        candidates.Contains(x.Id) && (!allowedSelections.Contains(x.MigrationSelectionIdAtQueue) ||
                            (pinnedBatch && x.ClusterIdAtQueue != originalClusterId)), token))
                    throw new InvalidOperationException("Additional VMs must match the original native queue cluster and pinning cohort.");
                var readiness = extra.ServiceProvider.GetRequiredService<NativeQcow2ExclusiveQueueWorker>();
                var ready = new List<int>(candidates.Length);
                foreach (var id in candidates)
                {
                    await MigrationQueuePlayback.WaitIfPausedAsync(token);
                    try
                    {
                        await readiness.CheckReadOnlyReadinessAsync(id, token);
                        ready.Add(id);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested &&
                        NativeQcow2ExclusiveQueueWorker.IsInitialPowerStateMismatch(error))
                    {
                        // This VM has not joined the native wave, nor been
                        // allocated a worker or cutover snapshot. Persist an
                        // exact warning before dropping it from Play; NEVER
                        // demote a claimed/partially migrated VM to Pending.
                        if (!await NativeQcow2ExclusiveQueueWorker
                                .DeferUnstartedPowerMismatchAsync(db, id, batch, token))
                            throw;
                        MigrationQueuePlayback.ExcludeUnstartedPowerMismatch(id);
                        logger.LogWarning(
                            "Late native queue {QueueId} excluded from Play after initial source power-state mismatch; Pending until next explicit Play.",
                            id);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        var reason = (error as MigrationInventoryConflictException)?.Message ??
                            NativeQcow2QueuedSourceEvidenceService.DescribeHardwareChange(error, canRequeue: true);
                        logger.LogWarning(error, "Additional native queue {QueueId} failed read-only readiness checks.", id);
                        await RejectUnstartedAsync([id],
                            (reason ?? "Additional VM failed read-only admission. Check its saved settings/source and server logs.") +
                            " Other running VMs continue.");
                    }
                }
                candidates = ready.ToArray();
                if (candidates.Length == 0) return await AdmitManualAndCloneAsync();
                await NativeParallelOwnership.AdmitBatchAsync(db, candidates, batch, limits, token, append: true);
                allIds.UnionWith(candidates);
                var mixedManual = await AdmitManualAndCloneAsync();
                // Preserve accepted queue order for later admissions; original
                // pre-admitted 403/404 remain ahead of late-arriving 405.
                var ordered = await db.Set<MigrationQueueItem>().AsNoTracking()
                    .Where(x => candidates.Concat(mixedManual).Contains(x.Id))
                    .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                    .Select(x => x.Id).ToArrayAsync(token);
                return ordered;
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                // Failed read-only additions never cancel an already running
                // independent VM. No retry and no external mutation here.
                logger.LogWarning(error, "Additional native queue admission rejected.");
                await RejectUnstartedAsync(candidates.Where(id => !allIds.Contains(id)).ToArray(),
                    "Additional VM failed read-only admission. Check its saved settings/source and server logs. Other running VMs continue.");
                return await AdmitManualAndCloneAsync();
            }
        }
        try
        {
            if (manualCloneSelectionId.HasValue)
            {
                await MigrationQueuePlayback.WaitIfPausedAsync(stop.Token);
                ids = await ReceiveAdditionalAsync(stop.Token);
                if (ids.Length == 0) return allIds.ToArray();
            }
            else if (MigrationQueuePlayback.ReadState().Active)
            {
                // Register the initial manual jobs with the automatic jobs
                // before the shared FIFO starts. Manual and automatic clones
                // that acquire slots before the roster closes can share it.
                var initialManual = await ReceiveAdditionalAsync(
                    stop.Token, initialManualOnly: true);
                if (initialManual.Length != 0)
                {
                    var initialIds = ids.Concat(initialManual).ToArray();
                    ids = await admissionDb.Set<MigrationQueueItem>().AsNoTracking()
                        .Where(x => initialIds.Contains(x.Id))
                        .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                        .Select(x => x.Id).ToArrayAsync(stop.Token);
                    if (ids.Length != initialIds.Length)
                        throw new InvalidOperationException(
                            "Initial mixed-wave admission lost an original queue item.");
                }
            }
            await NativeParallelBatchCoordinator.RunAsync(ids,
                limits.RequestedMigrationWorkers,
                async (id, token) =>
                {
                    await using var identity = scopes.CreateAsyncScope();
                    var db = identity.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                    if (await db.Set<MigrationQueueLog>().AsNoTracking()
                        .AnyAsync(x => x.ItemId == id &&
                            x.Step == NativeMixedManualCloneAdmission.AdmissionStep, token))
                    {
                        logger.LogInformation("Migration queue {QueueId} acquired a slot for manual RAW/QCOW2 preparation.", id);
                        var manual = new NativeMixedManualCloneWorker(
                            scopes, id, batch, limits.RequestedMigrationWorkers,
                            identity.ServiceProvider.GetRequiredService<ILogger<NativeMixedManualCloneWorker>>());
                        if (!manualCloneRuns.TryAdd(id, manual))
                            throw new InvalidOperationException("Duplicate manual clone worker.");
                        // Manual Stage verifies its original powered-off source,
                        // claim, target and retained safety snapshot. Shared
                        // cutover membership is frozen AFTER the full stage
                        // group settles, never inside this individual worker.
                        await manual.StageAsync(token);
                    }
                    else if (await db.Set<MigrationQueueLog>().AsNoTracking()
                        .AnyAsync(x => x.ItemId == id &&
                            x.Step == NativeMixedManualVmdkWorker.AdmissionStep &&
                            x.DataJson != null &&
                            x.DataJson.StartsWith(
                                MigrationDistributedStopWatcher.LeaseTag(batch.Token) + "|"), token))
                    {
                        // Preserve original manual VMDK owner, source-power
                        // guards and per-VM safety snapshot; do not send
                        // this VM to native GuestPrep or clone conversion.
                        logger.LogInformation("Migration queue {QueueId} acquired a slot for manual existing-VMDK import.", id);
                        var manual = new NativeMixedManualVmdkWorker(scopes, id, batch,
                            identity.ServiceProvider.GetRequiredService<ILogger<NativeMixedManualVmdkWorker>>());
                        if (!manualVmdkRuns.TryAdd(id, manual))
                            throw new InvalidOperationException("Duplicate manual existing-VMDK worker.");
                        await manual.StageAsync(token);
                    }
                    else
                    {
                        logger.LogInformation("Migration queue {QueueId} acquired a slot for automatic preparation.", id);
                        var run = new VmRun(scopes, id, batch, logger, stop.Token);
                        if (!runs.TryAdd(id, run))
                            throw new InvalidOperationException("Duplicate parallel native worker.");
                        await run.StageAsync(token);
                    }
                },
                async (id, token) =>
                {
                    if (manualCloneRuns.TryGetValue(id, out var clone))
                        await clone.CutoverAsync(token);
                    else if (manualVmdkRuns.TryGetValue(id, out var vmdk))
                        await vmdk.CutoverAsync(token);
                    else
                        await runs[id].CutoverAsync(token);
                }, stop.Token,
                MigrationQueuePlayback.ReadState().Active ? token => ReceiveAdditionalAsync(token) : null,
                async (waveIds, token) =>
                {
                    // EVERY verified RAW/QCOW2 job — automatic Windows/Linux
                    // and powered-off Manual — enters this one frozen cohort.
                    // Manual existing-VMDK references do NOT participate.
                    // The journal independently verifies original Native*
                    // versus Manual attempt/cutover claims and groups by
                    // exact datastore selection and ONTAP volume UUID; never forge a Native worker
                    // identity for a Manual source. Failed staging jobs are
                    // excluded before membership is journaled; after freeze,
                    // failure retains its own evidence and safely shrinks
                    // only the pre-snapshot participant count.
                    var eligible = waveIds.Where(x =>
                        (runs.TryGetValue(x, out var native) &&
                         native.IsReadyForCutover) ||
                        (manualCloneRuns.TryGetValue(x, out var manual) &&
                         manual.IsReadyForCutover)).ToArray();
                    if (eligible.Length == 0) return;
                    var shared = await NativeSharedWaveCutoverCoordinator.PlanAsync(
                        scopes, batch, eligible, limits.RequestedMigrationWorkers, token, volumeGates);
                    foreach (var id in eligible)
                    {
                        if (!sharedWavesByQueue.TryAdd(id, shared))
                            throw new InvalidOperationException("A VM already belongs to a frozen shared snapshot cohort.");
                        if (manualCloneRuns.TryGetValue(id, out var manual))
                            manual.AttachSharedWave(shared);
                        else
                            runs[id].AttachSharedWave(shared);
                    }
                },
                async (id, token) =>
                {
                    if (manualCloneRuns.TryGetValue(id, out var clone))
                        await clone.WaitForDisksReadyAsync(token);
                    else if (manualVmdkRuns.TryGetValue(id, out var vmdk))
                        await vmdk.WaitForDisksReadyAsync(token);
                    else
                        await runs[id].WaitForDisksReadyAsync(token);
                },
                async (id, token) =>
                {
                    await using var identity = scopes.CreateAsyncScope();
                    // Keep-existing-VMDKs consumes a normal migration slot
                    // but NEVER joins an ONTAP clone snapshot wave, regardless
                    // of Manual or Automatic route. Automatic guests still
                    // own their one-way GuestPrep/shutdown and cutover proof.
                    return await identity.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db
                        .Set<MigrationQueueItem>().AsNoTracking().Where(x => x.Id == id)
                        .Select(x => x.OutputDiskModeAtQueue == 0).SingleAsync(token);
                },
                // The live roster drives the queue count. Preparation counts
                // are transient and do not need a row in each VM's log.
                reportPreparationProgressAsync: (waveIds, stagedIds, _) =>
                {
                    var stagedManualIds = stagedIds.Where(id =>
                        manualCloneRuns.TryGetValue(id, out var manual) &&
                        manual.IsReadyForCutover).ToArray();
                    Volatile.Write(ref currentWaveDisplayRoster, new WaveDisplayRoster(
                        batch.Token, waveIds.ToArray(), stagedManualIds));
                    return Task.CompletedTask;
                },
                preparationEnded: id => manualCloneRuns.TryGetValue(id, out var manual)
                    ? !manual.IsReadyForCutover
                    : runs[id].EndedDuringPreparation,
                monitorPlacement: (id, wait, token) => manualCloneRuns.TryGetValue(id, out var manual)
                    ? manual.WaitForWavePlacementAsync(wait, token)
                    : runs[id].WaitForWavePlacementAsync(wait, token),
                datastoreKey: async (id, token) =>
                {
                    await using var identity = scopes.CreateAsyncScope();
                    return await identity.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db
                        .Set<MigrationQueueItem>().AsNoTracking().Where(x => x.Id == id)
                        .Select(x => x.MigrationSelectionIdAtQueue ?? 0).SingleAsync(token);
                },
                reportLateFailure: (id, error) => logger.LogWarning(error,
                    "Migration queue {QueueId} failed after disks-ready; other migrations continue. Original recovery evidence remains authoritative.", id));
        }
        finally
        {
            // A scheduler cancellation can happen after stage returned but
            // before cutover was invoked. Wake those paused workers too, and
            // await EVERY accepted task before retiring the batch-local gate.
            ClearWaveDisplayRoster(batch.Token);
            sharedWavesByQueue.Clear();
            stop.Cancel();
            try
            {
                await Task.WhenAll(
                    runs.Values.Select(x => x.DrainAsync())
                        .Concat(manualCloneRuns.Values.Select(x => x.DrainAsync()))
                        .Concat(manualVmdkRuns.Values.Select(x => x.DrainAsync())));
            }
            finally
            {
                // A failed scope disposal/worker await must not suppress exit
                // evidence for OTHER already-exited VM workers. The original
                // per-VM exit guard verifies each terminal status and attempt.
                foreach (var run in runs.Values)
                    await run.RecordCleanupExitAsync();
                foreach (var manual in manualCloneRuns.Values)
                    await manual.RecordCleanupExitAsync();
                NativeSharedWaveSnapshotCleanupWorker.RequestSweep();
            }
        }
        return allIds.ToArray();
    }

    private sealed class VmRun(IServiceScopeFactory scopes, int id,
        NativeQcow2DatabaseRunLeaseService.Lease batch, ILogger logger,
        CancellationToken batchStopping)
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource cutover = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource sourceOff = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource waveAttached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource disksReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private AsyncServiceScope scope;
        private bool hasScope, skipped, failed;
        private int disposed;
        private int cleanupExitRecorded;
        private CancellationTokenSource? workerStop, monitorStop;
        private CancellationToken workerStopping;
        private Task? monitor;
        private Task<NativeQcow2MigrationExecutionFlow.Completed>? worker;
        private NativeMigrationAttemptClaimService.Claim? claim;
        private NativeCloneExecutionWitness? clones;
        private NativeSharedWaveCutoverCoordinator? sharedWave;

        internal bool EndedDuringPreparation => failed || skipped;

        internal bool IsReadyForCutover => !EndedDuringPreparation &&
            worker is { IsFaulted: false, IsCanceled: false };

        // A durable disks-ready milestone returns conversion capacity while
        // the same VM keeps all source, attempt and guest-verification claims.
        internal Task WaitForDisksReadyAsync(CancellationToken ct) =>
            disksReady.Task.WaitAsync(ct);

        private async Task NotifyDisksReadyAsync(CancellationToken ct)
        {
            if (claim is null || skipped || failed)
                throw new InvalidOperationException("Disk-ready notification has no running attempt.");
            await using var checkpoint = scopes.CreateAsyncScope();
            await NativeParallelOwnership.RecordDisksReadyAsync(
                checkpoint.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db,
                id, claim.Token, batch, ct);
            if (sharedWave?.ProviderFor(id) is not null)
            {
                // This seals the original ONTAP clone witness, not the
                // Windows/Linux guest verification worker. All clone POSTs
                // have completed and no new submissions can start.
                var completedClones = clones!.SealAfterDisksReady();
                await sharedWave.RecordDisksReadyAsync(
                    id, claim.Token, completedClones, ct);
            }
            disksReady.TrySetResult();
            logger.LogInformation(
                "Migration queue {QueueId}, VMID {Vmid}: disks and configuration verified; migration slot available while guest checks continue.",
                id, claim.TargetVmId);
            await MigrationQueuePlayback.WaitIfPausedAsync(ct, releaseMigrationSlot: false);
        }

        internal async Task<bool> WaitForWavePlacementAsync(
            Func<CancellationToken, Task> wait, CancellationToken ct)
        {
            using var stopped = CancellationTokenSource.CreateLinkedTokenSource(workerStopping, ct);
            try
            {
                await wait(stopped.Token);
                return true;
            }
            catch (OperationCanceledException error) when (!ct.IsCancellationRequested && stopped.IsCancellationRequested)
            {
                await FailThisVmAsync(error);
                return false;
            }
        }

        internal void AttachSharedWave
(NativeSharedWaveCutoverCoordinator shared)
        {
            if (sharedWave is not null)
                throw new InvalidOperationException("Original shared wave already attached.");
            sharedWave = shared ?? throw new ArgumentNullException(nameof(shared));
            waveAttached.TrySetResult();
        }

        internal async Task StageAsync(CancellationToken ct)
        {
            try { await StageCoreAsync(ct); }
            catch (Exception error) when (!ct.IsCancellationRequested && !batchStopping.IsCancellationRequested)
            {
                await FailThisVmAsync(error);
            }
        }

        private async Task StageCoreAsync(CancellationToken ct)
        {
            await MigrationQueuePlayback.WaitIfPausedAsync(ct);
            scope = scopes.CreateAsyncScope();
            hasScope = true;
            var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
            var status = await db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.Id == id).Select(x => x.Status).SingleAsync(ct);
            if (status == "Canceled" && await NativeMigrationAttemptClaimService
                    .IsProvenUnstartedCanceledAsync(db, id, batch, ct))
            {
                skipped = true;
                disksReady.TrySetResult();
                return;
            }
            // Early ONTAP preflight BEFORE any native worker or guest preparation.
            // Recheck again at each snapshot boundary: this observation is not
            // a lease on ONTAP and can become stale during Guest Prep.
            var queuedVolume = await db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.Id == id)
                .Select(x => new { x.Name, x.SelectedNetappVolumeIdAtQueue, x.OutputDiskModeAtQueue })
                .SingleAsync(ct);
            if (queuedVolume.SelectedNetappVolumeIdAtQueue is > 0)
            {
                var main = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var pinned = await main.SelectedNetappVolumes.AsNoTracking()
                    .Where(x => x.Id == queuedVolume.SelectedNetappVolumeIdAtQueue.Value)
                    .Select(x => new { x.Uuid, x.NetappControllerId, x.Disabled })
                    .SingleAsync(ct);
                if (pinned.Disabled == true ||
                    !Guid.TryParse(pinned.Uuid, out var exactVolume) ||
                    exactVolume == Guid.Empty)
                    throw new InvalidDataException(
                        "ONTAP initial preflight requires an enabled, exact volume UUID.");
                using var ontap = await scope.ServiceProvider
                    .GetRequiredService<NativeOntapControllerSessionFactory>()
                    .OpenAsync(pinned.NetappControllerId, ct);
                // One mutable *progress* entry per queue worker/wait, not a new
                // audit row on each ONTAP poll. Operational claim, snapshot,
                // recovery and completion receipts remain append-only.
                // The ONTAP preflight can poll for clone owners/splits,
                // so update by exact row ID instead of tracked entities.
                int? ontapProgressLogId = null;
                async Task ReportAsync(string message, CancellationToken token)
                {
                    var text = "Waiting on ONTAP (initial preflight): " + message;
                    var now = DateTime.UtcNow;
                    if (ontapProgressLogId is null)
                    {
                        var progress = new MigrationQueueLog
                        {
                            ItemId = id, ServerName = queuedVolume.Name, Utc = now,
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
                                x.ItemId == id && x.Step == "NativeOntapSnapshotWaiting")
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(x => x.Utc, now)
                                .SetProperty(x => x.Message, text), token);
                        if (updated != 1)
                            throw new InvalidOperationException(
                                "ONTAP wait progress row changed during this migration attempt.");
                    }
                    logger.LogDebug("Migration queue {QueueId}: {StorageWait}", id, text);
                }
                int? initialSplitCount = null;
                int? lastSplitCount = null;
                await new NativeMigrationSnapshotService().WaitUntilReadyAsync(ontap, exactVolume,
                    (status, token) =>
                    {
                        if (status.Reason == NativeMigrationSnapshotService.WaitReason.SisCloneOwners)
                            return ReportAsync(status.Count + " snapshot(s) owned by SIS Clone. Waiting before starting migration; rechecking in 60 seconds.", token);
                        int pending = status.Count;
                        var eta = status.Eta;
                        if (!initialSplitCount.HasValue ||
                            (lastSplitCount.HasValue && pending > lastSplitCount.Value))
                            initialSplitCount = pending;
                        lastSplitCount = pending;
                        int percentage = initialSplitCount is > 0
                            ? Math.Clamp((int)Math.Floor(100d *
                                (initialSplitCount.Value - pending) / initialSplitCount.Value), 0, 100)
                            : 0;
                        return ReportAsync(
                            "Split progress: " + percentage +
                            "% by file count since this wait began; " +
                            pending + " pending clone splits; " +
                            NativeOntapSnapshotSplitWait.EtaLabel(eta), token);
                    }, ct, queueIds: [id]);
                // The initial *per-VM* safety snapshot and GuestPrep can
                // proceed after live SIS/clone-split preflight even while
                // another wave's temporary cutover snapshot awaits cleanup.
                // NEVER relax the prior-wave gate for the FINAL shared
                // cutover snapshot: NativeSharedWaveCutoverCoordinator still
                // demands exact verified deletion there. This enables
                // dynamically admitted VMs to prepare, shut themselves
                // down and wait at their NEXT cohort without falsely
                // consuming capacity on a prior-wave cleanup hold.
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = id, ServerName = queuedVolume.Name, Utc = DateTime.UtcNow,
                    Step = "NativeOntapSnapshotReady", Level = "Info",
                    Message = "Initial ONTAP clone/SIS split preflight passed; starting GuestPrep. The previous-wave snapshot deletion gate remains mandatory before the next shared cutover snapshot."
                });
                await db.SaveChangesAsync(ct);
            }
            try
            {
                claim = await new NativeMigrationAttemptClaimService(db).ReservePendingAsync(id, batch, ct);
            }
            catch (InvalidDataException) when (!ct.IsCancellationRequested)
            {
                if (!await NativeMigrationAttemptClaimService.IsProvenUnstartedCanceledAsync(db, id, batch, ct)) throw;
                skipped = true;
                disksReady.TrySetResult();
                return;
            }
            workerStop = CancellationTokenSource.CreateLinkedTokenSource(batchStopping);
            workerStopping = workerStop.Token;
            monitorStop = new CancellationTokenSource();
            monitor = NativeMigrationAttemptClaimService.WatchNativeAttemptStopAsync(
                scopes, id, claim.Token, batch, workerStop, logger, monitorStop.Token);
            clones = new NativeCloneExecutionWitness(claim.TargetVmId, claim.Token);
            worker = RunWorkerAsync();
            try
            {
                await Task.WhenAny(ready.Task, worker).WaitAsync(ct);
                if (!ready.Task.IsCompletedSuccessfully)
                {
                    await worker; // Propagate the real pre-cutover failure.
                    throw new InvalidOperationException("Native worker ended without a stage checkpoint.");
                }
                ct.ThrowIfCancellationRequested();
                // Reserve this VM's exact durable cutover slot as soon as its
                // own GuestPrep checkpoint succeeds. Do NOT wait for every
                // other wave member or the two independent manual VMDK jobs.
                // The worker still requires fresh source/plan evidence before
                // its one-way guest-initiated shutdown. Only the later shared
                // provider gate waits for cohort planning/ONTAP snapshot.
                await using (var reservation = scopes.CreateAsyncScope())
                    await NativeParallelOwnership.ReserveCutoverAsync(
                        reservation.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db,
                        id, claim!.Token, batch, ct).ConfigureAwait(false);
                cutover.TrySetResult();
                logger.LogInformation("Migration queue {QueueId}: Guest Prep checkpoint passed and cutover slot reserved for shutdown.", id);
                if (queuedVolume.OutputDiskModeAtQueue is 2 or 3)
                {
                    await Task.WhenAny(sourceOff.Task, worker).WaitAsync(ct);
                    if (!sourceOff.Task.IsCompletedSuccessfully)
                    {
                        await worker;
                        throw new InvalidOperationException("Native worker ended before the powered-off wave checkpoint.");
                    }
                }
            }
            catch
            {
                workerStop!.Cancel();
                await DrainAsync();
                throw;
            }
        }

        // UI-only proof that the ORIGINAL worker has finished GuestPrep and
        // reached the stage/cutover rendezvous. The operator's "Waiting for
        // wave" phase is reserved for the later post-shutdown ONTAP barrier.
        // This does not authorize VMware shutdown or snapshot creation.
        private async Task PublishAwaitingWaveAsync(CancellationToken ct)
        {
            try
            {
                await using var display = scopes.CreateAsyncScope();
                var db = display.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                var queue = await db.Set<MigrationQueueItem>().AsNoTracking()
                    .Where(x => x.Id == id)
                    .Select(x => new { x.Name, x.Status })
                    .SingleOrDefaultAsync(ct);
                if (queue?.Status is not ("AutomationNativeLinuxPrepared" or
                    "AutomationNativeWindowsPrepared"))
                {
                    logger.LogWarning(
                        "Queue {QueueId} reached the wave checkpoint with unexpected status {Status}; no wave progress was inferred.",
                        id, queue?.Status);
                    return;
                }
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = id, ServerName = queue.Name, Utc = DateTime.UtcNow,
                    Step = "NativeWavePreparationComplete", Level = "Info",
                    Message = "Initial GuestPrep verified; reserving the exact cutover slot to request this guest's own shutdown now."
                });
                await db.SaveChangesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                // Observability must not poison the original owned migration.
                logger.LogWarning(error,
                    "Could not publish preparation-wave waiting progress for queue {QueueId}.", id);
            }
        }

        private async Task<NativeQcow2MigrationExecutionFlow.Completed> RunWorkerAsync()
        {
            using var playbackWorker = MigrationQueuePlayback.EnterWorker(id);
            using var witness = clones!.Enter();
            return await scope.ServiceProvider.GetRequiredService<NativeQcow2ExclusiveQueueWorker>()
                .RunOneAsync(id, workerStop!.Token, batch, claim!.Token,
                    async token =>
                    {
                        await PublishAwaitingWaveAsync(token);
                        ready.TrySetResult();
                        await MigrationQueuePlayback.WaitAtCheckpointAsync(cutover.Task, token);
                        token.ThrowIfCancellationRequested();
                        // Revalidate the SAME original attempt, immutable
                        // revision and frozen queue mapping at the cutover
                        // boundary. A later queue edit cannot inherit the
                        // authorization granted before guest preparation.
                        await using var check = scopes.CreateAsyncScope();
                        var store = check.ServiceProvider
                            .GetRequiredService<MigrationStoreDbContext>().Db;
                        var current = await store.Set<MigrationQueueItem>()
                            .AsNoTracking().SingleAsync(x => x.Id == id, token);
                        await GuestPrepPlanStore.RequirePinnedAttemptAsync(
                            store, current, claim!.Token, token);
                    },
                    () => sharedWave?.ProviderFor(id),
                    NotifyDisksReadyAsync,
                    async token =>
                    {
                        await MigrationQueuePlayback.WaitIfPausedAsync(token);
                        sourceOff.TrySetResult();
                        using var wait = MigrationWaitProgress.Start(id, "Waiting for the other VMs in the ONTAP wave");
                        await waveAttached.Task.WaitAsync(token);
                    });
        }

        internal async Task CutoverAsync(CancellationToken ct)
        {
            if (skipped || failed)
            {
                disksReady.TrySetResult();
                return;
            }
            try { await CutoverCoreAsync(ct); }
            catch (Exception error) when (!ct.IsCancellationRequested && !batchStopping.IsCancellationRequested)
            {
                await FailThisVmAsync(error);
            }
        }

        private async Task CutoverCoreAsync(CancellationToken ct)
        {
            if (claim is null || worker is null || clones is null)
                throw new InvalidOperationException("Native stage did not establish a worker lifetime.");
            // The exact one-shot cutover reservation and release to guest
            // shutdown happened during this VM's own StageCoreAsync. Never
            // issue a second reservation or guest shutdown on wave release.
            if (!cutover.Task.IsCompletedSuccessfully)
                throw new InvalidOperationException(
                    "Original native VM has no reserved cutover/shutdown checkpoint.");
            var completed = await worker.WaitAsync(ct);
            if (!disksReady.Task.IsCompletedSuccessfully)
                throw new InvalidOperationException(
                    "Native cutover completed without its durable disks-ready checkpoint.");
            // WaitAsync cancellation alone does not establish worker exit.
            // DrainAsync below always awaits the underlying worker itself.
            await DisposeExitedWorkerAsync();
            var operations = clones.SealAfterWorkerExit();
            await using var verify = scopes.CreateAsyncScope();
            var sourceDetach = ActivatorUtilities.CreateInstance<RetainedVmdkSourceDetach>(verify.ServiceProvider);
            var verifier = ActivatorUtilities.CreateInstance<NativeParallelCompletionVerifier>(verify.ServiceProvider, sourceDetach);
            await verifier.VerifyAndRetireAsync(id, claim, batch, completed, operations, ct);
            logger.LogInformation(
                "Migration queue {QueueId}, VMID {Vmid}: migration completed and worker ownership retired.",
                id, claim.TargetVmId);
            if (sharedWave is not null)
            {
                try
                {
                    await sharedWave.RecordVerifiedAsync(
                        id, claim.Token, completed, CancellationToken.None);
                }
                catch (Exception journalError)
                {
                    // The VM is already durably Done; missing common-snapshot
                    // cleanup evidence retains ONTAP snapshot and is not a
                    // reason to falsely change that successful VM to Failed.
                    logger.LogWarning(journalError,
                        "Shared cutover VM {QueueId} completed but group cleanup proof could not be journaled; snapshot retained.",
                        id);
                }
            }
            // This original worker and its clone witness have now exited,
            // and its terminal Done ownership was durably retired. Journal
            // the cleanup exit NOW, not after every other queued wave's
            // guest first boot has completed.
            await RecordCleanupExitAsync();
        }

        private async Task FailThisVmAsync(Exception error)
        {
            // Await underlying work, not just a canceled WaitAsync wrapper.
            // Persistence/owner failures escape this handler and stop the batch.
            await DrainAsync();
            await using var failureScope = scopes.CreateAsyncScope();
            await NativeParallelOwnership.RetainFailedWorkerAsync(
                failureScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db,
                id, claim?.Token, batch, error is OperationCanceledException, CancellationToken.None,
                originalFailure: error);
            failed = true;
            if (sharedWave is not null)
                await sharedWave.RetainExitedFailureAsync(id);
            // This failed worker has exited with its exact original durable
            // recovery claim retained. It can release the shared temporary
            // wave snapshot once ALL of its own cohort's workers exit.
            await RecordCleanupExitAsync();
            // Terminal failure releases only this scheduler's disk slot after
            // the original scoped worker has exited and failure is retained.
            disksReady.TrySetResult();
            if (error is OperationCanceledException)
                logger.LogWarning("Migration queue {QueueId}: worker canceled and slot released; other independent jobs can continue.", id);
            else
                logger.LogError(error, "Migration queue {QueueId} failed; continuing other independent jobs.", id);
        }

        internal async Task RecordCleanupExitAsync()
        {
            if (sharedWave is null || claim is null || clones is null) return;
            // This method can also be called from the batch-final drain as a
            // fallback. Never write a second exit journal for the same wave.
            if (Interlocked.CompareExchange(ref cleanupExitRecorded, 1, 0) != 0)
                return;
            try
            {
                var evidence = clones.SealForCleanupAfterWorkerExit();
                await sharedWave.RecordCleanupExitAsync(id, claim.Token,
                    evidence.Jobs, evidence.Unknown, CancellationToken.None);
                // Completed VMs should not wait for unrelated waves or the
                // next five-minute poll to become eligible for cleanup.
                NativeSharedWaveSnapshotCleanupWorker.RequestSweep();
            }
            catch (Exception error)
            {
                // A failed write is not a completed exit receipt. Allow the
                // batch-final fallback to attempt the SAME journal once the
                // underlying worker is known exited; don't retry external
                // ONTAP operations or release any recovery ownership.
                Interlocked.Exchange(ref cleanupExitRecorded, 0);
                logger.LogWarning(error,
                    "Wave cleanup exit evidence missing for queue {QueueId}; snapshot cleanup deferred.", id);
            }
        }

        private async Task DisposeExitedWorkerAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try
            {
                if (monitorStop is not null) monitorStop.Cancel();
                if (monitor is not null) await monitor;
            }
            finally
            {
                try { if (hasScope) await scope.DisposeAsync(); }
                finally { workerStop?.Dispose(); monitorStop?.Dispose(); }
            }
        }

        internal async Task DrainAsync()
        {
            if (Volatile.Read(ref disposed) != 0) return;
            try
            {
                workerStop?.Cancel();
                if (worker is not null) await worker;
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "Native queue {QueueId} ended; retained ownership requires review.", id);
            }
            finally { await DisposeExitedWorkerAsync(); }
        }
    }
}
