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
using System.Security.Cryptography;
using System.Text;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services;
using BareProx.Services.Netapp;
using BareProx.Services.Migration;
using BareProx.Services.Proxmox;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Controllers;

[Authorize]
public sealed class StorageMaintenanceController(ApplicationDbContext db, IQueryDbFactory queries,
    INetappAuthService auth, ProxmoxService proxmox,
    MigrationStoreDbContext migrations, ILogger<StorageMaintenanceController> logger) : Controller
{
    // Serialize storage removal with migration settings, queue admission and feature reset.
    private static readonly SemaphoreSlim Gate = MigrationQueueControlGate.Sync;
    public sealed record Entry(int Id, string Name, string Owner, string Detail, string State, bool Missing);
    public sealed record Page(List<Entry> Netapp, List<Entry> Proxmox);
    public sealed class Review
    {
        public SelectedNetappVolumes Volume { get; set; } = null!;
        public List<BackupRecord> Backups { get; set; } = new();
        public List<NetappSnapshot> Snapshots { get; set; } = new();
        public List<int> DeleteBackupIds { get; set; } = new();
        public List<int> DeleteSnapshotIds { get; set; } = new();
        public List<BackupSchedule> Schedules { get; set; } = new();
        public List<SelectedNetappVolumes> Targets { get; set; } = new();
        public bool Primary { get; set; }
        public List<BackupSchedule> StopReplication { get; set; } = new();
        internal List<Observation> Observations { get; set; } = new();
        public string? Error { get; set; }
        public int Preserved => Backups.Count - DeleteBackupIds.Count;
        public string ReviewToken => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new {
                Volume.Id, Volume.NetappControllerId, Volume.VolumeName, Volume.Uuid, Volume.Vserver,
                Delete = DeleteBackupIds.OrderBy(x => x),
                Keep = Backups.Select(x => x.Id).Except(DeleteBackupIds).OrderBy(x => x),
                Schedules = Schedules.OrderBy(x => x.Id),
                Replication = StopReplication.OrderBy(x => x.Id),
                Copies = Observations.OrderBy(x => x.JobId).ThenBy(x => x.Snapshot)
            }))));
    }

    internal sealed record Observation(int JobId, string Snapshot, int PrimaryController, string PrimaryVolume,
        bool OnPrimary, int? SecondaryController, string? SecondaryVolume, bool OnSecondary);

    private static StorageLocationInventory.Identity Identity(SelectedNetappVolumes row) =>
        new(row.NetappControllerId, row.VolumeName, row.Uuid, row.Vserver);

    private async Task<bool> Exists(StorageLocationInventory.Identity identity, CancellationToken ct)
    {
        var controller = await db.NetappControllers.AsNoTracking()
            .SingleAsync(x => x.Id == identity.ControllerId, ct);
        using var http = auth.CreateAuthenticatedClient(controller, out var baseUrl);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        return await StorageLocationInventory.ExistsAsync(http, baseUrl, identity, deadline.Token);
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var netapp = new List<Entry>();
        var controllers = await db.NetappControllers.AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        foreach (var row in await db.SelectedNetappVolumes.AsNoTracking().OrderBy(x => x.VolumeName).ToListAsync(ct))
        {
            string state; bool missing = false;
            try { missing = !await Exists(Identity(row), ct); state = missing ? "Missing" : "Present"; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) { state = "Unverified"; logger.LogWarning("Volume {Id} inventory unavailable ({Type}).", row.Id, error.GetType().Name); }
            netapp.Add(new(row.Id, row.VolumeName, controllers.GetValueOrDefault(row.NetappControllerId)?.Hostname ?? "Unknown controller",
                row.Vserver + " · " + row.Uuid + (row.Disabled == true ? " · disabled" : ""), state, missing));
        }
        var prox = new List<Entry>();
        foreach (var cluster in await db.ProxmoxClusters.Include(x => x.Hosts).AsNoTracking().ToListAsync(ct))
        {
            HashSet<string>? live = null;
            try { live = await proxmox.GetConfiguredStorageIdsAsync(cluster, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) { logger.LogWarning("Cluster {Id} inventory unavailable ({Type}).", cluster.Id, error.GetType().Name); }
            foreach (var row in await db.SelectedStorages.AsNoTracking().Where(x => x.ClusterId == cluster.Id).ToListAsync(ct))
            {
                var missing = live is not null && !live.Contains(row.StorageIdentifier);
                prox.Add(new(row.Id, row.StorageIdentifier, cluster.Name ?? ("Cluster " + cluster.Id),
                    "Saved Proxmox storage selection", live is null ? "Unverified" : missing ? "Missing" : "Present", missing));
            }
        }
        return View(new Page(netapp, prox));
    }

    private async Task RequireIdle(CancellationToken ct)
    {
        // No reconfiguration while backup, restore or migration work may consume
        // mappings. Remote cancellation or job age is never proof of idleness.
        string[] terminal = ["Completed", "Completed with warnings", "Success", "Warning", "Done", "Finished",
            "Failed", "Error", "Aborted", "Cancelled", "Canceled"];
        if (await db.Jobs.AnyAsync(x => x.Status == null || !terminal.Contains(x.Status), ct) ||
            await migrations.Db.Set<MigrationRunLease>().AnyAsync(ct) ||
            await migrations.Db.Set<MigrationNativeAttemptLease>().AnyAsync(ct) ||
            await migrations.Db.Set<MigrationNativeExecutionLease>().AnyAsync(ct) ||
            await migrations.Db.Set<MigrationNativeCutoverLease>().AnyAsync(ct))
            throw new InvalidOperationException("Storage maintenance is blocked while jobs or migration owners remain active.");
    }

    private async Task RequireNoMigrationReferences(int? volume, int? cluster, string? storage, CancellationToken ct)
    {
        if (await migrations.Db.Set<MigrationSelection>().AnyAsync(x =>
                volume.HasValue && x.SelectedNetappVolumeId == volume ||
                cluster.HasValue && x.ClusterId == cluster && x.StorageIdentifier == storage, ct))
            throw new InvalidOperationException("Deselect this storage in Migration Settings before removing it.");

        if (await migrations.Db.Set<MigrationQueueItem>().AnyAsync(x =>
                volume.HasValue && x.SelectedNetappVolumeIdAtQueue == volume ||
                cluster.HasValue && x.ClusterIdAtQueue == cluster && x.StorageIdentifierAtQueue == storage, ct))
            throw new InvalidOperationException("Remove the migration queue entries referencing this storage first, using their normal recovery checks.");
    }

    private async Task<HashSet<string>> Names(int controller, string volume, QueryDbContext query, CancellationToken ct)
    {
        var mappings = await db.SelectedNetappVolumes.AsNoTracking()
            .Where(x => x.NetappControllerId == controller && x.VolumeName == volume).OrderBy(x => x.Id).Take(2).ToListAsync(ct);
        StorageLocationInventory.Identity identity;
        if (mappings.Count == 1) identity = Identity(mappings[0]);
        else if (mappings.Count == 0)
            identity = await StorageLocationInventory.RetiredAsync(query, controller, volume, ct)
                ?? throw new InvalidOperationException("A backup copy has no exact saved volume identity. Configure or remap that location before removing records.");
        else throw new InvalidOperationException("A backup location has ambiguous saved volume mappings.");
        if (!await Exists(identity, ct)) return new(StringComparer.OrdinalIgnoreCase);
        return await ExactNames(identity, ct);
    }

    private async Task<HashSet<string>> ExactNames(StorageLocationInventory.Identity location, CancellationToken ct)
    {
        var controller = await db.NetappControllers.AsNoTracking().SingleAsync(x => x.Id == location.ControllerId, ct);
        using var http = auth.CreateAuthenticatedClient(controller, out var baseUrl);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        return await StorageLocationInventory.SnapshotNamesAsync(http, baseUrl, location, deadline.Token);
    }
    private static string RemapKey(int id) => "StorageSecondaryRemap:" + id;
    private async Task<StorageLocationInventory.Identity?> Remapped(QueryDbContext query, int id, CancellationToken ct)
    {
        var key = RemapKey(id);
        var json = await query.Set<InventoryMetadata>().AsNoTracking().Where(x => x.Key == key).Select(x => x.Value).SingleOrDefaultAsync(ct);
        return json is null ? null : JsonSerializer.Deserialize<StorageLocationInventory.Identity>(json);
    }

    private async Task<Review> Plan(int id, QueryDbContext query, CancellationToken ct)
    {
        var row = await db.SelectedNetappVolumes.AsNoTracking().SingleAsync(x => x.Id == id, ct);
        if (await Exists(Identity(row), ct))
            throw new InvalidOperationException("This exact volume still exists; stale removal is not available.");
        await RequireIdle(ct);
        await RequireNoMigrationReferences(row.Id, null, null, ct);
        var review = new Review { Volume = row };
        review.Schedules = await db.BackupSchedules.AsNoTracking().Where(x =>
            x.SelectedNetappVolumeId == id || x.ControllerId == row.NetappControllerId && x.StorageName == row.VolumeName).ToListAsync(ct);
        var relations = await db.SnapMirrorRelations.AsNoTracking().ToListAsync(ct);
        var affectedSources = relations.Where(x => x.DestinationControllerId == row.NetappControllerId &&
            x.DestinationVolume == row.VolumeName).ToArray();
        var replicationSourceControllers = affectedSources.Select(x => x.SourceControllerId).ToArray();
        var sourceSchedules = await db.BackupSchedules.AsNoTracking()
            .Where(x => replicationSourceControllers.Contains(x.ControllerId) && x.ReplicateToSecondary).ToListAsync(ct);
        review.StopReplication = sourceSchedules.Where(x => affectedSources.Any(r =>
            r.SourceControllerId == x.ControllerId && r.SourceVolume == x.StorageName)).ToList();
        var tracked = await query.NetappSnapshots.AsNoTracking().ToListAsync(ct);
        review.Snapshots = tracked.Where(x =>
            x.PrimaryControllerId == row.NetappControllerId && x.PrimaryVolume == row.VolumeName ||
            x.SecondaryControllerId == row.NetappControllerId && x.SecondaryVolume == row.VolumeName).ToList();
        var jobIds = review.Snapshots.Select(x => x.JobId).Distinct().ToArray();
        var sourceControllers = affectedSources.Select(x => x.SourceControllerId).ToArray();
        var candidates = await db.BackupRecords.AsNoTracking().Where(x =>
            x.SelectedNetappVolumeId == id ||
            x.ControllerId == row.NetappControllerId && x.StorageName == row.VolumeName ||
            jobIds.Contains(x.JobId) || sourceControllers.Contains(x.ControllerId)).ToListAsync(ct);
        review.Backups = candidates.Where(x => x.SelectedNetappVolumeId == id ||
            x.ControllerId == row.NetappControllerId && x.StorageName == row.VolumeName ||
            review.Snapshots.Any(s => s.JobId == x.JobId && s.SnapshotName == x.SnapshotName) ||
            affectedSources.Any(r => r.SourceControllerId == x.ControllerId && r.SourceVolume == x.StorageName)).ToList();
        review.Primary = review.Backups.Any(x => x.ControllerId == row.NetappControllerId && x.StorageName == row.VolumeName) ||
            review.Snapshots.Any(x => x.PrimaryControllerId == row.NetappControllerId && x.PrimaryVolume == row.VolumeName);
        // A same-controller/SVM move can retain the volume name. Historical
        // tracking stores names only, so the explicit UUID-bound remap receipt
        // distinguishes the new secondary from the old missing configuration.
        if (review.Primary && await db.SelectedNetappVolumes.AnyAsync(x =>
                x.Id != id && x.NetappControllerId == row.NetappControllerId && x.VolumeName == row.VolumeName, ct))
            throw new InvalidOperationException("Another volume uses this primary name on the same controller. Backup provenance requires manual review.");
        if (review.Backups.Any(x => x.ControllerId == row.NetappControllerId && x.StorageName == row.VolumeName &&
                !string.IsNullOrWhiteSpace(x.VolumeUuid) &&
                !string.Equals(x.VolumeUuid, row.Uuid, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Backup UUIDs differ from the stale volume. No records may be removed by name alone.");
        var remapped = await Remapped(query, id, ct);
        var cache = new Dictionary<(int, string), HashSet<string>>();
        if (remapped is not null && remapped.ControllerId == row.NetappControllerId &&
            remapped.VolumeName == row.VolumeName)
        {
            if (review.Primary) throw new InvalidOperationException("Same-name remapping conflicts with primary provenance.");
            cache[(row.NetappControllerId, row.VolumeName)] = await ExactNames(remapped, ct);
        }
        else cache[(row.NetappControllerId, row.VolumeName)] = new(StringComparer.OrdinalIgnoreCase);
        async Task<bool> Has(int controller, string volume, string snapshot)
        {
            var key = (controller, volume);
            if (!cache.TryGetValue(key, out var names)) cache[key] = names = await Names(controller, volume, query, ct);
            return names.Contains(snapshot);
        }
        foreach (var group in review.Backups.GroupBy(x => (x.JobId, x.SnapshotName)))
        {
            var receipts = tracked.Where(x => x.JobId == group.Key.JobId && x.SnapshotName == group.Key.SnapshotName).ToArray();
            if (receipts.Length > 1) throw new InvalidOperationException("Duplicate backup snapshot receipts require review.");
            var receipt = receipts.SingleOrDefault();
            if (group.Select(x => (x.ControllerId, x.StorageName)).Distinct().Count() != 1 ||
                receipt is not null && group.Any(x => x.ControllerId != receipt.PrimaryControllerId || x.StorageName != receipt.PrimaryVolume))
                throw new InvalidOperationException("Backup primary identities conflict; removal is blocked.");
            var sites = new HashSet<(int, string)>();
            foreach (var backup in group)
            {
                sites.Add((backup.ControllerId, backup.StorageName));
                var replica = relations.Where(x => x.SourceControllerId == backup.ControllerId && x.SourceVolume == backup.StorageName).ToArray();
                foreach (var relation in replica) sites.Add((relation.DestinationControllerId, relation.DestinationVolume));
                if (backup.ReplicateToSecondary && replica.Length == 0 &&
                    (receipt?.SecondaryControllerId is not > 0 || string.IsNullOrWhiteSpace(receipt.SecondaryVolume)))
                    throw new InvalidOperationException("A replicated backup has no known secondary location. Remap its copy before removal.");
            }
            if (receipt is not null)
            {
                sites.Add((receipt.PrimaryControllerId, receipt.PrimaryVolume));
                if (receipt.SecondaryControllerId is > 0 && !string.IsNullOrWhiteSpace(receipt.SecondaryVolume))
                    sites.Add((receipt.SecondaryControllerId.Value, receipt.SecondaryVolume));
            }
            bool surviving = false;
            // Check every known copy, even when one survives; unknowns block removal.
            foreach (var site in sites) surviving |= await Has(site.Item1, site.Item2, group.Key.SnapshotName);
            var first = group.First();
            var primaryKey = (first.ControllerId, first.StorageName);
            var onPrimary = await Has(primaryKey.Item1, primaryKey.Item2, group.Key.SnapshotName);
            var secondarySites = sites.Where(x => x != primaryKey).ToArray();
            var liveSecondary = new List<(int, string)>();
            foreach (var site in secondarySites)
                if (await Has(site.Item1, site.Item2, group.Key.SnapshotName)) liveSecondary.Add(site);
            if (liveSecondary.Count > 1)
                throw new InvalidOperationException("Multiple live secondary copies need separate review; no backup records were removed.");
            (int, string)? secondary = liveSecondary.Count == 1 ? liveSecondary[0] :
                receipt?.SecondaryControllerId is > 0 && !string.IsNullOrWhiteSpace(receipt.SecondaryVolume)
                    ? (receipt.SecondaryControllerId.Value, receipt.SecondaryVolume) :
                secondarySites.Length == 1 ? secondarySites[0] : null;
            if (secondarySites.Length > 1 && secondary is null)
                throw new InvalidOperationException("Multiple historical secondary locations are ambiguous.");
            review.Observations.Add(new(first.JobId, first.SnapshotName, first.ControllerId, first.StorageName,
                onPrimary, secondary?.Item1, secondary?.Item2, liveSecondary.Count == 1));
            if (!surviving)
            {
                review.DeleteBackupIds.AddRange(group.Select(x => x.Id));
                if (receipt is not null) review.DeleteSnapshotIds.Add(receipt.Id);
            }
        }
        // Tracking rows without a main backup record are historical evidence;
        // retain them, but clear only the missing side after the explicit action.
        review.Targets = await db.SelectedNetappVolumes.AsNoTracking()
            .Where(x => x.Id != id && x.Disabled != true).OrderBy(x => x.VolumeName).ToListAsync(ct);
        return review;
    }

    [HttpGet]
    public async Task<IActionResult> ReviewVolume(int id, CancellationToken ct)
    {
        try
        {
            await using var query = await queries.CreateAsync(ct);
            try { return View(await Plan(id, query, ct)); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                var volume = await db.SelectedNetappVolumes.AsNoTracking().SingleAsync(x => x.Id == id, ct);
                logger.LogWarning(error, "Removal plan {Id} blocked; secondary recovery remains reviewable.", id);
                return View(new Review {
                    Volume = volume,
                    Error = "Removal is blocked: the volume may still exist, a job may be active, or backup locations could not be verified. Secondary remapping remains available after independent target verification.",
                    Snapshots = await query.NetappSnapshots.AsNoTracking().Where(x =>
                        x.SecondaryControllerId == volume.NetappControllerId && x.SecondaryVolume == volume.VolumeName).ToListAsync(ct),
                    Targets = await db.SelectedNetappVolumes.AsNoTracking().Where(x => x.Id != id && x.Disabled != true).ToListAsync(ct)
                });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) { logger.LogWarning(error, "Storage review {Id} unavailable.", id); TempData["StorageError"] = error is InvalidOperationException ? error.Message : "Live storage verification failed. No configuration was changed."; return RedirectToAction(nameof(Index)); }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveVolume(int id, string confirmation, bool acknowledge, string reviewToken, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            await using var query = await queries.CreateAsync(ct);
            var plan = await Plan(id, query, ct);
            if (!string.Equals(reviewToken, plan.ReviewToken, StringComparison.Ordinal))
                throw new InvalidOperationException("The removal decisions changed. Open a fresh review before confirming.");
            if (!acknowledge || confirmation != plan.Volume.VolumeName)
                throw new InvalidOperationException("Confirm the reviewed effects and type the exact volume name.");
            // Main DB is authoritative. Write durable absence provenance first,
            // so a crash never loses the original UUID needed for future scans.
            var key = StorageLocationInventory.RetirementKey(plan.Volume.NetappControllerId, plan.Volume.VolumeName);
            var saved = await query.Set<InventoryMetadata>().SingleOrDefaultAsync(x => x.Key == key, ct);
            var json = JsonSerializer.Serialize(Identity(plan.Volume));
            if (saved is null) query.Add(new InventoryMetadata { Key = key, Value = json });
            else if (saved.Value != json) throw new InvalidOperationException("An earlier retirement has a different UUID. Manual provenance review is required.");
            foreach (var observation in plan.Observations)
            {
                if (!await query.NetappSnapshots.AnyAsync(x => x.JobId == observation.JobId && x.SnapshotName == observation.Snapshot, ct))
                {
                    var backup = plan.Backups.First(x => x.JobId == observation.JobId && x.SnapshotName == observation.Snapshot);
                    query.NetappSnapshots.Add(new NetappSnapshot {
                        JobId = observation.JobId, SnapshotName = observation.Snapshot,
                        PrimaryControllerId = observation.PrimaryController, PrimaryVolume = observation.PrimaryVolume,
                        SecondaryControllerId = observation.SecondaryController, SecondaryVolume = observation.SecondaryVolume,
                        // Preserve uncertainty until the main removal commits.
                        ExistsOnPrimary = true, ExistsOnSecondary = observation.SecondaryController.HasValue,
                        CreatedAt = backup.TimeStamp, SnapmirrorLabel = backup.Label ?? "", LastChecked = DateTime.MinValue
                    });
                }
            }
            await query.SaveChangesAsync(ct);

            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await RequireIdle(ct);
            await RequireNoMigrationReferences(id, null, null, ct);
            var original = await db.SelectedNetappVolumes.SingleAsync(x => x.Id == id, ct);
            if (Identity(original) != Identity(plan.Volume)) throw new InvalidOperationException("Volume configuration changed during review.");
            // Recheck immediately before changes; no deletion on a failed lookup.
            if (await Exists(Identity(original), ct)) throw new InvalidOperationException("The volume reappeared; removal stopped.");
            var results = await db.JobVmResults.Where(x => x.BackupRecordId.HasValue &&
                plan.DeleteBackupIds.Contains(x.BackupRecordId.Value)).Select(x => x.Id).ToListAsync(ct);
            await db.JobVmLogs.Where(x => results.Contains(x.JobVmResultId)).ExecuteDeleteAsync(ct);
            await db.JobVmResults.Where(x => results.Contains(x.Id)).ExecuteDeleteAsync(ct);
            await db.BackupRecords.Where(x => plan.DeleteBackupIds.Contains(x.Id)).ExecuteDeleteAsync(ct);
            await db.BackupRecords.Where(x => x.SelectedNetappVolumeId == id)
                .ExecuteUpdateAsync(x => x.SetProperty(b => b.SelectedNetappVolumeId, (int?)null), ct);
            var scheduleIds = plan.Schedules.Select(x => x.Id).ToArray();
            await db.BackupRecords.Where(x => x.ScheduleId.HasValue && scheduleIds.Contains(x.ScheduleId.Value))
                .ExecuteUpdateAsync(x => x.SetProperty(b => b.ScheduleId, (int?)null), ct);
            await db.BackupSchedules.Where(x => scheduleIds.Contains(x.Id)).ExecuteDeleteAsync(ct);
            // Missing secondary configuration must not remain a destination for
            // future scheduled backups. Historical sites live in snapshot
            // receipts / retirement provenance, not a fabricated live relation.
            var stopReplicationIds = plan.StopReplication.Select(x => x.Id).ToArray();
            await db.BackupSchedules.Where(x => stopReplicationIds.Contains(x.Id))
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.ReplicateToSecondary, false), ct);
            var relations = await db.SnapMirrorRelations.Where(x =>
                x.SourceControllerId == original.NetappControllerId && x.SourceVolume == original.VolumeName ||
                x.DestinationControllerId == original.NetappControllerId && x.DestinationVolume == original.VolumeName).ToListAsync(ct);
            db.SnapMirrorRelations.RemoveRange(relations);
            db.SelectedNetappVolumes.Remove(original);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            // Cross-database cleanup is deliberately idempotent and ordered after
            // the main commit. On interruption, backup history is never destroyed
            // based on an uncommitted removal or guessed secondary availability.
            await using var queryTx = await query.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await query.NetappSnapshots.Where(x => plan.DeleteSnapshotIds.Contains(x.Id)).ExecuteDeleteAsync(ct);
            await query.NetappSnapshots.Where(x => x.PrimaryControllerId == original.NetappControllerId && x.PrimaryVolume == original.VolumeName)
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.ExistsOnPrimary, false).SetProperty(s => s.IsReplicated, false), ct);
            var remapped = await Remapped(query, id, ct);
            if (remapped is null || remapped.ControllerId != original.NetappControllerId || remapped.VolumeName != original.VolumeName)
                await query.NetappSnapshots.Where(x => x.SecondaryControllerId == original.NetappControllerId && x.SecondaryVolume == original.VolumeName)
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.ExistsOnSecondary, false).SetProperty(s => s.IsReplicated, false), ct);
            foreach (var observation in plan.Observations.Where(x =>
                !plan.DeleteBackupIds.Contains(plan.Backups.First(b => b.JobId == x.JobId && b.SnapshotName == x.Snapshot).Id)))
            {
                await query.NetappSnapshots.Where(x => x.JobId == observation.JobId && x.SnapshotName == observation.Snapshot)
                    .ExecuteUpdateAsync(x => x.SetProperty(s => s.ExistsOnPrimary, observation.OnPrimary)
                        .SetProperty(s => s.SecondaryControllerId, observation.SecondaryController)
                        .SetProperty(s => s.SecondaryVolume, observation.SecondaryVolume)
                        .SetProperty(s => s.ExistsOnSecondary, observation.OnSecondary)
                        .SetProperty(s => s.IsReplicated, observation.OnPrimary && observation.OnSecondary)
                        .SetProperty(s => s.LastChecked, DateTime.UtcNow), ct);
            }
            await query.Set<InventoryNetappVolume>().Where(x => x.NetappControllerId == original.NetappControllerId && x.VolumeUuid == original.Uuid).ExecuteDeleteAsync(ct);
            await query.Set<InventoryVolumeReplication>().Where(x => x.PrimaryVolumeUuid == original.Uuid || x.SecondaryVolumeUuid == original.Uuid).ExecuteDeleteAsync(ct);
            await queryTx.CommitAsync(ct);
            TempData["StorageMessage"] = $"Removed {original.VolumeName}: {plan.DeleteBackupIds.Count} unrecoverable backup record(s) removed, {plan.Preserved} preserved, {scheduleIds.Length} schedule(s) removed. Job history and retirement identity retained.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) { logger.LogWarning(error, "Stale volume removal {Id} stopped.", id); TempData["StorageError"] = error is InvalidOperationException ? error.Message : "Storage cleanup stopped. Refresh and review current configuration; completed database changes are retained."; }
        finally { Gate.Release(); }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RemapSecondary(int id, int targetId, string confirmation, bool acknowledge, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            await RequireIdle(ct);
            var source = await db.SelectedNetappVolumes.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            var target = await db.SelectedNetappVolumes.AsNoTracking().SingleAsync(x => x.Id == targetId && x.Disabled != true, ct);
            if (id == targetId || !acknowledge || confirmation != source.VolumeName)
                throw new InvalidOperationException("Confirm the target is the same backup lineage and type the old volume name.");
            if (!await Exists(Identity(target), ct)) throw new InvalidOperationException("The new target volume is unavailable.");
            await RequireNoMigrationReferences(id, null, null, ct);
            await using var query = await queries.CreateAsync(ct);
            var rows = await query.NetappSnapshots.Where(x =>
                x.SecondaryControllerId == source.NetappControllerId && x.SecondaryVolume == source.VolumeName).ToListAsync(ct);
            if (rows.Count == 0) throw new InvalidOperationException("No secondary backup references are recorded for this location.");
            if (rows.Any(x => x.PrimaryControllerId == target.NetappControllerId && x.PrimaryVolume == target.VolumeName))
                throw new InvalidOperationException("A primary copy cannot be relabelled as its own secondary.");
            if (source.NetappControllerId == target.NetappControllerId && source.VolumeName == target.VolumeName &&
                (await db.BackupRecords.AnyAsync(x => x.ControllerId == source.NetappControllerId && x.StorageName == source.VolumeName, ct) ||
                 await query.NetappSnapshots.AnyAsync(x => x.PrimaryControllerId == source.NetappControllerId && x.PrimaryVolume == source.VolumeName, ct)))
                throw new InvalidOperationException("A same-name SVM move has conflicting primary provenance; it requires manual review.");
            var names = await ExactNames(Identity(target), ct);
            if (rows.Any(x => !names.Contains(x.SnapshotName, StringComparer.Ordinal)))
                throw new InvalidOperationException("The new target is missing recorded snapshots. No references were remapped.");
            // This updates historical restore routing, never creates a fabricated
            // SnapMirror relationship or changes the user's live ONTAP topology.
            await using var mainTx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await RequireIdle(ct);
            var currentSource = await db.SelectedNetappVolumes.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            var currentTarget = await db.SelectedNetappVolumes.AsNoTracking().SingleAsync(x => x.Id == targetId, ct);
            if (Identity(currentSource) != Identity(source) || Identity(currentTarget) != Identity(target) || currentTarget.Disabled == true)
                throw new InvalidOperationException("Source/target selection changed during verification.");
            var relations = await db.SnapMirrorRelations.Where(x =>
                x.DestinationControllerId == source.NetappControllerId && x.DestinationVolume == source.VolumeName).ToListAsync(ct);
            db.SnapMirrorRelations.RemoveRange(relations);
            await db.SaveChangesAsync(ct);
            await using var queryTx = await query.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var rowIds = rows.Select(x => x.Id).ToArray();
            var currentRows = await query.NetappSnapshots.AsNoTracking().Where(x => rowIds.Contains(x.Id)).ToListAsync(ct);
            if (currentRows.Count != rows.Count || currentRows.Any(x =>
                x.SecondaryControllerId != source.NetappControllerId || x.SecondaryVolume != source.VolumeName))
                throw new InvalidOperationException("Secondary references changed during verification. Review again.");
            foreach (var row in rows)
            {
                row.SecondaryControllerId = target.NetappControllerId;
                row.SecondaryVolume = target.VolumeName;
                row.ExistsOnSecondary = true;
                row.IsReplicated = row.ExistsOnPrimary;
                row.LastChecked = DateTime.UtcNow;
            }
            var remapKey = RemapKey(id);
            var remap = await query.Set<InventoryMetadata>().SingleOrDefaultAsync(x => x.Key == remapKey, ct);
            var remapJson = JsonSerializer.Serialize(Identity(target));
            if (remap is null) query.Add(new InventoryMetadata { Key = remapKey, Value = remapJson });
            else remap.Value = remapJson;
            await query.SaveChangesAsync(ct);
            await queryTx.CommitAsync(ct);
            await mainTx.CommitAsync(ct);
            TempData["StorageMessage"] = $"Remapped {rows.Count} secondary snapshot reference(s) to {target.Vserver}/{target.VolumeName}. Review the old stale entry again to remove it. Live SnapMirror relationships are discovered separately.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) { logger.LogWarning(error, "Secondary remap {Id} stopped.", id); TempData["StorageError"] = error is InvalidOperationException ? error.Message : "Secondary verification/remapping failed. Review the current references before retrying."; }
        finally { Gate.Release(); }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveProxmox(int id, string confirmation, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            await RequireIdle(ct);
            var row = await db.SelectedStorages.SingleAsync(x => x.Id == id, ct);
            if (confirmation != row.StorageIdentifier) throw new InvalidOperationException("Type the exact storage identifier.");
            var cluster = await db.ProxmoxClusters.Include(x => x.Hosts).SingleAsync(x => x.Id == row.ClusterId, ct);
            if ((await proxmox.GetConfiguredStorageIdsAsync(cluster, ct)).Contains(row.StorageIdentifier))
                throw new InvalidOperationException("Proxmox still has this storage configured.");
            await RequireNoMigrationReferences(null, row.ClusterId, row.StorageIdentifier, ct);
            if (await db.BackupSchedules.AnyAsync(x => x.ClusterId == row.ClusterId && x.StorageName == row.StorageIdentifier, ct))
                throw new InvalidOperationException("Remove or reconfigure schedules referencing this storage first.");
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await RequireIdle(ct);
            await RequireNoMigrationReferences(null, row.ClusterId, row.StorageIdentifier, ct);
            if ((await proxmox.GetConfiguredStorageIdsAsync(cluster, ct)).Contains(row.StorageIdentifier))
                throw new InvalidOperationException("Proxmox storage reappeared; removal stopped.");
            db.SelectedStorages.Remove(row);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            await using var query = await queries.CreateAsync(ct);
            await query.InventoryStorages.Where(x => x.ClusterId == row.ClusterId && x.StorageId == row.StorageIdentifier).ExecuteDeleteAsync(ct);
            TempData["StorageMessage"] = "Removed the stale Proxmox selection. Backup copy records are managed separately under NetApp volumes.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) { logger.LogWarning(error, "Proxmox stale selection {Id} removal stopped.", id); TempData["StorageError"] = error is InvalidOperationException ? error.Message : "Live Proxmox verification failed. No removal was authorized."; }
        finally { Gate.Release(); }
        return RedirectToAction(nameof(Index));
    }
}