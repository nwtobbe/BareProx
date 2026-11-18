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
using BareProx.Services.Features;
using BareProx.Services.Migration;
using BareProx.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Reflection;

namespace BareProx.Controllers
{
    [Authorize]
    public class HomeController(
        IDbFactory dbFactory, IQueryDbFactory queryFactory, IFeatureService features,
        IAuthorizationService authorization, MigrationStoreDbContext migrationStore,
        MigrationStoreRoutingState migrationRouting, ILogger<HomeController> logger) : Controller
    {
        public async Task<IActionResult> Index(CancellationToken ct)
        {
            var canViewBackupJobs = (await authorization.AuthorizeAsync(User, resource: null,
                policyName: BareProxPermissions.BackupView)).Succeeded;
            ViewData["CanViewBackupJobs"] = canViewBackupJobs;
            var recentJobs = new List<DashboardJob>();
            if (canViewBackupJobs)
            {
                var since = DateTime.UtcNow.AddHours(-24);
                await using var db = await dbFactory.CreateAsync(ct);
                recentJobs = await db.Jobs.AsNoTracking()
                    .Where(j => j.StartedAt > since && (j.Status == "Failed" || j.Status == "Cancelled"))
                    .OrderByDescending(j => j.StartedAt)
                    .Select(j => new DashboardJob(j.StartedAt, j.Type, j.RelatedVm, j.Status, j.ErrorMessage))
                    .ToListAsync(ct);
            }
            var dashboard = await ReadDashboardClustersAsync(ct);

            DashboardMigration? migration = null;
            if ((await authorization.AuthorizeAsync(User, resource: null,
                policyName: BareProxPermissions.MigrationView)).Succeeded &&
                await features.IsEnabledAsync("ExperimentalExtra", ct))
            {
                migration = await ReadMigrationAsync(ct);
            }

            return View(new HomeDashboard(dashboard, recentJobs, migration));
        }

        // Read-only cached status: the 10-second Overview refresh MUST NOT
        // initiate a new Proxmox API request.
        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> ClusterStatus(CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return StatusCode(499);
            // Browser navigation may abort this GET. The small read-only EF
            // projection completes without inheriting RequestAborted.
            var clusters = await ReadDashboardClustersAsync(CancellationToken.None);
            if (ct.IsCancellationRequested) return StatusCode(499);
            return PartialView("_ClusterStatus", clusters);
        }

        private async Task<DashboardCluster[]> ReadDashboardClustersAsync(CancellationToken ct)
        {
            await using var db = await dbFactory.CreateAsync(ct);
            var configured = await db.ProxmoxClusters.AsNoTracking()
                .Include(c => c.Hosts).OrderBy(c => c.Name).ToListAsync(ct);
            await using var query = await queryFactory.CreateAsync(ct);
            var clusters = await query.InventoryClusterStatuses.AsNoTracking()
                .ToDictionaryAsync(s => s.ClusterId, ct);
            var nodes = await query.InventoryHostStatuses.AsNoTracking()
                .ToDictionaryAsync(s => (s.ClusterId, s.HostId), ct);
            return configured.Select(cluster => new DashboardCluster(
                cluster.Name, clusters.GetValueOrDefault(cluster.Id),
                cluster.Hosts.Select(host => new DashboardNode(
                    string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname,
                    nodes.GetValueOrDefault((cluster.Id, host.Id))))
                    .OrderBy(host => host.Name, StringComparer.OrdinalIgnoreCase).ToArray())).ToArray();
        }

        private async Task<DashboardMigration> ReadMigrationAsync(CancellationToken ct)
        {
            if (!migrationRouting.IsUnavailable)
            {
                try
                {
                    var counts = await migrationStore.Db.Set<MigrationQueueItem>().AsNoTracking()
                        .GroupBy(item => item.Status)
                        .Select(group => new { Status = group.Key, Count = group.Count() })
                        .ToListAsync(ct);
                    int waiting = 0, inProgress = 0, paused = 0, completed = 0, failed = 0, canceled = 0;
                    foreach (var row in counts)
                    {
                        var status = (row.Status ?? string.Empty).Trim().ToLowerInvariant();
                        if (status is "queued" or "automationpending" or "automationstaged")
                            waiting += row.Count;
                        else if (status is "paused" || status.EndsWith("shutdownpaused", StringComparison.Ordinal))
                            paused += row.Count;
                        else if (status is "done" or "completed")
                            completed += row.Count;
                        else if (status.EndsWith("failed", StringComparison.Ordinal))
                            failed += row.Count;
                        else if (status is "canceled" or "cancelled" or "automationcanceled" or "automationcancelled")
                            canceled += row.Count;
                        else if (status is "processing" or "running" or "automationstaging" or
                            "automationguestprep" or "automationpreparing" or "automationprepared" or
                            "automationcutover" or "automationwaitingforshutdown" or "automationshutdownresuming" or
                            "automationpoweredoff" or "automationsnapshot" or "automationimporting" or
                            "automationstarting" or "automationverifyingboot" or "automationverifyingguest" ||
                            status.StartsWith("automationnative", StringComparison.Ordinal))
                            inProgress += row.Count;
                    }
                    return new DashboardMigration(true, waiting, inProgress, paused, completed, failed, canceled);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Unable to read the dashboard migration summary.");
                }
            }
            return new DashboardMigration(false, 0, 0, 0, 0, 0, 0);
        }

        public IActionResult About()
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString();
            var licensePath = Path.Combine(Directory.GetCurrentDirectory(), "LICENSE");
            var licenseText = System.IO.File.Exists(licensePath)
                ? System.IO.File.ReadAllText(licensePath)
                : "License file not found.";

            ViewData["Version"] = version;
            ViewData["LicenseText"] = licenseText;
            return View();
        }

            [HttpGet]
            [AllowAnonymous]
            public IActionResult Privacy()
            {
                // If you want to pass dynamic info (version, contact), do it here
                ViewBag.ProductName = "BareProx";
                ViewBag.ContactEmail = "nwtobbe@gmail.com"; 
                return View();
            }

        public IActionResult Help() => View();
    }
}
