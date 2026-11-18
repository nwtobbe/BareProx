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
using Microsoft.AspNetCore.Authorization;
using BareProx.Models;
using BareProx.Services;
using BareProx.Services.Backup;
using BareProx.Services.Restore;
using BareProx.Services.Proxmox.Ops;
using BareProx.Services.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Controllers
{
    [Authorize]
    public class RestoreController : Controller
    {
        // Switched to factories for scoped usage
        private readonly IDbContextFactory<ApplicationDbContext> _dbf;
        private readonly IDbContextFactory<QueryDbContext> _qdbf; // Query DB for NetappSnapshots

        private readonly IBackupService _backupService;
        private readonly IRestoreService _restoreService;
        private readonly IAppTimeZoneService _tz;

        public RestoreController(
            IDbContextFactory<ApplicationDbContext> dbf,
            IDbContextFactory<QueryDbContext> qdbf,
            IBackupService backupService,
            IRestoreService restoreService,
            IAppTimeZoneService tz)
        {
            _dbf = dbf;
            _qdbf = qdbf;
            _backupService = backupService;
            _restoreService = restoreService;
            _tz = tz;
        }

        public async Task<IActionResult> Index(CancellationToken ct, string? datastore = null)
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);
            await using var qdb = await _qdbf.CreateDbContextAsync(ct);

            datastore = datastore?.Trim();
            ViewData["SelectedDatastore"] = datastore ?? string.Empty;

            // 1) All backup records (newest first)
            var backups = await db.BackupRecords
                .AsNoTracking()
                .OrderByDescending(r => r.TimeStamp)
                .ToListAsync(ct);

            if (backups.Count == 0)
                return View(new List<RestoreVmGroupViewModel>());

            var backupJobIds = backups.Select(r => r.JobId).Distinct().ToArray();
            var datastoresByJob = await db.Jobs.AsNoTracking()
                .Where(j => backupJobIds.Contains(j.Id) && j.Type == "Backup")
                .ToDictionaryAsync(j => j.Id, j => j.RelatedVm, ct);

            // 2) Match each backup to its own snapshot, never merely the last
            // snapshot of the job (different snapshots can share a JobId).
            var snaps = await qdb.NetappSnapshots
                .AsNoTracking()
                .ToListAsync(ct);

            var snapByJobAndName = snaps
                .GroupBy(s => (s.JobId, s.SnapshotName))
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(s => s.LastChecked).First()
                );
            // A stale "missing" observation is not an availability proof.
            // Fail open for display on unknown/stale state, but do not show
            // restore points known missing on BOTH primary and secondary.
            var absenceFreshSince = DateTime.UtcNow.AddMinutes(-8);

            // 3) Hostname -> Cluster mapping (main DB)
            var hostRows = await db.ProxmoxHosts
                .AsNoTracking()
                .Include(h => h.Cluster)
                .Select(h => new { h.Hostname, h.ClusterId, ClusterName = h.Cluster.Name })
                .ToListAsync(ct);

            var hostToCluster = hostRows
                .GroupBy(h => h.Hostname, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => new { ClusterId = g.First().ClusterId, ClusterName = g.First().ClusterName },
                    StringComparer.OrdinalIgnoreCase
                );

            // 4) Flatten for view
            var flat = new List<RestoreViewModel>(backups.Count);
            foreach (var r in backups)
            {
                snapByJobAndName.TryGetValue((r.JobId, r.SnapshotName), out var snap);
                if (snap is not null && snap.LastChecked >= absenceFreshSince &&
                    !snap.ExistsOnPrimary && !snap.ExistsOnSecondary)
                    continue; // Verified missing on all known ONTAP locations.

                var clusterInfo = hostToCluster.TryGetValue(r.HostName, out var hc)
                    ? hc
                    : new { ClusterId = 0, ClusterName = "(Unknown cluster)" };

                // Backup jobs record the Proxmox storage ID. Older records can fall back to the saved volume name.
                var datastoreName = datastoresByJob.GetValueOrDefault(r.JobId);
                if (string.IsNullOrWhiteSpace(datastoreName))
                    datastoreName = r.StorageName;

                flat.Add(new RestoreViewModel
                {
                    BackupId = r.Id,
                    JobId = r.JobId,
                    VmName = r.VmName,
                    VmId = r.VMID.ToString(),
                    SnapshotName = r.SnapshotName,
                    VolumeName = r.StorageName,
                    StorageName = datastoreName ?? string.Empty,
                    ClusterName = clusterInfo.ClusterName,
                    ClusterId = clusterInfo.ClusterId,
                    TimeStamp = _tz.ConvertUtcToApp(r.TimeStamp),
                    IsOnPrimary = snap?.ExistsOnPrimary ?? false,
                    PrimaryControllerId = snap?.PrimaryControllerId ?? 0,
                    IsOnSecondary = snap?.ExistsOnSecondary ?? false,
                    SecondaryControllerId = snap?.SecondaryControllerId
                });
            }

            ViewData["Datastores"] = flat.Select(point => point.StorageName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // 5) Filter restore points before selecting the newest backup for each VM.
            var grouped = flat
                .Where(point => string.IsNullOrEmpty(datastore) ||
                    string.Equals(point.StorageName, datastore, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => new { x.ClusterId, x.ClusterName, x.VmId, x.VmName })
                .Select(g => new RestoreVmGroupViewModel
                {
                    VmId = g.Key.VmId,
                    VmName = g.Key.VmName,
                    ClusterId = g.Key.ClusterId,
                    ClusterName = g.Key.ClusterName,
                    RestorePoints = g.OrderByDescending(x => x.TimeStamp).ToList()
                })
                .OrderBy(g => g.ClusterName)
                .ThenBy(g => g.VmName)
                .ToList();

            return View(grouped);
        }

        public async Task<IActionResult> Restore(
            int backupId,
            int clusterId,
            int controllerId,
            string target,
            CancellationToken ct)
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);
            await using var qdb = await _qdbf.CreateDbContextAsync(ct);

            var record = await db.BackupRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == backupId, ct);
            if (record == null) return NotFound();

            var cluster = await db.ProxmoxClusters
                .Include(c => c.Hosts)
                .FirstOrDefaultAsync(c => c.Id == clusterId, ct);
            if (cluster == null)
                return StatusCode(500, "Cluster not configured");

            var (actualVolume, resolvedControllerId, usedSecondary, snap) =
                await ResolveSourceAsync(db, qdb, record, controllerId, target, ct);

            var originalHost = cluster.Hosts
                .FirstOrDefault(h => string.Equals(h.Hostname, record.HostName, StringComparison.OrdinalIgnoreCase));

            var vm = new RestoreFormViewModel
            {
                BackupId = record.Id,
                ClusterId = clusterId,
                ControllerId = resolvedControllerId > 0 ? resolvedControllerId : controllerId, // prefer resolved
                // Reflect actual source side (where we will clone from)
                Target = usedSecondary ? "Secondary" : "Primary",
                VmId = record.VMID.ToString(),
                VmName = record.VmName,
                SnapshotName = record.SnapshotName,
                VolumeName = actualVolume,
                OriginalConfig = record.ConfigurationJson,
                CloneVolumeName = $"clone_{record.VMID}_{_tz.ConvertUtcToApp(DateTime.UtcNow):yyyy-MM-dd-HH-mm}",
                StartDisconnected = false,
                OriginalHostAddress = originalHost?.HostAddress,
                OriginalHostName = originalHost?.Hostname,
                UsedProxmoxSnapshot = record.UseProxmoxSnapshot,
                VmState = record.WithMemory
            };

            vm.HostOptions = cluster.Hosts
                .Select(h => new SelectListItem
                {
                    Value = h.HostAddress,
                    Text = $"{h.Hostname} ({h.HostAddress})"
                })
                .ToList();

            if (snap is not null && snap.LastChecked >= DateTime.UtcNow.AddMinutes(-8) &&
                !snap.ExistsOnPrimary && !snap.ExistsOnSecondary)
                return Conflict("This restore point is no longer present on either ONTAP location.");

            // Soft warnings for target availability based on the actual source side we resolved
            if (usedSecondary)
            {
                if (!(snap?.ExistsOnSecondary ?? false))
                {
                    TempData["Warning"] =
                        "Restoring from secondary without a confirmed secondary snapshot; using best-effort volume mapping.";
                }
            }
            else
            {
                if (!(snap?.ExistsOnPrimary ?? false))
                {
                    TempData["Warning"] =
                        "Restoring from primary without a confirmed primary snapshot; using SelectedVolumes/controller mapping.";
                }
            }

            return View(vm);
        }

        private static async Task<(string Volume, int ControllerId, bool Secondary, NetappSnapshot? Snapshot)> ResolveSourceAsync(
            ApplicationDbContext db, QueryDbContext qdb, BackupRecord record, int controllerId,
            string target, CancellationToken ct)
        {
            // Snapshot row for this job *and this snapshot name* (from Query DB)
            var snap = await qdb.NetappSnapshots
                .AsNoTracking()
                .Where(s => s.JobId == record.JobId && s.SnapshotName == record.SnapshotName)
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefaultAsync(ct);

            // Enabled SelectedNetappVolumes for lookups/fallbacks (main DB)
            var selectedVolumes = await db.SelectedNetappVolumes
                .AsNoTracking()
                .Where(v => v.Disabled != true)
                .ToListAsync(ct);

            // Helper: resolve volume + controller for target preference (snapshot-centric)
            (string volume, int resolvedControllerId, bool usedSecondary) ResolveSource()
            {
                var wantSecondary = string.Equals(target, "Secondary", StringComparison.OrdinalIgnoreCase);

                if (snap != null)
                {
                    // Prefer the requested side if available
                    if (wantSecondary)
                    {
                        if (snap.ExistsOnSecondary == true &&
                            snap.SecondaryControllerId.HasValue &&
                            !string.IsNullOrWhiteSpace(snap.SecondaryVolume))
                        {
                            return (snap.SecondaryVolume!, snap.SecondaryControllerId.Value, true);
                        }

                        // Asked for secondary but only primary exists → fall back to primary
                        if (snap.ExistsOnPrimary == true &&
                            snap.PrimaryControllerId > 0 &&
                            !string.IsNullOrWhiteSpace(snap.PrimaryVolume))
                        {
                            return (snap.PrimaryVolume, snap.PrimaryControllerId, false);
                        }
                    }
                    else
                    {
                        // PRIMARY target
                        if (snap.ExistsOnPrimary == true &&
                            snap.PrimaryControllerId > 0 &&
                            !string.IsNullOrWhiteSpace(snap.PrimaryVolume))
                        {
                            return (snap.PrimaryVolume, snap.PrimaryControllerId, false);
                        }

                        // Asked for primary but only secondary exists → fall back to secondary
                        if (snap.ExistsOnSecondary == true &&
                            snap.SecondaryControllerId.HasValue &&
                            !string.IsNullOrWhiteSpace(snap.SecondaryVolume))
                        {
                            return (snap.SecondaryVolume!, snap.SecondaryControllerId.Value, true);
                        }
                    }
                }

                // No usable NetappSnapshots row (or incomplete) — fall back to backup + SelectedVolumes.

                if (!string.IsNullOrWhiteSpace(record.StorageName))
                {
                    var sv = selectedVolumes.FirstOrDefault(v => v.Id == record.SelectedNetappVolumeId)
                        ?? selectedVolumes.FirstOrDefault(v => v.VolumeName == record.StorageName &&
                            (record.ControllerId <= 0 || v.NetappControllerId == record.ControllerId));
                    if (sv != null)
                    {
                        // We know which controller has this volume enabled; side is "best effort"
                        return (record.StorageName, sv.NetappControllerId, wantSecondary);
                    }
                }

                // Final fallback: original volume + incoming controllerId (if > 0)
                return (record.StorageName, record.ControllerId > 0 ? record.ControllerId : controllerId, wantSecondary);
            }

            var (actualVolume, resolvedControllerId, usedSecondary) = ResolveSource();

            // If still lacking a controller, try any enabled row for the chosen volume
            if (resolvedControllerId == 0)
            {
                resolvedControllerId = selectedVolumes
                    .FirstOrDefault(v => v.VolumeName == actualVolume)?.NetappControllerId ?? 0;
            }

            return (actualVolume, resolvedControllerId, usedSecondary, snap);
        }

        [HttpGet]
        [Authorize(Policy = BareProxPermissions.BackupRestore)]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> CheckNewVmid(int clusterId, string? hostAddress, int? vmid, int backupId, string? target,
            [FromServices] IProxmoxOpsService ops, CancellationToken ct)
        {
            if (!ModelState.IsValid || (vmid.HasValue && !RestoreService.IsValidNewRestoreVmid(vmid.Value)))
                return Json(new { available = false, message = "VMID must be between 100 and 999999999." });

            await using var db = await _dbf.CreateDbContextAsync(ct);
            var cluster = await db.ProxmoxClusters.Include(c => c.Hosts)
                .AsNoTracking().FirstOrDefaultAsync(c => c.Id == clusterId, ct);
            var host = cluster?.Hosts.FirstOrDefault(h => h.HostAddress == hostAddress);
            if (cluster == null || host == null)
                return Json(new { available = false, message = "Select a target host first." });
            try
            {
                var backup = await db.BackupRecords.AsNoTracking().SingleOrDefaultAsync(r => r.Id == backupId, ct);
                if (backup == null || target is not ("Primary" or "Secondary"))
                    return Json(new { available = false, message = "Select a valid restore point." });
                var id = await RestoreService.CheckNewRestoreVmidAsync(HttpContext.RequestServices,
                    ops, cluster, host.HostAddress, vmid, ct);
                if (target == "Primary")
                    await RestoreService.RequireNewPrimaryImageDirectoryAbsentAsync(HttpContext.RequestServices,
                        cluster, host, backup, id, ct);
                return Json(new { available = true, vmid = id, message = $"VMID {id} is available." });
            }
            catch (RestoreService.RestoreVmidConflictException ex)
            {
                return Json(new { available = false, message = ex.Message });
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Json(new { available = false, message = vmid.HasValue
                    ? $"VMID {vmid.Value} is in use or could not be verified."
                    : "Could not suggest an available VMID. Enter an ID and retry." });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> PerformRestore(
            RestoreFormViewModel model,
            CancellationToken ct)
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);

            var backup = await db.BackupRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == model.BackupId, ct);
            if (backup == null)
                return RedirectToAction(nameof(Index));

            // Load the selected cluster explicitly
            var cluster = await db.ProxmoxClusters
                .Include(c => c.Hosts)
                .FirstOrDefaultAsync(c => c.Id == model.ClusterId, ct);

            if (cluster == null)
            {
                TempData["Error"] = "Cluster not configured";
                return RedirectToAction(nameof(Index));
            }

            var originalHost = cluster.Hosts.FirstOrDefault(h =>
                string.Equals(h.Hostname, backup.HostName, StringComparison.OrdinalIgnoreCase));
            await using var qdb = await _qdbf.CreateDbContextAsync(ct);
            var (volume, controller, secondary, _) =
                await ResolveSourceAsync(db, qdb, backup, model.ControllerId, model.Target, ct);
            var resolvedTarget = secondary ? "Secondary" : "Primary";
            if (controller <= 0 || controller != model.ControllerId ||
                !string.Equals(resolvedTarget, model.Target, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(volume, model.VolumeName, StringComparison.Ordinal))
            {
                TempData["Error"] = "The restore source changed. Select the restore point again.";
                return RedirectToAction(nameof(Index));
            }
            model.VolumeName = volume;
            model.ControllerId = controller;
            model.Target = resolvedTarget;
            model.VmId = backup.VMID.ToString();
            if (!int.TryParse(model.VmId, out var sourceVmid) || sourceVmid <= 0)
            {
                TempData["Error"] = "The source VMID is invalid.";
                return RedirectToAction(nameof(Index));
            }
            model.VmName = backup.VmName ?? "";
            model.SnapshotName = backup.SnapshotName;
            model.OriginalConfig = backup.ConfigurationJson;
            model.OriginalHostAddress = originalHost?.HostAddress ?? "";
            model.OriginalHostName = originalHost?.Hostname ?? "";
            model.UsedProxmoxSnapshot = backup.UseProxmoxSnapshot;
            model.VmState = backup.WithMemory;
            model.RollbackSnapshot &= backup.UseProxmoxSnapshot;

            if (!Enum.IsDefined(model.RestoreType) ||
                (model.RestoreType == RestoreType.ReplaceOriginal && !model.ConfirmReplace))
            {
                TempData["Error"] = "Confirm replacement of the existing VM to continue.";
                return RedirectToAction(nameof(Index));
            }

            var targetHost = cluster.Hosts
                .FirstOrDefault(h => h.HostAddress == model.HostAddress);

            if (targetHost == null)
            {
                ModelState.AddModelError(nameof(model.HostAddress), "Select a valid host");
                model.HostOptions = cluster.Hosts
                    .Select(h => new SelectListItem
                    {
                        Value = h.HostAddress,
                        Text = $"{h.Hostname} ({h.HostAddress})"
                    })
                    .ToList();

                return View("Restore", model);
            }

            if (model.RestoreType == RestoreType.CreateNew &&
                string.IsNullOrWhiteSpace(model.NewVmName))
            {
                ModelState.AddModelError(nameof(model.NewVmName), "Enter a name for the new VM");
                model.HostOptions = cluster.Hosts
                    .Select(h => new SelectListItem
                    {
                        Value = h.HostAddress,
                        Text = $"{h.Hostname} ({h.HostAddress})"
                    })
                    .ToList();

                return View("Restore", model);
            }

            if (model.RestoreType == RestoreType.CreateNew)
            {
                if (!model.NewVmId.HasValue || !RestoreService.IsValidNewRestoreVmid(model.NewVmId.Value))
                    ModelState.AddModelError(nameof(model.NewVmId), "Enter a VMID between 100 and 999999999.");
                else
                {
                    try
                    {
                        await RestoreService.CheckNewRestoreVmidAsync(HttpContext.RequestServices,
                            HttpContext.RequestServices.GetRequiredService<IProxmoxOpsService>(),
                            cluster, targetHost.HostAddress, model.NewVmId, ct);
                        if (model.Target == "Primary")
                            await RestoreService.RequireNewPrimaryImageDirectoryAbsentAsync(HttpContext.RequestServices,
                                cluster, targetHost, backup, model.NewVmId.Value, ct);
                    }
                    catch (RestoreService.RestoreVmidConflictException ex)
                    {
                        ModelState.AddModelError(nameof(model.NewVmId), ex.Message);
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        ModelState.AddModelError(nameof(model.NewVmId),
                            $"VMID {model.NewVmId} is in use or could not be verified. Choose an available VMID and retry.");
                    }
                }
                if (ModelState[nameof(model.NewVmId)]?.Errors.Count > 0)
                {
                    model.HostOptions = cluster.Hosts.Select(h => new SelectListItem
                    {
                        Value = h.HostAddress,
                        Text = $"{h.Hostname} ({h.HostAddress})"
                    }).ToList();
                    return View("Restore", model);
                }
            }
            else
                model.NewVmId = null;

            var success = await _restoreService.RunRestoreAsync(model, ct);
            if (!success)
            {
                TempData["RestoreError"] = "A restore for this VM is already queued or running, or its identity could not be verified.";
                return RedirectToAction("Index", "Jobs");
            }
            TempData["Message"] = "Restore queued";
            return RedirectToAction(nameof(Index));
        }
    }
}
