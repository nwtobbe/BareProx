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
using System.Net.Http;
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
/// Original-process, bounded native cutover-wave rendezvous. Converts only
/// after EVERY surviving source in the SAME verified ONTAP volume has been
/// independently shut down, pinned and durably identified. Each volume gets
/// its own wave snapshot. A VM that exits with a verified FailedRetained
/// claim before the snapshot is excluded from the final frozen roster;
/// no automatic retry, source power change or previous snapshot reuse.
///
/// The durable journal is the authority across crashes. This in-memory
/// rendezvous is NEVER reconstructed after restart; unknown post/clone
/// outcomes retain the original failed-VM recovery; the temporary shared
/// snapshot can be cleaned after all original workers and clone jobs end.
/// Manual QCOW2/RAW reuse the same immutable source-off and exact cleanup
/// witness through their original Manual worker identity and join eligible
/// Automatic RAW/QCOW2 sources in the SAME datastore snapshot group. Only
/// existing-VMDK reference jobs remain outside this cohort.
/// </summary>
internal sealed class NativeSharedWaveCutoverCoordinator
{
    private sealed record Arrival(
        HttpClient Ontap, Func<CancellationToken, Task> ProveOffAndPinned);

    private sealed class Group(NativeSharedCutoverWaveJournal.Cohort planned)
    {
        internal readonly NativeSharedCutoverWaveJournal.Cohort Planned = planned;
        internal readonly object Gate = new();
        internal readonly Dictionary<int, Arrival> Arrived = new();
        internal readonly HashSet<int> ExitedFailed = new();
        internal readonly TaskCompletionSource<NativeOntapCutoverSnapshotService.SnapshotReceipt>
            Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Started;
        internal NativeSharedCutoverWaveJournal.Cohort? Frozen;
        internal NativeOntapCutoverSnapshotService.SnapshotReceipt? Snapshot;
        internal (string Step, string Message)? DisplayWait;
    }

    private readonly IServiceScopeFactory scopes;
    private readonly ILogger<NativeSharedWaveCutoverCoordinator> logger;
    private readonly NativeQcow2DatabaseRunLeaseService.Lease batch;
    private readonly CancellationToken batchStopping;
    private readonly Dictionary<int, Group> byQueue;
    // The same gate survives all conversion rosters in the original batch.
    // Datastore aliases cannot race through one physical volume's
    // prior-wave check/POST, and a failed snapshot fences later cohorts.
    internal sealed class VolumeGate
    {
        internal readonly SemaphoreSlim Lock = new(1, 1);
        internal bool Failed;
    }
    private readonly ConcurrentDictionary<Guid, VolumeGate> volumeGates;

    private NativeSharedWaveCutoverCoordinator(
        IServiceScopeFactory scopes, NativeQcow2DatabaseRunLeaseService.Lease batch,
        CancellationToken batchStopping, Dictionary<int, Group> byQueue,
        ILogger<NativeSharedWaveCutoverCoordinator> logger,
        ConcurrentDictionary<Guid, VolumeGate> volumeGates)
    {
        this.scopes = scopes;
        this.logger = logger;
        this.batch = batch;
        this.batchStopping = batchStopping;
        this.byQueue = byQueue;
        this.volumeGates = volumeGates;
    }

    internal static async Task<NativeSharedWaveCutoverCoordinator> PlanAsync(
        IServiceScopeFactory scopes, NativeQcow2DatabaseRunLeaseService.Lease batch,
        IReadOnlyList<int> readyQueueIds, int configuredWaveLimit, CancellationToken ct,
        ConcurrentDictionary<Guid, VolumeGate>? volumeGates = null)
    {
        volumeGates ??= new ConcurrentDictionary<Guid, VolumeGate>();
        // The planner consumes an exact Settings-bounded RAW/QCOW2 wave
        // that may mix powered-off Manual sources with automatic source-off
        // workers. The journal separately verifies every original Manual
        // versus Native* attempt, volume and lease; no owner impersonation,
        // silent truncation or splitting of an admitted roster is allowed.
        if (batch.Mode != "NativeBatch" || batch.Token == Guid.Empty ||
            configuredWaveLimit is < 1 or > NativeMigrationConcurrencyPlan.MaximumParallelMigrations ||
            readyQueueIds is null || readyQueueIds.Count > configuredWaveLimit ||
            readyQueueIds.Any(id => id <= 0) ||
            readyQueueIds.Distinct().Count() != readyQueueIds.Count)
            throw new InvalidDataException("Shared wave requires one exact prepared native batch within the configured migration limit.");
        var map = new Dictionary<int, Group>();
        using var scope = scopes.CreateScope();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<NativeSharedWaveCutoverCoordinator>>();
        if (readyQueueIds.Count == 0)
            return new NativeSharedWaveCutoverCoordinator(scopes, batch, ct, map, logger, volumeGates);

        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        var infra = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var cloneRows = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => readyQueueIds.Contains(x.Id) &&
                (x.OutputDiskModeAtQueue == 2 || x.OutputDiskModeAtQueue == 3))
            .Select(x => new { x.Id, x.StorageIdentifierAtQueue }).ToArrayAsync(ct);
        int[] cloneIds = cloneRows.Select(x => x.Id).ToArray();
        var datastoreById = cloneRows.ToDictionary(x => x.Id, x => x.StorageIdentifierAtQueue);
        if (cloneIds.Length != 0)
        {
            var groups = await NativeSharedCutoverWaveJournal.PlanVerifiedVolumesAsync(
                db, infra, batch, Guid.NewGuid(), cloneIds, ct);
            foreach (var cohort in groups)
            {
                var state = new Group(cohort);
                logger.LogInformation("Next conversion wave: datastore {Datastore}, {Jobs} QCOW2/RAW jobs, ONTAP volume {VolumeUuid}, wave {WaveId}.",
                    datastoreById[cohort.Members[0].QueueId], cohort.Members.Length,
                    cohort.VolumeUuid, cohort.WaveId);
                foreach (var member in cohort.Members)
                    if (!map.TryAdd(member.QueueId, state))
                        throw new InvalidDataException("One native VM belongs to several ONTAP snapshot groups.");
            }
        }
        return new NativeSharedWaveCutoverCoordinator(scopes, batch, ct, map, logger, volumeGates);
    }

    internal NativeSharedSnapshotProvider? ProviderFor(int queueId) =>
        byQueue.TryGetValue(queueId, out var group)
            ? (id, ontap, pin, ct) => ArriveAsync(group, id, ontap, pin, ct)
            : null;

    internal sealed record DisplayGroup(int[] QueueIds, int[] ArrivedIds, bool Started,
        DateTime? SnapshotVerifiedAtUtc, string? Step, string? Message);

    internal DisplayGroup[] ReadDisplay(Guid batchToken)
    {
        if (batch.Token != batchToken) return [];
        return byQueue.Values.Distinct().Select(group =>
        {
            lock (group.Gate)
            {
                return new DisplayGroup(
                    group.Planned.Members.Select(member => member.QueueId)
                        .Where(id => !group.ExitedFailed.Contains(id)).ToArray(),
                    group.Arrived.Keys.ToArray(), group.Started, group.Snapshot?.VerifiedAtUtc,
                    group.DisplayWait?.Step, group.DisplayWait?.Message);
            }
        }).ToArray();
    }

    internal MigrationWaitProgress.Snapshot? ReadBarrierWait(long queueId)
    {
        if (queueId is <= 0 or > int.MaxValue || !byQueue.TryGetValue((int)queueId, out var group))
            return null;
        lock (group.Gate)
        {
            if (group.Frozen is not null || group.Ready.Task.IsCompleted ||
                !group.Arrived.ContainsKey((int)queueId))
                return null;

            int arrived = group.Arrived.Count;
            int excluded = group.ExitedFailed.Count;
            int total = group.Planned.Members.Length - excluded;
            int remaining = total - arrived;
            string message = remaining > 0
                ? $"ONTAP post-shutdown wave: {arrived}/{total} VMs at the power-off checkpoint — waiting for {remaining} VM(s)."
                : $"ONTAP post-shutdown wave: {arrived}/{total} VMs at the power-off checkpoint — verifying all sources before shared snapshot.";
            if (excluded != 0)
                message += $" {excluded} VM(s) excluded after retained failure.";
            return new MigrationWaitProgress.Snapshot(message, null, null);
        }
    }

    private async Task<NativeSharedSnapshotSource> ArriveAsync(
        Group group, int queueId, HttpClient ontap,
        Func<CancellationToken, Task> proveOffAndPinned, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ontap);
        ArgumentNullException.ThrowIfNull(proveOffAndPinned);
        if (!byQueue.TryGetValue(queueId, out var matched) || matched != group)
            throw new InvalidDataException("Native shared wave source was not admitted.");
        bool launch = false;
        lock (group.Gate)
        {
            if (group.ExitedFailed.Contains(queueId))
                throw new InvalidOperationException("Exited failed native VM cannot reuse a common ONTAP snapshot.");
            if (group.Started)
            {
                // Repeat requests after this VM's original snapshot arrival
                // are read-only. Never replay group creation or alter its
                // frozen membership when preboot/postboot recheck ownership.
                if (!group.Arrived.ContainsKey(queueId))
                    throw new InvalidOperationException("Unadmitted VM cannot join a frozen common snapshot.");
            }
            else
            {
                if (!group.Arrived.TryAdd(queueId, new Arrival(ontap, proveOffAndPinned)))
                    throw new InvalidOperationException("Native source already arrived at its ONTAP snapshot barrier.");
                if (group.Arrived.Count + group.ExitedFailed.Count ==
                    group.Planned.Members.Length)
                {
                    group.Started = true;
                    launch = true;
                }
            }
        }
        if (launch) await CreateGroupAsync(group).ConfigureAwait(false);
        var snapshot = await group.Ready.Task.WaitAsync(ct).ConfigureAwait(false);
        NativeSharedCutoverWaveJournal.Cohort frozen;
        lock (group.Gate)
            frozen = group.Frozen ??
                throw new InvalidOperationException("Shared snapshot has no frozen original wave.");
        return new NativeSharedSnapshotSource(frozen, queueId, snapshot,
            async token =>
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                await NativeSharedCutoverWaveJournal.RequireSharedSourceForConversionAsync(
                    db, batch, frozen, queueId, snapshot, token).ConfigureAwait(false);
            });
    }

    /// <summary>
    /// Called ONLY AFTER VmRun has drained and durably retained the exact
    /// failed worker. Before snapshot creation this VM is excluded; once
    /// creation has started the immutable group is never rewritten and
    /// a later failure keeps its VM recovery claims but does not veto wave
    /// snapshot cleanup after every worker and clone operation has ended.
    /// </summary>
    internal async Task RetainExitedFailureAsync(int queueId)
    {
        if (!byQueue.TryGetValue(queueId, out var group)) return;
        bool launch = false;
        lock (group.Gate)
        {
            if (group.Started) return;
            // A source which arrived after shutdown but then suffered a
            // verified worker exit BEFORE ANY group snapshot POST must not
            // strand the other converted VMs at the barrier. Exclude it
            // only now, with its original failed owner retained. Once
            // Started is set, membership is immutable. Later failures
            // participate in terminal-worker wave snapshot cleanup.
            group.Arrived.Remove(queueId);
            if (!group.ExitedFailed.Add(queueId))
                return;
            if (group.Arrived.Count + group.ExitedFailed.Count ==
                group.Planned.Members.Length)
            {
                group.Started = true;
                launch = group.Arrived.Count != 0;
                if (!launch)
                    group.Ready.TrySetException(new InvalidOperationException(
                        "Every VM in this ONTAP volume cohort failed before its cutover snapshot."));
            }
        }
        if (launch) await CreateGroupAsync(group).ConfigureAwait(false);
    }

    private async Task CreateGroupAsync(Group group)
    {
        string stage = "Waiting for ONTAP volume snapshot ownership";
        var volumeGate = volumeGates.GetOrAdd(group.Planned.VolumeUuid, _ => new VolumeGate());
        bool acquired = false;
        void SetProgress(string message)
        {
            lock (group.Gate) group.DisplayWait = ("NativeSharedWaveProgress", message);
        }
        try
        {
            batchStopping.ThrowIfCancellationRequested();
            SetProgress(stage);
            await volumeGate.Lock.WaitAsync(batchStopping).ConfigureAwait(false);
            acquired = true;
            if (volumeGate.Failed)
                throw new InvalidOperationException("An earlier datastore on this ONTAP volume failed shared snapshot creation; review its original recovery evidence.");
            stage = "Recording shared wave membership";
            Arrival[] arrivals;
            NativeSharedCutoverWaveJournal.Cohort frozen;
            lock (group.Gate)
            {
                var members = group.Planned.Members
                    .Where(x => group.Arrived.ContainsKey(x.QueueId)).ToArray();
                if (members.Length == 0)
                    throw new InvalidOperationException("No surviving source can create a shared ONTAP snapshot.");
                frozen = NativeSharedCutoverWaveJournal.Freeze(
                    group.Planned.WaveId, batch.Token, members);
                group.Frozen = frozen;
                arrivals = members.Select(x => group.Arrived[x.QueueId]).ToArray();
            }
            SetProgress(stage);
            using (var scope = scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                await NativeSharedCutoverWaveJournal.RegisterAsync(
                    db, batch, frozen, batchStopping);
            }

            async Task RequireDurable(CancellationToken token)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                await NativeSharedCutoverWaveJournal.RequireAllShutdownAsync(
                    db, batch, frozen, token);
            }

            bool sourceOffRecorded = false;
            async Task VerifySourcesBeforeSubmissionAsync(CancellationToken token)
            {
                // The first submission records the live proof at the same
                // boundary. A definitively rejected POST requires fresh reads
                // before resubmission, with the original receipts retained.
                for (int i = 0; i < arrivals.Length; i++)
                {
                    SetProgress($"{stage} · VM {i + 1}/{arrivals.Length}");
                    if (sourceOffRecorded)
                    {
                        await arrivals[i].ProveOffAndPinned(token);
                        continue;
                    }

                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                    await NativeSharedCutoverWaveJournal.RecordSourceOffAsync(
                        db, batch, frozen, frozen.Members[i].QueueId,
                        arrivals[i].ProveOffAndPinned, token);
                }
                sourceOffRecorded = true;
            }
            stage = "Checking ONTAP volume and clone compatibility";
            SetProgress(stage);
            logger.LogInformation(
                "Migration wave {WaveId}, volume {VolumeUuid}: preparing a shared ONTAP snapshot for {MemberCount} VMs.",
                frozen.WaveId, frozen.VolumeUuid, frozen.Members.Length);
            await BareProx.Services.Migration.OntapNative.Storage.NativeOntapControllerSessionFactory
                .RequireCloneCompatibleVolumeAsync(arrivals[0].Ontap, frozen.VolumeUuid, batchStopping, retryReads: true);
            // A shared wave may only submit a snapshot after its entire
            // pinned ONTAP volume reports no pending file clone splits.
            // Keep the original workers and frozen membership while waiting.
            async Task ReportWaitingAsync(NativeMigrationSnapshotService.WaitStatus status, CancellationToken token)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                const string step = "NativeOntapSnapshotWaiting";
                var message = "Waiting on ONTAP: " + (status.Reason switch
                {
                    NativeMigrationSnapshotService.WaitReason.SisCloneOwners => status.Count + " snapshot(s) owned by SIS Clone; waiting for dependency release.",
                    NativeMigrationSnapshotService.WaitReason.FileSplits => status.Count + " pending file clone splits. " + NativeOntapSnapshotSplitWait.EtaLabel(status.Eta),
                    _ => "Snapshot creation definitively rejected because of snapshot-backed clones."
                }) + " Rechecking in 60 seconds.";
                lock (group.Gate) group.DisplayWait = (step, message);
                logger.LogDebug("Migration wave {WaveId}, volume {VolumeUuid}: {StorageWait}",
                    frozen.WaveId, frozen.VolumeUuid, message);
                foreach (var member in frozen.Members)

                    db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                    {
                        ItemId = member.QueueId, Utc = DateTime.UtcNow,
                        Step = step, Level = "Info", Message = message
                    });
                await db.SaveChangesAsync(token);
            }
            // A new shared wave may not create its snapshot until the
            // PREVIOUS shared wave on this SAME volume has had its
            // snapshot deletion durably confirmed by the cleanup worker.
            async Task PriorWaveAsync(CancellationToken waitToken)
            {
                using var scope = scopes.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>();
                await NativePriorWaveSnapshotGate.WaitAsync(
                    store, arrivals[0].Ontap, frozen.VolumeUuid,
                    async (pending, progress, token) =>
                    {
                        using var report = scopes.CreateScope();
                        var db = report.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                        const string step = "NativeOntapPriorWaveWaiting";
                        var message = "Waiting on ONTAP: " + pending +
                            " previous wave snapshot(s) not yet confirmed deleted. " + progress + "Rechecking in 60 seconds.";
                        lock (group.Gate) group.DisplayWait = (step, message);
                        logger.LogDebug(
                            "Migration wave {WaveId}, volume {VolumeUuid}: waiting for deletion of {PendingCount} previous wave snapshots.",
                            frozen.WaveId, frozen.VolumeUuid, pending);
                        foreach (var member in frozen.Members)
                            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                            {
                                ItemId = member.QueueId, Utc = DateTime.UtcNow,
                                Step = step, Level = "Info", Message = message
                            });
                        await db.SaveChangesAsync(token);
                    }, waitToken);
            }
            async Task ReportRecoveryAsync(string message, CancellationToken token)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                foreach (var member in frozen.Members)
                    db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                    {
                        ItemId = member.QueueId, Utc = DateTime.UtcNow,
                        Step = "NativeSharedSnapshotRecovery", Level = "Info", Message = message
                    });
                await db.SaveChangesAsync(token);
            }

            var service = new NativeOntapCutoverSnapshotService();
            var snapshot = await service.CreateVerifiedSharedWaveAsync(
                arrivals[0].Ontap, frozen, RequireDurable,
                VerifySourcesBeforeSubmissionAsync, TimeSpan.FromMinutes(60),
                batchStopping, ReportWaitingAsync, PriorWaveAsync,
                value =>
                {
                    stage = value;
                    SetProgress(value);
                    logger.LogDebug("Migration wave {WaveId}, volume {VolumeUuid}: shared snapshot step {Stage}.",
                        frozen.WaveId, frozen.VolumeUuid, value);
                }, ReportRecoveryAsync);
            stage = "Recording the verified shared snapshot";
            SetProgress(stage);
            using (var scope = scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                await NativeSharedCutoverWaveJournal.RecordSharedSnapshotAsync(
                    db, batch, frozen, snapshot, batchStopping);
            }
            lock (group.Gate)
            {
                group.Snapshot = snapshot;
                group.DisplayWait = null;
            }
            group.Ready.TrySetResult(snapshot);
            logger.LogInformation(
                "Migration wave {WaveId}, volume {VolumeUuid}: shared snapshot {SnapshotUuid} verified for {MemberCount} VMs.",
                frozen.WaveId, frozen.VolumeUuid, snapshot.SnapshotUuid, frozen.Members.Length);
        }
        catch (OperationCanceledException error) when (batchStopping.IsCancellationRequested)
        {
            SetProgress("Shared snapshot canceled");
            group.Ready.TrySetException(error);
            logger.LogWarning("Migration wave {WaveId}, volume {VolumeUuid}: snapshot processing canceled at {Stage}.",
                group.Planned.WaveId, group.Planned.VolumeUuid, stage);
        }
        catch (Exception error)
        {
            logger.LogError("Migration wave {WaveId}, volume {VolumeUuid}: shared snapshot failed at {Stage} ({ErrorType}).",
                group.Planned.WaveId, group.Planned.VolumeUuid, stage, error.GetType().Name);
            SetProgress("Shared snapshot failed · see Logs");
            // The original attempts retain recovery if the exact shared
            // snapshot cannot be verified and recorded.
            group.Ready.TrySetException(new InvalidOperationException(
                $"Shared ONTAP snapshot {group.Planned.SnapshotName} failed at step '{stage}': {error.Message}", error));
            if (acquired) volumeGate.Failed = true;
        }
        finally
        {
            // Release only after the successful snapshot receipt is durable,
            // or fence sibling groups on failure. The next alias must then
            // wait for the original snapshot's verified deletion/clone splits.
            if (acquired) volumeGate.Lock.Release();
        }
    }

    /// <summary>
    /// Manual guests remain STOPPED. Require their one exact stopped-target
    /// disk receipt to name this coordinator's original frozen wave snapshot,
    /// never a per-VM bareprox-cutover snapshot or a sibling volume.
    /// This is a read-only completion gate, not firstboot/guest proof.
    /// </summary>
    internal async Task RequireManualReadyAsync(int queueId, Guid attempt, CancellationToken ct)
    {
        if (!byQueue.TryGetValue(queueId, out var group))
            throw new InvalidOperationException("Manual conversion is not in the original shared wave.");
        NativeSharedCutoverWaveJournal.Cohort? frozen;
        NativeOntapCutoverSnapshotService.SnapshotReceipt? snapshot;
        lock (group.Gate) { frozen = group.Frozen; snapshot = group.Snapshot; }
        if (frozen is null || snapshot is null)
            throw new InvalidOperationException("Manual wave has no independently verified ONTAP snapshot.");
        var member = frozen.Members.SingleOrDefault(x => x.QueueId == queueId);
        if (member is null || member.AttemptToken != attempt ||
            snapshot.VolumeUuid != frozen.VolumeUuid ||
            snapshot.Name != frozen.SnapshotName ||
            snapshot.SnapshotUuid == Guid.Empty)
            throw new InvalidDataException("Manual worker lost its original snapshot/attempt identity.");
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        if (!await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                db, queueId, attempt, batch.Token, ct))
            throw new InvalidOperationException("Manual worker is not the original running cutover owner.");
        var evidence = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == NativeManualDiskExecutionService.ReadyStep &&
                x.Level == "Info")
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct);
        if (evidence.Length != 1 || string.IsNullOrWhiteSpace(evidence[0]))
            throw new InvalidDataException("Manual stopped-target conversion has no unique verified disk receipt.");
        NativeOntapCutoverSnapshotService.SnapshotReceipt? final;
        try
        {
            final = JsonSerializer.Deserialize<
                NativeOntapCutoverSnapshotService.SnapshotReceipt>(evidence[0]!);
        }
        catch (JsonException) { final = null; }
        if (final is null || final.SnapshotUuid != snapshot.SnapshotUuid ||
            final.VolumeUuid != snapshot.VolumeUuid || final.Name != snapshot.Name ||
            final.VerifiedAtUtc != snapshot.VerifiedAtUtc)
            throw new InvalidDataException(
                "Manual completed disks reference another snapshot or ONTAP volume; retain worker ownership.");
    }

    // Called by the original worker immediately after verified disk
    // publication and BEFORE releasing its conversion slot. This does not
    // wait for first boot and does not mark the VM Done.
    internal async Task RecordDisksReadyAsync(int queueId, Guid attempt,
        NativeCloneExecutionWitness.Job[] operations, CancellationToken ct)
    {
        if (!byQueue.TryGetValue(queueId, out var group)) return;
        NativeSharedCutoverWaveJournal.Cohort? frozen;
        NativeOntapCutoverSnapshotService.SnapshotReceipt? snapshot;
        lock (group.Gate) { frozen = group.Frozen; snapshot = group.Snapshot; }
        if (frozen is null || snapshot is null ||
            !frozen.Members.Any(x => x.QueueId == queueId))
            throw new InvalidOperationException("Disk-ready handoff lacks its original frozen wave.");
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        var item = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct);
        var volume = await scope.ServiceProvider
            .GetRequiredService<ApplicationDbContext>()
            .SelectedNetappVolumes.AsNoTracking()
            .SingleAsync(x => x.Id == item.SelectedNetappVolumeIdAtQueue, ct);
        if (volume.Disabled == true || volume.NetappControllerId <= 0 ||
            !Guid.TryParse(volume.Uuid, out var volumeId) ||
            volumeId != frozen.VolumeUuid ||
            operations.Any(x => x.Volume != volumeId ||
                x.JobId is not Guid id || id == Guid.Empty))
            throw new InvalidDataException(
                "Shared disks-ready proof has an invalid ONTAP volume or clone job.");
        var controller = scope.ServiceProvider
            .GetRequiredService<NativeOntapControllerSessionFactory>();
        // The automatic session gate intentionally rejects the original
        // Manual worker route. Manual admission/volume/target identity is
        // already pinned in its own immutable wave and ReadyStep receipt.
        // Use only that pinned controller for Manual; never impersonate an
        // automatic NativeWindows reservation to obtain the session.
        using (var ontap = item.NativeQcow2SelectedAtQueue
            ? await controller.OpenForQueuedVolumeAsync(
                volume.NetappControllerId, item, volumeId, ct)
            : await controller.OpenAsync(volume.NetappControllerId, ct))
        {
            if (!item.NativeQcow2SelectedAtQueue)
                await NativeOntapControllerSessionFactory
                    .RequireCloneCompatibleVolumeAsync(ontap, volumeId, ct);
            // Verify remote success NOW, before ONTAP ages out the short-lived
            // clone job UUIDs while a later SIS split delays DELETE. No new
            // clone POST, retry or guest operation is authorized here.
            foreach (var jobId in operations.Select(x => x.JobId!.Value).Distinct())
            {
                using var response = await MigrationHttpReadRetry.GetAsync(ontap,
                    $"cluster/jobs/{jobId:D}?fields=state,code", ct);
                response.EnsureSuccessStatusCode();
                using var document = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync(ct));
                var result = document.RootElement;
                if (!result.TryGetProperty("state", out var state) ||
                    state.GetString() != "success" ||
                    (result.TryGetProperty("code", out var code) &&
                     code.ToString() != "0"))
                    throw new InvalidDataException(
                        "Original ONTAP clone job has not independently succeeded; disk wave receipt withheld.");
            }
        }
        await NativeSharedWaveDisksReadyJournal.RecordAsync(
            db, frozen, snapshot, queueId, attempt, operations, ct);
        NativeSharedWaveSnapshotCleanupWorker.RequestSweep();
    }

    // Called after ALL underlying wave workers/scopes have drained, not from
    // a canceled WaitAsync wrapper. A pre-snapshot excluded VM has no shared
    // snapshot dependency and does not need a cleanup receipt.
    internal async Task RecordCleanupExitAsync(int queueId, Guid attempt,
        NativeCloneExecutionWitness.Job[] jobs, bool unknown, CancellationToken ct)
    {
        if (!byQueue.TryGetValue(queueId, out var group)) return;
        NativeSharedCutoverWaveJournal.Cohort? frozen;
        NativeOntapCutoverSnapshotService.SnapshotReceipt? snapshot;
        lock (group.Gate) { frozen = group.Frozen; snapshot = group.Snapshot; }
        if (frozen is null || snapshot is null ||
            !frozen.Members.Any(x => x.QueueId == queueId)) return;
        using var scope = scopes.CreateScope();
        await NativeSharedWaveCleanupExitJournal.RecordAsync(
            scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db,
            frozen, snapshot, queueId, attempt, jobs, unknown, ct);
    }

    /// <summary>
    /// Best-effort positive group conversion receipt AFTER the original
    /// native per-VM completion verifier has accepted the clone operations,
    /// guest boot, QGA/NIC identities and retired exact durable owners.
    /// A logging outage retains the shared snapshot rather than falsely
    /// failing an already verified Done VM.
    /// </summary>
    internal async Task RecordVerifiedAsync(int queueId, Guid attemptId,
        NativeQcow2MigrationExecutionFlow.Completed completed, CancellationToken ct)
    {
        if (!byQueue.TryGetValue(queueId, out var group)) return;
        NativeSharedCutoverWaveJournal.Cohort? frozen;
        NativeOntapCutoverSnapshotService.SnapshotReceipt? snapshot;
        lock (group.Gate) { frozen = group.Frozen; snapshot = group.Snapshot; }
        if (frozen is null || snapshot is null ||
            !frozen.Members.Any(x => x.QueueId == queueId))
            throw new InvalidOperationException("Completed VM lacks its original immutable shared ONTAP snapshot.");

        var member = frozen.Members.Single(x => x.QueueId == queueId);
        if (member.AttemptToken != attemptId ||
            completed.Boot.VmId != member.TargetVmId ||
            (completed.Disks.Count == 0 && completed.ClonedDisks is null))
            throw new InvalidDataException("Shared clone conversion has no original verified disk/attempt/guest evidence.");
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        var row = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct);
        if (row.Status != "Done" || row.VmId != member.TargetVmId ||
            row.SelectedNetappVolumeIdAtQueue != member.SelectedNetappVolumeId ||
            row.VmxPath != member.SourceVmxPath ||
            NativeVmdkQueueReceipt.Fingerprint(row) != member.QueueSha256 ||
            await db.Set<MigrationQueueLog>().AnyAsync(x =>
                x.ItemId == queueId &&
                (x.Step == NativeSharedCutoverWaveJournal.ConversionVerifiedStep ||
                 x.Step == "NativeFailure"), ct) ||
            // The independent completion verifier may write Finished with
            // Warning when earlier informational guest/network warnings were
            // recorded. It has nevertheless verified destination/source,
            // retired exact attempts and atomically persisted Finished.
            // Level is NOT a success token. Require the exact durable
            // retirement proof as well as the terminal Finished receipt.
            !await db.Set<MigrationQueueLog>().AnyAsync(x =>
                x.ItemId == queueId && x.Step == "Finished" &&
                (x.Level == "Info" || x.Level == "Warning"), ct) ||
            !await db.Set<MigrationQueueLog>().AnyAsync(x =>
                x.ItemId == queueId &&
                x.Step == NativeParallelOwnership.RetiredStep &&
                x.Level == "Info" && x.DataJson != null, ct))
            throw new InvalidOperationException("Completed shared conversion has changed identity or lacks verified guest evidence.");
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, ServerName = row.Name, Utc = DateTime.UtcNow,
            Step = NativeSharedCutoverWaveJournal.ConversionVerifiedStep,
            Level = "Info",
            Message = "Shared ONTAP cloned disk(s), guest boot and destination identity independently verified.",
            DataJson = JsonSerializer.Serialize(
                new NativeSharedCutoverWaveJournal.ConversionVerifiedReceipt(
                    frozen.WaveId, batch.Token, queueId, attemptId,
                    frozen.VolumeUuid, snapshot.SnapshotUuid, member.QueueSha256,
                    DateTime.UtcNow))
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
