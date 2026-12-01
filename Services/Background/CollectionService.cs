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
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.Concurrent;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services;
using BareProx.Services.Proxmox;
using BareProx.Services.Proxmox.Ops;
using BareProx.Services.Netapp;
using BareProx.Services.Migration.OntapNative.Contracts;
using BareProx.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Background
{
    public sealed class CollectionService : BackgroundService, ICollectionService
    {
        private readonly IDbFactory _dbf;
        private readonly IQueryDbFactory _qdbf;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<CollectionService> _logger;
        private readonly SystemAlertService _alerts;
        private readonly ProxmoxDatastoreUsageCache _datastoreUsageCache;
        private sealed record HostMetrics(double? CpuPercent, double? MemoryPercent,
            long? UptimeSeconds, string Detail, DateTime ObservedUtc);
        private readonly ConcurrentDictionary<(int ClusterId, int HostId), HostMetrics> _recentHostMetrics = new();
        private readonly ConcurrentDictionary<(int ClusterId, int HostId), string> _hostProbeErrors = new();
        // A bounded signal hands confirmed cluster membership to the metrics
        // worker, avoiding an empty startup pass and a full-minute delay.
        private readonly SemaphoreSlim _hostMetricsWake = new(0, 1);
        private readonly SemaphoreSlim _snapMirrorRefresh = new(1, 1);
        private int _initialMetricsRefreshRequested;
        // Remember only recently confirmed HA maintenance so an offline node can
        // show its last observed HA context without claiming the outage's cause.
        private readonly ConcurrentDictionary<(int ClusterId, int HostId), (string Label, DateTime ObservedUtc)>
            _recentHaMaintenance = new();
        private static readonly TimeSpan HaEvidenceLookback = TimeSpan.FromMinutes(30);

        public CollectionService(
            IDbFactory dbf,
            IQueryDbFactory qdbf,
            IServiceScopeFactory scopeFactory,
            ILogger<CollectionService> logger,
            SystemAlertService alerts,
            ProxmoxDatastoreUsageCache datastoreUsageCache)
        {
            _dbf = dbf;
            _qdbf = qdbf;
            _scopeFactory = scopeFactory;
            _logger = logger;
            _alerts = alerts;
            _datastoreUsageCache = datastoreUsageCache;
        }

        // Cadences
        // Check due tasks each minute so the five-minute snapshot scan does not
        // drift to a six-minute period on the old two-minute loop.
        private static readonly TimeSpan LoopSleep = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan ClusterStatusCadence = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan HostMetricsCadence = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan DatastoreUsageCadence = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan SnapMirrorRefreshCadence = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan SelectedVolumeRefreshCadence = TimeSpan.FromHours(1);

        private static readonly TimeSpan VmInventoryCadence = TimeSpan.FromMinutes(5);   // Proxmox VMs + storage + VM disks
        private static readonly TimeSpan InfraInventoryCadence = TimeSpan.FromHours(24);  // NetApp volumes + replication + mapping
        private static readonly TimeSpan SnapshotReconcileCadence = TimeSpan.FromMinutes(5); // Confirm ONTAP snapshot existence

        // =====================================================================
        // Background loop
        // =====================================================================

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var nextSelectedVolumeUpdate = DateTime.UtcNow;
            var nextSnapMirrorRefresh = DateTime.UtcNow;

            var nextVmInventory = DateTime.UtcNow;   // every 5 min
            var nextInfraInventory = DateTime.UtcNow; // every 24 hours
            var nextSnapshotReconcile = DateTime.UtcNow;

            try
            {
                // seed the snapshot tracker once on startup so Janitor doesn't wait too long
                await TrackNetappSnapshotsAsync(stoppingToken);
                nextSnapshotReconcile = DateTime.UtcNow.Add(SnapshotReconcileCadence);

                // mark ready in the query DB metadata (Janitor checks this)
                await using var qdb0 = await _qdbf.CreateAsync(stoppingToken);
                await UpsertMetadataAsync(qdb0, "SnapshotTrackerReady", "true", stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CollectionService: initial snapshot tracker seed failed (will retry on cadence).");
            }

            // Health probes run independently every 10 seconds. Slower inventory,
            // snapshot and SnapMirror jobs must not delay node/reboot detection.
            using var healthStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var healthMonitor = RunClusterStatusMonitorAsync(healthStop.Token);
            var metricsMonitor = RunHostMetricsMonitorAsync(healthStop.Token);
            var datastoreMonitor = RunDatastoreMonitorAsync(healthStop.Token);
            var tokenPolicyMonitor = RunTokenPolicyMonitorAsync(healthStop.Token);
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    try
                    {
                        // Run snapshot reconciliation independently of 24-hour infrastructure refresh.
                        // Failures never establish absence and do not block other inventory tasks.
                        if (DateTime.UtcNow >= nextSnapshotReconcile)
                        {
                            try
                            {
                                await TrackNetappSnapshotsAsync(stoppingToken);
                            }
                            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Five-minute ONTAP snapshot reconciliation failed; no absence inferred.");
                            }
                            finally
                            {
                                nextSnapshotReconcile = DateTime.UtcNow.Add(SnapshotReconcileCadence);
                            }
                        }

                        // Preserve the previous two-minute SnapMirror refresh cadence
                        // even though the scheduler now wakes every minute.
                        if (DateTime.UtcNow >= nextSnapMirrorRefresh)
                        {
                            await RefreshSnapMirrorStateAsync(stoppingToken);
                            nextSnapMirrorRefresh = DateTime.UtcNow.Add(SnapMirrorRefreshCadence);
                        }

                        // Update selected volumes hourly (legacy compatibility)
                        if (DateTime.UtcNow >= nextSelectedVolumeUpdate)
                        {
                            using var scope = _scopeFactory.CreateScope();
                            var volumes = scope.ServiceProvider.GetRequiredService<INetappVolumeService>();
                            await volumes.UpdateAllSelectedVolumesAsync(stoppingToken);
                            nextSelectedVolumeUpdate = DateTime.UtcNow.Add(SelectedVolumeRefreshCadence);
                        }

                        // VM-side inventory every 5 minutes
                        if (DateTime.UtcNow >= nextVmInventory)
                        {
                            await SyncInventoryVmSideAsync(stoppingToken);
                            nextVmInventory = DateTime.UtcNow.Add(VmInventoryCadence);
                        }

                        // Infra-side inventory every 24 hours
                        if (DateTime.UtcNow >= nextInfraInventory)
                        {
                            await SyncInventoryInfraSideAsync(stoppingToken);

                            // enforce retention after we’ve refreshed infra state
                            await EnforceSnapshotRetentionAsync(stoppingToken);

                            nextInfraInventory = DateTime.UtcNow.Add(InfraInventoryCadence);
                        }
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break; // graceful shutdown
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error in CollectionService loop.");
                    }

                    await Task.Delay(LoopSleep, stoppingToken);
                }
            }
            finally
            {
                healthStop.Cancel();
                await Task.WhenAll(healthMonitor, metricsMonitor, datastoreMonitor, tokenPolicyMonitor);
            }
        }

        // Check the policy independently of the ten-second health monitor.
        // Warn once per distinct policy conflict, without rotating credentials
        // or changing the cluster's authentication mode.
        private async Task RunTokenPolicyMonitorAsync(CancellationToken ct)
        {
            var previous = new Dictionary<int, string>();
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
            try
            {
                do
                {
                    try
                    {
                        using var scope = _scopeFactory.CreateScope();
                        var auth = scope.ServiceProvider.GetRequiredService<
                            BareProx.Services.Proxmox.Authentication.IProxmoxAuthenticator>();
                        await using var db = await _dbf.CreateAsync(ct);
                        var clusters = await db.ProxmoxClusters.AsNoTracking()
                            .Where(c => c.UseApiToken).OrderBy(c => c.Id)
                            .Select(c => new { c.Id, c.Name }).ToListAsync(ct);
                        foreach (var id in previous.Keys.Except(clusters.Select(c => c.Id)).ToArray())
                            previous.Remove(id);
                        foreach (var cluster in clusters)
                        {
                            var status = await auth.GetApiTokenPolicyAsync(cluster.Id, ct);
                            if (string.IsNullOrWhiteSpace(status.Warning))
                            {
                                if (previous.Remove(cluster.Id))
                                    _logger.LogInformation("Proxmox API token policy warning cleared for cluster {Cluster}.", cluster.Name);
                                continue;
                            }
                            if (!previous.TryGetValue(cluster.Id, out var old) || old != status.Warning)
                            {
                                previous[cluster.Id] = status.Warning;
                                _logger.LogWarning("Proxmox API token policy for cluster {Cluster}: {Warning}",
                                    cluster.Name, status.Warning);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception error)
                    {
                        _logger.LogWarning("Proxmox API token policy monitor could not complete ({ErrorType}).", error.GetType().Name);
                    }
                }
                while (await timer.WaitForNextTickAsync(ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        private async Task RunClusterStatusMonitorAsync(CancellationToken ct)
        {
            // PeriodicTimer coalesces ticks if a probe takes longer than ten
            // seconds. Never overlap a previous health check with a new one.
            using var timer = new PeriodicTimer(ClusterStatusCadence);
            try
            {
                do
                {
                    try
                    {
                        await CheckProxmoxClusterAndHostsStatusAsync(ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Proxmox cluster status check failed.");
                    }
                }
                while (await timer.WaitForNextTickAsync(ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }


        // Cluster membership and HA remain on the fast 10-second path.
        // Individual node metrics are fetched separately at a bounded rate.
        private void RequestHostMetricsRefresh()
        {
            // A single outstanding wake-up is sufficient, even if multiple
            // hosts rejoin at the same time.
            try { _hostMetricsWake.Release(); }
            catch (SemaphoreFullException) { }
        }

        private async Task RunHostMetricsMonitorAsync(CancellationToken ct)
        {
            try
            {
                // Wait for real cluster membership, rather than immediately
                // skipping every node on startup and sleeping for a minute.
                await _hostMetricsWake.WaitAsync(ct);
                while (!ct.IsCancellationRequested)
                {
                    try { await RefreshHostMetricsAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("Proxmox host metrics refresh failed ({ErrorType}).",
                            ex.GetType().Name);
                    }

                    // Normal 60-second cadence, or an earlier refresh when
                    // cluster membership confirms that a node came back online.
                    await _hostMetricsWake.WaitAsync(HostMetricsCadence, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        private async Task RunDatastoreMonitorAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(DatastoreUsageCadence);
            try
            {
                do
                {
                    try
                    {
                        using var scope = _scopeFactory.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<DatastoreHistoryService>()
                            .CollectAsync(ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("Proxmox datastore background sample failed ({ErrorType}).",
                            ex.GetType().Name);
                    }
                }
                while (await timer.WaitForNextTickAsync(ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        private void MarkHostProbeFailure(int clusterId, int hostId, string node, string reason)
        {
            var key = (clusterId, hostId);
            if (_hostProbeErrors.TryGetValue(key, out var previous) &&
                string.Equals(previous, reason, StringComparison.Ordinal))
                return;
            _hostProbeErrors[key] = reason;
            _logger.LogWarning("Proxmox node {Node} status probe: {Reason}", node, reason);
        }

        private async Task RefreshHostMetricsAsync(CancellationToken ct)
        {
            await using var main = await _dbf.CreateAsync(ct);
            var clusters = await main.ProxmoxClusters.Include(c => c.Hosts)
                .AsNoTracking().ToListAsync(ct);
            await using var query = await _qdbf.CreateAsync(ct);
            var onlineRows = await query.InventoryHostStatuses.AsNoTracking()
                .Select(h => new { h.ClusterId, h.HostId, h.IsOnline, h.LastStatus, h.LastCheckedUtc })
                .ToListAsync(ct);
            var known = onlineRows.ToDictionary(h => (h.ClusterId, h.HostId));
            using var scope = _scopeFactory.CreateScope();
            var ops = scope.ServiceProvider.GetRequiredService<IProxmoxOpsService>();
            var clusterSampled = new HashSet<(int ClusterId, int HostId)>();
            // Proxmox publishes all node CPU, memory and uptime values in a
            // single cluster-wide response. Prefer that to 50 node API calls.
            // Per-node status is retained as a bounded fallback if unavailable.
            foreach (var cluster in clusters)
            {
                var eligible = cluster.Hosts.Where(host =>
                {
                    var key = (cluster.Id, host.Id);
                    if (!known.TryGetValue(key, out var state)) return false;
                    var now = DateTime.UtcNow;
                    return state.IsOnline &&
                        state.LastStatus is ("online" or "maintenance" or "maintenance-requested") &&
                        state.LastCheckedUtc <= now &&
                        now - state.LastCheckedUtc <= TimeSpan.FromSeconds(45);
                }).ToArray();
                if (eligible.Length == 0) continue;

                // Prefer a normal-online peer; an online maintenance peer is
                // also valid. Try at most two, then bounded per-node fallback.
                var peers = eligible.OrderBy(host =>
                    known[(cluster.Id, host.Id)].LastStatus == "online" ? 0 : 1).Take(2);
                foreach (var peer in peers)
                {
                    try
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        deadline.CancelAfter(TimeSpan.FromSeconds(5));
                        var url = $"https://{peer.HostAddress}:8006/api2/json/cluster/resources?type=node";
                        using var response = await ops.SendWithRefreshAsync(
                            cluster, HttpMethod.Get, url, null, deadline.Token);
                        using var document = JsonDocument.Parse(
                            await response.Content.ReadAsStringAsync(deadline.Token));
                        if (!document.RootElement.TryGetProperty("data", out var resources) ||
                            resources.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var item in resources.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object ||
                                !item.TryGetProperty("type", out var type) ||
                                type.ValueKind != JsonValueKind.String ||
                                !string.Equals(type.GetString(), "node", StringComparison.OrdinalIgnoreCase) ||
                                !item.TryGetProperty("node", out var nodeValue) ||
                                nodeValue.ValueKind != JsonValueKind.String)
                                continue;
                            var nodeName = nodeValue.GetString();
                            if (string.IsNullOrWhiteSpace(nodeName)) continue;
                            if (item.TryGetProperty("status", out var statusValue) &&
                                statusValue.ValueKind == JsonValueKind.String &&
                                !string.Equals(statusValue.GetString(), "online", StringComparison.OrdinalIgnoreCase))
                                continue;
                            var host = eligible.FirstOrDefault(h =>
                                string.Equals(h.Hostname, nodeName, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(h.HostAddress, nodeName, StringComparison.OrdinalIgnoreCase));
                            if (host is null) continue;

                            double? cpu = item.TryGetProperty("cpu", out var cpuValue) &&
                                cpuValue.ValueKind == JsonValueKind.Number
                                    ? Math.Round(cpuValue.GetDouble() * 100.0, 1) : null;
                            double? memory = null;
                            if (item.TryGetProperty("mem", out var usedValue) &&
                                usedValue.ValueKind == JsonValueKind.Number &&
                                usedValue.TryGetInt64(out var usedBytes) &&
                                item.TryGetProperty("maxmem", out var maxValue) &&
                                maxValue.ValueKind == JsonValueKind.Number &&
                                maxValue.TryGetInt64(out var maxBytes) &&
                                maxBytes > 0 && usedBytes >= 0)
                                memory = Math.Round(usedBytes * 100.0 / maxBytes, 1);
                            long? uptime = item.TryGetProperty("uptime", out var uptimeValue) &&
                                uptimeValue.ValueKind == JsonValueKind.Number &&
                                uptimeValue.TryGetInt64(out var seconds) && seconds >= 0
                                    ? seconds : null;
                            if (cpu is null && memory is null && uptime is null) continue;

                            var key = (cluster.Id, host.Id);
                            _recentHostMetrics[key] = new HostMetrics(
                                cpu, memory, uptime, "Cluster node metrics sampled", DateTime.UtcNow);
                            _hostProbeErrors.TryRemove(key, out _);
                            clusterSampled.Add(key);
                        }
                        // A valid but partial response still allows targeted
                        // fallback for nodes whose metrics were omitted.
                        if (clusterSampled.Any(key => key.ClusterId == cluster.Id))
                            break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        // The bounded per-node fallback handles transient API
                        // gaps. Avoid transport exception stacks in system log.
                        _logger.LogDebug("Cluster node metrics unavailable for {Cluster}: {Error}",
                            cluster.Name, error.GetType().Name);
                    }
                }
            }

            using var limit = new SemaphoreSlim(6);
            await Task.WhenAll(clusters.SelectMany(cluster => cluster.Hosts.Select(async host =>
            {
                var key = (cluster.Id, host.Id);
                var node = string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname;
                if (clusterSampled.Contains(key))
                    return; // cluster-wide data has already refreshed this host
                // Let the 10-second cluster/HA collector confirm a host's
                // return. Never send per-node metrics probes to a node that
                // is offline, unknown, or whose membership evidence is stale.
                // Confirmed-online HA maintenance remains eligible.
                var now = DateTime.UtcNow;
                if (!known.TryGetValue(key, out var current) ||
                    !current.IsOnline ||
                    current.LastStatus is not ("online" or "maintenance" or "maintenance-requested") ||
                    current.LastCheckedUtc > now ||
                    now - current.LastCheckedUtc > TimeSpan.FromSeconds(45))
                {
                    if (current is not null && !current.IsOnline)
                    {
                        _recentHostMetrics.TryRemove(key, out _);
                        _hostProbeErrors.TryRemove(key, out _);
                    }
                    return;
                }

                await limit.WaitAsync(ct);
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(8));
                    var url = $"https://{host.HostAddress}:8006/api2/json/nodes/{Uri.EscapeDataString(node)}/status";
                    using var response = await ops.SendWithRefreshAsync(
                        cluster, HttpMethod.Get, url, null, deadline.Token);
                    using var document = JsonDocument.Parse(
                        await response.Content.ReadAsStringAsync(deadline.Token));
                    if (!document.RootElement.TryGetProperty("data", out var data) ||
                        data.ValueKind != JsonValueKind.Object)
                        throw new JsonException("Missing node status.");

                    double? cpu = data.TryGetProperty("cpu", out var cpuValue) &&
                        cpuValue.ValueKind == JsonValueKind.Number
                            ? Math.Round(cpuValue.GetDouble() * 100.0, 1) : null;
                    double? memory = null;
                    if (data.TryGetProperty("memory", out var mem) && mem.ValueKind == JsonValueKind.Object)
                    {
                        var total = mem.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number &&
                            t.TryGetInt64(out var totalBytes) ? totalBytes : 0L;
                        var used = mem.TryGetProperty("used", out var u) && u.ValueKind == JsonValueKind.Number &&
                            u.TryGetInt64(out var usedBytes) ? usedBytes : 0L;
                        if (total > 0 && used >= 0)
                            memory = Math.Round(used * 100.0 / total, 1);
                    }
                    long? uptime = data.TryGetProperty("uptime", out var up) &&
                        up.ValueKind == JsonValueKind.Number &&
                        up.TryGetInt64(out var seconds) && seconds >= 0 ? seconds : null;
                    _recentHostMetrics[key] = new HostMetrics(cpu, memory, uptime,
                        "Host metrics sampled", DateTime.UtcNow);
                    _hostProbeErrors.TryRemove(key, out _);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (OperationCanceledException)
                {
                    MarkHostProbeFailure(cluster.Id, host.Id, node, "timed out");
                }
                catch (Exception ex)
                {
                    var reason = ex is HttpRequestException ? "API unavailable" :
                        ex is JsonException ? "invalid API response" : ex.GetType().Name;
                    MarkHostProbeFailure(cluster.Id, host.Id, node, reason);
                }
                finally { limit.Release(); }
            })));
        }

        // =====================================================================
        // Public API (for controllers/services)
        // =====================================================================

        /// <inheritdoc />
        public Task RunProxmoxClusterStatusCheckAsync(CancellationToken ct = default)
            => CheckProxmoxClusterAndHostsStatusAsync(ct);

        public async Task RunInventoryInfraSideAsync(CancellationToken ct = default)
        {
            // 1) Refresh selected volume metadata first, so main DB has current UUID/name/controller info
            using (var scope = _scopeFactory.CreateScope())
            {
                var volumeService = scope.ServiceProvider.GetRequiredService<INetappVolumeService>();
                await volumeService.UpdateAllSelectedVolumesAsync(ct);
            }

            // 2) Refresh SnapMirror relations + policies into main DB
            await RefreshSnapMirrorStateAsync(ct);

            // 3) Manual refresh should be authoritative:
            // force a full volume scan so both primary and secondary endpoints exist in inventory
            await SyncInventoryInfraSideAsync(ct, forceFullVolumeScan: true);
        }

        // =====================================================================
        // SnapMirror policies sync (unchanged)
        // =====================================================================

        private async Task EnsureSnapMirrorPoliciesAsync(CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            await using var db = await _dbf.CreateAsync(ct);
            var netappSnapmirrorService = scope.ServiceProvider.GetRequiredService<INetappSnapmirrorService>();

            // Step 1: Find all PolicyUuids in use
            var refs = await db.SnapMirrorRelations
                .AsNoTracking()
                .Where(r => r.PolicyUuid != null && r.DestinationControllerId != 0)
                .Select(r => new { r.DestinationControllerId, r.PolicyUuid })
                .Distinct()
                .ToListAsync(ct);

            foreach (var pair in refs)
            {
                try
                {
                    var fetchedPolicy = await netappSnapmirrorService.SnapMirrorPolicyGet(
                        pair.DestinationControllerId,
                        pair.PolicyUuid!, ct);

                    if (fetchedPolicy == null)
                        continue;

                    var dbPolicy = await db.SnapMirrorPolicies
                        .Include(p => p.Retentions)
                        .FirstOrDefaultAsync(p => p.Uuid == pair.PolicyUuid, ct);

                    if (dbPolicy == null)
                    {
                        db.SnapMirrorPolicies.Add(fetchedPolicy);
                        await db.SaveChangesAsync(ct);
                        continue;
                    }

                    bool changed = false;
                    if (dbPolicy.Name != fetchedPolicy.Name) { dbPolicy.Name = fetchedPolicy.Name; changed = true; }
                    if (dbPolicy.Scope != fetchedPolicy.Scope) { dbPolicy.Scope = fetchedPolicy.Scope; changed = true; }
                    if (dbPolicy.Type != fetchedPolicy.Type) { dbPolicy.Type = fetchedPolicy.Type; changed = true; }
                    if (dbPolicy.NetworkCompressionEnabled != fetchedPolicy.NetworkCompressionEnabled)
                    {
                        dbPolicy.NetworkCompressionEnabled = fetchedPolicy.NetworkCompressionEnabled;
                        changed = true;
                    }
                    if (dbPolicy.Throttle != fetchedPolicy.Throttle)
                    {
                        dbPolicy.Throttle = fetchedPolicy.Throttle;
                        changed = true;
                    }

                    // Compare retentions without relying on tuple field names
                    if (!AreRetentionsEqual(dbPolicy.Retentions, fetchedPolicy.Retentions))
                    {
                        dbPolicy.Retentions.Clear();
                        foreach (var ret in fetchedPolicy.Retentions)
                            dbPolicy.Retentions.Add(ret);
                        changed = true;
                    }

                    if (changed)
                        await db.SaveChangesAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "SnapMirror policy synchronization failed (controller {ControllerId}, policy {PolicyUuid})",
                        pair.DestinationControllerId, pair.PolicyUuid);
                }
            }
        }

        // Order-insensitive, defensive comparison
        private static bool AreRetentionsEqual(
            IList<SnapMirrorPolicyRetention> a,
            IList<SnapMirrorPolicyRetention> b)
        {
            if (a is null || b is null) return a == b;
            if (a.Count != b.Count) return false;

            static string WarnAsString(object? warn) => warn switch
            {
                null => string.Empty,
                string s => s,
                bool bl => bl ? "true" : "false",
                int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => warn.ToString() ?? string.Empty
            };

            static IEnumerable<(string Label, int Count, bool Preserve, string Warn, string Period)> KeySel(
                IEnumerable<SnapMirrorPolicyRetention> x)
                => x.Select(r => (
                        Label: r.Label ?? string.Empty,
                        Count: r.Count,
                        Preserve: r.Preserve,
                        Warn: WarnAsString(r.Warn),
                        Period: r.Period ?? string.Empty
                    ))
                    .OrderBy(k => k.Label, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(k => k.Period, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(k => k.Count)
                    .ThenBy(k => k.Preserve)
                    .ThenBy(k => k.Warn, StringComparer.OrdinalIgnoreCase);

            return KeySel(a).SequenceEqual(KeySel(b));
        }

        // =====================================================================
        // Proxmox cluster + host status (updated 20251110)
        // =====================================================================

        // HA maintenance is a cluster-wide, read-only state, not proof of why
        // a host stopped responding. Prefer manager_status: older Proxmox
        // releases expose the requested state and LRM mode there rather than
        // as independent fields in status/current.
        private static async Task<IReadOnlyDictionary<string, string>?> ReadHaNodeMaintenanceAsync(
            ProxmoxCluster cluster, IReadOnlyDictionary<string, bool> nodeStates,
            IProxmoxOpsService ops, ILogger logger, CancellationToken ct)
        {
            if (cluster.Hosts is null) return null;

            static string StringField(JsonElement item, string property) =>
                item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty(property, out var value) &&
                value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? string.Empty : string.Empty;

            static bool TrueValue(JsonElement value) => value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.Number => value.TryGetInt32(out var number) && number == 1,
                JsonValueKind.String => value.GetString() is "1" or "true" or "True",
                _ => false
            };

            static Dictionary<string, string>? FromManagerStatus(JsonElement root)
            {
                if (!root.TryGetProperty("data", out var data) ||
                    data.ValueKind != JsonValueKind.Object ||
                    !data.TryGetProperty("manager_status", out var manager) ||
                    manager.ValueKind != JsonValueKind.Object)
                    return null;

                var maintenance = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var recognized = false;
                if (manager.TryGetProperty("node_status", out var states) &&
                    states.ValueKind == JsonValueKind.Object)
                {
                    recognized = true;
                    foreach (var node in states.EnumerateObject())
                        if (node.Value.ValueKind == JsonValueKind.String &&
                            node.Value.GetString()?.Equals("maintenance", StringComparison.OrdinalIgnoreCase) == true)
                            maintenance[node.Name] = "HA maintenance mode reported";
                }

                if (data.TryGetProperty("lrm_status", out var lrms) &&
                    lrms.ValueKind == JsonValueKind.Object)
                {
                    recognized = true;
                    foreach (var node in lrms.EnumerateObject())
                        if (node.Value.ValueKind == JsonValueKind.Object &&
                            (StringField(node.Value, "mode").Equals("maintenance", StringComparison.OrdinalIgnoreCase) ||
                             StringField(node.Value, "state").Equals("maintenance", StringComparison.OrdinalIgnoreCase)))
                            maintenance[node.Name] = "HA maintenance mode reported";
                }

                if (manager.TryGetProperty("node_request", out var requests) &&
                    requests.ValueKind == JsonValueKind.Object)
                {
                    recognized = true;
                    foreach (var node in requests.EnumerateObject())
                    {
                        if (node.Value.ValueKind != JsonValueKind.Object ||
                            !node.Value.TryGetProperty("maintenance", out var requested) ||
                            !TrueValue(requested))
                            continue;
                        if (!maintenance.ContainsKey(node.Name))
                            maintenance[node.Name] = "HA maintenance requested";
                    }
                }

                // A missing/unsupported HA schema must not clear confirmed
                // maintenance or trigger a false recovery notification.
                return recognized ? maintenance : null;
            }

            static Dictionary<string, string>? FromCurrentStatus(JsonElement root)
            {
                if (!root.TryGetProperty("data", out var data) ||
                    data.ValueKind != JsonValueKind.Array)
                    return null;

                var maintenance = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var id = StringField(item, "id");
                    if (!id.StartsWith("lrm:", StringComparison.OrdinalIgnoreCase)) continue;
                    var node = StringField(item, "node");
                    if (string.IsNullOrWhiteSpace(node)) node = id[4..];
                    node = node.Trim();
                    if (node.Length == 0) continue;

                    // Proxmox encodes LRM maintenance in a formatted status
                    // string, e.g. "l-prox3 (maintenance mode, watchdog...)",
                    // not the bare string "maintenance mode".
                    var status = StringField(item, "status");
                    var active = status.Contains("maintenance mode", StringComparison.OrdinalIgnoreCase) ||
                        status.Equals("maintenance", StringComparison.OrdinalIgnoreCase) ||
                        StringField(item, "lrm_mode").Equals("maintenance", StringComparison.OrdinalIgnoreCase);
                    var requested = item.TryGetProperty("maintenance-requested", out var request) &&
                        TrueValue(request);
                    if (active)
                        maintenance[node] = "HA maintenance mode reported";
                    else if (requested)
                        maintenance[node] = "HA maintenance requested";
                }

                return maintenance;
            }

            var onlineHosts = cluster.Hosts.Where(host =>
                nodeStates.TryGetValue(
                    string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname,
                    out var online) && online).Take(2);

            foreach (var host in onlineHosts)
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    var url = $"https://{host.HostAddress}:8006/api2/json/cluster/ha/status/manager_status";
                    using var response = await ops.SendWithRefreshAsync(cluster, HttpMethod.Get, url, null, deadline.Token);
                    using var document = JsonDocument.Parse(
                        await response.Content.ReadAsStringAsync(deadline.Token));
                    var result = FromManagerStatus(document.RootElement);
                    if (result is not null) return result;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    logger.LogDebug("Proxmox structured HA status unavailable for cluster {ClusterId}: {ErrorType}",
                        cluster.Id, error.GetType().Name);
                }

                // Fallback for older/unavailable manager-status responses. This
                // endpoint supplies an LRM status string with the node prefix.
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    var url = $"https://{host.HostAddress}:8006/api2/json/cluster/ha/status/current";
                    using var response = await ops.SendWithRefreshAsync(cluster, HttpMethod.Get, url, null, deadline.Token);
                    using var document = JsonDocument.Parse(
                        await response.Content.ReadAsStringAsync(deadline.Token));
                    var result = FromCurrentStatus(document.RootElement);
                    if (result is not null) return result;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    logger.LogDebug("Proxmox HA status unavailable for cluster {ClusterId}: {ErrorType}",
                        cluster.Id, error.GetType().Name);
                }
            }

            return null;
        }

        private async Task CheckProxmoxClusterAndHostsStatusAsync(CancellationToken ct)
        {
            // -------- Read clusters from MAIN DB (source of truth) --------
            await using var main = await _dbf.CreateAsync(ct);
            var clusters = await main.ProxmoxClusters
                                     .Include(c => c.Hosts)
                                     .AsNoTracking()
                                     .ToListAsync(ct);

            // -------- Write status to QUERY DB --------
            await using var qdb = await _qdbf.CreateAsync(ct);
            var now = DateTime.UtcNow;

            // Bounded in-process evidence: do not perpetuate a maintenance claim
            // when Proxmox stops reporting it, including after cluster recovery.
            foreach (var observed in _recentHaMaintenance)
                if (now < observed.Value.ObservedUtc ||
                    now - observed.Value.ObservedUtc > HaEvidenceLookback)
                    _recentHaMaintenance.TryRemove(observed.Key, out _);

            foreach (var cluster in clusters)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var proxmoxService = scope.ServiceProvider.GetRequiredService<ProxmoxService>();
                    var proxOps = scope.ServiceProvider.GetRequiredService<IProxmoxOpsService>();

                    var (quorate, onlineCount, totalCount, hostStates, summary) =
                        await proxmoxService.GetClusterStatusAsync(cluster, ct);
                    var reachable = hostStates.Count > 0;
                    var haMaintenance = reachable
                        ? await ReadHaNodeMaintenanceAsync(cluster, hostStates, proxOps, _logger, ct)
                        : null;

                    var perNodeSnippets = new List<string>();
                    var hostRows = new List<InventoryHostStatus>();

                    foreach (var host in cluster.Hosts ?? Array.Empty<ProxmoxHost>())
                    {
                        var node = string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname!;
                        var reported = hostStates.TryGetValue(node, out var isOnline);
                        string nodeSummary = "Node status unavailable";
                        double? cpuPct = null;
                        double? memPct = null;
                        long? uptime = null;
                        int? enabledStorageCount = null;
                        int? activeStorageCount = null;

                        if (reported && isOnline)
                        {
                            var metricsKey = (cluster.Id, host.Id);
                            // Sample timestamps can be newer than "now",
                            // which was captured before the cluster API call.
                            // Never reject an otherwise valid concurrent update
                            // just because the metrics collector completed later.
                            if (_recentHostMetrics.TryGetValue(metricsKey, out var metrics) &&
                                metrics.ObservedUtc <= DateTime.UtcNow.AddSeconds(5) &&
                                DateTime.UtcNow - metrics.ObservedUtc <= TimeSpan.FromMinutes(10))
                            {
                                cpuPct = metrics.CpuPercent;
                                memPct = metrics.MemoryPercent;
                                uptime = metrics.UptimeSeconds;
                                var age = DateTime.UtcNow - metrics.ObservedUtc;
                                // Details are for exceptions and stale samples;
                                // success and all metric values have own columns.
                                nodeSummary = age > TimeSpan.FromMinutes(2)
                                    ? $"Host metrics stale ({Math.Ceiling(age.TotalMinutes):0} min old)"
                                    : string.Empty;
                                if (_hostProbeErrors.TryGetValue(metricsKey, out var probeFailure))
                                    nodeSummary += (nodeSummary.Length > 0 ? "; " : "") +
                                        $"latest metrics poll {probeFailure}";
                            }
                            else
                            {
                                nodeSummary = _hostProbeErrors.TryGetValue(metricsKey, out var probeFailure)
                                    ? $"Host metrics unavailable ({probeFailure})"
                                    : "Awaiting first host metrics sample";
                            }

                            var storageSnapshot = _datastoreUsageCache.Current;
                            if (storageSnapshot is not null &&
                                DateTimeOffset.UtcNow - storageSnapshot.SampledAtUtc <= TimeSpan.FromMinutes(5) &&
                                storageSnapshot.Result.HostStorageCounts.TryGetValue(metricsKey, out var counts))
                            {
                                activeStorageCount = counts.Active;
                                enabledStorageCount = counts.Enabled;
                            }
                            // CPU, memory, uptime and storage counts already
                            // have dedicated Overview columns. Do not repeat
                            // them in Details or add successful-sample text.
                        }

                        var maintenance = haMaintenance is not null &&
                            haMaintenance.TryGetValue(node, out var maintenanceLabel)
                                ? maintenanceLabel : null;

                        var evidenceKey = (cluster.Id, host.Id);
                        if (maintenance is not null)
                            _recentHaMaintenance[evidenceKey] = (maintenance, now);
                        else if (reported && isOnline && haMaintenance is not null)
                            _recentHaMaintenance.TryRemove(evidenceKey, out _);

                        string? previousMaintenance = null;
                        if (maintenance is null && (!reported || !isOnline) &&
                            _recentHaMaintenance.TryGetValue(evidenceKey, out var observedHa) &&
                            now >= observedHa.ObservedUtc &&
                            now - observedHa.ObservedUtc <= HaEvidenceLookback)
                            previousMaintenance = $"Previously observed {observedHa.Label} at {observedHa.ObservedUtc:yyyy-MM-dd HH:mm:ss} UTC (not a confirmed cause)";

                        // The State badge already shows confirmed HA maintenance.
                        // Keep Details focused on metrics and availability, not a
                        // duplicate "HA maintenance mode reported;" prefix.
                        if (reported && !isOnline)
                        {
                            // Do not show pre-reboot CPU/uptime as fresh when
                            // the cluster confirms the node is offline.
                            _recentHostMetrics.TryRemove((cluster.Id, host.Id), out _);
                            _hostProbeErrors.TryRemove((cluster.Id, host.Id), out _);
                            nodeSummary = "Cluster reports offline";
                        }
                        if (!reported)
                            nodeSummary = "Node not present in cluster status";
                        if (previousMaintenance is not null)
                            nodeSummary += "; " + previousMaintenance;
                        perNodeSnippets.Add($"{node}: {(isOnline ? "✅" : "❌")}" +
                            (string.IsNullOrWhiteSpace(nodeSummary) ? "" : $" {nodeSummary}"));

                        hostRows.Add(new InventoryHostStatus
                        {
                            ClusterId = cluster.Id,
                            HostId = host.Id,
                            Hostname = host.Hostname ?? "",
                            HostAddress = host.HostAddress,
                            IsOnline = isOnline,
                            LastStatus = !reported ? "unknown" :
                                !isOnline ? maintenance is null ? "offline" :
                                    maintenance.Contains("requested", StringComparison.OrdinalIgnoreCase)
                                        ? "offline-maintenance-requested" : "offline-maintenance" :
                                maintenance is null ? "online" :
                                maintenance.Contains("requested", StringComparison.OrdinalIgnoreCase)
                                    ? "maintenance-requested" : "maintenance",
                            CpuPercent = cpuPct,
                            MemoryPercent = memPct,
                            UptimeSeconds = uptime,
                            ActiveStorageCount = activeStorageCount,
                            EnabledStorageCount = enabledStorageCount,
                            LastStatusMessage = nodeSummary,
                            LastCheckedUtc = now
                        });
                    }

                    var header = reachable
                        ? $"quorum={(quorate ? "yes" : "no")}, hosts={onlineCount}/{totalCount}"
                        : "Unreachable";
                    var clusterRow = new InventoryClusterStatus
                    {
                        ClusterId = cluster.Id,
                        ClusterName = cluster.Name,
                        HasQuorum = quorate,
                        OnlineHostCount = onlineCount,
                        TotalHostCount = reachable ? totalCount : (cluster.Hosts?.Count ?? 0),
                        LastStatus = header,
                        LastStatusMessage = reachable ? $"{header}; " + string.Join(" | ", perNodeSnippets) : summary,
                        LastCheckedUtc = now
                    };

                    // ---- UPSERT cluster row ----
                    var existingCluster = await qdb.InventoryClusterStatuses
                                                   .FirstOrDefaultAsync(x => x.ClusterId == clusterRow.ClusterId, ct);
                    if (existingCluster is null)
                        qdb.InventoryClusterStatuses.Add(clusterRow);
                    else
                        qdb.Entry(existingCluster).CurrentValues.SetValues(clusterRow);

                    // ---- UPSERT host rows ----
                    var newlyOnline = false;
                    foreach (var h in hostRows)
                    {
                        var existingHost = await qdb.InventoryHostStatuses
                            .FirstOrDefaultAsync(x => x.ClusterId == h.ClusterId && x.HostId == h.HostId, ct);

                        if (h.IsOnline && existingHost?.IsOnline != true)
                            newlyOnline = true;
                        if (existingHost is null)
                            qdb.InventoryHostStatuses.Add(h);
                        else
                            qdb.Entry(existingHost).CurrentValues.SetValues(h);
                    }

                    await qdb.SaveChangesAsync(ct);
                    if (hostRows.Any(h => h.IsOnline) &&
                        (newlyOnline || Interlocked.Exchange(ref _initialMetricsRefreshRequested, 1) == 0))
                        RequestHostMetricsRefresh();
                    var key = $"proxmox-cluster:{cluster.Id}";
                    // Email only confirmed node state and HA evidence. Do not
                    // include the diagnostic LastStatusMessage, which may contain
                    // verbose "underlying cause unknown" text meant for the UI.
                    // An unavailable peer does not establish a reboot reason.
                    var offlineDescriptions = hostRows
                        .Where(h => h.LastStatus is "offline" or "offline-maintenance" or "offline-maintenance-requested" or "unknown")
                        .Select(h =>
                        {
                            var nodeName = string.IsNullOrWhiteSpace(h.Hostname) ? h.HostAddress : h.Hostname;
                            var state = h.LastStatus switch
                            {
                                "offline-maintenance" => "Offline (HA maintenance reported)",
                                "offline-maintenance-requested" => "Offline (HA maintenance requested)",
                                "unknown" => "Status unknown",
                                _ => "Offline"
                            };
                            // Preserve previously confirmed maintenance evidence
                            // without suggesting it caused the node to go offline.
                            if (h.LastStatus == "offline" &&
                                _recentHaMaintenance.TryGetValue((cluster.Id, h.HostId), out var observed) &&
                                now >= observed.ObservedUtc &&
                                now - observed.ObservedUtc <= HaEvidenceLookback)
                                state += $"; HA maintenance previously observed at {observed.ObservedUtc:yyyy-MM-dd HH:mm:ss} UTC";
                            return $"{nodeName}: {state}";
                        })
                        .Concat(hostStates.Where(h => !h.Value &&
                            !hostRows.Any(row => string.Equals(row.Hostname, h.Key, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(row.HostAddress, h.Key, StringComparison.OrdinalIgnoreCase)))
                            .Select(h => $"{h.Key}: Offline" +
                                (haMaintenance is not null && haMaintenance.TryGetValue(h.Key, out var label)
                                    ? $" ({label})" : "")))
                        .ToArray();
                    var offlineDetails = offlineDescriptions.Length > 0
                        ? " Affected nodes: " + string.Join(" | ", offlineDescriptions) + "."
                        : string.Empty;
                    if (!reachable)
                        _alerts.Observe(key, AlertSeverity.Error, "Proxmox cluster unreachable",
                            $"{cluster.Name}: cluster status unavailable for all configured nodes." + offlineDetails,
                            SystemAlertTopics.ClusterQuorum);
                    else if (!quorate)
                        _alerts.Observe(key, AlertSeverity.Critical, "Proxmox cluster quorum lost",
                            $"{cluster.Name} reports no quorum ({onlineCount}/{totalCount} nodes online)." + offlineDetails,
                            SystemAlertTopics.ClusterQuorum);
                    else if (onlineCount < totalCount)
                        _alerts.Observe(key, AlertSeverity.Warning, "Proxmox cluster degraded",
                            $"{cluster.Name} has quorum with {onlineCount}/{totalCount} nodes online." + offlineDetails,
                            SystemAlertTopics.NodeOffline);
                    else
                        _alerts.Resolve(key, "Proxmox cluster recovered",
                            $"{cluster.Name} is healthy again with quorum and {onlineCount}/{totalCount} nodes online.");

                    // Maintenance is reported independently of quorum and reachability.
                    // Never say a down node is in maintenance unless HA reported it.
                    var maintenanceKey = $"proxmox-maintenance:{cluster.Id}";
                    if (haMaintenance is not null)
                    {
                        // Only state transitions, not changing CPU/uptime/storage,
                        // belong in the email dedupe key.
                        var maintained = haMaintenance
                            .OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(h => $"{h.Key}: {h.Value}" +
                                (hostStates.TryGetValue(h.Key, out var online)
                                    ? online ? " (online)" : " (offline)"
                                    : " (status unknown)"))
                            .ToArray();
                        if (maintained.Length > 0)
                            _alerts.Observe(maintenanceKey, AlertSeverity.Warning, "Proxmox HA node maintenance",
                                $"{cluster.Name} reports HA maintenance: " + string.Join(" | ", maintained) + ".",
                                SystemAlertTopics.NodeMaintenance);
                        else
                            _alerts.Resolve(maintenanceKey, "Proxmox HA maintenance ended",
                                $"{cluster.Name} no longer reports node maintenance via HA.");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to check status for cluster {ClusterId}", cluster.Id);

                    // Write an error row for the cluster so UI shows something useful
                    var errRow = new InventoryClusterStatus
                    {
                        ClusterId = cluster.Id,
                        ClusterName = cluster.Name,
                        HasQuorum = false,
                        OnlineHostCount = 0,
                        TotalHostCount = cluster.Hosts?.Count ?? 0,
                        LastStatus = "Error",
                        LastStatusMessage = ex.Message,
                        LastCheckedUtc = now
                    };

                    var existing = await qdb.InventoryClusterStatuses
                                           .FirstOrDefaultAsync(x => x.ClusterId == errRow.ClusterId, ct);
                    if (existing is null)
                        qdb.InventoryClusterStatuses.Add(errRow);
                    else
                        qdb.Entry(existing).CurrentValues.SetValues(errRow);

                    await qdb.SaveChangesAsync(ct);
                }
            }

            // -------- Garbage collect statuses for clusters removed from main DB --------
            var liveClusterIds = clusters.Select(c => c.Id).ToHashSet();
            qdb.InventoryClusterStatuses.RemoveRange(
                qdb.InventoryClusterStatuses.Where(x => !liveClusterIds.Contains(x.ClusterId)));
            qdb.InventoryHostStatuses.RemoveRange(
                qdb.InventoryHostStatuses.Where(x => !liveClusterIds.Contains(x.ClusterId)));
            await qdb.SaveChangesAsync(ct);
        }

        private async Task EnforceSnapshotRetentionAsync(CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            var netapp = scope.ServiceProvider.GetRequiredService<INetappSnapshotService>();

            await using var main = await _dbf.CreateAsync(ct);
            await using var qdb = await _qdbf.CreateAsync(ct);

            var now = DateTime.UtcNow;

            // 1) Find expired snapshots from MAIN DB (don’t touch running jobs)
            var all = await main.BackupRecords
                .Include(r => r.Job)
                .AsNoTracking()
                .ToListAsync(ct);

            static bool IsExpired(BackupRecord r, DateTime nowUtc)
            {
                var unit = (r.RetentionUnit ?? "").ToLowerInvariant();
                return unit switch
                {
                    "hours" => r.TimeStamp.AddHours(r.RetentionCount) < nowUtc,
                    "days" => r.TimeStamp.AddDays(r.RetentionCount) < nowUtc,
                    "weeks" => r.TimeStamp.AddDays(7 * r.RetentionCount) < nowUtc,
                    _ => false
                };
            }

            var expiredGroups = all
                .Where(r => r.Job?.Status != "Running" && IsExpired(r, now))
                .GroupBy(r => new { r.ControllerId, r.StorageName, r.SnapshotName, r.JobId })
                .ToList();

            if (expiredGroups.Count == 0) return;

            // 2) Load SnapMirror relations once (MAIN DB)
            var relations = await main.SnapMirrorRelations.AsNoTracking().ToListAsync(ct);
            var relByPrimary = relations
                .Where(r => r.SourceControllerId != 0 && !string.IsNullOrWhiteSpace(r.SourceVolume))
                .GroupBy(r => MakeControllerVolumeKey(r.SourceControllerId, r.SourceVolume))
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var grp in expiredGroups)
            {
                ct.ThrowIfCancellationRequested();

                var ex = grp.First();
                if (ex.ControllerId == 0 || string.IsNullOrWhiteSpace(ex.StorageName) || string.IsNullOrWhiteSpace(ex.SnapshotName))
                    continue;

                var primaryKey = MakeControllerVolumeKey(ex.ControllerId, ex.StorageName);

                try
                {
                    // 3) Delete on PRIMARY
                    var del = await netapp.DeleteSnapshotAsync(ex.ControllerId, ex.StorageName, ex.SnapshotName, ct);

                    // If API says "not found", treat as already gone
                    var okToProceed = del.Success ||
                                      (del.ErrorMessage?.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0);

                    if (!okToProceed)
                    {
                        _logger.LogWarning("Retention: delete failed for {Snap} on {Vol}@{Ctl}: {Err}",
                            ex.SnapshotName, ex.StorageName, ex.ControllerId, del.ErrorMessage);
                        continue;
                    }

                    // 4) Probe presence on both ends and upsert QUERY DB flags
                    bool existsOnPrimary;
                    bool existsOnSecondary = false;
                    int? secCtl = null;
                    string? secVol = null;

                    var primarySnaps = await netapp.GetSnapshotsAsync(ex.ControllerId, ex.StorageName, ct,
                        requireExactVolume: true);
                    existsOnPrimary = primarySnaps.Contains(ex.SnapshotName, StringComparer.OrdinalIgnoreCase);

                    // Historical restore routing can be explicitly remapped to a
                    // different cluster/SVM. Do not overwrite it with today's
                    // source SnapMirror relation during retention refresh.
                    var row = await qdb.NetappSnapshots
                        .FirstOrDefaultAsync(s => s.JobId == ex.JobId && s.SnapshotName == ex.SnapshotName, ct);
                    if (row?.SecondaryControllerId is > 0 && !string.IsNullOrWhiteSpace(row.SecondaryVolume))
                    {
                        secCtl = row.SecondaryControllerId;
                        secVol = row.SecondaryVolume;
                        var secondarySnaps = await netapp.GetSnapshotsAsync(secCtl.Value, secVol, ct,
                            requireExactVolume: true);
                        existsOnSecondary = secondarySnaps.Contains(ex.SnapshotName, StringComparer.OrdinalIgnoreCase);
                    }
                    else if (relByPrimary.TryGetValue(primaryKey, out var rel)
                        && rel.DestinationControllerId != 0
                        && !string.IsNullOrWhiteSpace(rel.DestinationVolume))
                    {
                        secCtl = rel.DestinationControllerId;
                        secVol = rel.DestinationVolume!;

                        var secondarySnaps = await netapp.GetSnapshotsAsync(secCtl.Value, secVol, ct,
                            requireExactVolume: true);
                        existsOnSecondary = secondarySnaps.Contains(ex.SnapshotName, StringComparer.OrdinalIgnoreCase);
                    }

                    if (row is null)
                    {
                        row = new NetappSnapshot
                        {
                            JobId = ex.JobId,
                            SnapshotName = ex.SnapshotName,
                            PrimaryControllerId = ex.ControllerId,
                            PrimaryVolume = ex.StorageName,
                        };
                        qdb.NetappSnapshots.Add(row);
                    }

                    row.ExistsOnPrimary = existsOnPrimary;
                    row.ExistsOnSecondary = existsOnSecondary;
                    row.IsReplicated = existsOnPrimary && existsOnSecondary;
                    row.LastChecked = DateTime.UtcNow;

                    if (secCtl.HasValue) row.SecondaryControllerId = secCtl.Value;
                    if (!string.IsNullOrWhiteSpace(secVol)) row.SecondaryVolume = secVol;

                    await qdb.SaveChangesAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exn)
                {
                    _logger.LogWarning(exn,
                        "Retention: exception while enforcing for {Snap} on {Vol}@{Ctl}",
                        ex.SnapshotName, ex.StorageName, ex.ControllerId);
                }
            }
        }

        public Task RunInventoryVmSideAsync(CancellationToken ct = default)
            => SyncInventoryVmSideAsync(ct);

        /// <summary>
        /// VM-side: scan Proxmox for VMs, NFS storages and VM disks (fast path).
        /// Runs every 5 minutes.
        /// </summary>
        private async Task SyncInventoryVmSideAsync(CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();

            await using var mainDb = await _dbf.CreateAsync(ct);
            await using var qdb = await _qdbf.CreateAsync(ct);

            var proxOps = scope.ServiceProvider.GetRequiredService<IProxmoxOpsService>();

            var clusters = await mainDb.ProxmoxClusters
                .Include(c => c.Hosts)
                .AsNoTracking()
                .ToListAsync(ct);

            // Garbage collect inventory for removed clusters
            var validClusterIds = clusters.Select(c => c.Id).ToHashSet();
            var invClusterIds = await qdb.InventoryStorages
                .Select(s => s.ClusterId)
                .Distinct()
                .ToListAsync(ct);

            foreach (var oldCid in invClusterIds)
            {
                if (!validClusterIds.Contains(oldCid))
                {
                    qdb.InventoryVmDisks.RemoveRange(qdb.InventoryVmDisks.Where(v => v.ClusterId == oldCid));
                    qdb.InventoryVms.RemoveRange(qdb.InventoryVms.Where(v => v.ClusterId == oldCid));
                    qdb.InventoryStorages.RemoveRange(qdb.InventoryStorages.Where(s => s.ClusterId == oldCid));
                }
            }
            await qdb.SaveChangesAsync(ct);

            // Per-cluster VM/Storage/Disk scan
            foreach (var cluster in clusters)
            {
                try
                {
                    await SyncProxmoxClusterInventoryAsync(qdb, cluster, proxOps, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Inventory VM-side: Proxmox sync failed for cluster {ClusterId}", cluster.Id);
                }
            }

            // Optional: fast remap storages -> NetApp volumes if you want immediate UI reflection
            // await MapStoragesToNetappVolumesAsync(qdb, ct);

            await UpsertMetadataAsync(qdb, "LastVmInventorySyncUtc", DateTime.UtcNow.ToString("O"), ct);
        }

        /// <summary>
        /// Infra-side: NetApp volumes, replication graph, and storage→volume mapping.
        /// Runs every 24 hours.
        /// </summary>
        private async Task SyncInventoryInfraSideAsync(CancellationToken ct, bool forceFullVolumeScan = false)
        {
            using var scope = _scopeFactory.CreateScope();

            await using var mainDb = await _dbf.CreateAsync(ct);
            await using var qdb = await _qdbf.CreateAsync(ct);

            var netappVolumeService = scope.ServiceProvider.GetRequiredService<INetappVolumeService>();

            var controllers = await mainDb.NetappControllers
                .AsNoTracking()
                .ToListAsync(ct);

            var relations = await mainDb.SnapMirrorRelations
                .AsNoTracking()
                .ToListAsync(ct);

            // Build a case-insensitive map of selected volume UUIDs per controller
            var selectedByController = await mainDb.SelectedNetappVolumes
                .AsNoTracking()
                .Where(x => x.Disabled != true && !string.IsNullOrWhiteSpace(x.Uuid))
                .GroupBy(x => x.NetappControllerId)
                .ToDictionaryAsync(
                    g => g.Key,
                    g => g.Select(v => v.Uuid!).ToHashSet(StringComparer.OrdinalIgnoreCase),
                    ct);

            try
            {
                var useSelectedOnly = !forceFullVolumeScan && selectedByController.Count > 0;

                if (useSelectedOnly)
                {
                    await SyncNetappVolumesSelectedAsync(
                        qdb,
                        controllers,
                        netappVolumeService,
                        selectedByController,
                        ct);
                }
                else
                {
                    await SyncNetappVolumesAsync(
                        qdb,
                        controllers,
                        netappVolumeService,
                        ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Inventory infra-side: NetApp volume sync failed.");
            }

            try
            {
                await SyncVolumeReplicationAsync(qdb, relations, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Inventory infra-side: replication sync failed.");
            }

            try
            {
                await MapStoragesToNetappVolumesAsync(qdb, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Inventory infra-side: storage mapping failed.");
            }

            try
            {
                await TrackNetappSnapshotsAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Inventory infra-side: snapshot tracking failed.");
            }

            await UpsertMetadataAsync(qdb, "LastInfraInventorySyncUtc", DateTime.UtcNow.ToString("O"), ct);
        }



        /// <summary>
        /// Reconcile backup snapshot presence from complete, independently verified ONTAP
        /// listings. A missing snapshot is written as absent only after EVERY relevant
        /// primary/secondary location is readable. Never use an empty/error/ambiguous
        /// volume lookup as absence. This tracker does not delete data or change retention.
        /// </summary>
        private async Task TrackNetappSnapshotsAsync(CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            var snapshots = scope.ServiceProvider.GetRequiredService<INetappSnapshotService>();
            await using var main = await _dbf.CreateAsync(ct);
            await using var qdb = await _qdbf.CreateAsync(ct);
            var now = DateTime.UtcNow;

            var controllers = (await main.NetappControllers.AsNoTracking()
                .Select(x => x.Id).ToListAsync(ct)).ToHashSet();
            var relations = await main.SnapMirrorRelations.AsNoTracking().ToListAsync(ct);
            var backups = await main.BackupRecords.AsNoTracking()
                .Select(x => new
                {
                    x.JobId, x.SnapshotName, x.ControllerId, x.StorageName,
                    x.RetentionUnit, x.ReplicateToSecondary
                }).ToListAsync(ct);
            if (backups.Count == 0) return;

            var tracked = await qdb.NetappSnapshots.AsTracking().ToListAsync(ct);
            var trackedLookup = tracked.ToDictionary(
                x => new JobSnapKey(x.JobId, x.SnapshotName), x => x,
                new JobSnapKeyComparer());

            // One remote listing per verified controller/volume in this pass.
            // Cache successful responses only; a failed location fences its group.
            var inventory = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            static string LocationKey(int controllerId, string volume) =>
                controllerId.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                ":" + volume.Trim().ToUpperInvariant();
            async Task<HashSet<string>> ReadVerifiedAsync(int controllerId, string volume)
            {
                if (!controllers.Contains(controllerId) || string.IsNullOrWhiteSpace(volume))
                    throw new InvalidDataException("Backup points to an unavailable ONTAP volume.");
                string cacheKey = LocationKey(controllerId, volume);
                if (inventory.TryGetValue(cacheKey, out var cached)) return cached;
                var names = await snapshots.GetSnapshotsAsync(controllerId, volume, ct,
                    requireExactVolume: true);
                var result = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
                inventory.Add(cacheKey, result);
                return result;
            }

            int confirmedMissing = 0, skipped = 0;
            foreach (var group in backups.GroupBy(
                x => new JobSnapKey(x.JobId, x.SnapshotName), new JobSnapKeyComparer()))
            {
                ct.ThrowIfCancellationRequested();
                var key = group.Key;
                if (string.IsNullOrWhiteSpace(key.SnapshotName)) { skipped++; continue; }
                trackedLookup.TryGetValue(key, out var row);

                var primarySites = new Dictionary<string, (int Controller, string Volume)>(StringComparer.Ordinal);
                var secondarySites = new Dictionary<string, (int Controller, string Volume)>(StringComparer.Ordinal);
                bool invalid = false;
                foreach (var record in group)
                {
                    if (!controllers.Contains(record.ControllerId) ||
                        string.IsNullOrWhiteSpace(record.StorageName))
                    {
                        invalid = true;
                        break;
                    }
                    primarySites[LocationKey(record.ControllerId, record.StorageName)] =
                        (record.ControllerId, record.StorageName);

                    var matching = relations.Where(x => x.SourceControllerId == record.ControllerId &&
                        string.Equals(x.SourceVolume, record.StorageName, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (matching.Length > 1)
                    {
                        invalid = true; // Ambiguous replication destinations: never infer absence.
                        break;
                    }
                    if (matching.Length == 1)
                    {
                        var rel = matching[0];
                        if (!controllers.Contains(rel.DestinationControllerId) ||
                            string.IsNullOrWhiteSpace(rel.DestinationVolume))
                        {
                            invalid = true;
                            break;
                        }
                        secondarySites[LocationKey(rel.DestinationControllerId, rel.DestinationVolume)] =
                            (rel.DestinationControllerId, rel.DestinationVolume);
                    }
                    else if (record.ReplicateToSecondary &&
                        (row?.SecondaryControllerId is not > 0 ||
                         string.IsNullOrWhiteSpace(row.SecondaryVolume)))
                    {
                        invalid = true; // Replication requested, but no verifiable destination.
                        break;
                    }
                }

                // The historical tracking location can differ from today's
                // relation/mapping. Without durable per-relation history we must
                // not silently forget the old location and delete its receipt.
                if (row is not null && row.PrimaryControllerId > 0 &&
                    !string.IsNullOrWhiteSpace(row.PrimaryVolume) &&
                    !primarySites.ContainsKey(LocationKey(row.PrimaryControllerId, row.PrimaryVolume)))
                    invalid = true;
                if (row?.SecondaryControllerId is > 0 && !string.IsNullOrWhiteSpace(row.SecondaryVolume))
                {
                    var previous = LocationKey(row.SecondaryControllerId.Value, row.SecondaryVolume);
                    if (secondarySites.Count > 0 && !secondarySites.ContainsKey(previous))
                        invalid = true;
                    secondarySites[previous] =
                        (row.SecondaryControllerId.Value, row.SecondaryVolume);
                }

                if (invalid || primarySites.Count == 0)
                {
                    skipped++;
                    continue;
                }

                bool onPrimary = false, onSecondary = false;
                try
                {
                    foreach (var site in primarySites.Values)
                        onPrimary |= (await ReadVerifiedAsync(site.Controller, site.Volume))
                            .Contains(key.SnapshotName);
                    foreach (var site in secondarySites.Values)
                        onSecondary |= (await ReadVerifiedAsync(site.Controller, site.Volume))
                            .Contains(key.SnapshotName);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    skipped++;
                    _logger.LogWarning("Snapshot presence not verified for job {JobId}, snapshot {SnapshotName} ({ErrorType}).",
                        key.JobId, key.SnapshotName, ex.GetType().Name);
                    continue;
                }

                var first = group.First();
                var primary = primarySites.Values.First();
                var secondary = secondarySites.Values.FirstOrDefault();
                if (row is null)
                {
                    row = new NetappSnapshot
                    {
                        JobId = key.JobId,
                        SnapshotName = key.SnapshotName,
                        CreatedAt = now,
                        SnapmirrorLabel = (first.RetentionUnit ?? "not_found").ToLowerInvariant()
                    };
                    qdb.NetappSnapshots.Add(row);
                    trackedLookup.Add(key, row);
                }

                row.PrimaryControllerId = primary.Controller;
                row.PrimaryVolume = primary.Volume;
                if (secondarySites.Count > 0)
                {
                    row.SecondaryControllerId = secondary.Controller;
                    row.SecondaryVolume = secondary.Volume;
                }
                row.ExistsOnPrimary = onPrimary;
                row.ExistsOnSecondary = onSecondary;
                row.IsReplicated = onPrimary && onSecondary;
                row.LastChecked = now;
                if (!onPrimary && !onSecondary) confirmedMissing++;
            }

            // Save with bounded SQLITE_BUSY retry. A remote error never writes a
            // missing observation; only fully verified groups are updated.
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    await qdb.SaveChangesAsync(ct);
                    break;
                }
                catch (DbUpdateException ex) when (
                    ex.InnerException is Microsoft.Data.Sqlite.SqliteException sqlite &&
                    sqlite.SqliteErrorCode == 5)
                {
                    if (i == 2) throw;
                    await Task.Delay(500, ct);
                }
            }
            _logger.LogInformation(
                "Snapshot reconciliation: {ConfirmedMissing} confirmed absent on both sides; {Skipped} groups skipped (unverified).",
                confirmedMissing, skipped);
        }





        // =====================================================================
        // Proxmox Inventory (helpers)
        // =====================================================================

        // Migration statuses that mean the job is finished; anything else is ongoing.
        private static readonly string[] FinishedMigrationStatuses =
            { "Done", "Completed", "Failed", "Canceled", "Cancelled", "Archived", "AutomationStageFailed" };

        private sealed record UnattachedDisk(int VmId, string StorageId, string VolumeId);

        private sealed record MigrationDiskOrigin(int QueueId, int VmId, string Status,
            string? VmxPath, string? StorageId, string DisksJson)
        {
            internal bool Finished => FinishedMigrationStatuses.Contains(Status);
            internal DiskDto?[] Disks { get; } = ReadMigrationDisks(DisksJson);
            internal Dictionary<string, string?> PublishedVolumes { get; } = new(StringComparer.Ordinal);
        }

        private static readonly JsonSerializerOptions MigrationDiskJson = new(JsonSerializerDefaults.Web);
        private static readonly Regex ProxmoxDiskConfigVolumes = new(
            @"(?m)^(?:ide|sata|scsi|virtio|unused|efidisk|tpmstate)\d+:[ \t]*(?:file=)?([^,\r\n]+)",
            RegexOptions.CultureInvariant);

        private static DiskDto?[] ReadMigrationDisks(string json)
        {
            try { return JsonSerializer.Deserialize<DiskDto?[]>(json, MigrationDiskJson) ?? []; }
            catch (JsonException) { return []; }
        }

        private async Task<ILookup<int, MigrationDiskOrigin>> LoadMigrationDiskOriginsAsync(
            int clusterId, int[] vmIds, CancellationToken ct)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<BareProx.Services.Migration.MigrationStoreDbContext>();
                var db = store.Db;
                var rows = await db.Set<MigrationQueueItem>().AsNoTracking()
                    .Where(x => x.VmId.HasValue && vmIds.Contains(x.VmId.Value) &&
                                (x.ClusterIdAtQueue == clusterId ||
                                 (x.ClusterIdAtQueue == null && !FinishedMigrationStatuses.Contains(x.Status))))
                    .OrderByDescending(x => x.Id)
                    .Select(x => new { x.Id, VmId = x.VmId!.Value, x.Status, x.VmxPath,
                        x.StorageIdentifierAtQueue, x.DisksJson })
                    .ToListAsync(ct);
                var origins = rows.Select(x => new MigrationDiskOrigin(x.Id, x.VmId, x.Status,
                    x.VmxPath, x.StorageIdentifierAtQueue, x.DisksJson)).ToArray();
                if (origins.Length == 0) return origins.ToLookup(x => x.VmId);

                var byQueueId = origins.ToDictionary(x => x.QueueId);
                var queueIds = byQueueId.Keys.ToArray();
                var receipts = await db.Set<MigrationQueueLog>().AsNoTracking()
                    .Where(x => queueIds.Contains(x.ItemId) && x.Level == "Info" && x.DataJson != null &&
                        (x.Step == "QCOW2 conversion" || x.Step == NativeRawQueueReceipt.DiskStep ||
                         x.Step == NativeVmdkQueueReceipt.DiskStep || x.Step == "DestinationPreBootContext"))
                    .Select(x => new { x.ItemId, x.Step, x.DataJson })
                    .ToListAsync(ct);
                foreach (var receipt in receipts)
                    ReadMigrationDiskReceipt(byQueueId[receipt.ItemId], receipt.Step, receipt.DataJson!);
                return origins.ToLookup(x => x.VmId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Inventory: could not read migration disk provenance (cluster {ClusterId}).", clusterId);
                return Array.Empty<MigrationDiskOrigin>().ToLookup(x => x.VmId);
            }
        }

        private static void ReadMigrationDiskReceipt(MigrationDiskOrigin origin, string step, string json)
        {
            static string? Text(JsonElement item, string key) =>
                item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() : null;

            void AddPublished(string? storage, string? filename, string? sourceDisk)
            {
                if (!string.IsNullOrWhiteSpace(storage) && !string.IsNullOrWhiteSpace(filename) &&
                    !filename.Contains('/') && !filename.Contains(':'))
                    origin.PublishedVolumes[$"{storage}:{origin.VmId}/{filename}"] = sourceDisk;
            }

            void AddPublishedPath(JsonElement disk, string pathField)
            {
                var storage = Text(disk, "Storage");
                var path = Text(disk, pathField);
                var prefix = $"/mnt/pve/{storage}/images/{origin.VmId}/";
                if (path?.StartsWith(prefix, StringComparison.Ordinal) == true)
                    AddPublished(storage, path[prefix.Length..], Text(disk, "SourceDescriptor"));
            }

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;
                switch (step)
                {
                    case "QCOW2 conversion" when Text(root, "Method") == "OntapNativeQcow2" &&
                        root.TryGetProperty("Disks", out var disks) && disks.ValueKind == JsonValueKind.Array:
                        foreach (var disk in disks.EnumerateArray())
                        {
                            if (disk.ValueKind != JsonValueKind.Object || !disk.TryGetProperty("Index", out var index) ||
                                index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var i) ||
                                i < 0 || i >= origin.Disks.Length) continue;
                            var plan = origin.Disks[i];
                            AddPublished(plan?.Storage ?? origin.StorageId, Text(disk, "File"), plan?.Source);
                        }
                        break;
                    case NativeRawQueueReceipt.DiskStep when root.TryGetProperty("Disk", out var raw):
                        AddPublishedPath(raw, "PublishedPath");
                        break;
                    case NativeVmdkQueueReceipt.DiskStep when root.TryGetProperty("Disk", out var vmdk):
                        AddPublishedPath(vmdk, "DescriptorPath");
                        AddPublishedPath(vmdk, "DataPath");
                        break;
                    case "DestinationPreBootContext" when root.TryGetProperty("Vmid", out var vmid) &&
                        vmid.ValueKind == JsonValueKind.Number && vmid.TryGetInt32(out var id) && id == origin.VmId:
                        foreach (Match match in ProxmoxDiskConfigVolumes.Matches(Text(root, "Configuration") ?? ""))
                            origin.PublishedVolumes.TryAdd(match.Groups[1].Value.Trim(), null);
                        break;
                }
            }
            catch (JsonException)
            {
                // Older or unreadable receipts are not evidence of ownership.
            }
        }

        private async Task LogUnattachedDisksAsync(int clusterId, IReadOnlyList<UnattachedDisk> disks, CancellationToken ct)
        {
            if (disks.Count == 0) return;
            var origins = await LoadMigrationDiskOriginsAsync(clusterId,
                disks.Select(x => x.VmId).Distinct().ToArray(), ct);
            var reported = new HashSet<(int VmId, string StorageId, string? VolumeId)>();
            foreach (var disk in disks)
            {
                var candidates = origins[disk.VmId];
                // A terminal job needs evidence for this exact volume. An
                // ongoing job may still be writing its disk or VM config.
                var migration = candidates.FirstOrDefault(x => x.PublishedVolumes.ContainsKey(disk.VolumeId))
                    ?? candidates.FirstOrDefault(x => !x.Finished &&
                        (x.StorageId == disk.StorageId ||
                         x.Disks.Any(plan => plan?.Storage == disk.StorageId) ||
                         (string.IsNullOrWhiteSpace(x.StorageId) &&
                          x.Disks.All(plan => string.IsNullOrWhiteSpace(plan?.Storage)))));
                if (!reported.Add((disk.VmId, disk.StorageId, migration is null ? null : disk.VolumeId))) continue;

                if (migration is not null)
                {
                    migration.PublishedVolumes.TryGetValue(disk.VolumeId, out var sourceDisk);
                    _logger.LogInformation(
                        "Inventory: disk {VolId} matches migration queue #{QueueId} ({Status}) for VMID {VmId} on cluster {ClusterId}. VMware source {Source}. VM inventory entry is absent.",
                        disk.VolumeId, migration.QueueId, migration.Status, disk.VmId, clusterId,
                        !string.IsNullOrWhiteSpace(sourceDisk) ? sourceDisk :
                        !string.IsNullOrWhiteSpace(migration.VmxPath) ? migration.VmxPath : "Unavailable");
                }
                else
                {
                    _logger.LogWarning(
                        "Inventory: skipping orphan disk(s) on storage {StorageId}: VMID {VmId} has no VM config/inventory (cluster {ClusterId}). Example volid: {VolId}",
                        disk.StorageId, disk.VmId, clusterId, disk.VolumeId);
                }
            }
        }

        private async Task SyncProxmoxClusterInventoryAsync(
            QueryDbContext qdb,
            ProxmoxCluster cluster,
            IProxmoxOpsService proxOps,
            CancellationToken ct)
        {
            var now = DateTime.UtcNow;

            // NEW: get online hosts from the Query DB (inventory)
            var onlineHosts = await qdb.InventoryHostStatuses
                .AsNoTracking()
                .Where(h => h.ClusterId == cluster.Id && h.IsOnline)
                .Select(h => new
                {
                    h.HostId,
                    h.Hostname,
                    h.HostAddress
                })
                .ToListAsync(ct);

            if (onlineHosts.Count == 0)
            {
                _logger.LogDebug(
                    "Inventory: no online hosts for cluster {ClusterId}; skipping storage/VM scan.",
                    cluster.Id);
                return;
            }

            var apiHost = onlineHosts[0]; // entry node
            var baseUrl = $"https://{apiHost.HostAddress}:8006/api2/json";

            // ---------------- VMs ----------------
            var vmUrl = $"{baseUrl}/cluster/resources?type=vm";
            using (var vmResp = await proxOps.SendWithRefreshAsync(cluster, HttpMethod.Get, vmUrl, null, ct))
            {
                vmResp.EnsureSuccessStatusCode();
                using var vmDoc = JsonDocument.Parse(await vmResp.Content.ReadAsStringAsync(ct));

                var existingVms = await qdb.InventoryVms
                    .Where(v => v.ClusterId == cluster.Id)
                    .ToDictionaryAsync(v => v.VmId, ct);

                var seenVmIds = new HashSet<int>();

                if (vmDoc.RootElement.TryGetProperty("data", out var vmArr) && vmArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in vmArr.EnumerateArray())
                    {
                        if (!el.TryGetProperty("vmid", out var vmidProp) || vmidProp.ValueKind != JsonValueKind.Number)
                            continue;

                        var vmid = vmidProp.GetInt32();
                        seenVmIds.Add(vmid);

                        var node = el.TryGetProperty("node", out var nodeProp) && nodeProp.ValueKind == JsonValueKind.String
                            ? nodeProp.GetString() ?? ""
                            : "";

                        var name = el.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                            ? nameProp.GetString() ?? $"VM {vmid}"
                            : $"VM {vmid}";

                        var type = el.TryGetProperty("type", out var tProp) && tProp.ValueKind == JsonValueKind.String
                            ? tProp.GetString() ?? "qemu"
                            : "qemu";

                        var status = el.TryGetProperty("status", out var sProp) && sProp.ValueKind == JsonValueKind.String
                            ? sProp.GetString() ?? "unknown"
                            : "unknown";

                        if (!existingVms.TryGetValue(vmid, out var vm))
                        {
                            vm = new InventoryVm { ClusterId = cluster.Id, VmId = vmid };
                            qdb.InventoryVms.Add(vm);
                            existingVms[vmid] = vm;
                        }

                        vm.Name = name;
                        vm.NodeName = node;
                        vm.Type = type;
                        vm.Status = status;
                        vm.LastSeenUtc = now;
                    }
                }

                // remove stale VMs
                var staleVms = existingVms.Values.Where(v => !seenVmIds.Contains(v.VmId)).ToList();
                if (staleVms.Count > 0)
                    qdb.InventoryVms.RemoveRange(staleVms);

                await qdb.SaveChangesAsync(ct);
            }

            // ---------------- Storages (cluster view) ----------------
            var storUrl = $"{baseUrl}/cluster/resources?type=storage";
            using var storResp = await proxOps.SendWithRefreshAsync(cluster, HttpMethod.Get, storUrl, null, ct);
            storResp.EnsureSuccessStatusCode();

            var storageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidateStorages = new List<(string StorageId, string Type, string ContentFlags)>();

            using (var storDoc = JsonDocument.Parse(await storResp.Content.ReadAsStringAsync(ct)))
            {
                if (storDoc.RootElement.TryGetProperty("data", out var storArr) && storArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in storArr.EnumerateArray())
                    {
                        var type = el.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                            ? t.GetString() ?? ""
                            : "";

                        var storageId = el.TryGetProperty("storage", out var sid) && sid.ValueKind == JsonValueKind.String
                            ? sid.GetString() ?? ""
                            : "";

                        var content = el.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                            ? c.GetString() ?? ""
                            : "";

                        if (string.IsNullOrWhiteSpace(storageId))
                            continue;

                        // We care about NFS storages that can hold VM images/rootfs
                        var isNfs = type.Equals("nfs", StringComparison.OrdinalIgnoreCase);
                        var isImageCapable =
                            content.Contains("images", StringComparison.OrdinalIgnoreCase) ||
                            content.Contains("rootdir", StringComparison.OrdinalIgnoreCase);

                        if (isNfs && isImageCapable)
                        {
                            storageIds.Add(storageId);
                            candidateStorages.Add((storageId, type, content));
                        }
                    }
                }
            }

            // Fallback: if cluster view returned nothing, use /storage (storage.cfg list)
            if (candidateStorages.Count == 0)
            {
                var cfgUrl = $"{baseUrl}/storage";
                _logger.LogDebug("Inventory: cluster storage list empty; falling back to {Url}", cfgUrl);
                using var cfgResp = await proxOps.SendWithRefreshAsync(cluster, HttpMethod.Get, cfgUrl, null, ct);
                if (cfgResp.IsSuccessStatusCode)
                {
                    using var cfgDoc = JsonDocument.Parse(await cfgResp.Content.ReadAsStringAsync(ct));
                    if (cfgDoc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in arr.EnumerateArray())
                        {
                            var type = el.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                                ? t.GetString() ?? ""
                                : "";
                            if (!type.Equals("nfs", StringComparison.OrdinalIgnoreCase))
                                continue;

                            var storageId = el.TryGetProperty("storage", out var sid) && sid.ValueKind == JsonValueKind.String
                                ? sid.GetString() ?? ""
                                : "";
                            if (string.IsNullOrWhiteSpace(storageId))
                                continue;

                            var content = el.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                                ? c.GetString() ?? ""
                                : "";

                            var isImageCapable =
                                content.Contains("images", StringComparison.OrdinalIgnoreCase) ||
                                content.Contains("rootdir", StringComparison.OrdinalIgnoreCase);

                            if (isImageCapable)
                            {
                                storageIds.Add(storageId);
                                candidateStorages.Add((storageId, type, content));
                            }
                        }
                    }
                }
            }

            // Upsert rows for candidate storages
            var existingStor = await qdb.InventoryStorages
                .Where(s => s.ClusterId == cluster.Id)
                .ToDictionaryAsync(s => s.StorageId, ct);

            var seenStorIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (storageId, type, content) in candidateStorages)
            {
                seenStorIds.Add(storageId);

                if (!existingStor.TryGetValue(storageId, out var s))
                {
                    s = new InventoryStorage { ClusterId = cluster.Id, StorageId = storageId };
                    qdb.InventoryStorages.Add(s);
                    existingStor[storageId] = s;
                }

                s.Type = type;
                s.ContentFlags = content;
                s.IsImageCapable = true;
                s.Shared = true;
                s.LastSeenUtc = now;
                s.LastScanStatus = "ok";
            }

            // remove storages no longer seen
            var staleStor = existingStor.Values.Where(s => !seenStorIds.Contains(s.StorageId)).ToList();
            if (staleStor.Count > 0)
                qdb.InventoryStorages.RemoveRange(staleStor);

            await qdb.SaveChangesAsync(ct);

            // ---------------- Enrich with details (server/export/path/options) ----------------
            foreach (var storageId in seenStorIds)
            {
                try
                {
                    // Primary: cluster storage cfg entry
                    var detUrl = $"{baseUrl}/storage/{Uri.EscapeDataString(storageId)}";
                    using var detResp = await proxOps.SendWithRefreshAsync(cluster, HttpMethod.Get, detUrl, null, ct);

                    if (!existingStor.TryGetValue(storageId, out var s))
                        continue;

                    if (detResp.IsSuccessStatusCode)
                    {
                        using var detDoc = JsonDocument.Parse(await detResp.Content.ReadAsStringAsync(ct));
                        if (detDoc.RootElement.TryGetProperty("data", out var d))
                        {
                            var server = d.TryGetProperty("server", out var srv) && srv.ValueKind == JsonValueKind.String
                                ? (srv.GetString() ?? "").Trim()
                                : s.Server;

                            var export = d.TryGetProperty("export", out var exp) && exp.ValueKind == JsonValueKind.String
                                ? (exp.GetString() ?? "").Trim()
                                : s.Export;

                            // normalize export to start with '/'
                            if (!string.IsNullOrWhiteSpace(export) && !export.StartsWith("/", StringComparison.Ordinal))
                                export = "/" + export;

                            s.Server = string.IsNullOrWhiteSpace(server) ? s.Server : server;
                            s.Export = string.IsNullOrWhiteSpace(export) ? s.Export : export;
                            s.Path = d.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String
                                ? (p.GetString() ?? "").Trim()
                                : s.Path;
                            s.Options = d.TryGetProperty("options", out var opt) && opt.ValueKind == JsonValueKind.String
                                ? (opt.GetString() ?? "").Trim()
                                : s.Options;

                            _logger.LogDebug("Inventory: storage {StorageId} server={Server} export={Export}", storageId, s.Server, s.Export);
                            continue; // enriched from cluster view
                        }
                    }

                    // Fallback: try per-node config (some envs only expose through nodes)
                    var nodeName = string.IsNullOrWhiteSpace(apiHost.Hostname) ? apiHost.HostAddress : apiHost.Hostname!;
                    var nodeCfgUrl = $"{baseUrl}/nodes/{Uri.EscapeDataString(nodeName)}/storage/{Uri.EscapeDataString(storageId)}";
                    using var nodeResp = await proxOps.SendWithRefreshAsync(cluster, HttpMethod.Get, nodeCfgUrl, null, ct);
                    if (nodeResp.IsSuccessStatusCode)
                    {
                        using var nodeDoc = JsonDocument.Parse(await nodeResp.Content.ReadAsStringAsync(ct));
                        if (nodeDoc.RootElement.TryGetProperty("data", out var d))
                        {
                            var server = d.TryGetProperty("server", out var srv) && srv.ValueKind == JsonValueKind.String
                                ? (srv.GetString() ?? "").Trim()
                                : s.Server;

                            var export = d.TryGetProperty("export", out var exp) && exp.ValueKind == JsonValueKind.String
                                ? (exp.GetString() ?? "").Trim()
                                : s.Export;

                            if (!string.IsNullOrWhiteSpace(export) && !export.StartsWith("/", StringComparison.Ordinal))
                                export = "/" + export;

                            s.Server = string.IsNullOrWhiteSpace(server) ? s.Server : server;
                            s.Export = string.IsNullOrWhiteSpace(export) ? s.Export : export;

                            _logger.LogDebug("Inventory: (node) storage {StorageId} server={Server} export={Export}", storageId, s.Server, s.Export);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Inventory: storage detail read failed for cluster {ClusterId}, storage {StorageId}",
                        cluster.Id, storageId);
                }
            }

            await qdb.SaveChangesAsync(ct);

            // ---------------- VM ↔ Storage content mapping ----------------
            await SyncVmDisksForClusterAsync(qdb, cluster, proxOps, ct);
        }

        private static readonly Regex VmIdFromVolidRegex =
            new(@"vm-(\d+)-", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private async Task SyncVmDisksForClusterAsync(
            QueryDbContext qdb,
            ProxmoxCluster cluster,
            IProxmoxOpsService proxOps,
            CancellationToken ct)
        {
            var now = DateTime.UtcNow;

            // Storages we care about (image-capable)
            var storages = await qdb.InventoryStorages
                .AsNoTracking()
                .Where(s => s.ClusterId == cluster.Id && s.IsImageCapable)
                .ToListAsync(ct);

            // Get online hosts from inventory (query DB)
            var onlineHost = await qdb.InventoryHostStatuses
                .AsNoTracking()
                .Where(h => h.ClusterId == cluster.Id && h.IsOnline)
                .Select(h => new { h.Hostname, h.HostAddress })
                .FirstOrDefaultAsync(ct);

            if (!storages.Any() || onlineHost is null)
                return;

            // Use a single online node as the authoritative reader to avoid duplicates
            var nodeName = !string.IsNullOrWhiteSpace(onlineHost.Hostname)
                ? onlineHost.Hostname
                : onlineHost.HostAddress;

            // ✅ SAFEGUARD: only import disks for VMIDs that exist in InventoryVms
            // (storage content can contain orphan folders like images/342 even if VM 342 is gone)
            var validVmIds = await qdb.InventoryVms
                .AsNoTracking()
                .Where(v => v.ClusterId == cluster.Id)
                .Select(v => v.VmId)
                .ToHashSetAsync(ct);

            var unattachedDisks = new List<UnattachedDisk>();

            // Clear old rows for this cluster, then rebuild quickly
            qdb.InventoryVmDisks.RemoveRange(qdb.InventoryVmDisks.Where(d => d.ClusterId == cluster.Id));
            await qdb.SaveChangesAsync(ct);

            // De-dupe keys to respect UNIQUE(ClusterId, VmId, StorageId, VolId)
            var seen = new HashSet<(int VmId, string StorageId, string VolId)>();
            var batch = new List<InventoryVmDisk>();

            foreach (var storage in storages)
            {
                try
                {
                    var url =
                        $"https://{onlineHost.HostAddress}:8006/api2/json/nodes/{Uri.EscapeDataString(nodeName)}/storage/{Uri.EscapeDataString(storage.StorageId)}/content";

                    using var resp = await proxOps.SendWithRefreshAsync(cluster, HttpMethod.Get, url, null, ct);
                    if (!resp.IsSuccessStatusCode) continue;

                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                    if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var item in arr.EnumerateArray())
                    {
                        // Keep only VM/CT images/rootdir
                        if (item.TryGetProperty("content", out var contentProp) &&
                            contentProp.ValueKind == JsonValueKind.String)
                        {
                            var c = contentProp.GetString();
                            if (!string.Equals(c, "images", StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(c, "rootdir", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                        }

                        // vmid from field or fallback to volid parsing
                        int vmid;
                        if (item.TryGetProperty("vmid", out var vmidProp) && vmidProp.ValueKind == JsonValueKind.Number)
                        {
                            vmid = vmidProp.GetInt32();
                        }
                        else if (item.TryGetProperty("volid", out var volidProp) &&
                                 volidProp.ValueKind == JsonValueKind.String)
                        {
                            var volidS = volidProp.GetString() ?? "";
                            var m = VmIdFromVolidRegex.Match(volidS);
                            if (!m.Success || !int.TryParse(m.Groups[1].Value, out vmid))
                                continue;
                        }
                        else
                        {
                            continue;
                        }

                        var volId = item.TryGetProperty("volid", out var vProp) && vProp.ValueKind == JsonValueKind.String
                            ? vProp.GetString() ?? ""
                            : "";
                        // Only VMIDs already in inventory may be imported.
                        if (!validVmIds.Contains(vmid))
                        {
                            unattachedDisks.Add(new UnattachedDisk(vmid, storage.StorageId,
                                string.IsNullOrWhiteSpace(volId) ? "(no volid)" : volId));
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(volId))
                            continue;

                        var key = (vmid, storage.StorageId, volId);
                        if (!seen.Add(key))
                            continue; // duplicate (would violate UNIQUE)

                        batch.Add(new InventoryVmDisk
                        {
                            ClusterId = cluster.Id,
                            VmId = vmid,
                            StorageId = storage.StorageId,
                            VolId = volId,
                            NodeName = nodeName,
                            LastSeenUtc = now
                        });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex,
                        "Inventory: VM disk scan failed for Cluster {Cluster} Storage {Storage} via Node {Node}",
                        cluster.Id, storage.StorageId, nodeName);
                }
            }

            if (batch.Count > 0)
            {
                qdb.InventoryVmDisks.AddRange(batch);
                await qdb.SaveChangesAsync(ct);
            }

            await LogUnattachedDisksAsync(cluster.Id, unattachedDisks, ct);
        }


        // =====================================================================
        // NetApp inventory + mapping + replication
        // =====================================================================

        private async Task SyncNetappVolumesAsync(
            QueryDbContext qdb,
            List<NetappController> controllers,
            INetappVolumeService volumeService,
            CancellationToken ct)
        {
            var now = DateTime.UtcNow;

            // Existing rows keyed by VolumeUuid
            var existing = await qdb.InventoryNetappVolumes
                .ToDictionaryAsync(v => v.VolumeUuid, ct);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var c in controllers)
            {
                List<NetappMountInfo> vols;
                try
                {
                    vols = await volumeService.GetVolumesWithMountInfoAsync(c.Id, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Inventory: NetApp volume list failed for controller {Id}", c.Id);
                    continue;
                }

                // Group by UUID (skip entries without a UUID)
                foreach (var g in vols.Where(v => !string.IsNullOrWhiteSpace(v.Uuid))
                                       .GroupBy(v => v.Uuid!, StringComparer.OrdinalIgnoreCase))
                {
                    var first = g.First();
                    var uuid = g.Key;

                    seen.Add(uuid);

                    // Aggregate distinct IPs from all entries (MountIps is a comma/space/semicolon list)
                    var ips = g.SelectMany(v =>
                                    string.IsNullOrWhiteSpace(v.MountIps)
                                        ? Enumerable.Empty<string>()
                                        : v.MountIps.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                               .Select(s => s.Trim())
                               .Where(s => !string.IsNullOrWhiteSpace(s))
                               .Distinct(StringComparer.OrdinalIgnoreCase)
                               .ToArray();

                    // Prefer a non-empty junction path if any entry has it
                    var junction = g.Select(v => v.JunctionPath)
                                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

                    // Snapshot locking (tri-state)
                    bool? snapshotLocking = null;
                    if (g.Any(v => v.SnapshotLockingEnabled == true))
                        snapshotLocking = true;
                    else if (g.Any(v => v.SnapshotLockingEnabled == false))
                        snapshotLocking = false;

                    if (!existing.TryGetValue(uuid, out var row))
                    {
                        row = new InventoryNetappVolume { VolumeUuid = uuid };
                        qdb.InventoryNetappVolumes.Add(row);
                        existing[uuid] = row;
                    }

                    row.NetappControllerId = c.Id;
                    row.SvmName = first.VserverName ?? string.Empty;
                    row.VolumeName = first.VolumeName ?? string.Empty;
                    row.JunctionPath = string.IsNullOrWhiteSpace(junction) ? null : junction;
                    row.NfsIps = ips.Length > 0 ? string.Join(",", ips) : null;
                    row.SnapshotLockingEnabled = snapshotLocking;
                    row.IsPrimary = c.IsPrimary == true;
                    row.LastSeenUtc = now;
                }
            }

            // Remove volumes not seen anymore
            var stale = existing.Values.Where(v => !seen.Contains(v.VolumeUuid)).ToList();
            if (stale.Count > 0)
                qdb.InventoryNetappVolumes.RemoveRange(stale);

            await qdb.SaveChangesAsync(ct);

        }

        private static string NormalizeExport(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            s = s.Trim();
            if (!s.StartsWith("/", StringComparison.Ordinal)) s = "/" + s;
            return s;
        }

        private async Task MapStoragesToNetappVolumesAsync(QueryDbContext qdb, CancellationToken ct)
        {
            var vols = await qdb.InventoryNetappVolumes.AsNoTracking().ToListAsync(ct);
            var storages = await qdb.InventoryStorages.ToListAsync(ct);

            foreach (var s in storages)
            {
                s.NetappVolumeUuid = null;
                s.MatchQuality = "none";

                if (string.IsNullOrWhiteSpace(s.Server) || string.IsNullOrWhiteSpace(s.Export))
                    continue;

                var exportNorm = NormalizeExport(s.Export);

                var matches = vols.Where(v =>
                    !string.IsNullOrEmpty(v.JunctionPath) &&
                    string.Equals(NormalizeExport(v.JunctionPath), exportNorm, StringComparison.OrdinalIgnoreCase) &&
                    (v.NfsIps ?? "")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim())
                        .Any(ip => ip.Equals(s.Server, StringComparison.OrdinalIgnoreCase))
                ).ToList();

                if (matches.Count == 1)
                {
                    s.NetappVolumeUuid = matches[0].VolumeUuid;
                    s.MatchQuality = "exact";
                }
                else if (matches.Count > 1)
                {
                    s.MatchQuality = "ambiguous";
                }
            }

            await qdb.SaveChangesAsync(ct);
        }

        private async Task SyncNetappVolumesSelectedAsync(
      QueryDbContext qdb,
      List<NetappController> controllers,
      INetappVolumeService volumeService,
      IDictionary<int, HashSet<string>> selectedByController,
      CancellationToken ct)
        {
            var now = DateTime.UtcNow;

            // Existing rows keyed by VolumeUuid
            var existing = await qdb.InventoryNetappVolumes
                .ToDictionaryAsync(v => v.VolumeUuid, ct);

            // Track what we actually observed per controller (for safe pruning)
            var seenByController = new Dictionary<int, HashSet<string>>();

            foreach (var c in controllers)
            {
                ct.ThrowIfCancellationRequested();

                if (!selectedByController.TryGetValue(c.Id, out var uuids) || uuids.Count == 0)
                    continue;

                var seenForThisController = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                seenByController[c.Id] = seenForThisController;

                // Process each selected UUID (distinct, trimmed)
                foreach (var rawUuid in uuids)
                {
                    ct.ThrowIfCancellationRequested();

                    var uuid = (rawUuid ?? string.Empty).Trim();
                    if (uuid.Length == 0) continue;

                    List<NetappMountInfo> infos;
                    try
                    {
                        infos = await volumeService.GetVolumesWithMountInfoByUuidAsync(c.Id, uuid, ct);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Inventory: mount info fetch failed for controller {Ctl} uuid {Uuid}", c.Id, uuid);
                        continue;
                    }

                    if (infos is null || infos.Count == 0)
                        continue;

                    // Group by UUID (usually a single group)
                    foreach (var g in infos
                                 .Where(v => !string.IsNullOrWhiteSpace(v.Uuid))
                                 .GroupBy(v => v.Uuid!, StringComparer.OrdinalIgnoreCase))
                    {
                        var first = g.First();
                        var keyUuid = g.Key;

                        seenForThisController.Add(keyUuid);

                        // Gather distinct IPs across entries (MountIps may be comma/space/semicolon separated)
                        var ips = g.SelectMany(v =>
                                        string.IsNullOrWhiteSpace(v.MountIps)
                                            ? Enumerable.Empty<string>()
                                            : v.MountIps.Split(new[] { ',', ';', ' ' },
                                                StringSplitOptions.RemoveEmptyEntries))
                                   .Select(s => s.Trim())
                                   .Where(s => !string.IsNullOrWhiteSpace(s))
                                   .Distinct(StringComparer.OrdinalIgnoreCase)
                                   .ToArray();

                        // Prefer a non-empty junction path
                        var junction = g.Select(v => v.JunctionPath)
                                        .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

                        // Snapshot locking (tri-state)
                        bool? snapLock = null;
                        if (g.Any(v => v.SnapshotLockingEnabled == true)) snapLock = true;
                        else if (g.Any(v => v.SnapshotLockingEnabled == false)) snapLock = false;

                        if (!existing.TryGetValue(keyUuid, out var row))
                        {
                            row = new InventoryNetappVolume { VolumeUuid = keyUuid };
                            qdb.InventoryNetappVolumes.Add(row);
                            existing[keyUuid] = row;
                        }

                        row.NetappControllerId = c.Id;
                        row.SvmName = first.VserverName ?? string.Empty;
                        row.VolumeName = first.VolumeName ?? string.Empty;
                        row.JunctionPath = string.IsNullOrWhiteSpace(junction) ? null : junction;
                        row.NfsIps = ips.Length > 0 ? string.Join(",", ips) : null;
                        row.SnapshotLockingEnabled = snapLock;
                        row.IsPrimary = c.IsPrimary == true;
                        row.LastSeenUtc = now;
                    }
                }
            }

            // Prune only rows for controllers we processed where the UUID wasn't seen
            if (seenByController.Count > 0)
            {
                var stale = existing.Values
                    .Where(v =>
                        v.NetappControllerId != 0 &&
                        seenByController.TryGetValue(v.NetappControllerId, out var seenSet) &&
                        !seenSet.Contains(v.VolumeUuid))
                    .ToList();

                if (stale.Count > 0)
                    qdb.InventoryNetappVolumes.RemoveRange(stale);
            }

            await qdb.SaveChangesAsync(ct);

        }



        private async Task SyncVolumeReplicationAsync(
     QueryDbContext qdb,
     List<SnapMirrorRelation> relations,
     CancellationToken ct)
        {
            var now = DateTime.UtcNow;

            // Rebuild (small table)
            qdb.InventoryVolumeReplications.RemoveRange(qdb.InventoryVolumeReplications);
            await qdb.SaveChangesAsync(ct);

            var inventoryVolumes = await qdb.InventoryNetappVolumes
                .AsNoTracking()
                .Where(v =>
                    v.NetappControllerId != 0 &&
                    !string.IsNullOrWhiteSpace(v.VolumeName) &&
                    !string.IsNullOrWhiteSpace(v.VolumeUuid))
                .ToListAsync(ct);

            var volsByControllerAndName = inventoryVolumes
                .GroupBy(v => MakeControllerVolumeKey(v.NetappControllerId, v.VolumeName))
                .ToDictionary(
                    g => g.Key,
                    g => g.ToList(),
                    StringComparer.OrdinalIgnoreCase);

            var addedPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var r in relations)
            {
                if (r.SourceControllerId == 0 || r.DestinationControllerId == 0)
                    continue;

                if (string.IsNullOrWhiteSpace(r.SourceVolume) || string.IsNullOrWhiteSpace(r.DestinationVolume))
                    continue;

                var srcKey = MakeControllerVolumeKey(r.SourceControllerId, r.SourceVolume);
                var dstKey = MakeControllerVolumeKey(r.DestinationControllerId, r.DestinationVolume);

                if (!volsByControllerAndName.TryGetValue(srcKey, out var srcList))
                    continue;

                if (!volsByControllerAndName.TryGetValue(dstKey, out var dstList))
                    continue;

                foreach (var src in srcList)
                {
                    foreach (var dst in dstList)
                    {
                        var pairKey = $"{src.VolumeUuid}|{dst.VolumeUuid}";
                        if (!addedPairs.Add(pairKey))
                            continue;

                        qdb.InventoryVolumeReplications.Add(new InventoryVolumeReplication
                        {
                            PrimaryVolumeUuid = src.VolumeUuid,
                            SecondaryVolumeUuid = dst.VolumeUuid,
                            LastSeenUtc = now
                        });
                    }
                }
            }

            await qdb.SaveChangesAsync(ct);
        }

        private static async Task UpsertMetadataAsync(
            QueryDbContext qdb,
            string key,
            string value,
            CancellationToken ct)
        {
            var meta = await qdb.InventoryMetadata.FindAsync(new object[] { key }, ct);
            if (meta == null)
            {
                qdb.InventoryMetadata.Add(new InventoryMetadata { Key = key, Value = value });
            }
            else
            {
                meta.Value = value;
            }
            await qdb.SaveChangesAsync(ct);
        }

        private async Task RefreshSnapMirrorStateAsync(CancellationToken ct)
        {
            await _snapMirrorRefresh.WaitAsync(ct);
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var snapMirror = scope.ServiceProvider.GetRequiredService<INetappSnapmirrorService>();
                var refreshed = await snapMirror.SyncSnapMirrorRelationsAsync(ct);
                if (refreshed.Count > 0)
                {
                    await using var qdb = await _qdbf.CreateAsync(ct);
                    foreach (var (controllerId, observedUtc) in refreshed)
                        await UpsertMetadataAsync(qdb, NetappSnapmirrorService.RelationshipRefreshKey(controllerId),
                            observedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ct);
                }
                await EnsureSnapMirrorPoliciesAsync(ct);
            }
            finally
            {
                _snapMirrorRefresh.Release();
            }
        }

        private static string NormalizeVolumeName(string? volumeName)
        {
            return string.IsNullOrWhiteSpace(volumeName)
                ? string.Empty
                : volumeName.Trim();
        }

        private static string MakeControllerVolumeKey(int controllerId, string? volumeName)
        {
            return $"{controllerId}|{NormalizeVolumeName(volumeName)}";
        }

        // =====================================================================
        // JobSnapKey helpers (unchanged)
        // =====================================================================

        private readonly struct JobSnapKey
        {
            public int JobId { get; }
            public string SnapshotName { get; }

            public JobSnapKey(int jobId, string snapshotName)
            {
                JobId = jobId;
                SnapshotName = snapshotName;
            }

            public override bool Equals(object? obj)
            {
                if (obj is not JobSnapKey other) return false;
                return JobId == other.JobId
                    && string.Equals(SnapshotName, other.SnapshotName, StringComparison.OrdinalIgnoreCase);
            }

            public override int GetHashCode()
                => HashCode.Combine(JobId, SnapshotName?.ToLowerInvariant());
        }

        private sealed class JobSnapKeyComparer : IEqualityComparer<JobSnapKey>
        {
            public bool Equals(JobSnapKey x, JobSnapKey y)
                => x.JobId == y.JobId
                && string.Equals(x.SnapshotName, y.SnapshotName, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode(JobSnapKey obj)
                => HashCode.Combine(obj.JobId, obj.SnapshotName?.ToLowerInvariant());
        }
    }
}
