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

using System.Data;
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Durable admission of powered-off manual QCOW2/RAW VMs into the original
/// NativeBatch singleton. This is a reservation primitive, NOT a dispatcher.
/// Neither source shutdown nor snapshot/clone/Proxmox operations occur here.
/// The original worker must later prove current source OFF, unchanged flat
/// VMDKs and its own Running/slot claims. The final ONTAP POST must use
/// the SAME immutable volume-specific snapshot as eligible Automatic
/// RAW/QCOW2 members, with separate exact Manual source/attempt proof.
/// The scheduler never impersonates a NativeWindows/Linux worker.
/// </summary>
internal static class NativeMixedManualCloneAdmission
{
    internal const string AdmissionStep = "NativeMixedManualCloneAdmission";

    internal sealed record Receipt(Guid BatchToken, Guid AttemptToken,
        int QueueId, int TargetVmId, string QueueSha256,
        string SourceVmxPath, string SourceBiosUuid, int DiskMode,
        string WorkerMode);

    internal static async Task<Receipt[]> ReserveAsync(
        MigrationDbContext db, int[] queueIds,
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(batch);
        if (!db.Database.IsSqlite() || batch.Mode != "NativeBatch" ||
            batch.Token == Guid.Empty || string.IsNullOrWhiteSpace(batch.Owner) ||
            queueIds is null || queueIds.Length is < 1 or > NativeMigrationConcurrencyPlan.MaximumParallelMigrations ||
            queueIds.Any(x => x <= 0) ||
            queueIds.Distinct().Count() != queueIds.Length)
            throw new InvalidDataException(
                "Manual clone admission requires an original SQLite NativeBatch and unique VMs within the configured migration maximum.");

        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false);
        await NativeParallelOwnership.RequireBatchAsync(db, batch, ct)
            .ConfigureAwait(false);

        var rows = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => queueIds.Contains(x.Id)).ToArrayAsync(ct).ConfigureAwait(false);
        if (rows.Length != queueIds.Length || rows.Any(x =>
            x.Status != "Queued" || x.NativeQcow2SelectedAtQueue ||
            x.OutputDiskModeAtQueue is not (2 or 3) ||
            x.VmId is not >= 100 ||
            x.ClusterIdAtQueue is not > 0 ||
            x.ProxmoxHostIdAtQueue is not > 0 ||
            x.MigrationSelectionIdAtQueue is not > 0 ||
            x.SelectedNetappVolumeIdAtQueue is not > 0 ||
            string.IsNullOrWhiteSpace(x.VmxPath) ||
            string.IsNullOrWhiteSpace(x.Uuid) ||
            string.IsNullOrWhiteSpace(x.DisksJson)))
            throw new InvalidDataException(
                "Only untouched, pinned manual QCOW2/RAW queue items can reserve native-batch clone ownership.");

        var existing = await MigrationRecoveryEvidence.QueueRowsHoldingSourceOrTarget(db)
            .Where(x => !queueIds.Contains(x.Id))
            .Select(x => new NativeQcow2SourceCollisionGuard.Identity(
                x.Id, x.Uuid, x.VmxPath))
            .ToArrayAsync(ct).ConfigureAwait(false);
        var planned = rows.Select(x => new NativeQcow2SourceCollisionGuard.Identity(
            x.Id, x.Uuid, x.VmxPath)).ToArray();
        NativeQcow2SourceCollisionGuard.AssertUncontested(planned, existing);
        NativeQcow2SourceCollisionGuard.AssertUncontested(planned, planned);
        var targetVmids = rows.Select(x => x.VmId).ToArray();
        if (targetVmids.Distinct().Count() != rows.Length ||
            await MigrationRecoveryEvidence.QueueRowsHoldingSourceOrTarget(db)
                .AnyAsync(x => !queueIds.Contains(x.Id) &&
                    targetVmids.Contains(x.VmId), ct))
            throw new InvalidOperationException(
                "Manual clone queue conflicts with a retained/active destination VMID.");

        var ids = rows.Select(x => x.Id).ToArray();
        if (await db.Set<MigrationNativeAttemptLease>().AnyAsync(x =>
                ids.Contains(x.QueueItemId), ct) ||
            await db.Set<MigrationNativeExecutionLease>().AnyAsync(x =>
                ids.Contains(x.QueueItemId), ct) ||
            await db.Set<MigrationNativeCutoverLease>().AnyAsync(x =>
                ids.Contains(x.QueueItemId), ct) ||
            await MigrationRecoveryEvidence.QueueIdsRequiringRetention(db)
                .AnyAsync(x => ids.Contains(x), ct) ||
            await db.Set<MigrationQueueLog>().AnyAsync(x =>
                ids.Contains(x.ItemId) && (
                    x.Step == AdmissionStep ||
                    x.Step == NativeMixedManualVmdkWorker.AdmissionStep ||
                    x.Step == NativeParallelOwnership.AdmissionStep ||
                    x.Step == "OperatorPendingCancel" ||
                    x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep ||
                    x.Step == NativeManualDiskExecutionService.StartedStep), ct))
            throw new InvalidOperationException(
                "Manual clone already has admission, stop, execution or recovery evidence.");

        var results = new List<Receipt>(rows.Length);
        foreach (var row in rows.OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id))
        {
            // A queued entry with []/duplicate/relative VMDK paths must not
            // reserve an original worker, even before live source attestation.
            // The later powered-off VMX check is still mandatory.
            _ = NativeQcow2QueuedDiskSourceParser.Parse(row.DisksJson);
            string bios = NativeVmwarePowerGuard.NormalizeBiosUuid(row.Uuid);
            if (bios.Length != 32 || !bios.All(Uri.IsHexDigit) ||
                row.VmxPath!.Length > 2048 || row.VmxPath.Any(char.IsControl))
                throw new InvalidDataException("Manual source BIOS UUID or VMX identity is invalid.");
            var attempt = Guid.NewGuid();
            var proof = new Receipt(batch.Token, attempt, row.Id, row.VmId!.Value,
                NativeVmdkQueueReceipt.Fingerprint(row), row.VmxPath, bios,
                row.OutputDiskModeAtQueue!.Value, "Manual");

            // All three ownership identities are persisted under the same
            // SERIALIZABLE transaction; no VM power or disk operation follows.
            // Reserved must be atomically transitioned to Running by the
            // future original manual worker after its independent power check.
            db.Set<MigrationNativeAttemptLease>().Add(new MigrationNativeAttemptLease
            {
                QueueItemId = row.Id, Token = attempt, Owner = batch.Owner,
                SourceBiosUuid = bios, SourceVmxPath = row.VmxPath,
                TargetVmId = row.VmId.Value, State = "Reserved",
                AcquiredUtc = DateTime.UtcNow
            });
            db.Set<MigrationNativeExecutionLease>().Add(new MigrationNativeExecutionLease
            {
                QueueItemId = row.Id, AttemptToken = attempt,
                RunLeaseToken = batch.Token,
                WorkerOwner = NativeParallelOwnership.Owner(attempt),
                Mode = "Manual", AcquiredUtc = DateTime.UtcNow
            });
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = row.Id, ServerName = row.Name, Utc = DateTime.UtcNow,
                Step = AdmissionStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(proof),
                Message = "Manual QCOW2/RAW reserved for native wave. Source remains powered off; no snapshot or conversion started."
            });
            results.Add(proof);
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return results.ToArray();
    }

    internal const string CutoverClaimStep = "NativeMixedManualCloneCutoverClaimed";

    /// <summary>
    /// Original manual worker transition under an already-frozen NativeBatch.
    /// The caller must pass ManualVmPowerPreflight.CheckQueuedAsync for the
    /// exact queued source. Its VMware/lockfile verification happens BEFORE
    /// the short SQLite write transaction. The original worker must recheck
    /// the live powered-off/flat source at each later ONTAP write boundary.
    ///
    /// Status, attempt state, original cutover slot and immutable admission
    /// receipt are committed together. No snapshot, clone, GuestPrep, source
    /// shutdown, or Proxmox action happens in this method. Missing/ambiguous
    /// preflight or ownership fails closed; no automatic retry of a claim.
    /// </summary>
    internal static async Task ClaimCutoverAsync(
        MigrationDbContext db, Receipt receipt,
        NativeQcow2DatabaseRunLeaseService.Lease batch, int maxParallel,
        Func<MigrationQueueItem, CancellationToken, Task> verifyManualPowerOff,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(verifyManualPowerOff);
        if (!db.Database.IsSqlite() || receipt.WorkerMode != "Manual" ||
            receipt.BatchToken != batch.Token || batch.Mode != "NativeBatch" ||
            receipt.AttemptToken == Guid.Empty || receipt.QueueId <= 0 ||
            receipt.DiskMode is not (2 or 3))
            throw new InvalidDataException(
                "Manual wave cutover requires its exact original batch, attempt and clone mode.");

        // Never hold SQLite's exclusive writer lock while asking vCenter or
        // Proxmox for a FRESH read-only source power/snapshot assessment.
        var original = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == receipt.QueueId, ct).ConfigureAwait(false);
        if (!await IsOriginalReservedAsync(db, receipt, batch, ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "Manual wave cutover has no exact, unmodified original reservation.");
        await verifyManualPowerOff(original, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        await using var tx = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false);
        // A concurrent Edit, Stop or another worker may have happened while
        // the power check was in flight. All checks are repeated on the same
        // serialized SQLite snapshot before changing a queue or lease state.
        if (!await IsOriginalReservedAsync(db, receipt, batch, ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "Manual wave claim changed after live source power check; no cutover authorized.");
        var row = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == receipt.QueueId, ct).ConfigureAwait(false);
        if (maxParallel is < 1 or > NativeMigrationConcurrencyPlan.MaximumParallelMigrations ||
            await NativeParallelOwnership.CountBusyDiskSlotsAsync(
                db, cutover: false, ct, batch.Token).ConfigureAwait(false) >= maxParallel ||
            await NativeParallelOwnership.CountBusyDiskSlotsAsync(
                db, cutover: true, ct, batch.Token).ConfigureAwait(false) >= maxParallel)
            throw new InvalidOperationException(
                "Original native-batch conversion capacity is unavailable.");

        int queueChanged = await db.Set<MigrationQueueItem>()
            .Where(x => x.Id == row.Id && x.Status == "Queued" &&
                !x.NativeQcow2SelectedAtQueue &&
                x.OutputDiskModeAtQueue == receipt.DiskMode &&
                x.VmId == receipt.TargetVmId &&
                x.VmxPath == receipt.SourceVmxPath &&
                x.Uuid == row.Uuid &&
                x.DisksJson == row.DisksJson &&
                db.Set<MigrationRunLease>().Any(lease =>
                    lease.Id == 1 && lease.Mode == "NativeBatch" &&
                    lease.Token == batch.Token && lease.Owner == batch.Owner))
            .ExecuteUpdateAsync(x => x.SetProperty(q => q.Status, "Processing"), ct)
            .ConfigureAwait(false);
        if (queueChanged != 1)
            throw new InvalidOperationException("Manual wave lost its original Queued status.");

        int attemptChanged = await db.Set<MigrationNativeAttemptLease>()
            .Where(x => x.QueueItemId == receipt.QueueId &&
                x.Token == receipt.AttemptToken &&
                x.Owner == batch.Owner &&
                x.State == "Reserved" &&
                x.TargetVmId == receipt.TargetVmId &&
                x.SourceVmxPath == receipt.SourceVmxPath &&
                x.SourceBiosUuid == receipt.SourceBiosUuid)
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.State, "Running"), ct)
            .ConfigureAwait(false);
        if (attemptChanged != 1)
            throw new InvalidOperationException("Manual wave original attempt was replaced.");

        // Per-VM slot is exclusively owned by this immutable Manual worker.
        // SQLite unique QueueItemId fences a second local/remote worker.
        db.Set<MigrationNativeCutoverLease>().Add(new MigrationNativeCutoverLease
        {
            QueueItemId = receipt.QueueId,
            AttemptToken = receipt.AttemptToken,
            BatchRunLeaseToken = batch.Token,
            Owner = NativeParallelOwnership.Owner(receipt.AttemptToken),
            ClusterId = row.ClusterIdAtQueue!.Value,
            TargetVmId = receipt.TargetVmId,
            AcquiredUtc = DateTime.UtcNow
        });
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = receipt.QueueId, ServerName = row.Name,
            Utc = DateTime.UtcNow, Level = "Info",
            Step = CutoverClaimStep,
            DataJson = JsonSerializer.Serialize(receipt),
            Message = "Original manual QCOW2/RAW worker claimed its exact batch cutover slot after a fresh powered-off source preflight. ONTAP snapshot not yet created."
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The exact, persisted manual plan must continue to match throughout
    /// every storage mutation, not only when the worker first acquires a
    /// cutover slot. An unknown/duplicated admission receipt is never proof.
    /// A running manual batch worker must have its own cutover slot and
    /// original Manual execution identity, not an automatic OS claim.
    /// </summary>
    internal static async Task<bool> IsOriginalRunningAsync(
        DbContext db, int queueId, Guid attempt, Guid batchToken,
        CancellationToken ct)
    {
        if (db is not MigrationDbContext || queueId <= 0 ||
            attempt == Guid.Empty || batchToken == Guid.Empty)
            return false;
        var receipts = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == AdmissionStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        if (receipts.Length != 1 || string.IsNullOrWhiteSpace(receipts[0]))
            return false;
        Receipt? proof;
        try { proof = JsonSerializer.Deserialize<Receipt>(receipts[0]!); }
        catch (JsonException) { return false; }
        if (proof is null || proof.QueueId != queueId ||
            proof.BatchToken != batchToken || proof.AttemptToken != attempt ||
            proof.WorkerMode != "Manual" || proof.DiskMode is not (2 or 3))
            return false;

        var row = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        if (row is null || row.Status != "Processing" ||
            row.NativeQcow2SelectedAtQueue ||
            row.OutputDiskModeAtQueue != proof.DiskMode ||
            row.VmId != proof.TargetVmId ||
            row.VmxPath != proof.SourceVmxPath ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(row.Uuid) != proof.SourceBiosUuid ||
            NativeVmdkQueueReceipt.Fingerprint(row) != proof.QueueSha256)
            return false;
        if (await db.Set<MigrationQueueLog>().AsNoTracking().CountAsync(x =>
                x.ItemId == queueId && x.Step == CutoverClaimStep &&
                x.DataJson == JsonSerializer.Serialize(proof), ct) != 1)
            return false;
        return await NativeParallelOwnership.OwnsAsync(
            db, queueId, attempt, batchToken,
            "Manual", NativeParallelOwnership.Owner(attempt), ct);
    }

    /// <summary>
    /// The manual converter can commit Done and atomically retire all three
    /// original per-VM leases just before its stop watcher finishes its poll.
    /// Recognize only the exact original admission and one verified terminal
    /// receipt, never infer completion from a Done label on its own.
    /// </summary>
    internal static async Task<bool> IsOriginalCompletedAsync(
        DbContext db, int queueId, Guid attempt, Guid batchToken,
        CancellationToken ct)
    {
        if (db is not MigrationDbContext || queueId <= 0 ||
            attempt == Guid.Empty || batchToken == Guid.Empty)
            return false;
        var admissions = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == AdmissionStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct);
        if (admissions.Length != 1 || string.IsNullOrWhiteSpace(admissions[0]))
            return false;
        Receipt? original;
        try { original = JsonSerializer.Deserialize<Receipt>(admissions[0]!); }
        catch (JsonException) { return false; }
        if (original is null || original.QueueId != queueId ||
            original.BatchToken != batchToken || original.AttemptToken != attempt ||
            original.WorkerMode != "Manual" || original.DiskMode is not (2 or 3))
            return false;
        var row = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueId, ct);
        if (row is null || row.Status != "Done" ||
            row.NativeQcow2SelectedAtQueue ||
            row.OutputDiskModeAtQueue != original.DiskMode ||
            row.VmId != original.TargetVmId ||
            row.VmxPath != original.SourceVmxPath ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(row.Uuid) != original.SourceBiosUuid ||
            NativeVmdkQueueReceipt.Fingerprint(row) != original.QueueSha256 ||
            await db.Set<MigrationNativeAttemptLease>().AnyAsync(x =>
                x.QueueItemId == queueId, ct) ||
            await db.Set<MigrationNativeExecutionLease>().AnyAsync(x =>
                x.QueueItemId == queueId, ct) ||
            await db.Set<MigrationNativeCutoverLease>().AnyAsync(x =>
                x.QueueItemId == queueId, ct))
            return false;
        var finishes = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == NativeMixedManualCloneWorker.FinishedStep &&
                x.Level == "Info")
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct);
        if (finishes.Length != 1 || string.IsNullOrWhiteSpace(finishes[0]))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(finishes[0]!);
            var root = doc.RootElement;
            return root.TryGetProperty("AttemptToken", out var completedAttempt) &&
                   completedAttempt.TryGetGuid(out var completedId) &&
                   completedId == attempt &&
                   root.TryGetProperty("BatchToken", out var completedBatch) &&
                   completedBatch.TryGetGuid(out var completedBatchId) &&
                   completedBatchId == batchToken &&
                   root.TryGetProperty("QueueSha256", out var fingerprint) &&
                   fingerprint.GetString() == original.QueueSha256;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>
    /// Read-only comparison for the future original worker. A matching
    /// reserved receipt does NOT itself authorize a snapshot or clone:
    /// the worker must acquire cutover ownership, verify current source-off
    /// and immutable disk chain, and enter the exact frozen wave first.
    /// </summary>
    internal static async Task<bool> IsOriginalReservedAsync(
        DbContext db, Receipt receipt,
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        if (db is not MigrationDbContext || receipt is null ||
            receipt.WorkerMode != "Manual" || receipt.BatchToken != batch.Token ||
            receipt.AttemptToken == Guid.Empty || receipt.QueueId <= 0 ||
            batch.Mode != "NativeBatch")
            return false;
        var item = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == receipt.QueueId, ct).ConfigureAwait(false);
        if (item is null || item.Status != "Queued" ||
            item.NativeQcow2SelectedAtQueue ||
            item.OutputDiskModeAtQueue is not (2 or 3) ||
            item.OutputDiskModeAtQueue != receipt.DiskMode ||
            item.VmId != receipt.TargetVmId ||
            item.VmxPath != receipt.SourceVmxPath ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid) != receipt.SourceBiosUuid ||
            NativeVmdkQueueReceipt.Fingerprint(item) != receipt.QueueSha256)
            return false;
        var payload = JsonSerializer.Serialize(receipt);
        return await db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(x =>
                    x.Id == 1 && x.Token == batch.Token &&
                    x.Mode == "NativeBatch" && x.Owner == batch.Owner, ct) &&
               await db.Set<MigrationQueueLog>().AsNoTracking().CountAsync(x =>
                    x.ItemId == receipt.QueueId && x.Step == AdmissionStep &&
                    x.DataJson == payload, ct) == 1 &&
               await db.Set<MigrationNativeAttemptLease>().AsNoTracking().AnyAsync(x =>
                    x.QueueItemId == receipt.QueueId &&
                    x.Token == receipt.AttemptToken && x.Owner == batch.Owner &&
                    x.State == "Reserved" &&
                    x.SourceBiosUuid == receipt.SourceBiosUuid &&
                    x.SourceVmxPath == receipt.SourceVmxPath &&
                    x.TargetVmId == receipt.TargetVmId, ct) &&
               await db.Set<MigrationNativeExecutionLease>().AsNoTracking().AnyAsync(x =>
                    x.QueueItemId == receipt.QueueId &&
                    x.AttemptToken == receipt.AttemptToken &&
                    x.RunLeaseToken == batch.Token &&
                    x.Mode == "Manual" &&
                    x.WorkerOwner == NativeParallelOwnership.Owner(receipt.AttemptToken), ct) &&
               !await db.Set<MigrationNativeCutoverLease>().AsNoTracking().AnyAsync(x =>
                    x.QueueItemId == receipt.QueueId, ct) &&
               !await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                    (x.ItemId == receipt.QueueId &&
                        x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep) ||
                    (x.Step == MigrationDistributedStopWatcher.RequestStep &&
                        x.DataJson == MigrationDistributedStopWatcher.LeaseTag(batch.Token)), ct);
    }
}
