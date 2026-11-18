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

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Internal evidence collector, never an ownership credential. Async flow
/// propagates this collector to independent disk tasks; authorizations remain
/// explicit database checks. A sealed collector rejects new clone POSTs.
/// </summary>
internal sealed class NativeCloneExecutionWitness(int vmid, Guid attempt)
{
    private readonly int _vmid = vmid;
    private readonly Guid _attempt = attempt;
    private static readonly AsyncLocal<NativeCloneExecutionWitness?> Current = new();
    private readonly object sync = new();
    private readonly ConcurrentQueue<Job> jobs = new();
    private readonly ConcurrentQueue<Job> cleanupJobs = new();
    private int unknownCleanupOutcomes;
    private int active, completed, failed;
    private bool sealedRun;
    private NativeSharedSnapshotSource? sharedSource;
    internal sealed record Job(Guid Volume, Guid? JobId, string Source, string Destination);

    internal IDisposable Enter()
    {
        if (Current.Value is not null) throw new InvalidOperationException("Nested clone execution witness.");
        Current.Value = this;
        return new Scope(() => Current.Value = null);
    }

    /// <summary>
    /// Bind a shared snapshot only after its runtime permit has passed durable
    /// ownership, source-off and exact-wave validation. The clone witness
    /// remains an evidence collector, NOT a second authorization credential.
    /// A worker must not silently accept another VM's snapshot from its wave.
    /// </summary>
    internal static IDisposable BindSharedSnapshot(
        int queueId, int vmid, Guid attempt, NativeSharedSnapshotSource permit)
    {
        ArgumentNullException.ThrowIfNull(permit);
        var witness = Current.Value ??
            throw new InvalidOperationException(
                "Shared native snapshot clone requires the original live worker witness.");
        lock (witness.sync)
        {
            if (witness.sealedRun || witness.sharedSource is not null ||
                witness._vmid != vmid || witness._attempt != attempt ||
                !permit.BelongsToAttempt(queueId, vmid, attempt))
                throw new InvalidOperationException(
                    "Shared clone source cannot be bound to another native VM or attempt.");
            witness.sharedSource = permit;
        }
        return new Scope(() =>
        {
            lock (witness.sync)
            {
                if (!ReferenceEquals(witness.sharedSource, permit))
                    throw new InvalidOperationException(
                        "Native shared snapshot witness scope changed unexpectedly.");
                witness.sharedSource = null;
            }
        });
    }

    internal static Operation? Begin(Guid volume, string source, string destination)
    {
        var witness = Current.Value;
        if (witness is null) return null; // Existing standalone/manual/legacy path.
        lock (witness.sync)
        {
            var permit = witness.sharedSource;
            var prefix = permit is null
                ? $"./.snapshot/bareprox-cutover-{witness._vmid}-{witness._attempt:N}/"
                : "./.snapshot/" + permit.Receipt.Name + "/";
            if (witness.sealedRun || volume == Guid.Empty ||
                (permit is not null && volume != permit.Receipt.VolumeUuid) ||
                !source.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidOperationException("Clone does not belong to this live native VM attempt.");
            witness.active++;
        }
        return new Operation(witness, volume, source, destination);
    }

    // Disks-ready is the last permitted ONTAP clone submission for this
    // original VM attempt. Seal the in-memory witness while guest first boot
    // continues, preventing later clone POSTs from borrowing the snapshot.
    // Success is checked again by ONTAP before cleanup authorizes DELETE.
    internal Job[] SealAfterDisksReady()
    {
        lock (sync)
        {
            if (sealedRun || active != 0 || failed != 0 ||
                unknownCleanupOutcomes != 0 ||
                completed != jobs.Count || cleanupJobs.Count != jobs.Count)
                throw new InvalidOperationException(
                    "Disk-ready clone witness has active, failed or unknown ONTAP operations; snapshot retained.");
            sealedRun = true;
            return jobs.ToArray();
        }
    }

    internal Job[] SealAfterWorkerExit()
    {
        lock (sync)
        {
            sealedRun = true;
            if (active != 0 || failed != 0 || completed != jobs.Count)
                throw new InvalidOperationException("Native clone operations have not all completed successfully; retain ownership.");
            return jobs.ToArray();
        }
    }

    // Snapshot cleanup needs terminal remote operations, not successful guest
    // verification. Call only after the underlying worker and its scope exit.
    internal (Job[] Jobs, bool Unknown) SealForCleanupAfterWorkerExit()
    {
        lock (sync)
        {
            sealedRun = true;
            return (cleanupJobs.ToArray(), active != 0 || unknownCleanupOutcomes != 0);
        }
    }

    internal sealed class Operation(NativeCloneExecutionWitness witness,
        Guid volume, string source, string destination) : IDisposable
    {
        private bool done, disposed, submitted, rejected;
        internal void Submitted(Guid jobId)
        {
            lock (witness.sync)
            {
                if (done || disposed || submitted || rejected || witness.sealedRun || jobId == Guid.Empty)
                    throw new InvalidOperationException("Invalid native clone submission witness.");
                witness.cleanupJobs.Enqueue(new Job(volume, jobId, source, destination));
                submitted = true;
            }
        }
        internal void Rejected()
        {
            lock (witness.sync)
            {
                if (done || disposed || submitted || witness.sealedRun)
                    throw new InvalidOperationException("Invalid native clone rejection witness.");
                rejected = true;
            }
        }
        internal void Confirm(Guid? jobId)
        {
            lock (witness.sync)
            {
                if (done || disposed || witness.sealedRun || jobId == Guid.Empty)
                    throw new InvalidOperationException("Invalid native clone completion witness.");
                if (!submitted)
                    witness.cleanupJobs.Enqueue(new Job(volume, jobId, source, destination));
                witness.jobs.Enqueue(new Job(volume, jobId, source, destination));
                witness.completed++;
                done = true;
            }
        }
        public void Dispose()
        {
            lock (witness.sync)
            {
                if (disposed) return;
                disposed = true;
                witness.active--;
                if (!done) witness.failed++;
                if (!done && !submitted && !rejected) witness.unknownCleanupOutcomes++;
            }
        }
    }
    private sealed class Scope(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
}
