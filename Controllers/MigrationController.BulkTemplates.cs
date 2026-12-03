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
using BareProx.Models;
using BareProx.Services.Features;
using BareProx.Services.Migration;
using BareProx.Services.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Controllers;

public partial class MigrationController
{
    public sealed record BulkTemplateTarget(int Id, int ClusterId, int ProxmoxHostId,
        string? StorageIdentifier, int? SelectedNetappVolumeId)
    {
        public string? ClusterName { get; init; }
        public string? HostName { get; init; }

        internal bool Matches(MigrationSelection selection) =>
            Id == selection.Id && ClusterId == selection.ClusterId && ProxmoxHostId == selection.ProxmoxHostId &&
            StorageIdentifier == selection.StorageIdentifier && SelectedNetappVolumeId == selection.SelectedNetappVolumeId;
    }

    public sealed record BulkTemplateQueueRequest(BulkTemplateTarget? Target, QueueItemDto? Item);
    public sealed record BulkTemplatePage(IReadOnlyList<BulkTemplateTarget> Targets, int? SelectedId);

    [HttpGet("BulkTemplates")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> BulkTemplates([FromServices] IFeatureService features, int? selectionId, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true) return Forbid();
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        if (_migrationRouting.IsUnavailable)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return View("MigrationUnavailable", _migrationRouting.FailureStage ?? "migration database startup");
        }

        var choices = await MigrationDb.Set<MigrationSelection>().AsNoTracking()
            .OrderBy(x => x.ClusterId).ThenBy(x => x.StorageIdentifier)
            .Select(x => new BulkTemplateTarget(x.Id, x.ClusterId, x.ProxmoxHostId,
                x.StorageIdentifier, x.SelectedNetappVolumeId)).ToListAsync(ct);
        if (selectionId is 0) selectionId = null;
        if (selectionId.HasValue && !choices.Any(x => x.Id == selectionId.Value))
            return NotFound("The selected migration datastore is no longer configured.");

        // Display the actual configured cluster and the exact host belonging
        // to this datastore selection, never the first host in the cluster.
        var clusterIds = choices.Select(x => x.ClusterId).Distinct().ToArray();
        var hostIds = choices.Select(x => x.ProxmoxHostId).Distinct().ToArray();
        var clusters = await _db.ProxmoxClusters.AsNoTracking()
            .Where(x => clusterIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var hosts = await _db.ProxmoxHosts.AsNoTracking()
            .Where(x => hostIds.Contains(x.Id))
            .Select(x => new { x.Id, x.ClusterId, x.Hostname, x.HostAddress }).ToListAsync(ct);
        choices = choices.Select(x =>
        {
            var host = hosts.FirstOrDefault(h => h.Id == x.ProxmoxHostId && h.ClusterId == x.ClusterId);
            return x with
            {
                ClusterName = clusters.TryGetValue(x.ClusterId, out var clusterName) &&
                    !string.IsNullOrWhiteSpace(clusterName) ? clusterName : "Unavailable cluster",
                HostName = host is null ? "Unavailable host" :
                    string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname
            };
        }).ToList();

        var options = new List<Microsoft.AspNetCore.Mvc.Rendering.SelectListItem>
        {
            new() { Value = "0", Text = "All datastores", Selected = !selectionId.HasValue }
        };
        options.AddRange(choices.Select(x => new Microsoft.AspNetCore.Mvc.Rendering.SelectListItem
        {
            Value = x.Id.ToString(),
            Text = x.StorageIdentifier + " · " + x.ClusterName + " · " + x.HostName,
            Selected = selectionId == x.Id
        }));
        ViewData["BulkDatastoreChoices"] = options;
        ViewData["VCenterConfigured"] = (await _vcenterSettings.ReadAsync(ct)).IsConfigured;
        return View("BulkTemplates", new BulkTemplatePage(
            choices.Where(x => !selectionId.HasValue || x.Id == selectionId.Value).ToArray(), selectionId));
    }

    [HttpPost("BulkTemplates/Queue")]
    [ValidateAntiForgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> BulkTemplateQueueAdd([FromBody] BulkTemplateQueueRequest request,
        [FromServices] IFeatureService features, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true) return Forbid();
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        if (_migrationRouting.IsUnavailable)
            return StatusCode(503, new { ok = false, error = "Migration database is unavailable." });
        if (request is null || request.Item is null || request.Target is not { Id: > 0 } target)
            return BadRequest(new { ok = false, error = "A reviewed VM and its migration target are required." });
        return await SaveQueuedItemAsync(request.Item, null, ct, bulkTarget: target);
    }

    public sealed record BulkTemplateQueueEntry(BulkTemplateTarget? Target, QueueItemDto? Item);
    public sealed record BulkTemplateQueueBatchRequest(BulkTemplateTarget? Target, List<QueueItemDto>? Items,
        List<BulkTemplateQueueEntry>? Entries = null);

    [HttpPost("BulkTemplates/QueueBatch")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(256 * 1024)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> BulkTemplateQueueBatch(
        [FromBody] BulkTemplateQueueBatchRequest request, [FromServices] IFeatureService features,
        [FromServices] BulkTemplateQueueJobs jobs, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true) return Forbid();
        var actor = VerifiedGuestProof.Actor(User);
        if (actor.Length == 0) return Forbid();
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        if (_migrationRouting.IsUnavailable)
            return StatusCode(503, new { ok = false, error = "Migration database is unavailable." });
        // Accept the old single-target shape as well as the new mixed-target
        // batch. Never infer a missing target from the first selected VM.
        var entries = request?.Entries ??
            (request?.Items is { } legacyItems
                ? legacyItems.Select(item => new BulkTemplateQueueEntry(request.Target, item)).ToList()
                : null);
        if (entries is not { Count: > 0 and <= 50 } ||
            entries.Any(entry => entry?.Target is not { Id: > 0 } || entry.Item is null))
            return BadRequest(new { ok = false, error = "Select 1–50 ready VMs, each with its own migration target." });

        var reviewed = entries.Select(entry => (Target: entry.Target!, Item: entry.Item!)).ToArray();
        var targetIds = reviewed.Select(x => x.Target.Id).Distinct().ToArray();
        var liveTargets = await MigrationDb.Set<MigrationSelection>().AsNoTracking()
            .Where(x => targetIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        if (reviewed.Any(x => !liveTargets.TryGetValue(x.Target.Id, out var selection) ||
            !x.Target.Matches(selection)))
            return Conflict(new { ok = false, error = "A migration target changed. Reload and review the source VMs." });

        var uuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in reviewed)
        {
            var item = entry.Item;
            var uuid = new string((item.Uuid ?? "").Where(Uri.IsHexDigit).ToArray());
            if (uuid.Length != 32 || string.IsNullOrWhiteSpace(item.VmxPath) ||
                !uuids.Add(uuid) || !paths.Add(item.VmxPath.Trim()))
                return BadRequest(new { ok = false, error = "Every VM in the batch needs a unique exact VMware source identity." });
            if (item.VmId.HasValue)
                return BadRequest(new { ok = false, error = "The server must allocate destination VMIDs for a bulk submission." });
        }

        var autoMacClusters = reviewed.Where(x => x.Item.AutoNicMacIndexes is { Length: > 0 })
            .Select(x => x.Target.ClusterId).Distinct().ToArray();
        if (autoMacClusters.Length != 0 &&
            (MigrationDb is not MigrationDbContext dedicated ||
             await dedicated.Set<MigrationMacInventoryRefresh>()
                 .Where(x => autoMacClusters.Contains(x.ClusterId))
                 .Select(x => x.ClusterId).Distinct().CountAsync(ct) != autoMacClusters.Length))
            return Conflict(new { ok = false, error =
                "The first Proxmox MAC inventory is still unavailable for a selected cluster. Wait for its background refresh or choose Keep old or Manual." });

        var result = jobs.Submit(actor, reviewed);
        if (result.Error is not null)
            return StatusCode(result.StatusCode, new { ok = false, error = result.Error });
        var jobUrl = Url.Action(nameof(BulkTemplateJobs), "Migration", new { id = result.Id })!;
        OperatorAuditTrail.SetTarget(HttpContext, "Queue job " + result.Id.ToString("D") + " · " + reviewed.Length + " VMs");
        return Accepted(jobUrl, new { ok = true, jobUrl });
    }

    [HttpGet("BulkTemplates/Jobs/{id:guid?}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> BulkTemplateJobs(Guid? id, [FromServices] IFeatureService features,
        [FromServices] BulkTemplateQueueJobs jobs, CancellationToken ct) =>
        ShowBulkTemplateJobsAsync(id, features, jobs, false, ct);

    [HttpGet("BulkTemplates/JobProgress")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> BulkTemplateJobProgress(Guid? id, [FromServices] IFeatureService features,
        [FromServices] BulkTemplateQueueJobs jobs, CancellationToken ct) =>
        ShowBulkTemplateJobsAsync(id, features, jobs, true, ct);

    private async Task<IActionResult> ShowBulkTemplateJobsAsync(Guid? id, IFeatureService features,
        BulkTemplateQueueJobs jobs, bool partial, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true) return Forbid();
        var actor = VerifiedGuestProof.Actor(User);
        if (actor.Length == 0) return Forbid();
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        var model = new BulkTemplateQueueJobs.Page(jobs.List(actor), id);
        return partial ? PartialView("_BulkTemplateJobs", model) : View("BulkTemplateJobs", model);
    }

    internal async Task<BulkTemplateQueueJobs.VmResult> AdmitBulkTemplateVmAsync(BulkTemplateTarget target,
        QueueItemDto item, string actor, CancellationToken ct)
    {
        var name = item.Name ?? "Unnamed VM";
        if (_migrationRouting.IsUnavailable)
            return new(name, "Rejected", Message: "Migration database is unavailable.");
        var next = await NextVmId(target.Id, ct);
        if (next is ConflictObjectResult)
            next = await NextVmId(target.Id, ct, count: 2);
        ct.ThrowIfCancellationRequested();
        if (!TryBulkActionValue(next, "vmId", out var vmid) || vmid < 100)
            return new(name, "Rejected", Message:
                BulkActionError(next, "Could not verify an available Proxmox VMID."));

        item.VmId = vmid;
        var saved = await SaveQueuedItemAsync(item, null, ct, bulkTarget: target, admissionActor: actor);
        if (TryBulkActionValue(saved, "id", out var queueId) && queueId > 0)
        {
            var json = JsonSerializer.SerializeToElement(((OkObjectResult)saved).Value);
            var warning = json.TryGetProperty("tagWarning", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            return new(name, "In queue", vmid, queueId, Message: warning);
        }
        ct.ThrowIfCancellationRequested();
        if (saved is ObjectResult { StatusCode: 500 })
            return new(name, "Unconfirmed", Message: "Check the migration queue and server logs before retrying.");
        return new(name, "Rejected", Message:
            BulkActionError(saved, "The VM was not accepted into the migration queue."));
    }

    private static bool TryBulkActionValue(IActionResult action, string property, out int value)
    {
        value = 0;
        if (action is not OkObjectResult { Value: not null } ok) return false;
        var json = JsonSerializer.SerializeToElement(ok.Value);
        return json.TryGetProperty(property, out var propertyValue) &&
            propertyValue.TryGetInt32(out value);
    }

    private static string BulkActionError(IActionResult action, string fallback)
    {
        if (action is not ObjectResult { Value: not null } response) return fallback;
        var json = JsonSerializer.SerializeToElement(response.Value);
        return json.TryGetProperty("error", out var reason) && reason.ValueKind == JsonValueKind.String
            ? reason.GetString() ?? fallback : fallback;
    }

    // Take pending before reading committed rows so a source moving between
    // them can never temporarily disappear from both views in this response.
    [HttpGet("BulkTemplates/QueuedSources")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> BulkTemplateQueuedSources(
        [FromServices] IFeatureService features, [FromServices] BulkTemplateQueueJobs jobs, CancellationToken ct)
    {
        try
        {
            if (User.Identity?.IsAuthenticated != true) return Forbid();
            if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
            if (_migrationRouting.IsUnavailable)
                return StatusCode(503, new { ok = false, error = "Migration database is unavailable." });

            var pending = jobs.PendingSources();
            var queued = await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                .Where(item => item.Status != "Archived")
                .Select(item => new { item.VmxPath, item.Uuid })
                .ToListAsync(ct);
            // Same live runner flags as QueueState, without its reconciliation side effects.
            var running = _runner.IsRunning || MigrationAutomationQueueStageController.IsRunning ||
                MigrationQueueControlGate.NativeRunning || MigrationAutomationQueueStageController.IsNativeDispatchScheduled ||
                MigrationQueuePlayback.ReadState().Active;
            return Ok(new { queued, pending, running });
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // A polling request may time out or be canceled when the operator leaves.
            // Do not report a successful empty ownership snapshot or hide database errors.
            return StatusCode(499);
        }
    }

    private static bool BulkMappingStillMatchesSource(VmxItemDto source, QueueItemDto request)
    {
        if (request.Disks is not JsonElement { ValueKind: JsonValueKind.Array } disks ||
            request.Nics is not JsonElement { ValueKind: JsonValueKind.Array } nics ||
            disks.GetArrayLength() != source.Disks.Count || nics.GetArrayLength() != source.Nics.Count)
            return false;

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        try
        {
            var requestedDisks = disks.Deserialize<DiskDto[]>(json);
            var requestedNics = nics.Deserialize<NicDto[]>(json);
            if (requestedDisks is null || requestedNics is null ||
                !requestedDisks.Select(x => x?.Source).SequenceEqual(source.Disks.Select(x => x.Source), StringComparer.Ordinal) ||
                !requestedNics.All(x => x is not null &&
                    !string.IsNullOrWhiteSpace(x.Bridge) && (x.Vlan is null or >= 1 and <= 4094)))
                return false;
            var automatic = (request.AutoNicMacIndexes ?? []).ToHashSet();
            var explicitMacs = requestedNics.Where((_, i) => !automatic.Contains(i))
                .Select(x => MigrationMacAddresses.Normalize(x.Mac)).ToArray();
            if (explicitMacs.Any(mac => mac is null) ||
                explicitMacs.Distinct(StringComparer.Ordinal).Count() != explicitMacs.Length)
                return false;

            // Only the original VMware MACs identify source NICs. Older
            // requests carried the unchanged MACs in the destination list.
            var requestedSources = request.SourceNicMacs?.Select(mac => mac?.Trim()) ??
                requestedNics.Select(nic => nic.Mac?.Trim());
            return requestedSources.SequenceEqual(source.Nics.Select(nic => nic.Mac?.Trim()),
                StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
