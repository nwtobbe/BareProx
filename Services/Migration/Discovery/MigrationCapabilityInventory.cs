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
using System.Security.Cryptography;
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative.Storage;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

/// <summary>Stores reusable migration capability observations in QueryDB.</summary>
public sealed class MigrationCapabilityInventory(IQueryDbFactory queryDb,
    IDbContextFactory<ApplicationDbContext> infrastructure, IServiceScopeFactory scopes,
    ILogger<MigrationCapabilityInventory> logger)
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(2);
    private static readonly TimeSpan FailureRetry = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ExplicitRefreshReuse = TimeSpan.FromSeconds(15);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> refreshLocks = new();
    private readonly ConcurrentDictionary<string, DateTime> failedUntil = new();
    private sealed record Observation<T>(DateTime ObservedUtc, T Value);

    internal Task<ClusterCpuRecommendation> GetCpuAsync(
        int clusterId, string targetIdentity, Func<CancellationToken, Task<ClusterCpuRecommendation>> discover,
        CancellationToken ct, bool refresh = false) =>
        ReadOrRefreshAsync(Key("Cpu", clusterId, targetIdentity), discover, ct, refresh);

    internal Task<string> GetQ35Async(int clusterId, string targetIdentity,
        Func<CancellationToken, Task<string>> discover, CancellationToken ct, bool refresh = false) =>
        ReadOrRefreshAsync(Key("Q35", clusterId, targetIdentity), discover, ct, refresh);

    internal Task<bool> GetHaAsync(int clusterId, string targetIdentity,
        Func<CancellationToken, Task<bool>> discover, CancellationToken ct, bool refresh = false) =>
        ReadOrRefreshAsync(Key("HA", clusterId, targetIdentity), discover, ct, refresh);

    internal async Task<bool> GetOntapCloneSupportAsync(int controllerId, Guid volumeUuid,
        CancellationToken ct, bool refresh = false)
    {
        await using var db = await infrastructure.CreateDbContextAsync(ct);
        var controller = await db.NetappControllers.AsNoTracking()
            .Where(x => x.Id == controllerId).Select(x => new { x.IpAddress, x.Hostname })
            .SingleOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("The configured ONTAP controller is unavailable.");
        var identity = Identity(new { controller.IpAddress, controller.Hostname });
        return await ReadOrRefreshAsync(Key("OntapClone", controllerId, $"{volumeUuid:D}:{identity}"),
            async token =>
            {
                await using var scope = scopes.CreateAsyncScope();
                var sessions = scope.ServiceProvider.GetRequiredService<NativeOntapControllerSessionFactory>();
                using var ontap = await sessions.OpenAsync(controllerId, token);
                return await NativeOntapControllerSessionFactory.IsCloneCompatibleVolumeAsync(ontap, volumeUuid, token);
            }, ct, refresh);
    }

    internal static string Identity<T>(T identity) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)));

    internal Task<NetworkOptions> GetNetworkAsync(int clusterId, string targetIdentity,
        Func<CancellationToken, Task<NetworkOptions>> discover, CancellationToken ct, bool refresh = false) =>
        ReadOrRefreshAsync(Key("Network", clusterId, targetIdentity), discover, ct, refresh);

    internal Task<IsoOption[]> GetVirtioIsosAsync(int clusterId, string targetIdentity,
        Func<CancellationToken, Task<IsoOption[]>> discover, CancellationToken ct, bool refresh = false) =>
        ReadOrRefreshAsync(Key("Virtio", clusterId, targetIdentity), discover, ct, refresh);

    internal static int CpuTier(string? model) => model switch
    {
        "x86-64-v2-AES" => 2,
        "x86-64-v3" => 3,
        "x86-64-v4" => 4,
        _ => 0
    };

    internal sealed record NetworkOptions(BridgeOption[] Bridges, VlanOption[] Vlans);

    private static string Key(string capability, int id, string identity) =>
        FormattableString.Invariant($"MigrationCapabilities:v1:{capability}:{id}:{identity}");

    private async Task<T> ReadOrRefreshAsync<T>(string key,
        Func<CancellationToken, Task<T>> discover, CancellationToken ct, bool refresh)
    {
        bool Usable(Observation<T>? saved)
        {
            if (saved is null || saved.Value is null) return false;
            var age = DateTime.UtcNow - saved.ObservedUtc;
            return age >= TimeSpan.Zero && age < (refresh ? ExplicitRefreshReuse : RefreshInterval);
        }
        var saved = await ReadAsync<T>(key, ct);
        if (Usable(saved)) return saved!.Value;

        var gate = refreshLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            saved = await ReadAsync<T>(key, ct);
            if (Usable(saved))
                return saved!.Value;
            if (failedUntil.TryGetValue(key, out var retryAt) && retryAt > DateTime.UtcNow)
                throw new InvalidOperationException("The migration capability is temporarily unavailable.");

            // Keep the deadline local to the refresh and never hold a DB
            // transaction while Proxmox or ONTAP is being queried.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            var startedUtc = DateTime.UtcNow;
            var observed = await discover(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            await using var db = await queryDb.CreateAsync(ct);
            var stamp = startedUtc.Ticks.ToString("D19", System.Globalization.CultureInfo.InvariantCulture);
            var payload = stamp + "|" + JsonSerializer.Serialize(observed);
            // The fixed-width observation time keeps an older probe from
            // overwriting a more recent result from another BareProx process.
            var written = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "InventoryMetadata" ("Key", "Value") VALUES ({key}, {payload})
                ON CONFLICT ("Key") DO UPDATE SET "Value" = excluded."Value"
                WHERE "InventoryMetadata"."Value" IS NULL OR substr("InventoryMetadata"."Value", 20, 1) <> '|'
                    OR substr("InventoryMetadata"."Value", 1, 19) <= {stamp};
                """, ct);
            failedUntil.TryRemove(key, out _);
            if (written == 0 && await ReadAsync<T>(key, ct) is { } latest)
                return latest.Value;
            return observed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            failedUntil[key] = DateTime.UtcNow + FailureRetry;
            logger.LogDebug("Migration capability refresh failed ({ErrorType}).", error.GetType().Name);
            throw;
        }
        finally { gate.Release(); }
    }

    private async Task<Observation<T>?> ReadAsync<T>(string key, CancellationToken ct)
    {
        await using var db = await queryDb.CreateAsync(ct);
        var raw = await db.InventoryMetadata.AsNoTracking()
            .Where(x => x.Key == key).Select(x => x.Value).SingleOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(raw) || raw.Length <= 20 || raw[19] != '|' ||
            !long.TryParse(raw.AsSpan(0, 19), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out long stamp) ||
            stamp < DateTime.MinValue.Ticks || stamp > DateTime.MaxValue.Ticks ||
            stamp > DateTime.UtcNow.AddMinutes(1).Ticks)
            return null;
        try
        {
            var value = JsonSerializer.Deserialize<T>(raw[20..]);
            return value is null ? null : new Observation<T>(new DateTime(stamp, DateTimeKind.Utc), value);
        }
        catch (JsonException) { return null; }
    }
}
