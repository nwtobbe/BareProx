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
using System.Data;
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Proxmox.Ops;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

internal sealed class MigrationMacInventoryWorker(IServiceScopeFactory scopes,
    ILogger<MigrationMacInventoryWorker> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(12);
    private static readonly TimeSpan FailureRetry = TimeSpan.FromMinutes(30);
    private readonly Dictionary<int, DateTime> lastAttempt = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        // Poll local settings so new targets are discovered promptly. Proxmox
        // reads happen only when that cluster is due for a full inventory.
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                try { await RefreshDueClustersAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    logger.LogWarning("Could not read migration targets for the Proxmox MAC inventory ({ErrorType}).",
                        error.GetType().Name);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RefreshDueClustersAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (services.GetRequiredService<MigrationStoreRoutingState>().IsUnavailable ||
            services.GetRequiredService<MigrationStoreDbContext>().Db is not MigrationDbContext db)
            return;

        var targets = await db.Set<MigrationSelection>().AsNoTracking()
            .Where(x => x.ClusterId > 0 && x.ProxmoxHostId > 0)
            .Select(x => new { x.ClusterId, x.ProxmoxHostId })
            .Distinct().OrderBy(x => x.ProxmoxHostId).ToArrayAsync(ct);
        var refreshes = await db.Set<MigrationMacInventoryRefresh>().AsNoTracking()
            .ToDictionaryAsync(x => x.ClusterId, x => x.ScannedUtc, ct);

        foreach (var clusterTargets in targets.GroupBy(x => x.ClusterId))
        {
            var scanStarted = DateTime.UtcNow;
            if (refreshes.TryGetValue(clusterTargets.Key, out var refreshed) && scanStarted - refreshed < RefreshInterval ||
                lastAttempt.TryGetValue(clusterTargets.Key, out var attempted) && scanStarted - attempted < FailureRetry)
                continue;

            lastAttempt[clusterTargets.Key] = scanStarted;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(8));
            var token = deadline.Token;
            try
            {
                var infrastructure = services.GetRequiredService<ApplicationDbContext>();
                var cluster = await infrastructure.ProxmoxClusters.AsNoTracking().Include(x => x.Hosts)
                    .SingleOrDefaultAsync(x => x.Id == clusterTargets.Key, token);
                var host = cluster?.Hosts.FirstOrDefault(candidate =>
                    clusterTargets.Any(target => target.ProxmoxHostId == candidate.Id));
                if (cluster is null || host is null)
                    continue;

                // Only retire a claim that was settled before this scan; a
                // concurrent completion or removal must wait for the next one.
                var settled = await db.Set<MigrationMacReservation>().AsNoTracking()
                    .Where(x => x.ClusterId == cluster.Id && !db.Set<MigrationQueueItem>().Any(item =>
                        item.Id == x.QueueItemId && item.Status != "Done" && item.Status != "Completed"))
                    .ToArrayAsync(token);
                var ops = services.GetRequiredService<IProxmoxOpsService>();
                var addresses = await ReadClusterAsync(ops, cluster, host, token);
                await PublishAsync(db, cluster.Id, scanStarted, addresses, settled, token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogWarning("The Proxmox MAC inventory refresh for cluster {ClusterId} failed ({ErrorType}); the previous inventory remains available.",
                    clusterTargets.Key, error.GetType().Name);
            }
            finally { db.ChangeTracker.Clear(); }
        }
    }

    private static async Task<HashSet<string>> ReadClusterAsync(IProxmoxOpsService ops,
        ProxmoxCluster cluster, ProxmoxHost host, CancellationToken ct)
    {
        var endpoint = $"https://{host.HostAddress}:8006/api2/json";
        using var guests = await ReadAsync("cluster/resources?type=vm", ct);
        var addresses = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(guests.RootElement.GetProperty("data").EnumerateArray().ToArray(),
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (guest, token) =>
            {
                var kind = guest.GetProperty("type").GetString();
                if (kind is not ("qemu" or "lxc"))
                    return;
                var node = guest.GetProperty("node").GetString();
                var vmid = guest.GetProperty("vmid").GetInt32();
                if (string.IsNullOrWhiteSpace(node) || vmid <= 0)
                    throw new InvalidDataException("Proxmox returned an incomplete guest identity.");

                // The pending endpoint includes both applied and staged
                // configuration, including stopped guests.
                using var config = await ReadAsync($"nodes/{Uri.EscapeDataString(node)}/{kind}/{vmid}/pending", token);
                foreach (var option in config.RootElement.GetProperty("data").EnumerateArray())
                {
                    var key = option.GetProperty("key").GetString();
                    if (key is null || key.Length <= 3 || !key.StartsWith("net", StringComparison.Ordinal) ||
                        !key[3..].All(char.IsAsciiDigit))
                        continue;
                    ReadNic(option, "value");
                    ReadNic(option, "pending");
                }
            });
        return addresses.Keys.ToHashSet(StringComparer.Ordinal);

        async Task<JsonDocument> ReadAsync(string path, CancellationToken token)
        {
            using var response = await ops.SendWithRefreshAsync(cluster, HttpMethod.Get,
                $"{endpoint}/{path}", null, token);
            response.EnsureSuccessStatusCode();
            using var body = await response.Content.ReadAsStreamAsync(token);
            return await JsonDocument.ParseAsync(body, cancellationToken: token);
        }

        void ReadNic(JsonElement option, string name)
        {
            if (!option.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
                return;
            var text = value.GetString() ?? string.Empty;
            foreach (var property in text.Split(','))
            {
                // QEMU has model=MAC or macaddr=MAC. LXC has hwaddr=MAC.
                int delimiter = property.IndexOf('=');
                if (delimiter >= 0 && MigrationMacAddresses.Normalize(property[(delimiter + 1)..]) is string mac)
                    addresses.TryAdd(mac, 0);
            }
        }
    }

    private static async Task PublishAsync(MigrationDbContext db, int clusterId, DateTime scanStarted,
        HashSet<string> addresses, MigrationMacReservation[] settled, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (!await db.Set<MigrationSelection>().AnyAsync(x => x.ClusterId == clusterId, ct))
            return;
        var refreshes = db.Set<MigrationMacInventoryRefresh>();
        var refresh = await refreshes.SingleOrDefaultAsync(x => x.ClusterId == clusterId, ct);
        if (refresh is not null && refresh.ScannedUtc >= scanStarted)
            return;

        var inventory = db.Set<MigrationMacInventoryEntry>();
        await inventory.Where(x => x.ClusterId == clusterId).ExecuteDeleteAsync(ct);
        inventory.AddRange(addresses.Select(mac => new MigrationMacInventoryEntry { ClusterId = clusterId, Mac = mac }));
        if (refresh is null)
            refreshes.Add(new MigrationMacInventoryRefresh { ClusterId = clusterId, ScannedUtc = scanStarted });
        else
            refresh.ScannedUtc = scanStarted;

        foreach (var reservation in settled)
        {
            var status = await db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.Id == reservation.QueueItemId).Select(x => x.Status).SingleOrDefaultAsync(ct);
            if (status is null || (status is "Done" or "Completed") && addresses.Contains(reservation.Mac))
                await db.Set<MigrationMacReservation>()
                    .Where(x => x.ClusterId == clusterId && x.Mac == reservation.Mac &&
                        x.QueueItemId == reservation.QueueItemId).ExecuteDeleteAsync(ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
