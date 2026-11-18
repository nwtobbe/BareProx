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

namespace BareProx.Models
{
    // Dashboard projections are read-only; no new database columns are required.
    public sealed class BackupDashboardViewModel
    {
        public string TimeZoneId { get; set; } = "UTC";
        public DateTime NowLocal { get; set; }
        public List<BackupScheduleDashboardRow> Schedules { get; set; } = new();
        public int ActiveCount => Schedules.Count(row => row.Schedule.IsEnabled);
        public int PausedCount => Schedules.Count - ActiveCount;
        public int Runs24h { get; set; }
        public int Succeeded24h { get; set; }
        public int Warnings24h { get; set; }
        public int Failed24h { get; set; }
        public int Running24h { get; set; }
        public int TotalVms { get; set; }
        public int CoveredVms { get; set; }
        public int ExcludedSelections { get; set; }
        public int TrackedSnapshots { get; set; }
        public int LockingSchedules { get; set; }
        public bool InventoryAvailable { get; set; }
        public BackupScheduleDashboardRow? NextSchedule =>
            Schedules.Where(row => row.Schedule.IsEnabled && row.NextRunLocal.HasValue)
                .OrderBy(row => row.NextRunLocal).FirstOrDefault();
        public int NeedsAttentionCount => Schedules.Count(row => row.NeedsAttention);
    }

    public sealed class BackupScheduleDashboardRow
    {
        public BackupSchedule Schedule { get; set; } = null!;
        public string When { get; set; } = "";
        public DateTime? NextRunLocal { get; set; }
        public int? LastJobId { get; set; }
        public string LastStatus { get; set; } = "Never";
        public DateTime? LastStartedLocal { get; set; }
        public TimeSpan? LastDuration { get; set; }
        public int VmCount { get; set; }
        public int ExcludedCount { get; set; }
        public string ReplicationTarget { get; set; } = "Off";
        public bool NeedsAttention => LastStatus is "Warnings" or "Failed";
    }
}
