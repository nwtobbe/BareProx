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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Original in-process Manual QCOW2/RAW worker in a native mixed batch.
/// This worker never boots or shuts down VMware/Proxmox guests, does not
/// prepare GuestPrep, and NEVER substitutes an automatic OS worker claim.
/// A shared volume/wave snapshot provider is mandatory. Manual sources are
/// independently verified OFF and join only their eligible clone cohort;
/// they never borrow the automatic guest-shutdown worker.
/// An unknown remote operation
/// permanently retains original attempt/target recovery claims.
/// </summary>
internal sealed class NativeMixedManualCloneWorker(
    IServiceScopeFactory scopes, int id,
    NativeQcow2DatabaseRunLeaseService.Lease batch, int maxParallel, ILogger logger)
{
    internal const string SafetyIntentStep = "NativeMixedManualCloneSafetySnapshotIntent";
    internal const string FinishedStep = "NativeMixedManualCloneFinished";
    private readonly TaskCompletionSource disksReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private NativeMixedManualCloneAdmission.Receipt? claim;
    private NativeSharedWaveCutoverCoordinator? sharedWave;
    private NativeCloneExecutionWitness? witness;
    private Task? originalWorker;
    private bool failed;
    private int exitRecorded;

    internal bool IsReadyForCutover => claim is not null && !failed;
    internal Task WaitForDisksReadyAsync(CancellationToken ct) =>
        disksReady.Task.WaitAsync(ct);
    internal void AttachSharedWave(NativeSharedWaveCutoverCoordinator coordinator)
    {
        if (sharedWave is not null)
            throw new InvalidOperationException(
                "Manual clone worker has already joined a frozen snapshot cohort.");
        if (!IsReadyForCutover)
            throw new InvalidOperationException(
                "Manual clone worker must have its original Running/POWERED_OFF proof before wave admission.");
        sharedWave = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    }

    internal async Task StageAsync(CancellationToken ct)
    {
        using var playbackWorker = MigrationQueuePlayback.EnterWorker(id);
        try
        {
            await MigrationQueuePlayback.WaitIfPausedAsync(ct);
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = (MigrationDbContext)services
                .GetRequiredService<MigrationStoreDbContext>().Db;
            var found = await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == id &&
                    x.Step == NativeMixedManualCloneAdmission.AdmissionStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct);
            if (found.Length != 1 || string.IsNullOrWhiteSpace(found[0]))
                throw new InvalidDataException("Original manual clone admission missing or ambiguous.");
            var original = JsonSerializer.Deserialize<
                NativeMixedManualCloneAdmission.Receipt>(found[0]!) ??
                throw new InvalidDataException("Invalid original manual clone receipt.");
            // Capture the original attempt BEFORE the independent DB/power
            // checks. A tampered plan must not accidentally leave a Reserved
            // execution claim without a retained-failure fence.
            claim = original;
            witness = new NativeCloneExecutionWitness(original.TargetVmId,
                original.AttemptToken);
            if (!await NativeMixedManualCloneAdmission.IsOriginalReservedAsync(
                    db, original, batch, ct))
                throw new InvalidOperationException("Manual native-batch reservation was lost.");
            await NativeManualOntapStartGate.WaitAsync(services, id, ct);
            // The callback must complete the FRESH, exact source-off AND
            // snapshot-free/VMX disk-chain inspection, not just vCenter power.
            var source = new ManualCloneWaveSourcePreflight(
                services.GetRequiredService<MigrationStoreDbContext>(),
                services.GetRequiredService<ManualVmPowerPreflight>(),
                services.GetRequiredService<IProxmoxFileScanner>());
            await NativeMixedManualCloneAdmission.ClaimCutoverAsync(
                db, original, batch, maxParallel,
                (item, token) => source.VerifyQueuedAsync(item, token), ct);
            // Preserve the original per-VM safety snapshot while automatic
            // GuestPrep is running. This is NOT the final shared cutover snapshot.
            // Do not create an independent manual cutover snapshot: after
            // all original stage tasks settle, the batch planner admits this
            // verified OFF manual VM alongside eligible automatic QCOW2/RAW
            // members on the SAME source ONTAP volume.
            await PreserveSafetySnapshotAsync(ct);
            // Do not park at the shared snapshot barrier once this VM has joined it.
            await MonitorAttemptAsync(token => MigrationQueuePlayback.WaitIfPausedAsync(token), ct);
        }
        catch (Exception error)
        {
            // Cancellation must record the terminal result of the original
            // reserved Manual attempt rather than strand Processing.
            await FailAsync(error);
        }
    }

    // Safety snapshots are prepared concurrently with native GuestPrep,
    // not serialized behind all prepared automatic members.
    private async Task PreserveSafetySnapshotAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = (MigrationDbContext)services
            .GetRequiredService<MigrationStoreDbContext>().Db;
        var item = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == id, ct);
        if (claim is null ||
            !await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                db, id, claim.AttemptToken, batch.Token, ct))
            throw new InvalidOperationException(
                "Manual clone safety snapshot requires its original running attempt.");
        var source = new ManualCloneWaveSourcePreflight(
            services.GetRequiredService<MigrationStoreDbContext>(),
            services.GetRequiredService<ManualVmPowerPreflight>(),
            services.GetRequiredService<IProxmoxFileScanner>());
        await source.VerifyRunningAsync(item, ct);
        var target = await MigrationQueuedTargetResolver.ReadAsync(db, item, ct);
        if (target.SelectedNetappVolumeId is not > 0)
            throw new InvalidDataException("Manual clone safety-snapshot volume is not pinned.");
        // QueueAdd already persisted the immutable original source receipt.
        // Fail before safety-snapshot intent/ONTAP POST if it is absent,
        // duplicated or mismatched. Never append a second one at staging.
        await NativeManualDiskExecutionService.RequireOriginalSourceIdentityAsync(
            db, item, target.Id, ct);

        // An independent safety snapshot is never shared or cleaned
        // as a wave snapshot. Record intent BEFORE ONTAP POST.
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = id, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = SafetyIntentStep, Level = "Info",
            DataJson = JsonSerializer.Serialize(claim),
            Message = "Manual ONTAP safety snapshot intent recorded before source or disk operations."
        });
        await db.SaveChangesAsync(ct);
        await services.GetRequiredService<IStorageSnapshotCoordinator>()
            .EnsureSnapshotsByVolumeIdsAsync(
                [target.SelectedNetappVolumeId.Value], ct, item.VmId);
        if (!await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                db, id, claim.AttemptToken, batch.Token, ct))
            throw new InvalidOperationException("Manual snapshot returned after owner was lost.");
        await source.VerifyRunningAsync(item, ct);
    }

    internal async Task<bool> WaitForWavePlacementAsync(
        Func<CancellationToken, Task> wait, CancellationToken ct)
    {
        try
        {
            await MonitorAttemptAsync(wait, ct);
            return true;
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            await FailAsync(error);
            return false;
        }
    }

    private async Task MonitorAttemptAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        using var workerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var monitorStop = new CancellationTokenSource();
        var monitor = NativeMigrationAttemptClaimService.WatchNativeAttemptStopAsync(
            scopes, id, claim!.AttemptToken, batch, workerStop, logger, monitorStop.Token);
        try { await work(workerStop.Token); }
        finally
        {
            monitorStop.Cancel();
            await monitor;
        }
    }

    internal Task CutoverAsync(CancellationToken ct)
    {
        if (originalWorker is not null)
            throw new InvalidOperationException("Duplicate original manual clone worker.");
        originalWorker = RunMonitoredAsync(ct);
        return originalWorker;
    }

    private async Task RunMonitoredAsync(CancellationToken ct)
    {
        if (!IsReadyForCutover)
        {
            disksReady.TrySetResult();
            return;
        }
        // The same per-attempt distributed Stop watcher used by automatic
        // workers must cancel manual ONTAP writes. The original worker task
        // is always awaited before the scope and monitor are disposed.
        using var running = MigrationQueuePlayback.EnterWorker(id);
        try { await MonitorAttemptAsync(RunCutoverAsync, ct); }
        finally
        {
            // Record the original worker exit only after the converter,
            // scoped connections and distributed-stop monitor have exited.
            if (failed && sharedWave is not null)
                await sharedWave.RetainExitedFailureAsync(id);
            await RecordCleanupExitAsync();
        }
    }

    internal async Task DrainAsync()
    {
        if (originalWorker is null)
        {
            // A batch can stop after Stage claimed Processing but before
            // the scheduler invoked CutoverAsync. No conversion task exists,
            // yet the reserved attempt still needs a terminal result.
            if (claim is not null && !failed)
                await FailAsync(new OperationCanceledException(
                    "Manual QCOW2/RAW conversion stopped before cutover started."));
            return;
        }
        try { await originalWorker; }
        catch (Exception error)
        {
            logger.LogWarning(error,
                "Original manual clone worker {QueueId} has not exited cleanly; retain its recovery claims.", id);
        }
    }

    private async Task RunCutoverAsync(CancellationToken ct)
    {
        if (!IsReadyForCutover)
        {
            disksReady.TrySetResult();
            return;
        }
        try
        {
            var planned = sharedWave?.ProviderFor(id) ??
                throw new InvalidOperationException(
                    "Manual QCOW2/RAW requires its exact shared-wave ONTAP snapshot provider.");
            await MigrationQueuePlayback.WaitIfPausedAsync(ct, allowIndividualPause: false);
            await using (var scope = scopes.CreateAsyncScope())
            {
                var services = scope.ServiceProvider;
                var db = (MigrationDbContext)services
                    .GetRequiredService<MigrationStoreDbContext>().Db;
                var item = await db.Set<MigrationQueueItem>().AsNoTracking()
                    .SingleAsync(x => x.Id == id, ct);
                if (!await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                        db, id, claim!.AttemptToken, batch.Token, ct))
                    throw new InvalidOperationException(
                        "Original Manual batch cutover ownership or plan was lost.");
                var source = new ManualCloneWaveSourcePreflight(
                    services.GetRequiredService<MigrationStoreDbContext>(),
                    services.GetRequiredService<ManualVmPowerPreflight>(),
                    services.GetRequiredService<IProxmoxFileScanner>());
                await source.VerifyRunningAsync(item, ct);
                // The original witness belongs to this exact attempt and is
                // active for every synchronous/asynchronous ONTAP clone POST.
                using (witness!.Enter())
                    await services.GetRequiredService<NativeManualDiskExecutionService>()
                        .ExecuteAsync(item, batch.Token, ct, planned,
                            claim.AttemptToken);
                if (!await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                        db, id, claim.AttemptToken, batch.Token, ct) ||
                    await db.Set<MigrationQueueLog>().AsNoTracking().CountAsync(x =>
                        x.ItemId == id && x.Step ==
                            NativeManualDiskExecutionService.ReadyStep, ct) != 1)
                    throw new InvalidOperationException(
                        "Manual disk importer has no original owner or exact verified stopped-target checkpoint.");
                // The manual disk service has verified the converted disk(s)
                // and prepared the destination while stopped. No guest/QGA
                // firstboot or vCenter deletion is inferred.
            }
            // The same pinned snapshot UUID must be present in the
            // original manual stopped-target disk receipt; a per-VM cutover
            // or another wave's snapshot can never authorize this Done.
            await sharedWave!.RequireManualReadyAsync(
                id, claim!.AttemptToken, ct);
            // Scope, remote clients and the original conversion task have
            // fully exited before success proof or native reservation release.
            var operations = witness!.SealAfterWorkerExit();
            await RequireIndependentlySuccessfulClonesAsync(operations, ct);
            await MigrationQueuePlayback.WaitIfPausedAsync(ct, allowIndividualPause: false);
            await RetireDoneAsync(operations, ct);
            // Manual VMs stop at verified disk publication. Supply the same
            // durable group cleanup handoff as the automated disk-only path;
            // do not make a missing diagnostic receipt turn a durably Done VM
            // into Failed after its attempt lease was retired.
            if (sharedWave is not null)
            {
                try
                {
                    await sharedWave.RecordDisksReadyAsync(
                        id, claim.AttemptToken, operations, ct);
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(error,
                        "Manual queue {QueueId} is Done but early wave cleanup handoff is missing; original terminal cleanup remains available.", id);
                }
            }
        }
        catch (Exception error)
        {
            // Stop cancels WaitIfPausedAsync. Persist Canceled/Failed with the
            // original ownership instead of leaving Processing indefinitely.
            await FailAsync(error);
        }
        finally
        {
            disksReady.TrySetResult();
        }
    }

    /// <summary>
    /// A converter's in-process success witness is not enough to retire the
    /// original migration claim. Match the exact source snapshot/volume and
    /// independently read each asynchronous ONTAP clone job's SUCCESS state
    /// and zero result code. Unknown/missing jobs retain the original owner.
    /// </summary>
    private async Task RequireIndependentlySuccessfulClonesAsync(
        NativeCloneExecutionWitness.Job[] operations, CancellationToken ct)
    {
        if (operations.Length > 4096)
            throw new InvalidDataException("Manual native clone job witness exceeds the bounded verification limit.");
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MigrationStoreDbContext>().Db;
        var item = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == id, ct);
        var selected = await MigrationQueuedTargetResolver.ReadAsync(db, item, ct);
        var volume = await services.GetRequiredService<ApplicationDbContext>()
            .SelectedNetappVolumes.AsNoTracking()
            .SingleAsync(x => x.Id == item.SelectedNetappVolumeIdAtQueue, ct);
        if (volume.Disabled == true || volume.NetappControllerId <= 0 ||
            !Guid.TryParse(volume.Uuid, out var exactVolume) ||
            exactVolume == Guid.Empty ||
            selected.SelectedNetappVolumeId != volume.Id)
            throw new InvalidDataException("Manual clone completion lost its original ONTAP volume.");
        var raw = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == id &&
                x.Step == NativeManualDiskExecutionService.ReadyStep)
            .Select(x => x.DataJson).SingleAsync(ct);
        NativeOntapCutoverSnapshotService.SnapshotReceipt? source;
        try
        {
            source = JsonSerializer.Deserialize<
                NativeOntapCutoverSnapshotService.SnapshotReceipt>(raw!);
        }
        catch (JsonException) { source = null; }
        if (source is null || source.VolumeUuid != exactVolume ||
            source.SnapshotUuid == Guid.Empty ||
            !source.Name.StartsWith("bareprox-wave-", StringComparison.Ordinal) ||
            operations.Any(x => x is null || x.Volume != exactVolume ||
                !x.Source.StartsWith("./.snapshot/" + source.Name + "/", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(x.Destination)))
            throw new InvalidDataException(
                "Manual completed clones are not bound to the exact original shared snapshot.");
        using var ontap = await services
            .GetRequiredService<NativeOntapControllerSessionFactory>()
            .OpenForQueuedVolumeAsync(volume.NetappControllerId,
                item, exactVolume, ct,
                manualBatchToken: batch.Token,
                manualAttemptToken: claim?.AttemptToken);
        await new NativeOntapCutoverSnapshotService()
            .RequireStillPresentAsync(ontap, source, ct);
        foreach (var operation in operations)
        {
            ct.ThrowIfCancellationRequested();
            if (operation.JobId is not Guid jobId)
                continue; // The source API already confirmed a synchronous 201.
            using var response = await MigrationHttpReadRetry.GetAsync(ontap,
                $"cluster/jobs/{jobId:D}?fields=state,code", ct);
            response.EnsureSuccessStatusCode();
            using var job = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct));
            var state = job.RootElement.GetProperty("state").GetString();
            var code = job.RootElement.TryGetProperty("code", out var result)
                ? result.ToString() : "0";
            if (state != "success" || code != "0")
                throw new InvalidDataException(
                    "Original manual ONTAP clone job has no independently verified successful terminal result.");
        }
    }

    private async Task RetireDoneAsync(
        NativeCloneExecutionWitness.Job[] operations, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = (MigrationDbContext)scope.ServiceProvider
            .GetRequiredService<MigrationStoreDbContext>().Db;
        await using var tx = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct);
        if (!await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                db, id, claim!.AttemptToken, batch.Token, ct))
            throw new InvalidOperationException(
                "Manual converted disks cannot be published as Done after cutover ownership changed.");
        if (await db.Set<MigrationQueueLog>().CountAsync(x =>
                x.ItemId == id && x.Step == FinishedStep, ct) != 0)
            throw new InvalidOperationException("Manual clone already has a terminal Done receipt.");
        var job = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == id, ct);
        var finished = await db.Set<MigrationQueueItem>()
            .Where(x => x.Id == id && x.Status == "Processing")
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.Status, "Done"), ct);
        if (finished != 1)
            throw new InvalidOperationException("Original manual terminal queue status claim failed.");
        var attempt = await db.Set<MigrationNativeAttemptLease>()
            .SingleAsync(x => x.QueueItemId == id &&
                x.Token == claim.AttemptToken, ct);
        var worker = await db.Set<MigrationNativeExecutionLease>()
            .SingleAsync(x => x.QueueItemId == id &&
                x.AttemptToken == claim.AttemptToken &&
                x.Mode == "Manual" && x.RunLeaseToken == batch.Token, ct);
        var slot = await db.Set<MigrationNativeCutoverLease>()
            .SingleAsync(x => x.QueueItemId == id &&
                x.AttemptToken == claim.AttemptToken &&
                x.BatchRunLeaseToken == batch.Token, ct);
        db.RemoveRange(attempt, worker, slot);
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = id, ServerName = job.Name, Utc = DateTime.UtcNow,
            Step = FinishedStep, Level = "Info",
            DataJson = JsonSerializer.Serialize(new
            {
                claim.AttemptToken, claim.BatchToken,
                claim.QueueSha256, OriginalCloneJobs = operations
            }),
            Message = "Manual QCOW2/RAW disks and stopped Proxmox destination verified from the exact shared ONTAP wave snapshot. No guest boot or vCenter removal claimed."
        });
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = id, ServerName = job.Name, Utc = DateTime.UtcNow,
            Step = "Finished", Level = "Info",
            Message = "Manual ONTAP shared-wave migration completed; destination remains stopped."
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        logger.LogInformation("Migration queue {QueueId}, VMID {Vmid}: manual RAW/QCOW2 conversion and import completed.",
            id, job.VmId);
    }

    private async Task FailAsync(Exception error)
    {
        if (error is OperationCanceledException)
            logger.LogWarning(
                "Manual shared-wave clone worker {QueueId} canceled; original local work is being drained and retained recovery evidence does not certify external operations.",
                id);
        else
            logger.LogError(error,
                "Manual shared-wave clone worker {QueueId} failed; retaining original recovery evidence.", id);
        failed = true;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider
                .GetRequiredService<MigrationStoreDbContext>().Db;
            await NativeParallelOwnership.RetainFailedWorkerAsync(
                db, id, claim?.AttemptToken, batch,
                error is OperationCanceledException,
                CancellationToken.None, originalFailure: error);
        }
        finally { disksReady.TrySetResult(); }
    }

    internal async Task RecordCleanupExitAsync()
    {
        if (claim is null || sharedWave is null || witness is null ||
            Interlocked.CompareExchange(ref exitRecorded, 1, 0) != 0)
            return;
        try
        {
            var sealedExit = witness.SealForCleanupAfterWorkerExit();
            await sharedWave.RecordCleanupExitAsync(id, claim.AttemptToken,
                sealedExit.Jobs, sealedExit.Unknown, CancellationToken.None);
            NativeSharedWaveSnapshotCleanupWorker.RequestSweep();
        }
        catch (Exception error)
        {
            Interlocked.Exchange(ref exitRecorded, 0);
            logger.LogWarning(error,
                "Manual shared snapshot queue {QueueId} has no valid cleanup exit yet; retained snapshot must not be deleted.", id);
        }
    }
}
