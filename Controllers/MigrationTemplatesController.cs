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
using BareProx.Services;
using System.IO;
using BareProx.Models;
using BareProx.Services.Migration;
using BareProx.Services.Migration.Planning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Controllers;

// Preferences only: never schedules work or changes existing queue items.
[Authorize]
[Route("Migration/Templates")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MigrationTemplatesController(
    ApplicationDbContext db, MigrationTemplateStore store,
    MigrationStoreDbContext migrationStore, IEncryptionService encryption,
    VCenterSettingsStore vcenterSettings) : Controller
{
    private const string IndexRoute = "MigrationTemplatesIndex";

    // The shared MigrationFeatureRequestFilter checks feature availability
    // and holds the activity lease for all actions. [Authorize] and RBAC
    // still enforce user access; a second check here was redundant.

    [HttpGet("", Name = IndexRoute)]
    public async Task<IActionResult> Index(int page = 1, CancellationToken ct = default)
    {
        if (page < 1 || page > 10000) return BadRequest("Invalid page.");
        var templateRows = migrationStore.Db.Set<MigrationTemplateRevision>();
        var rows = await templateRows.AsNoTracking()
            .Where(x => !templateRows.Any(y =>
                y.TemplateId == x.TemplateId && y.Version > x.Version))
            .OrderBy(x => x.TemplateId).Skip((page - 1) * 50).Take(51).ToListAsync(ct);
        ViewBag.Page = page;
        ViewBag.HasMore = rows.Count > 50;
        var models = rows.Take(50).Select(x =>
        {
            var plan = MigrationTemplateJson.Deserialize(x.PlanJson);
            if (plan.Version != x.Version)
                throw new System.IO.InvalidDataException("Stored template revision mismatch.");
            return new MigrationTemplateSummary(x.TemplateId, plan, x.CreatedUtc);
        }).ToList();
        return View("~/Views/MigrationTemplates/Index.cshtml", models);
    }

    [HttpGet("New")]
    public async Task<IActionResult> New(CancellationToken ct = default)
    {
        await LoadTagCatalogTargetsAsync(ct);
        ViewBag.VCenterConfigured = (await vcenterSettings.ReadAsync(ct)).IsConfigured;
        ViewBag.SaveUrl = Url.Action(nameof(Create));
        return View("~/Views/MigrationTemplates/Editor.cshtml",
            new MigrationTemplatePlan { Name = "", StorageIdentifier = "",
                GuestFamily = null, MigrationMode = "Manual", Options = new() });
    }

    [HttpGet("{id:guid}/Edit")]
    public async Task<IActionResult> Edit(Guid id, CancellationToken ct = default)
    {
        if (id == Guid.Empty) return BadRequest("Invalid template identity.");
        var plan = await store.ReadAsync(id, null, ct);
        if (plan is null) return NotFound();
        await LoadTagCatalogTargetsAsync(ct);
        ViewBag.VCenterConfigured = (await vcenterSettings.ReadAsync(ct)).IsConfigured;
        ViewBag.TemplateId = id;
        ViewBag.SaveUrl = Url.Action(nameof(Revise), new { id, expectedVersion = plan.Version });
        ViewBag.HasSavedCredentials = plan.UseSavedCredentials && !string.IsNullOrEmpty(plan.EncryptedGuestPassword);
        return View("~/Views/MigrationTemplates/Editor.cshtml", plan);
    }

    // A catalog target is only an editor preference. It is never saved
    // into the reusable template or used as a migration destination.
    private async Task LoadTagCatalogTargetsAsync(CancellationToken ct)
    {
        var clusterIds = await migrationStore.Db.Set<MigrationSelection>().AsNoTracking()
            .Select(x => x.ClusterId).Distinct().ToArrayAsync(ct);
        var clusters = await db.ProxmoxClusters.AsNoTracking().Where(x => clusterIds.Contains(x.Id))
            .OrderBy(x => x.Name).ThenBy(x => x.Id).Select(x => new { x.Id, x.Name }).ToListAsync(ct);
        ViewBag.TagCatalogTargets = clusters.Select(x => new Microsoft.AspNetCore.Mvc.Rendering.SelectListItem
        {
            Value = x.Id.ToString(),
            Text = string.IsNullOrWhiteSpace(x.Name) ? "Cluster " + x.Id : x.Name
        }).ToArray();
    }

    public sealed class SaveRequest
    {
        public MigrationTemplatePlan Plan { get; set; } = null!;
        public string? Password { get; set; }
        public bool KeepSavedPassword { get; set; }
    }

    [HttpGet("Choices")]
    public async Task<IActionResult> Choices(string guestFamily, int page = 1, CancellationToken ct = default)
    {
        if (guestFamily is not ("Windows" or "Linux") || page is < 1 or > 10000)
            return BadRequest(new { error = "Invalid template family or page." });
        var rows = migrationStore.Db.Set<MigrationTemplateRevision>();
        var latest = await rows.AsNoTracking().Where(x => !rows.Any(y =>
                y.TemplateId == x.TemplateId && y.Version > x.Version))
            .OrderBy(x => x.TemplateId).Skip((page - 1) * 50).Take(51).ToListAsync(ct);
        bool vcenterConfigured = (await vcenterSettings.ReadAsync(ct)).IsConfigured;
        var choices = latest.Take(50).Select(row => new {
                row.TemplateId, Plan = MigrationTemplateJson.Deserialize(row.PlanJson) })
            .Where(x => x.Plan.IsSelective && x.Plan.GuestFamily == guestFamily &&
                (vcenterConfigured || x.Plan.MigrationMode != "Automatic"))
            .Select(x => new { id = x.TemplateId, version = x.Plan.Version, name = x.Plan.Name,
                migrationMode = x.Plan.MigrationMode }).OrderBy(x => x.name).ToArray();
        return Ok(new { templates = choices, hasMore = latest.Count > 50 });
    }

    [HttpGet("{id:guid}/Apply")]
    public async Task<IActionResult> ApplicationData(Guid id, int version, CancellationToken ct = default)
    {
        if (id == Guid.Empty || version < 1) return BadRequest(new { error = "Invalid template revision." });
        var plan = await store.ReadAsync(id, version, ct);
        if (plan is null) return NotFound();
        if (!plan.IsSelective) return BadRequest(new { error = "Edit this legacy template to choose its guest family and included settings first." });
        if (plan.MigrationMode == "Automatic" && !(await vcenterSettings.ReadAsync(ct)).IsConfigured)
            return BadRequest(new { error = "Configure vCenter in Migration settings before applying automatic templates." });
        // Reading historical revisions is supported for listing and editing.
        // Applying one must satisfy the current mandatory software policy,
        // without silently rewriting the signed saved template revision.
        try { plan.Validate(); }
        catch (InvalidDataException ex)
        {
            return Conflict(new { error = "This saved template no longer meets automatic migration requirements. Edit and save a new revision before applying it. " + ex.Message });
        }
        if (plan.MigrationMode == "Automatic" && (!plan.UseSavedCredentials ||
            string.IsNullOrWhiteSpace(plan.GuestUsername) || string.IsNullOrEmpty(plan.EncryptedGuestPassword)))
            return BadRequest(new { error = "Automatic templates require saved guest credentials. Edit this template and save its guest username and password before applying it." });
        // Explicit response projection: neither plaintext nor ciphertext leaves
        // the server. Verify uses this exact revision as a credential reference.
        return Ok(new { id, version = plan.Version, name = plan.Name,
            guestFamily = plan.GuestFamily, migrationMode = plan.MigrationMode,
            options = System.Text.Json.JsonSerializer.SerializeToElement(plan.ApplicableOptions), guestUsername = plan.GuestUsername,
            hasSavedCredentials = plan.UseSavedCredentials && !string.IsNullOrEmpty(plan.EncryptedGuestPassword) });
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(131072)]
    public async Task<IActionResult> Create([FromBody] SaveRequest input, CancellationToken ct = default)
    {
        if (!ModelState.IsValid || input?.Plan is null) return BadRequest(ModelState);
        try
        {
            var plan = PrepareForSave(input, previous: null);
            var error = await ValidateDestinationAsync(plan, ct);
            if (error is not null) return BadRequest(new { error });
            var id = await store.CreateAsync(plan, ct);
            return CreatedAtRoute(IndexRoute, new { page = 1 }, new { id, version = 1 });
        }
        catch (InvalidDataException ex) { return BadRequest(new { error = ex.Message }); }
    }

    [HttpPost("{id:guid}/Revisions/{expectedVersion:int}")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(131072)]
    public async Task<IActionResult> Revise(Guid id, int expectedVersion,
        [FromBody] SaveRequest input, CancellationToken ct = default)
    {
        if (id == Guid.Empty || expectedVersion < 1 || expectedVersion == int.MaxValue)
            return BadRequest("Invalid template revision.");
        if (!ModelState.IsValid || input?.Plan is null) return BadRequest(ModelState);
        try
        {
            var previous = await store.ReadAsync(id, expectedVersion, ct);
            if (previous is null) return NotFound();
            var plan = PrepareForSave(input, previous);
            var error = await ValidateDestinationAsync(plan, ct);
            if (error is not null) return BadRequest(new { error });
            var version = await store.ReviseAsync(id, expectedVersion, plan, ct);
            return CreatedAtRoute(IndexRoute, new { page = 1 }, new { id, version });
        }
        catch (InvalidDataException ex) { return BadRequest(new { error = ex.Message }); }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { error = "Template changed. Reload the latest version before saving." });
        }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.Sqlite.SqliteException
            { SqliteErrorCode: 19, SqliteExtendedErrorCode: 1555 })
        {
            return Conflict(new { error = "Another editor saved this revision. Reload before saving." });
        }
    }

    [HttpPost("{id:guid}/Delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id, [FromForm] int expectedVersion,
        CancellationToken ct = default)
    {
        if (id == Guid.Empty || expectedVersion < 1) return BadRequest("Invalid template revision.");
        try
        {
            var removed = await store.DeleteAsync(id, expectedVersion, ct);
            if (removed == 0)
                TempData["TemplateMessage"] = "The template has already been deleted.";
        }
        catch (DbUpdateConcurrencyException)
        {
            TempData["TemplateError"] = "The template changed. Review the latest version before deleting it.";
        }
        return RedirectToRoute(IndexRoute);
    }

    private MigrationTemplatePlan PrepareForSave(SaveRequest input, MigrationTemplatePlan? previous)
    {
        var plan = input.Plan;
        if (!plan.IsSelective) throw new InvalidDataException("Choose the guest family, migration mode and included settings.");
        // New presets contain only reusable settings. Old destination/network
        // fields are retained in the type solely for historical schema-1 reads.
        plan = plan with { Options = plan.ApplicableOptions, ClusterId = 0, ProxmoxHostId = 0, StorageIdentifier = "",
            SelectedNetappVolumeId = null, NetworkRules = Array.Empty<MigrationTemplateNetworkRule>(),
            DiskMode = MigrationDiskMode.Qcow2, TargetNicModel = "virtio",
            PrepareVirtio = false, MountVirtioIso = false, VirtioIsoName = null };
        if (plan.MigrationMode == "Automatic" && (!plan.UseSavedCredentials || string.IsNullOrWhiteSpace(plan.GuestUsername)))
            throw new InvalidDataException("Automatic templates require saved guest credentials.");
        plan.Validate();
        if (input.Password is { Length: > 4096 }) throw new InvalidDataException("Guest password is too long.");
        if (!plan.UseSavedCredentials)
            return plan with { EncryptedGuestPassword = null };
        if (!string.IsNullOrEmpty(input.Password))
            return plan with { EncryptedGuestPassword = encryption.Encrypt(input.Password) };
        if (input.KeepSavedPassword && previous?.UseSavedCredentials == true &&
            previous.GuestFamily == plan.GuestFamily && previous.GuestUsername == plan.GuestUsername &&
            !string.IsNullOrEmpty(previous.EncryptedGuestPassword))
            return plan with { EncryptedGuestPassword = previous.EncryptedGuestPassword };
        throw new InvalidDataException("Enter the guest password. To keep an existing password, keep its username and guest family unchanged.");
    }

    private async Task<string?> ValidateDestinationAsync(MigrationTemplatePlan plan, CancellationToken ct)
    {
        try { plan.Validate(); }
        catch (System.IO.InvalidDataException ex) { return ex.Message; }
        if (plan.MigrationMode == "Automatic" && !(await vcenterSettings.ReadAsync(ct)).IsConfigured)
            return "Configure vCenter in Migration settings before saving automatic templates.";
        if (plan.IsSelective) return null;
        if (!Enum.IsDefined(plan.DiskMode))
            return "This output format has no execution backend.";
        if (!await db.ProxmoxHosts.AsNoTracking().AnyAsync(
            x => x.Id == plan.ProxmoxHostId && x.ClusterId == plan.ClusterId, ct))
            return "The selected host does not belong to the selected cluster.";
        if (!await db.SelectedStorages.AsNoTracking().AnyAsync(
            x => x.ClusterId == plan.ClusterId && x.StorageIdentifier == plan.StorageIdentifier, ct))
            return "The storage is not configured for the selected cluster.";
        if (plan.SelectedNetappVolumeId is int volume &&
            !await db.SelectedNetappVolumes.AsNoTracking().AnyAsync(
                x => x.Id == volume && x.Disabled != true, ct))
            return "The selected NetApp volume is unavailable.";
        // Current configuration is checked here; live storage/network checks and
        // native feature gates remain mandatory at per-VM template application.
        return null;
    }
}

