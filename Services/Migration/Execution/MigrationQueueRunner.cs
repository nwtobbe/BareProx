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

namespace BareProx.Services.Migration
{
    using System;
    using BareProx.Data;
    using BareProx.Models;
    using Microsoft.EntityFrameworkCore;
    using Microsoft.Extensions.Logging;
    using Microsoft.Extensions.DependencyInjection;
    using System.Text.Json;
    using System.Collections.Generic;
    using System.Collections.Concurrent;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    public interface IMigrationQueueRunner
    {
        bool IsRunning { get; }
        Task<bool> StartAsync(CancellationToken ct = default);
        // Cooperative cancellation only: callers must confirm the worker has stopped
        // and inspect infrastructure before removing any durable migration lease.
        bool RequestStop();
    }

    /// <summary>
    /// Service that creates required datastore snapshots for migrations.
    /// If not registered, snapshotting is skipped with a warning.
    /// </summary>
    public interface IStorageSnapshotCoordinator
    {
        /// <summary>
        /// Ensure a snapshot exists for each storage before we mutate anything.
        /// SHOULD throw on failure to abort the run safely.
        /// </summary>
        Task EnsureSnapshotsAsync(IReadOnlyCollection<string> storages, CancellationToken ct);
        Task EnsureSnapshotsByVolumeIdsAsync(IReadOnlyCollection<int> selectedNetappVolumeIds, CancellationToken ct);
        // VM-specific snapshots for each manually queued migration. Original overloads
        // remain for existing callers and non-VMID batch snapshots.
        Task EnsureSnapshotsAsync(IReadOnlyCollection<string> storages, CancellationToken ct, int? migrationVmId);
        Task EnsureSnapshotsByVolumeIdsAsync(IReadOnlyCollection<int> selectedNetappVolumeIds, CancellationToken ct, int? migrationVmId);
    }

    /// <summary>
    /// Bounded-concurrency queue runner: takes a snapshot per VM before importing, then
    /// picks the next "Queued" item, marks it "Processing",
    /// calls IMigrationExecutor, then "Done"/"Failed".
    /// </summary>
    public sealed class MigrationQueueRunner : IMigrationQueueRunner
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<MigrationQueueRunner> _log;
        private readonly Microsoft.Extensions.Hosting.IHostApplicationLifetime _hostLifetime;

        private readonly SemaphoreSlim _gate = new(1, 1);
        private Task? _runTask;
        private CancellationTokenSource? _cts;

        public bool IsRunning => _runTask is { IsCompleted: false };

        public bool RequestStop()
        {
            // Cancellation signals the worker; it does not establish that
            // VMware, ONTAP, or Proxmox has completed any in-flight operation.
            // In particular, it must never clear the durable database lease.
            if (!IsRunning) return false;
            try
            {
                var source = _cts;
                if (source is null || source.IsCancellationRequested)
                    return false;
                source.Cancel();
                _log.LogWarning("Manual migration queue stop requested by operator; verify external state before recovery.");
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        public MigrationQueueRunner(IServiceScopeFactory scopeFactory,
            ILogger<MigrationQueueRunner> log,
            Microsoft.Extensions.Hosting.IHostApplicationLifetime hostLifetime)
        {
            _scopeFactory = scopeFactory;
            _log = log;
            _hostLifetime = hostLifetime;
        }

        public async Task<bool> StartAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (BareProx.Controllers.MigrationAutomationQueueStageController.OperatorStopRequested)
                    throw new InvalidOperationException("Cancellation is still draining or stopped ownership could not be verified. Stopped execution locks are checked automatically; inspect Recovery if this persists.");
                if (MigrationQueuePlayback.ReadState().Active && !MigrationQueuePlayback.IsDispatching)
                    throw new InvalidOperationException("The current Play session owns migration admission.");
                if (IsRunning) return false;
                // A missing migration selection is a deterministic local
                // configuration error, not an interrupted VMware/ONTAP/Proxmox
                // operation. Reject it BEFORE acquiring the durable singleton;
                // otherwise the background worker would fault immediately and
                // strand an unused migration lease until supervised recovery.
                // The worker still re-reads the selection after claiming the
                // lease, so an intervening settings change fails closed.
                using (var preflightScope = _scopeFactory.CreateScope())
                {
                    var preflightDb = preflightScope.ServiceProvider
                        .GetRequiredService<MigrationStoreDbContext>().Db;
                    if (!await preflightDb.Set<MigrationSelection>()
                            .AsNoTracking().AnyAsync(ct))
                        throw new InvalidOperationException(
                            "No MigrationSelection found. Configure cluster/host/storage before starting the queue.");
                    // Queue admission is blocked while a migration lease exists.
                    // Waiting for someone to add work AFTER taking that lease
                    // cannot make an empty manual queue runnable. Decline before
                    // claiming the singleton or creating a background worker.
                    var acceptedManual = await MigrationQueuePlayback.Included(
                        preflightDb.Set<MigrationQueueItem>().AsNoTracking())
                        .Where(x => x.Status == "Queued" &&
                            x.OutputDiskModeAtQueue != 2 && x.OutputDiskModeAtQueue != 3)
                        .Select(x => new { x.Id, x.VmId, x.Uuid, x.VmxPath })
                        .ToListAsync(ct);
                    if (acceptedManual.Count == 0) return false;

                    // A failed native batch may leave its exact, exited
                    // worker/VMID/source claims for recovery. Starting an
                    // independent manual queue must NEVER reuse one of those
                    // sources or destinations, even if a historical queue
                    // row was written by an older version or out-of-band.
                    var retainedNative = await preflightDb.Set<MigrationNativeAttemptLease>()
                        .AsNoTracking().Select(x => new {
                            x.QueueItemId, x.TargetVmId, x.SourceBiosUuid, x.SourceVmxPath
                        }).ToListAsync(ct);
                    var retainedSources = retainedNative.Select(x =>
                        new BareProx.Services.Migration.OntapNative.NativeQcow2SourceCollisionGuard
                            .Identity(x.QueueItemId, x.SourceBiosUuid, x.SourceVmxPath))
                        .ToArray();
                    foreach (var row in acceptedManual)
                    {
                        if (retainedNative.Any(native => native.TargetVmId == row.VmId) ||
                            BareProx.Services.Migration.OntapNative.NativeQcow2SourceCollisionGuard
                                .ConflictsWithExistingSource(row.Uuid, row.VmxPath, retainedSources))
                            throw new InvalidOperationException(
                                "Manual migration cannot start because an earlier native " +
                                "attempt still reserves the same VMware source or Proxmox VMID. " +
                                "Inspect the original recovery evidence.");
                    }
                    // Before obtaining ANY manual run lease or claiming
                    // Processing, check the source powered-off state. Eject
                    // only an exact, live power mismatch. Any ambiguous
                    // error remains for the existing claimed, fail-closed
                    // per-VM preflight; other VM jobs must keep running.
                    var manualPower = preflightScope.ServiceProvider
                        .GetRequiredService<ManualVmPowerPreflight>();
                    foreach (var row in acceptedManual)
                    {
                        try
                        {
                            var queued = await preflightDb.Set<MigrationQueueItem>()
                                .AsNoTracking().SingleAsync(x => x.Id == row.Id, ct);
                            await manualPower.CheckQueuedAsync(queued, ct);
                        }
                        catch (Exception error) when (!ct.IsCancellationRequested)
                        {
                            if (error is not MigrationInventoryConflictException &&
                                !ManualVmPowerPreflight.IsInitialPowerStateMismatch(error))
                            {
                                _log.LogWarning(error,
                                    "Manual queue {QueueId} read-only power preflight inconclusive; original claimed worker will perform its required check.",
                                    row.Id);
                                continue;
                            }
                            if (!await ManualVmPowerPreflight
                                    .DeferUnstartedPowerMismatchAsync(preflightDb,
                                        row.Id, null, ct, error as MigrationInventoryConflictException))
                                throw;
                            MigrationQueuePlayback.ExcludeUnstartedPowerMismatch(row.Id);
                            _log.LogWarning(
                                "Manual queue {QueueId} excluded from Play after read-only preflight: {Reason}",
                                row.Id, error.Message);
                        }
                    }
                    // If every accepted manual VM was excluded, the pump
                    // should simply close its now-empty Play session. Do not
                    // acquire an idle singleton or start a worker.
                    if (!await MigrationQueuePlayback.Included(
                            preflightDb.Set<MigrationQueueItem>().AsNoTracking())
                            .AnyAsync(x => x.Status == "Queued" &&
                                x.OutputDiskModeAtQueue != 2 && x.OutputDiskModeAtQueue != 3, ct))
                        return false;
                }
                if (BareProx.Controllers.MigrationAutomationQueueStageController.OperatorStopRequested)
                    throw new InvalidOperationException(
                        "Operator migration stop requested. Reconcile recovery before starting new work.");
                // One singleton PK row gates all cooperating BareProx
                // instances. The manual worker owns it for the entire
                // run, including snapshots and child import tasks.
                Guid leaseToken;
                using (var ownershipScope = _scopeFactory.CreateScope())
                {
                    var ownership = ownershipScope.ServiceProvider.GetRequiredService<
                        BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService>();
                    var lease = await ownership.AcquireAsync(
                        "Manual", "manual-" + Guid.NewGuid().ToString("N"), ct);
                    leaseToken = lease.Token;
                }
                // If startup is interrupted after the durable claim, leave
                // the lease held for explicit manual recovery; never guess
                // whether a worker touched VMware/ONTAP/Proxmox.
                // The HTTP request token only bounds acquiring the lease.
                // It must NOT cancel a running VM migration when the client
                // disconnects or a response has been returned.
                _cts = CancellationTokenSource.CreateLinkedTokenSource(
                    _hostLifetime.ApplicationStopping);
                _runTask = Task.Run(
                    () => RunAsync(_cts.Token, leaseToken), CancellationToken.None);
                return true;
            }
            finally { _gate.Release(); }
        }

        private async Task RunAsync(CancellationToken ct, Guid leaseToken)
        {
            bool safeToReleaseLease = false;
            // Retain the exact immutable batch identity through final release.
            // An empty list cannot authorize a lease DELETE.
            List<int> candidateIds = new();
            var runId = Guid.NewGuid().ToString("N");
            var stopTag = MigrationDistributedStopWatcher.LeaseTag(leaseToken);
            _log.LogInformation("Migration queue: start (run {RunId})", runId);

            try
            {
                List<MigrationQueueItem> itemsAtStart;
                ConcurrentDictionary<int, MigrationQueueItem> frozenPlanById;
                int maxParallel = 1;
                // ONTAP target is resolved separately for every queued VM.

                // ===== 1) PLAN THE RUN (snapshots are per-VM, inside worker) =====
                using (var planScope = _scopeFactory.CreateScope())
                {
                    var db = planScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                    itemsAtStart = await MigrationQueuePlayback.Included(db.Set<MigrationQueueItem>())
                        .Where(x => x.Status == "Queued" &&
                            x.OutputDiskModeAtQueue != 2 && x.OutputDiskModeAtQueue != 3)
                        .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                        .Take(256)
                        .ToListAsync(ct);

                    // A different instance may have consumed the last queued
                    // item between preflight and durable lease acquisition.
                    // Do not wait for new admission or silently release a lease
                    // when the post-acquisition ownership history is uncertain.
                    if (itemsAtStart.Count == 0)
                        throw new InvalidOperationException(
                            "No queued manual VMs remain after the run lease was acquired. " +
                            "Retain ownership for recovery review; no import was started.");

                    // Freeze one worker pool using the oldest admitted job's
                    // cluster. Historical unpinned rows keep their legacy default.
                    var selections = db.Set<MigrationSelection>().AsNoTracking();
                    var first = itemsAtStart[0];
                    var pinned = first.MigrationSelectionIdAtQueue;
                    var selection = pinned.HasValue
                        ? await selections.SingleOrDefaultAsync(x => x.Id == pinned.Value, ct)
                        : await selections.OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
                    if (selection is null)
                        throw new InvalidOperationException("The queued migration settings are missing.");
                    var concurrencySettings = await selections.Where(x => x.ClusterId == selection.ClusterId)
                        .OrderBy(x => x.Id).FirstAsync(ct);
                    maxParallel = Math.Clamp(concurrencySettings.MaxParallelMigrations, 1, 50);

                    // A corrupted or future disk mode must never silently
                    // fall through to the legacy importer. Reject the whole
                    // frozen batch before creating any storage snapshots.
                    if (itemsAtStart.Any(x => x.OutputDiskModeAtQueue.HasValue &&
                            x.OutputDiskModeAtQueue is not (0 or 1 or 2 or 3)))
                        throw new InvalidOperationException(
                            "Manual queue contains an unknown disk mode; inspect the saved jobs before migration.");

                    candidateIds = itemsAtStart.Select(x => x.Id).ToList();
                    // Freeze the complete execution plan before deciding worker concurrency.
                    frozenPlanById = new ConcurrentDictionary<int, MigrationQueueItem>(itemsAtStart.ToDictionary(x => x.Id));

                    // A snapshot must be created immediately before each individual import,
                    // not once per datastore for the entire batch. The VMID is known at
                    // that point, and a failure blocks only that VM's import.
                    _log.LogInformation("Run {RunId}: planned {Count} queued VM(s); snapshots will be created per VM.",
                        runId, candidateIds.Count);
                }

                // ===== 2) PROCESS FROZEN SET WITH BOUNDED CONCURRENCY =====
                // Each worker uses a fresh DI scope and DbContext. Worker slots are
                // refilled immediately when an item finishes (not fixed-size batches).
                var nextIndex = 0;
                var activeWorkers = 0;
                using var admissionGate = new SemaphoreSlim(1, 1);
                var vmidGates = new ConcurrentDictionary<int, SemaphoreSlim>();

                // A lease acquired at batch start may be lost or stop-fenced
                // before a later VM begins storage work. Recheck at both
                // external-operation boundaries. These reads are defense in
                // depth; the claim itself is transactionally fenced below.
                async Task RequireManualLeaseForExternalWorkAsync(DbContext db, int id)
                {
                    await MigrationQueuePlayback.WaitIfPausedAsync(ct);
                    ct.ThrowIfCancellationRequested();
                    var owned = await db.Set<MigrationRunLease>().AsNoTracking()
                        .AnyAsync(lease => lease.Id == 1 &&
                            lease.Token == leaseToken && lease.Mode == "Manual" &&
                            !db.Set<MigrationQueueLog>().Any(log =>
                                log.Step == MigrationDistributedStopWatcher.RequestStep &&
                                log.DataJson == stopTag), ct);
                    if (!owned)
                        throw new InvalidOperationException(
                            "Manual queue item " + id +
                            " lost its exact migration lease or has a durable stop request; " +
                            "no further storage/import work may begin. Retain recovery evidence.");
                    ct.ThrowIfCancellationRequested();
                }

                async Task ProcessItemAsync(int id, int workerNumber)
                {
                    using var playbackWorker = MigrationQueuePlayback.EnterWorker(id);
                    await MigrationQueuePlayback.WaitIfPausedAsync(ct);
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                    var exec = scope.ServiceProvider.GetRequiredService<IMigrationExecutor>();

                    // Status-only claiming is unsafe if another writer changes a
                    // valid disk mode or source/target after concurrency was frozen.
                    // Compare the complete execution plan inside ONE SQLite UPDATE.
                    // No external operation is retried or started on a mismatch.
                    var frozen = frozenPlanById[id];
                    int claimed = await RetryDatabaseAsync(() => db.Set<MigrationQueueItem>()
                        .Where(x => x.Id == id && x.Status == "Queued" &&
                            db.Set<MigrationRunLease>().Any(lease =>
                                lease.Id == 1 && lease.Token == leaseToken &&
                                lease.Mode == "Manual") &&
                            !db.Set<MigrationQueueLog>().Any(log =>
                                log.Step == MigrationDistributedStopWatcher.RequestStep &&
                                log.DataJson == stopTag)
                            && x.OutputDiskModeAtQueue == frozen.OutputDiskModeAtQueue
                            && x.UnmapSourceVmdksAtQueue == frozen.UnmapSourceVmdksAtQueue
                            && x.ProxmoxTagsAtQueue == frozen.ProxmoxTagsAtQueue
                            && x.NativeQcow2SelectedAtQueue == frozen.NativeQcow2SelectedAtQueue
                            && x.NativeQcow2Override == frozen.NativeQcow2Override
                            && x.VmId == frozen.VmId
                            && x.Name == frozen.Name
                            && x.VmxPath == frozen.VmxPath
                            && x.Uuid == frozen.Uuid
                            && x.DisksJson == frozen.DisksJson
                            && x.NicsJson == frozen.NicsJson
                            && x.OsType == frozen.OsType
                            && x.MigrationSelectionIdAtQueue == frozen.MigrationSelectionIdAtQueue
                            && x.ClusterIdAtQueue == frozen.ClusterIdAtQueue
                            && x.ProxmoxHostIdAtQueue == frozen.ProxmoxHostIdAtQueue
                            && x.StorageIdentifierAtQueue == frozen.StorageIdentifierAtQueue
                            && x.SelectedNetappVolumeIdAtQueue == frozen.SelectedNetappVolumeIdAtQueue
                            && x.TemplateIdAtQueue == frozen.TemplateIdAtQueue
                            && x.TemplateVersionAtQueue == frozen.TemplateVersionAtQueue
                            && x.TemplatePlanJsonAtQueue == frozen.TemplatePlanJsonAtQueue
                            && x.PrepareVirtio == frozen.PrepareVirtio
                            && x.MountVirtioIso == frozen.MountVirtioIso
                            && x.VirtioIsoName == frozen.VirtioIsoName
                            && x.ScsiController == frozen.ScsiController
                            && x.Uefi == frozen.Uefi
                            && x.GuestUsername == frozen.GuestUsername
                            && x.EncryptedGuestPassword == frozen.EncryptedGuestPassword
                            && x.CpuType == frozen.CpuType
                            && x.MemoryMiB == frozen.MemoryMiB
                            && x.Sockets == frozen.Sockets
                            && x.Cores == frozen.Cores)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "Processing"), ct), ct);
                    if (claimed != 1)
                        throw new InvalidOperationException(
                            "Manual queue item " + id +
                            " differs from its frozen plan, lost its exact lease, was stop-fenced, or was claimed elsewhere; " +
                            "no snapshot/import started. Retain batch ownership for supervised recovery.");

                    // From this point a worker owns the item. Any interruption must leave
                    // it non-Queued, because imports can have already written VM files.
                    try
                    {
                        var item = await db.Set<MigrationQueueItem>().FirstAsync(x => x.Id == id, ct);
                        // Defense in depth if an out-of-band writer modifies an
                        // already claimed row before snapshot/import starts.
                        if (
                            item.OutputDiskModeAtQueue != frozen.OutputDiskModeAtQueue ||
                            item.UnmapSourceVmdksAtQueue != frozen.UnmapSourceVmdksAtQueue ||
                            item.ProxmoxTagsAtQueue != frozen.ProxmoxTagsAtQueue ||
                            item.NativeQcow2SelectedAtQueue != frozen.NativeQcow2SelectedAtQueue ||
                            item.NativeQcow2Override != frozen.NativeQcow2Override ||
                            item.VmId != frozen.VmId ||
                            item.Name != frozen.Name ||
                            item.VmxPath != frozen.VmxPath ||
                            item.Uuid != frozen.Uuid ||
                            item.DisksJson != frozen.DisksJson ||
                            item.NicsJson != frozen.NicsJson ||
                            item.OsType != frozen.OsType ||
                            item.MigrationSelectionIdAtQueue != frozen.MigrationSelectionIdAtQueue ||
                            item.ClusterIdAtQueue != frozen.ClusterIdAtQueue ||
                            item.ProxmoxHostIdAtQueue != frozen.ProxmoxHostIdAtQueue ||
                            item.StorageIdentifierAtQueue != frozen.StorageIdentifierAtQueue ||
                            item.SelectedNetappVolumeIdAtQueue != frozen.SelectedNetappVolumeIdAtQueue ||
                            item.TemplateIdAtQueue != frozen.TemplateIdAtQueue ||
                            item.TemplateVersionAtQueue != frozen.TemplateVersionAtQueue ||
                            item.TemplatePlanJsonAtQueue != frozen.TemplatePlanJsonAtQueue ||
                            item.PrepareVirtio != frozen.PrepareVirtio ||
                            item.MountVirtioIso != frozen.MountVirtioIso ||
                            item.VirtioIsoName != frozen.VirtioIsoName ||
                            item.ScsiController != frozen.ScsiController ||
                            item.Uefi != frozen.Uefi ||
                            item.GuestUsername != frozen.GuestUsername ||
                            item.EncryptedGuestPassword != frozen.EncryptedGuestPassword ||
                            item.CpuType != frozen.CpuType ||
                            item.MemoryMiB != frozen.MemoryMiB ||
                            item.Sockets != frozen.Sockets ||
                            item.Cores != frozen.Cores)
                            throw new InvalidOperationException(
                                "Manual queue item " + id + " changed after claim; " +
                                "snapshot/import refused.");
                        // Defense in depth against out-of-band edits between
                        // frozen-batch planning and this worker's exact claim.
                        // Never snapshot/import an unrecognized output mode.
                        if (item.OutputDiskModeAtQueue is 1)
                            throw new InvalidOperationException("The queued Clone to VMDK method is retired; no snapshot or import was started.");
                        if (item.OutputDiskModeAtQueue.HasValue && item.OutputDiskModeAtQueue != 0)
                            throw new InvalidOperationException(
                                "The standalone manual importer only supports existing VMDKs; no snapshot or import was started.");
                        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                        {
                            ItemId = id, Step = "Item", Level = "Info",
                            Message = $"Processing start (run {runId}, worker {workerNumber})",
                            Utc = DateTime.UtcNow
                        });
                        await RetryDatabaseAsync(() => db.SaveChangesAsync(ct), ct);

                        // Serialize imports sharing a VMID within this run. Proxmox's
                        // independent availability check remains authoritative.
                        var vmidLock = vmidGates.GetOrAdd(item.VmId ?? -id,
                            _ => new SemaphoreSlim(1, 1));
                        await vmidLock.WaitAsync(ct);
                        try
                        {
                            if (item.VmId is null or < 100)
                                throw new InvalidOperationException("Cannot create a VMID-specific snapshot: destination Proxmox VMID is missing/invalid.");

                            // Initial ONTAP gate before source power verification,
                            // snapshots or import. Older storage-name-only queue
                            // records keep their existing downstream resolver.
                            if (item.SelectedNetappVolumeIdAtQueue is > 0)
                                await BareProx.Services.Migration.Planning.NativeManualOntapStartGate
                                    .WaitAsync(scope.ServiceProvider, id, ct);
                            await RequireManualLeaseForExternalWorkAsync(db, id);
                            // Power state is checked for EACH VM immediately before
                            // the first ONTAP snapshot or Proxmox disk import. A
                            // failed manual source check is an item-only failure;
                            // the other queued VMs can continue.
                            var powerEvidence = await scope.ServiceProvider
                                .GetRequiredService<ManualVmPowerPreflight>()
                                .CheckWithSnapshotInventoryAsync(item, ct);
                            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                            {
                                ItemId = item.Id,
                                Step = "ManualPowerPreflight",
                                Level = "Info",
                                Utc = DateTime.UtcNow,
                                Message = "Manual source confirmed safe for powered-off migration using " +
                                    powerEvidence.Source + ": " + powerEvidence.Evidence
                            });
                            await RetryDatabaseAsync(() => db.SaveChangesAsync(ct), ct);
                            await RequireManualLeaseForExternalWorkAsync(db, id);
                            // Resolve the exact queued source target before snapshotting.
                            // No snapshots on volumes selected for another cluster.
                            var target = await MigrationQueuedTargetResolver.ReadAsync(db, item, ct);
                            var snapper = scope.ServiceProvider.GetRequiredService<IStorageSnapshotCoordinator>();
                            if (target.SelectedNetappVolumeId.HasValue)
                            {
                                await snapper.EnsureSnapshotsByVolumeIdsAsync(
                                    new[] { target.SelectedNetappVolumeId.Value },
                                    ct, item.VmId.Value);
                            }
                            else
                            {
                                var storages = ExtractStoragesFromItem(item)
                                    .Where(x => !string.IsNullOrWhiteSpace(x))
                                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                                if (storages.Count == 0 &&
                                    !string.IsNullOrWhiteSpace(target.StorageIdentifier))
                                {
                                    var mapped = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SelectedNetappVolumes.AsNoTracking()
                                        .Where(v => v.Disabled != true &&
                                            v.VolumeName == target.StorageIdentifier)
                                        .Select(v => v.VolumeName).Distinct().ToListAsync(ct);
                                    storages = mapped.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                                }
                                if (storages.Count == 0)
                                    throw new InvalidOperationException(
                                        "No mapped NetApp source volume for queued VMID " +
                                        item.VmId + "; import blocked.");
                                await snapper.EnsureSnapshotsAsync(storages, ct, item.VmId.Value);
                            }
                            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                            {
                                ItemId = item.Id, Step = "Snapshot", Level = "Info",
                                Message = "VMID " + item.VmId + ": NetApp migration snapshot created successfully.",
                                Utc = DateTime.UtcNow
                            });
                            await RetryDatabaseAsync(() => db.SaveChangesAsync(ct), ct);
                            // A distributed stop may arrive while ONTAP is
                            // creating the safety snapshot. Do not start an
                            // importer after the stop/owner proof is lost.
                            await MigrationQueuePlayback.WaitIfPausedAsync(ct);
                            await RequireManualLeaseForExternalWorkAsync(db, id);
                            await exec.ExecuteAsync(item, ct);
                            await MigrationQueuePlayback.WaitIfPausedAsync(ct);
                            // An importer can return after an operator stop or a
                            // competing instance has changed the durable owner.
                            // Its return is not permission to declare success.
                            // Recheck before committing Done; keep any completed
                            // external work for supervised reconciliation.
                            await RequireManualLeaseForExternalWorkAsync(db, id);
                        }
                        finally { vmidLock.Release(); }

                        // A local cooperative stop after import also forbids a
                        // success receipt, even if the importer ignored cancellation.
                        ct.ThrowIfCancellationRequested();
                        // The executor can save using this scoped context; clear its
                        // tracker before writing the final status so it cannot be undone.
                        db.ChangeTracker.Clear();
                        await SetFinalStatusAsync(db, id, "Done", "Info",
                            $"Processing done (run {runId})");
                        await ActivatorUtilities.CreateInstance<RetainedVmdkSourceDetach>(scope.ServiceProvider)
                            .RunAfterCompletionAsync(db, item, leaseToken, "Manual", ct);
                        _log.LogInformation("Migration queue {QueueId}, VMID {Vmid}: manual existing-VMDK import completed.",
                            id, item.VmId);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        await RecordFailedSafelyAsync(db, id,
                            $"Interrupted (run {runId}); check destination before retry.");
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _log.LogError(ex, "Run {RunId} item {ItemId} failed.", runId, id);
                        await RecordFailedSafelyAsync(db, id,
                            $"Processing failed (run {runId}): {ex.Message}");
                    }
                }

                async Task SetFinalStatusAsync(DbContext db, int id,
                    string status, string level, string message)
                {
                    await RetryDatabaseAsync(async () =>
                    {
                        // Status and journal must commit together. A competing
                        // startup recovery/stop may have changed Processing;
                        // never append a false "Done" or "Failed" receipt when
                        // our exact status CAS did not own the transition.
                        // Only short SQLite operations are retried, never
                        // snapshots, GuestPrep or Proxmox import.
                        await using var tx = await db.Database.BeginTransactionAsync(
                            System.Data.IsolationLevel.Serializable, CancellationToken.None);
                        try
                        {
                            // A successful manual completion must still own
                            // the exact original singleton and have no durable
                            // stop request at the same SQLite UPDATE boundary.
                            // Failure receipts remain permitted after a stop,
                            // but only under this same original Manual lease. A
                            // worker whose lease was replaced must not mark a
                            // newly-owned Processing row Failed or forge its log.
                            var changed = status == "Done"
                                ? await db.Set<MigrationQueueItem>()
                                    .Where(x => x.Id == id && x.Status == "Processing" &&
                                        db.Set<MigrationRunLease>().Any(lease =>
                                            lease.Id == 1 && lease.Token == leaseToken &&
                                            lease.Mode == "Manual") &&
                                        !db.Set<MigrationQueueLog>().Any(log =>
                                            log.Step == MigrationDistributedStopWatcher.RequestStep &&
                                            log.DataJson == stopTag))
                                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, status),
                                        CancellationToken.None)
                                : await db.Set<MigrationQueueItem>()
                                    .Where(x => x.Id == id && x.Status == "Processing" &&
                                        db.Set<MigrationRunLease>().Any(lease =>
                                            lease.Id == 1 && lease.Token == leaseToken &&
                                            lease.Mode == "Manual"))
                                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, status),
                                        CancellationToken.None);
                            if (changed != 1)
                                throw new InvalidOperationException(
                                    "Queue item " + id +
                                    " lost Processing status or its original Manual lease/stop fence; " +
                                    "terminal receipt refused and migration ownership retained.");

                            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                            {
                                ItemId = id, Step = "Item", Level = level,
                                Message = message, Utc = DateTime.UtcNow
                            });
                            await db.SaveChangesAsync(CancellationToken.None);
                            await tx.CommitAsync(CancellationToken.None);
                            return 0;
                        }
                        catch
                        {
                            // A failed SaveChanges leaves tracked log objects
                            // in this worker-local context. Clear before a
                            // bounded SQLITE_BUSY retry so one attempt cannot
                            // duplicate another attempt's terminal receipt.
                            db.ChangeTracker.Clear();
                            throw;
                        }
                    }, CancellationToken.None);
                }

                async Task RecordFailedSafelyAsync(DbContext db, int id, string message)
                {
                    try
                    {
                        db.ChangeTracker.Clear();
                        await SetFinalStatusAsync(db, id, "Failed", "Error", message);
                    }
                    catch (Exception logEx)
                    {
                        _log.LogError(logEx,
                            "Could not persist failure state for item {ItemId}; inspect before retry.", id);
                    }
                }

                async Task<int> TakeNextAsync()
                {
                    await admissionGate.WaitAsync(ct);
                    try
                    {
                        var playback = MigrationQueuePlayback.ReadState();
                        if (playback.Active && candidateIds.Count < 256)
                        {
                            using var extra = _scopeFactory.CreateScope();
                            var db = extra.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                            await RequireManualLeaseForExternalWorkAsync(db, 0);
                            var accepted = playback.AcceptedIds.Except(candidateIds).ToArray();
                            var additions = await db.Set<MigrationQueueItem>().AsNoTracking()
                                .Where(x => accepted.Contains(x.Id) && x.Status == "Queued" &&
                                    x.OutputDiskModeAtQueue != 2 && x.OutputDiskModeAtQueue != 3)
                                .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                                .Take(256 - candidateIds.Count).ToListAsync(ct);
                            foreach (var item in additions)
                            {
                                if (item.OutputDiskModeAtQueue.HasValue && item.OutputDiskModeAtQueue is not (0 or 1 or 2 or 3))
                                    throw new InvalidOperationException("Unknown manual disk method in additional queued VM.");
                                if (!frozenPlanById.TryAdd(item.Id, item))
                                    throw new InvalidOperationException("Duplicate manual queue admission.");
                                candidateIds.Add(item.Id);
                            }
                        }
                        if (nextIndex < candidateIds.Count)
                        {
                            Interlocked.Increment(ref activeWorkers);
                            return candidateIds[nextIndex++];
                        }
                        return Volatile.Read(ref activeWorkers) == 0 ? 0 : -1;
                    }
                    finally { admissionGate.Release(); }
                }

                async Task WorkerAsync(int workerNumber)
                {
                    while (!ct.IsCancellationRequested)
                    {
                        await MigrationQueuePlayback.WaitIfPausedAsync(ct);
                        var id = await TakeNextAsync();
                        if (id == 0) return;
                        if (id < 0) { await Task.Delay(250, ct); continue; }
                        try { await ProcessItemAsync(id, workerNumber); }
                        finally { Interlocked.Decrement(ref activeWorkers); }
                    }
                }

                _log.LogInformation("Run {RunId}: {Count} queued VMs, {Workers} parallel workers.",
                    runId, candidateIds.Count, maxParallel);
                await Task.WhenAll(Enumerable.Range(1, maxParallel)
                    .Select(WorkerAsync));
                // A completed Task.WhenAll alone does not mean every
                // import succeeded: failed items were intentionally caught
                // and left terminal. Release cross-instance ownership only
                // if ALL planned items have persisted Done.
                using (var auditScope = _scopeFactory.CreateScope())
                {
                    var auditDb = auditScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                    var finished = await auditDb.Set<MigrationQueueItem>().AsNoTracking()
                        .Where(x => candidateIds.Contains(x.Id) && x.Status == "Done")
                        .Select(x => x.Id).ToListAsync(CancellationToken.None);
                    // A Done label by itself is not evidence that THIS frozen
                    // run executed and committed every item. The terminal log
                    // is written atomically with Processing -> Done; require
                    // one distinct exact-run receipt for every frozen VM before
                    // allowing the worker to release its durable run lease.
                    // This is read-only audit, never a retry of guest/storage work.
                    var expectedDoneMessage = "Processing done (run " + runId + ")";
                    var receiptCount = await auditDb.Set<MigrationQueueLog>().AsNoTracking()
                        .Where(x => candidateIds.Contains(x.ItemId) &&
                            x.Step == "Item" && x.Level == "Info" &&
                            x.Message == expectedDoneMessage)
                        .Select(x => x.ItemId).Distinct()
                        .CountAsync(CancellationToken.None);
                    safeToReleaseLease = !ct.IsCancellationRequested &&
                        finished.Count == candidateIds.Count &&
                        receiptCount == candidateIds.Count;
                    if (!safeToReleaseLease)
                        _log.LogWarning(
                            "Run {RunId}: frozen batch audit incomplete (Done {Done}/{Expected}, " +
                            "exact terminal receipts {Receipts}/{Expected}); retain lease for recovery.",
                            runId, finished.Count, candidateIds.Count, receiptCount);
                }
                _log.LogInformation("Migration queue: frozen batch complete (run {RunId})", runId);
            }
            finally
            {
                if (safeToReleaseLease && !ct.IsCancellationRequested)
                {
                    try
                    {
                        using var releaseScope = _scopeFactory.CreateScope();
                        var ownership = releaseScope.ServiceProvider.GetRequiredService<
                            BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService>();
                        // The earlier audit is only advisory. Re-prove the entire
                        // frozen Done batch and exact-run receipts INSIDE the
                        // atomic lease DELETE, closing audit-to-release races.
                        if (!await ownership.ReleaseVerifiedManualBatchAsync(
                                leaseToken, runId, candidateIds, CancellationToken.None))
                            _log.LogError(
                                "Manual run {RunId}: atomic batch receipt/owner verification refused release; inspect before retry.",
                                runId);
                    }
                    catch (Exception ex)
                    {
                        _log.LogError(ex, "Manual run {RunId}: DB ownership release failed; manual reconciliation required.", runId);
                    }
                }
                else
                    _log.LogWarning("Manual run {RunId}: DB lease retained after interruption, failure or unverified completion; inspect before other migration runs.", runId);
                // This receipt records ONLY local manual worker exit after its
                // child Task.WhenAll has unwound. It does not prove VMware,
                // ONTAP or Proxmox accepted jobs have stopped.
                try
                {
                    using var stopScope = _scopeFactory.CreateScope();
                    var stopDb = stopScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                    var exactOwnerHeld = await stopDb.Set<MigrationRunLease>().AsNoTracking()
                        .AnyAsync(x => x.Id == 1 && x.Token == leaseToken,
                            CancellationToken.None);
                    var workerExitStopTag = MigrationDistributedStopWatcher.LeaseTag(leaseToken);
                    if (exactOwnerHeld &&
                        await stopDb.Set<MigrationQueueLog>().AsNoTracking()
                            .AnyAsync(x => x.Step ==
                                MigrationDistributedStopWatcher.RequestStep &&
                                x.DataJson == workerExitStopTag, CancellationToken.None))
                    {
                        var anchor = await stopDb.Set<MigrationQueueItem>().AsNoTracking()
                            .OrderBy(x => x.Id).Select(x => (int?)x.Id)
                            .FirstOrDefaultAsync(CancellationToken.None);
                        if (anchor.HasValue)
                        {
                            stopDb.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                            {
                                ItemId = anchor.Value,
                                Utc = DateTime.UtcNow,
                                Step = "OperatorDistributedManualWorkerExited",
                                DataJson = workerExitStopTag,
                                Level = "Warning",
                                Message = "Instance " + MigrationDistributedStopWatcher.InstanceIdentity +
                                    " manual migration worker task exited after local child tasks unwound. External infrastructure operations NOT verified."
                            });
                            await stopDb.SaveChangesAsync(CancellationToken.None);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Could not persist manual worker exit receipt; lease recovery remains unverified.");
                }
                _log.LogInformation("Migration queue: stop (run {RunId})", runId);
            }
        }

        // ---- Helpers ----

        /// <summary>
        /// Extract distinct Proxmox storage names from a queued item (based on DisksJson).
        /// Accepts storage keys: storage/Storage/datastore/targetStorage/dstStorage/storageName.
        /// </summary>
        // SQLite WAL permits one writer. Retry transient SQLite lock conflicts,
        // but never retry the import itself. EF's contexts remain worker-local.
        private static async Task<T> RetryDatabaseAsync<T>(Func<Task<T>> action, CancellationToken ct)
        {
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try { return await action(); }
                catch (Microsoft.Data.Sqlite.SqliteException ex)
                    when ((ex.SqliteErrorCode is 5 or 6) && attempt < 5)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), ct);
                }
            }
        }

        private static IEnumerable<string> ExtractStoragesFromItem(MigrationQueueItem item)
        {
            if (string.IsNullOrWhiteSpace(item.DisksJson))
                return Array.Empty<string>();

            try
            {
                using var doc = JsonDocument.Parse(item.DisksJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return Array.Empty<string>();

                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string[] keys = { "storage", "Storage", "datastore", "Datastore", "targetStorage", "TargetStorage", "dstStorage", "storageName", "StorageName" };

                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;

                    foreach (var k in keys)
                    {
                        if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                        {
                            var s = v.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) set.Add(s!);
                            break;
                        }
                    }
                }

                return set; // distinct storages
            }
            catch
            {
                // bad JSON? just treat as no storages
                return Array.Empty<string>();
            }
        }
        private static async Task LogSnapshotEventForItems(DbContext db,
            IReadOnlyList<int> itemIds, string message, string runId,
            CancellationToken ct, string level = "Info")
        {
            if (itemIds.Count == 0) return;
            var now = DateTime.UtcNow;
            foreach (var id in itemIds)
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = id, Step = "Snapshot", Level = level,
                    Message = $"{message} (run {runId})", Utc = now
                });
            await db.SaveChangesAsync(ct);
        }
    }
}
