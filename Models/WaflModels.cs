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
    public class SnapMirrorRelationGraphDto
    {
        public string SourceController { get; set; }
        public string DestinationController { get; set; }
        public string SourceVolume { get; set; }
        public string DestinationVolume { get; set; }
        public int HourlySnapshotsPrimary { get; set; }
        public int DailySnapshotsPrimary { get; set; }
        public int WeeklySnapshotsPrimary { get; set; }
        public int HourlySnapshotsSecondary { get; set; }
        public int DailySnapshotsSecondary { get; set; }
        public int WeeklySnapshotsSecondary { get; set; }
        public string Health { get; set; }
        public string LagTime { get; set; }
        public string RelationUuid { get; set; }
        public string? SourceSvm { get; set; }
        public string? DestinationSvm { get; set; }
        public string? RelationshipState { get; set; }
        public string? LastTransferState { get; set; }
        public DateTime? ObservedAtUtc { get; set; }
        public int SourceControllerId { get; set; }  // add this so you can match Primary
        public int DestinationControllerId { get; set; } // for Secondary
        // For secondary policy
        public string PolicyName { get; set; }
        public string PolicyType { get; set; }
        public int HourlyRetention { get; set; }
        public int DailyRetention { get; set; }
        public int WeeklyRetention { get; set; }
        public string LockedPeriod { get; set; } // already ISO8601, decode as needed
    }

    public sealed class SnapshotDiskDto
    {
        public string VolId { get; set; } = string.Empty;
        public string? ContentType { get; set; }
        public string? Format { get; set; }
        public long? SizeBytes { get; set; }
    }

    public sealed class SnapshotVmDiskDto
    {
        public int VmId { get; set; }
        public string VmName { get; set; } = string.Empty;
        public List<SnapshotDiskDto> Disks { get; set; } = new();
    }

}
