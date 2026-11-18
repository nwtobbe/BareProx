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
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Native migration coordinator. Automatic AND Manual QCOW2/RAW jobs
/// join immutable, datastore-specific ONTAP snapshot cohorts.
/// Automatic guests initiate and verify their own shutdown; Manual guests
/// must already be powered off. Only existing-VMDK reference jobs bypass
/// the snapshot cohort. Every route shares MaxParallelMigrations slots.
/// Conversion capacity is returned at a durable disks-ready checkpoint.
/// An earlier wave's guest boot/verification continues concurrently under
/// its own original attempt and is drained before batch ownership is released.
///
/// This scheduler neither creates snapshots nor authorizes cutover by
/// itself. NativeParallelQueueRunner supplies exact durable per-VM SQLite
/// ownership and the guarded stage/cutover workflow. The one-second
/// start-to-start pacer applies to every VM, including subsequent waves.
/// </summary>
public static class NativeParallelBatchCoordinator
{
    public static async Task RunAsync(
        IReadOnlyList<int> preAdmittedQueueIds,
        int maxParallelMigrations,
        Func<int, CancellationToken, Task> stageAsync,
        Func<int, CancellationToken, Task> cutoverAsync,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<int[]>>? receiveAdditional = null,
        Func<IReadOnlyList<int>, CancellationToken, Task>? prepareCutoverWave = null,
        Func<int, CancellationToken, Task>? waitForDisksReadyAsync = null,
        Func<int, CancellationToken, Task<bool>>? referencesExistingVmdks = null,
        Func<IReadOnlyList<int>, IReadOnlyList<int>, CancellationToken, Task>?
            reportPreparationProgressAsync = null,
        Func<int, bool>? preparationEnded = null,
        Func<int, Func<CancellationToken, Task>, CancellationToken, Task<bool>>? monitorPlacement = null,
        Func<int, CancellationToken, Task<int>>? datastoreKey = null,
        Action<int, Exception>? reportLateFailure = null)
    {
        ArgumentNullException.ThrowIfNull(preAdmittedQueueIds);
        ArgumentNullException.ThrowIfNull(stageAsync);
        ArgumentNullException.ThrowIfNull(cutoverAsync);
        if (preAdmittedQueueIds.Count is < 1 or > 256 ||
            preAdmittedQueueIds.Any(id => id <= 0) ||
            preAdmittedQueueIds.Distinct().Count() != preAdmittedQueueIds.Count ||
            maxParallelMigrations is < 1 or > 50)
            throw new ArgumentException(
                "Native waves require unique admitted VMs and 1–50 migration slots.");

        if (referencesExistingVmdks is not null)
        {
            await RunWithIndependentReferencesAsync(preAdmittedQueueIds, maxParallelMigrations,
                stageAsync, cutoverAsync, cancellationToken, receiveAdditional,
                prepareCutoverWave, waitForDisksReadyAsync, referencesExistingVmdks,
                reportPreparationProgressAsync, preparationEnded, monitorPlacement,
                datastoreKey, reportLateFailure).ConfigureAwait(false);
            return;
        }

        await RunWavesAsync(preAdmittedQueueIds, maxParallelMigrations, stageAsync, cutoverAsync,
            cancellationToken, receiveAdditional, prepareCutoverWave, waitForDisksReadyAsync,
            reportPreparationProgressAsync).ConfigureAwait(false);
    }

    private static async Task RunWavesAsync(
        IReadOnlyList<int> preAdmittedQueueIds, int maxParallelMigrations,
        Func<int, CancellationToken, Task>? stageAsync,
        Func<int, CancellationToken, Task> cutoverAsync, CancellationToken cancellationToken,
        Func<CancellationToken, Task<int[]>>? receiveAdditional,
        Func<IReadOnlyList<int>, CancellationToken, Task>? prepareCutoverWave,
        Func<int, CancellationToken, Task>? waitForDisksReadyAsync,
        Func<IReadOnlyList<int>, IReadOnlyList<int>, CancellationToken, Task>?
            reportPreparationProgressAsync)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var pacer = new NativeMigrationStartPacer();
        var pending = new Queue<int>(preAdmittedQueueIds);
        var seen = preAdmittedQueueIds.ToHashSet();
        // Keep all original first-boot/verification workers alive and observed.
        // A disk-ready slot is not a completed VM or a releasable batch lease.
        var inFlight = new List<Task>();

        try
        {
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                await MigrationQueuePlayback.WaitIfPausedAsync(linked.Token).ConfigureAwait(false);

                // The mixed queue supplies one slot-backed, prepared cohort at a time.
                // Other callers supply pending VMs for the fixed-size preparation path.
                if (receiveAdditional is not null)
                {
                    var additional = await receiveAdditional(linked.Token).ConfigureAwait(false);
                    foreach (var id in additional)
                    {
                        if (id <= 0 || !seen.Add(id) || seen.Count > 256)
                            throw new InvalidOperationException(
                                "Invalid additional native wave membership.");
                        pending.Enqueue(id);
                    }
                }
                if (pending.Count == 0)
                {
                    // Once the last queued wave reaches disks-ready, its QGA and
                    // guest verification tasks may still be active. Keep polling
                    // the original Play session for later accepted native VMs
                    // while these owned workers exist: a Play during first boot
                    // must not be missed merely because pending was temporarily
                    // empty. Never keep the singleton batch lease idle forever.
                    if (receiveAdditional is not null &&
                        inFlight.Any(task => !task.IsCompleted))
                    {
                        await Task.WhenAny(Task.WhenAll(inFlight),
                            Task.Delay(TimeSpan.FromSeconds(1), linked.Token))
                            .ConfigureAwait(false);
                        linked.Token.ThrowIfCancellationRequested();
                        continue;
                    }
                    // Do not cancel the whole batch just because a previous
                    // independently owned VM exited with a retained failure.
                    foreach (var task in inFlight)
                    {
                        try { await task.ConfigureAwait(false); }
                        catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
                        catch (Exception) { /* Worker owns its durable failure receipt. */ }
                    }
                    // One final read closes the gap between last worker exit and
                    // the next Play. If new native items arrived, the next loop
                    // receives them; newly accepted manual jobs are handed to
                    // MigrationQueuePlayback after the NativeBatch lease exits.
                    if (receiveAdditional is not null)
                    {
                        var additional = await receiveAdditional(linked.Token).ConfigureAwait(false);
                        foreach (var id in additional)
                        {
                            if (id <= 0 || !seen.Add(id) || seen.Count > 256)
                                throw new InvalidOperationException(
                                    "Invalid additional native wave membership.");
                            pending.Enqueue(id);
                        }
                        if (pending.Count != 0) continue;
                    }
                    return;
                }
                // Guest verification has its own bounded overlap. The next wave
                // may start while prior QGA/OS/network checks are still running,
                // but never permit 256 unbounded post-boot processes.
                if (waitForDisksReadyAsync is not null)
                {
                    // The disk-conversion limit must not indirectly cap unrelated
                    // first-boot waiters. Bound detached guest verifications
                    // separately (at most 50 owned workers) without allowing
                    // a hung earlier Windows QGA probe to consume disk slots.
                    const int maximumOutstanding = 50;
                    while (inFlight.Count(task => !task.IsCompleted) >= maximumOutstanding)
                    {
                        var executing = inFlight.Where(task => !task.IsCompleted).ToArray();
                        await Task.WhenAny(executing).WaitAsync(linked.Token).ConfigureAwait(false);
                        linked.Token.ThrowIfCancellationRequested();
                    }
                    // Read faults before removing tasks. Per-VM failures have
                    // their own terminal/recovery evidence and must not poison
                    // the following independent wave.
                    var exited = inFlight.Where(task => task.IsCompleted).ToArray();
                    foreach (var task in exited)
                    {
                        try { await task.ConfigureAwait(false); }
                        catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
                        catch (Exception) { /* Original per-VM worker retains recovery evidence. */ }
                    }
                    inFlight.RemoveAll(task => task.IsCompleted);
                }

                var wave = new List<int>(maxParallelMigrations);
                while (wave.Count < maxParallelMigrations && pending.Count != 0)
                    wave.Add(pending.Dequeue());

                if (stageAsync is not null)
                    await PrepareFixedWaveAsync(wave, stageAsync, pacer, linked,
                        reportPreparationProgressAsync).ConfigureAwait(false);

                // Only surviving prepared members are passed to the per-volume
                // storage planner by the execution adapter.
                await MigrationQueuePlayback.WaitIfPausedAsync(linked.Token).ConfigureAwait(false);
                if (prepareCutoverWave is not null)
                    await prepareCutoverWave(wave, linked.Token).ConfigureAwait(false);
                var conversions = new List<Task>(wave.Count);
                Exception? conversionFailure = null;
                try
                {
                    foreach (var id in wave)
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        // Per-VM execution is already guarded by the original
                        // worker and recovery ledger. Do not cancel other VMs
                        // when one post-disk guest verification ends in error.
                        conversions.Add(cutoverAsync(id, linked.Token));
                    }
                    if (waitForDisksReadyAsync is null)
                        await Task.WhenAll(conversions).ConfigureAwait(false);
                    else
                        await Task.WhenAll(wave.Select(id => waitForDisksReadyAsync(id, linked.Token)))
                            .ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    conversionFailure = error;
                    linked.Cancel();
                }
                if (waitForDisksReadyAsync is null || conversionFailure is not null)
                {
                    try { await Task.WhenAll(conversions).ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        if (conversionFailure is null ||
                            conversionFailure is OperationCanceledException &&
                            error is not OperationCanceledException)
                            conversionFailure = error;
                    }
                }
                if (conversionFailure is not null)
                {
                    ExceptionDispatchInfo.Capture(conversionFailure).Throw();
                    throw new InvalidOperationException("Unreachable cutover failure.");
                }
                inFlight.AddRange(conversions);
                // The next wave can cut over once this wave has released its disk
                // slots. Prior workers continue boot and guest verification.
            }
        }
        catch
        {
            // A preparation/plan failure must drain older cutovers before
            // their shared slot gates or original worker scopes are disposed.
            linked.Cancel();
            try { await Task.WhenAll(inFlight).ConfigureAwait(false); }
            catch (Exception) { /* Preserve the error that stopped scheduling. */ }
            throw;
        }
    }

    private static async Task PrepareFixedWaveAsync(
        IReadOnlyList<int> wave, Func<int, CancellationToken, Task> stageAsync,
        NativeMigrationStartPacer pacer, CancellationTokenSource linked,
        Func<IReadOnlyList<int>, IReadOnlyList<int>, CancellationToken, Task>?
            reportPreparationProgressAsync)
    {
        var stages = new List<Task>(wave.Count);
        // Display-only checkpoint accounting. A settled stage is NOT a
        // verified powered-off source, a cutover claim or a frozen roster.
        // The reporter filters failed members and must never gate a VM.
        var staged = new HashSet<int>();
        using var stageProgressGate = new SemaphoreSlim(1, 1);
        async Task ObserveStageAsync(int queueId, Task original)
        {
            try { await original.ConfigureAwait(false); }
            finally
            {
                if (reportPreparationProgressAsync is not null &&
                    !linked.IsCancellationRequested)
                {
                    try
                    {
                        await stageProgressGate.WaitAsync(linked.Token).ConfigureAwait(false);
                        try
                        {
                            staged.Add(queueId);
                            await reportPreparationProgressAsync(wave, staged.ToArray(),
                                linked.Token).ConfigureAwait(false);
                        }
                        finally { stageProgressGate.Release(); }
                    }
                    catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
                    catch (Exception) { /* UI-only reporting cannot change the original worker outcome. */ }
                }
            }
        }
        Exception? stageFailure = null;
        try
        {
            foreach (var id in wave)
            {
                linked.Token.ThrowIfCancellationRequested();
                await MigrationQueuePlayback.WaitIfPausedAsync(linked.Token)
                    .ConfigureAwait(false);
                // Do not hold the start pacer while GuestPrep executes.
                var task = await pacer.StartAsync(
                    () => stageAsync(id, linked.Token), linked.Token)
                    .ConfigureAwait(false);
                stages.Add(WatchAsync(ObserveStageAsync(id, task), linked));
            }
            await Task.WhenAll(stages).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            stageFailure = error;
            linked.Cancel();
        }
        // Even after a failed launch, every stage that started must exit
        // before anyone may release the frozen native batch owner.
        try { await Task.WhenAll(stages).ConfigureAwait(false); }
        catch (Exception error)
        {
            if (stageFailure is null ||
                stageFailure is OperationCanceledException &&
                error is not OperationCanceledException)
                stageFailure = error;
        }
        if (stageFailure is not null)
        {
            ExceptionDispatchInfo.Capture(stageFailure).Throw();
            throw new InvalidOperationException("Unreachable stage failure.");
        }
    }

    // Manual and Automatic clones share FIFO slot admission. VMDK references
    // can release slots for clones while the preparation roster is still open.
    // Each datastore closes its own preparation roster and can convert
    // independently. Physical-volume ownership remains with the snapshot planner.
    private static async Task RunWithIndependentReferencesAsync(
        IReadOnlyList<int> ids, int limit,
        Func<int, CancellationToken, Task> stage,
        Func<int, CancellationToken, Task> cutover, CancellationToken ct,
        Func<CancellationToken, Task<int[]>>? receive,
        Func<IReadOnlyList<int>, CancellationToken, Task>? prepareWave,
        Func<int, CancellationToken, Task>? disksReady,
        Func<int, CancellationToken, Task<bool>> isReference,
        Func<IReadOnlyList<int>, IReadOnlyList<int>, CancellationToken, Task>?
            reportPreparationProgressAsync, Func<int, bool>? preparationEnded,
        Func<int, Func<CancellationToken, Task>, CancellationToken, Task<bool>>? monitorPlacement,
        Func<int, CancellationToken, Task<int>>? datastoreKey,
        Action<int, Exception>? reportLateFailure)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var capacity = new SemaphoreSlim(limit, limit);
        using var workerCapacity = new SemaphoreSlim(50, 50);
        using var pacer = new NativeMigrationStartPacer();
        var diskOwners = new System.Collections.Concurrent.ConcurrentDictionary<int, byte>();
        var workerOwners = new System.Collections.Concurrent.ConcurrentDictionary<int, byte>();
        var preparations = new System.Collections.Concurrent.ConcurrentDictionary<int, Task>();
        var references = new System.Collections.Concurrent.ConcurrentDictionary<int, Task>();
        var waveGate = new object();
        var openWave = new List<int>();
        // Immutable key assigned before a clone can acquire a slot. All
        // reads/writes occur under waveGate, including Pause/Resume rejoin.
        var datastoreById = new Dictionary<int, int>();
        var convertingDatastores = new HashSet<int>();
        var activeWaves = new List<Task>();
        var preparedClones = new Dictionary<int, TaskCompletionSource>();
        var parkedSlots = new HashSet<int>();
        var deferredClones = new HashSet<int>();
        int clonesWaitingForSlot = 0;
        var waveChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ExceptionDispatchInfo? cloneStageFailure = null;
        ExceptionDispatchInfo? waveFailure = null;
        var seen = new HashSet<int>();
        // The single admission pump preserves FIFO order for slot acquisition.
        // Guest Prep runs concurrently after each slot has been assigned.
        Task launchTail = Task.CompletedTask;
        CancellationTokenSource? pumpStop = null;
        Task pump = Task.CompletedTask;
        void ReleaseDisk(int id)
        {
            if (diskOwners.TryRemove(id, out _)) capacity.Release();
        }
        void ReleaseWorker(int id)
        {
            ReleaseDisk(id);
            if (workerOwners.TryRemove(id, out _)) workerCapacity.Release();
        }
        void SignalWaveChange()
        {
            waveChanged.TrySetResult();
            waveChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        int[] ParkedQueueIds()
        {
            lock (waveGate) return parkedSlots.ToArray();
        }
        Func<CancellationToken, Task>? Park(int id, bool reference)
        {
            lock (waveGate)
            {
                if (!diskOwners.ContainsKey(id)) return null;
                // A frozen clone stays in its cohort until disk-ready or
                // terminal handoff. Only an open cohort can accept changes.
                if (!reference && !openWave.Remove(id)) return null;
                preparedClones.Remove(id, out var placement);
                if (!reference) deferredClones.Add(id);
                parkedSlots.Add(id);
                ReleaseDisk(id);
                SignalWaveChange();
                return token => RejoinAsync(id, reference, placement, token);
            }
        }
        async Task RejoinAsync(int id, bool reference, TaskCompletionSource? placement, CancellationToken token)
        {
            using var slotWaiter = MigrationQueuePlayback.RegisterSlotWaiter(id);
            using var progress = MigrationWaitProgress.Start(id, "Waiting for a migration slot after Resume");
            while (true)
            {
                var (_, resume) = MigrationQueuePlayback.ObserveParkedVmPause(id);
                if (resume is not null)
                {
                    await resume.WaitAsync(token).ConfigureAwait(false);
                    continue;
                }
                await capacity.WaitAsync(token).ConfigureAwait(false);
                lock (waveGate)
                {
                    if (MigrationQueuePlayback.ObserveParkedVmPause(id).Resume is null)
                    {
                        if (!diskOwners.TryAdd(id, 0))
                        {
                            capacity.Release();
                            throw new InvalidOperationException("Duplicate resumed migration disk slot.");
                        }
                        parkedSlots.Remove(id);
                        if (!reference)
                        {
                            deferredClones.Remove(id);
                            openWave.Add(id);
                            if (placement is not null) preparedClones.Add(id, placement);
                            SignalWaveChange();
                        }
                        return;
                    }
                }
                capacity.Release();
            }
        }
        async Task WaitForWavePlacementAsync(int id, TaskCompletionSource placement, CancellationToken token)
        {
            try
            {
                while (true)
                {
                    Task changed;
                    Task? resume;
                    Func<CancellationToken, Task>? rejoin = null;
                    lock (waveGate)
                    {
                        if (placement.Task.IsCompleted) return;
                        (changed, resume) = MigrationQueuePlayback.ObserveParkedVmPause(id);
                        if (resume is not null) rejoin = Park(id, reference: false);
                    }
                    if (rejoin is null)
                    {
                        await Task.WhenAny(placement.Task, changed).WaitAsync(token).ConfigureAwait(false);
                        continue;
                    }
                    using (MigrationWaitProgress.Start(id, "VM paused at a safe checkpoint · waiting for Resume"))
                    {
                        await MigrationQueuePlayback.JournalVmPauseAsync(id).ConfigureAwait(false);
                        await resume!.WaitAsync(token).ConfigureAwait(false);
                    }
                    await rejoin(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                lock (waveGate)
                {
                    // The original cutover owns terminal handling if the
                    // scheduler already froze this member into a cohort.
                    if (placement.Task.IsCompleted) return;
                    openWave.Remove(id);
                    preparedClones.Remove(id);
                    // Keep the batch alive until terminal handling settles.
                    deferredClones.Add(id);
                    SignalWaveChange();
                }
                throw;
            }
        }
        async Task Prepare(int id, bool reference, Task predecessor, TaskCompletionSource launched)
        {
            try
            {
                await predecessor.WaitAsync(stop.Token).ConfigureAwait(false);
                await workerCapacity.WaitAsync(stop.Token).ConfigureAwait(false);
                if (!workerOwners.TryAdd(id, 0))
                {
                    workerCapacity.Release();
                    throw new InvalidOperationException("Duplicate original migration worker.");
                }
                await capacity.WaitAsync(stop.Token).ConfigureAwait(false);
                if (!diskOwners.TryAdd(id, 0))
                {
                    capacity.Release();
                    throw new InvalidOperationException("Duplicate migration disk slot.");
                }
                await MigrationQueuePlayback.WaitIfPausedAsync(stop.Token).ConfigureAwait(false);
                using var waveWaiter = reference ? null : MigrationQueuePlayback.RegisterWaveWaiter(id);
                if (!reference)
                {
                    lock (waveGate)
                    {
                        clonesWaitingForSlot--;
                        openWave.Add(id);
                        SignalWaveChange();
                    }
                }

                var launch = pacer.StartAsync(
                    () => MigrationQueuePlayback.WithParkObserverAsync(id,
                        key => Park(key, reference), ParkedQueueIds, () => stage(id, stop.Token)), stop.Token);
                launched.TrySetResult();
                var preparation = await launch.ConfigureAwait(false);
                await preparation.ConfigureAwait(false);
                if (!reference)
                {
                    var placement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    bool placed = false;
                    if (preparationEnded?.Invoke(id) != true)
                    {
                        lock (waveGate)
                        {
                            preparedClones.Add(id, placement);
                            SignalWaveChange();
                        }
                        if (monitorPlacement is null)
                        {
                            await WaitForWavePlacementAsync(id, placement, stop.Token).ConfigureAwait(false);
                            placed = true;
                        }
                        else
                        {
                            placed = await monitorPlacement(id,
                                token => WaitForWavePlacementAsync(id, placement, token), stop.Token)
                                .ConfigureAwait(false);
                        }
                    }
                    if (!placed)
                    {
                        lock (waveGate)
                        {
                            openWave.Remove(id);
                            deferredClones.Remove(id);
                            parkedSlots.Remove(id);
                            ReleaseWorker(id);
                            SignalWaveChange();
                        }
                    }
                }
            }
            catch (Exception error)
            {
                if (!reference && !stop.IsCancellationRequested)
                {
                    Interlocked.CompareExchange(ref cloneStageFailure,
                        ExceptionDispatchInfo.Capture(error), null);
                    stop.Cancel();
                }
                ReleaseWorker(id);
                throw;
            }
            finally { launched.TrySetResult(); }
        }
        async Task Convert(int id, CancellationToken token)
        {
            try { await cutover(id, token).ConfigureAwait(false); }
            finally { ReleaseWorker(id); }
        }
        async Task Reference(int id, Task preparation)
        {
            try
            {
                await preparation.ConfigureAwait(false);
                await MigrationQueuePlayback.WaitIfPausedAsync(stop.Token).ConfigureAwait(false);
                var conversion = MigrationQueuePlayback.WithParkObserverAsync(id,
                    key => Park(key, reference: true), ParkedQueueIds, () => cutover(id, stop.Token));
                if (disksReady is not null)
                {
                    var ready = disksReady(id, stop.Token);
                    var first = await Task.WhenAny(conversion, ready).ConfigureAwait(false);
                    if (first == conversion) await conversion.ConfigureAwait(false);
                    await ready.ConfigureAwait(false);
                    ReleaseDisk(id);
                }
                await conversion.ConfigureAwait(false);
            }
            finally
            {
                lock (waveGate) parkedSlots.Remove(id);
                ReleaseWorker(id);
            }
        }
        async Task RegisterAsync(int[] admitted)
        {
            foreach (int id in admitted)
            {
                stop.Token.ThrowIfCancellationRequested();
                if (id <= 0 || !seen.Add(id) || seen.Count > 256)
                    throw new InvalidOperationException("Invalid additional native membership.");
                bool reference = await isReference(id, stop.Token).ConfigureAwait(false);
                var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!reference)
                {
                    int key = datastoreKey is null ? 0 :
                        await datastoreKey(id, stop.Token).ConfigureAwait(false);
                    if (datastoreKey is not null && key <= 0)
                        throw new InvalidOperationException("QCOW2/RAW requires an exact pinned datastore wave key.");
                    lock (waveGate)
                    {
                        datastoreById.Add(id, key);
                        clonesWaitingForSlot++;
                        SignalWaveChange();
                    }
                }
                Task preparation = Prepare(id, reference, launchTail, launched);
                launchTail = launched.Task;
                if (!preparations.TryAdd(id, preparation))
                    throw new InvalidOperationException("Duplicate original preparation task.");
                if (reference)
                {
                    if (!references.TryAdd(id, Reference(id, preparation)))
                        throw new InvalidOperationException("Duplicate original reference worker.");
                }
            }
        }
        bool HasCloneWork()
        {
            lock (waveGate)
                return openWave.Count != 0 || clonesWaitingForSlot != 0 ||
                    deferredClones.Count != 0;
        }
        async Task RunClosedWaveAsync(int key, int[] wave)
        {
            var conversions = new List<Task>(wave.Length);
            var checkpoints = new List<Task>(wave.Length);
            // Observe the original disk checkpoint independently of the
            // conversion task. Only failure before that checkpoint is a
            // scheduler failure; post-disk guest verification belongs to
            // the per-VM worker and its durable recovery receipt.
            async Task ObserveConversionAsync(int id, Task? ready)
            {
                try { await Convert(id, stop.Token).ConfigureAwait(false); }
                catch (Exception error) when (ready?.IsCompletedSuccessfully == true &&
                    !stop.IsCancellationRequested)
                {
                    reportLateFailure?.Invoke(id, error);
                }
                catch (Exception error)
                {
                    if (!stop.IsCancellationRequested)
                        Interlocked.CompareExchange(ref waveFailure, ExceptionDispatchInfo.Capture(error), null);
                    stop.Cancel();
                    throw;
                }
            }
            async Task ObserveCheckpointAsync(int id, Task? ready, Task conversion)
            {
                try
                {
                    if (ready is null)
                    {
                        await conversion.ConfigureAwait(false);
                        return;
                    }
                    var first = await Task.WhenAny(ready, conversion).ConfigureAwait(false);
                    if (first == conversion)
                        await conversion.ConfigureAwait(false);
                    await ready.ConfigureAwait(false);
                    ReleaseDisk(id);
                }
                catch (Exception error)
                {
                    if (!stop.IsCancellationRequested)
                        Interlocked.CompareExchange(ref waveFailure, ExceptionDispatchInfo.Capture(error), null);
                    stop.Cancel();
                    throw;
                }
            }
            try
            {
                await MigrationQueuePlayback.WaitIfPausedAsync(stop.Token).ConfigureAwait(false);
                if (prepareWave is not null)
                    await prepareWave(wave, stop.Token).ConfigureAwait(false);
                // Launch the whole immutable cohort before waiting for any
                // member; every source must be able to reach its snapshot barrier.
                foreach (int id in wave)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var ready = disksReady?.Invoke(id, stop.Token);
                    var conversion = ObserveConversionAsync(id, ready);
                    conversions.Add(conversion);
                    checkpoints.Add(ObserveCheckpointAsync(id, ready, conversion));
                }
                await Task.WhenAll(checkpoints).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (!stop.IsCancellationRequested)
                    Interlocked.CompareExchange(ref waveFailure, ExceptionDispatchInfo.Capture(error), null);
                stop.Cancel();
                throw;
            }
            finally
            {
                // Only this datastore's disk-ready boundary blocks its next
                // cohort. Post-boot verification remains independently owned.
                lock (waveGate)
                {
                    convertingDatastores.Remove(key);
                    SignalWaveChange();
                }
                try { await Task.WhenAll(conversions.Concat(checkpoints)).ConfigureAwait(false); }
                catch (Exception) when (stop.IsCancellationRequested)
                { /* The initiating failure is retained and all tasks are observed. */ }
            }
        }

        (int[] Wave, int[] Prepared, (int Key, int[] Members)[] Closed, Task Changed) TakePreparedWaves()
        {
            lock (waveGate)
            {
                var (pauseChanged, eligible) = MigrationQueuePlayback.ObserveWaveMembers(openWave);
                var prepared = eligible.Where(preparedClones.ContainsKey).ToArray();
                var closed = eligible.GroupBy(id => datastoreById[id])
                    .Where(group => !convertingDatastores.Contains(group.Key) &&
                        group.All(preparedClones.ContainsKey))
                    .Select(group => (Key: group.Key, Members: group.ToArray())).ToArray();
                foreach (var cohort in closed)
                {
                    convertingDatastores.Add(cohort.Key);
                    foreach (int id in cohort.Members)
                    {
                        var placement = preparedClones[id];
                        openWave.Remove(id);
                        preparedClones.Remove(id);
                        placement.TrySetResult();
                    }
                }
                return (eligible, prepared, closed, Task.WhenAny(waveChanged.Task, pauseChanged));
            }
        }
        async Task PumpAsync(CancellationToken pausePump)
        {
            try
            {
                while (!pausePump.IsCancellationRequested)
                {
                    // The pause token stops only polling, never an admission
                    // already in progress. Register all returned original IDs
                    // before the pump exits so a durable admission is not lost.
                    await RegisterAsync(await receive!(stop.Token).ConfigureAwait(false)).ConfigureAwait(false);
                    try { await Task.Delay(TimeSpan.FromSeconds(1), pausePump).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (pausePump.IsCancellationRequested) { break; }
                }
            }
            catch { stop.Cancel(); throw; }
        }
        void StartPump()
        {
            if (receive is null) return;
            pumpStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            pump = PumpAsync(pumpStop.Token);
        }
        async Task StopPumpAsync()
        {
            pumpStop?.Cancel();
            try { await pump.ConfigureAwait(false); }
            finally { pumpStop?.Dispose(); pumpStop = null; }
        }
        try
        {
            await RegisterAsync(ids.ToArray()).ConfigureAwait(false);
            StartPump();
            int[]? lastWave = null;
            int[]? lastPrepared = null;
            while (true)
            {
                if (pump.IsFaulted) await pump.ConfigureAwait(false);
                Volatile.Read(ref waveFailure)?.Throw();
                stop.Token.ThrowIfCancellationRequested();
                await MigrationQueuePlayback.WaitIfPausedAsync(stop.Token).ConfigureAwait(false);
                var state = TakePreparedWaves();
                if (reportPreparationProgressAsync is not null &&
                    (lastWave is null || lastPrepared is null ||
                     !state.Wave.SequenceEqual(lastWave) || !state.Prepared.SequenceEqual(lastPrepared)))
                {
                    try { await reportPreparationProgressAsync(state.Wave, state.Prepared, stop.Token).ConfigureAwait(false); }
                    catch (Exception) when (!stop.IsCancellationRequested)
                    { /* UI-only reporting cannot stop cutover. */ }
                    lastWave = state.Wave;
                    lastPrepared = state.Prepared;
                }
                foreach (var cohort in state.Closed)
                    activeWaves.Add(RunClosedWaveAsync(cohort.Key, cohort.Members));

                // Observe and retire finished cohort tasks. Disk-ready releases
                // slots without waiting for other datastores or guest verification.
                foreach (var finished in activeWaves.Where(x => x.IsCompleted).ToArray())
                {
                    await finished.ConfigureAwait(false);
                    activeWaves.Remove(finished);
                }
                if (state.Closed.Length != 0) continue;
                if (HasCloneWork() || activeWaves.Count != 0 || references.Values.Any(x => !x.IsCompleted))
                {
                    // The signal covers preparation, Resume and cohort release.
                    // Bounded polling also observes reference/verification exit.
                    await Task.WhenAny(state.Changed,
                        Task.Delay(TimeSpan.FromMilliseconds(250), stop.Token)).ConfigureAwait(false);
                    continue;
                }
                // A poll already in progress may admit additional original IDs.
                // Drain that poll before declaring the singleton batch complete.
                await StopPumpAsync().ConfigureAwait(false);
                if (HasCloneWork() || references.Values.Any(x => !x.IsCompleted))
                {
                    StartPump();
                    continue;
                }
                break;
            }
            foreach (var task in references.Values)
            {
                try { await task.ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                catch (Exception) { /* Original worker records retained per-VM failure. */ }
            }
        }
        catch
        {
            if (pump.IsFaulted) await pump.ConfigureAwait(false);
            Volatile.Read(ref cloneStageFailure)?.Throw();
            Volatile.Read(ref waveFailure)?.Throw();
            throw;
        }
        finally
        {
            stop.Cancel();
            try { await StopPumpAsync().ConfigureAwait(false); }
            catch (Exception) { /* Original failure is authoritative; continue draining. */ }
            // Keep the start pacer and capacity gates alive until every cached
            // stage and reference delegate has exited. The outer adapter then
            // drains the underlying original VM workers/scoped connections.
            foreach (var task in preparations.Values.Concat(references.Values).Concat(activeWaves))
            {
                try { await task.ConfigureAwait(false); }
                catch (Exception) { /* Original worker/recovery evidence retained. */ }
            }
        }
    }

    private static async Task WatchAsync(Task task, CancellationTokenSource stop)
    {
        try { await task.ConfigureAwait(false); }
        catch
        {
            stop.Cancel();
            throw;
        }
    }
}

