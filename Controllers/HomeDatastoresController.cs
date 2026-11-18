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
using BareProx.Services.Proxmox;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Controllers;

[Authorize]
[Route("Home/Datastores")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HomeDatastoresController(
    ProxmoxDatastoreUsageCache cache, IQueryDbFactory queryFactory, IDbFactory dbFactory) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        // Browser navigation never starts Proxmox HTTP requests.
        if (ct.IsCancellationRequested) return StatusCode(499);
        var sample = cache.Current;
        var reading = sample?.Result;
        var warnings = reading?.Warnings.ToList() ?? new List<string>
        {
            "Waiting for background datastore collection."
        };
        if (sample is not null && DateTimeOffset.UtcNow - sample.SampledAtUtc > TimeSpan.FromMinutes(5))
            warnings.Add("Datastore usage sample is stale; background collection has not refreshed it.");
        return Ok(new
        {
            storages = (reading?.Storages ?? Array.Empty<DatastoreUsage>()).Select(s => new
            {
                s.ClusterId,
                s.Storage,
                s.UsedBytes,
                s.TotalBytes,
                s.Unavailable,
                cluster = s.ClusterName,
                node = "Shared",
                type = "nfs",
                percentUsed = s.UsedBytes is long used && s.TotalBytes is long total
                    ? Math.Round(100.0 * used / total, 1) : (double?)null
            }),
            warnings,
            sampledAtUtc = sample?.SampledAtUtc
        });
    }

    [HttpGet("History")]
    public async Task<IActionResult> History(int clusterId, string? storage, string? period, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return StatusCode(499);
        // User-initiated history switches abort prior reads. Avoid surfacing
        // first-chance EF cancellation from a read-only query on navigation.
        var readToken = CancellationToken.None;
        var resolution = period switch
        {
            "hour" => DatastoreResolution.Hour,
            "day" => DatastoreResolution.Day,
            "week" => DatastoreResolution.Week,
            "month" => DatastoreResolution.Month,
            "year" => DatastoreResolution.Year,
            _ => (DatastoreResolution?)null
        };
        if (clusterId <= 0 || string.IsNullOrWhiteSpace(storage) || storage.Length > 255 || resolution is null)
            return BadRequest();

        await using var db = await dbFactory.CreateAsync(readToken);
        if (!await db.ProxmoxClusters.AsNoTracking().AnyAsync(c => c.Id == clusterId, readToken))
            return NotFound();

        await using var query = await queryFactory.CreateAsync(readToken);
        if (!await query.InventoryStorages.AsNoTracking().AnyAsync(s => s.ClusterId == clusterId &&
            s.StorageId == storage && s.Type == "nfs" && s.Shared && s.IsImageCapable, readToken))
            return NotFound();

        var cutoff = DatastoreHistoryService.FirstRetainedBucket(resolution.Value, DateTimeOffset.UtcNow);
        var points = await query.DatastoreUsageSamples.AsNoTracking()
            .Where(s => s.ClusterId == clusterId && s.StorageId == storage &&
                s.Resolution == (int)resolution.Value && s.BucketStart >= cutoff)
            .OrderBy(s => s.BucketStart)
            .Select(s => new { s.BucketStart, s.MeasuredAt, s.UsedBytes, s.TotalBytes })
            .ToListAsync(readToken);
        if (ct.IsCancellationRequested) return StatusCode(499);
        return Ok(points);
    }
}
