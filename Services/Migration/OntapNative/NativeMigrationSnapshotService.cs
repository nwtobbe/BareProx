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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>Common migration snapshot boundary for safety, per-VM and shared-wave
/// snapshots. Readiness never authorizes a write: the original caller must repeat
/// its source/owner proofs and preserve its own exact identity and durable receipt.
/// Only a definitive ONTAP clone-busy rejection permits another submission.</summary>
internal sealed class NativeMigrationSnapshotService
{
    internal enum WaitReason { SisCloneOwners, FileSplits, RejectedCreation }
    internal sealed record WaitStatus(WaitReason Reason, int Count, long Bytes, TimeSpan? Eta);
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    internal NativeMigrationSnapshotService() : this((time, ct) => Task.Delay(time, ct)) { }
    internal NativeMigrationSnapshotService(Func<TimeSpan, CancellationToken, Task> delay) =>
        this.delay = delay ?? throw new ArgumentNullException(nameof(delay));

    internal async Task WaitUntilReadyAsync(HttpClient ontap, Guid volume,
        Func<WaitStatus, CancellationToken, Task> report, CancellationToken ct,
        Func<CancellationToken, Task>? priorWave = null,
        Action<string>? stage = null, bool retryReads = false,
        IReadOnlyList<int>? queueIds = null)
    {
        ArgumentNullException.ThrowIfNull(ontap);
        ArgumentNullException.ThrowIfNull(report);
        if (volume == Guid.Empty) throw new ArgumentException("An exact ONTAP volume UUID is required.");
        using var wait = queueIds is null
            ? MigrationWaitProgress.Start("Checking ONTAP snapshot prerequisites")
            : MigrationWaitProgress.Start(queueIds, "Checking ONTAP snapshot prerequisites");
        void Describe(string description)
        {
            wait.Describe(description);
            stage?.Invoke(description);
        }
        // A split or prior-wave wait can outlive the first ownership observation.
        // Repeat the complete boundary after such a wait before declaring ready.
        bool repeat;
        do
        {
            repeat = false;
            Describe("Checking ONTAP SIS Clone dependencies");
            await NativeOntapSnapshotSplitWait.WaitForSisCloneOwnersClearAsync(ontap, volume,
                (count, token) => report(new(WaitReason.SisCloneOwners, count, 0, null), token), ct, delay, retryReads);
            if (priorWave is not null)
            {
                Describe("Checking previous wave snapshot cleanup");
                await priorWave(ct);
            }
            Describe("Checking ONTAP file clone splits");
            repeat = await NativeOntapSnapshotSplitWait.WaitForClearAsync(ontap, volume,
                (count, bytes, eta, token) => report(new(WaitReason.FileSplits, count, bytes, eta), token), ct, delay, retryReads);
            // Always refresh SIS owners after the potentially long prior-wave gate.
            if (!repeat)
            {
                Describe("Rechecking ONTAP SIS Clone dependencies");
                await NativeOntapSnapshotSplitWait.WaitForSisCloneOwnersClearAsync(ontap, volume,
                    (count, token) => { repeat = true; return report(new(WaitReason.SisCloneOwners, count, 0, null), token); }, ct, delay, retryReads);
            }
        } while (repeat);
    }

    internal async Task<T> CreateAsync<T>(HttpClient ontap, Guid volume,
        Func<CancellationToken, Task<T>> authorizedCreateAndVerify,
        Func<WaitStatus, CancellationToken, Task> report, CancellationToken ct,
        TimeSpan? activeTimeout = null, Func<CancellationToken, Task>? priorWave = null,
        Action<string>? stage = null, bool retryReads = false,
        IReadOnlyList<int>? queueIds = null)
    {
        ArgumentNullException.ThrowIfNull(authorizedCreateAndVerify);
        if (activeTimeout.HasValue && activeTimeout.Value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(activeTimeout));
        var activeTime = new System.Diagnostics.Stopwatch();
        using var wait = queueIds is null
            ? MigrationWaitProgress.Start("Waiting for ONTAP snapshot creation")
            : MigrationWaitProgress.Start(queueIds, "Waiting for ONTAP snapshot creation");
        while (true)
        {
            // Infrastructure waits do not spend the active cutover budget.
            // Caller cancellation remains effective through all waits.
            wait.Set("Waiting for ONTAP snapshot prerequisites", null);
            await WaitUntilReadyAsync(ontap, volume, report, ct, priorWave, stage, retryReads, queueIds);
            using var scope = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (activeTimeout.HasValue)
            {
                var remaining = activeTimeout.Value - activeTime.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("Migration snapshot active timeout expired.");
                scope.CancelAfter(remaining);
                wait.Set("Waiting for ONTAP snapshot creation and verification", remaining,
                    "Stops snapshot creation for review");
            }
            bool rejected = false;
            activeTime.Start();
            try
            {
                scope.Token.ThrowIfCancellationRequested();
                return await authorizedCreateAndVerify(scope.Token);
            }
            catch (NativeOntapSnapshotCloneBusyRejectedException) { rejected = true; }
            catch (OperationCanceledException error) when (!ct.IsCancellationRequested && scope.IsCancellationRequested)
            {
                throw new TimeoutException($"ONTAP snapshot active timeout expired on volume {volume:D}; no automatic replay is permitted.", error);
            }
            finally { activeTime.Stop(); }
            if (rejected)
            {
                wait.Set("Waiting for ONTAP clone dependencies before retrying the rejected snapshot request", null);
                ct.ThrowIfCancellationRequested();
                await report(new(WaitReason.RejectedCreation, 0, 0, null), ct);
                await delay(NativeOntapSnapshotSplitWait.PollInterval, ct);
            }
        }
    }
}
