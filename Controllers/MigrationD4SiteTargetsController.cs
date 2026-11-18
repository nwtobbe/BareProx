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

using System.Security.Claims;
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration;
using BareProx.Services.Migration.Planning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Controllers;

// Explicit approval surface only. No queue dispatch, guest upload or TCP probe.
[Authorize]
[Route("Migration/Queue/{queueId:int}/D4SiteTargets")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MigrationD4SiteTargetsController : Controller
{
    private readonly MigrationStoreDbContext _store;
    private readonly UserManager<IdentityUser> _users;

    public MigrationD4SiteTargetsController(MigrationStoreDbContext store,
        UserManager<IdentityUser> users)
    {
        _store = store;
        _users = users;
    }

    [HttpGet]
    public async Task<IActionResult> Review(int queueId, CancellationToken ct)
    {
        if (!await IsSignedInOperatorAsync()) return Forbid();
        if (_store.Db is not MigrationDbContext db)
            return StatusCode(503, "Dedicated migration database required.");
        var queue = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueId, ct);
        if (queue is null) return NotFound();
        try
        {
            var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(db, queue, ct);
            if (plan is null || plan.Provider != "Windows" ||
                plan.Actor != VerifiedGuestProof.Actor(User)) return Forbid();
            var approved = await D4SiteTargetPolicy.ReadPreapprovedDigestAsync(db, queueId, plan, ct);
            if (approved is not null) return View("Approved", model: approved);
            await D4SiteTargetPolicy.RequireUnstartedReviewAsync(db, queue, ct);
            return View("Review", new D4SiteTargetApprovalVm
            {
                QueueId = queueId, PlanDigest = plan.PlanDigest,
                TargetName = plan.TargetName, TargetVmId = plan.TargetVmId, Revision = plan.Revision
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException)
        {
            return Conflict("Optional site target review is available only for an untouched Windows queue plan before Play.");
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(32768)]
    public async Task<IActionResult> Approve(int queueId,
        [FromForm] D4SiteTargetApprovalVm input, CancellationToken ct)
    {
        if (!await IsSignedInOperatorAsync()) return Forbid();
        if (_store.Db is not MigrationDbContext db)
            return StatusCode(503, "Dedicated migration database required.");
        if (!ModelState.IsValid || queueId <= 0 || input.QueueId != queueId ||
            input.PlanDigest.Length != 64 || !input.TargetsReviewed ||
            input.PolicyFile is null || input.PolicyFile.Length is < 64 or > 8192)
            return BadRequest("Review the original plan and explicitly authorize the exact site targets first.");
        // Arbitrate with local Play/admission; the SQLite claim transaction
        // remains the authority across instances. No lock spans human review.
        await MigrationQueueControlGate.Sync.WaitAsync(ct);
        try
        {
            // Hash the original file bytes, without form newline/encoding normalization.
            await using var uploaded = input.PolicyFile.OpenReadStream();
            var buffer = new byte[8193];
            int count = 0;
            while (count < buffer.Length)
            {
                int read = await uploaded.ReadAsync(buffer.AsMemory(count), ct);
                if (read == 0) break;
                count += read;
            }
            if (count != input.PolicyFile.Length || count is < 64 or > 8192)
                return BadRequest("Policy file must contain 64–8192 original UTF-8 bytes.");
            var bytes = buffer.AsSpan(0, count).ToArray();
            var sha = await D4SiteTargetPolicy.PreapproveBeforeDispatchAsync(db, queueId,
                User, input.PlanDigest, bytes, ct);
            // Never echo caller-provided VM metadata or retain raw target JSON.
            return View("Approved", model: sha);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException or
            DbUpdateException or Microsoft.Data.Sqlite.SqliteException)
        {
            // No exception bodies, policy content or targets in response/logs.
            return Conflict("Approval was not confirmed. Play may have accepted this VM, or the saved plan/policy is invalid. Reload the queue; do not restart migration to add targets.");
        }
        finally { MigrationQueueControlGate.Sync.Release(); }
    }

    private async Task<bool> IsSignedInOperatorAsync()
    {
        // [Authorize] deliberately permits anonymous UI in DEBUG. This action
        // requires a real existing Identity account in both configurations.
        if (User.Identity?.IsAuthenticated != true ||
            User.FindFirst(ClaimTypes.NameIdentifier) is not { Value.Length: > 0 } id)
            return false;
        var account = await _users.GetUserAsync(User);
        return account is not null && account.Id == id.Value &&
            !await _users.IsLockedOutAsync(account);
    }
}
