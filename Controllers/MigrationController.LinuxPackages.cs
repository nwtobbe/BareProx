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
using System.Threading;
using System.Threading.Tasks;
using BareProx.Services.Features;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace BareProx.Controllers;

public partial class MigrationController
{
    private const long RhelUploadRequestLimit = RhelOfflineBundleStore.MaxArchiveBytes + 2L * 1024 * 1024;

    public sealed record RhelBundleStatus(string Release, bool Uploaded, long Bytes, DateTime? UpdatedUtc);

    [HttpGet("LinuxPackages")]
    [Authorize(Roles = BareProxRoles.Administrator, Policy = BareProxPermissions.SettingsManage)]
    public async Task<IActionResult> LinuxPackages([FromServices] IFeatureService features, CancellationToken ct, int? clusterId = null)
    {
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        if (User.Identity?.IsAuthenticated != true || !User.IsInRole(BareProxRoles.Administrator)) return Forbid();
        var config = await _vcenterSettings.ReadAsync(ct);
        if (string.IsNullOrWhiteSpace(config.Server) || string.IsNullOrWhiteSpace(config.Username) ||
            string.IsNullOrWhiteSpace(config.EncryptedPassword))
        {
            TempData["MigrationSettingsNotice"] = "Save vCenter credentials before managing Linux offline packages.";
            return RedirectToAction(nameof(Settings), new { clusterId, pane = "vcenter" });
        }
        ViewData["MigrationSettingsClusterId"] = clusterId;
        var rows = new[] { "8", "9", "10" }.Select(release =>
        {
            var file = new FileInfo(RhelOfflineBundleStore.ArchivePath(release));
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0
                ? new RhelBundleStatus(release, true, file.Length, file.LastWriteTimeUtc)
                : new RhelBundleStatus(release, false, 0, null);
        }).ToArray();
        return View("LinuxPackages", rows);
    }

    [HttpGet("LinuxPackages/DownloadScript")]
    [Authorize(Roles = BareProxRoles.Administrator, Policy = BareProxPermissions.SettingsManage)]
    public async Task<IActionResult> DownloadRhelBundleScript([FromServices] IFeatureService features,
        [FromServices] Microsoft.AspNetCore.Hosting.IWebHostEnvironment environment, CancellationToken ct)
    {
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        if (User.Identity?.IsAuthenticated != true || !User.IsInRole(BareProxRoles.Administrator)) return Forbid();
        var path = Path.Combine(environment.WebRootPath, "downloads", "LinuxGuestPrep", "download-rhel-bundle.sh");
        return PhysicalFile(path, "application/octet-stream", "download-rhel-bundle.sh");
    }

    [HttpPost("LinuxPackages/Upload")]
    [Authorize(Roles = BareProxRoles.Administrator, Policy = BareProxPermissions.SettingsManage)]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(RhelUploadRequestLimit)]
    [RequestFormLimits(MultipartBodyLengthLimit = RhelUploadRequestLimit)]
    public async Task<IActionResult> UploadRhelBundle(string release, IFormFile? bundle, bool reviewed,
        [FromServices] IFeatureService features, CancellationToken ct, int? clusterId = null)
    {
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        if (User.Identity?.IsAuthenticated != true || !User.IsInRole(BareProxRoles.Administrator)) return Forbid();

        if (release is not ("8" or "9" or "10") || !reviewed || bundle is null ||
            bundle.Length is <= 0 or > RhelOfflineBundleStore.MaxArchiveBytes ||
            !string.Equals(Path.GetExtension(bundle.FileName), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            TempData["RhelBundleError"] = "Select a release, a ZIP bundle up to 512 MiB and confirm package review.";
            return RedirectToAction(nameof(LinuxPackages), new { clusterId });
        }

        if (!await RhelVmBundleAcquisition.Gate.WaitAsync(0, ct))
        {
            TempData["RhelBundleError"] = "Another bundle operation is running.";
            return RedirectToAction(nameof(LinuxPackages), new { clusterId });
        }
        try
        {
            await using var input = bundle.OpenReadStream();
            await RhelOfflineBundleStore.SaveAsync(release, input, ct);
            _logger.LogInformation("Administrator {User} uploaded RHEL {Release} offline bundle ({Bytes} bytes).",
                User.Identity?.Name, release, bundle.Length);
            TempData["RhelBundleSuccess"] = $"RHEL {release} bundle uploaded. ZIP inventory and SHA-256 checks passed.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (InvalidDataException)
        {
            TempData["RhelBundleError"] = "Invalid bundle. Check ZIP structure, release, RPMs, size and SHA256SUMS. Previous bundle was not replaced.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogWarning("RHEL {Release} bundle upload failed ({ErrorType}).", release, ex.GetType().Name);
            TempData["RhelBundleError"] = "Unable to store the bundle. Check available disk space and storage permissions.";
        }
        finally { RhelVmBundleAcquisition.Gate.Release(); }
        return RedirectToAction(nameof(LinuxPackages), new { clusterId });
    }

    [HttpPost("LinuxPackages/Remove")]
    [Authorize(Roles = BareProxRoles.Administrator, Policy = BareProxPermissions.SettingsManage)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveRhelBundle(string release, long expectedTicks, long expectedBytes,
        [FromServices] IFeatureService features, CancellationToken ct, int? clusterId = null)
    {
        if (!CanAcquireRhel()) return Forbid();
        if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
        if (release is not ("8" or "9" or "10") || expectedTicks <= 0 || expectedBytes <= 0)
            return BadRequest();
        if (!await RhelVmBundleAcquisition.Gate.WaitAsync(0, ct))
        {
            TempData["RhelBundleError"] = "Another bundle operation is running.";
            return RedirectToAction(nameof(LinuxPackages), new { clusterId });
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            if (RhelOfflineBundleStore.Remove(release, expectedTicks, expectedBytes))
            {
                _logger.LogInformation("Administrator {User} removed RHEL {Release} offline bundle.", User.Identity?.Name, release);
                TempData["RhelBundleSuccess"] = $"RHEL {release} bundle removed.";
            }
            else TempData["RhelBundleSuccess"] = $"RHEL {release} bundle is already absent.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogWarning("RHEL {Release} bundle removal failed ({ErrorType}).", release, ex.GetType().Name);
            TempData["RhelBundleError"] = "Bundle could not be removed or has changed. Refresh and check storage.";
        }
        finally { RhelVmBundleAcquisition.Gate.Release(); }
        return RedirectToAction(nameof(LinuxPackages), new { clusterId });
    }
}
