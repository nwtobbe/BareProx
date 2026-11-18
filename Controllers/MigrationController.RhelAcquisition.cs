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

using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Services.Features;
using BareProx.Services.Migration;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace BareProx.Controllers;

public partial class MigrationController
{
    private sealed record RhelAcquisitionProof(string Actor, string VmId, string Uuid, string Release,
        string Username, string SettingsHash, string BaseOs, string AppStream);

    private sealed record RhelProgress(string Actor, string Stage, long? Done, long? Total);
    private const string RhelProgressPrefix = "RhelProgress:";

    [HttpGet("LinuxPackages/Progress")]
    [Authorize(Roles = BareProxRoles.Administrator, Policy = BareProxPermissions.SettingsManage)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> RhelAcquisitionProgress(string ticket,
        [FromServices] IFeatureService features, [FromServices] IMemoryCache cache, CancellationToken ct)
    {
        if (!CanAcquireRhel() || RhelActor() is not string actor) return Forbid();
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        if (!Guid.TryParseExact(ticket, "N", out _) ||
            !cache.TryGetValue<RhelProgress>(RhelProgressPrefix + ticket, out var value) ||
            value is null || value.Actor != actor)
            return Json(new { ok = true, available = false });
        return Json(new { ok = true, available = true, stage = value.Stage, done = value.Done, total = value.Total });
    }

    private bool CanAcquireRhel() => User.Identity?.IsAuthenticated == true &&
        User.IsInRole(BareProxRoles.Administrator);
    private string? RhelActor() => User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    private static string RhelSettingsHash(VCenterSettingsStore.StoredSettings settings) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(settings)));

    [HttpGet("LinuxPackages/Sources")]
    [Authorize(Roles = BareProxRoles.Administrator, Policy = BareProxPermissions.SettingsManage)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> RhelDownloadSources(
        [FromQuery] bool showAll,
        [FromServices] IFeatureService features,
        [FromServices] NativeQcow2AuthenticatedVcenterSessionFactory sessions,
        CancellationToken ct)
    {
        if (!CanAcquireRhel()) return Forbid();
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            await using var session = await sessions.OpenAsync(deadline.Token);
            using var inventory = await session.ReadVmInventoryAsync(deadline.Token);
            var list = inventory.RootElement.EnumerateArray()
                .Where(v => v.GetProperty("power_state").GetString() == "POWERED_ON")
                .Select(v => new { id = v.GetProperty("vm").GetString(), name = v.GetProperty("name").GetString() })
                .Where(v => RhelVmBundleAcquisition.ValidVmId(v.id))
                .OrderBy(v => v.name, StringComparer.OrdinalIgnoreCase).ThenBy(v => v.id, StringComparer.Ordinal)
                .ToArray();
            if (list.Select(v => v.id).Distinct(StringComparer.Ordinal).Count() != list.Length)
                throw new InvalidDataException("Duplicate VMware identity.");
            // Use the same friendly OS classification as the migration table.
            // Include its cached VMX hints only when matched to a live VM by
            // BIOS UUID, never by mutable display name. Also classify VMs
            // outside migration datastores using their vCenter guest_os.
            // Neither hint replaces the mandatory guest OS verification.
            int skipped = 0;
            if (!showAll)
            {
                var scannedRhelUuids = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
                using var inventoryDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                inventoryDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    var scanned = await ReadCombinedMigrationInventoryAsync(inventoryDeadline.Token);
                    foreach (var vm in scanned.Items)
                    {
                        if (vm.GuestOs?.Trim() != "Red Hat Enterprise Linux") continue;
                        var uuid = VerifiedGuestProof.Normalize(vm.UuidBios);
                        if (uuid.Length == 32) scannedRhelUuids.Add(uuid);
                    }
                }
                catch (Exception ex) when (!deadline.IsCancellationRequested)
                {
                    // Cached migration inventory is supplementary: still
                    // allow RHEL download sources outside those datastores.
                    scannedRhelUuids.Clear();
                    _logger.LogWarning("RHEL source VMX inventory unavailable ({ErrorType}).", ex.GetType().Name);
                }
                var matches = new bool[list.Length];
                await Parallel.ForEachAsync(Enumerable.Range(0, list.Length),
                    new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = deadline.Token },
                    async (index, token) =>
                    {
                        try
                        {
                            using var response = await session.Client.GetAsync(
                                "/api/vcenter/vm/" + Uri.EscapeDataString(list[index].id!), token);
                            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return;
                            response.EnsureSuccessStatusCode();
                            using var detail = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                            var root = detail.RootElement;
                            if (root.ValueKind != JsonValueKind.Object ||
                                !root.TryGetProperty("power_state", out var power) ||
                                power.ValueKind != JsonValueKind.String)
                            {
                                Interlocked.Increment(ref skipped);
                                return;
                            }
                            if (power.GetString() != "POWERED_ON") return;
                            var configuredRhel =
                                root.TryGetProperty("guest_os", out var os) &&
                                os.ValueKind == JsonValueKind.String &&
                                ProxmoxFileScanner.MapGuestOsLabel(os.GetString()) == "Red Hat Enterprise Linux";
                            var scannedRhel =
                                root.TryGetProperty("identity", out var identity) &&
                                identity.ValueKind == JsonValueKind.Object &&
                                identity.TryGetProperty("bios_uuid", out var bios) &&
                                bios.ValueKind == JsonValueKind.String &&
                                scannedRhelUuids.Contains(VerifiedGuestProof.Normalize(bios.GetString()));
                            matches[index] = configuredRhel || scannedRhel;
                        }
                        catch (Exception ex) when (!deadline.IsCancellationRequested && !token.IsCancellationRequested)
                        {
                            Interlocked.Increment(ref skipped);
                            _logger.LogDebug("RHEL source VM detail check failed ({ErrorType}).", ex.GetType().Name);
                        }
                    });
                list = list.Where((vm, index) => matches[index]).ToArray();
            }
            return Json(new { ok = true, sources = list, skipped });
        }
        catch (Exception ex)
        {
            _logger.LogWarning("RHEL source inventory failed ({ErrorType}).", ex.GetType().Name);
            return BadRequest(new { ok = false, message = showAll
                ? "Could not load running VMs. Check saved vCenter credentials and connectivity."
                : "Could not load the filtered RHEL VM list. Check vCenter connectivity or select Show all running VMs." });
        }
    }

    [HttpPost("LinuxPackages/VerifySource")]
    [Authorize(Roles = BareProxRoles.Administrator, Policy = BareProxPermissions.SettingsManage)]
    [ValidateAntiForgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> VerifyRhelDownloadSource(
        [FromForm] string vmId, [FromForm] string username, [FromForm] string password,
        [FromForm] string? baseOs, [FromForm] string? appStream,
        [FromServices] IFeatureService features,
        [FromServices] NativeQcow2AuthenticatedVcenterSessionFactory sessions,
        [FromServices] IMemoryCache cache, CancellationToken ct)
    {
        if (!CanAcquireRhel() || RhelActor() is not string actor) return Forbid();
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        if (!RhelVmBundleAcquisition.ValidVmId(vmId) || !RhelVmBundleAcquisition.ValidCredentials(username, password) ||
            !RhelVmBundleAcquisition.ValidRepository(baseOs) || !RhelVmBundleAcquisition.ValidRepository(appStream))
            return BadRequest(new { ok = false, message = "Select a VM and enter valid guest credentials and repository IDs." });
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var config = await _vcenterSettings.ReadAsync(deadline.Token);
            await using var session = await sessions.OpenAsync(config, deadline.Token);
            var verified = await RhelVmBundleAcquisition.VerifyAsync(session, vmId, username, password, null, deadline.Token);
            var ticket = Guid.NewGuid().ToString("N");
            cache.Set("RhelAcquisition:" + ticket, new RhelAcquisitionProof(actor, vmId, verified.Vm.BiosUuid,
                verified.Release, username, RhelSettingsHash(config), baseOs ?? "", appStream ?? ""),
                TimeSpan.FromMinutes(5));
            return Json(new { ok = true, ticket, release = verified.Release,
                message = $"Verified {verified.Vm.Name} ({vmId}): RHEL {verified.Release}, x86-64, VMware Tools and root/sudo access. Download utilities will be installed if missing; locally supplied Red Hat release keys will be imported if required." });
        }
        catch (Exception ex)
        {
            _logger.LogWarning("RHEL source verification failed ({ErrorType}).", ex.GetType().Name);
            return BadRequest(new { ok = false, message = "Verification failed. Check RHEL 8/9/10 x86-64, running VMware Tools, guest credentials, root/sudo and standard system utilities." });
        }
    }

    [HttpPost("LinuxPackages/Acquire")]
    [Authorize(Roles = BareProxRoles.Administrator, Policy = BareProxPermissions.SettingsManage)]
    [ValidateAntiForgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> AcquireRhelBundle(
        [FromForm] string vmId, [FromForm] string username, [FromForm] string password,
        [FromForm] string? baseOs, [FromForm] string? appStream, [FromForm] string ticket, [FromForm] bool reviewed,
        [FromServices] IFeatureService features,
        [FromServices] NativeQcow2AuthenticatedVcenterSessionFactory sessions,
        [FromServices] IWebHostEnvironment environment, [FromServices] IMemoryCache cache, CancellationToken ct)
    {
        if (!CanAcquireRhel() || RhelActor() is not string actor) return Forbid();
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        if (!reviewed || !Guid.TryParseExact(ticket, "N", out _) ||
            !RhelVmBundleAcquisition.ValidVmId(vmId) || !RhelVmBundleAcquisition.ValidCredentials(username, password) ||
            !RhelVmBundleAcquisition.ValidRepository(baseOs) || !RhelVmBundleAcquisition.ValidRepository(appStream))
            return BadRequest(new { ok = false, message = "Verify the source and confirm authorized package acquisition." });
        if (!await RhelVmBundleAcquisition.Gate.WaitAsync(0, ct))
            return Conflict(new { ok = false, message = "Another VMware bundle download is already running." });
        var nonce = Guid.NewGuid().ToString("N");
        bool launchPossible = false;
        string stage = "Re-verifying source and preparing acquisition";
        void Publish(string label, long? done = null, long? total = null) =>
            cache.Set(RhelProgressPrefix + ticket, new RhelProgress(actor, label, done, total), TimeSpan.FromMinutes(30));
        try
        {
            string key = "RhelAcquisition:" + ticket;
            if (!cache.TryGetValue<RhelAcquisitionProof>(key, out var proof) || proof is null ||
                proof.Actor != actor || proof.VmId != vmId || proof.Username != username ||
                proof.BaseOs != (baseOs ?? "") || proof.AppStream != (appStream ?? ""))
                return BadRequest(new { ok = false, message = "Verification expired or inputs changed. Verify again." });
            // Consume proof before any guest action. No automatic replay.
            cache.Remove(key);
            Publish(stage);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(25));
            var token = deadline.Token;
            var config = await _vcenterSettings.ReadAsync(token);
            if (proof.SettingsHash != RhelSettingsHash(config))
                return BadRequest(new { ok = false, message = "Saved vCenter settings changed. Verify again." });
            await using var session = await sessions.OpenAsync(config, token);
            var verified = await RhelVmBundleAcquisition.VerifyAsync(session, vmId, username, password, proof.Uuid, token);
            if (verified.Release != proof.Release)
                return BadRequest(new { ok = false, message = "Guest release changed. Verify again." });
            string script = await System.IO.File.ReadAllTextAsync(
                Path.Combine(environment.WebRootPath, "downloads", "LinuxGuestPrep", "download-rhel-bundle.sh"), token);
            _logger.LogInformation("Administrator {Actor} authorized RHEL {Release} bundle acquisition from VMware VM {VmId}; attempt {Nonce}.",
                actor, proof.Release, vmId, nonce);
            launchPossible = true;
            bool cleaned = await RhelVmBundleAcquisition.AcquireAsync(session, verified, username, password,
                baseOs, appStream, script, config.AllowUntrustedCertificate, nonce,
                value => { stage = value; Publish(value); }, Publish, token);
            _logger.LogInformation("RHEL {Release} bundle acquisition completed; attempt {Nonce}, guest cleanup confirmed: {Cleanup}.",
                proof.Release, nonce, cleaned);
            if (cleaned) TempData["RhelBundleSuccess"] = $"RHEL {proof.Release} bundle downloaded, validated and saved.";
            else TempData["RhelBundleError"] = $"RHEL {proof.Release} bundle saved, but cleanup was not confirmed. Review /var/tmp/bareprox-rhel-acquire-{nonce} on the VM.";
            return Json(new { ok = true, cleanupWarning = !cleaned, message = cleaned
                ? $"RHEL {proof.Release} bundle downloaded, validated and saved."
                : $"RHEL {proof.Release} bundle saved, but guest cleanup was not confirmed. Review /var/tmp/bareprox-rhel-acquire-{nonce} on the VM." });
        }
        catch (Exception ex)
        {
            // Do not expose raw guest errors, signed URLs, credentials or script contents.
            string reason = ex switch
            {
                RhelVmBundleAcquisition.GuestDownloadException guest =>
                    $"{guest.Reason} Guest exit code: {guest.ExitCode}.",
                System.Net.Http.HttpRequestException http when http.StatusCode.HasValue =>
                    $"HTTP {(int)http.StatusCode.Value} ({http.StatusCode.Value}).",
                System.Net.Http.HttpRequestException => "HTTP connection or TLS error.",
                OperationCanceledException => "Operation timed out or was canceled.",
                InvalidDataException => "Invalid guest response or bundle validation failure.",
                UnauthorizedAccessException => "Access to local storage was denied.",
                IOException => "File or stream I/O failed.",
                _ => $"Operation failed ({ex.GetType().Name})."
            };
            _logger.LogWarning("RHEL acquisition attempt {Nonce} failed at {Stage}: {Reason}; guest launch possible: {LaunchPossible}.",
                nonce, stage, reason, launchPossible);
            return BadRequest(new { ok = false, message = launchPossible
                ? $"{stage}: {reason} Installed utilities and imported release keys may remain. If available, inspect /var/tmp/bareprox-rhel-acquire-{nonce}/acquisition.log as root before retrying."
                : $"{stage}: {reason} Verify again." });
        }
        finally { cache.Remove(RhelProgressPrefix + ticket); RhelVmBundleAcquisition.Gate.Release(); }
    }
}
