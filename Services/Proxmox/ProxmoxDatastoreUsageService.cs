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

using System.Text.Json;
using BareProx.Data;
using BareProx.Services.Proxmox.Ops;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Proxmox;

public sealed record DatastoreUsage(int ClusterId, string ClusterName, string Storage,
    long? UsedBytes, long? TotalBytes, bool Unavailable);

public sealed record HostStorageCounts(int Active, int Enabled);
public sealed record DatastoreUsageResult(IReadOnlyList<DatastoreUsage> Storages,
    IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<(int ClusterId, int HostId), HostStorageCounts> HostStorageCounts);

public sealed record ProxmoxDatastoreUsageSnapshot(DatastoreUsageResult Result, DateTimeOffset SampledAtUtc);

public sealed class ProxmoxDatastoreUsageCache
{
    private ProxmoxDatastoreUsageSnapshot? _snapshot;
    public ProxmoxDatastoreUsageSnapshot? Current => Volatile.Read(ref _snapshot);
    public void Update(DatastoreUsageResult result) =>
        Volatile.Write(ref _snapshot, new ProxmoxDatastoreUsageSnapshot(result, DateTimeOffset.UtcNow));
}

public sealed class ProxmoxDatastoreUsageService(
    IDbFactory dbFactory, IQueryDbFactory queryFactory, IProxmoxOpsService ops,
    ILogger<ProxmoxDatastoreUsageService> logger)
{
    public async Task<DatastoreUsageResult> ReadAsync(CancellationToken ct)
    {
        await using var query = await queryFactory.CreateAsync(ct);
        var inventory = await query.InventoryStorages.AsNoTracking()
            .Where(s => s.Type == "nfs" && s.Shared && s.IsImageCapable && s.LastScanStatus == "ok")
            .Select(s => new { s.ClusterId, s.StorageId })
            .ToListAsync(ct);
        var allowed = inventory.ToLookup(s => s.ClusterId, s => s.StorageId);
        // The cluster collector refreshes this every 10 seconds. Only nodes
        // confirmed online (including HA maintenance) are eligible for metrics.
        var hostAvailability = await query.InventoryHostStatuses.AsNoTracking()
            .Select(h => new { h.ClusterId, h.HostId, h.IsOnline, h.LastStatus, h.LastCheckedUtc })
            .ToDictionaryAsync(h => (h.ClusterId, h.HostId), ct);

        await using var db = await dbFactory.CreateAsync(ct);
        var clusters = await db.ProxmoxClusters.AsNoTracking().Include(c => c.Hosts).ToListAsync(ct);
        var storages = new List<DatastoreUsage>();
        var warnings = new List<string>();
        var hostStorageCounts = new System.Collections.Concurrent.ConcurrentDictionary<
            (int ClusterId, int HostId), HostStorageCounts>();

        using var limit = new SemaphoreSlim(8);
        foreach (var cluster in clusters.OrderBy(c => c.Name))
        {
            var ids = allowed[cluster.Id].ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (ids.Count == 0)
                continue;

            var failedNodes = new System.Collections.Concurrent.ConcurrentBag<string>();
            var reports = await Task.WhenAll(cluster.Hosts.Select(async host =>
            {
                var node = string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname;
                var now = DateTime.UtcNow;
                if (!hostAvailability.TryGetValue((cluster.Id, host.Id), out var observed) ||
                    !observed.IsOnline ||
                    observed.LastStatus is not ("online" or "maintenance" or "maintenance-requested") ||
                    observed.LastCheckedUtc > now ||
                    now - observed.LastCheckedUtc > TimeSpan.FromSeconds(45))
                {
                    var reason = observed is null ? "status not confirmed" :
                        !observed.IsOnline ? "reported offline" :
                        "online status not confirmed recently";
                    failedNodes.Add(node + " (" + reason + ")");
                    return (List<NodeStorage>?)null;
                }
                await limit.WaitAsync(ct);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    var url = $"https://{host.HostAddress}:8006/api2/json/nodes/{Uri.EscapeDataString(node)}/storage";
                    using var response = await ops.SendWithRefreshAsync(cluster, HttpMethod.Get, url, null, timeout.Token);
                    response.EnsureSuccessStatusCode();
                    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                    var rows = new List<NodeStorage>();
                    int enabledCount = 0, activeCount = 0;
                    foreach (var item in json.RootElement.GetProperty("data").EnumerateArray())
                    {
                        var enabled = ReadFlag(item, "enabled", true);
                        if (enabled)
                        {
                            enabledCount++;
                            if (ReadFlag(item, "active")) activeCount++;
                        }
                        var id = ReadText(item, "storage");
                        if (!ids.Contains(id) || !ReadFlag(item, "shared") ||
                            !string.Equals(ReadText(item, "type"), "nfs", StringComparison.OrdinalIgnoreCase))
                            continue;

                        rows.Add(new NodeStorage(id, ReadFlag(item, "active"),
                            ReadFlag(item, "enabled", true), ReadBytes(item, "used"), ReadBytes(item, "total")));
                    }
                    hostStorageCounts[(cluster.Id, host.Id)] = new HostStorageCounts(activeCount, enabledCount);
                    return rows;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (OperationCanceledException)
                {
                    failedNodes.Add(node + " (request timed out)");
                    logger.LogDebug("Datastore usage poll timed out for cluster {ClusterId}, node {Node}",
                        cluster.Id, node);
                    return null;
                }
                catch (Exception ex)
                {
                    failedNodes.Add(node + " (API unavailable)");
                    logger.LogDebug("Could not read datastore usage for cluster {ClusterId}, node {Node}: {ErrorType}",
                        cluster.Id, node, ex.GetType().Name);
                    return null;
                }
                finally { limit.Release(); }
            }));

            if (reports.Any(r => r is null))
                warnings.Add($"{cluster.Name}: datastore usage is partial; " +
                    string.Join(", ", failedNodes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)));

            var byStorage = reports.OfType<List<NodeStorage>>().SelectMany(r => r)
                .ToLookup(s => s.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids.OrderBy(id => id, StringComparer.OrdinalIgnoreCase))
            {
                var rows = byStorage[id];
                var usage = rows.Where(s => s.Enabled && s.Active && s.Used >= 0 && s.Total > 0)
                    .OrderByDescending(s => s.Total).ThenByDescending(s => s.Used).FirstOrDefault();
                // A partial poll cannot establish cluster-wide unavailability.
                var unavailable = reports.All(r => r is not null) &&
                    rows.Any(s => s.Enabled) && rows.All(s => !s.Active);
                storages.Add(new DatastoreUsage(cluster.Id, cluster.Name, id, usage?.Used, usage?.Total, unavailable));
            }
        }

        return new DatastoreUsageResult(storages, warnings, hostStorageCounts);
    }

    private static string ReadText(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;

    private static long ReadBytes(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var bytes) ? bytes : -1;

    internal static bool ReadFlag(JsonElement item, string key, bool fallback = false) =>
        item.TryGetProperty(key, out var value) ? value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => value.TryGetInt32(out var number) && number == 1,
            JsonValueKind.String => value.GetString() == "1",
            _ => false
        } : fallback;

    private sealed record NodeStorage(string Id, bool Active, bool Enabled, long Used, long Total);
}
