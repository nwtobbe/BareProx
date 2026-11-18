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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.Planning;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration;

/// <summary>
/// On restart, classify interrupted migration queue entries and retire
/// ONLY globally owned batches whose previous local process can be proven
/// dead and whose exact native/manual admission and recovery claims are
/// consistent. Never touch external VMware/ONTAP/Proxmox operations,
/// delete unknown per-VM source/VMID claims or retry interrupted cutovers.
/// </summary>
public static class MigrationStartupRecoveryService
{
    public static async Task<int> MarkInterruptedAsync(
        DbContext db, ILogger logger, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(logger);

        // Running migration states only. AutomationPending and AutomationStaged
        // have not started cutover and must not be reclassified by a restart.
        // ALL AutomationNative* nonterminal phases require manual review,
        // including OS-specific Preparing/GuestPrep/Shutdown phases.
        string[] interruptedStatuses =
        [
            "Processing", "Running",
            "AutomationStaging", "AutomationGuestPrep",
            "AutomationPreparing", "AutomationPrepared",
            "AutomationCutover", "AutomationWaitingForShutdown",
            "AutomationShutdownResuming", "AutomationPoweredOff",
            "AutomationNativeReady", "AutomationNativeCutover",
            "AutomationSnapshot", "AutomationImporting",
            "AutomationStarting", "AutomationVerifyingBoot",
            "AutomationVerifyingGuest"
        ];

        await using var transaction = await db.Database.BeginTransactionAsync(ct)
            .ConfigureAwait(false);
        var interrupted = await db.Set<MigrationQueueItem>()
            .Where(q => interruptedStatuses.Contains(q.Status) ||
                // Native Windows/Linux use phase-specific statuses such as
                // AutomationNativeWindowsPreparing and
                // AutomationNativeLinuxPreparing, not just Ready/Cutover.
                // On restart these are NOT resumable merely because the
                // worker disappeared. Preserve all irreversible journals,
                // claims, ONTAP snapshots and leases for operator recovery.
                (q.Status.StartsWith("AutomationNative") &&
                 q.Status != "Done" && q.Status != "Archived" &&
                 q.Status != "AutomationCanceled" &&
                 q.Status != "AutomationCancelled" &&
                 !q.Status.EndsWith("Failed")))
            .ToListAsync(ct).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        foreach (var item in interrupted)
        {
            var oldStatus = item.Status;
            var isNative = oldStatus.StartsWith("AutomationNative", StringComparison.Ordinal);
            // Preserve the existing durable route, shutdown, snapshot and
            // conversion receipts. "Failed" is NOT recovery authorization.
            item.Status = "Failed";
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = item.Id,
                ServerName = item.Name,
                Utc = now,
                Step = "Startup recovery",
                Level = "Error",
                Message = $"BareProx restarted while migration was '{oldStatus}'. Marked Failed; " +
                    (isNative
                        ? "native cutover requires manual VMware/ONTAP/Proxmox recovery inspection. "
                        : "verify source and destination state before any retry. ") +
                    "No automatic resume, source power-on, snapshot cleanup, or lease release."
            });
        }
        if (interrupted.Count > 0)
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (interrupted.Count > 0)
            logger.LogWarning(
                "Startup marked {Count} interrupted migration(s) Failed; no external recovery or lease release was attempted.",
                interrupted.Count);
        return interrupted.Count;
    }

    internal const string RestartExitedStep = "MigrationRestartPreviousOwnerExited";
    internal const string RestartAttemptStep = "MigrationRestartInterruptedAttempt";

    /// <summary>
    /// On an actual BareProx restart, retire the OLD local NativeBatch mutex.
    /// A process that has exited cannot still run its local converter, but an
    /// ONTAP/VMware/Proxmox request it accepted may continue. Thus every
    /// interrupted VM's source/target attempt claims are retained, NOT deleted,
    /// and cannot be reused until a separate guarded Remove/review.
    /// Nothing is released for remote-host, live or unidentified owners.
    /// Called during dedicated database startup before hosted workers start.
    /// </summary>
    public static async Task<bool> ReleaseExitedLocalBatchAfterRestartAsync(
        MigrationDbContext db, ILogger logger, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(logger);
        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        var run = await db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (run is null || run.Token == Guid.Empty)
            return false;

        // Legacy singleton Manual owner was a GUID with no host/PID. Only
        // the already-verified exact pre-conversion wave-routing failure may
        // be retired automatically, with NO native claims or irreversible work.
        if (run.Mode == "Manual")
        {
            var failed = await db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.Status == "Failed").OrderBy(x => x.Id).Take(2).ToArrayAsync(ct);
            if (failed.Length != 1 ||
                !await MigrationQueueRemovalEvidence
                    .IsLegacyManualWaveRoutingFailureAsync(db, failed[0], run, ct))
                return false;
            if (await db.Set<MigrationRunLease>().Where(x =>
                    x.Id == 1 && x.Token == run.Token && x.Mode == "Manual" &&
                    x.Owner == run.Owner).ExecuteDeleteAsync(ct) != 1)
                return false;
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                ItemId = failed[0].Id, ServerName = failed[0].Name,
                Utc = DateTime.UtcNow, Level = "Warning",
                Step = RestartExitedStep,
                DataJson = MigrationDistributedStopWatcher.LeaseTag(run.Token),
                Message = "Restart reconciled the exact legacy manual missing-wave pre-conversion failure; old global database lock retired. Safety snapshot, failed queue entry and logs preserved for Remove."
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            logger.LogWarning("Restart retired the confirmed legacy manual pre-conversion global lock. Failed VM remains removable.");
            return true;
        }
        if (run.Mode != "NativeBatch" || string.IsNullOrWhiteSpace(run.Owner))
            return false;
        // The old batch owner has host:pid:purpose identity. Never steal a
        // lock belonging to another host or any still-running local process.
        var parts = run.Owner.Split(':');
        var localHost = Environment.MachineName;
        localHost = localHost[..Math.Min(64, localHost.Length)];
        if (parts.Length != 3 ||
            !string.Equals(parts[0], localHost, StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(parts[1], out var oldPid) || oldPid <= 0 ||
            !parts[2].StartsWith("nativebatch-", StringComparison.Ordinal) ||
            !MigrationQueueControlGate.IsStoppedLocalOwner(run.Owner, run.AcquiredUtc))
            return false;
        // In case an OS reused the exact PID, require the current process to
        // have started AFTER the old lease was acquired. This also prevents a
        // secondary initialization within the same running process claiming
        // to be a restart.
        var oldAcquired = run.AcquiredUtc.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(run.AcquiredUtc, DateTimeKind.Utc)
            : run.AcquiredUtc.ToUniversalTime();
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        if (oldAcquired >= self.StartTime.ToUniversalTime())
            return false;

        var tag = MigrationDistributedStopWatcher.LeaseTag(run.Token);
        var logs = db.Set<MigrationQueueLog>().AsNoTracking();
        var nativeIds = await logs.Where(x =>
            x.Step == NativeParallelOwnership.AdmissionStep &&
            x.DataJson == tag).Select(x => x.ItemId).ToArrayAsync(ct);
        // The existing-VMDK manual flow has no clone/OS attempt claim.
        // Its accepted external import could be in progress: refuse the
        // batch-wide release until its original recovery evidence is resolved.
        if (await logs.AnyAsync(x =>
            x.Step == NativeMixedManualVmdkWorker.AdmissionStep &&
            x.DataJson != null && x.DataJson.StartsWith(tag + "|"), ct))
            return false;

        var originalManual = await logs.Where(x =>
            x.Step == NativeMixedManualCloneAdmission.AdmissionStep &&
            x.DataJson != null).Select(x => new { x.ItemId, x.DataJson })
            .ToArrayAsync(ct);
        var manualIds = new List<int>();
        foreach (var candidate in originalManual)
        {
            NativeMixedManualCloneAdmission.Receipt? receipt;
            try {
                receipt = JsonSerializer.Deserialize<NativeMixedManualCloneAdmission.Receipt>(
                    candidate.DataJson!);
            }
            catch (JsonException) { return false; }
            if (receipt?.BatchToken != run.Token) continue;
            if (receipt.QueueId != candidate.ItemId || receipt.AttemptToken == Guid.Empty ||
                receipt.WorkerMode != "Manual" || receipt.DiskMode is not (2 or 3))
                return false;
            manualIds.Add(candidate.ItemId);
        }
        var ids = nativeIds.Concat(manualIds).ToArray();
        if (ids.Length > 256 || ids.Distinct().Count() != ids.Length)
            return false;
        if (ids.Length == 0)
        {
            // Crash between NativeBatch singleton acquisition and immutable
            // admission: no VM was authorized to start. Before retiring this
            // otherwise permanently stranded lock, prove there are no attempt,
            // execution or cutover reservations under its token/owner.
            if (await db.Set<MigrationNativeAttemptLease>().AnyAsync(x =>
                    x.Owner == run.Owner, ct) ||
                await db.Set<MigrationNativeExecutionLease>().AnyAsync(x =>
                    x.RunLeaseToken == run.Token, ct) ||
                await db.Set<MigrationNativeCutoverLease>().AnyAsync(x =>
                    x.BatchRunLeaseToken == run.Token, ct))
                return false;
            if (await db.Set<MigrationRunLease>().Where(x =>
                    x.Id == 1 && x.Token == run.Token &&
                    x.Mode == "NativeBatch" && x.Owner == run.Owner)
                .ExecuteDeleteAsync(ct) != 1)
                return false;
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                ItemId = 0, Utc = DateTime.UtcNow, Step = RestartExitedStep,
                Level = "Warning", DataJson = tag,
                Message = "Previous local NativeBatch process exited before admitting any VM. No attempt, OS execution or cutover claims existed for that owner; orphaned global lock released."
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            logger.LogWarning("Restart released old local NativeBatch lock; no original VM had been admitted.");
            return true;
        }
        var originalRows = await db.Set<MigrationQueueItem>()
            .Where(x => ids.Contains(x.Id)).ToArrayAsync(ct);
        if (originalRows.Length != ids.Length)
            return false;
        var claims = await db.Set<MigrationNativeAttemptLease>()
            .Where(x => ids.Contains(x.QueueItemId)).ToArrayAsync(ct);
        var workers = await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
            .Where(x => ids.Contains(x.QueueItemId)).ToArrayAsync(ct);
        var slots = await db.Set<MigrationNativeCutoverLease>().AsNoTracking()
            .Where(x => ids.Contains(x.QueueItemId)).ToArrayAsync(ct);
        // Unknown reservations from another run must never be unlocked by
        // this dead-owner proof.
        if (await db.Set<MigrationNativeAttemptLease>().AnyAsync(x =>
                !ids.Contains(x.QueueItemId) && x.State != NativeParallelOwnership.FailedRetainedState, ct) ||
            await db.Set<MigrationNativeExecutionLease>().AnyAsync(x =>
                !ids.Contains(x.QueueItemId) && x.RunLeaseToken == run.Token, ct) ||
            await db.Set<MigrationNativeCutoverLease>().AnyAsync(x =>
                !ids.Contains(x.QueueItemId) && x.BatchRunLeaseToken == run.Token, ct))
            return false;
        if (claims.GroupBy(x => x.QueueItemId).Any(x => x.Count() != 1) ||
            workers.GroupBy(x => x.QueueItemId).Any(x => x.Count() != 1) ||
            slots.GroupBy(x => x.QueueItemId).Any(x => x.Count() != 1))
            return false;
        foreach (var claim in claims)
        {
            var row = originalRows.Single(x => x.Id == claim.QueueItemId);
            var worker = workers.SingleOrDefault(x => x.QueueItemId == claim.QueueItemId);
            if (claim.Owner != run.Owner || claim.Token == Guid.Empty ||
                row.VmId != claim.TargetVmId ||
                row.VmxPath != claim.SourceVmxPath ||
                NativeVmwarePowerGuard.NormalizeBiosUuid(row.Uuid) != claim.SourceBiosUuid ||
                worker is null || worker.AttemptToken != claim.Token ||
                worker.RunLeaseToken != run.Token ||
                !NativeDiskCutoverOwnership.IsAttemptOwner(worker.WorkerOwner, claim.Token) ||
                worker.Mode is not ("NativeWindows" or "NativeLinux" or "Manual") ||
                (worker.Mode == "Manual") != manualIds.Contains(row.Id) ||
                slots.Any(slot => slot.QueueItemId == row.Id &&
                    (slot.AttemptToken != claim.Token ||
                     slot.BatchRunLeaseToken != run.Token ||
                     slot.Owner != worker.WorkerOwner)))
                return false;
            if (row.Status == "Done" || row.Status == "Completed" ||
                row.Status == "Archived")
                return false;
            // A previously FailedRetained worker may already have its exact
            // exit receipt; re-use it. Otherwise persist explicit restart
            // evidence rather than assuming the remote ONTAP job finished.
            claim.State = NativeParallelOwnership.FailedRetainedState;
            var attemptTag = MigrationDistributedStopWatcher.NativeAttemptTag(claim.Token);
            if (!await logs.AnyAsync(x => x.ItemId == row.Id &&
                x.Step == NativeParallelOwnership.FailedExitStep &&
                x.DataJson == attemptTag, ct))
            {
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                    ItemId = row.Id, ServerName = row.Name, Utc = DateTime.UtcNow,
                    Step = NativeParallelOwnership.FailedExitStep,
                    DataJson = attemptTag, Level = "Warning",
                    Message = "Previous BareProx local process no longer exists after restart. Original migration worker cannot resume; source/target recovery claims remain. External ONTAP/VMware/Proxmox work NOT certified stopped."
                });
            }
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                ItemId = row.Id, ServerName = row.Name, Utc = DateTime.UtcNow,
                Step = RestartAttemptStep, DataJson = tag, Level = "Warning",
                Message = "Interrupted old local process, not an ONTAP completion receipt. Per-VM source and target claims remain until guarded removal."
            });
        }
        foreach (var row in originalRows)
        {
            if (row.Status == "Done" || row.Status == "Completed" ||
                row.Status == "Archived")
                continue;
            if (row.Status != "Failed" && row.Status != "Canceled")
            {
                row.Status = "Failed";
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                    ItemId = row.Id, ServerName = row.Name, Utc = DateTime.UtcNow,
                    Step = "Startup recovery", Level = "Error",
                    Message = "Previous native migration process ended before the item was terminal. Marked Failed; VM and ONTAP work require external review before reuse."
                });
            }
        }
        // The marker is a proof of process death, not the original worker's
        // graceful drain. The failed-claim validator explicitly recognizes
        // this distinction and keeps source/target locks intact.
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
            ItemId = 0, Utc = DateTime.UtcNow, Step = RestartExitedStep,
            Level = "Warning", DataJson = tag,
            Message = "Restart verified the former LOCAL NativeBatch owner process is gone. Global mutex may be retired after per-VM failed-claim audit. Remote operations unverified."
        });
        await db.SaveChangesAsync(ct);
        if (!await NativeParallelOwnership.OnlyExitedFailedOwnersRemainAsync(db, ct))
            return false;
        if (await db.Set<MigrationRunLease>()
            .Where(x => x.Id == 1 && x.Token == run.Token &&
                x.Mode == "NativeBatch" && x.Owner == run.Owner)
            .ExecuteDeleteAsync(ct) != 1)
            return false;
        await tx.CommitAsync(ct);
        logger.LogWarning(
            "Restart retired old local NativeBatch global queue lock for {Count} admitted VMs. All interrupted source/target claims remain and remote operations were NOT deemed completed.",
            ids.Length);
        return true;
    }

    /// <summary>
    /// Reconcile only a completed, process-identified legacy run after restart.
    /// Historical leases without a process identity remain locked for review.
    /// An interrupted worker or a queued/waiting job also keeps the lock.
    /// No ONTAP snapshots or external infrastructure are modified.
    /// </summary>
    public static async Task<bool> ReleaseCompletedLegacyLeaseAsync(
        DbContext db, ILogger logger, int interruptedCount,
        CancellationToken ct = default)
    {
        if (interruptedCount != 0) return false;
        // An outstanding native VM claim is durable recovery evidence.
        // Never auto-release the global lease while any per-VM attempt
        // is still owned or awaiting operator reconciliation.
        if (await db.Set<MigrationNativeAttemptLease>().AsNoTracking().AnyAsync(ct) ||
            await db.Set<MigrationNativeExecutionLease>().AsNoTracking().AnyAsync(ct))
            return false;
        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        // The cutover slot is a separate durable owner on the dedicated
        // migration store. Never infer its completion from a legacy Done row.
        if (await MigrationRecoveryEvidence.HasRetainedCutoverSlotsAsync(db, ct))
            return false;
        var lease = await db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (lease is null || lease.Mode != "LegacyWindows" || lease.Token == Guid.Empty)
            return false;

        string prefix = "auto-" + Environment.MachineName + "-";
        if (!lease.Owner.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var suffix = lease.Owner[prefix.Length..];
        int separator = suffix.IndexOf('-');
        if (separator <= 0 ||
            !int.TryParse(suffix[..separator], out int previousPid) ||
            previousPid <= 0 || previousPid == Environment.ProcessId)
            return false;

        // Never unlock a live owner on this machine. A recycled PID is
        // conservatively treated as active rather than risking a stolen lease.
        try
        {
            using var previous = System.Diagnostics.Process.GetProcessById(previousPid);
            if (!previous.HasExited) return false;
        }
        catch (ArgumentException) { /* PID no longer exists. */ }
        catch (InvalidOperationException) { /* Process already exited. */ }
        catch (System.ComponentModel.Win32Exception) { return false; }

        var statuses = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => x.Status != "Archived")
            .Select(x => x.Status).ToListAsync(ct);
        // A second restart can see a terminal Failed label without any
        // new interrupted rows. A failure or cancellation is not evidence
        // that a remote import/shutdown has finished. Only a nonempty clean
        // Done/Completed batch can be reconciled automatically.
        if (statuses.Count == 0 || statuses.Any(status =>
        {
            var value = (status ?? "").Trim().ToLowerInvariant();
            return value is not ("done" or "completed");
        })) return false;

        // A previous restart may already have changed Processing/Automation*
        // to Failed. On the next restart interruptedCount is then zero.
        // Preserve the original owner when that durable startup-recovery
        // receipt survives; a Failed label is not evidence that VMware,
        // ONTAP or Proxmox has finished an accepted operation.
        //
        // Also keep ownership while unfinished route/clone/stop evidence or
        // deferred ONTAP snapshot cleanup survives. Completed rows still
        // need their exact cleanup receipt before automatic reconciliation.
        // Compose the same predicates into the final atomic DELETE below,
        // so another instance cannot insert recovery evidence between a
        // preliminary SELECT and release.
        var retainedIds = MigrationRecoveryEvidence.QueueIdsRequiringRetention(db);
        var unresolvedRows = db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(job => job.Status != "Archived" &&
                ((job.Status.EndsWith("Failed") &&
                  db.Set<MigrationQueueLog>().Any(log =>
                      log.ItemId == job.Id && log.Step == "Startup recovery")) ||
                 (job.Status != "Done" && job.Status != "Completed" &&
                  retainedIds.Contains(job.Id)) ||
                 db.Set<MigrationQueueLog>().Any(p =>
                     p.ItemId == job.Id &&
                     p.Step == BareProx.Services.Migration.OntapNative.NativeOntapSnapshotCleanupWorker.PendingStep &&
                     p.DataJson != null &&
                     !db.Set<MigrationQueueLog>().Any(d =>
                         d.ItemId == p.ItemId &&
                         d.Step == BareProx.Services.Migration.OntapNative.NativeOntapSnapshotCleanupWorker.DeletedStep &&
                         d.DataJson == p.DataJson))));
        if (await unresolvedRows.AnyAsync(ct))
            return false;

        var stopTag = MigrationDistributedStopWatcher.LeaseTag(lease.Token);
        var releaseQuery = db.Set<MigrationRunLease>()
            .Where(x => x.Id == 1 && x.Token == lease.Token &&
                x.Mode == "LegacyWindows" && x.Owner == lease.Owner &&
                !db.Set<MigrationNativeAttemptLease>().Any() &&
                !db.Set<MigrationNativeExecutionLease>().Any() &&
                !unresolvedRows.Any() &&
                // Repeat the nonempty clean-success requirement under the
                // same SQL DELETE; a concurrent Failed/Canceled/queued row
                // keeps the original owner and all recovery evidence.
                db.Set<MigrationQueueItem>().Any(job =>
                    job.Status == "Done" || job.Status == "Completed") &&
                !db.Set<MigrationQueueItem>().Any(job =>
                    job.Status != "Archived" &&
                    job.Status != "Done" && job.Status != "Completed") &&
                !db.Set<MigrationQueueLog>().Any(log =>
                    log.Step == MigrationDistributedStopWatcher.RequestStep &&
                    log.DataJson == stopTag));
        if (db is BareProx.Data.MigrationDbContext)
            releaseQuery = releaseQuery.Where(x =>
                !db.Set<MigrationNativeCutoverLease>().Any());
        int deleted = await releaseQuery.ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        if (deleted == 1)
            logger.LogWarning("Restart reconciled a finished legacy run lease from an exited local owner. External snapshot cleanup is independent.");
        return deleted == 1;
    }
}
