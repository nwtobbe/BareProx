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

// BareProx — server-owned VMware datastore inventory snapshot.

using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.OntapNative.Storage;
using BareProx.Services.Proxmox.Migration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration;

/// <summary>
/// Publishes the shared VMware inventory and destination observations used
/// by the migration UI, queue admission and read-only Play screening.
/// </summary>
public sealed class MigrationDatastoreInventoryService : BackgroundService
{
    private const string LegacySnapshotKey = "MigrationDatastoreInventorySnapshotV1";
    private const string InventoryPrefix = "MigrationDatastoreInventoryV2:";
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(2);
    private readonly IServiceScopeFactory _scopes;
    private readonly IQueryDbFactory _queryDbFactory;
    private readonly ILogger<MigrationDatastoreInventoryService> _logger;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _gate = new();
    private bool _scanning;
    private bool _queued;
    private DateTime? _lastAttemptUtc;
    private string? _lastError;
    private Dictionary<int, CloneSplitEntry> _cloneSplits = new();

    public MigrationDatastoreInventoryService(
        IServiceScopeFactory scopes,
        IQueryDbFactory queryDbFactory,
        ILogger<MigrationDatastoreInventoryService> logger)
    {
        _scopes = scopes;
        _queryDbFactory = queryDbFactory;
        _logger = logger;
    }

    private sealed record LegacySnapshot(
        int ClusterId, int HostId, string StorageIdentifier,
        DateTime LastSuccessUtc, VmxItemDto[] Items);

    private sealed record VmRow(string ItemJson, DateTime ChangedUtc);
    private sealed record ScanStamp(DateTime CompletedUtc, string[] UnreadablePaths);

    private sealed record CloneSplitEntry(int ControllerId, Guid VolumeUuid,
        NativeOntapSnapshotSplitWait.SplitProgress Progress, CloneSplitStatus Status, DateTime ObservedUtc);

    internal sealed record DestinationInventory(DateTime ObservedUtc, int[] OccupiedVmids,
        int? SelectedVolumeId, Guid? CloneVolumeUuid, int? CloneControllerId, bool? CloneSupported, bool? HaAvailable,
        ProxmoxVmidPolicy? VmidPolicy = null);

    private sealed record DestinationRefreshFailure(DateTime FailedUtc, string ErrorType, string Reason);

    // Keep diagnostic metadata separate from the last successful observation.
    // A failed refresh must not make stale inventory appear current.
    internal async Task<string> DescribeDestinationRefreshFailureAsync(
        int clusterId, int hostId, string? storage, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(storage)) return "";
        try
        {
            var key = ContextKey(clusterId, hostId, storage) + "target-error";
            await using var db = await _queryDbFactory.CreateAsync(ct);
            var value = await db.InventoryMetadata.AsNoTracking().Where(x => x.Key == key)
                .Select(x => x.Value).SingleOrDefaultAsync(ct);
            var failure = Decode<DestinationRefreshFailure>(value);
            return failure is null ? "" :
                $" Last refresh failed: {failure.Reason} ({failure.ErrorType}, {failure.FailedUtc:yyyy-MM-dd HH:mm} UTC).";
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            // Diagnostics must not replace the original waiting-for-refresh
            // response when the cache itself is temporarily unavailable.
            _logger.LogDebug(error, "Could not read the last destination inventory refresh failure.");
            return "";
        }
    }

    private static async Task SaveDestinationRefreshFailureAsync(
        BareProx.Data.QueryDbContext query, string key, DestinationRefreshFailure? failure, CancellationToken ct)
    {
        var row = await query.InventoryMetadata.SingleOrDefaultAsync(x => x.Key == key + "target-error", ct);
        if (failure is null)
        {
            if (row is not null) query.InventoryMetadata.Remove(row);
            return;
        }
        if (row is null)
        {
            row = new InventoryMetadata { Key = key + "target-error" };
            query.InventoryMetadata.Add(row);
        }
        row.Value = JsonSerializer.Serialize(failure);
    }

    internal sealed record SourceInventory(VmxItemDto? Vm, bool ListingComplete, bool Current);

    public sealed record CloneSplitStatus(int? PendingSplits, int? Percent = null, int? EstimatedMinutes = null);

    public sealed record DatastoreCloneSplitStatus(int SelectionId,
        string StorageIdentifier, CloneSplitStatus? Status);

    public sealed record InventoryView(
        VmxItemDto[] Items, DateTime? LastSuccessUtc,
        bool RefreshRunning, bool RefreshPending,
        DateTime? LastAttemptUtc, string? Error, string? Revision = null, CloneSplitStatus? CloneSplit = null,
        IReadOnlyList<DatastoreCloneSplitStatus>? DatastoreSplits = null);

    /// <summary>
    /// A refresh requested by any browser joins the one application-wide
    /// scanner; it never opens an SSH/vCenter scan in an HTTP request.
    /// Repeated requests while a scan is queued or running are coalesced.
    /// </summary>
    public string RequestRefresh()
    {
        lock (_gate)
        {
            if (_scanning) return "running";
            if (_queued) return "queued";
            _queued = true;
            _wake.Release();
            return "queued";
        }
    }

    public async Task<InventoryView> ReadAsync(MigrationSelection? selection, CancellationToken ct)
    {
        bool scanning;
        bool queued;
        DateTime? attempt;
        string? error;
        CloneSplitEntry? split;
        lock (_gate)
        {
            scanning = _scanning;
            queued = _queued;
            attempt = _lastAttemptUtc;
            error = _lastError;
            split = selection?.SelectedNetappVolumeId is int volumeId
                ? _cloneSplits.GetValueOrDefault(volumeId)
                : null;
        }

        if (selection is null || selection.ClusterId <= 0 ||
            selection.ProxmoxHostId <= 0 || string.IsNullOrWhiteSpace(selection.StorageIdentifier))
            return new([], null, scanning, queued, attempt, "Migration datastore is not configured.");

        CloneSplitStatus? cloneSplit = null;
        if (split is not null)
            cloneSplit = IsCurrent(split.ObservedUtc) ? split.Status : new CloneSplitStatus(null);
        var key = ContextKey(selection.ClusterId, selection.ProxmoxHostId, selection.StorageIdentifier);
        var rowPrefix = key + "vm:";
        await using var db = await _queryDbFactory.CreateAsync(ct);
        var values = await db.InventoryMetadata.AsNoTracking()
            .Where(x => x.Key.StartsWith(rowPrefix) || x.Key == key + "scan")
            .ToDictionaryAsync(x => x.Key, x => x.Value, ct);
        var stamp = Decode<ScanStamp>(values.GetValueOrDefault(key + "scan"));
        var rows = values.Where(x => x.Key.StartsWith(rowPrefix, StringComparison.Ordinal))
            .Select(x => Decode<VmRow>(x.Value)).OfType<VmRow>().ToArray();
        if (stamp is null && rows.Length == 0)
        {
            var legacy = await db.InventoryMetadata.AsNoTracking().Where(x => x.Key == LegacySnapshotKey)
                .Select(x => x.Value).SingleOrDefaultAsync(ct);
            var previous = Decode<LegacySnapshot>(legacy);
            if (previous is not null && previous.ClusterId == selection.ClusterId &&
                previous.HostId == selection.ProxmoxHostId &&
                previous.StorageIdentifier == selection.StorageIdentifier)
                return new(previous.Items, previous.LastSuccessUtc, scanning, queued,
                    attempt, error, "legacy:" + previous.LastSuccessUtc.Ticks, cloneSplit);
        }

        var items = rows.Select(row => Decode<VmxItemDto>(row.ItemJson)).OfType<VmxItemDto>()
            .OrderBy(vm => vm.VmxPath, StringComparer.Ordinal).ToArray();
        // The UI can see new rows before the completion timestamp changes.
        var revision = $"{items.Length}:{rows.Select(row => row.ChangedUtc.Ticks).DefaultIfEmpty().Max()}";
        return new(items, stamp?.CompletedUtc, scanning, queued, attempt, error, revision, cloneSplit);
    }

    internal async Task<SourceInventory> ReadSourceAsync(
        int clusterId, int hostId, string storage, string vmxPath, CancellationToken ct)
    {
        var key = ContextKey(clusterId, hostId, storage);
        var vmKey = VmKey(key, vmxPath);
        await using var db = await _queryDbFactory.CreateAsync(ct);
        var values = await db.InventoryMetadata.AsNoTracking()
            .Where(x => x.Key == vmKey || x.Key == key + "scan")
            .ToDictionaryAsync(x => x.Key, x => x.Value, ct);
        var stamp = Decode<ScanStamp>(values.GetValueOrDefault(key + "scan"));
        var row = Decode<VmRow>(values.GetValueOrDefault(vmKey));
        var readFailed = stamp?.UnreadablePaths.Contains(vmxPath, StringComparer.Ordinal) == true;
        // A changed row from an in-progress scan can supersede an older unreadable entry.
        if (readFailed && (row is null || row.ChangedUtc <= stamp!.CompletedUtc))
            return new(null, false, false);
        var vm = Decode<VmxItemDto>(row?.ItemJson);
        return new(vm, IsCurrent(stamp?.CompletedUtc),
            vm is not null && (IsCurrent(stamp?.CompletedUtc) || IsCurrent(row?.ChangedUtc)));
    }

    internal async Task<DestinationInventory?> ReadDestinationAsync(
        int clusterId, int hostId, string storage, CancellationToken ct)
    {
        var key = ContextKey(clusterId, hostId, storage) + "target";
        await using var db = await _queryDbFactory.CreateAsync(ct);
        var value = await db.InventoryMetadata.AsNoTracking().Where(x => x.Key == key)
            .Select(x => x.Value).SingleOrDefaultAsync(ct);
        var target = Decode<DestinationInventory>(value);
        // A pre-upgrade cached entry has no policy evidence; refresh it
        // before suggesting or admitting a new target VMID.
        return IsCurrent(target?.ObservedUtc) && target?.VmidPolicy != null ? target : null;
    }

    internal async Task<VmxItemDto?> ReadForPlayAsync(MigrationQueueItem queued, CancellationToken ct)
    {
        if (queued.ClusterIdAtQueue is not > 0 || queued.ProxmoxHostIdAtQueue is not > 0 ||
            string.IsNullOrWhiteSpace(queued.StorageIdentifierAtQueue) || string.IsNullOrWhiteSpace(queued.VmxPath))
            return null; // Historical entries still use their existing live resolution.

        var clusterId = queued.ClusterIdAtQueue.Value;
        var hostId = queued.ProxmoxHostIdAtQueue.Value;
        var storage = queued.StorageIdentifierAtQueue;
        var source = await ReadSourceAsync(clusterId, hostId, storage, queued.VmxPath, ct);
        if (source.ListingComplete && source.Vm is null)
            throw new MigrationInventoryConflictException(
                "The queued VMware source is missing from the latest datastore inventory.");
        if (source.Current && source.Vm is { } vm)
        {
            if (NormalizeUuid(vm.UuidBios) != NormalizeUuid(queued.Uuid))
                throw new MigrationInventoryConflictException(
                    "The VMware BIOS UUID at the queued VMX path changed. Refresh Source Virtual Machines and requeue this VM.");
            if (vm.SnapshotCheckPassed && vm.HasVmwareSnapshots)
                throw new MigrationInventoryConflictException(
                    "The latest inventory shows VMware snapshots or delta disks. Consolidate them before starting the migration.");
        }

        var destination = await ReadDestinationAsync(clusterId, hostId, storage, ct);
        if (queued.VmId is int vmid && destination is not null)
        {
            if (destination.OccupiedVmids.Contains(vmid))
                throw new MigrationInventoryConflictException(
                    "The destination VMID is occupied in the latest Proxmox inventory.");
            if (destination.VmidPolicy?.PermitsExplicit(vmid) == false)
                throw new MigrationInventoryConflictException(
                    "The destination VMID violates the enforced Proxmox guest ID policy. Choose another VMID.");
        }
        return source.Current && source.Vm?.SnapshotCheckPassed == true ? source.Vm : null;
    }

    private static string NormalizeUuid(string? uuid) =>
        new string((uuid ?? "").Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

    private static bool IsCurrent(DateTime? observedUtc) =>
        observedUtc.HasValue && observedUtc.Value <= DateTime.UtcNow &&
        DateTime.UtcNow - observedUtc.Value < RefreshInterval * 3;

    private static T? Decode<T>(string? json) where T : class
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<T>(json); }
        catch (JsonException) { return null; }
    }

    private static string ContextKey(int clusterId, int hostId, string storage) =>
        $"{InventoryPrefix}{clusterId}:{hostId}:{Hash(storage)}:";

    private static string VmKey(string contextKey, string vmxPath) => contextKey + "vm:" + Hash(vmxPath);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Hosted scans must not prevent the web server from starting.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            lock (_gate)
            {
                _scanning = true;
                _queued = false;
                _lastAttemptUtc = DateTime.UtcNow;
                _lastError = null;
            }
            // Consume any signal submitted before this scan started; it is
            // satisfied by the currently executing refresh.
            _wake.Wait(0);
            try
            {
                await RefreshOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Server-side VMware datastore inventory refresh failed; previous VM rows retained.");
                lock (_gate)
                    _lastError = "Datastore refresh failed; previously scanned VMs are retained.";
            }
            finally
            {
                lock (_gate) _scanning = false;
            }

            // Wait for the regular cadence OR one explicitly requested scan.
            // The linked timeout avoids orphaned WaitAsync tasks consuming
            // future refresh requests.
            using var pause = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            pause.CancelAfter(RefreshInterval);
            try { await _wake.WaitAsync(pause.Token); }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
        }
    }

    private async Task RefreshOnceAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var migrationStore = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>();
        var configured = await migrationStore.Db.Set<MigrationSelection>().AsNoTracking()
            .OrderBy(x => x.Id).ToArrayAsync(ct);
        var targets = configured.Where(x => x.ClusterId > 0 && x.ProxmoxHostId > 0 &&
                !string.IsNullOrWhiteSpace(x.StorageIdentifier))
            .DistinctBy(x => (x.ClusterId, x.ProxmoxHostId, x.StorageIdentifier, x.SelectedNetappVolumeId))
            .ToArray();

        // Read storage progress alongside discovery, even when the migration queue is idle.
        var volumeIds = targets.Select(x => x.SelectedNetappVolumeId).OfType<int>()
            .Where(id => id > 0).Distinct().ToArray();
        await Task.WhenAll(RefreshCloneSplitsAsync(volumeIds, ct),
            RefreshDatastoresAsync(scope.ServiceProvider, targets, ct));
    }

    private async Task RefreshDatastoresAsync(IServiceProvider services,
        MigrationSelection[] targets, CancellationToken ct)
    {
        bool failed = false;
        foreach (var selection in targets)
        {
            var key = ContextKey(selection.ClusterId, selection.ProxmoxHostId, selection.StorageIdentifier!);
            // Separate scopes and SQLite contexts allow source and destination
            // discovery to progress without sharing a DbContext.
            var destination = RefreshDestinationAsync(selection, key, ct);
            try
            {
                await RefreshSourceAsync(services, selection, key, ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                failed = true;
                _logger.LogWarning(error, "VMware datastore inventory refresh failed for {Storage}.",
                    selection.StorageIdentifier);
            }
            finally { await destination; }
        }
        if (failed)
            lock (_gate) _lastError = "A datastore refresh failed; previously scanned VMs are retained.";
    }

    private async Task RefreshCloneSplitsAsync(int[] volumeIds, CancellationToken ct)
    {
        var refreshed = new Dictionary<int, CloneSplitEntry>();
        try
        {
            if (volumeIds.Length > 0)
            {
                using var scope = _scopes.CreateScope();
                var services = scope.ServiceProvider;
                var db = services.GetRequiredService<ApplicationDbContext>();
                var volumes = await db.SelectedNetappVolumes.AsNoTracking()
                    .Where(x => volumeIds.Contains(x.Id) && x.Disabled != true)
                    .Select(x => new { x.Id, x.NetappControllerId, x.Uuid }).ToArrayAsync(ct);
                var sessions = services.GetRequiredService<NativeOntapControllerSessionFactory>();
                foreach (var volume in volumes)
                {
                    if (volume.NetappControllerId <= 0 ||
                        !Guid.TryParse(volume.Uuid, out var uuid) || uuid == Guid.Empty)
                        continue;

                    var previous = _cloneSplits.GetValueOrDefault(volume.Id);
                    var progress = previous is not null && previous.ControllerId == volume.NetappControllerId &&
                        previous.VolumeUuid == uuid
                        ? previous.Progress : new NativeOntapSnapshotSplitWait.SplitProgress();
                    CloneSplitStatus status;
                    try
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        deadline.CancelAfter(TimeSpan.FromSeconds(5));
                        using var ontap = await sessions.OpenAsync(volume.NetappControllerId, deadline.Token);
                        var splits = await NativeOntapSnapshotSplitWait.ReadStatusAsync(ontap, uuid, deadline.Token);
                        var sample = progress.Observe(splits.PendingSplits);
                        int? minutes = sample.Eta is { } eta ? Math.Max(1, (int)Math.Ceiling(eta.TotalMinutes)) : null;
                        status = new(splits.PendingSplits, sample.Percent, minutes);
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested)
                    {
                        status = new(null);
                        _logger.LogDebug("ONTAP clone split status unavailable for volume {VolumeId} ({ErrorType}).",
                            volume.Id, error.GetType().Name);
                    }
                    refreshed.Add(volume.Id, new(volume.NetappControllerId, uuid, progress, status, DateTime.UtcNow));
                }
            }
            lock (_gate) _cloneSplits = refreshed;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug("Datastore clone split refresh unavailable ({ErrorType}).", error.GetType().Name);
        }
    }

    private async Task RefreshSourceAsync(IServiceProvider services, MigrationSelection selection,
        string key, CancellationToken ct)
    {
        var scanner = services.GetRequiredService<IProxmoxFileScanner>();
        var vcenter = services.GetRequiredService<VCenterVmStatusService>();
        var prefix = key + "vm:";
        await using var db = await _queryDbFactory.CreateAsync(ct);
        var entries = await db.InventoryMetadata.Where(x => x.Key.StartsWith(prefix))
            .ToDictionaryAsync(x => x.Key, ct);
        async Task PublishAsync(VmxItemDto vm, CancellationToken token)
        {
            var vmKey = VmKey(key, vm.VmxPath);
            entries.TryGetValue(vmKey, out var row);
            var json = JsonSerializer.Serialize(vm);
            if (Decode<VmRow>(row?.Value)?.ItemJson == json) return;
            if (row is null)
            {
                row = new InventoryMetadata { Key = vmKey };
                entries.Add(vmKey, row);
                db.InventoryMetadata.Add(row);
            }
            row.Value = JsonSerializer.Serialize(new VmRow(json, DateTime.UtcNow));
            await db.SaveChangesAsync(token);
        }

        var scan = await scanner.ScanInventoryAsync(selection.ClusterId, selection.ProxmoxHostId,
            selection.StorageIdentifier!, async (vm, token) =>
            {
                var existing = Decode<VmRow>(entries.GetValueOrDefault(VmKey(key, vm.VmxPath))?.Value);
                var previous = Decode<VmxItemDto>(existing?.ItemJson);
                if (previous is not null && string.Equals(previous.UuidBios, vm.UuidBios, StringComparison.OrdinalIgnoreCase))
                {
                    vm.PowerStatus = previous.PowerStatus;
                    vm.VmwareToolsStatus = previous.VmwareToolsStatus;
                }
                await PublishAsync(vm, token);
            }, ct);

        // Reconcile only after a checked mount listing completed. Track
        // unreadable VMs separately so they never look like removed sources.
        var seen = scan.Items.Select(vm => VmKey(key, vm.VmxPath)).ToHashSet(StringComparer.Ordinal);
        db.InventoryMetadata.RemoveRange(entries.Values.Where(row => !seen.Contains(row.Key)));
        var unreadable = scan.Paths.Except(scan.Items.Select(vm => vm.VmxPath), StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        var stampKey = key + "scan";
        var stamp = await db.InventoryMetadata.SingleOrDefaultAsync(x => x.Key == stampKey, ct);
        if (stamp is null)
        {
            stamp = new InventoryMetadata { Key = stampKey };
            db.InventoryMetadata.Add(stamp);
        }
        stamp.Value = JsonSerializer.Serialize(new ScanStamp(DateTime.UtcNow, unreadable));
        var legacy = await db.InventoryMetadata.SingleOrDefaultAsync(x => x.Key == LegacySnapshotKey, ct);
        if (legacy is not null) db.InventoryMetadata.Remove(legacy);
        await db.SaveChangesAsync(ct);

        // The source inventory is already usable while vCenter status is read.
        await vcenter.EnrichAsync(scan.Items, ct);
        foreach (var vm in scan.Items)
            await PublishAsync(vm, ct);
        _logger.LogInformation("VMware datastore inventory refreshed: {VmCount} VM(s), cluster {ClusterId}, storage {Storage}.",
            scan.Items.Count, selection.ClusterId, selection.StorageIdentifier);
    }

    private async Task RefreshDestinationAsync(MigrationSelection selection, string key, CancellationToken ct)
    {
        var reason = "Destination node could not be resolved";
        DestinationRefreshFailure? failure = null;
        DestinationRefreshFailure Failed(Exception error, string stage) =>
            new(DateTime.UtcNow, error.GetType().Name, stage);
        try
        {
            using var scope = _scopes.CreateScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<ApplicationDbContext>();
            var host = await db.ProxmoxHosts.AsNoTracking().SingleAsync(x =>
                x.Id == selection.ProxmoxHostId && x.ClusterId == selection.ClusterId, ct);
            var node = string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname;
            if (string.IsNullOrWhiteSpace(node))
                throw new InvalidOperationException("Destination node is missing.");
            var proxmox = services.GetRequiredService<IProxmoxMigration>();
            reason = "Proxmox occupied VMIDs could not be verified";
            var occupied = await proxmox.ReadOccupiedMigrationVmidsAsync(node, selection.ClusterId,
                selection.StorageIdentifier!, ct);
            reason = "Proxmox VMID policy could not be verified";
            var vmidPolicy = await proxmox.ReadVmidPolicyAsync(node, selection.ClusterId, ct);
            var observedUtc = DateTime.UtcNow;
            bool? ha = null;
            bool? clone = null;
            Guid? cloneVolumeUuid = null;
            int? cloneControllerId = null;
            try { ha = await proxmox.HasHaAsync(node, selection.ClusterId, ct); }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                failure = Failed(error, "Proxmox HA capability could not be verified");
                _logger.LogDebug(error, "Migration HA capability is unavailable for {Node}.", node);
            }
            if (selection.SelectedNetappVolumeId is > 0)
            {
                try
                {
                    var volume = await db.SelectedNetappVolumes.AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == selection.SelectedNetappVolumeId.Value, ct);
                    if (volume is not null && volume.Disabled != true &&
                        Guid.TryParse(volume.Uuid, out var uuid) && uuid != Guid.Empty)
                    {
                        cloneVolumeUuid = uuid;
                        cloneControllerId = volume.NetappControllerId;
                        clone = await services.GetRequiredService<MigrationCapabilityInventory>()
                            .GetOntapCloneSupportAsync(volume.NetappControllerId, uuid, ct);
                    }
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    failure = Failed(error, "ONTAP clone capability could not be verified");
                    _logger.LogDebug(error, "Migration ONTAP capability is unavailable for {Storage}.",
                        selection.StorageIdentifier);
                }
            }
            reason = "Destination inventory cache could not be saved";
            await using var query = await _queryDbFactory.CreateAsync(ct);
            var entryKey = key + "target";
            var row = await query.InventoryMetadata.SingleOrDefaultAsync(x => x.Key == entryKey, ct);
            if (row is null)
            {
                row = new InventoryMetadata { Key = entryKey };
                query.InventoryMetadata.Add(row);
            }
            row.Value = JsonSerializer.Serialize(new DestinationInventory(
                observedUtc, occupied, selection.SelectedNetappVolumeId, cloneVolumeUuid, cloneControllerId, clone, ha, vmidPolicy));
            await SaveDestinationRefreshFailureAsync(query, key, failure, ct);
            await query.SaveChangesAsync(ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(error, "Migration destination inventory refresh failed for {Storage}.",
                selection.StorageIdentifier);
            try
            {
                await using var query = await _queryDbFactory.CreateAsync(ct);
                await SaveDestinationRefreshFailureAsync(query, key, Failed(error, reason), ct);
                await query.SaveChangesAsync(ct);
            }
            catch (Exception cacheError) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(cacheError, "Could not store destination refresh failure for {Storage}.",
                    selection.StorageIdentifier);
            }
        }
    }
}

// Fixed, operator-readable conflicts from the cached read-only Play check.
internal sealed class MigrationInventoryConflictException(string message) : InvalidOperationException(message)
{
}
