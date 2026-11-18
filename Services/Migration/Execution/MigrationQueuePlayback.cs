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

using BareProx.Controllers;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.Planning;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

/// <summary>
/// Process-local Play/Pause for the original, still-live queue workers. A session
/// accepts only the pending IDs explicitly included by Play. Database leases,
/// immutable plans, stop fences and recovery remain authoritative. Restarting
/// the application never recreates a paused worker or replays its migration.
/// </summary>
internal static class MigrationQueuePlayback
{
    private static readonly object StateLock = new();
    private static Session? current;
    private sealed record WorkerIdentity(Guid Id, int QueueId);
    private sealed record ParkObserver(int QueueId, Func<int, Func<CancellationToken, Task>?> OnParked,
        Func<int[]> ParkedQueueIds);
    private static readonly Task NoPauseChange = new TaskCompletionSource().Task;
    private sealed class VmPause
    {
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool AtCheckpoint;
        internal bool ObservedByWorker;
    }
    private static readonly AsyncLocal<WorkerIdentity?> Worker = new();
    private static readonly AsyncLocal<ParkObserver?> Observer = new();
    internal static int CurrentWorkerQueueId => Worker.Value?.QueueId ?? 0;
    private static readonly AsyncLocal<bool> dispatching = new();
    internal static bool IsDispatching => dispatching.Value;
    private sealed class Session(CancellationToken hostStopping, IServiceScopeFactory scopes, ILogger logger) : IDisposable
    {
        internal readonly HashSet<int> Accepted = new();
        // Display-only hint for accepted jobs that need the next dispatcher.
        internal readonly HashSet<int> Deferred = new();
        internal readonly Dictionary<Guid, (int QueueId, bool Paused)> Workers = new();
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(hostStopping);
        internal readonly HashSet<int> PausedQueueIds = new();
        internal readonly Dictionary<int, VmPause> VmPauses = new();
        internal readonly HashSet<int> WaveWaiters = new();
        internal readonly HashSet<int> SlotWaiters = new();
        internal TaskCompletionSource VmPauseChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IServiceScopeFactory Scopes { get; } = scopes;
        internal ILogger Logger { get; } = logger;
        internal TaskCompletionSource? Resume;
        internal Guid? LeaseToken;
        public void Dispose() => Stop.Dispose();
    }

    internal sealed record State(bool Active, bool PauseRequested, bool Paused,
        int PausedWorkers, int ActiveWorkers, int[] AcceptedIds, int[] PausedQueueIds,
        HashSet<int> LiveVmIds, HashSet<int> VmPauseRequestedIds, HashSet<int> VmPausedIds,
        HashSet<int> VmWaitingForSlotIds,
        HashSet<int> DeferredQueueIds);

    internal static State ReadState()
    {
        lock (StateLock)
        {
            var s = current;
            if (s is null) return new(false, false, false, 0, 0, [], [], [], [], [], [], []);
            var waiting = s.Workers.Values.Count(x => x.Paused);
            return new(true, s.Resume is not null,
                s.Resume is not null && waiting == s.Workers.Count,
                waiting, s.Workers.Count, s.Accepted.ToArray(),
                s.Stop.IsCancellationRequested ? [] : s.PausedQueueIds.ToArray(),
                s.Stop.IsCancellationRequested ? [] : s.Workers.Values.Select(x => x.QueueId)
                    .Concat(s.WaveWaiters).Concat(s.SlotWaiters).ToHashSet(),
                s.Stop.IsCancellationRequested ? [] : s.VmPauses.Keys.ToHashSet(),
                s.Stop.IsCancellationRequested ? [] : s.VmPauses.Where(x => x.Value.AtCheckpoint)
                    .Select(x => x.Key).ToHashSet(),
                s.Stop.IsCancellationRequested ? [] : s.SlotWaiters.ToHashSet(),
                s.Stop.IsCancellationRequested ? [] : s.Deferred.Where(s.Accepted.Contains).ToHashSet());
        }
    }

    internal static void MarkDeferredToNextDispatch(IEnumerable<int> ids)
    {
        lock (StateLock)
        {
            if (current is { } session && !session.Stop.IsCancellationRequested)
                session.Deferred.UnionWith(ids.Where(session.Accepted.Contains));
        }
    }

    // After an exact, durable read-only power-state warning, the ORIGINAL
    // dispatcher may eject only the untouched VM from this Play selection.
    // This is not an infrastructure cancellation and cannot alter leases.
    // Another Play explicitly opts the still-Pending VM back in.
    // A separate read-only native-wave admission rejection must not send
    // the same manual clone VM through standalone per-VM cutover in this Play.
    // The VM remains Queued and requires another explicit Play for retry.
    internal static bool ExcludeUnstartedCloneWaveAdmission(int queueId) =>
        ExcludeUnstartedPowerMismatch(queueId);

    internal static bool ExcludeUnstartedPowerMismatch(int queueId)
    {
        if (queueId <= 0) return false;
        lock (StateLock)
        {
            if (current is null || current.Stop.IsCancellationRequested)
                return false;
            return current.Accepted.Remove(queueId);
        }
    }

    // Only an explicit Play/Resume Play accepts newly queued IDs into the
    // active session. QueueAdd must not call any auto-admission helper.
    // The dispatcher observes accepted IDs on its normal poll and plans
    // them for future, not already frozen, waves.

    private static async Task<NativeDynamicQueuePlan.Snapshot> RecalculateAndJournalAsync(
        DbContext db, int[] accepted, string trigger, CancellationToken ct)
    {
        var plan = await NativeDynamicQueuePlan.CalculateAsync(
            db, accepted, ct).ConfigureAwait(false);
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = 0, Utc = DateTime.UtcNow,
            Step = "NativeDynamicQueueReplanned", Level = "Info",
            Message = trigger + ": " + plan.PendingCount +
                " pending VM(s), " + plan.Concurrency +
                " migration slots, " + plan.PendingWaves.Length +
                " provisional snapshot/slot segment(s). Existing waves unchanged.",
            DataJson = JsonSerializer.Serialize(plan)
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return plan;
    }

    internal static IQueryable<MigrationQueueItem> Included(IQueryable<MigrationQueueItem> rows)
    {
        var state = ReadState();
        return state.Active ? rows.Where(x => state.AcceptedIds.Contains(x.Id)) : rows;
    }

    internal static IDisposable EnterWorker(int id)
    {
        var previous = Worker.Value;
        var key = Guid.NewGuid();
        Worker.Value = new WorkerIdentity(key, id);
        lock (StateLock) current?.Workers.TryAdd(key, (id, false));
        return new WorkerScope(key, previous);
    }
    private sealed class WorkerScope(Guid id, WorkerIdentity? previous) : IDisposable
    {
        public void Dispose()
        {
            lock (StateLock) current?.Workers.Remove(id);
            Worker.Value = previous;
        }
    }

    internal static async Task WithParkObserverAsync(int queueId,
        Func<int, Func<CancellationToken, Task>?> onParked, Func<int[]> parkedQueueIds, Func<Task> work)
    {
        var previous = Observer.Value;
        Observer.Value = new ParkObserver(queueId, onParked, parkedQueueIds);
        try { await work().ConfigureAwait(false); }
        finally { Observer.Value = previous; }
    }

    internal static Func<CancellationToken, Task>? NotifyWorkerParked(int queueId) =>
        Observer.Value is { } observer && observer.QueueId == queueId
            ? observer.OnParked(queueId) : null;

    internal static int[] ParkedMigrationSlots() => Observer.Value?.ParkedQueueIds() ?? [];

    internal static IDisposable? RegisterWaveWaiter(int queueId)
    {
        lock (StateLock)
            return current is { } s && s.WaveWaiters.Add(queueId)
                ? new VmWaitScope(s.WaveWaiters, queueId) : null;
    }

    internal static IDisposable? RegisterSlotWaiter(int queueId)
    {
        lock (StateLock)
            return current is { } s && s.SlotWaiters.Add(queueId)
                ? new VmWaitScope(s.SlotWaiters, queueId) : null;
    }

    private sealed class VmWaitScope(HashSet<int> waiters, int queueId) : IDisposable
    {
        public void Dispose()
        {
            lock (StateLock) waiters.Remove(queueId);
        }
    }

    internal static (Task Changed, int[] Eligible) ObserveWaveMembers(IReadOnlyList<int> ids)
    {
        lock (StateLock)
            return current is { } s
                ? (s.VmPauseChanged.Task, ids.Where(id => !s.VmPauses.ContainsKey(id)).ToArray())
                : (NoPauseChange, ids.ToArray());
    }

    internal static (Task Changed, Task? Resume) ObserveParkedVmPause(int queueId)
    {
        lock (StateLock)
        {
            if (current is not { } s) return (NoPauseChange, null);
            if (!s.VmPauses.TryGetValue(queueId, out var pause))
                return (s.VmPauseChanged.Task, null);
            pause.AtCheckpoint = true;
            return (s.VmPauseChanged.Task, pause.Resume.Task);
        }
    }

    internal static Task JournalVmPauseAsync(int queueId)
    {
        Session? session;
        lock (StateLock) session = current;
        return session is null ? Task.CompletedTask :
            JournalPauseAsync(session, [queueId], DateTime.UtcNow, individual: true);
    }

    private static void SignalVmPauseChange(Session session)
    {
        session.VmPauseChanged.TrySetResult();
        session.VmPauseChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static bool SetVmPause(int queueId, bool pause)
    {
        lock (StateLock)
        {
            if (current is not { } s || s.Stop.IsCancellationRequested) return false;
            if (!pause)
            {
                if (!s.VmPauses.Remove(queueId, out var checkpoint)) return false;
                checkpoint.Resume.TrySetResult();
                SignalVmPauseChange(s);
                return true;
            }
            if (NativeVerificationTimeoutPause.IsWaiting(queueId) ||
                !(s.WaveWaiters.Contains(queueId) || s.SlotWaiters.Contains(queueId) ||
                  s.Workers.Values.Any(x => x.QueueId == queueId))) return false;
            if (s.VmPauses.TryAdd(queueId, new VmPause { AtCheckpoint = s.SlotWaiters.Contains(queueId) }))
                SignalVmPauseChange(s);
            return true;
        }
    }

    internal static async Task WaitIfPausedAsync(CancellationToken ct, bool allowIndividualPause = true,
        bool releaseMigrationSlot = true)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task? resume;
            Session session;
            int pausedId = 0;
            int vmPausedId = 0;
            int localWaitId = 0;
            DateTime pausedAt = default;
            CancellationToken stopped;
            lock (StateLock)
            {
                var s = current;
                if (s is null) return;
                session = s;
                stopped = s.Stop.Token;
                stopped.ThrowIfCancellationRequested();
                resume = s.Resume?.Task;
                if (Worker.Value?.Id is Guid id && s.Workers.TryGetValue(id, out var worker))
                {
                    if (resume is not null && worker.QueueId > 0 && s.PausedQueueIds.Add(worker.QueueId))
                    {
                        pausedId = worker.QueueId;
                        pausedAt = DateTime.UtcNow;
                    }
                    if (allowIndividualPause && s.VmPauses.TryGetValue(worker.QueueId, out var local))
                    {
                        resume = local.Resume.Task;
                        localWaitId = worker.QueueId;
                        local.AtCheckpoint = true;
                        if (!local.ObservedByWorker)
                        {
                            local.ObservedByWorker = true;
                            vmPausedId = worker.QueueId;
                        }
                    }
                    s.Workers[id] = (worker.QueueId, resume is not null);
                }
                if (resume is null) return;
            }
            if (pausedId > 0)
                await JournalPauseAsync(session, [pausedId], pausedAt).ConfigureAwait(false);
            Func<CancellationToken, Task>? rejoin = null;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopped);
            using (var wait = localWaitId > 0
                ? MigrationWaitProgress.Start(localWaitId, "VM paused at a safe checkpoint · waiting for Resume")
                : null)
            {
                if (vmPausedId > 0)
                {
                    if (releaseMigrationSlot) rejoin = NotifyWorkerParked(vmPausedId);
                    await JournalPauseAsync(session, [vmPausedId], DateTime.UtcNow, individual: true)
                        .ConfigureAwait(false);
                }
                await resume.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            if (rejoin is not null) await rejoin(linked.Token).ConfigureAwait(false);
            // A second Pause can arrive before this continuation executes.
        }
    }

    internal static async Task WaitAtCheckpointAsync(Task permission, CancellationToken ct)
    {
        Session? pausedSession = null;
        int pausedId = 0;
        DateTime pausedAt = default;
        lock (StateLock)
        {
            if (!permission.IsCompleted && current is { } session && Worker.Value?.Id is Guid id &&
                session.Workers.TryGetValue(id, out var worker))
            {
                session.Workers[id] = (worker.QueueId, true);
                if (session.Resume is not null && worker.QueueId > 0 && session.PausedQueueIds.Add(worker.QueueId))
                {
                    pausedSession = session;
                    pausedId = worker.QueueId;
                    pausedAt = DateTime.UtcNow;
                }
            }
        }
        if (pausedSession is not null)
            await JournalPauseAsync(pausedSession, [pausedId], pausedAt).ConfigureAwait(false);
        await permission.WaitAsync(ct).ConfigureAwait(false);
        await WaitIfPausedAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<bool> PauseAsync()
    {
        Session session;
        int[] pausedIds;
        DateTime pausedAt;
        lock (StateLock)
        {
            if (current is null || current.Stop.IsCancellationRequested) return false;
            session = current;
            session.Resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            pausedIds = session.Workers.Values.Where(worker => worker.Paused && worker.QueueId > 0)
                .Select(worker => worker.QueueId).Where(session.PausedQueueIds.Add).ToArray();
            pausedAt = DateTime.UtcNow;
        }
        if (pausedIds.Length != 0)
            await JournalPauseAsync(session, pausedIds, pausedAt).ConfigureAwait(false);
        return true;
    }

    private static async Task JournalPauseAsync(Session session, int[] ids, DateTime utc, bool individual = false)
    {
        try
        {
            await using var scope = session.Scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
            db.Set<MigrationQueueLog>().AddRange(ids.Select(id => new MigrationQueueLog
            {
                ItemId = id, Utc = utc, Level = "Info",
                Step = individual ? "OperatorVmPaused" : "OperatorQueuePaused",
                Message = individual ? "This VM paused at a safe checkpoint. Select Resume to continue."
                    : "Migration paused at a safe checkpoint."
            }));
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            session.Logger.LogWarning(error, "Could not write pause logs for queue IDs {QueueIds}.", ids);
        }
    }

    internal static void Stop()
    {
        lock (StateLock) current?.Stop.Cancel();
    }

    internal static async Task<object> PlayAsync(IServiceScopeFactory scopes,
        IHostApplicationLifetime lifetime, ILogger logger, CancellationToken ct, int? queueId = null)
    {
        await MigrationQueueControlGate.Sync.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
            var runner = scope.ServiceProvider.GetRequiredService<IMigrationQueueRunner>();
            // A fresh Play can follow cancellation immediately, before the
            // idle background tick. Reconciliation never starts/retries jobs.
            await MigrationStoppedJobReleaseService.ReconcileAsync(db, runner, ct);
            if (MigrationAutomationQueueStageController.OperatorStopRequested)
                throw new InvalidOperationException("Queue cancellation is pending. Inspect migration recovery before running again.");
            var runnable = db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.Status == "Queued" || x.Status == "AutomationPending" || x.Status == "AutomationStaged");
            if (queueId is int singleId)
            {
                // A row Play is strictly additive. Never resume an entire
                // paused queue or fall back to accepting all pending rows.
                var state = ReadState();
                if (singleId <= 0 || state.PauseRequested || state.AcceptedIds.Contains(singleId))
                    throw new InvalidOperationException("This VM is already waiting, or the queue is paused. Refresh the queue or use the global Resume control.");
                runnable = runnable.Where(x => x.Id == singleId &&
                    (x.Status == "Queued" || x.Status == "AutomationPending") &&
                    !db.Set<MigrationNativeAttemptLease>().Any(a => a.QueueItemId == x.Id) &&
                    !db.Set<MigrationNativeExecutionLease>().Any(a => a.QueueItemId == x.Id) &&
                    !db.Set<MigrationNativeCutoverLease>().Any(a => a.QueueItemId == x.Id));
            }
            var ids = await runnable.OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                .Select(x => x.Id).ToArrayAsync(ct);
            if (queueId.HasValue && ids.Length != 1)
                throw new InvalidOperationException("This VM is no longer eligible for individual Play. Refresh the queue and inspect any recovery evidence.");
            var held = await db.Set<MigrationRunLease>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
            if (held is not null)
            {
                var tag = MigrationDistributedStopWatcher.LeaseTag(held.Token);
                if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                        x.Step == MigrationDistributedStopWatcher.RequestStep && x.DataJson == tag, ct))
                    throw new InvalidOperationException("A durable cancellation request blocks Play. Inspect migration recovery.");
            }
            Session? started = null;
            int[]? continuingAccepted = null;
            int[] addedDuringPlay = [];
            int[] resumedQueueIds = [];
            bool continuedPaused = false;
            lock (StateLock)
            {
                if (current is not null)
                {
                    if (current.Stop.IsCancellationRequested)
                        throw new InvalidOperationException("Queue cancellation is pending.");
                    if (current.LeaseToken.HasValue && held is not null && current.LeaseToken != held.Token)
                        throw new InvalidOperationException("The original queue owner changed. Inspect migration recovery before resuming.");
                    if (current.LeaseToken.HasValue && held is null &&
                        (runner.IsRunning || MigrationAutomationQueueStageController.IsRunning ||
                         MigrationQueueControlGate.NativeRunning || MigrationAutomationQueueStageController.IsNativeDispatchScheduled))
                        throw new InvalidOperationException("The queue owner is finishing or unavailable. Refresh queue state before Play.");
                    if (queueId.HasValue && (current.Resume is not null || current.Accepted.Contains(queueId.Value)))
                        throw new InvalidOperationException("The VM is already accepted or the queue is paused.");
                    addedDuringPlay = ids.Where(id => !current.Accepted.Contains(id)).ToArray();
                    current.Accepted.UnionWith(ids);
                    continuingAccepted = current.Accepted.ToArray();
                    var resume = current.Resume;
                    current.Resume = null;
                    continuedPaused = resume is not null;
                    if (continuedPaused)
                        resumedQueueIds = current.PausedQueueIds.ToArray();
                    current.PausedQueueIds.Clear();
                    resume?.TrySetResult();
                }
            }
            if (continuingAccepted is not null)
            {
                var utc = DateTime.UtcNow;
                var resumed = resumedQueueIds.ToHashSet();
                foreach (var id in addedDuringPlay.Concat(resumedQueueIds).Distinct())
                {
                    db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                    {
                        ItemId = id, Utc = utc, Level = "Info",
                        Step = continuedPaused ? "OperatorQueueResume" : "OperatorQueuePlay",
                        Message = resumed.Contains(id) ? "Operator pressed Play to resume this migration."
                            : continuedPaused ? "Operator resumed the queue and included this VM for admission."
                            : "Operator pressed Play and included this VM for admission."
                    });
                }
                var updated = await RecalculateAndJournalAsync(db,
                    continuingAccepted, continuedPaused ? "Resume Play" : "Play additions",
                    ct).ConfigureAwait(false);
                return new
                {
                    ok = true, added = addedDuringPlay.Length, resumed = continuedPaused,
                    plan = updated,
                    message = continuedPaused ? "Queue resumed; pending slots and future waves recalculated."
                        : addedDuringPlay.Length == 0 ? "No new queued VMs; queue plan refreshed."
                        : "New queued VMs accepted; future waves recalculated."
                };
            }
            if (runner.IsRunning || MigrationAutomationQueueStageController.IsRunning ||
                MigrationAutomationQueueStageController.IsNativeDispatchScheduled || MigrationQueueControlGate.NativeRunning ||
                await db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(x => x.Id == 1, ct))
                throw new InvalidOperationException("Another or interrupted migration owns execution. Inspect migration recovery.");
            if (ids.Length == 0) return new { ok = true, added = 0, message = "Nothing queued to run." };
            // Build and journal the initial provisional plan BEFORE worker
            // creation; the dispatcher makes exact immutable wave decisions
            // only after per-VM stage and source-off evidence.
            var initialPlan = await RecalculateAndJournalAsync(
                db, ids, queueId.HasValue ? "Single VM Play" : "Play", ct).ConfigureAwait(false);
            // Native ownership acquisition still repeats the retained-failure
            // and source/target checks after stopped execution retirement.
            lock (StateLock)
            {
                started = new Session(lifetime.ApplicationStopping, scopes, logger);
                started.Accepted.UnionWith(ids);
                current = started;
            }
            var session = started!;
            _ = Task.Run(() => PumpAsync(session, scopes, lifetime, logger), CancellationToken.None);
            return new { ok = true, added = ids.Length, plan = initialPlan,
                message = "Queue started; pending migration slots and clone waves calculated." };
        }
        finally { MigrationQueueControlGate.Sync.Release(); }
    }

    private static async Task PumpAsync(Session session, IServiceScopeFactory scopes,
        IHostApplicationLifetime lifetime, ILogger logger)
    {
        var ct = session.Stop.Token;
        dispatching.Value = true;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var store = services.GetRequiredService<MigrationStoreDbContext>();
                var runner = services.GetRequiredService<IMigrationQueueRunner>();
                bool hasAutomatic, hasManual, hasManualClone, pausedAtAdmission;
                await MigrationQueueControlGate.Sync.WaitAsync(ct);
                try
                {
                    // Close versus Play is serialized by this same gate. A
                    // Play at the end of a batch is never silently dropped.
                    var pending = Included(store.Db.Set<MigrationQueueItem>().AsNoTracking());
                    hasAutomatic = await pending.AnyAsync(x => x.Status == "AutomationPending" || x.Status == "AutomationStaged", ct);
                    hasManual = await pending.AnyAsync(x => x.Status == "Queued", ct);
                    hasManualClone = hasManual && await pending.AnyAsync(x => x.Status == "Queued" &&
                        (x.OutputDiskModeAtQueue == 2 || x.OutputDiskModeAtQueue == 3), ct);
                    if (!hasAutomatic && !hasManual)
                    {
                        lock (StateLock) if (ReferenceEquals(current, session)) current = null;
                        return;
                    }
                    if (await store.Db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(x => x.Id == 1, ct))
                        throw new InvalidOperationException("The previous batch retained its migration owner; recovery review is required.");
                    pausedAtAdmission = ReadState().PauseRequested;
                    if (!pausedAtAdmission)
                        lock (StateLock) session.Deferred.Clear();
                    if (!pausedAtAdmission && !hasAutomatic && !hasManualClone && !await runner.StartAsync(ct))
                    {
                        // The manual pre-lease power check can safely remove
                        // every accepted job. This is a normal empty Play,
                        // NOT a failed migration and needs no recovery.
                        hasManual = await Included(store.Db.Set<MigrationQueueItem>()
                            .AsNoTracking()).AnyAsync(x => x.Status == "Queued", ct);
                        if (hasManual)
                            throw new InvalidOperationException(
                                "Manual queue could not start while accepted jobs remain.");
                    }
                }
                finally { MigrationQueueControlGate.Sync.Release(); }
                if (!hasAutomatic && !hasManual) continue;
                if (pausedAtAdmission)
                {
                    await WaitIfPausedAsync(ct);
                    continue;
                }
                if (hasAutomatic || hasManualClone)
                {
                    var result = await new MigrationAutomationQueueStageController().StagePending(
                        store, services.GetRequiredService<NativeQcow2DatabaseRunLeaseService>(),
                        runner, scopes, lifetime,
                        services.GetRequiredService<ILogger<MigrationAutomationQueueStageController>>(), ct);
                    if (result is not ObjectResult { StatusCode: >= 200 and < 300 })
                        throw new InvalidOperationException("Automated queue admission was rejected; inspect queue recovery and server diagnostics.");
                }
                var ownedToken = await store.Db.Set<MigrationRunLease>().AsNoTracking()
                    .Where(x => x.Id == 1).Select(x => (Guid?)x.Token).SingleOrDefaultAsync(ct);
                lock (StateLock) session.LeaseToken = ownedToken;
                // Preserve the original worker tasks and durable leases until
                // they really finish. Compatible native additions join their
                // live scheduler; route changes follow at the batch boundary.
                while (runner.IsRunning || MigrationAutomationQueueStageController.IsRunning ||
                    MigrationAutomationQueueStageController.IsNativeDispatchScheduled || MigrationQueueControlGate.NativeRunning)
                    await Task.Delay(250, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            logger.LogError(error, "Migration Play session ended; existing owners and recovery evidence remain intact.");
            try
            {
                await using var failureScope = scopes.CreateAsyncScope();
                var db = failureScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog { ItemId = 0,
                    Utc = DateTime.UtcNow, Step = "QueuePlayback", Level = "Error",
                    Message = "Queue playback stopped at an admission or recovery barrier. Inspect migration recovery and server logs; no automatic retry was attempted." });
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception journalError) { logger.LogWarning(journalError, "Queue playback failure journal unavailable."); }
        }
        finally
        {
            lock (StateLock) if (ReferenceEquals(current, session)) current = null;
            session.Dispose();
        }
    }
}
