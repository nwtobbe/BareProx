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

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

/// <summary>
/// Automatic retirement of verified stopped database ownership while idle.
/// Used by the background reconciler and before a fresh Play request.
/// Preserves old job statuses, journals and source/target recovery identities;
/// retiring a database owner is not certification of remote task completion.
/// The caller holds the shared queue gate throughout inspection and release.
/// </summary>
internal static class MigrationStoppedJobReleaseService
{
    internal const string RetainedStep = "StoppedJobRecoveryRetained";
    internal sealed record Job(int QueueId, string? Name, int? VmId, string Status,
        bool HasReservations, bool WorkerExitVerified);
    internal sealed record Preview(bool CanRelease, string Reason, string ScopeHash,
        bool GlobalLeaseHeld, bool LocalStopRequested, Job[] Jobs);
    private sealed record Snapshot(Preview View, MigrationRunLease? Held,
        MigrationNativeAttemptLease[] Claims, MigrationNativeExecutionLease[] Workers,
        MigrationNativeCutoverLease[] Slots);

    internal sealed record Result(bool Released, string Reason);

    internal static bool LocalBusy(IMigrationQueueRunner runner) => runner.IsRunning ||
        MigrationQueuePlayback.ReadState().Active || MigrationQueueControlGate.NativeRunning ||
        BareProx.Controllers.MigrationAutomationQueueStageController.IsRunning ||
        BareProx.Controllers.MigrationAutomationQueueStageController.IsNativeDispatchScheduled;

    internal static async Task<Result> ReconcileAsync(DbContext db,
        IMigrationQueueRunner runner, CancellationToken ct)
    {
        if (MigrationQueueControlGate.Sync.CurrentCount != 0)
            throw new InvalidOperationException("Stopped ownership reconciliation requires the queue gate.");
        if (LocalBusy(runner)) return new(false, "Migration workers are still draining.");
        var removed = await MigrationQueueRemovalService.RemovePreviouslyHiddenAsync(db, runner, ct);
        var preview = await PreviewAsync(db, false, ct);
        if (!preview.CanRelease) return new(removed > 0, removed > 0
            ? $"Deleted {removed} previously removed queue records; logs kept. " + preview.Reason
            : preview.Reason);
        // Repeat every ownership/exit check under the write transaction. The
        // hash detects changes from another instance between these snapshots.
        await ReleaseAsync(db, LocalBusy(runner), preview.ScopeHash, ct);
        if (!BareProx.Controllers.MigrationAutomationQueueStageController.ResetOperatorStopAfterQueueRecovery(runner))
            throw new InvalidOperationException("Stopped ownership retired; local workers changed before cancellation reset.");
        return new(true, "Stopped execution ownership released automatically. Recovery history retained.");
    }

    internal static async Task<Preview> PreviewAsync(DbContext db, bool localBusy, CancellationToken ct)
    {
        if (localBusy)
            return new(false, "A migration worker or Play session is still active. Wait for it to finish or stop.", "", false, false, Array.Empty<Job>());
        if (db is not MigrationDbContext || !db.Database.IsSqlite())
            return new(false, "Stopped-job release requires the dedicated migration SQLite store.", "", false, false, Array.Empty<Job>());
        if (!BareProx.Controllers.MigrationAutomationQueueStageController.OperatorStopRequested &&
            !await db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(ct) &&
            !await db.Set<MigrationNativeAttemptLease>().AsNoTracking().AnyAsync(ct) &&
            !await db.Set<MigrationNativeExecutionLease>().AsNoTracking().AnyAsync(ct) &&
            !await db.Set<MigrationNativeCutoverLease>().AsNoTracking().AnyAsync(ct))
            return new(false, "No stopped execution ownership needs retirement.", "", false, false, Array.Empty<Job>());
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var snapshot = await InspectAsync(db, localBusy, ct);
        await tx.CommitAsync(ct);
        return snapshot.View;
    }

    internal static async Task<(int Jobs, bool LeaseReleased)> ReleaseAsync(
        DbContext db, bool localBusy, string scopeHash, CancellationToken ct)
    {
        if (db is not MigrationDbContext || !db.Database.IsSqlite())
            throw new InvalidOperationException("The dedicated migration SQLite store is required.");
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var snapshot = await InspectAsync(db, localBusy, ct);
        if (!snapshot.View.CanRelease)
            throw new InvalidOperationException(snapshot.View.Reason);
        if (scopeHash.Length != 64 || !string.Equals(scopeHash, snapshot.View.ScopeHash, StringComparison.Ordinal))
            throw new InvalidOperationException("Queue ownership changed during reconciliation. No execution locks were released; the next idle check will inspect it again.");

        // Preserve a durable source/VMID fence BEFORE retiring the reservation
        // tables. The old rows stay Failed/Canceled and are never replayed.
        foreach (var job in snapshot.View.Jobs)
        {
            if (!await db.Set<MigrationQueueLog>().AnyAsync(x => x.ItemId == job.QueueId && x.Step == RetainedStep, ct))
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog { ItemId = job.QueueId,
                    ServerName = job.Name, Utc = DateTime.UtcNow, Step = RetainedStep, Level = "Warning",
                    DataJson = JsonSerializer.Serialize(new { scopeHash }),
                    Message = "Stopped execution ownership released automatically after original worker exit verification. Original terminal job and source/VMID recovery protection retained; disks, snapshots and logs unchanged. No old migration was retried and remote completion was not certified." });
        }
        await db.SaveChangesAsync(ct);
        foreach (var slot in snapshot.Slots)
            RequireOne(await db.Set<MigrationNativeCutoverLease>().Where(x =>
                x.QueueItemId == slot.QueueItemId && x.AttemptToken == slot.AttemptToken &&
                x.BatchRunLeaseToken == slot.BatchRunLeaseToken && x.Owner == slot.Owner &&
                x.TargetVmId == slot.TargetVmId && x.ClusterId == slot.ClusterId).ExecuteDeleteAsync(ct));
        foreach (var worker in snapshot.Workers)
            RequireOne(await db.Set<MigrationNativeExecutionLease>().Where(x =>
                x.QueueItemId == worker.QueueItemId && x.AttemptToken == worker.AttemptToken &&
                x.RunLeaseToken == worker.RunLeaseToken && x.Mode == worker.Mode &&
                x.WorkerOwner == worker.WorkerOwner).ExecuteDeleteAsync(ct));
        foreach (var claim in snapshot.Claims)
            RequireOne(await db.Set<MigrationNativeAttemptLease>().Where(x =>
                x.QueueItemId == claim.QueueItemId && x.Token == claim.Token && x.Owner == claim.Owner &&
                x.State == claim.State && x.TargetVmId == claim.TargetVmId &&
                x.SourceVmxPath == claim.SourceVmxPath && x.SourceBiosUuid == claim.SourceBiosUuid).ExecuteDeleteAsync(ct));
        if (snapshot.Held is { } held)
            RequireOne(await db.Set<MigrationRunLease>().Where(x => x.Id == 1 &&
                x.Token == held.Token && x.Mode == held.Mode && x.Owner == held.Owner &&
                !db.Set<MigrationNativeAttemptLease>().Any() && !db.Set<MigrationNativeExecutionLease>().Any() &&
                !db.Set<MigrationNativeCutoverLease>().Any()).ExecuteDeleteAsync(ct));
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog { ItemId = 0, Utc = DateTime.UtcNow,
            Step = "StoppedJobsAutomaticallyReleased", Level = "Info", DataJson = JsonSerializer.Serialize(new { scopeHash }),
            Message = "Verified stopped database reservations retired automatically and atomically. Queue/history, source/VMID recovery fences and external artifacts retained. No migration was started or retried by reconciliation." });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (snapshot.View.Jobs.Length, snapshot.Held is not null);
    }

    private static void RequireOne(int changed)
    {
        if (changed != 1)
            throw new InvalidOperationException("Stopped-job ownership changed; the entire release was rolled back.");
    }

    private static bool Terminal(string? status)
    {
        var state = status?.Trim().ToLowerInvariant() ?? "";
        return state.EndsWith("failed", StringComparison.Ordinal) || state is
            "canceled" or "cancelled" or "automationcanceled" or "automationcancelled";
    }

    private static async Task<Snapshot> InspectAsync(DbContext db, bool localBusy, CancellationToken ct)
    {
        var held = await db.Set<MigrationRunLease>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        var rows = await db.Set<MigrationQueueItem>().AsNoTracking().OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.Name, x.VmId, x.Status, x.VmxPath, x.Uuid, x.ClusterIdAtQueue }).ToArrayAsync(ct);
        var claims = await db.Set<MigrationNativeAttemptLease>().AsNoTracking().OrderBy(x => x.QueueItemId).ToArrayAsync(ct);
        var workers = await db.Set<MigrationNativeExecutionLease>().AsNoTracking().OrderBy(x => x.QueueItemId).ToArrayAsync(ct);
        var slots = await db.Set<MigrationNativeCutoverLease>().AsNoTracking().OrderBy(x => x.QueueItemId).ToArrayAsync(ct);
        var ownerIds = claims.Select(x => x.QueueItemId).Concat(workers.Select(x => x.QueueItemId))
            .Concat(slots.Select(x => x.QueueItemId)).ToHashSet();
        var tags = workers.Select(x => MigrationDistributedStopWatcher.LeaseTag(x.RunLeaseToken))
            .Concat(claims.Where(x => x.Token != Guid.Empty).Select(x => MigrationDistributedStopWatcher.NativeAttemptTag(x.Token)))
            .Concat(held is null ? Array.Empty<string>() : new[] { MigrationDistributedStopWatcher.LeaseTag(held.Token) })
            .Distinct().ToArray();
        var proof = await db.Set<MigrationQueueLog>().AsNoTracking().Where(x => tags.Contains(x.DataJson!))
            .OrderBy(x => x.Id).Select(x => new { x.Id, x.ItemId, x.Step, x.Level, x.DataJson }).ToArrayAsync(ct);
        var stop = BareProx.Controllers.MigrationAutomationQueueStageController.OperatorStopRequested;
        string? blocker = localBusy ? "A migration worker or Play session is still active. Wait for it to finish or stop." : null;
        if (rows.Any(x => !Terminal(x.Status) && x.Status is not
                ("Queued" or "AutomationPending" or "Done" or "Completed" or "Archived")))
            blocker ??= "A started, paused or unknown job still requires recovery; ownership was not released.";
        if (ownerIds.Any(id => !rows.Any(x => x.Id == id && Terminal(x.Status))))
            blocker ??= "A reservation belongs to a missing or nonterminal job; manual recovery is required.";
        if (!await MigrationQueueRemovalEvidence.CanReleaseBatchAsync(db, held, ct))
            blocker ??= "The original batch owner is active or cannot be proven stopped. No ownership will be released.";
        var jobs = new List<Job>();
        foreach (var row in rows.Where(x => Terminal(x.Status)))
        {
            var hasOwner = ownerIds.Contains(row.Id);
            var exited = !hasOwner || await MigrationQueueRemovalEvidence.CanReleaseReservationsAsync(db, row.Id, held, ct);
            if (!exited) blocker ??= "Worker exit or exact source/target/attempt ownership could not be verified for job " + row.Id + ".";
            jobs.Add(new(row.Id, row.Name, row.VmId, row.Status, hasOwner, exited));
        }
        if ((held is not null || ownerIds.Count != 0) && jobs.Count == 0)
            blocker ??= "No failed/canceled jobs match the retained execution ownership. Review that owner through Recovery.";
        var hasWork = held is not null || ownerIds.Count != 0 || stop;
        if (!hasWork) blocker ??= "No retained execution ownership or local cancellation barrier needs release.";
        // Lease/attempt tokens stay server-side. Bind the inspection to the
        // exact snapshot rechecked by the write transaction.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new { Version = 1, held, rows, claims, workers, slots, proof, stop, localBusy, jobs }))));
        return new(new(blocker is null, blocker ?? "Stopped execution ownership is eligible for automatic retirement.",
            hash, held is not null, stop, jobs.ToArray()), held, claims, workers, slots);
    }
}
