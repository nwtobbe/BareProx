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
using BareProx.Models;
using BareProx.Services.Migration;
using BareProx.Services.Migration.Planning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Controllers;

/// <summary>Read-only queue progress, using the existing durable migration log.</summary>

[ApiController]
[Route("Migration/QueueProgress")]
[Authorize]
public sealed class MigrationQueueProgressController : ControllerBase
{
    // Display-only names for confirmed persisted log milestones.
    private static string PhaseLabel(string? step) => (step ?? "").Trim().ToLowerInvariant() switch
    {
        "vmdkclonestarted" => "ONTAP VMDK cloning started",
        "vmdkclonediskstarted" => "VMDK clone disk started",
        "vmdkclonedisk" => "VMDK clone disk published",
        "vmdkclonecompleted" => "VMDK clones ready for import",
        "rawconversionstarted" => "ONTAP RAW conversion started",
        "rawconversiondisk" => "RAW disk verified and published",
        "rawconversioncompleted" => "RAW disks ready for import",
        "qcow2 conversion" or "ontapnativeqcow2" => "QCOW2 conversion",
        _ => step ?? ""
    };

    private readonly MigrationStoreDbContext _store;
    public MigrationQueueProgressController(MigrationStoreDbContext store) => _store = store;

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var db = _store.Db;
        var items = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Select(x => new { x.Id, x.Status, x.OutputDiskModeAtQueue }).ToListAsync(ct);
        var ids = items.Select(x => x.Id).ToArray();
        var logs = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => ids.Contains(x.ItemId))
            .OrderByDescending(x => x.Utc)
            .Select(x => new { x.ItemId, x.Utc, x.Step, x.Level, x.Message })
            .ToListAsync(ct);
        var latest = logs.GroupBy(x => x.ItemId).ToDictionary(g => g.Key, g => g.First());
        // Don't report invented percentages. Pending automated jobs are NOT running.
        return Ok(items.Select(x =>
        {
            var has = latest.TryGetValue(x.Id, out var last);
            return new {
                id = x.Id,
                status = x.Status,
                outputDiskModeAtQueue = x.OutputDiskModeAtQueue,
                diskModeLabel = MigrationFormatPolicy.QueuedDisplayName(x.OutputDiskModeAtQueue),
                phaseLabel = x.Status == "AutomationPending" && !has ? "Awaiting automated runner" :
                    x.Status == "Queued" ? "Waiting for Run Queue" :
                    has ? PhaseLabel(last!.Step) : x.Status,
                phase = x.Status == "AutomationPending" && !has ? "Awaiting automated runner" :
                    x.Status == "Queued" ? "Waiting for Run Queue" :
                    has ? last!.Step : x.Status,
                activity = x.Status == "AutomationPending" && !has ? "Waiting for Run Queue" :
                    has ? last!.Message : "No activity recorded",
                level = has ? last!.Level : "Info",
                updatedUtc = has ? (DateTime?)last!.Utc : null
            };
        }).ToArray());
    }
}
