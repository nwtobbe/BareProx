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
using System.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Controllers;

/// <summary>Persists per-cluster migration worker limits from the shared Settings Save action.</summary>
[Route("Migration/Concurrency")]
[Authorize]
public sealed class MigrationConcurrencyController : Controller
{
    private readonly DbContext _db;

    public MigrationConcurrencyController(MigrationStoreDbContext db) => _db = db.Db;

    [HttpPost("Save")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(int clusterId, int maxParallelMigrations,
        [FromServices] IMigrationQueueRunner manualRunner, CancellationToken ct)
    {
        var json = Request.Headers.Accept.Any(v => v != null && v.Contains("application/json", StringComparison.OrdinalIgnoreCase));
        IActionResult Failed(string message)
        {
            if (json) return BadRequest(new { ok = false, error = message });
            TempData["ErrorMessage"] = message;
            return RedirectToAction("Settings", "Migration", new { clusterId });
        }

        if (maxParallelMigrations is < 1 or > 50)
            return Failed("Migration wave size must be between 1 and 50.");

        // This endpoint is a separate POST from Migration/Settings. It
        // must enforce the SAME active/retained global ownership rule;
        // otherwise another process could modify migration settings during
        // native/legacy cutover through this bypass route.
        await MigrationQueueControlGate.Sync.WaitAsync(ct);
        try
        {
            await using var transaction = await _db.Database
                .BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (manualRunner.IsRunning ||
                MigrationAutomationQueueStageController.IsRunning ||
                MigrationAutomationQueueStageController.IsNativeDispatchScheduled ||
                MigrationQueueControlGate.NativeRunning ||
                await _db.Set<MigrationRunLease>().AsNoTracking()
                    .AnyAsync(x => x.Id == 1, ct))
                return Failed(
                    "Migration settings are locked by an active or retained migration lease. Complete or reconcile that operation before changing concurrency.");

            var selections = await _db.Set<MigrationSelection>()
                .Where(x => x.ClusterId == clusterId).ToListAsync(ct);
            if (selections.Count == 0)
                return Failed("Migration selection was not saved for this cluster.");

            var updatedAt = DateTime.UtcNow;
            foreach (var selection in selections)
            {
                selection.MaxParallelMigrations = maxParallelMigrations;
                selection.UpdatedAt = updatedAt;
            }
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        finally
        {
            MigrationQueueControlGate.Sync.Release();
        }

        if (json) return Ok(new { ok = true });
        TempData["SuccessMessage"] = "Migration wave size saved.";
        return RedirectToAction("Settings", "Migration", new { clusterId });
    }
}
