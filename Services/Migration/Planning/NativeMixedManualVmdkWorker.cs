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
using BareProx.Services.Migration;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// A powered-off manual existing-VMDK VM may consume a native batch's
/// normal dynamic migration slot. It is NOT a native guest-preparation worker:
/// never power on VMware, require VMware Tools, or join a clone snapshot.
/// The original NativeBatch singleton owns every disk/VM write. A durable
/// per-queue plan and exact terminal receipt fence crashes and batch release.
/// Manual QCOW2/RAW use their own independent per-VM clone snapshot and cleanup.
/// </summary>
internal sealed class NativeMixedManualVmdkWorker(
    IServiceScopeFactory scopes, int id,
    NativeQcow2DatabaseRunLeaseService.Lease batch, ILogger logger)
{
    internal const string AdmissionStep = "NativeMixedManualAdmission";
    internal const string DoneStep = "NativeMixedManualWorkerDone";
    internal const string CanceledStep = "NativeMixedManualWorkerCanceled";
    internal const string FailedStep = "NativeMixedManualWorkerFailed";
    internal const string RecoveryStep = "NativeMixedManualRecoveryRetained";

    private readonly TaskCompletionSource diskReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool claimed;
    private string? originalFingerprint;
    private Task? originalCutover;

    internal Task WaitForDisksReadyAsync(CancellationToken ct) =>
        diskReady.Task.WaitAsync(ct);

    internal static async Task AdmitAsync(
        MigrationDbContext db, int[] ids,
        NativeQcow2DatabaseRunLeaseService.Lease batch,
        CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || batch.Mode != "NativeBatch" ||
            ids.Length is < 1 or > NativeMigrationConcurrencyPlan.MaximumParallelMigrations ||
            ids.Distinct().Count() != ids.Length)
            throw new InvalidDataException("Mixed manual admission requires a bounded original native batch.");

        await using var tx = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct);
        await NativeParallelOwnership.RequireBatchAsync(db, batch, ct);
        var rows = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        if (rows.Count != ids.Length || rows.Any(x =>
                x.Status != "Queued" || x.NativeQcow2SelectedAtQueue ||
                x.OutputDiskModeAtQueue != 0 || x.VmId is not >= 100 ||
                string.IsNullOrWhiteSpace(x.Uuid) || string.IsNullOrWhiteSpace(x.VmxPath)))
            throw new InvalidDataException("Only untouched manual existing-VMDK jobs can join a native batch.");

        var nonterminal = await MigrationRecoveryEvidence.QueueRowsHoldingSourceOrTarget(db)
            .Where(x => !ids.Contains(x.Id))
            .Select(x => new { x.Id, x.Uuid, x.VmxPath, x.VmId }).ToListAsync(ct);
        foreach (var row in rows)
        {
            if (nonterminal.Any(x => x.VmId == row.VmId))
                throw new InvalidOperationException(
                    "Manual queued VMID conflicts with another retained or active migration.");
            NativeQcow2SourceCollisionGuard.AssertUncontested(
                new[] { new NativeQcow2SourceCollisionGuard.Identity(row.Id, row.Uuid, row.VmxPath) },
                nonterminal.Select(x => new NativeQcow2SourceCollisionGuard.Identity(x.Id, x.Uuid, x.VmxPath)).ToArray());
        }
        if (rows.Select(x => x.VmId).Distinct().Count() != rows.Count)
            throw new InvalidOperationException("Two manual jobs share the same destination VMID.");
        NativeQcow2SourceCollisionGuard.AssertUncontested(
            rows.Select(x => new NativeQcow2SourceCollisionGuard.Identity(x.Id, x.Uuid, x.VmxPath)).ToArray(),
            rows.Select(x => new NativeQcow2SourceCollisionGuard.Identity(x.Id, x.Uuid, x.VmxPath)).ToArray());

        string tag = MigrationDistributedStopWatcher.LeaseTag(batch.Token);
        foreach (var row in rows)
        {
            if (await db.Set<MigrationQueueLog>().AnyAsync(log =>
                    log.ItemId == row.Id &&
                    (log.Step == AdmissionStep || log.Step == DoneStep ||
                     log.Step == FailedStep || log.Step == RecoveryStep), ct) ||
                await db.Set<MigrationNativeAttemptLease>().AnyAsync(x => x.QueueItemId == row.Id, ct) ||
                await db.Set<MigrationNativeExecutionLease>().AnyAsync(x => x.QueueItemId == row.Id, ct) ||
                await db.Set<MigrationNativeCutoverLease>().AnyAsync(x => x.QueueItemId == row.Id, ct))
                throw new InvalidOperationException("Manual wave entry has existing execution or recovery intent.");

            // DataJson binds the immutable queued plan to the exact original
            // NativeBatch token. Re-checked at the status claim and BEFORE
            // every external storage write; never replay on restart.
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = row.Id, ServerName = row.Name, Utc = DateTime.UtcNow,
                Step = AdmissionStep, Level = "Info",
                DataJson = tag + "|" + NativeVmdkQueueReceipt.Fingerprint(row),
                Message = "Powered-off manual existing-VMDK VM admitted to a native wave slot; waiting for its original worker."
            });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task RequireOwnerAsync(MigrationDbContext db,
        MigrationQueueItem row, CancellationToken ct)
    {
        await NativeParallelOwnership.RequireBatchAsync(db, batch, ct);
        if (row.Id != id || row.Status != "Processing" || row.NativeQcow2SelectedAtQueue ||
            row.OutputDiskModeAtQueue != 0 || originalFingerprint is null ||
            NativeVmdkQueueReceipt.Fingerprint(row) != originalFingerprint ||
            !await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.ItemId == id && x.Step == AdmissionStep &&
                x.DataJson == MigrationDistributedStopWatcher.LeaseTag(batch.Token) +
                    "|" + originalFingerprint, ct))
            throw new InvalidOperationException("Manual VMDK wave lost its original immutable worker/plan ownership.");
        ct.ThrowIfCancellationRequested();
    }

    internal async Task StageAsync(CancellationToken ct)
    {
        using var playbackWorker = MigrationQueuePlayback.EnterWorker(id);
        try
        {
            await MigrationQueuePlayback.WaitIfPausedAsync(ct);
            await using var scope = scopes.CreateAsyncScope();
            var db = (MigrationDbContext)scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
            // Wait without holding a SQLite write transaction or claiming a VM.
            await NativeManualOntapStartGate.WaitAsync(scope.ServiceProvider, id, ct);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await NativeParallelOwnership.RequireBatchAsync(db, batch, ct);
            var row = await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == id, ct);
            if (row.Status == "Canceled")
            {
                // An exact, serialized OperatorPendingCancel beat the first
                // Queued -> Processing claim. Acknowledge the cancellation
                // from the ORIGINAL scheduled worker, without snapshots or
                // importer calls, so the batch can prove that it drained.
                var tag = MigrationDistributedStopWatcher.LeaseTag(batch.Token);
                if (await db.Set<MigrationQueueLog>().CountAsync(x =>
                        x.ItemId == id && x.Step == AdmissionStep &&
                        x.DataJson != null && x.DataJson.StartsWith(tag + "|"), ct) != 1 ||
                    await db.Set<MigrationQueueLog>().CountAsync(x =>
                        x.ItemId == id && x.Step == "OperatorPendingCancel" &&
                        x.DataJson == tag, ct) != 1 ||
                    await db.Set<MigrationQueueLog>().AnyAsync(x =>
                        x.ItemId == id && (x.Step == "NativeMixedManualSafetySnapshotIntent" ||
                            x.Step == DoneStep || x.Step == FailedStep ||
                            x.Step == RecoveryStep || x.Step == CanceledStep), ct) ||
                    await db.Set<MigrationNativeAttemptLease>().AnyAsync(x => x.QueueItemId == id, ct) ||
                    await db.Set<MigrationNativeExecutionLease>().AnyAsync(x => x.QueueItemId == id, ct) ||
                    await db.Set<MigrationNativeCutoverLease>().AnyAsync(x => x.QueueItemId == id, ct))
                    throw new InvalidOperationException("Canceled manual wave worker lacks the exact unstarted batch cancellation proof.");
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = id, ServerName = row.Name, Utc = DateTime.UtcNow,
                    Step = CanceledStep, Level = "Info", DataJson = tag,
                    Message = "Original manual VMDK worker skipped an operator-canceled, unstarted queue item. No ONTAP or Proxmox write was initiated."
                });
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                diskReady.TrySetResult();
                return;
            }
            var fingerprint = NativeVmdkQueueReceipt.Fingerprint(row);
            string receipt = MigrationDistributedStopWatcher.LeaseTag(batch.Token) + "|" + fingerprint;
            if (row.Status != "Queued" || row.OutputDiskModeAtQueue != 0 ||
                row.NativeQcow2SelectedAtQueue || !await db.Set<MigrationQueueLog>().AnyAsync(x =>
                    x.ItemId == id && x.Step == AdmissionStep && x.DataJson == receipt, ct))
                throw new InvalidOperationException("Manual wave plan changed before the worker claim.");
            int changed = await db.Set<MigrationQueueItem>()
                .Where(x => x.Id == id && x.Status == "Queued" &&
                    x.OutputDiskModeAtQueue == 0 && !x.NativeQcow2SelectedAtQueue &&
                    db.Set<MigrationRunLease>().Any(owner =>
                        owner.Id == 1 && owner.Token == batch.Token &&
                        owner.Mode == "NativeBatch" && owner.Owner == batch.Owner))
                .ExecuteUpdateAsync(x => x.SetProperty(q => q.Status, "Processing"), ct);
            if (changed != 1)
                throw new InvalidOperationException("Manual wave lost its exact queue claim.");
            await tx.CommitAsync(ct);
            originalFingerprint = fingerprint;
            claimed = true;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(error, "Mixed manual VMDK queue {QueueId} failed before cutover.", id);
            await RecordFailureAsync(error, externalStarted: false);
        }
    }

    // Register the ORIGINAL importer task before the wave can advance.
    // A canceled batch must await this same task even when its HTTP/SSH
    // calls do not immediately honor cancellation. Never dispose a scope
    // while a Proxmox write may still be running.
    internal Task CutoverAsync(CancellationToken ct)
    {
        if (originalCutover is not null)
            throw new InvalidOperationException("Manual worker cutover already started.");
        originalCutover = RunCutoverAsync(ct);
        return originalCutover;
    }

    internal async Task DrainAsync()
    {
        var task = originalCutover;
        if (task is null) return;
        try { await task.ConfigureAwait(false); }
        catch (Exception error)
        {
            logger.LogWarning(error,
                "Manual wave queue {QueueId} exited with an unsettled result; retained batch owner requires recovery.", id);
        }
    }

    private async Task RunCutoverAsync(CancellationToken ct)
    {
        if (!claimed) { diskReady.TrySetResult(); return; }
        using var playbackWorker = MigrationQueuePlayback.EnterWorker(id);
        bool externalStarted = false;
        try
        {
            await MigrationQueuePlayback.WaitIfPausedAsync(ct);
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = (MigrationDbContext)services.GetRequiredService<MigrationStoreDbContext>().Db;
            var item = await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == id, ct);
            await RequireOwnerAsync(db, item, ct);
            await services.GetRequiredService<ManualVmPowerPreflight>().CheckWithSnapshotInventoryAsync(item, ct);
            await RequireOwnerAsync(db, item, ct);
            var target = await MigrationQueuedTargetResolver.ReadAsync(db, item, ct);
            if (target.SelectedNetappVolumeId is not > 0)
                throw new InvalidOperationException("Manual VMDK import requires an exact pinned ONTAP safety snapshot volume.");

            // Record irreversible-operation intent BEFORE asking ONTAP to
            // create a snapshot. Unknown HTTP outcomes cannot be replayed.
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = id, ServerName = item.Name, Utc = DateTime.UtcNow,
                Step = "NativeMixedManualSafetySnapshotIntent", Level = "Info",
                DataJson = MigrationDistributedStopWatcher.LeaseTag(batch.Token),
                Message = "Original native batch is beginning the manual powered-off VM's safety snapshot."
            });
            await db.SaveChangesAsync(ct);
            externalStarted = true;
            await services.GetRequiredService<IStorageSnapshotCoordinator>()
                .EnsureSnapshotsByVolumeIdsAsync(new[] { target.SelectedNetappVolumeId.Value },
                    ct, item.VmId);
            await RequireOwnerAsync(db, item, ct);
            await services.GetRequiredService<ManualVmPowerPreflight>().CheckAsync(item, ct);
            await RequireOwnerAsync(db, item, ct);
            await services.GetRequiredService<IMigrationExecutor>().ExecuteAsync(item, ct);
            await RequireOwnerAsync(db, item, ct);

            // Original owner/plan and final terminal state committed together.
            await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
            {
                await RequireOwnerAsync(db, item, ct);
                int changed = await db.Set<MigrationQueueItem>()
                    .Where(x => x.Id == id && x.Status == "Processing" &&
                        db.Set<MigrationRunLease>().Any(owner =>
                            owner.Id == 1 && owner.Token == batch.Token &&
                            owner.Mode == "NativeBatch" && owner.Owner == batch.Owner))
                    .ExecuteUpdateAsync(x => x.SetProperty(q => q.Status, "Done"), ct);
                if (changed != 1) throw new InvalidOperationException("Manual wave terminal queue CAS was lost.");
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = id, ServerName = item.Name, Utc = DateTime.UtcNow,
                    Step = DoneStep, Level = "Info",
                    DataJson = MigrationDistributedStopWatcher.LeaseTag(batch.Token),
                    Message = "Manual existing VMDKs and stopped Proxmox VM configuration prepared under native wave; no guest boot requested."
                });
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            await ActivatorUtilities.CreateInstance<RetainedVmdkSourceDetach>(services)
                .RunAfterCompletionAsync(db, item, batch.Token, "NativeBatch", ct);
            logger.LogInformation("Migration queue {QueueId}, VMID {Vmid}: manual existing-VMDK import completed.",
                id, item.VmId);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogError(error, "Mixed manual VMDK queue {QueueId} failed.", id);
            await RecordFailureAsync(error, externalStarted);
        }
        finally { diskReady.TrySetResult(); }
    }

    private async Task RecordFailureAsync(Exception error, bool externalStarted)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = (MigrationDbContext)scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        await using var tx = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, CancellationToken.None);
        await NativeParallelOwnership.RequireBatchAsync(db, batch, CancellationToken.None);
        var row = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == id, CancellationToken.None);
        if (row.Status is not ("Queued" or "Processing") ||
            await db.Set<MigrationQueueLog>().AnyAsync(x =>
                x.ItemId == id && x.Step == DoneStep, CancellationToken.None))
            throw new InvalidOperationException(
                "Manual wave failed after ownership changed; original batch must remain retained.", error);
        int changed = await db.Set<MigrationQueueItem>()
            .Where(x => x.Id == id && x.Status == row.Status)
            .ExecuteUpdateAsync(x => x.SetProperty(q => q.Status, "Failed"), CancellationToken.None);
        if (changed != 1)
            throw new InvalidOperationException("Manual wave failure did not own the queue CAS.", error);
        string tag = MigrationDistributedStopWatcher.LeaseTag(batch.Token);
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = id, ServerName = row.Name, Utc = DateTime.UtcNow,
            Step = FailedStep, Level = "Error", DataJson = tag,
            Message = "Manual VMDK wave failed in " + error.GetType().Name +
                ". Other independent workers may continue; inspect the original recovery evidence."
        });
        if (externalStarted)
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = id, ServerName = row.Name, Utc = DateTime.UtcNow,
                Step = RecoveryStep, Level = "Warning", DataJson = tag,
                Message = "Manual source safety snapshot or Proxmox write may have started. Keep batch owner until supervised recovery."
            });
        await db.SaveChangesAsync(CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
        diskReady.TrySetResult();
    }
}
