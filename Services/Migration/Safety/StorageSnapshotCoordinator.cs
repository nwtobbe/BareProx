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

// file: Services/Migration/StorageSnapshotCoordinator.cs
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration
{
    /// <summary>
    /// Resolves the active migration context and triggers one NetApp snapshot
    /// per distinct storage name (on the correct NetApp controller).
    /// Throws on any failure to abort the run safely.
    /// </summary>
    public sealed class StorageSnapshotCoordinator : IStorageSnapshotCoordinator
    {
        private readonly ApplicationDbContext _db;
        private readonly MigrationStoreDbContext _migrationStore;
        private readonly INetappSnapshotService _snapshots;
        private readonly ILogger<StorageSnapshotCoordinator> _log;
        private readonly NativeOntapControllerSessionFactory _ontap;
        private readonly MigrationSourceManifestService _manifests;

        public StorageSnapshotCoordinator(
            ApplicationDbContext db,
            MigrationStoreDbContext migrationStore,
            INetappSnapshotService snapshots,
            NativeOntapControllerSessionFactory ontap,
            MigrationSourceManifestService manifests,
            ILogger<StorageSnapshotCoordinator> log)
        {
            _db = db;
            _migrationStore = migrationStore;
            _snapshots = snapshots;
            _ontap = ontap;
            _manifests = manifests;
            _log = log;
        }

        // Pre-snapshot wait only: when ONTAP has pending snapshot-backed
        // file clone splits, keep this original queue worker alive with
        // "Waiting on ONTAP". Do not touch backup scheduling or replay a
        // POST unless ONTAP definitively rejected that exact POST.
        private async Task<SnapshotResult> CreateMigrationSnapshotWithWaitAsync(
            int controllerId, string storageName, string snapmirrorLabel,
            bool snapLocking, int? lockRetentionCount, string? lockRetentionUnit,
            string? volumeUuid, string? svmName, CancellationToken ct, int? migrationVmId,
            Func<CancellationToken, Task>? snapshotBoundary = null)
        {
            // Prefer immutable UUID. Preserve older name+SVM migration
            // configurations by resolving a UNIQUE exact volume on the
            // configured ONTAP controller before inspecting split status.
            // Ambiguous resolution fails closed, never probes another SVM.
            using var ontap = await _ontap.OpenAsync(controllerId, ct);
            Guid volume;
            if (!Guid.TryParse(volumeUuid, out volume) || volume == Guid.Empty)
            {
                var route = "storage/volumes?name=" + Uri.EscapeDataString(storageName) +
                    (string.IsNullOrWhiteSpace(svmName) ? "" :
                        "&svm.name=" + Uri.EscapeDataString(svmName)) +
                    "&fields=name,uuid,svm.name&max_records=2";
                using var reply = await ontap.GetAsync(route, ct);
                reply.EnsureSuccessStatusCode();
                using var doc = System.Text.Json.JsonDocument.Parse(
                    await reply.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("records", out var records) ||
                    records.ValueKind != System.Text.Json.JsonValueKind.Array ||
                    records.GetArrayLength() != 1 ||
                    !records[0].TryGetProperty("name", out var name) ||
                    name.GetString() != storageName ||
                    !records[0].TryGetProperty("uuid", out var id) ||
                    !Guid.TryParse(id.GetString(), out volume) ||
                    volume == Guid.Empty ||
                    (!string.IsNullOrWhiteSpace(svmName) &&
                     (!records[0].TryGetProperty("svm", out var svm) ||
                      !svm.TryGetProperty("name", out var svmNameValue) ||
                      svmNameValue.GetString() != svmName)))
                    throw new InvalidDataException(
                        "Migration ONTAP volume name/SVM is not uniquely resolvable to an exact UUID.");
            }
            var db = _migrationStore.Db;
            var candidates = await db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.VmId == migrationVmId &&
                    (x.Status == "Processing" ||
                     (x.Status != null && x.Status.StartsWith("Automation"))))
                .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
                .Take(2).ToArrayAsync(ct);
            if (candidates.Length > 1)
                throw new InvalidOperationException("Safety snapshot cannot be assigned to more than one active queue VMID.");
            var queue = candidates.SingleOrDefault();
            if (migrationVmId is > 0 && queue is null)
                throw new InvalidOperationException("Safety snapshot requires its active original queue record for recovery inventory.");
            async Task PriorWaveAsync(CancellationToken token)
            {
                await NativePriorWaveSnapshotGate.WaitAsync(_migrationStore, ontap, volume,
                    async (pending, progress, inner) =>
                    {
                        if (queue is null)
                        {
                            _log.LogInformation("Waiting on ONTAP: {Count} previous wave snapshots awaiting verified deletion. {Progress}", pending, progress);
                            return;
                        }
                        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                        {
                            ItemId = queue.Id, ServerName = queue.Name, Utc = DateTime.UtcNow,
                            Step = "NativeOntapPriorWaveWaiting", Level = "Info",
                            Message = "Waiting on ONTAP: " + pending +
                                " previous wave snapshot(s) awaiting verified deletion. " + progress
                        });
                        await db.SaveChangesAsync(inner);
                    }, token);
            }
            return await new NativeMigrationSnapshotService().CreateAsync(ontap, volume,
                async token =>
                {
                    // Revalidate/flush after the complete common ONTAP boundary.
                    if (snapshotBoundary is not null) await snapshotBoundary(token);
                    var result = await _snapshots.CreateSnapshotAsync(
                        controllerId, storageName, snapmirrorLabel, snapLocking,
                        lockRetentionCount, lockRetentionUnit, volume.ToString("D"),
                        svmName, token, migrationVmId);
                    if (result is { Success: true } && queue is not null)
                    {
                        // Persist the original snapshot-backed VM inventory before
                        // returning to Guest Prep/import. Read-only inventory issues
                        // persist an explicit incomplete record/warning. Snapshot proof,
                        // cancellation or DB failures still stop; never replay the POST.
                        await _manifests.RecordAsync(queue, controllerId, volume,
                            result.SnapshotName, ontap, token);
                        _log.LogDebug("Migration queue {QueueId}, VMID {Vmid}: safety snapshot {SnapshotName} recorded on volume {VolumeUuid}.",
                            queue.Id, queue.VmId, result.SnapshotName, volume);
                    }
                    return result;
                }, async (status, token) =>
                {
                    var reason = status.Reason switch
                    {
                        NativeMigrationSnapshotService.WaitReason.SisCloneOwners =>
                            status.Count + " snapshot(s) owned by SIS Clone; waiting for dependency release.",
                        NativeMigrationSnapshotService.WaitReason.FileSplits =>
                            status.Count + " pending file clone splits. " + NativeOntapSnapshotSplitWait.EtaLabel(status.Eta),
                        _ => "Snapshot creation definitively rejected because of snapshot-backed clones."
                    };
                    if (queue is null) { _log.LogWarning("Waiting on ONTAP: {Volume}: {Reason}", storageName, reason); return; }
                    db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                    {
                        ItemId = queue.Id, ServerName = queue.Name, Utc = DateTime.UtcNow,
                        Step = "NativeOntapSnapshotWaiting", Level = "Info",
                        Message = "Waiting on ONTAP: " + reason + " Rechecking in 60 seconds."
                    });
                    await db.SaveChangesAsync(token);
                }, ct, priorWave: PriorWaveAsync);
        }

        public Task EnsureSnapshotsByVolumeIdsAsync(IReadOnlyCollection<int> selectedNetappVolumeIds, CancellationToken ct)
            => EnsureSnapshotsByVolumeIdsAsync(selectedNetappVolumeIds, ct, migrationVmId: null);

        // Automated migration only: associate the snapshot with this VMID.
        public Task EnsureSnapshotsByVolumeIdsAsync(IReadOnlyCollection<int> selectedNetappVolumeIds, CancellationToken ct, int? migrationVmId)
            => EnsureSnapshotsByVolumeIdsAsync(selectedNetappVolumeIds, ct, migrationVmId, null);

        public async Task EnsureSnapshotsByVolumeIdsAsync(IReadOnlyCollection<int> selectedNetappVolumeIds, CancellationToken ct, int? migrationVmId,
            Func<CancellationToken, Task>? snapshotBoundary)
        {
            if (selectedNetappVolumeIds == null || selectedNetappVolumeIds.Count == 0)
            {
                _log.LogInformation("SnapshotCoordinator: no SelectedNetappVolume ids provided; nothing to do.");
                return;
            }

            // Fetch the exact NetApp volumes to snapshot
            var vols = await _db.SelectedNetappVolumes
                .AsNoTracking()
                .Where(v => selectedNetappVolumeIds.Contains(v.Id))
                .Select(v => new
                {
                    v.Id,
                    v.NetappControllerId,
                    v.VolumeName,
                    v.Uuid,
                    v.Vserver,
                    v.Disabled
                })
                .ToListAsync(ct);

            if (vols.Count == 0)
            {
                _log.LogWarning("SnapshotCoordinator: none of the provided SelectedNetappVolume ids were found.");
                return;
            }

            const string snapmirrorLabel = "Migration";

            foreach (var v in vols)
            {
                ct.ThrowIfCancellationRequested();

                if (v.Disabled == true)
                    throw new InvalidOperationException(
                        $"SelectedNetappVolume (Id={v.Id}, {v.VolumeName}) is disabled; aborting.");

                _log.LogInformation("SnapshotCoordinator: creating snapshot for NetApp controller {ControllerId} volume '{Volume}' (SelVolId={Id}) with label '{Label}'",
                    v.NetappControllerId, v.VolumeName, v.Id, snapmirrorLabel);

                var result = await CreateMigrationSnapshotWithWaitAsync(
                    controllerId: v.NetappControllerId,
                    storageName: v.VolumeName,
                    snapmirrorLabel: snapmirrorLabel,
                    snapLocking: false,
                    lockRetentionCount: null,
                    lockRetentionUnit: null,
                    volumeUuid: v.Uuid,          // âœ… prefer UUID
                    svmName: v.Vserver,          // âœ… SVM hint if UUID missing
                    ct: ct,
                    migrationVmId: migrationVmId, snapshotBoundary: snapshotBoundary);

                if (result == null || !result.Success)
                {
                    var err = result?.ErrorMessage ?? "Unknown error";
                    _log.LogError("SnapshotCoordinator: snapshot failed for volume '{Volume}': {Error}", v.VolumeName, err);
                    throw new InvalidOperationException($"Snapshot failed for volume '{v.VolumeName}': {err}");
                }

                _log.LogInformation("SnapshotCoordinator: snapshot created for volume '{Volume}' -> {SnapshotName}",
                    v.VolumeName, result.SnapshotName);
            }

            _log.LogInformation("SnapshotCoordinator: ensured snapshots for {Count} NetApp volume(s).", vols.Count);
        }

        public Task EnsureSnapshotsAsync(IReadOnlyCollection<string> storages, CancellationToken ct)
            => EnsureSnapshotsAsync(storages, ct, migrationVmId: null);

        // Automated migration only: retain shared/batch snapshot names for other callers.
        public Task EnsureSnapshotsAsync(IReadOnlyCollection<string> storages, CancellationToken ct, int? migrationVmId)
            => EnsureSnapshotsAsync(storages, ct, migrationVmId, null);

        public async Task EnsureSnapshotsAsync(IReadOnlyCollection<string> storages, CancellationToken ct, int? migrationVmId,
            Func<CancellationToken, Task>? snapshotBoundary)
        {
            if (storages == null || storages.Count == 0)
            {
                _log.LogInformation("SnapshotCoordinator: no storages provided; nothing to do.");
                return;
            }

            // Require one active selection (for trace/log parity with existing behavior)
            var selection = await _migrationStore.Db.Set<BareProx.Models.MigrationSelection>().AsNoTracking().OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
            if (selection == null)
                throw new InvalidOperationException("No MigrationSelection found â€” cannot resolve migration context.");

            var distinctStorages = storages
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctStorages.Count == 0)
            {
                _log.LogInformation("SnapshotCoordinator: storages list collapsed to empty after filtering.");
                return;
            }

            // Load controllers and mappings once
            var controllers = await _db.NetappControllers
                .AsNoTracking()
                .ToListAsync(ct);

            var primaryControllerIds = controllers
                .Where(c => c.IsPrimary)
                .Select(c => c.Id)
                .ToHashSet();

            // Pull mappings (we filter in memory using CI matching to be safe across collations)
            var selectedMaps = await _db.SelectedNetappVolumes
                .AsNoTracking()
                .Where(v => v.Disabled != true)
                .ToListAsync(ct);

            // Resolve a chosen mapping per storage (prefer PRIMARY controller)
            var chosenMapByStorage =
                new Dictionary<string, (int controllerId, string volumeName, string? uuid, string? svm, bool disabled)>(
                    StringComparer.OrdinalIgnoreCase);

            foreach (var storage in distinctStorages)
            {
                var mapsForStorage = selectedMaps
                    .Where(m => string.Equals(m.VolumeName, storage, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (mapsForStorage.Count == 0)
                {
                    // Safer default: fail fast to avoid acting on the wrong array
                    throw new InvalidOperationException(
                        $"No SelectedNetappVolume mapping found for storage '{storage}'. Cannot determine NetApp controller.");
                }

                var preferred = mapsForStorage.FirstOrDefault(m => primaryControllerIds.Contains(m.NetappControllerId))
                                ?? mapsForStorage.First();

                chosenMapByStorage[storage] = (
                    controllerId: preferred.NetappControllerId,
                    volumeName: preferred.VolumeName,
                    uuid: string.IsNullOrWhiteSpace(preferred.Uuid) ? null : preferred.Uuid,
                    svm: string.IsNullOrWhiteSpace(preferred.Vserver) ? null : preferred.Vserver,
                    disabled: preferred.Disabled == true
                );
            }

            const string snapmirrorLabel = "Migration";

            foreach (var storage in distinctStorages)
            {
                ct.ThrowIfCancellationRequested();

                var chosen = chosenMapByStorage[storage];

                if (chosen.disabled)
                    throw new InvalidOperationException(
                        $"Storage '{storage}' is mapped but disabled; aborting.");

                if (string.IsNullOrWhiteSpace(chosen.uuid))
                {
                    _log.LogWarning("[No UUID] Falling back to name-based NetApp ops for storage '{Storage}' on controller {ControllerId}{SvmHint}",
                        storage,
                        chosen.controllerId,
                        string.IsNullOrWhiteSpace(chosen.svm) ? "" : $" (svm={chosen.svm})");
                }

                _log.LogInformation(
                    "SnapshotCoordinator: creating snapshot on controller {ControllerId} for storage '{Storage}' (selection ClusterId={ClusterId}) with label '{Label}'",
                    chosen.controllerId, storage, selection.ClusterId, snapmirrorLabel);

                var result = await CreateMigrationSnapshotWithWaitAsync(
                    controllerId: chosen.controllerId,
                    storageName: chosen.volumeName,        // actual NetApp volume name
                    snapmirrorLabel: snapmirrorLabel,
                    snapLocking: false,                    // pre-migration safety point; no lock
                    lockRetentionCount: null,
                    lockRetentionUnit: null,
                    volumeUuid: chosen.uuid,               // âœ… prefer UUID when available
                    svmName: chosen.svm,                   // âœ… SVM hint only used when UUID is missing
                    ct: ct,
                    migrationVmId: migrationVmId, snapshotBoundary: snapshotBoundary);

                if (result == null || !result.Success)
                {
                    var err = result?.ErrorMessage ?? "Unknown error";
                    _log.LogError(
                        "SnapshotCoordinator: snapshot failed for storage '{Storage}' on controller {ControllerId}: {Error}",
                        storage, chosen.controllerId, err);
                    throw new InvalidOperationException(
                        $"Snapshot failed for storage '{storage}' on controller {chosen.controllerId}: {err}");
                }

                _log.LogInformation(
                    "SnapshotCoordinator: snapshot created for storage '{Storage}' on controller {ControllerId} -> {SnapshotName}",
                    storage, chosen.controllerId, result.SnapshotName);
            }

            _log.LogInformation("SnapshotCoordinator: all datastore snapshots ensured for {Count} storage(s).", distinctStorages.Count);
        }

    }
}
