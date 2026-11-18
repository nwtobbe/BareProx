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

using Microsoft.AspNetCore.Mvc.Rendering;
using System.ComponentModel.DataAnnotations;

namespace BareProx.Models
{
    public class VolumeMeta
    {
        public int ClusterId { get; set; }
        public int ControllerId { get; set; }
        public bool SnapshotLockingEnabled { get; set; }
        // Inventory-only presentation hints. No new POST fields or database columns.
        public string? ClusterName { get; set; }
        public string? ControllerName { get; set; }
        public string? VolumeName { get; set; }
        public string? SnapMirrorTarget { get; set; }
        // Saved destination SnapMirror policy retention counts (snapshots per label).
        // These are UI inventory hints, not source backup retention settings.
        public string? SecondaryRetentionPolicy { get; set; }
        public Dictionary<string, int> SecondaryRetentionCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public int? SelectedNetappVolumeId { get; set; }
        public string? VolumeUuid { get; set; }
    }
    public class CreateScheduleRequest
    {
        public int Id { get; set; }
        public bool IsEnabled { get; set; } = true;
        public int ClusterId { get; set; }
        public int ControllerId { get; set; }

        // New: map volumeName -> which cluster/controller to use
        public Dictionary<string, VolumeMeta> VolumeMeta { get; set; }
            = new(StringComparer.OrdinalIgnoreCase);
        [Required(ErrorMessage = "Select a storage.")]
        public string StorageName { get; set; } = null!;
        public string? VolumeUuid { get; set; }
        public int? SelectedNetappVolumeId { get; set; }
        public bool IsApplicationAware { get; set; }
        [Required(ErrorMessage = "Enter a schedule name.")]
        [StringLength(20, ErrorMessage = "Schedule name must contain at most 20 characters.")]
        [RegularExpression("^[A-Za-z0-9_-]+$", ErrorMessage = "Use only letters, digits, underscores or hyphens.")]
        public string Name { get; set; } = null!;
        public List<string> ExcludedVmIds { get; set; } = new();
        public Dictionary<string, List<SelectListItem>> VmsByStorage { get; set; } = new();
        public bool EnableIoFreeze { get; set; }
        public bool UseProxmoxSnapshot { get; set; }
        public bool WithMemory { get; set; }
        public ScheduleEntry SingleSchedule { get; set; } = new();

        // For dropdowns
        public List<SelectListItem> StorageOptions { get; set; } = new();
        public List<SelectListItem> AllVms { get; set; } = new();
        public bool CanReplicateToSecondary { get; set; }  // set in controller logic
        public bool ReplicateToSecondary { get; set; }     // user input
        public HashSet<string> ReplicableVolumes { get; set; } = new();
        public bool EnableLocking { get; set; }
        public int? LockRetentionCount { get; set; }
        public string? LockRetentionUnit { get; set; } = "Hours";
        // Notifications (new master switch)
        public bool NotificationsEnabled { get; set; } = true;
        public bool NotifyOnSuccess { get; set; }
        [RegularExpression("^(None|Failure|Warnings)$", ErrorMessage = "Select None, Failure, or Warnings.")]
        public string NotificationSeverity { get; set; } = BackupNotificationSeverity.Warnings;
        public string? NotificationEmails { get; set; } // optional CSV

        // UI hint (no post needed, but handy to keep)
        public bool EmailConfigured { get; set; }
    }

    public class ScheduleEntry
    {
        public string Type { get; set; } = null!;
        public List<string> DaysOfWeek { get; set; } = new();
        public string? Time { get; set; }
        public int? StartHour { get; set; }
        public int? EndHour { get; set; }
        public string Label { get; set; } = "";

        [Range(1, 256, ErrorMessage = "Retention must be between 1 and 256.")]
        public int RetentionCount { get; set; } = 7;
        [Required(ErrorMessage = "Choose a retention unit.")]
        [RegularExpression("^(Hours|Days|Weeks)$", ErrorMessage = "Choose hours, days or weeks.")]
        public string RetentionUnit { get; set; } = "Days";
    }
    public class BackupRequest
    {
        public string StorageName { get; set; } = null!;
        public int? selectedNetappVolumeId { get; set; }
        public string? VolumeUuid { get; set; }
        public bool IsApplicationAware { get; set; }
        public string Label { get; set; } = "Manual";
        public int ClusterId { get; set; }
        public int ControllerId { get; set; }

        public int RetentionCount { get; set; } = 7;
        public string RetentionUnit { get; set; } = "Days";

        // App-aware options
        public bool EnableIoFreeze { get; set; }
        public bool UseProxmoxSnapshot { get; set; }
        public bool WithMemory { get; set; }
        public bool DontTrySuspend { get; set; }
        public bool ReplicateToSecondary { get; set; }
        public int ScheduleID { get; set; }
        public bool EnableLocking { get; set; }
        public int? LockRetentionCount { get; set; }
        public string? LockRetentionUnit { get; set; } = "Hours";
        public List<string>? ExcludedVmIds { get; set; } 
    }
    public class RestoreViewModel
    {
        public int BackupId { get; set; }
        public string VmName { get; set; } = "";
        public int JobId { get; set; }
        public string VmId { get; set; } = "";
        public string SnapshotName { get; set; } = "";
        public string VolumeName { get; set; } = "";
        public string StorageName { get; set; } = "";
        public string ClusterName { get; set; } = "";
        public DateTime TimeStamp { get; set; }

        // ← New fields:
        public int ClusterId { get; set; }
        public int PrimaryControllerId { get; set; }
        public int? SecondaryControllerId { get; set; }

        public bool IsOnPrimary { get; set; }
        public bool IsOnSecondary { get; set; }
    }
    public enum RestoreType
    {
        ReplaceOriginal,
        CreateNew
    }
    public class RestoreFormViewModel
    {
        public int BackupId { get; set; }
        public int ClusterId { get; set; }
        public string Target { get; set; } = string.Empty;
        public string VmName { get; set; } = string.Empty;
        public string VmId { get; set; } = string.Empty;
        public string VolumeName { get; set; } = string.Empty;
        public string SnapshotName { get; set; } = string.Empty;
        public string OriginalConfig { get; set; } = string.Empty;
        public string? CloneVolumeName { get; set; }
        public int? JobId { get; set; }
        public string NewVmName { get; set; } = string.Empty;
        public int? NewVmId { get; set; }
        // Default to restoring the saved VMID; replacing a live VM still
        // requires explicit confirmation and strict live identity checks.
        public RestoreType RestoreType { get; set; } = RestoreType.ReplaceOriginal;
        // Set only by the queued worker's authoritative Proxmox preflight.
        // Never trust this state from a browser form or serialized job payload.
        [System.Text.Json.Serialization.JsonIgnore]
        public bool OriginalVmMissing { get; set; }
        // Set by the worker from the exact selected PVE node, never by the form.
        [System.Text.Json.Serialization.JsonIgnore]
        public bool UseGuestIdentity { get; set; }
        public bool ConfirmReplace { get; set; }
        public int ControllerId { get; set; }
        public bool UsedProxmoxSnapshot { get; set; }
        public bool RollbackSnapshot { get; set; }
        public bool VmState { get; set; }
        public bool GenerateNewMacAddresses { get; set; }
        public bool GenerateNewUuid { get; set; }
        public bool StartDisconnected { get; set; } = false;
        public string OriginalHostAddress { get; set; }
        public string OriginalHostName { get; set; }
        public string HostAddress { get; set; } = string.Empty;
        public List<SelectListItem> HostOptions { get; set; } = new();
        public string MountIp { get; set; } = string.Empty;
    }

    public class RestoreVmGroupViewModel
    {
        public string VmId { get; set; }
        public string VmName { get; set; }
        public string ClusterName { get; set; }
        public int ClusterId { get; set; }
        public List<RestoreViewModel> RestorePoints { get; set; }
    }

    public class ProxmoxStorageDiskSnapshot
    {
        public int Id { get; set; }

        // Link to the backup job
        public int JobId { get; set; }

        // Proxmox identity
        public int ClusterId { get; set; }
        public string NodeName { get; set; } = default!;     // Proxmox node
        public string StorageId { get; set; } = default!;    // "proxmox_ds1"

        // Disk identity
        public int? VMID { get; set; }                       // 100, 101...
        public string VolId { get; set; } = default!;        // "proxmox_ds1:vm-100-disk-0"
        public string ContentType { get; set; } = default!;  // "images" / "rootdir"
        public string? Format { get; set; }                  // "raw", "qcow2", etc.
        public long? SizeBytes { get; set; }                 // bytes, if provided

        // When this snapshot of the list was taken
        public DateTime CapturedAtUtc { get; set; }
    }


}

