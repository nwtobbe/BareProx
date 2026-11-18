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

// BareProx - migration planning source consolidation.
// Namespace blocks deliberately keep each original file's using-scope isolated.


// ===== NativeMigrationConcurrencyPlan.cs (unchanged declarations) =====
namespace BareProx.Services.Migration.Planning.Scheduling
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using System;
using BareProx.Models;


/// <summary>
/// MaxParallelMigrations bounds the SHARED live disk/preparation slot pool,
/// not the number of VMs in one ONTAP snapshot cohort. Eligible Automatic
/// and Manual QCOW2/RAW clones join the same volume-specific snapshot wave;
/// only manual existing-VMDK references consume slots outside that wave.
/// Capacity is released at verified disk handoff to admit the next queued
/// VM while prior destination guest boot/verification remains owned.
/// Historical cutover-limit columns/receipts mirror the same capacity.
/// </summary>
public sealed record NativeMigrationConcurrencyPlan(
    int ConfiguredMigrationLimit,
    int RequestedMigrationWorkers,
    int ReadinessWorkers,
    int ActiveNativeMigrationWorkers,
    int DiskWorkersPerVm)
{
    public const int MaximumParallelMigrations = 50;

    public static NativeMigrationConcurrencyPlan FromSelection(
        MigrationSelection selection, int nativeQueueCount)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (nativeQueueCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(nativeQueueCount),
                "At least one native queued VM is required to plan concurrency.");

        var migrations = Math.Clamp(selection.MaxParallelMigrations, 1, MaximumParallelMigrations);
        var readiness = Math.Min(migrations, nativeQueueCount);
        // Do NOT shrink capacity to the number of initially automatic VMs.
        // With 8 automatic clones + 2 manual existing-VMDK references and
        // a setting of 10, all ten occupy slots while the wave has eight.
        // Manual RAW/QCOW2 DO join their eligible snapshot wave.
        // The admission pump can then add later automatic/manual jobs to
        // freed slots without changing the original maximum or its
        // immutable per-VM ownership receipts.
        return new NativeMigrationConcurrencyPlan(
            migrations, migrations, readiness, migrations, 1);
    }
}
}

// ===== NativeMigrationSlotCapacity.cs (unchanged declarations) =====
namespace BareProx.Services.Migration.Planning.Scheduling
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using System;


/// <summary>
/// Pure capacity calculation for a future durable native VM/cutover scheduler.
/// This does not acquire ownership or authorize dispatch. The scheduler must
/// atomically reserve a slot and prove the exact VM, source and target owner
/// inside the migration database before starting any external operation.
/// </summary>
public static class NativeMigrationSlotCapacity
{
    /// <summary>
    /// An execution owner is never sufficient evidence of a free cutover
    /// slot. Count only durable cutover reservations; retained reservations
    /// remain occupied after process loss until supervised reconciliation.
    /// </summary>
    public static bool CanReserveMigration(NativeMigrationSlotAvailability capacity)
    {
        ArgumentNullException.ThrowIfNull(capacity);
        return !capacity.RequiresRecovery && capacity.AvailableMigrationSlots > 0;
    }

    public static bool CanReserveCutover(NativeMigrationSlotAvailability capacity)
    {
        ArgumentNullException.ThrowIfNull(capacity);
        return !capacity.RequiresRecovery && capacity.AvailableCutoverSlots > 0;
    }

    public static NativeMigrationSlotAvailability Calculate(
        int configuredMigrationLimit,
        int configuredCutoverLimit,
        int reservedMigrationSlots,
        int reservedCutoverSlots)
    {
        if (configuredMigrationLimit is < 1 or > 50)
            throw new ArgumentOutOfRangeException(nameof(configuredMigrationLimit));
        if (configuredCutoverLimit is < 1 or > 50)
            throw new ArgumentOutOfRangeException(nameof(configuredCutoverLimit));
        if (reservedMigrationSlots < 0)
            throw new ArgumentOutOfRangeException(nameof(reservedMigrationSlots));
        if (reservedCutoverSlots < 0)
            throw new ArgumentOutOfRangeException(nameof(reservedCutoverSlots));

        // Retained claims consume capacity even if their worker is no longer
        // alive. Over-capacity is a recovery condition, never spare capacity.
        return new NativeMigrationSlotAvailability(
            Math.Max(0, configuredMigrationLimit - reservedMigrationSlots),
            Math.Max(0, configuredCutoverLimit - reservedCutoverSlots),
            reservedMigrationSlots > configuredMigrationLimit ||
            reservedCutoverSlots > configuredCutoverLimit);
    }
}

public sealed record NativeMigrationSlotAvailability(
    int AvailableMigrationSlots,
    int AvailableCutoverSlots,
    bool RequiresRecovery);
}

// ===== NativeMigrationStartPacer.cs (unchanged declarations) =====
namespace BareProx.Services.Migration.Planning.Scheduling
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;


/// <summary>
/// Per-batch, monotonic start pacing for native VM worker invocation.
/// The first accepted launch starts immediately. Each subsequent accepted
/// launch waits until at least one second has elapsed since the previous
/// launch, even if that previous VM is still running.
///
/// This is a timing gate, NOT a migration lease, capacity reservation, source
/// admission or cross-instance mutex. The dispatcher MUST retain its existing
/// exact database ownership and stop checks. A future independent multi-VM
/// dispatcher must pass the SAME gate to its local workers and additionally
/// implement durable, cross-instance launch coordination before activation.
/// </summary>
public sealed class NativeMigrationStartPacer : IDisposable
{
    public static readonly TimeSpan StartInterval = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim _launchGate = new(1, 1);
    private long? _previousLaunchTimestamp;
    private bool _disposed;

    /// <summary>
    /// Invoke <paramref name="begin"/> only when the start interval permits
    /// it. The returned task is the worker itself: the caller may await it,
    /// but the launch gate is released immediately after invoking the worker,
    /// not when its work finishes. This allows future independent workers to
    /// overlap after their staggered starts.
    ///
    /// Cancellation while queued/waiting prevents invoking the next worker.
    /// If begin throws synchronously, no launch timestamp is recorded.
    /// </summary>
    public async Task<Task> StartAsync(Func<Task> begin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(begin);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _launchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_previousLaunchTimestamp is long previous)
            {
                var elapsed = Stopwatch.GetElapsedTime(previous);
                var remaining = StartInterval - elapsed;
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            var workerTask = begin() ??
                throw new InvalidOperationException(
                    "Native worker launch did not return an execution task.");
            _previousLaunchTimestamp = Stopwatch.GetTimestamp();
            return workerTask;
        }
        finally
        {
            _launchGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _launchGate.Dispose();
    }
}
}

// ===== NativeDynamicQueuePlan.cs (unchanged declarations) =====
namespace BareProx.Services.Migration.Planning.Scheduling
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using BareProx.Models;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// Read-only dynamic queue projection. Each Play and queued addition rebuilds
/// the pending order against the configured slot limit; this is NOT a durable
/// ONTAP snapshot roster or an instruction to reassign a running worker.
/// Immutable wave membership is owned exclusively by the original planner.
/// </summary>
internal static class NativeDynamicQueuePlan
{
    internal sealed record VolumeWave(int? SelectedVolumeId, int[] QueueIds);
    internal sealed record PendingWave(int Number, int[] AllQueueIds,
        int[] CloneQueueIds, int[] KeepVmdkQueueIds, VolumeWave[] CloneVolumes);
    internal sealed record Snapshot(DateTime CalculatedUtc, int Concurrency,
        int AcceptedCount, int PendingCount, PendingWave[] PendingWaves,
        int[] AlreadyStartedQueueIds, string Rule);

    internal static async Task<Snapshot> CalculateAsync(
        DbContext db, int[] acceptedIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        acceptedIds ??= Array.Empty<int>();
        var distinct = acceptedIds.Distinct().ToArray();
        if (distinct.Length > 256 || distinct.Any(x => x <= 0))
            throw new InvalidOperationException("Dynamic queue preview contains invalid accepted IDs.");
        var rows = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => distinct.Contains(x.Id))
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new
            {
                x.Id, x.Status, x.OutputDiskModeAtQueue,
                x.SelectedNetappVolumeIdAtQueue, x.MigrationSelectionIdAtQueue
            }).ToArrayAsync(ct);
        // Only work not yet started can be recalculated. Never mutate an
        // original source-off claim, paused attempt or frozen wave.
        var pending = rows.Where(x => x.Status is "Queued" or
            "AutomationPending" or "AutomationStaged").ToArray();
        var selections = db.Set<MigrationSelection>().AsNoTracking();
        var selectionId = pending.FirstOrDefault()?.MigrationSelectionIdAtQueue;
        var selection = selectionId.HasValue
            ? await selections.SingleOrDefaultAsync(x => x.Id == selectionId.Value, ct)
            : await selections.OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
        var configured = selection is null ? null :
            await selections.Where(x => x.ClusterId == selection.ClusterId)
                .OrderBy(x => x.Id).Select(x => (int?)x.MaxParallelMigrations)
                .FirstOrDefaultAsync(ct);
        int limit = Math.Clamp(configured ?? 1, 1,
            NativeMigrationConcurrencyPlan.MaximumParallelMigrations);
        var preview = new List<PendingWave>();
        for (var i = 0; i < pending.Length; i += limit)
        {
            var segment = pending.Skip(i).Take(limit).ToArray();
            var clones = segment.Where(x =>
                x.OutputDiskModeAtQueue is 2 or 3).ToArray();
            // Keep existing VMDKs (mode 0) is outside the clone snapshot
            // for BOTH Manual and Automatic migrations.
            var references = segment.Where(x =>
                x.OutputDiskModeAtQueue == 0).Select(x => x.Id).ToArray();
            preview.Add(new PendingWave(preview.Count + 1,
                segment.Select(x => x.Id).ToArray(),
                clones.Select(x => x.Id).ToArray(), references,
                clones.GroupBy(x => new { x.MigrationSelectionIdAtQueue, x.SelectedNetappVolumeIdAtQueue })
                    .Select(group => new VolumeWave(group.Key.SelectedNetappVolumeIdAtQueue,
                        group.Select(x => x.Id).ToArray())).ToArray()));
        }
        return new Snapshot(DateTime.UtcNow, limit, distinct.Length,
            pending.Length, preview.ToArray(),
            rows.Where(x => x.Status is not ("Queued" or "AutomationPending" or
                "AutomationStaged")).Select(x => x.Id).ToArray(),
            "Provisional pending slots only. Automatic and Manual RAW/QCOW2 " +
            "share per-datastore snapshot cohorts; Keep VMDKs never enters a " +
            "snapshot wave. Slot-owning clones can join an open preparation wave. " +
            "Closed snapshot rosters are immutable.");
    }
}
}
