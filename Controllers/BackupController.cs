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
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using BareProx.Services.Security;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BareProx.Controllers
{
    [Authorize]
    public class BackupController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IBackupService _backupService;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IQueryDbFactory _qdbf;
        private readonly ILogger<BackupController> _logger;
        private readonly IAppTimeZoneService _tz;

        public BackupController(
            ApplicationDbContext context,
            IBackupService backupService,
            IServiceScopeFactory scopeFactory,
            IQueryDbFactory qdbf,
            ILogger<BackupController> logger,
            IAppTimeZoneService tz)
        {
            _context = context;
            _backupService = backupService;
            _scopeFactory = scopeFactory;
            _qdbf = qdbf;
            _logger = logger;
            _tz = tz;
        }

        // One read-only projection for summary cards, schedule rows, and the attention banner.
        public async Task<IActionResult> Backup(CancellationToken ct)
        {
            var schedules = await _context.BackupSchedules.AsNoTracking()
                .OrderBy(s => s.Name).ThenBy(s => s.Id).ToListAsync(ct);
            var nowUtc = DateTime.UtcNow;
            var nowLocal = _tz.ConvertUtcToApp(nowUtc);
            var dashboard = new BackupDashboardViewModel
            {
                TimeZoneId = _tz.AppTimeZone.Id,
                NowLocal = nowLocal
            };

            var scheduleIds = schedules.Select(schedule => schedule.Id).ToArray();
            var scheduleIdSet = scheduleIds.ToHashSet();
            var cutoffUtc = nowUtc.AddHours(-24);
            // Older backup jobs lack scheduleId in their payload. Keep the recorded
            // BackupRecord association as a fallback for those historical jobs.
            var latestJobLinks = await _context.BackupRecords.AsNoTracking()
                .Where(record => record.ScheduleId.HasValue &&
                    scheduleIds.Contains(record.ScheduleId.Value))
                .GroupBy(record => record.ScheduleId!.Value)
                .Select(group => new { ScheduleId = group.Key, JobId = group.Max(record => record.JobId) })
                .ToListAsync(ct);
            var historicalIds = latestJobLinks.Select(link => link.JobId).ToArray();

            // One Jobs query serves current statistics, recent manual failures,
            // explicitly tagged scheduled jobs (including failures before any
            // BackupRecord exists), and the last known legacy job per schedule.
            var candidateJobs = await _context.Jobs.AsNoTracking()
                .Where(job => job.Type == "Backup" &&
                    (job.StartedAt >= cutoffUtc ||
                     historicalIds.Contains(job.Id) ||
                     (job.PayloadJson != null &&
                      job.PayloadJson.Contains("\"scheduleId\""))))
                .OrderByDescending(job => job.StartedAt).ThenByDescending(job => job.Id)
                .ToListAsync(ct);
            var availableJobs = candidateJobs.ToDictionary(job => job.Id);
            var recentJobs = candidateJobs.Where(job => job.StartedAt >= cutoffUtc).ToList();
            var latestBySchedule = new Dictionary<int, Job>();

            foreach (var link in latestJobLinks)
            {
                if (!availableJobs.TryGetValue(link.JobId, out var legacyJob)) continue;
                latestBySchedule[link.ScheduleId] = legacyJob;
            }
            foreach (var job in candidateJobs)
            {
                var payloadScheduleId = BackupJobScheduleId(job.PayloadJson);
                if (!payloadScheduleId.HasValue ||
                    !scheduleIdSet.Contains(payloadScheduleId.Value)) continue;

                var scheduleId = payloadScheduleId.Value;
                if (!latestBySchedule.TryGetValue(scheduleId, out var prior) ||
                    job.StartedAt > prior.StartedAt ||
                    (job.StartedAt == prior.StartedAt && job.Id > prior.Id))
                    latestBySchedule[scheduleId] = job;
            }

            // Fetch VM details only for the jobs actually displayed or counted,
            // not every historical schedule job inspected for latest-run linkage.
            var relevantJobs = recentJobs
                .Concat(latestBySchedule.Values)
                .DistinctBy(job => job.Id)
                .ToDictionary(job => job.Id);
            var relevantIds = relevantJobs.Keys.ToArray();
            var vmResults = await _context.JobVmResults.AsNoTracking()
                .Where(vm => relevantIds.Contains(vm.JobId))
                .Select(vm => new { vm.JobId, vm.Status })
                .ToListAsync(ct);
            var resultsByJob = vmResults.ToLookup(vm => vm.JobId);
            var statusByJob = relevantJobs.Values.ToDictionary(job => job.Id,
                job => BackupDashboardStatus(job.Status, resultsByJob[job.Id].Select(row => row.Status)));

            dashboard.Runs24h = recentJobs.Count;
            dashboard.Succeeded24h = recentJobs.Count(job =>
                statusByJob.GetValueOrDefault(job.Id) == "Succeeded");
            dashboard.Warnings24h = recentJobs.Count(job =>
                statusByJob.GetValueOrDefault(job.Id) == "Warnings");
            dashboard.Failed24h = recentJobs.Count(job =>
                statusByJob.GetValueOrDefault(job.Id) == "Failed");
            dashboard.Running24h = recentJobs.Count(job =>
                statusByJob.GetValueOrDefault(job.Id) is "Running" or "Pending");

            // These are distinct recorded backup snapshot identities; BackupRecord
            // does not store per-snapshot lock state. Show policy-enabled schedules,
            // never misrepresent them as locked snapshot counts.
            dashboard.TrackedSnapshots = await _context.BackupRecords.AsNoTracking()
                .Where(record => record.SnapshotName != null && record.SnapshotName != "")
                .Select(record => new { record.ControllerId, record.VolumeUuid, record.SnapshotName })
                .Distinct().CountAsync(ct);
            dashboard.LockingSchedules = schedules.Count(s => s.EnableLocking);

            var disksByStorage = new Dictionary<(int ClusterId, string Storage), HashSet<int>>();
            var allVmKeys = new HashSet<(int ClusterId, int VmId)>();
            try
            {
                await using var qdb = await _qdbf.CreateAsync(ct);
                var vms = await qdb.InventoryVms.AsNoTracking()
                    .Where(vm => !vm.IsTemplate)
                    .Select(vm => new { vm.ClusterId, vm.VmId }).ToListAsync(ct);
                foreach (var vm in vms)
                    allVmKeys.Add((vm.ClusterId, vm.VmId));

                var usedStorages = schedules.Select(schedule => schedule.StorageName)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var disks = await qdb.InventoryVmDisks.AsNoTracking()
                    .Where(disk => usedStorages.Contains(disk.StorageId))
                    .Select(disk => new { disk.ClusterId, disk.VmId, disk.StorageId }).ToListAsync(ct);
                foreach (var disk in disks)
                {
                    if (!allVmKeys.Contains((disk.ClusterId, disk.VmId))) continue;
                    var key = (disk.ClusterId, disk.StorageId.ToLowerInvariant());
                    if (!disksByStorage.TryGetValue(key, out var ids))
                        disksByStorage[key] = ids = new HashSet<int>();
                    ids.Add(disk.VmId);
                }
                dashboard.TotalVms = allVmKeys.Count;
                dashboard.InventoryAvailable = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Backup dashboard VM inventory unavailable");
            }

            var selectedVolumes = await _context.SelectedNetappVolumes.AsNoTracking()
                .Select(v => new { v.NetappControllerId, v.Uuid, v.VolumeName })
                .ToListAsync(ct);
            var snapMirrors = await _context.SnapMirrorRelations.AsNoTracking()
                .Select(rel => new
                {
                    rel.SourceControllerId, rel.SourceVolume,
                    rel.DestinationVolume, rel.DestinationControllerId
                }).ToListAsync(ct);
            var controllers = await _context.NetappControllers.AsNoTracking()
                .ToDictionaryAsync(controller => controller.Id, controller => controller.Hostname, ct);

            var covered = new HashSet<(int ClusterId, int VmId)>();
            // Payload scheduleId wins whenever a newer run never created a snapshot.
            foreach (var schedule in schedules)
            {
                var row = new BackupScheduleDashboardRow
                {
                    Schedule = schedule,
                    When = DescribeBackupSchedule(schedule),
                    NextRunLocal = NextBackupRunLocal(schedule, nowUtc, _tz.AppTimeZone)
                };
                if (latestBySchedule.TryGetValue(schedule.Id, out var job))
                {
                    row.LastJobId = job.Id;
                    row.LastStatus = statusByJob.GetValueOrDefault(job.Id) ?? "Unknown";
                    row.LastStartedLocal = _tz.ConvertUtcToApp(job.StartedAt);
                    if (job.CompletedAt.HasValue && job.CompletedAt.Value >= job.StartedAt)
                        row.LastDuration = job.CompletedAt.Value - job.StartedAt;
                }

                var storageKey = (schedule.ClusterId, (schedule.StorageName ?? "").ToLowerInvariant());
                if (disksByStorage.TryGetValue(storageKey, out var storedVms))
                {
                    var excludes = schedule.IsApplicationAware
                        ? (schedule.ExcludedVmIds ?? "").Split(',',
                            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Where(id => int.TryParse(id, out _))
                            .Select(int.Parse).ToHashSet()
                        : new HashSet<int>();
                    row.ExcludedCount = storedVms.Count(excludes.Contains);
                    row.VmCount = storedVms.Count - row.ExcludedCount;
                    if (schedule.IsEnabled)
                    {
                        dashboard.ExcludedSelections += row.ExcludedCount;
                        foreach (var vmId in storedVms)
                            if (!excludes.Contains(vmId)) covered.Add((schedule.ClusterId, vmId));
                    }
                }

                if (schedule.ReplicateToSecondary)
                {
                    var volume = selectedVolumes.FirstOrDefault(v =>
                        v.NetappControllerId == schedule.ControllerId &&
                        (!string.IsNullOrWhiteSpace(schedule.VolumeUuid) &&
                         string.Equals(v.Uuid, schedule.VolumeUuid, StringComparison.OrdinalIgnoreCase)));
                    volume ??= selectedVolumes.FirstOrDefault(v =>
                        v.NetappControllerId == schedule.ControllerId &&
                        string.Equals(v.VolumeName, schedule.StorageName, StringComparison.OrdinalIgnoreCase));
                    var relation = snapMirrors.FirstOrDefault(rel =>
                        rel.SourceControllerId == schedule.ControllerId &&
                        string.Equals(rel.SourceVolume, volume?.VolumeName, StringComparison.OrdinalIgnoreCase));
                    row.ReplicationTarget = relation is null
                        ? "Configured secondary (target unavailable)"
                        : relation.DestinationVolume + " (" +
                            controllers.GetValueOrDefault(relation.DestinationControllerId, "secondary") + ")";
                }

                dashboard.Schedules.Add(row);
            }
            dashboard.CoveredVms = covered.Count;

            return View(dashboard);
        }

        // New backup jobs persist scheduleId in JSON. Legacy jobs may have
        // no field or malformed, manually interpolated payload; never throw.
        private static int? BackupJobScheduleId(string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload) ||
                !payload.Contains("\"scheduleId\"", StringComparison.Ordinal))
                return null;
            try
            {
                using var json = JsonDocument.Parse(payload);
                if (json.RootElement.ValueKind != JsonValueKind.Object ||
                    !json.RootElement.TryGetProperty("scheduleId", out var element))
                    return null;
                return element.ValueKind == JsonValueKind.Number &&
                    element.TryGetInt32(out var id) && id > 0 ? id : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string BackupDashboardStatus(string? status, IEnumerable<string?> vmStatuses)
        {
            var vm = vmStatuses.ToArray();
            if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase) ||
                vm.Any(value => value is "Failed" or "Error")) return "Failed";
            if (status?.Contains("warn", StringComparison.OrdinalIgnoreCase) == true ||
                vm.Any(value => string.Equals(value, "Warning", StringComparison.OrdinalIgnoreCase)))
                return "Warnings";
            if (string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase))
                return "Succeeded";
            if (string.Equals(status, "Running", StringComparison.OrdinalIgnoreCase) ||
                status?.StartsWith("Waiting", StringComparison.OrdinalIgnoreCase) == true)
                return "Running";
            return status ?? "Pending";
        }

        private static string[] BackupDays(BackupSchedule schedule)
        {
            var text = schedule.Schedule == "Hourly"
                ? (schedule.Frequency ?? "").Split('|', 2, StringSplitOptions.TrimEntries).Skip(1).FirstOrDefault()
                : schedule.Frequency;
            var selected = (text ?? "").Split(',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            // The scheduler treats an empty Daily/Weekly day list as every day,
            // including older Weekly schedules created before day validation.
            return selected.Length == 0 &&
                (schedule.Schedule is "Daily" or "Weekly" ||
                 (schedule.Schedule == "Hourly" &&
                  !(schedule.Frequency ?? "").Contains('|')))
                ? WeekdayCodes
                : WeekdayCodes.Where(day => selected.Contains(day, StringComparer.OrdinalIgnoreCase)).ToArray();
        }

        private static string DescribeBackupSchedule(BackupSchedule schedule)
        {
            var days = BackupDays(schedule);
            var description = days.Length == 7 ? "Every day" :
                days.SequenceEqual(WeekdayCodes.Take(5)) ? "Mon–Fri" :
                days.Length == 0 ? "No days" : string.Join(", ", days);
            if (schedule.Schedule == "Hourly")
            {
                var range = (schedule.Frequency ?? "").Split('|', 2)[0].Split('-', 2);
                if (range.Length != 2 || !int.TryParse(range[0], out var first) ||
                    !int.TryParse(range[1], out var last)) return "Hourly schedule incomplete";
                return (days.Length == 7 ? "Every hour" : description + ", every hour") +
                    $" {first:00}:00–{last:00}:00";
            }
            if (!schedule.TimeOfDay.HasValue) return "Schedule incomplete";
            var time = schedule.TimeOfDay.Value.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
            return schedule.Schedule == "Weekly"
                ? description + " at " + time
                : description + " at " + time;
        }

        private static DateTime? NextBackupRunLocal(BackupSchedule schedule, DateTime nowUtc, TimeZoneInfo zone)
        {
            var now = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
            var allowed = BackupDays(schedule);
            if (allowed.Length == 0) return null;
            int? firstHour = null, lastHour = null;
            if (schedule.Schedule == "Hourly")
            {
                var parts = (schedule.Frequency ?? "").Split('|', 2)[0].Split('-', 2);
                if (parts.Length != 2 || !int.TryParse(parts[0], out var start) ||
                    !int.TryParse(parts[1], out var end) || start < 0 || end > 23 || start > end)
                    return null;
                firstHour = start; lastHour = end;
            }
            else if (schedule.Schedule is not ("Daily" or "Weekly") || !schedule.TimeOfDay.HasValue)
                return null;

            for (var d = 0; d < 8; d++)
            {
                var day = now.Date.AddDays(d);
                if (!allowed.Contains(day.ToString("ddd", CultureInfo.InvariantCulture),
                    StringComparer.OrdinalIgnoreCase)) continue;
                var start = firstHour ?? schedule.TimeOfDay!.Value.Hours;
                var end = lastHour ?? start;
                for (var hour = start; hour <= end; hour++)
                {
                    var local = day.AddHours(hour);
                    if (!firstHour.HasValue) local = local.AddMinutes(schedule.TimeOfDay!.Value.Minutes);
                    if (zone.IsInvalidTime(local)) continue;
                    var utc = TimeZoneInfo.ConvertTimeToUtc(
                        DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
                    if (utc > nowUtc) return local;
                }
            }
            return null;
        }

        // ---------- helpers ----------
        private static string? NormalizeRecipients(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var parts = raw
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => p.Trim())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return parts.Length == 0 ? null : string.Join(",", parts);
        }

        private static readonly string[] WeekdayCodes = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };

        private static List<string> NormalizeWeekdays(IEnumerable<string>? requested)
        {
            var chosen = new HashSet<string>(requested ?? Enumerable.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
            return WeekdayCodes.Where(chosen.Contains).ToList();
        }

        private static string HourlyFrequency(ScheduleEntry schedule)
        {
            var range = $"{schedule.StartHour}-{schedule.EndHour}";
            var days = NormalizeWeekdays(schedule.DaysOfWeek);
            // Legacy hourly schedules are simply "8-18" and mean all weekdays.
            return days.Count == WeekdayCodes.Length || days.Count == 0
                ? range
                : range + "|" + string.Join(",", days);
        }

        private static long ToHours(int? count, string? unit)
        {
            var c = count.GetValueOrDefault(0);
            if (c <= 0) return 0;
            return unit switch
            {
                "Hours" => c,
                "Days" => (long)c * 24,
                "Weeks" => (long)c * 7 * 24,
                _ => 0
            };
        }

        // Server authority for both Create and Edit. Never silently turn an
        // invalid requested snapshot lock into an unlocked saved schedule.
        private void ValidateScheduleForm(CreateScheduleRequest model)
        {
            var schedule = model.SingleSchedule;
            if (schedule == null)
            {
                ModelState.AddModelError(nameof(model.SingleSchedule), "Choose schedule settings.");
                return;
            }
            if (schedule.Type is not ("Hourly" or "Daily" or "Weekly"))
                ModelState.AddModelError("SingleSchedule.Type", "Choose Hourly, Daily or Weekly.");

            var days = NormalizeWeekdays(schedule.DaysOfWeek);
            if (days.Count == 0 || (schedule.Type == "Weekly" && days.Count != 1))
                ModelState.AddModelError("SingleSchedule.DaysOfWeek",
                    schedule.Type == "Weekly" ? "Select exactly one weekday." : "Select at least one weekday.");
            schedule.DaysOfWeek = days;

            if (schedule.Type == "Hourly")
            {
                if (schedule.StartHour is not (>= 0 and <= 23) ||
                    schedule.EndHour is not (>= 0 and <= 23) ||
                    schedule.StartHour > schedule.EndHour)
                    ModelState.AddModelError("SingleSchedule.EndHour",
                        "End hour must not be earlier than start hour; both hours must be 0–23.");
            }
            else if ((schedule.Type is "Daily" or "Weekly") &&
                !TimeSpan.TryParseExact(schedule.Time, @"hh\:mm", CultureInfo.InvariantCulture, out _))
            {
                ModelState.AddModelError("SingleSchedule.Time", "Choose a valid time.");
            }

            if (model.IsApplicationAware && model.EnableIoFreeze == model.UseProxmoxSnapshot)
                ModelState.AddModelError(nameof(model.EnableIoFreeze),
                    "Choose either I/O freeze or a Proxmox VM snapshot.");

            if (model.NotificationsEnabled && !string.IsNullOrWhiteSpace(model.NotificationEmails) &&
                model.NotificationEmails.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                    .Any(address => !Regex.IsMatch(address.Trim(), @"^[^\s@,;]+@[^\s@,;]+\.[^\s@,;]+$")))
                ModelState.AddModelError(nameof(model.NotificationEmails), "Enter valid email recipients.");

            if (model.ReplicateToSecondary &&
                (model.ReplicableVolumes == null ||
                 !model.ReplicableVolumes.Contains(model.StorageName ?? "", StringComparer.OrdinalIgnoreCase)))
                ModelState.AddModelError(nameof(model.ReplicateToSecondary),
                    "Replication is unavailable for the selected volume.");

            if (!model.EnableLocking) return;

            if (model.VolumeMeta == null ||
                !model.VolumeMeta.TryGetValue(model.StorageName ?? "", out var volume) ||
                !volume.SnapshotLockingEnabled)
                ModelState.AddModelError(nameof(model.EnableLocking),
                    "Snapshot locking is unavailable for the selected volume.");

            if (model.LockRetentionUnit is not ("Hours" or "Days" or "Weeks"))
                ModelState.AddModelError(nameof(model.LockRetentionUnit), "Choose hours, days or weeks.");

            var lockHours = ToHours(model.LockRetentionCount, model.LockRetentionUnit);
            var retentionHours = ToHours(schedule.RetentionCount, schedule.RetentionUnit);
            if (model.LockRetentionCount is null or <= 0 ||
                lockHours <= 0 || lockHours > 30 * 24 ||
                retentionHours <= 0 || lockHours >= retentionHours)
                ModelState.AddModelError(nameof(model.LockRetentionCount),
                    "Lock duration must be less than retention and at most 30 days.");
        }

        private async Task<(bool configured, bool defaultOnSuccess, string defaultSeverity, string? defaultRecipients)>
            GetEmailSettingsAsync(CancellationToken ct)
        {
            var es = await _context.EmailSettings.AsNoTracking().OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
            if (es == null)
                return (false, false, BackupNotificationSeverity.None, null);

            var configured = es.Enabled == true && !string.IsNullOrWhiteSpace(es.SmtpHost);
            var onSuccess = es.OnBackupSuccess == true;
            var severity = BackupNotificationSeverity.Resolve(es.BackupNotificationSeverity, es.OnBackupFailure);
            var recipients = string.IsNullOrWhiteSpace(es.DefaultRecipients) ? null : NormalizeRecipients(es.DefaultRecipients);

            return (configured, onSuccess, severity, recipients);
        }

        // ---------- CREATE ----------
        [HttpGet]
        public async Task<IActionResult> CreateSchedule(CancellationToken ct)
        {
            var model = new CreateScheduleRequest();

            // Email availability + defaults
            var (emailConfigured, defSuccess, defSeverity, defRecipients) = await GetEmailSettingsAsync(ct);
            model.EmailConfigured = emailConfigured;
            ViewBag.EmailConfigured = emailConfigured;

            model.NotificationsEnabled = emailConfigured;
            model.NotifyOnSuccess = emailConfigured && defSuccess;
            model.NotificationSeverity = emailConfigured ? defSeverity : BackupNotificationSeverity.None;
            if (emailConfigured && !string.IsNullOrWhiteSpace(defRecipients))
                model.NotificationEmails = defRecipients;

            // Inventory from Query DB
            var (combinedStorage, volumeMeta, replicableVolumes) = await LoadInventoryForCreateEditAsync(ct);

            model.StorageOptions = combinedStorage
                .Where(kvp => kvp.Value.Any())
                .Select(kvp => kvp.Key)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .Select(s => new SelectListItem { Text = s, Value = s })
                .ToList();

            model.VmsByStorage = combinedStorage.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value.Select(vm => new SelectListItem
                {
                    Value = vm.Id.ToString(),
                    Text = $"{vm.Id} — {vm.Name}" + (string.IsNullOrWhiteSpace(vm.HostName) ? "" : $" · {vm.HostName}")
                }).ToList(),
                StringComparer.OrdinalIgnoreCase);

            model.AllVms = new List<SelectListItem>();
            model.ReplicableVolumes = replicableVolumes;
            model.VolumeMeta = volumeMeta;

            // Pick first storage by default
            if (model.StorageOptions.Count > 0 && string.IsNullOrEmpty(model.StorageName))
                model.StorageName = model.StorageOptions[0].Value;

            // Prefill ClusterId/ControllerId/SelectedNetappVolumeId/VolumeUuid from VolumeMeta (if available)
            if (!string.IsNullOrWhiteSpace(model.StorageName) &&
                volumeMeta.TryGetValue(model.StorageName, out var vmMeta))
            {
                model.ClusterId = vmMeta.ClusterId;
                model.ControllerId = vmMeta.ControllerId;
                if (vmMeta.SelectedNetappVolumeId.HasValue)
                    model.SelectedNetappVolumeId = vmMeta.SelectedNetappVolumeId;
                model.VolumeUuid = vmMeta.VolumeUuid; // carry UUID to UI
            }

            return View(model);
        }


        // ---------- EDIT ----------
        [HttpGet]
        public async Task<IActionResult> EditSchedule(int id, CancellationToken ct)
        {
            var schedule = await _context.BackupSchedules.FindAsync(id, ct);
            if (schedule == null) return NotFound();

            var (emailConfigured, _defSuccess, _defSeverity, defRecipients) = await GetEmailSettingsAsync(ct);
            ViewBag.EmailConfigured = emailConfigured;

            var (combinedStorage, volumeMeta, replicableVolumes) = await LoadInventoryForCreateEditAsync(ct);

            // Build storage options based on the *resolved* VolumeMeta, not name matching
            var storageOptions = combinedStorage
                .Where(kvp =>
                    kvp.Value.Any() &&
                    volumeMeta.TryGetValue(kvp.Key, out var m) &&
                    m.SelectedNetappVolumeId.HasValue)
                .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kvp => new SelectListItem { Text = kvp.Key, Value = kvp.Key })
                .ToList();

            // Ensure the schedule's current storage is present even if mapping changed
            if (!string.IsNullOrWhiteSpace(schedule.StorageName) &&
                !storageOptions.Any(o => o.Value.Equals(schedule.StorageName, StringComparison.OrdinalIgnoreCase)) &&
                combinedStorage.ContainsKey(schedule.StorageName))
            {
                storageOptions.Insert(0, new SelectListItem
                {
                    Text = schedule.StorageName,
                    Value = schedule.StorageName
                });
            }

            // Limit VMs-by-storage to the storages we allow in the dropdown
            var allowedStorageKeys = new HashSet<string>(
                storageOptions.Select(o => o.Value),
                StringComparer.OrdinalIgnoreCase);

            var vmsByStorage = combinedStorage
                .Where(kvp => allowedStorageKeys.Contains(kvp.Key) && kvp.Value.Any())
                .ToDictionary(
                    kvp => kvp.Key,
                    kvp => kvp.Value
                        .OrderBy(vm => vm.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(vm => new SelectListItem
                        {
                            Value = vm.Id.ToString(),
                            Text = $"{vm.Id} — {vm.Name}" + (string.IsNullOrWhiteSpace(vm.HostName) ? "" : $" · {vm.HostName}")
                        })
                        .ToList(),
                    StringComparer.OrdinalIgnoreCase);

            // Pull everything we can from VolumeMeta for the currently selected storage
            VolumeMeta? vmMeta = null;
            volumeMeta.TryGetValue(schedule.StorageName, out vmMeta);

            // Hourly frequency is "start-end" (legacy) or "start-end|Mon,Wed".
            var frequencyPieces = (schedule.Frequency ?? string.Empty)
                .Split('|', 2, StringSplitOptions.TrimEntries);
            var savedDayCodes = string.Equals(schedule.Schedule, "Hourly", StringComparison.OrdinalIgnoreCase)
                ? (frequencyPieces.Length > 1 ? frequencyPieces[1] : string.Empty)
                : (schedule.Frequency ?? string.Empty);
            int? startHour = null, endHour = null;
            if (string.Equals(schedule.Schedule, "Hourly", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(schedule.Frequency))
            {
                var parts = frequencyPieces[0].Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length == 2)
                {
                    if (int.TryParse(parts[0], out var sh)) startHour = sh;
                    if (int.TryParse(parts[1], out var eh)) endHour = eh;
                }
            }

            var model = new CreateScheduleRequest
            {
                Id = schedule.Id,
                Name = schedule.Name,
                StorageName = schedule.StorageName,
                IsEnabled = schedule.IsEnabled,

                IsApplicationAware = schedule.IsApplicationAware,
                EnableIoFreeze = schedule.EnableIoFreeze,
                UseProxmoxSnapshot = schedule.UseProxmoxSnapshot,
                WithMemory = schedule.WithMemory,
                ReplicateToSecondary = schedule.ReplicateToSecondary,

                EnableLocking = schedule.EnableLocking,
                LockRetentionCount = schedule.LockRetentionCount,
                LockRetentionUnit = schedule.LockRetentionUnit,

                NotificationsEnabled = schedule.NotificationsEnabled,
                NotifyOnSuccess = schedule.NotifyOnSuccess,
                NotificationSeverity = BackupNotificationSeverity.Resolve(schedule.NotificationSeverity, schedule.NotifyOnError),
                NotificationEmails = string.IsNullOrWhiteSpace(schedule.NotificationEmails)
                                        ? defRecipients
                                        : schedule.NotificationEmails,
                EmailConfigured = emailConfigured,

                SelectedNetappVolumeId = schedule.SelectedNetappVolumeId,

                ExcludedVmIds = schedule.ExcludedVmIds?
                    .Split(',', StringSplitOptions.RemoveEmptyEntries).ToList()
                    ?? new List<string>(),

                StorageOptions = storageOptions,
                VmsByStorage = vmsByStorage,
                AllVms = new List<SelectListItem>(),
                ReplicableVolumes = replicableVolumes,

                VolumeMeta = volumeMeta,

                // Prefer live VolumeMeta, fall back to values persisted on the schedule
                ClusterId = vmMeta?.ClusterId ?? schedule.ClusterId,
                ControllerId = vmMeta?.ControllerId ?? schedule.ControllerId,
                VolumeUuid = vmMeta?.VolumeUuid, // carry UUID into the edit model

                SingleSchedule = new ScheduleEntry
                {
                    Label = schedule.Name,
                    Type = schedule.Schedule,
                    DaysOfWeek = NormalizeWeekdays(savedDayCodes
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
                    Time = schedule.TimeOfDay?.ToString(@"hh\:mm"),
                    StartHour = string.Equals(schedule.Schedule, "Hourly", StringComparison.OrdinalIgnoreCase) ? startHour : (int?)null,
                    EndHour = string.Equals(schedule.Schedule, "Hourly", StringComparison.OrdinalIgnoreCase) ? endHour : (int?)null,
                    RetentionCount = schedule.RetentionCount,
                    RetentionUnit = schedule.RetentionUnit
                }
            };

            // If locking toggle is off, null out lock settings in the view model
            if (!model.EnableLocking)
            {
                model.LockRetentionCount = null;
                model.LockRetentionUnit = null;
            }

            // If schedule didn’t store SelectedNetappVolumeId, try to derive it from VolumeMeta
            if (model.SelectedNetappVolumeId == null &&
                vmMeta?.SelectedNetappVolumeId is int selId)
            {
                model.SelectedNetappVolumeId = selId;
            }

            ViewData["ScheduleId"] = id;
            // SchedulerService stores LastRun in the application time zone,
            // without a UTC DateTimeKind. Interpret it as wall-clock local
            // time in that configured zone before serializing the UTC instant.
            ViewData["LastRunAtUtc"] = schedule.LastRun.HasValue
                ? TimeZoneInfo.ConvertTimeToUtc(
                    DateTime.SpecifyKind(schedule.LastRun.Value, DateTimeKind.Unspecified),
                    _tz.AppTimeZone).ToString("o")
                : null;
            // A backup record identifies the latest recorded VM job, not necessarily
            // the aggregate outcome of the whole scheduled run.
            var latestBackup = await _context.BackupRecords.AsNoTracking()
                .Where(record => record.ScheduleId == id)
                .OrderByDescending(record => record.TimeStamp)
                .Select(record => new { Status = record.Job.Status })
                .FirstOrDefaultAsync(ct);
            ViewData["LastRunStatus"] = latestBackup == null
                ? "Status not recorded"
                : "Latest recorded VM job: " + latestBackup.Status;
            return View("EditSchedule", model);
        }



        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateSchedule(CreateScheduleRequest model, CancellationToken ct)
        {
            // Switch required fields depending on schedule type
            if (model.SingleSchedule != null)
            {
                var prefix = nameof(model.SingleSchedule) + ".";
                if (string.Equals(model.SingleSchedule.Type, "Hourly", StringComparison.OrdinalIgnoreCase))
                {
                    ModelState.Remove(prefix + nameof(model.SingleSchedule.DaysOfWeek));
                    ModelState.Remove(prefix + nameof(model.SingleSchedule.Time));
                }
                else
                {
                    ModelState.Remove(prefix + nameof(model.SingleSchedule.StartHour));
                    ModelState.Remove(prefix + nameof(model.SingleSchedule.EndHour));
                }
            }

            await RehydrateCreateEditViewBitsAsync(model, ct);
            ValidateScheduleForm(model);
            if (!ModelState.IsValid)
                return View(model);

            var s = model.SingleSchedule;

            // Enforce app-aware dependencies
            if (!model.IsApplicationAware)
            {
                model.EnableIoFreeze = false;
                model.UseProxmoxSnapshot = false;
                model.WithMemory = false;
                model.ExcludedVmIds = null;
            }
            else if (!model.UseProxmoxSnapshot)
            {
                model.WithMemory = false;
            }

            // Email gating
            var (emailConfigured, _, _, _) = await GetEmailSettingsAsync(ct);
            ViewBag.EmailConfigured = emailConfigured;
            if (!emailConfigured) model.NotificationsEnabled = false;

            if (!model.NotificationsEnabled)
            {
                model.NotifyOnSuccess = false;
                model.NotificationSeverity = BackupNotificationSeverity.None;
                model.NotificationEmails = null;
            }

            // Ensure view bits exist for validation error round-trips
            if (model.VmsByStorage == null || model.VmsByStorage.Count == 0 ||
                model.VolumeMeta == null || model.VolumeMeta.Count == 0)
            {
                await RehydrateCreateEditViewBitsAsync(model, ct);
            }

            // Sanitize Excluded VM IDs against current storage’s VM list
            if (model.VmsByStorage != null &&
                !string.IsNullOrWhiteSpace(model.StorageName) &&
                model.VmsByStorage.TryGetValue(model.StorageName, out var validSelectList))
            {
                var validIds = new HashSet<string>(validSelectList.Select(i => i.Value));
                model.ExcludedVmIds = (model.ExcludedVmIds ?? new List<string>())
                    .Where(validIds.Contains)
                    .Distinct()
                    .ToList();
            }
            else
            {
                model.ExcludedVmIds = null;
            }

            // Parse time of day (non-hourly)
            TimeSpan? timeOfDay = null;
            if (!string.Equals(s.Type, "Hourly", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(s.Time) &&
                TimeSpan.TryParse(s.Time, out var parsedTime))
            {
                timeOfDay = parsedTime;
            }

            var lockingEnabled = false;
            int? lockCount = null;
            string? lockUnit = null;

            if (model.EnableLocking)
            {
                lockingEnabled = true; // already checked against the live volume and retention
                lockCount = model.LockRetentionCount;
                lockUnit = model.LockRetentionUnit;
            }

            // Selected volume id from model or meta
            int? selectedVolumeId = model.SelectedNetappVolumeId;
            if (selectedVolumeId == null &&
                model.VolumeMeta != null &&
                model.StorageName != null &&
                model.VolumeMeta.TryGetValue(model.StorageName, out var metaForSel) &&
                metaForSel.SelectedNetappVolumeId.HasValue)
            {
                selectedVolumeId = metaForSel.SelectedNetappVolumeId;
            }

            // Volume UUID from model or meta
            string? volumeUuid = model.VolumeUuid;
            if (string.IsNullOrWhiteSpace(volumeUuid) &&
                model.VolumeMeta != null &&
                model.StorageName != null &&
                model.VolumeMeta.TryGetValue(model.StorageName, out var metaForUuid))
            {
                volumeUuid = metaForUuid.VolumeUuid; // NEW
            }

            // Notifications
            var notifEnabled = model.NotificationsEnabled;
            var notifyOnSuccessFlag = notifEnabled && (model.NotifyOnSuccess == true);
            var notifySeverity = notifEnabled ? model.NotificationSeverity : BackupNotificationSeverity.None;
            var notifyOnErrorFlag = notifySeverity != BackupNotificationSeverity.None;
            var notifyEmails = notifEnabled ? NormalizeRecipients(model.NotificationEmails) : null;

            // Build entity ONCE (no duplicate variable)
            var schedule = new BackupSchedule
            {
                Name = model.Name,
                StorageName = model.StorageName,
                IsEnabled = model.IsEnabled,

                Schedule = s.Type,
                Frequency = string.Equals(s.Type, "Hourly", StringComparison.OrdinalIgnoreCase)
                                ? HourlyFrequency(s)
                                : string.Join(",", s.DaysOfWeek ?? Enumerable.Empty<string>()),
                TimeOfDay = string.Equals(s.Type, "Hourly", StringComparison.OrdinalIgnoreCase) ? (TimeSpan?)null : timeOfDay,

                IsApplicationAware = model.IsApplicationAware,
                EnableIoFreeze = model.EnableIoFreeze,
                UseProxmoxSnapshot = model.UseProxmoxSnapshot,
                WithMemory = model.WithMemory,

                ExcludedVmIds = (model.ExcludedVmIds == null || model.ExcludedVmIds.Count == 0)
                                    ? null
                                    : string.Join(",", model.ExcludedVmIds.Distinct()),

                RetentionCount = s.RetentionCount,
                RetentionUnit = s.RetentionUnit,
                LastRun = null,

                ReplicateToSecondary = model.ReplicateToSecondary,
                ClusterId = model.ClusterId,
                ControllerId = model.ControllerId,

                EnableLocking = lockingEnabled,
                LockRetentionCount = lockCount,
                LockRetentionUnit = lockUnit,

                SelectedNetappVolumeId = selectedVolumeId,
                VolumeUuid = volumeUuid, // NEW

                NotificationsEnabled = notifEnabled,
                NotifyOnSuccess = notifyOnSuccessFlag,
                NotifyOnError = notifyOnErrorFlag,
                NotificationSeverity = notifySeverity,
                NotificationEmails = notifyEmails
            };

            _context.BackupSchedules.Add(schedule);
            await _context.SaveChangesAsync(ct);

            TempData["SuccessMessage"] = "Backup schedule created successfully!";
            return RedirectToAction("Backup");
        }


        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> EditSchedule(int id, CreateScheduleRequest model, CancellationToken ct)
        {
            // Switch required fields depending on schedule type
            if (model.SingleSchedule != null)
            {
                var prefix = nameof(model.SingleSchedule) + ".";
                if (string.Equals(model.SingleSchedule.Type, "Hourly", StringComparison.OrdinalIgnoreCase))
                {
                    ModelState.Remove(prefix + nameof(model.SingleSchedule.DaysOfWeek));
                    ModelState.Remove(prefix + nameof(model.SingleSchedule.Time));
                }
                else
                {
                    ModelState.Remove(prefix + nameof(model.SingleSchedule.StartHour));
                    ModelState.Remove(prefix + nameof(model.SingleSchedule.EndHour));
                }
            }

            await RehydrateCreateEditViewBitsAsync(model, ct);
            ValidateScheduleForm(model);
            if (!ModelState.IsValid)
                return View("EditSchedule", model);

            var schedule = await _context.BackupSchedules.FindAsync(new object?[] { id }, ct);
            if (schedule == null) return NotFound();

            var s = model.SingleSchedule;

            // Enforce app-aware dependencies
            if (!model.IsApplicationAware)
            {
                model.EnableIoFreeze = false;
                model.UseProxmoxSnapshot = false;
                model.WithMemory = false;
                model.ExcludedVmIds = null;
            }
            else if (!model.UseProxmoxSnapshot)
            {
                model.WithMemory = false;
            }

            // Email gating
            var (emailConfigured, _, _, _) = await GetEmailSettingsAsync(ct);
            ViewBag.EmailConfigured = emailConfigured;
            if (!emailConfigured) model.NotificationsEnabled = false;

            if (!model.NotificationsEnabled)
            {
                model.NotifyOnSuccess = false;
                model.NotificationSeverity = BackupNotificationSeverity.None;
                model.NotificationEmails = null;
            }

            // Ensure view bits exist for validation error round-trips
            if (model.VmsByStorage == null || model.VmsByStorage.Count == 0 ||
                model.VolumeMeta == null || model.VolumeMeta.Count == 0)
            {
                await RehydrateCreateEditViewBitsAsync(model, ct);
            }

            // Sanitize Excluded VM IDs against current storage’s VM list
            if (model.VmsByStorage != null &&
                !string.IsNullOrWhiteSpace(model.StorageName) &&
                model.VmsByStorage.TryGetValue(model.StorageName, out var validSelectList))
            {
                var validIds = new HashSet<string>(validSelectList.Select(i => i.Value));
                model.ExcludedVmIds = (model.ExcludedVmIds ?? new List<string>())
                    .Where(validIds.Contains)
                    .Distinct()
                    .ToList();
            }
            else
            {
                model.ExcludedVmIds = null;
            }

            // Parse time of day (non-hourly)
            TimeSpan? timeOfDay = null;
            if (!string.Equals(s.Type, "Hourly", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(s.Time) &&
                TimeSpan.TryParse(s.Time, out var parsedTime))
            {
                timeOfDay = parsedTime;
            }

            var lockingEnabled = false;
            int? lockCount = null;
            string? lockUnit = null;

            if (model.EnableLocking)
            {
                lockingEnabled = true; // validated before writing the schedule
                lockCount = model.LockRetentionCount;
                lockUnit = model.LockRetentionUnit;
            }

            // ----- Write back to entity -----
            schedule.Name = model.Name;
            schedule.StorageName = model.StorageName;
            schedule.IsEnabled = model.IsEnabled;

            // The shared server validator already checked the hourly window.
            if (string.Equals(s.Type, "Hourly", StringComparison.OrdinalIgnoreCase))
            {
                schedule.Schedule = "Hourly";
                schedule.Frequency = HourlyFrequency(s);
                schedule.TimeOfDay = null;
            }
            else
            {
                schedule.Schedule = s.Type;
                schedule.Frequency = string.Join(",", s.DaysOfWeek ?? Enumerable.Empty<string>());
                schedule.TimeOfDay = timeOfDay;
            }

            // Retention policy
            schedule.RetentionCount = s.RetentionCount;
            schedule.RetentionUnit = s.RetentionUnit;

            // Behavior flags
            schedule.IsApplicationAware = model.IsApplicationAware;
            schedule.EnableIoFreeze = model.EnableIoFreeze;
            schedule.UseProxmoxSnapshot = model.UseProxmoxSnapshot;
            schedule.WithMemory = model.WithMemory;

            // Replication & exclusions
            schedule.ReplicateToSecondary = model.ReplicateToSecondary;
            schedule.ExcludedVmIds = (model.ExcludedVmIds == null || model.ExcludedVmIds.Count == 0)
                ? null
                : string.Join(",", model.ExcludedVmIds.Distinct());

            // Prefer current VolumeMeta for infra fields; fall back to model values
            if (model.VolumeMeta != null &&
                model.StorageName != null &&
                model.VolumeMeta.TryGetValue(model.StorageName, out var meta))
            {
                schedule.ClusterId = meta.ClusterId;
                schedule.ControllerId = meta.ControllerId;
                schedule.VolumeUuid = meta.VolumeUuid;       // NEW: persist UUID
                if (meta.SelectedNetappVolumeId.HasValue)
                    schedule.SelectedNetappVolumeId = meta.SelectedNetappVolumeId.Value;
            }
            else
            {
                // Fall back (in case meta not present)
                schedule.ClusterId = model.ClusterId;
                schedule.ControllerId = model.ControllerId;
                if (!string.IsNullOrWhiteSpace(model.VolumeUuid))
                    schedule.VolumeUuid = model.VolumeUuid;
                if (model.SelectedNetappVolumeId.HasValue)
                    schedule.SelectedNetappVolumeId = model.SelectedNetappVolumeId.Value;
            }

            // Locking
            schedule.EnableLocking = lockingEnabled;
            schedule.LockRetentionCount = lockCount;
            schedule.LockRetentionUnit = lockUnit;

            // Notifications
            var notifEnabled = model.NotificationsEnabled;
            schedule.NotificationsEnabled = notifEnabled;
            schedule.NotifyOnSuccess = notifEnabled && (model.NotifyOnSuccess == true);
            schedule.NotificationSeverity = notifEnabled ? model.NotificationSeverity : BackupNotificationSeverity.None;
            schedule.NotifyOnError = schedule.NotificationSeverity != BackupNotificationSeverity.None;
            schedule.NotificationEmails = notifEnabled ? NormalizeRecipients(model.NotificationEmails) : null;

            // Save with simple BUSY retry
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    await _context.SaveChangesAsync(ct);
                    break;
                }
                catch (DbUpdateException ex) when (ex.InnerException is SqliteException se && se.SqliteErrorCode == 5 /* SQLITE_BUSY */)
                {
                    if (i == 2) throw;
                    await Task.Delay(500, ct);
                }
            }

            TempData["SuccessMessage"] = "Backup schedule updated successfully.";
            return RedirectToAction("Backup");
        }


        // ---------- DASHBOARD ACTIONS ----------
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Policy = BareProxPermissions.BackupManage)]
        public async Task<IActionResult> ToggleScheduleState(int id, CancellationToken ct)
        {
            var schedule = await _context.BackupSchedules.FindAsync(new object[] { id }, ct);
            if (schedule is null) return NotFound();

            schedule.IsEnabled = !schedule.IsEnabled;
            await _context.SaveChangesAsync(ct);
            TempData["SuccessMessage"] = schedule.IsEnabled
                ? $"Schedule '{schedule.Name}' resumed."
                : $"Schedule '{schedule.Name}' paused.";
            return RedirectToAction(nameof(Backup));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Policy = BareProxPermissions.BackupManage)]
        public async Task<IActionResult> DeleteSchedule(int id, CancellationToken ct)
        {
            var schedule = await _context.BackupSchedules.FindAsync(new object[] { id }, ct);
            if (schedule is null) return NotFound();

            _context.BackupSchedules.Remove(schedule);
            await _context.SaveChangesAsync(ct);
            TempData["SuccessMessage"] = $"Schedule '{schedule.Name}' deleted. Existing snapshots are unchanged.";
            return RedirectToAction(nameof(Backup));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Policy = BareProxPermissions.BackupRun)]
        public async Task<IActionResult> RunScheduleNow(int id, CancellationToken ct)
        {
            var schedule = await _context.BackupSchedules.AsNoTracking()
                .FirstOrDefaultAsync(item => item.Id == id, ct);
            if (schedule is null) return NotFound();

            var excludes = schedule.IsApplicationAware
                ? (schedule.ExcludedVmIds ?? "").Split(',',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                : null;
            var request = new BackupRequest
            {
                StorageName = schedule.StorageName,
                selectedNetappVolumeId = schedule.SelectedNetappVolumeId,
                VolumeUuid = schedule.VolumeUuid,
                IsApplicationAware = schedule.IsApplicationAware,
                Label = schedule.Schedule.ToLowerInvariant(),
                ClusterId = schedule.ClusterId,
                ControllerId = schedule.ControllerId,
                RetentionCount = schedule.RetentionCount,
                RetentionUnit = schedule.RetentionUnit,
                EnableIoFreeze = schedule.EnableIoFreeze,
                UseProxmoxSnapshot = schedule.UseProxmoxSnapshot,
                WithMemory = schedule.WithMemory,
                ReplicateToSecondary = schedule.ReplicateToSecondary,
                ScheduleID = schedule.Id,
                EnableLocking = schedule.EnableLocking,
                LockRetentionCount = schedule.EnableLocking ? schedule.LockRetentionCount : null,
                LockRetentionUnit = schedule.EnableLocking ? schedule.LockRetentionUnit : null,
                ExcludedVmIds = excludes
            };
            // Reuse the existing manual backup execution path without changing
            // this schedule's IsEnabled state or its next scheduled run.
            var response = StartBackupCore(request, schedule.Id);
            if (response is ConflictObjectResult)
            {
                TempData["SuccessMessage"] = $"Backup for '{schedule.Name}' skipped: a run is already queued, waiting or running.";
                return RedirectToAction(nameof(Backup));
            }
            if (response is BadRequestObjectResult or BadRequestResult) return response;
            TempData["SuccessMessage"] = $"Backup for '{schedule.Name}' requested.";
            return RedirectToAction(nameof(Backup));
        }

        // ---------- START NOW ----------
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult StartBackupNow([FromForm] BackupRequest request)
        {
            var response = StartBackupCore(request, null);
            if (response is ConflictObjectResult)
            {
                TempData["SuccessMessage"] = "A backup of this storage is already queued or running.";
                return RedirectToAction("ListVMs", "Proxmox");
            }
            return response;
        }

        private IActionResult StartBackupCore(BackupRequest request, int? reservedScheduleId)
        {
            if (string.IsNullOrWhiteSpace(request.StorageName) || request.RetentionCount < 1 || request.RetentionCount > 999)
                return BadRequest("Invalid input");

            if (reservedScheduleId is int id && !BackupService.TryReserveSchedule(id))
            {
                _logger.LogInformation("Skipping backup schedule {ScheduleId}: a run is already queued, waiting or running.", id);
                return Conflict("A run of this schedule is already queued, waiting or running.");
            }

            if (!reservedScheduleId.HasValue && !BackupService.TryReserveAdHocBackup(request.ClusterId, request.StorageName))
                return Conflict("A backup of this storage is already queued or running.");

            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();

                    var scopedBackupService = scope.ServiceProvider.GetRequiredService<IBackupService>();
                    var logger = scope.ServiceProvider.GetRequiredService<ILogger<BackupController>>();
                    using var jobCts = new CancellationTokenSource();

                    if (!request.EnableLocking)
                    {
                        request.LockRetentionCount = null;
                        request.LockRetentionUnit = null;
                    }

                    try
                    {
                        logger.LogInformation("Starting background backup for storage {StorageName}", request.StorageName);

                        var completed = await scopedBackupService.StartBackupAsync(
                            storageName: request.StorageName,
                            selectedNetappVolumeId: request.selectedNetappVolumeId,
                            isApplicationAware: request.IsApplicationAware,
                            label: request.Label,
                            clusterId: request.ClusterId,
                            netappControllerId: request.ControllerId,
                            retentionCount: request.RetentionCount,
                            retentionUnit: request.RetentionUnit,
                            enableIoFreeze: request.EnableIoFreeze,
                            useProxmoxSnapshot: request.UseProxmoxSnapshot,
                            withMemory: request.WithMemory,
                            dontTrySuspend: request.DontTrySuspend,
                            scheduleId: request.ScheduleID,
                            replicateToSecondary: request.ReplicateToSecondary,
                            enableLocking: request.EnableLocking,
                            lockRetentionCount: request.LockRetentionCount,
                            lockRetentionUnit: request.LockRetentionUnit,
                            excludedVmIds: request.ExcludedVmIds,
                            volumeUuid: request.VolumeUuid,
                            ct: jobCts.Token
                        );


                        if (completed)
                            logger.LogInformation("Backup process completed for {StorageName}", request.StorageName);
                        else
                            logger.LogWarning("Backup process did not complete successfully for {StorageName}; see job details.", request.StorageName);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Backup failed for {StorageName}: {Message}", request.StorageName, ex.Message);
                    }
                }
                finally
                {
                    if (reservedScheduleId.HasValue)
                        BackupService.ReleaseSchedule(reservedScheduleId.Value);
                    else
                        BackupService.ReleaseAdHocBackup(request.ClusterId, request.StorageName);
                }
            });

            TempData["SuccessMessage"] = $"Backup for '{request.StorageName}' started in the background.";
            return RedirectToAction("ListVMs", "Proxmox");
        }

        /// <summary>
        /// Rehydrates StorageOptions, VmsByStorage, VolumeMeta, ReplicableVolumes
        /// for POST-backs with validation errors.
        /// </summary>
        private async Task RehydrateCreateEditViewBitsAsync(CreateScheduleRequest model, CancellationToken ct)
        {
            // Email availability
            var (emailConfigured, _, _, _) = await GetEmailSettingsAsync(ct);
            model.EmailConfigured = emailConfigured;
            ViewBag.EmailConfigured = emailConfigured;

            // Inventory from Query DB
            var (combinedStorage, volumeMeta, replicableVolumes) = await LoadInventoryForCreateEditAsync(ct);

            // Rebuild dropdowns and VM lists
            model.StorageOptions = combinedStorage
                .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kvp => new SelectListItem { Text = kvp.Key, Value = kvp.Key })
                .ToList();

            model.VmsByStorage = combinedStorage.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value
                    .OrderBy(vm => vm.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(vm => new SelectListItem
                    {
                        Value = vm.Id.ToString(),
                        Text = $"{vm.Id} — {vm.Name}" + (string.IsNullOrWhiteSpace(vm.HostName) ? "" : $" · {vm.HostName}")
                    })
                    .ToList(),
                StringComparer.OrdinalIgnoreCase);

            model.VolumeMeta = volumeMeta;
            model.ReplicableVolumes = replicableVolumes;

            // Carry meta back into the model (ClusterId/ControllerId/SelectedNetappVolumeId/VolumeUuid)
            if (!string.IsNullOrWhiteSpace(model.StorageName)
                && volumeMeta.TryGetValue(model.StorageName, out var vmMeta))
            {
                model.ClusterId = vmMeta.ClusterId;
                model.ControllerId = vmMeta.ControllerId;
                model.SelectedNetappVolumeId ??= vmMeta.SelectedNetappVolumeId;

                // NEW: hydrate UUID if not already provided
                if (string.IsNullOrWhiteSpace(model.VolumeUuid) && !string.IsNullOrWhiteSpace(vmMeta.VolumeUuid))
                    model.VolumeUuid = vmMeta.VolumeUuid;
            }

            // Keep AllVms empty (populated client-side as needed)
            model.AllVms = new List<SelectListItem>();
        }

        // Inventory loader (Query DB)
        private async Task<(Dictionary<string, List<ProxmoxVM>> combined,
               Dictionary<string, VolumeMeta> volumeMeta,
               HashSet<string> replicable)> LoadInventoryForCreateEditAsync(CancellationToken ct)
        {
            // ---------- Helpers (same logic as in ProxmoxController) ----------
            static string Nx(string? s) => (s ?? string.Empty).Trim();

            static string NormPath(string? p)
            {
                p = Nx(p);
                if (string.IsNullOrEmpty(p)) return p;
                var q = p.Replace('\\', '/');
                if (!q.StartsWith('/')) q = "/" + q;
                if (q.Length > 1 && q.EndsWith('/')) q = q.TrimEnd('/');
                return q;
            }

            static IEnumerable<string> SplitIps(string? ips)
                => Nx(ips).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                          .Select(x => x.Trim());

            // ---------- Selected volumes (main DB) with UUID available ----------
            var selectedVolumes = await _context.SelectedNetappVolumes
                .AsNoTracking()
                .Where(v => v.Disabled != true)
                .Select(v => new { v.NetappControllerId, v.VolumeName, v.Id, v.SnapshotLockingEnabled, v.Uuid })
                .ToListAsync(ct);

            // Fast lookups for mapping a resolved (controller, uuid/name) → SelectedNetappVolumeId
            var selByUuid = new Dictionary<(int ControllerId, string Uuid), int>();
            var selByName = new Dictionary<(int ControllerId, string VolumeName), int>();

            foreach (var r in selectedVolumes)
            {
                if (!string.IsNullOrWhiteSpace(r.Uuid))
                {
                    var k = (r.NetappControllerId, r.Uuid!);
                    if (!selByUuid.ContainsKey(k)) selByUuid[k] = r.Id;
                }
                if (!string.IsNullOrWhiteSpace(r.VolumeName))
                {
                    var k = (r.NetappControllerId, r.VolumeName);
                    if (!selByName.ContainsKey(k)) selByName[k] = r.Id;
                }
            }

            await using var qdb = await _qdbf.CreateAsync(ct);

            // ---------- Proxmox storages (from inventory) ----------
            // NOTE: we no longer filter by storage-name vs NetApp volume-name.
            // We take all image-capable storages and let the (Server, Export) + UUID mapping
            // decide which ones have a SelectedNetappVolume backing them.
            var invStorages = await qdb.InventoryStorages
                .AsNoTracking()
                .Where(s => s.IsImageCapable)
                .Select(s => new { s.ClusterId, s.StorageId, s.NetappVolumeUuid, s.Server, s.Export })
                .ToListAsync(ct);

            var storageNames = invStorages
                .Select(s => s.StorageId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // ---------- VM mapping per storage ----------
            var diskPairs = await qdb.InventoryVmDisks
                .AsNoTracking()
                .Where(d => storageNames.Contains(d.StorageId))
                .Select(d => new { d.ClusterId, d.StorageId, d.VmId })
                .ToListAsync(ct);

            var vmIds = diskPairs.Select(p => (p.ClusterId, p.VmId)).Distinct().ToList();

            var vmIdsByCluster = vmIds
                .GroupBy(x => x.ClusterId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.VmId).ToHashSet());

            var invVms = new List<InventoryVm>();
            foreach (var (clusterId, vmSet) in vmIdsByCluster)
            {
                if (vmSet.Count == 0) continue;
                foreach (var chunk in vmSet.Chunk(900))
                {
                    var slice = await qdb.InventoryVms
                        .AsNoTracking()
                        .Where(v => v.ClusterId == clusterId && chunk.Contains(v.VmId))
                        .ToListAsync(ct);
                    invVms.AddRange(slice);
                }
            }
            var invVmsByKey = invVms.ToDictionary(v => (v.ClusterId, v.VmId));

            // ---------- Build (Server, Export/Junction) → InventoryNetappVolume map ----------
            var allInvNav = await qdb.InventoryNetappVolumes
                .AsNoTracking()
                .ToListAsync(ct);

            var invNavByServerExport =
                new Dictionary<(string Server, string Export), InventoryNetappVolume>();

            foreach (var nav in allInvNav)
            {
                var junc = NormPath(nav.JunctionPath);
                if (string.IsNullOrEmpty(junc)) continue;

                foreach (var ip in SplitIps(nav.NfsIps))
                {
                    var key = (Server: ip, Export: junc);
                    if (!invNavByServerExport.ContainsKey(key))
                    {
                        invNavByServerExport[key] = nav;
                    }
                    else
                    {
                        // prefer primary on duplicates
                        var existing = invNavByServerExport[key];
                        if ((nav.IsPrimary == true) && (existing.IsPrimary != true))
                            invNavByServerExport[key] = nav;
                    }
                }
            }

            // ---------- Replication map from MAIN DB SnapMirrorRelations ----------
            static string CvKey(int controllerId, string? volumeName)
                => $"{controllerId}|{Nx(volumeName)}";

            var selectedNetappKeys = new HashSet<string>(
                selectedVolumes
                    .Where(v => !string.IsNullOrWhiteSpace(v.VolumeName))
                    .Select(v => CvKey(v.NetappControllerId, v.VolumeName)),
                StringComparer.OrdinalIgnoreCase);

            var smRows = await _context.SnapMirrorRelations
                .AsNoTracking()
                .Select(r => new
                {
                    r.SourceControllerId,
                    r.SourceVolume,
                    r.DestinationControllerId,
                    r.DestinationVolume,
                    r.PolicyUuid,
                    r.SnapMirrorPolicy,
                    r.state
                })
                .ToListAsync(ct);

            var replicableSourceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var snapMirrorTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var secondaryPolicyNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var secondaryRetentionCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            var policies = await _context.SnapMirrorPolicies.AsNoTracking()
                .Include(policy => policy.Retentions).ToListAsync(ct);
            var policiesByUuid = policies
                .Where(policy => !string.IsNullOrWhiteSpace(policy.Uuid))
                .GroupBy(policy => policy.Uuid, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var clusterNames = await _context.ProxmoxClusters.AsNoTracking()
                .ToDictionaryAsync(cluster => cluster.Id, cluster => cluster.Name, ct);
            var controllerNames = await _context.NetappControllers.AsNoTracking()
                .ToDictionaryAsync(controller => controller.Id, controller => controller.Hostname, ct);

            foreach (var r in smRows)
            {
                if (string.IsNullOrWhiteSpace(r.SourceVolume) ||
                    string.IsNullOrWhiteSpace(r.DestinationVolume))
                    continue;

                var srcKey = CvKey(r.SourceControllerId, r.SourceVolume);
                var dstKey = CvKey(r.DestinationControllerId, r.DestinationVolume);

                // Keep existing BareProx semantics:
                // source is replicable only if both ends are selected/enabled
                if (!selectedNetappKeys.Contains(srcKey) || !selectedNetappKeys.Contains(dstKey))
                    continue;

                if (!string.IsNullOrWhiteSpace(r.state) &&
                    !string.Equals(r.state, "snapmirrored", StringComparison.OrdinalIgnoreCase))
                    continue;

                replicableSourceKeys.Add(srcKey);
                if (!snapMirrorTargets.ContainsKey(srcKey))
                    snapMirrorTargets[srcKey] = r.DestinationVolume + " (" +
                        controllerNames.GetValueOrDefault(r.DestinationControllerId,
                            "NetApp controller #" + r.DestinationControllerId) + ")";

                SnapMirrorPolicy? policy = null;
                if (!string.IsNullOrWhiteSpace(r.PolicyUuid))
                    policiesByUuid.TryGetValue(r.PolicyUuid, out policy);
                if (policy is null && !string.IsNullOrWhiteSpace(r.SnapMirrorPolicy))
                    policy = policies.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, r.SnapMirrorPolicy, StringComparison.OrdinalIgnoreCase));

                if (policy is not null)
                {
                    secondaryPolicyNames[srcKey] = policy.Name;
                    secondaryRetentionCounts[srcKey] = policy.Retentions
                        .Where(retention => !string.IsNullOrWhiteSpace(retention.Label) && retention.Count >= 0)
                        .GroupBy(retention => retention.Label, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(group => group.Key, group => group.First().Count,
                            StringComparer.OrdinalIgnoreCase);
                }
            }

            // ---------- Output structures ----------
            var combined = new Dictionary<string, List<ProxmoxVM>>(StringComparer.OrdinalIgnoreCase);
            var volumeMeta = new Dictionary<string, VolumeMeta>(StringComparer.OrdinalIgnoreCase);
            var replicable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // ---------- Build result per storage ----------
            foreach (var s in invStorages)
            {
                // VM list per storage
                var vms = diskPairs
                    .Where(p => p.ClusterId == s.ClusterId && p.StorageId.Equals(s.StorageId, StringComparison.OrdinalIgnoreCase))
                    .Select(p => invVmsByKey.TryGetValue((p.ClusterId, p.VmId), out var vm) ? vm : null)
                    .Where(vm => vm != null)
                    .Select(vm => new ProxmoxVM
                    {
                        Id = vm!.VmId,
                        Name = string.IsNullOrWhiteSpace(vm.Name) ? $"VM {vm.VmId}" : vm.Name,
                        HostName = vm.NodeName,
                        HostAddress = null
                    })
                    .GroupBy(x => x.Id)
                    .Select(g => g.First())
                    .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (vms.Count == 0) continue;
                combined[s.StorageId] = vms;

                // Resolve NetApp mapping using (server, export) → (ips, junction)
                int controllerId = 0;
                bool locking = false;
                int? selectedId = null;
                string? resolvedUuid = null;
                string? resolvedVolumeName = null;

                var serverKey = Nx(s.Server);
                var exportKey = NormPath(s.Export);

                if (!string.IsNullOrEmpty(serverKey) &&
                    !string.IsNullOrEmpty(exportKey) &&
                    invNavByServerExport.TryGetValue((serverKey, exportKey), out var matchedNav))
                {
                    controllerId = matchedNav.NetappControllerId;
                    locking = matchedNav.SnapshotLockingEnabled == true;
                    resolvedUuid = matchedNav.VolumeUuid;
                    resolvedVolumeName = matchedNav.VolumeName;
                }
                else if (!string.IsNullOrWhiteSpace(s.NetappVolumeUuid))
                {
                    // fallback by UUID already on the storage row
                    var nav = allInvNav.FirstOrDefault(v =>
                        string.Equals(v.VolumeUuid, s.NetappVolumeUuid, StringComparison.OrdinalIgnoreCase));
                    if (nav is not null)
                    {
                        controllerId = nav.NetappControllerId;
                        locking = nav.SnapshotLockingEnabled == true;
                        resolvedUuid = nav.VolumeUuid;
                        resolvedVolumeName = nav.VolumeName;
                    }
                }

                // Pick SelectedNetappVolumeId: prefer UUID, then resolved name, then legacy storage name
                if (controllerId != 0)
                {
                    if (!string.IsNullOrWhiteSpace(resolvedUuid) &&
                        selByUuid.TryGetValue((controllerId, resolvedUuid), out var viaUuid))
                    {
                        selectedId = viaUuid;
                    }
                    else if (!string.IsNullOrWhiteSpace(resolvedVolumeName) &&
                             selByName.TryGetValue((controllerId, resolvedVolumeName), out var viaName))
                    {
                        selectedId = viaName;
                    }
                    else if (selByName.TryGetValue((controllerId, s.StorageId), out var viaLegacy))
                    {
                        selectedId = viaLegacy;
                    }
                }

                // Replication flag based on resolved NetApp controller + volume name
                if (controllerId != 0 &&
                    !string.IsNullOrWhiteSpace(resolvedVolumeName) &&
                    replicableSourceKeys.Contains(CvKey(controllerId, resolvedVolumeName)))
                {
                    replicable.Add(s.StorageId);
                }

                // Volume meta for the UI (ClusterId, ControllerId, SelectedId, Locking, UUID)
                volumeMeta[s.StorageId] = new VolumeMeta
                {
                    ClusterId = s.ClusterId,
                    ClusterName = clusterNames.GetValueOrDefault(s.ClusterId),
                    ControllerId = controllerId,
                    ControllerName = controllerNames.GetValueOrDefault(controllerId),
                    VolumeName = resolvedVolumeName,
                    SnapMirrorTarget = resolvedVolumeName is not null
                        ? snapMirrorTargets.GetValueOrDefault(CvKey(controllerId, resolvedVolumeName))
                        : null,
                    SecondaryRetentionPolicy = resolvedVolumeName is not null
                        ? secondaryPolicyNames.GetValueOrDefault(CvKey(controllerId, resolvedVolumeName))
                        : null,
                    SecondaryRetentionCounts = resolvedVolumeName is not null &&
                        secondaryRetentionCounts.TryGetValue(CvKey(controllerId, resolvedVolumeName), out var savedCounts)
                            ? savedCounts
                            : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                    SnapshotLockingEnabled = locking,
                    SelectedNetappVolumeId = selectedId,
                    VolumeUuid = resolvedUuid // <- carry UUID forward
                };
            }

            return (combined, volumeMeta, replicable);
        }



    }
}
