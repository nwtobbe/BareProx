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
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Durable per-VM source/destination claims for a native batch. This service
/// does not authorize independent cutover or remove the singleton run lease.
/// Once the native workflow starts, an uncertain claim is NEVER expired or
/// deleted automatically. The original global lease remains authoritative.
/// </summary>
public sealed class NativeMigrationAttemptClaimService
{
    public sealed record Claim(int QueueItemId, Guid Token, string Owner,
        string SourceBiosUuid, string SourceVmxPath, int TargetVmId);

    private readonly DbContext _db;

    public NativeMigrationAttemptClaimService(DbContext db)
        => _db = db ?? throw new ArgumentNullException(nameof(db));

    public async Task<Claim> ReservePendingAsync(int queueId,
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        if (queueId <= 0 || batch.Token == Guid.Empty ||
            batch.Mode != "NativeBatch" || string.IsNullOrWhiteSpace(batch.Owner))
            throw new InvalidDataException("A native pending claim requires its exact batch lease.");

        await using var tx = await _db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false);
        await RequireBatchOwnerAsync(batch, ct).ConfigureAwait(false);

        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueId, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The queued native source no longer exists.");
        if (item.Status != "AutomationPending" ||
            !item.NativeQcow2SelectedAtQueue ||
            item.VmId is not >= 100 || string.IsNullOrWhiteSpace(item.VmxPath))
            throw new InvalidDataException("Only a frozen pending native job may acquire its VM claim.");

        // A manually changed queue status cannot erase an earlier native
        // attempt, a pending storage cleanup or an operator cancel/stop.
        // Reject BEFORE writing a new token or transferring the global
        // batch owner. The entire proof runs inside the same SERIALIZABLE
        // transaction as the VM source/VMID claim.
        if (await BareProx.Services.Migration.Recovery.MigrationRecoveryEvidence
                .QueueIdsRequiringRetention(_db)
                .AnyAsync(id => id == queueId, ct).ConfigureAwait(false) ||
            await _db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(log => log.ItemId == queueId &&
                    (log.Step == "OperatorPendingCancel" ||
                     log.Step == "NativeFailure" ||
                     log.Step == "NativeReadiness" ||
                     log.Step == BareProx.Services.Migration
                         .MigrationDistributedStopWatcher.NativeAttemptRequestStep),
                    ct).ConfigureAwait(false))
            throw new InvalidDataException(
                "Native VM has prior cancellation, failed readiness, stop or irreversible recovery evidence. Reconcile the original job; do not reissue an attempt.");

        var bios = NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid);
        if (bios.Length != 32 || bios.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("Native attempt claim requires a complete source BIOS UUID.");
        var vmx = item.VmxPath!;
        if (vmx.Length > 2048 || vmx.Any(char.IsControl))
            throw new InvalidDataException("Native attempt claim source VMX path is invalid.");

        if (await NativeParallelOwnership.IsAdmittedAsync(_db, queueId, batch, ct))
        {
            var plan = await NativeParallelOwnership.ReadPlanAsync(_db, item, batch, ct);
            // Disk-ready is the capacity handoff, not Done. Earlier wave
            // attempts still own their sources/VMIDs and guest verification
            // while only pre-disk-ready attempts consume preparation slots.
            if (await NativeParallelOwnership.CountBusyDiskSlotsAsync(
                    _db, cutover: false, ct, batch.Token) >= plan.MigrationLimit)
                throw new InvalidOperationException("The durable native migration preparation capacity is full.");
        }

        // The database has independent UNIQUE constraints for the BIOS UUID,
        // exact source VMX path and Proxmox VMID. A second dispatcher cannot
        // acquire any of those identities even if the preliminary read races.
        var claim = new Claim(queueId, Guid.NewGuid(), batch.Owner,
            bios, vmx, item.VmId.Value);
        _db.Set<MigrationNativeAttemptLease>().Add(new MigrationNativeAttemptLease
        {
            QueueItemId = claim.QueueItemId,
            Token = claim.Token,
            Owner = claim.Owner,
            SourceBiosUuid = claim.SourceBiosUuid,
            SourceVmxPath = claim.SourceVmxPath,
            TargetVmId = claim.TargetVmId,
            State = "Reserved",
            AcquiredUtc = DateTime.UtcNow
        });
        // The saved D3 Guest Prep revision (when present) is pinned in this
        // SAME serializable transaction as the original native VM claim.
        // No guest action is executed and no successful results are inferred.
        await GuestPrepPlanStore.PinAttemptWithinClaimAsync(
            _db, item, claim.Token, ct).ConfigureAwait(false);

        // The VM has crossed the per-VM capacity boundary. Commit the
        // operator-visible start receipt together with its exact durable
        // attempt claim, not in a second write between claim and worker.
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId,
            ServerName = item.Name,
            Utc = DateTime.UtcNow,
            Step = "MigrationSlot",
            Level = "Info",
            Message = "Migration slot acquired; starting preparation."
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return claim;
    }

    /// <summary>
    /// Prove that a Canceled row was canceled by the guarded operator
    /// endpoint BEFORE any native source/target claim or irreversible
    /// reservation. A status label alone never authorizes a dispatcher to
    /// skip a VM, advance its batch or surrender its shared owner.
    ///
    /// The original batch must have regained the exact singleton lease.
    /// This query is read-only and does not reconcile any external task.
    /// </summary>
    public static async Task<bool> IsProvenUnstartedCanceledAsync(
        DbContext db, int queueId,
        NativeQcow2DatabaseRunLeaseService.Lease batch,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(batch);
        if (queueId <= 0 || batch.Token == Guid.Empty ||
            batch.Mode != "NativeBatch" ||
            string.IsNullOrWhiteSpace(batch.Owner))
            return false;

        var token = batch.Token;
        var owner = batch.Owner;
        var globalStopTag = BareProx.Services.Migration
            .MigrationDistributedStopWatcher.LeaseTag(token);
        var recovery = BareProx.Services.Migration.Recovery
            .MigrationRecoveryEvidence.QueueIdsRequiringRetention(db);

        // A single composable query checks all database-only evidence
        // against one SQLite snapshot. Missing, ambiguous or stale
        // identity is always false. The caller never retries GuestPrep.
        return await db.Set<MigrationQueueItem>().AsNoTracking()
            .AnyAsync(job =>
                job.Id == queueId &&
                job.Status == "Canceled" &&
                job.NativeQcow2SelectedAtQueue &&
                db.Set<MigrationRunLease>().Any(run =>
                    run.Id == 1 && run.Token == token &&
                    run.Mode == "NativeBatch" && run.Owner == owner) &&
                !db.Set<MigrationNativeAttemptLease>().Any(claim =>
                    claim.QueueItemId == job.Id) &&
                !db.Set<MigrationNativeExecutionLease>().Any(ex =>
                    ex.QueueItemId == job.Id) &&
                !recovery.Contains(job.Id) &&
                !db.Set<MigrationQueueLog>().Any(log =>
                    log.ItemId == job.Id &&
                    log.Step == BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.NativeAttemptRequestStep) &&
                !db.Set<MigrationQueueLog>().Any(log =>
                    log.Step == BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.RequestStep &&
                    log.DataJson == globalStopTag) &&
                db.Set<MigrationQueueLog>().Any(log =>
                    log.ItemId == job.Id &&
                    log.Step == "OperatorPendingCancel" &&
                    log.Level == "Info"), ct).ConfigureAwait(false);
    }

    public async Task<bool> RequireClaimAsync(Claim claim, CancellationToken ct)
        => await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .AnyAsync(x => x.QueueItemId == claim.QueueItemId &&
                x.Token == claim.Token && x.Owner == claim.Owner &&
                x.SourceBiosUuid == claim.SourceBiosUuid &&
                x.SourceVmxPath == claim.SourceVmxPath &&
                x.TargetVmId == claim.TargetVmId &&
                x.State == "Reserved", ct).ConfigureAwait(false);

    /// <summary>
    /// Delete a claim only when no native reservation receipt was ever made,
    /// the job is still pending or failed, and the original batch owns the
    /// singleton lease. No guest or storage work starts before that receipt.
    /// </summary>
    public async Task<bool> ReleaseUnstartedAsync(Claim claim,
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false);
        await RequireBatchOwnerAsync(batch, ct).ConfigureAwait(false);
        var attemptStopTag = BareProx.Services.Migration
            .MigrationDistributedStopWatcher.NativeAttemptTag(claim.Token);
        var removed = await _db.Set<MigrationNativeAttemptLease>()
            .Where(x => x.QueueItemId == claim.QueueItemId &&
                x.Token == claim.Token && x.Owner == claim.Owner &&
                x.SourceBiosUuid == claim.SourceBiosUuid &&
                x.SourceVmxPath == claim.SourceVmxPath &&
                x.TargetVmId == claim.TargetVmId &&
                x.State == "Reserved" &&
                !_db.Set<MigrationNativeExecutionLease>().Any(ex =>
                    ex.QueueItemId == x.QueueItemId) &&
                // An operator's exact attempt stop is a retained recovery
                // fence, even when this worker never reached GuestPrep.
                // Do not silently retire its source/VMID ownership.
                !_db.Set<MigrationQueueLog>().Any(log =>
                    log.ItemId == x.QueueItemId &&
                    log.Step == BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                    log.DataJson == attemptStopTag) &&
                // An operator-canceled VM cannot be converted to Failed
                // by a stale status writer and then silently have its
                // previously retained source claim retired by this path.
                !_db.Set<MigrationQueueLog>().Any(log =>
                    log.ItemId == x.QueueItemId &&
                    log.Step == "OperatorPendingCancel") &&
                _db.Set<MigrationQueueItem>().Any(job =>
                    job.Id == x.QueueItemId &&
                    (job.Status == "AutomationPending" || job.Status == "Failed")) &&
                // Any irreversible clone/cutover/ONTAP cleanup intent
                // must retain the claim, even if the route receipt itself
                // was lost. Failure status alone is never release proof.
                !BareProx.Services.Migration.Recovery.MigrationRecoveryEvidence
                    .QueueIdsRequiringRetention(_db).Contains(x.QueueItemId))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return removed == 1;
    }

    /// <summary>
    /// Remove a claim after verified native Done and restoration of the exact
    /// batch lease. Never clear an in-progress or ambiguous claim.
    /// </summary>
    public async Task<bool> ReleaseVerifiedDoneAsync(Claim claim,
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false);
        await RequireBatchOwnerAsync(batch, ct).ConfigureAwait(false);
        // A source/VMID reservation and its separate OS execution owner
        // are retired together after verified Done and restoration of
        // the original batch token. A missing/wrong execution row must
        // leave both records available for manual recovery.
        var machine = Environment.MachineName;
        if (machine.Length > 64) machine = machine[..64];
        var expectedNativeOwner = machine + ":" + Environment.ProcessId + ":" +
            claim.Token.ToString("N");
        var stopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher
            .NativeAttemptTag(claim.Token);
        // A retained independent cutover slot cannot be discarded by
        // deleting the VM attempt/execution claims. Its exact completion
        // journal and retirement must be added to a separately verified
        // transaction before the cutover reservation is activated.
        // Legacy ApplicationDbContext does not map the dedicated-only table.
        var executionDelete = _db.Set<MigrationNativeExecutionLease>()
            .Where(x => x.QueueItemId == claim.QueueItemId &&
                x.AttemptToken == claim.Token &&
                x.RunLeaseToken == batch.Token &&
                x.WorkerOwner == expectedNativeOwner &&
                (x.Mode == "NativeWindows" || x.Mode == "NativeLinux") &&
                !_db.Set<MigrationQueueLog>().Any(stop =>
                    stop.ItemId == x.QueueItemId &&
                    stop.Step == BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                    stop.DataJson == stopTag) &&
                _db.Set<MigrationQueueItem>().Any(job =>
                    job.Id == x.QueueItemId && job.Status == "Done") &&
                _db.Set<MigrationQueueLog>().Any(log =>
                    log.ItemId == x.QueueItemId &&
                    log.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep));
        if (_db is MigrationDbContext)
            executionDelete = executionDelete.Where(x =>
                !_db.Set<MigrationNativeCutoverLease>().Any());
        var releasedExecution = await executionDelete.ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        if (releasedExecution != 1)
            return false;

        var attemptDelete = _db.Set<MigrationNativeAttemptLease>()
            .Where(x => x.QueueItemId == claim.QueueItemId &&
                x.Token == claim.Token && x.Owner == claim.Owner &&
                x.SourceBiosUuid == claim.SourceBiosUuid &&
                x.SourceVmxPath == claim.SourceVmxPath &&
                x.TargetVmId == claim.TargetVmId &&
                x.State == "Running" &&
                !_db.Set<MigrationQueueLog>().Any(stop =>
                    stop.ItemId == x.QueueItemId &&
                    stop.Step == BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                    stop.DataJson == stopTag) &&
                // Running is written in the same transaction as the
                // native route reservation, so a never-started claim
                // cannot be released as a verified completed cutover.
                _db.Set<MigrationQueueLog>().Any(log =>
                    log.ItemId == x.QueueItemId &&
                    log.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep) &&
                _db.Set<MigrationQueueItem>().Any(job =>
                    job.Id == x.QueueItemId && job.Status == "Done"));
        if (_db is MigrationDbContext)
            attemptDelete = attemptDelete.Where(x =>
                !_db.Set<MigrationNativeCutoverLease>().Any());
        var removed = await attemptDelete.ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        if (removed != 1)
            return false; // Dispose the transaction: restore the execution lease too.
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Prove a previously reserved native VM can receive the batch-to-OS
    /// lease handoff. This read precedes the first global lease UPDATE;
    /// no guest or storage action has started. The route reservation then
    /// transitions the exact claim to Running in the SAME SQL transaction.
    /// </summary>
    public static async Task RequireReservedBatchAttemptAsync(
        DbContext db, int queueId, Guid attemptId,
        string expectedBiosUuid, string expectedVmxPath,
        NativeQcow2DatabaseRunLeaseService.Lease batch,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(batch);
        if (queueId <= 0 || attemptId == Guid.Empty ||
            batch.Token == Guid.Empty || batch.Mode != "NativeBatch" ||
            string.IsNullOrWhiteSpace(batch.Owner) ||
            string.IsNullOrWhiteSpace(expectedVmxPath))
            throw new InvalidDataException(
                "Native handoff requires an exact reserved VM and original batch owner.");

        var bios = NativeVmwarePowerGuard.NormalizeBiosUuid(expectedBiosUuid);
        var queue = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        if (queue.Status != "AutomationPending" ||
            !queue.NativeQcow2SelectedAtQueue ||
            queue.NativeQcow2Override == false ||
            queue.VmId is not >= 100 ||
            !string.Equals(queue.VmxPath, expectedVmxPath, StringComparison.Ordinal) ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid) != bios)
            throw new InvalidOperationException(
                "Native batch handoff queue is no longer an untouched reserved source/target.");

        var stopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher
            .LeaseTag(batch.Token);
        var attemptStopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher
            .NativeAttemptTag(attemptId);
        if (!await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .AnyAsync(x => x.QueueItemId == queueId &&
                x.Token == attemptId && x.Owner == batch.Owner &&
                x.State == "Reserved" &&
                x.SourceBiosUuid == bios &&
                x.SourceVmxPath == expectedVmxPath &&
                x.TargetVmId == queue.VmId.Value &&
                // No native OS worker exists before route reservation
                // atomically advances this Reserved claim to Running.
                !db.Set<MigrationNativeExecutionLease>().Any(ex =>
                    ex.QueueItemId == x.QueueItemId) &&
                db.Set<MigrationRunLease>().Any(run =>
                    run.Id == 1 && run.Token == batch.Token &&
                    run.Mode == "NativeBatch" && run.Owner == batch.Owner) &&
                !db.Set<MigrationQueueLog>().Any(log =>
                    log.Step == BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.RequestStep &&
                    log.DataJson == stopTag) &&
                !db.Set<MigrationQueueLog>().Any(log =>
                    log.ItemId == queueId &&
                    log.Step == BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                    log.DataJson == attemptStopTag), ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "Native VM reservation or original batch lease was lost before ownership transfer. No guest work was authorized.");
    }

    /// <summary>
    /// Re-check exact Running VM ownership at every high-risk native boundary.
    /// The globally held batch remains authoritative until independent
    /// per-VM cutover ownership replaces it end to end. The SQL predicate
    /// validates the attempt, source/target, handoff and stop barrier together.
    /// Standalone callers do not use this batch-specific proof.
    /// </summary>
    public static async Task RequireRunningBatchAttemptAsync(
        DbContext db, int queueId, Guid attemptId,
        string expectedBiosUuid, string expectedVmxPath,
        string expectedMode,
        NativeQcow2DatabaseRunLeaseService.Lease batch,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(batch);
        if (queueId <= 0 || attemptId == Guid.Empty ||
            batch.Token == Guid.Empty || batch.Mode != "NativeBatch" ||
            string.IsNullOrWhiteSpace(batch.Owner) ||
            expectedMode is not ("NativeWindows" or "NativeLinux") ||
            string.IsNullOrWhiteSpace(expectedVmxPath))
            throw new InvalidDataException(
                "Native running claim requires an exact batch, VM and OS owner.");

        var bios = NativeVmwarePowerGuard.NormalizeBiosUuid(expectedBiosUuid);
        var queue = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        if (queue.VmId is not >= 100 ||
            !queue.NativeQcow2SelectedAtQueue ||
            queue.NativeQcow2Override == false ||
            !string.Equals(queue.VmxPath, expectedVmxPath, StringComparison.Ordinal) ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid) != bios)
            throw new InvalidOperationException(
                "Native running claim source or destination no longer matches the queued VM.");

        if (await NativeParallelOwnership.IsAdmittedAsync(db, queueId, batch, ct))
        {
            await NativeParallelOwnership.RequireBatchAsync(db, batch, ct);
            await NativeParallelOwnership.ReadPlanAsync(db, queue, batch, ct);
            if (!await NativeParallelOwnership.OwnsAsync(db, queueId, attemptId, batch.Token,
                    expectedMode, NativeParallelOwnership.Owner(attemptId), ct, requireCutover: false) ||
                !await db.Set<MigrationNativeAttemptLease>().AnyAsync(x =>
                    x.QueueItemId == queueId && x.Token == attemptId && x.Owner == batch.Owner &&
                    x.SourceBiosUuid == bios && x.SourceVmxPath == expectedVmxPath &&
                    x.TargetVmId == queue.VmId, ct))
                throw new InvalidOperationException("Exact parallel native VM ownership or stop fence changed.");
            return;
        }

        var machine = Environment.MachineName;
        if (machine.Length > 64) machine = machine[..64];
        var nativeOwner = machine + ":" + Environment.ProcessId + ":" +
            attemptId.ToString("N");
        var stopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher
            .LeaseTag(batch.Token);
        var attemptStopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher
            .NativeAttemptTag(attemptId);

        if (!await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .AnyAsync(x => x.QueueItemId == queueId &&
                x.Token == attemptId && x.Owner == batch.Owner &&
                x.State == "Running" &&
                x.SourceBiosUuid == bios &&
                x.SourceVmxPath == expectedVmxPath &&
                x.TargetVmId == queue.VmId.Value &&
                // One query checks the VM claim, native OS execution row,
                // original global owner and matching stop fences together.
                db.Set<MigrationNativeExecutionLease>().Any(ex =>
                    ex.QueueItemId == x.QueueItemId &&
                    ex.AttemptToken == attemptId &&
                    ex.RunLeaseToken == batch.Token &&
                    ex.WorkerOwner == nativeOwner &&
                    ex.Mode == expectedMode) &&
                db.Set<MigrationRunLease>().Any(run =>
                    run.Id == 1 && run.Token == batch.Token &&
                    run.Mode == expectedMode && run.Owner == nativeOwner) &&
                !db.Set<MigrationQueueLog>().Any(log =>
                    log.Step == BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.RequestStep &&
                    log.DataJson == stopTag) &&
                !db.Set<MigrationQueueLog>().Any(log =>
                    log.ItemId == queueId &&
                    log.Step == BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                    log.DataJson == attemptStopTag), ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "The native VM Running claim, exact batch handoff or stop barrier could not be verified. Guest or destination mutations are blocked.");

    }

    /// <summary>
    /// One actively awaited poller per dispatched VM. It uses a fresh
    /// migration-only EF scope on every check, never the worker's DbContext.
    /// A matching durable stop cancels ONLY the linked per-VM token; no
    /// global batch signal, database lease release, retry or remote cleanup.
    /// A database read failure while the VM may mutate external systems is
    /// also treated as an unsafe unknown and requests local cancellation.
    /// </summary>
    public static async Task WatchNativeAttemptStopAsync(
        IServiceScopeFactory scopes, int queueId, Guid attemptId,
        NativeQcow2DatabaseRunLeaseService.Lease batch,
        CancellationTokenSource workerCancellation,
        ILogger logger, CancellationToken monitorCancellation)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(workerCancellation);
        ArgumentNullException.ThrowIfNull(logger);
        if (queueId <= 0 || attemptId == Guid.Empty ||
            batch.Token == Guid.Empty || batch.Mode != "NativeBatch" ||
            string.IsNullOrWhiteSpace(batch.Owner))
            throw new ArgumentException(
                "Native stop watcher requires an exact queue, attempt and original batch.");
        var tag = BareProx.Services.Migration.MigrationDistributedStopWatcher
            .NativeAttemptTag(attemptId);
        var batchStopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher
            .LeaseTag(batch.Token);
        var machine = Environment.MachineName;
        if (machine.Length > 64) machine = machine[..64];
        var nativeOwner = machine + ":" + Environment.ProcessId + ":" +
            attemptId.ToString("N");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                monitorCancellation.ThrowIfCancellationRequested();
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider
                    .GetRequiredService<BareProx.Services.Migration.MigrationStoreDbContext>().Db;
                // The global batch stop and per-VM stop are separate
                // durable signals. An individual native worker must
                // honor EITHER exact fence, including one written by
                // another BareProx instance. Never treat an accepted
                // remote VMware/ONTAP/Proxmox job as terminated.
                var stop = await db.Set<MigrationQueueLog>().AsNoTracking()
                    .AnyAsync(x =>
                        (x.ItemId == queueId &&
                         x.Step == BareProx.Services.Migration
                             .MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                         x.DataJson == tag) ||
                        (x.Step == BareProx.Services.Migration
                             .MigrationDistributedStopWatcher.RequestStep &&
                         x.DataJson == batchStopTag), monitorCancellation)
                    .ConfigureAwait(false);
                if (stop)
                {
                    logger.LogWarning(
                        "Native queue {QueueId} received a durable attempt or batch cooperative stop fence. Local cancellation requested; remote operations remain unverified.",
                        queueId);
                    workerCancellation.Cancel();
                    return;
                }
                // Manual QCOW2/RAW has a durable Manual execution row
                // from admission and keeps the singleton in NativeBatch
                // throughout its cutover. It NEVER hands off to a native
                // Windows/Linux OS owner. Validate its COMPLETE original
                // immutable admission, Running claim, target slot, queue
                // fingerprint and global stop fence before polling again.
                // The old OS-only predicate incorrectly canceled every
                // legitimate Manual worker at the first two-second tick.
                var manualCloneAttempt = await db.Set<MigrationQueueLog>()
                    .AsNoTracking().AnyAsync(log =>
                        log.ItemId == queueId &&
                        log.Step == NativeMixedManualCloneAdmission.AdmissionStep,
                        monitorCancellation).ConfigureAwait(false);
                // The original singleton token stays constant during
                // NativeBatch -> OS -> NativeBatch handoffs. A Reserved
                // claim may briefly see the OS owner before the atomic
                // route/Running/OS-execution receipt commits, but it MUST
                // have no OS execution row yet. A Running claim requires
                // its exact OS execution row; the singleton can match that
                // OS owner, or be restored to NativeBatch ONLY after Done.
                // Inspect each permitted pairing in ONE SQL expression.
                // Do not mistake an OS-mode mismatch for a live worker or
                // silently retire a retained owner after interruption.
                var stillOwned = manualCloneAttempt
                    ? await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                        db, queueId, attemptId, batch.Token, monitorCancellation)
                        .ConfigureAwait(false)
                    : await db.Set<MigrationNativeAttemptLease>()
                    .AsNoTracking().AnyAsync(x =>
                        x.QueueItemId == queueId &&
                        x.Token == attemptId && x.Owner == batch.Owner &&
                        ((x.State == "Reserved" &&
                          !db.Set<MigrationNativeExecutionLease>().Any(ex =>
                              ex.QueueItemId == x.QueueItemId) &&
                          db.Set<MigrationRunLease>().Any(run =>
                              run.Id == 1 && run.Token == batch.Token &&
                              ((run.Mode == "NativeBatch" &&
                                run.Owner == batch.Owner) ||
                               ((run.Mode == "NativeWindows" ||
                                 run.Mode == "NativeLinux") &&
                                run.Owner == nativeOwner)))) ||
                         (x.State == "Running" &&
                          db.Set<MigrationNativeExecutionLease>().Any(ex =>
                              ex.QueueItemId == x.QueueItemId &&
                              ex.AttemptToken == attemptId &&
                              ex.RunLeaseToken == batch.Token &&
                              ex.WorkerOwner == nativeOwner &&
                              (ex.Mode == "NativeWindows" ||
                               ex.Mode == "NativeLinux") &&
                              db.Set<MigrationRunLease>().Any(run =>
                                  run.Id == 1 && run.Token == batch.Token &&
                                  ((run.Mode == ex.Mode &&
                                    run.Owner == ex.WorkerOwner) ||
                                   (run.Mode == "NativeBatch" &&
                                    run.Owner == batch.Owner &&
                                    (db.Set<MigrationQueueLog>().Any(admission =>
                                        admission.ItemId == queueId &&
                                        admission.Step == NativeParallelOwnership.AdmissionStep &&
                                        admission.DataJson == batchStopTag) ||
                                     db.Set<MigrationQueueItem>().Any(job =>
                                        job.Id == queueId && job.Status == "Done")))))))),
                        monitorCancellation).ConfigureAwait(false);
                if (!stillOwned)
                {
                    // Manual Done atomically retires attempt/execution/slot
                    // leases while this monitor may still be between ticks.
                    // A terminal Done with exact original admission and
                    // unique conversion receipt is a successful exit, not
                    // ownership theft; do NOT cancel its finishing worker.
                    if (manualCloneAttempt &&
                        await NativeMixedManualCloneAdmission.IsOriginalCompletedAsync(
                            db, queueId, attemptId, batch.Token, monitorCancellation)
                            .ConfigureAwait(false))
                        return;
                    var reason = manualCloneAttempt
                        ? "Manual QCOW2/RAW original Running admission, immutable queue plan, cutover slot or NativeBatch lease no longer matches. Local worker cancellation requested; external work is not certified stopped."
                        : "Native OS attempt, original handoff or batch lease no longer matches. Local worker cancellation requested; external work is not certified stopped.";
                    db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                        ItemId = queueId, Utc = DateTime.UtcNow,
                        Step = "NativeAttemptOwnershipMonitor", Level = "Error",
                        Message = reason
                    });
                    await db.SaveChangesAsync(monitorCancellation).ConfigureAwait(false);
                    logger.LogWarning("Native queue {QueueId}: {Reason}", queueId, reason);
                    workerCancellation.Cancel();
                    return;
                }
            } while (await timer.WaitForNextTickAsync(monitorCancellation)
                .ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (monitorCancellation.IsCancellationRequested)
        {
            // Normal disposal after the worker and its child operations unwind.
        }
        catch (Exception failure)
        {
            logger.LogError(failure,
                "Native queue {QueueId} could not observe its durable stop ledger; local attempt cancellation requested and recovery must retain ownership.",
                queueId);
            try { workerCancellation.Cancel(); }
            catch (Exception cancelError)
            {
                logger.LogError(cancelError,
                    "Native queue {QueueId} local cancellation callbacks failed; durable recovery evidence must be retained.",
                    queueId);
            }
        }
    }

    private async Task RequireBatchOwnerAsync(
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        var tag = BareProx.Services.Migration.MigrationDistributedStopWatcher.LeaseTag(batch.Token);
        if (!await _db.Set<MigrationRunLease>().AsNoTracking()
            .AnyAsync(x => x.Id == 1 && x.Token == batch.Token &&
                x.Mode == "NativeBatch" && x.Owner == batch.Owner, ct).ConfigureAwait(false) ||
            await _db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(x => x.Step ==
                    BareProx.Services.Migration.MigrationDistributedStopWatcher.RequestStep &&
                    x.DataJson == tag, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "Native batch claim refused: the durable batch owner was lost or stopped.");
    }
}
