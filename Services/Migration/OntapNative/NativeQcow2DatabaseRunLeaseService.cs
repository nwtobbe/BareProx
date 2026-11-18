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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Dormant cross-instance SQL owner. INSERT of singleton primary key Id=1
/// is the atomic mutex across BareProx processes that share this database.
/// A crashed process NEVER releases by age; manual VMware/ONTAP/Proxmox
/// recovery and explicitly authorized lease reconciliation are required.
///
/// Acquiring this row alone DOES NOT make migration safe: the future single
/// dispatcher must acquire it for ALL manual, legacy and native workflows,
/// and hold it until every worker finishes. This service intentionally has
/// no auto-cleanup, timeout expiry, theft or force-unlock API.
/// </summary>
public sealed class NativeQcow2DatabaseRunLeaseService
{
    public sealed record Lease(Guid Token, string Mode, string Owner, DateTime AcquiredUtc);
    private readonly DbContext _db;

    public NativeQcow2DatabaseRunLeaseService(MigrationStoreDbContext store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _db = store.Db;
    }

    public async Task<Lease> AcquireAsync(
        string mode, string owner, CancellationToken ct)
    {
        if (mode is not ("SnapshotCleanup" or "LegacyWindows" or "NativeWindows" or
            "NativeLinux" or "NativeBatch" or "Manual" or "LegacyResume") ||
            string.IsNullOrWhiteSpace(owner) ||
            owner.Length > 128 || owner.Any(char.IsControl))
            throw new InvalidDataException("Migration lease requires an approved mode and non-secret owner identity.");

        // An independent native OR manual run may coexist with already
        // witnessed exited failures. The failed attempt/VMID/source remains
        // reserved; the manual queue preflight separately forbids collisions.
        // A LIVE, stopped, orphaned or unproven native worker still blocks ALL
        // modes. This does not permit overlapping NativeBatch and Manual:
        // the singleton MigrationRunLease remains exclusive.
        var anyNativeOwners =
            await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                .AnyAsync(ct).ConfigureAwait(false) ||
            await _db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                .AnyAsync(ct).ConfigureAwait(false) ||
            await BareProx.Services.Migration.Recovery.MigrationRecoveryEvidence
                .HasRetainedCutoverSlotsAsync(_db, ct).ConfigureAwait(false);
        if (anyNativeOwners && (mode is not ("NativeBatch" or "Manual") ||
            !await BareProx.Services.Migration.Planning.NativeParallelOwnership
                .OnlyExitedFailedOwnersRemainAsync(_db, ct).ConfigureAwait(false)))
            throw new InvalidOperationException(
                "Unsettled native ownership blocks admission. Independent manual/native " +
                "runs require verified exited failed owners, and must use different VMware sources and Proxmox VMIDs.");

        var lease = new Lease(Guid.NewGuid(), mode, owner, DateTime.UtcNow);
        if (lease.Token == Guid.Empty)
            throw new InvalidOperationException("Migration lease token missing.");

        // Do NOT do SELECT-then-INSERT; two instances could pass SELECT.
        // The SQLite/SQL primary-key uniqueness makes the INSERT atomic.
        _db.Set<MigrationRunLease>().Add(new MigrationRunLease
        {
            Id = 1,
            Token = lease.Token,
            Mode = lease.Mode,
            Owner = lease.Owner,
            AcquiredUtc = lease.AcquiredUtc
        });
        try
        {
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex)
        {
            _db.ChangeTracker.Clear();
            throw new InvalidOperationException(
                "A migration lease is already held or lease persistence failed. " +
                "Do not retry automatically; inspect active migration workers and database ownership.", ex);
        }
        return lease;
    }

    public async Task<Lease?> ReadAsync(CancellationToken ct)
    {
        var row = await _db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct).ConfigureAwait(false);
        return row is null ? null :
            new Lease(row.Token, row.Mode, row.Owner, row.AcquiredUtc);
    }

    /// <summary>
    /// Called ONLY by the original fully drained NativeBatch dispatcher after
    /// its complete frozen-batch terminal/exit audit. Keep FailedRetained
    /// attempt/OS/cutover rows and snapshots untouched, but release the
    /// singleton lease so unrelated future native batches can proceed.
    /// SQLite serializable transaction binds the exact owner, frozen statuses,
    /// absence of stop requests and the settled-failure witness to DELETE.
    /// No GET/startup path may release a crashed or unidentified batch.
    /// </summary>
    public async Task<bool> ReleaseSettledNativeBatchAsync(
        Guid token, string owner, IReadOnlyCollection<int> frozenIds,
        CancellationToken ct, string expectedMode = "NativeBatch")
    {
        if (_db is not MigrationDbContext || token == Guid.Empty ||
            expectedMode is not ("NativeBatch" or "LegacyWindows") ||
            string.IsNullOrWhiteSpace(owner) || frozenIds is null ||
            frozenIds.Count > 256 ||
            (frozenIds.Count == 0 && expectedMode != "NativeBatch"))
            return false;
        var ids = frozenIds.Distinct().ToArray();
        if (ids.Length != frozenIds.Count || ids.Any(id => id <= 0))
            return false;

        await using var tx = await _db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        var original = await _db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (original is null || original.Token != token ||
            original.Mode != expectedMode || original.Owner != owner)
            return false;

        var stopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher.LeaseTag(token);
        // If EVERY original VM was excluded by a read-only power-state
        // check, the dispatcher holds a NativeBatch singleton with ZERO
        // admitted workers. Releasing it is safe only if not one member
        // was admitted and no native execution/cutover ever claimed THIS
        // owner token. Historical failed-exited owners remain protected
        // by OnlyExitedFailedOwnersRemainAsync below. Never allow the
        // zero-member exception for the legacy route.
        if (ids.Length == 0 && (
            await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(log =>
                log.Step == BareProx.Services.Migration.Planning.NativeParallelOwnership.AdmissionStep &&
                log.DataJson == stopTag, ct) ||
            await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(log =>
                log.Step == BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.AdmissionStep &&
                log.DataJson != null && log.DataJson.StartsWith(stopTag + "|"), ct) ||
            await _db.Set<MigrationNativeExecutionLease>().AnyAsync(ex =>
                ex.RunLeaseToken == token, ct) ||
            await _db.Set<MigrationNativeCutoverLease>().AnyAsync(slot =>
                slot.BatchRunLeaseToken == token, ct)))
            return false;
        // LegacyWindows is accepted ONLY after this exact NativeBatch passed
        // its prior native terminal audit and atomically handed off the same
        // owner token. This does not change standalone legacy admission.
        if (expectedMode == "LegacyWindows" &&
            !await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(log =>
                log.Step == BareProx.Services.Migration.Planning.NativeParallelOwnership.AdmissionStep &&
                log.DataJson == stopTag, ct))
            return false;

        var rows = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.Status })
            .ToListAsync(ct);
        if (rows.Count != ids.Length || rows.Any(x =>
                expectedMode == "NativeBatch"
                    ? x.Status != "Done" && x.Status != "Canceled" &&
                      !(x.Status?.EndsWith("Failed", StringComparison.OrdinalIgnoreCase) ?? false)
                    : x.Status is not ("Done" or "Completed" or "Canceled" or
                        "Cancelled" or "AutomationCanceled" or "AutomationCancelled") &&
                      !(x.Status?.EndsWith("Failed", StringComparison.OrdinalIgnoreCase) ?? false)))
            return false;
        if (expectedMode == "LegacyWindows" &&
            await _db.Set<MigrationQueueItem>().AsNoTracking().AnyAsync(job =>
                job.Status != "Done" && job.Status != "Completed" &&
                job.Status != "Archived" && job.Status != "Failed" &&
                job.Status != "Canceled" && job.Status != "Cancelled" &&
                job.Status != "AutomationCanceled" &&
                job.Status != "AutomationCancelled" &&
                !job.Status.EndsWith("Failed"), ct))
            return false;

        if (!await BareProx.Services.Migration.Planning.NativeParallelOwnership
                .OnlyExitedFailedOwnersRemainAsync(_db, ct))
            return false;
        if (expectedMode == "NativeBatch")
        {
            // Mixed powered-off manual VMDK workers are not native GuestPrep
            // attempts, but they MUST be included in the exact batch audit.
            // Their durable admission and Done receipts substitute for native
            // route/OS lease receipts; an uncertain external snapshot/import
            // outcome permanently fences this batch pending operator review.
            var tag = BareProx.Services.Migration.MigrationDistributedStopWatcher.LeaseTag(token);
            var mixed = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.Step == BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.AdmissionStep &&
                    x.DataJson != null && x.DataJson.StartsWith(tag + "|"))
                .Select(x => x.ItemId).ToListAsync(ct);
            if (mixed.Distinct().Count() != mixed.Count ||
                mixed.Any(id => !ids.Contains(id)) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                    mixed.Contains(x.ItemId) &&
                    x.Step == BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.RecoveryStep, ct))
                return false;
            foreach (var mixedId in mixed)
            {
                var status = rows.Single(x => x.Id == mixedId).Status;
                var expectedStep = status == "Done"
                    ? BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.DoneStep
                    : status == "Failed"
                        ? BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.FailedStep
                        : status == "Canceled"
                            ? BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.CanceledStep
                            : "";
                if (string.IsNullOrEmpty(expectedStep) ||
                    await _db.Set<MigrationQueueLog>().AsNoTracking().CountAsync(x =>
                        x.ItemId == mixedId && x.Step == expectedStep &&
                        x.DataJson == tag, ct) != 1)
                    return false;
                if (status == "Canceled" &&
                    (await _db.Set<MigrationQueueLog>().AsNoTracking().CountAsync(x =>
                         x.ItemId == mixedId && x.Step == "OperatorPendingCancel" &&
                         x.DataJson == tag, ct) != 1 ||
                     await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                         x.ItemId == mixedId &&
                         (x.Step == "NativeMixedManualSafetySnapshotIntent" ||
                          x.Step == BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.DoneStep ||
                          x.Step == BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.FailedStep ||
                          x.Step == BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.RecoveryStep), ct) ||
                     await _db.Set<MigrationNativeAttemptLease>().AnyAsync(x => x.QueueItemId == mixedId, ct) ||
                     await _db.Set<MigrationNativeExecutionLease>().AnyAsync(x => x.QueueItemId == mixedId, ct) ||
                     await _db.Set<MigrationNativeCutoverLease>().AnyAsync(x => x.QueueItemId == mixedId, ct)))
                    return false;
            }
        }
        if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(log =>
                log.Step == BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep &&
                log.DataJson == stopTag, ct))
            return false;

        // The row still matches the original batch owner inside this write
        // transaction; no other process can acquire it before commit.
        var deleted = await _db.Set<MigrationRunLease>()
            .Where(x => x.Id == 1 && x.Token == token &&
                x.Mode == expectedMode && x.Owner == owner &&
                !_db.Set<MigrationQueueLog>().Any(log =>
                    log.Step == BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep &&
                    log.DataJson == stopTag))
            .ExecuteDeleteAsync(ct);
        if (deleted != 1) return false;
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Complete an operator Stop only after the original NativeBatch
    /// dispatcher records all of its child tasks exited. Retire the GLOBAL
    /// mutex; never discard stopped-VM source/target/clone recovery claims.
    /// This method does not assert external ONTAP/VMware job completion.
    /// </summary>
    public async Task<bool> ReleaseStoppedNativeBatchAfterExitAsync(
        Guid token, string owner, CancellationToken ct)
    {
        if (_db is not MigrationDbContext || token == Guid.Empty ||
            string.IsNullOrWhiteSpace(owner))
            return false;
        await using var tx = await _db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        var run = await _db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (run is null || run.Token != token || run.Mode != "NativeBatch" ||
            run.Owner != owner)
            return false;
        var tag = BareProx.Services.Migration.MigrationDistributedStopWatcher.LeaseTag(token);
        var logs = _db.Set<MigrationQueueLog>().AsNoTracking();
        if (await logs.CountAsync(x =>
                x.Step == BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep &&
                x.DataJson == tag, ct) != 1 ||
            await logs.CountAsync(x =>
                x.Step == "OperatorDistributedNativeWorkerExited" &&
                x.DataJson == tag, ct) != 1)
            return false;

        // All original batch members, including manual-only QCOW2/RAW,
        // are recovered from persistent admission receipts, never the
        // process-local queue playback session.
        var nativeIds = await logs.Where(x =>
                x.Step == BareProx.Services.Migration.Planning.NativeParallelOwnership.AdmissionStep &&
                x.DataJson == tag).Select(x => x.ItemId).ToArrayAsync(ct);
        var vmdkIds = await logs.Where(x =>
                x.Step == BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.AdmissionStep &&
                x.DataJson != null && x.DataJson.StartsWith(tag + "|"))
            .Select(x => x.ItemId).ToArrayAsync(ct);
        var manualReceipts = await logs.Where(x =>
                x.Step == BareProx.Services.Migration.Planning.NativeMixedManualCloneAdmission.AdmissionStep &&
                x.DataJson != null)
            .Select(x => new { x.ItemId, x.DataJson }).ToArrayAsync(ct);
        var manual = new Dictionary<int, BareProx.Services.Migration.Planning.NativeMixedManualCloneAdmission.Receipt>();
        foreach (var entry in manualReceipts)
        {
            BareProx.Services.Migration.Planning.NativeMixedManualCloneAdmission.Receipt? receipt;
            try
            {
                receipt = System.Text.Json.JsonSerializer.Deserialize<
                    BareProx.Services.Migration.Planning.NativeMixedManualCloneAdmission.Receipt>(
                    entry.DataJson!);
            }
            catch (System.Text.Json.JsonException) { return false; }
            if (receipt is null || receipt.BatchToken != token) continue;
            if (receipt.QueueId != entry.ItemId || receipt.WorkerMode != "Manual" ||
                receipt.AttemptToken == Guid.Empty || !manual.TryAdd(entry.ItemId, receipt))
                return false;
        }
        var ids = nativeIds.Concat(vmdkIds).Concat(manual.Keys).Distinct().ToArray();
        if (ids.Length > 256 ||
            ids.Length != nativeIds.Length + vmdkIds.Length + manual.Count)
            return false;
        if (ids.Length == 0)
        {
            // Stop may arrive during read-only readiness, BEFORE the first
            // immutable admission. Original dispatcher exit is recorded
            // above; no VM has been allowed to change source/destination.
            // Retire this otherwise permanently held singleton only when
            // there is not a single original attempt, execution or cutover
            // claim for its owner. Leave untouched pending queue rows intact.
            if (await _db.Set<MigrationNativeAttemptLease>()
                    .AnyAsync(x => x.Owner == owner, ct) ||
                await _db.Set<MigrationNativeExecutionLease>()
                    .AnyAsync(x => x.RunLeaseToken == token, ct) ||
                await _db.Set<MigrationNativeCutoverLease>()
                    .AnyAsync(x => x.BatchRunLeaseToken == token, ct))
                return false;
            if (await _db.Set<MigrationRunLease>()
                    .Where(x => x.Id == 1 && x.Token == token &&
                        x.Mode == "NativeBatch" && x.Owner == owner)
                    .ExecuteDeleteAsync(ct) != 1)
                return false;
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                ItemId = 0, Utc = DateTime.UtcNow,
                Step = "OperatorStoppedNativeBatchReleased", DataJson = tag,
                Level = "Info",
                Message = "Stop occurred before any VM admission. Original dispatcher exit and absence of all attempted execution claims verified; global queue lock retired, no VM or external disk operations were replayed."
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        var rows = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id)).ToArrayAsync(ct);
        if (rows.Length != ids.Length) return false;

        // Stop may be requested before the scheduler starts a reserved VM.
        // After its original dispatcher EXIT, untouched admissions are
        // terminally canceled rather than blocking the global lock forever.
        // The old attempt is never replayed. An irreversible receipt, slot
        // or Processing state always blocks this shortcut.
        foreach (var row in rows.Where(x =>
            x.Status == "Queued" || x.Status == "AutomationPending"))
        {
            // The reserved original Manual claim itself is expected here;
            // reject irreversible evidence, not the claim we are proving.
            if (await logs.AnyAsync(x => x.ItemId == row.Id &&
                    (x.Step == BareProx.Services.Migration.Planning.NativeMixedManualCloneWorker.SafetyIntentStep ||
                     x.Step == "NativeMixedManualSafetySnapshotIntent" ||
                     x.Step == "RawCutoverIntent" || x.Step == "VmdkCutoverIntent" ||
                     x.Step == BareProx.Services.Migration.OntapNative.NativeManualDiskExecutionService.StartedStep ||
                     x.Step == BareProx.Services.Migration.OntapNative.NativeQcow2ExclusiveQueueReservationService.ReceiptStep ||
                     x.Step == BareProx.Services.Migration.OntapNative.NativeOntapSnapshotCleanupWorker.PendingStep ||
                     x.Step == BareProx.Services.Migration.MigrationStoppedJobReleaseService.RetainedStep ||
                     x.Step == BareProx.Services.Migration.MigrationDistributedStopWatcher.NativeAttemptRequestStep), ct))
                return false;
            var claim = await _db.Set<MigrationNativeAttemptLease>()
                .SingleOrDefaultAsync(x => x.QueueItemId == row.Id, ct);
            var execution = await _db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == row.Id, ct);
            if (manual.TryGetValue(row.Id, out var receipt))
            {
                // Reserved original manual worker never reached its source
                // mutation boundary. No converter, snapshot or cutover slot.
                if (claim is null || claim.Token != receipt.AttemptToken ||
                    claim.Owner != owner || claim.State != "Reserved" ||
                    execution is null || execution.Mode != "Manual" ||
                    execution.AttemptToken != receipt.AttemptToken ||
                    execution.RunLeaseToken != token ||
                    await _db.Set<MigrationNativeCutoverLease>()
                        .AnyAsync(x => x.QueueItemId == row.Id, ct))
                    return false;
                claim.State = BareProx.Services.Migration.Planning.NativeParallelOwnership.FailedRetainedState;
                _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = row.Id, ServerName = row.Name, Utc = DateTime.UtcNow,
                    Step = BareProx.Services.Migration.Planning.NativeParallelOwnership.FailedExitStep,
                    DataJson = BareProx.Services.Migration.MigrationDistributedStopWatcher.NativeAttemptTag(receipt.AttemptToken),
                    Level = "Warning",
                    Message = "Original Manual wave dispatcher exited before this reserved VM started. No snapshot/clone/import intent was recorded; attempt canceled and source/target recovery identity retained."
                });
            }
            else if (claim is not null || execution is not null ||
                await _db.Set<MigrationNativeCutoverLease>()
                    .AnyAsync(x => x.QueueItemId == row.Id, ct))
                return false;
            var statusUpdated = await _db.Set<MigrationQueueItem>()
                .Where(x => x.Id == row.Id && x.Status == row.Status)
                .ExecuteUpdateAsync(x => x.SetProperty(q => q.Status, "Canceled"), ct);
            if (statusUpdated != 1) return false;
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = row.Id, ServerName = row.Name, Utc = DateTime.UtcNow,
                Step = "OperatorStoppedUnstartedAdmission", DataJson = tag,
                Level = "Warning",
                Message = "Original stopped dispatcher exited before this queue item started. Admission canceled without VMware, ONTAP or Proxmox cutover work."
            });
        }
        await _db.SaveChangesAsync(ct);

        var terminal = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.Status }).ToArrayAsync(ct);
        if (terminal.Length != ids.Length || terminal.Any(x =>
                x.Status != "Done" && x.Status != "Canceled" &&
                !(x.Status?.EndsWith("Failed", StringComparison.OrdinalIgnoreCase) ?? false)))
            return false;
        var originalBatch = new Lease(token, "NativeBatch", owner, run.AcquiredUtc);
        foreach (var row in terminal.Where(x => x.Status != "Done"))
        {
            if (await BareProx.Services.Migration.Planning.NativeParallelOwnership
                    .HasExitedFailureAsync(_db, row.Id, originalBatch, ct))
                continue;
            if (await logs.AnyAsync(x => x.ItemId == row.Id &&
                    x.Step == "OperatorStoppedUnstartedAdmission" && x.DataJson == tag, ct))
                continue;
            var vmdkStep = row.Status == "Canceled"
                ? BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.CanceledStep
                : BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.FailedStep;
            if (!vmdkIds.Contains(row.Id) ||
                await logs.CountAsync(x => x.ItemId == row.Id &&
                    x.Step == vmdkStep && x.DataJson == tag, ct) != 1 ||
                await logs.AnyAsync(x => x.ItemId == row.Id &&
                    x.Step == BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.RecoveryStep, ct))
                return false;
        }
        if (!await BareProx.Services.Migration.Planning.NativeParallelOwnership
                .OnlyExitedFailedOwnersRemainAsync(_db, ct))
            return false;
        // Stop should clear safe, already-stopped per-VM reservations too.
        // For manual QCOW2/RAW stopped BEFORE the disk/conversion route
        // began, every original worker has exited, and no clone/import
        // intent exists. The completed safety snapshot remains on ONTAP.
        // If any clone/RAW/QCOW2 intent exists, retain all its VM claims.
        foreach (var row in terminal.Where(x =>
            x.Status == "Canceled" && manual.ContainsKey(x.Id)))
        {
            var routeStarted = await logs.AnyAsync(x => x.ItemId == row.Id &&
                (x.Step == BareProx.Services.Migration.OntapNative.NativeManualDiskExecutionService.StartedStep ||
                 x.Step == "RawCutoverIntent" || x.Step == "VmdkCutoverIntent" ||
                 x.Step == BareProx.Services.Migration.OntapNative.NativeQcow2ExclusiveQueueReservationService.ReceiptStep), ct);
            if (routeStarted) continue;

            var receipt = manual[row.Id];
            var attempt = await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == row.Id, ct);
            var execution = await _db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == row.Id, ct);
            var slot = await _db.Set<MigrationNativeCutoverLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == row.Id, ct);
            if (attempt?.Token != receipt.AttemptToken ||
                attempt.State != BareProx.Services.Migration.Planning.NativeParallelOwnership.FailedRetainedState ||
                attempt.Owner != owner ||
                execution?.AttemptToken != receipt.AttemptToken ||
                execution.Mode != "Manual" || execution.RunLeaseToken != token ||
                (slot is not null &&
                 (slot.AttemptToken != receipt.AttemptToken ||
                  slot.BatchRunLeaseToken != token)))
                return false;

            if (slot is not null &&
                await _db.Set<MigrationNativeCutoverLease>()
                    .Where(x => x.QueueItemId == row.Id &&
                        x.AttemptToken == receipt.AttemptToken &&
                        x.BatchRunLeaseToken == token)
                    .ExecuteDeleteAsync(ct) != 1)
                return false;
            if (await _db.Set<MigrationNativeExecutionLease>()
                    .Where(x => x.QueueItemId == row.Id &&
                        x.AttemptToken == receipt.AttemptToken &&
                        x.RunLeaseToken == token && x.Mode == "Manual")
                    .ExecuteDeleteAsync(ct) != 1 ||
                await _db.Set<MigrationNativeAttemptLease>()
                    .Where(x => x.QueueItemId == row.Id &&
                        x.Token == receipt.AttemptToken &&
                        x.Owner == owner &&
                        x.State == BareProx.Services.Migration.Planning.NativeParallelOwnership.FailedRetainedState)
                    .ExecuteDeleteAsync(ct) != 1)
                return false;
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = row.Id, Utc = DateTime.UtcNow, Level = "Info",
                Step = "OperatorStoppedManualPreconversionReleased",
                DataJson = BareProx.Services.Migration.MigrationDistributedStopWatcher.NativeAttemptTag(receipt.AttemptToken),
                Message = "Stop verified original Manual conversion never started. Stopped attempt, OS and cutover reservations released; safety snapshots, queue history and existing VM files kept."
            });
        }
        // All admitted local workers have exited. The singleton is released;
        // unresolved per-VM FailedRetained claims and snapshots stay intact.
        if (await _db.Set<MigrationRunLease>()
                .Where(x => x.Id == 1 && x.Token == token &&
                    x.Mode == "NativeBatch" && x.Owner == owner)
                .ExecuteDeleteAsync(ct) != 1)
            return false;
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = 0, Utc = DateTime.UtcNow,
            Step = "OperatorStoppedNativeBatchReleased", DataJson = tag,
            Level = "Info",
            Message = "Stop completed and the exact global migration queue lock released after worker exit. Uncertain per-VM source/VMID claims, snapshots and remote jobs remain protected."
        });
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Only the exact lease owner can release its row. A future worker
    /// must invoke this AFTER its final journal/log update, never in
    /// advance of outstanding child tasks or a live cutover.
    /// </summary>
    public async Task<bool> ReleaseOwnedAsync(Guid token, CancellationToken ct)
    {
        if (token == Guid.Empty)
            throw new ArgumentException("A nonempty owned lease token is required.", nameof(token));
        // One atomic DELETE statement, with a NOT EXISTS stop-journal
        // guard. Do not release an owned lease if another instance already
        // requested cancellation, even if the local worker missed the poll.
        // This prevents SELECT/DELETE races with a concurrent stop request.
        var stopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher.LeaseTag(token);
        var releaseQuery = _db.Set<MigrationRunLease>()
            .Where(x => x.Id == 1 && x.Token == token &&
                !_db.Set<MigrationNativeAttemptLease>().Any() &&
                !_db.Set<MigrationNativeExecutionLease>().Any() &&
                !_db.Set<MigrationQueueLog>().Any(log =>
                    log.Step == BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep &&
                    log.DataJson == stopTag));
        // Include the dedicated-only cutover table in the SAME atomic DELETE.
        // A separate preliminary read would leave a slot-insert/release race.
        if (_db is MigrationDbContext)
            releaseQuery = releaseQuery.Where(x =>
                !_db.Set<MigrationNativeCutoverLease>().Any());
        return await releaseQuery.ExecuteDeleteAsync(ct).ConfigureAwait(false) == 1;
    }
    /// <summary>
    /// Manual queue release is more restrictive than generic owned release.
    /// The caller must await every frozen worker and provide its exact run ID.
    /// A prior read-only terminal audit is insufficient: a competing process
    /// could change a queue row or journal between audit and lease DELETE.
    /// Verify the full frozen set and distinct exact-run terminal receipts in
    /// the SAME SQL DELETE predicate that checks owner and stop fences.
    /// This does not retry guest, ONTAP or Proxmox operations.
    /// </summary>
    public async Task<bool> ReleaseVerifiedManualBatchAsync(
        Guid token, string runId, IReadOnlyCollection<int> frozenQueueItemIds,
        CancellationToken ct)
    {
        if (token == Guid.Empty || !Guid.TryParseExact(runId, "N", out _) ||
            frozenQueueItemIds is null || frozenQueueItemIds.Count == 0)
            throw new InvalidDataException("Manual lease release requires an exact run and nonempty frozen batch.");

        var ids = frozenQueueItemIds.Distinct().ToArray();
        if (ids.Length != frozenQueueItemIds.Count || ids.Any(id => id <= 0))
            throw new InvalidDataException("Manual lease release requires distinct valid queue IDs.");

        var expectedDoneMessage = "Processing done (run " + runId + ")";
        var stopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher.LeaseTag(token);

        // Count is safe here because ids are unique and queue item Id is a
        // primary key. Distinct journal ItemIds require one exact terminal
        // receipt for EACH frozen queue ID, not just a matching total of logs.
        // No separate SELECT/DELETE window is permitted.
        // If a preceding native batch left failed-retained attempt rows,
        // prove all their ORIGINAL workers have exited before releasing the
        // new manual batch. Use the same SERIALIZABLE SQLite transaction as
        // the release DELETE; do not silently discard historical owner rows.
        await using var releaseTx = await _db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        if (_db is MigrationDbContext &&
            !await BareProx.Services.Migration.Planning.NativeParallelOwnership
                .OnlyExitedFailedOwnersRemainAsync(_db, ct).ConfigureAwait(false))
            return false;
        var releaseQuery = _db.Set<MigrationRunLease>()
            .Where(lease => lease.Id == 1 && lease.Token == token &&
                lease.Mode == "Manual" &&
                _db.Set<MigrationQueueItem>().Count(job =>
                    ids.Contains(job.Id) && job.Status == "Done") == ids.Length &&
                _db.Set<MigrationQueueLog>()
                    .Where(log => ids.Contains(log.ItemId) &&
                        log.Step == "Item" && log.Level == "Info" &&
                        log.Message == expectedDoneMessage)
                    .Select(log => log.ItemId).Distinct().Count() == ids.Length &&
                !_db.Set<MigrationQueueLog>().Any(log =>
                    log.Step == BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep &&
                    log.DataJson == stopTag));
        // Native failed-retained rows are intact and were proved against the
        // same snapshot of SQLite above. With no such rows the proof also
        // requires empty attempt/execution/cutover inventories.
        var released = await releaseQuery.ExecuteDeleteAsync(ct).ConfigureAwait(false) == 1;
        if (released) await releaseTx.CommitAsync(ct).ConfigureAwait(false);
        return released;
    }

    /// <summary>
    /// Release the exact batch token when the awaited native worker has
    /// returned in a terminal Failed state. The dispatcher owns the decision:
    /// this method never guesses from a persisted failure or lease age.
    /// </summary>
    public async Task<bool> ReleaseFailedNativeDispatchAsync(
        Guid token, string batchOwner, CancellationToken ct)
    {
        if (token == Guid.Empty || string.IsNullOrWhiteSpace(batchOwner))
            throw new InvalidDataException("Native failure release requires exact batch ownership.");
        var current = await ReadAsync(ct).ConfigureAwait(false);
        if (current is null || current.Token != token ||
            !(current.Mode == "NativeBatch" && current.Owner == batchOwner ||
              current.Mode is "NativeWindows" or "NativeLinux" &&
              current.Owner.StartsWith(Environment.MachineName[..Math.Min(Environment.MachineName.Length, 64)] + ":" + Environment.ProcessId + ":", StringComparison.Ordinal)))
            return false;
        var stopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher.LeaseTag(token);
        // A failed *individual* native VM is not proof that the frozen
        // native batch has completed. Do not release while any queue item
        // still requires dispatch, when failed/canceled items retain a
        // storage/route intent, or when exact stop/cancel evidence is
        // inconsistent. The final normal batch audit performs its stricter
        // per-VM Done/Canceled proof and owns the successful release path.
        var retained = BareProx.Services.Migration.Recovery
            .MigrationRecoveryEvidence.QueueIdsRequiringRetention(_db);
        var releaseQuery = _db.Set<MigrationRunLease>()
            .Where(x => x.Id == 1 && x.Token == token &&
                x.Mode == current.Mode && x.Owner == current.Owner &&
                !_db.Set<MigrationNativeAttemptLease>().Any() &&
                !_db.Set<MigrationNativeExecutionLease>().Any() &&
                !_db.Set<MigrationQueueItem>().Any(job =>
                    job.Status != "Done" && job.Status != "Completed" &&
                    job.Status != "Archived" &&
                    job.Status != "Canceled" && job.Status != "Cancelled" &&
                    job.Status != "AutomationCanceled" &&
                    job.Status != "AutomationCancelled" &&
                    !job.Status.EndsWith("Failed")) &&
                !_db.Set<MigrationQueueItem>().Any(job =>
                    job.Status != "Done" && job.Status != "Completed" &&
                    job.Status != "Archived" && retained.Contains(job.Id)) &&
                !_db.Set<MigrationQueueItem>().Any(job =>
                    job.Status != "Done" && job.Status != "Completed" &&
                    job.Status != "Archived" &&
                    _db.Set<MigrationQueueLog>().Any(log =>
                        log.ItemId == job.Id &&
                        log.Step == BareProx.Services.Migration
                            .MigrationDistributedStopWatcher.NativeAttemptRequestStep)) &&
                !_db.Set<MigrationQueueLog>().Any(log =>
                    log.Step == BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep &&
                    log.DataJson == stopTag));
        if (_db is MigrationDbContext)
            releaseQuery = releaseQuery.Where(x =>
                !_db.Set<MigrationNativeCutoverLease>().Any());
        return await releaseQuery.ExecuteDeleteAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Atomically change only the *owner metadata* of an existing singleton
    /// lease, preserving its secret token and original acquisition time.
    /// A native batch transfers NativeBatch -> NativeWindows/Linux before
    /// source preparation; a fully proven Done returns it to NativeBatch.
    /// No timeout-based stealing, delete/reinsert or unverified release.
    /// </summary>
    public async Task<bool> TransferOwnedAsync(
        Guid token, string expectedMode, string expectedOwner,
        string newMode, string newOwner, CancellationToken ct,
        int? nativeQueueId = null, Guid? nativeAttemptId = null,
        IReadOnlyCollection<int>? settledNativeFailureIds = null)
    {
        if (token == Guid.Empty ||
            string.IsNullOrWhiteSpace(expectedOwner) ||
            string.IsNullOrWhiteSpace(newOwner) ||
            expectedOwner.Length > 128 || newOwner.Length > 128 ||
            expectedOwner.Any(char.IsControl) || newOwner.Any(char.IsControl) ||
            !((expectedMode == "NativeBatch" &&
               newMode is "NativeWindows" or "NativeLinux" or "LegacyWindows") ||
              (expectedMode is "NativeWindows" or "NativeLinux" &&
               newMode == "NativeBatch")))
            throw new InvalidDataException(
                "Only an exact owned native batch/OS handoff is permitted.");
        // The same exact stop barrier as ReleaseOwnedAsync applies to
        // native-to-legacy and native batch ownership handoffs. It must be
        // part of the UPDATE predicate, not a racy preliminary SELECT.
        var stopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher.LeaseTag(token);
        var nativeForward = expectedMode == "NativeBatch" &&
            (newMode is "NativeWindows" or "NativeLinux");
        var nativeReturn = (expectedMode is "NativeWindows" or "NativeLinux") &&
            newMode == "NativeBatch";
        if (nativeQueueId.HasValue != nativeAttemptId.HasValue ||
            (nativeQueueId.HasValue &&
                (nativeQueueId.Value <= 0 ||
                 nativeAttemptId!.Value == Guid.Empty ||
                 !(nativeForward || nativeReturn) ||
                 !(nativeForward ? newOwner : expectedOwner).EndsWith(
                     ":" + nativeAttemptId.Value.ToString("N"),
                     StringComparison.Ordinal))))
            throw new InvalidDataException(
                "A native VM batch handoff requires an exact source queue and attempt identity.");

        var candidate = _db.Set<MigrationRunLease>()
            .Where(x => x.Id == 1 && x.Token == token &&
                x.Mode == expectedMode && x.Owner == expectedOwner &&
                !_db.Set<MigrationQueueLog>().Any(log =>
                    log.Step == BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep &&
                    log.DataJson == stopTag));

        if (nativeQueueId.HasValue)
        {
            // Both batch -> OS and verified OS -> batch handoffs
            // atomically check the exact attempt claim and its stop fence.
            // In particular, a late stop after successful guest verification
            // must not silently advance the batch to the next source VM.
            var queueId = nativeQueueId.Value;
            var attemptId = nativeAttemptId!.Value;
            var attemptStopTag = BareProx.Services.Migration
                .MigrationDistributedStopWatcher.NativeAttemptTag(attemptId);
            var requiredClaimOwner = nativeForward ? expectedOwner : newOwner;
            var requiredClaimState = nativeForward ? "Reserved" : "Running";
            candidate = candidate.Where(x =>
                _db.Set<MigrationNativeAttemptLease>().Any(claim =>
                    claim.QueueItemId == queueId &&
                    claim.Token == attemptId &&
                    claim.Owner == requiredClaimOwner &&
                    claim.State == requiredClaimState) &&
                !_db.Set<MigrationQueueLog>().Any(log =>
                    log.ItemId == queueId &&
                    log.Step == BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                    log.DataJson == attemptStopTag));
            if (nativeReturn)
                candidate = candidate.Where(x =>
                    _db.Set<MigrationQueueItem>().Any(job =>
                        job.Id == queueId && job.Status == "Done") &&
                    _db.Set<MigrationNativeExecutionLease>().Any(ex =>
                        ex.QueueItemId == queueId &&
                        ex.AttemptToken == attemptId &&
                        ex.RunLeaseToken == token &&
                        ex.WorkerOwner == expectedOwner &&
                        ex.Mode == expectedMode) &&
                    _db.Set<MigrationQueueLog>().Any(log =>
                        log.ItemId == queueId &&
                        log.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep));
        }

        // A dormant dedicated cutover slot must never be bypassed by a
        // different batch, attempt, worker, or queue item during either
        // NativeBatch -> OS or verified OS -> NativeBatch handoff. Legacy
        // MainDB has no such table: do not issue this query against it.
        // A single global native OS owner is still mandatory; parallel
        // dispatch is NOT enabled by this optional reservation proof.
        if (_db is MigrationDbContext)
        {
            if (nativeQueueId.HasValue)
            {
                var queueId = nativeQueueId.Value;
                var attemptId = nativeAttemptId!.Value;
                var expectedWorkerOwner = nativeForward ? newOwner : expectedOwner;
                candidate = candidate.Where(x =>
                    !_db.Set<MigrationNativeCutoverLease>().Any(slot =>
                        slot.QueueItemId != queueId ||
                        slot.AttemptToken != attemptId ||
                        slot.BatchRunLeaseToken != token ||
                        slot.Owner != expectedWorkerOwner ||
                        !_db.Set<MigrationNativeAttemptLease>().Any(attempt =>
                            attempt.QueueItemId == slot.QueueItemId &&
                            attempt.Token == slot.AttemptToken &&
                            attempt.TargetVmId == slot.TargetVmId) ||
                        !_db.Set<MigrationQueueItem>().Any(job =>
                            job.Id == slot.QueueItemId &&
                            job.VmId == slot.TargetVmId &&
                            job.ClusterIdAtQueue == slot.ClusterId)));
            }
            else
            {
                // Non-native or unscoped handoffs cannot inherit someone
                // else's cutover ownership, even after a process restart.
                var settledIds = settledNativeFailureIds?.Distinct().ToArray() ?? Array.Empty<int>();
                bool settledHandoff = expectedMode == "NativeBatch" && newMode == "LegacyWindows" && settledIds.Length > 0;
                candidate = candidate.Where(x =>
                    !_db.Set<MigrationNativeCutoverLease>().Any(slot =>
                        !settledHandoff || !settledIds.Contains(slot.QueueItemId) ||
                        slot.BatchRunLeaseToken != token ||
                        !_db.Set<MigrationNativeAttemptLease>().Any(a => a.QueueItemId == slot.QueueItemId &&
                            a.Token == slot.AttemptToken && a.Owner == expectedOwner &&
                            a.State == BareProx.Services.Migration.Planning.NativeParallelOwnership.FailedRetainedState) ||
                        !_db.Set<MigrationNativeExecutionLease>().Any(ex => ex.QueueItemId == slot.QueueItemId &&
                            ex.AttemptToken == slot.AttemptToken && ex.RunLeaseToken == token &&
                            ex.WorkerOwner == slot.Owner)));
            }
        }

        var count = await candidate.ExecuteUpdateAsync(x => x
            .SetProperty(row => row.Mode, newMode)
            .SetProperty(row => row.Owner, newOwner), ct)
            .ConfigureAwait(false);
        return count == 1;
    }

}
