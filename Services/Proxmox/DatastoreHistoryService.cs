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

using BareProx.Data;
using BareProx.Services.Notifications;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Proxmox;

public enum DatastoreResolution { Hour = 0, Day = 1, Week = 2, Month = 3, Year = 4 }

public sealed class DatastoreHistoryService(
    IQueryDbFactory queryFactory, ProxmoxDatastoreUsageService usage, SystemAlertService alerts,
    ProxmoxDatastoreUsageCache cache)
{
    private static readonly DatastoreResolution[] Resolutions = Enum.GetValues<DatastoreResolution>();

    public async Task CollectAsync(CancellationToken ct)
    {
        var reading = await usage.ReadAsync(ct);
        cache.Update(reading);
        var now = DateTimeOffset.UtcNow;
        var measuredAt = now.ToUnixTimeSeconds();
        await using (var query = await queryFactory.CreateAsync(ct))
        await using (var transaction = await query.Database.BeginTransactionAsync(ct))
        {
            foreach (var resolution in Resolutions)
            {
                var bucket = StartOfBucket(resolution, now).ToUnixTimeSeconds();
                foreach (var storage in reading.Storages)
                {
                    if (storage.UsedBytes is not long used || storage.TotalBytes is not long total)
                        continue;

                    // Keep the last actual observation in each UTC period. The UPSERT is atomic
                    // across restarts and cannot replace a newer reading with an older one.
                    await query.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO DatastoreUsageSamples
                            (ClusterId, StorageId, Resolution, BucketStart, MeasuredAt, UsedBytes, TotalBytes)
                        VALUES ({storage.ClusterId}, {storage.Storage}, {(int)resolution}, {bucket}, {measuredAt}, {used}, {total})
                        ON CONFLICT (ClusterId, StorageId, Resolution, BucketStart) DO UPDATE SET
                            MeasuredAt = excluded.MeasuredAt,
                            UsedBytes = excluded.UsedBytes,
                            TotalBytes = excluded.TotalBytes
                        WHERE excluded.MeasuredAt > DatastoreUsageSamples.MeasuredAt
                        """, ct);
                }
                var cutoff = FirstRetainedBucket(resolution, now);
                await query.DatastoreUsageSamples.Where(s => s.Resolution == (int)resolution &&
                    s.BucketStart < cutoff).ExecuteDeleteAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }

        foreach (var storage in reading.Storages)
        {
            var key = $"proxmox-storage:{storage.ClusterId}:{storage.Storage}";
            var name = $"{storage.ClusterName} / {storage.Storage}";
            if (storage.Unavailable)
                alerts.Observe(key, AlertSeverity.Error, "Proxmox datastore unavailable",
                    $"{name} is inactive on every responding node.", SystemAlertTopics.StorageUnavailable);
            else if (storage.UsedBytes is long used && storage.TotalBytes is long total)
            {
                var percent = 100.0 * used / total;
                if (percent > SystemAlertService.CapacityWarningPercent)
                    alerts.Observe(key, AlertSeverity.Warning, "Proxmox datastore capacity warning",
                        $"{name} is {percent:F1}% used.", SystemAlertTopics.StorageCapacity);
                else
                    alerts.Clear(key);
            }
        }
    }

    public static long FirstRetainedBucket(DatastoreResolution resolution, DateTimeOffset utc)
    {
        var bucket = StartOfBucket(resolution, utc);
        return (resolution switch
        {
            DatastoreResolution.Hour => bucket.AddHours(-167),
            DatastoreResolution.Day => bucket.AddDays(-89),
            DatastoreResolution.Week => bucket.AddDays(-51 * 7),
            DatastoreResolution.Month => bucket.AddMonths(-59),
            DatastoreResolution.Year => bucket.AddYears(-9),
            _ => throw new ArgumentOutOfRangeException(nameof(resolution))
        }).ToUnixTimeSeconds();
    }

    private static DateTimeOffset StartOfBucket(DatastoreResolution resolution, DateTimeOffset utc)
    {
        var day = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero);
        return resolution switch
        {
            DatastoreResolution.Hour => day.AddHours(utc.Hour),
            DatastoreResolution.Day => day,
            DatastoreResolution.Week => day.AddDays(-(((int)day.DayOfWeek + 6) % 7)),
            DatastoreResolution.Month => day.AddDays(1 - day.Day),
            DatastoreResolution.Year => day.AddDays(1 - day.DayOfYear),
            _ => throw new ArgumentOutOfRangeException(nameof(resolution))
        };
    }
}
