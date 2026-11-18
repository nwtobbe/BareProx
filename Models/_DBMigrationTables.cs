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
using System.ComponentModel.DataAnnotations;

namespace BareProx.Models
{
    /// <summary>
    /// Permanent one-row, cross-instance migration ownership record.
    /// No automatic expiration: an abandoned lease blocks until an
    /// operator independently reconciles VMware/ONTAP/Proxmox state.
    /// </summary>
    public class MigrationRunLease
    {
        [Key]
        public int Id { get; set; } = 1;
        public Guid Token { get; set; }
        [Required, MaxLength(32)]
        public string Mode { get; set; } = string.Empty;
        [Required, MaxLength(128)]
        public string Owner { get; set; } = string.Empty;
        public DateTime AcquiredUtc { get; set; }
    }

    /// <summary>
    /// Durable per-VM native attempt ownership. Kept separate from the
    /// singleton legacy/batch lease until parallel cutover is verified.
    /// Records do not expire: ambiguous owners need operator reconciliation.
    /// </summary>
    public class MigrationNativeAttemptLease
    {
        [Key]
        public int QueueItemId { get; set; }
        public Guid Token { get; set; }
        [Required, MaxLength(128)]
        public string Owner { get; set; } = string.Empty;
        [Required, MaxLength(64)]
        public string SourceBiosUuid { get; set; } = string.Empty;
        [Required, MaxLength(2048)]
        public string SourceVmxPath { get; set; } = string.Empty;
        public int TargetVmId { get; set; }
        [Required, MaxLength(32)]
        public string State { get; set; } = "Reserved";
        public DateTime AcquiredUtc { get; set; }
    }

    /// <summary>
    /// Native OS cutover's independent durable *execution* owner. Unlike
    /// MigrationNativeAttemptLease, which pins the source and target for
    /// the entire migration, this row identifies the precise active worker
    /// after the irreversible native route reservation. It is never
    /// expired or stolen on restart. The singleton batch lock is retained
    /// until independent workers have been fully migrated and tested.
    /// </summary>
    public sealed class MigrationNativeExecutionLease
    {
        [Key]
        public int QueueItemId { get; set; }
        public Guid AttemptToken { get; set; }
        public Guid RunLeaseToken { get; set; }
        [Required, MaxLength(128)]
        public string WorkerOwner { get; set; } = string.Empty;
        [Required, MaxLength(32)]
        public string Mode { get; set; } = string.Empty;
        public DateTime AcquiredUtc { get; set; }
    }

    /// <summary>
    /// Independent, durable reservation for one native VM cutover slot.
    /// A missing worker or process restart never expires this reservation.
    /// This table is migration-only; a row does not authorize cutover.
    /// </summary>
    public sealed class MigrationNativeCutoverLease
    {
        [Key]
        public int QueueItemId { get; set; }
        public Guid AttemptToken { get; set; }
        public Guid BatchRunLeaseToken { get; set; }
        [Required, MaxLength(128)]
        public string Owner { get; set; } = string.Empty;
        public int ClusterId { get; set; }
        public int TargetVmId { get; set; }
        public DateTime AcquiredUtc { get; set; }
    }

    /// <summary>
    /// Per-cluster lower bound for automatic destination VMID suggestions.
    /// Stored outside MigrationSelections so existing migration-owned rows
    /// never require a column rewrite during the dedicated SQLite cutover.
    /// </summary>
    public class MigrationVmIdPreference
    {
        [Key]
        public int ClusterId { get; set; }

        [Range(100, 999999999)]
        public int StartingVmId { get; set; } = 300;
    }

    public sealed class MigrationDiskVerificationPreference
    {
        public const int MaxSelectableHundredths = 100;
        // Existing stores can still contain values saved with the former 10% limit.
        public const int MaxHundredths = 1000;

        [Key]
        public int ClusterId { get; set; }

        // Whole-percent compatibility for existing records and older releases.
        [Range(0, 100)]
        public int Percent { get; set; }

        [Range(0, MaxHundredths)]
        public int? PercentHundredths { get; set; }
    }

    public class MigrationSelection
    {
        public int Id { get; set; }

        // Which cluster the selection applies to
        public int ClusterId { get; set; }

        // The chosen host within that cluster
        public int ProxmoxHostId { get; set; }

        // The chosen datastore identifier (matches ProxSelectedStorage.StorageIdentifier)
        public int? SelectedNetappVolumeId { get; set; }
        public string StorageIdentifier { get; set; } = string.Empty;

        // Per-cluster migration concurrency settings.
        [Range(1, 8)]
        public int MaxParallelMigrations { get; set; } = 4;
        // Retired 2026-10-27. Persisted solely for historical SQLite/EF
        // schema and previous queue configuration compatibility. Runtime
        // wave scheduling uses MaxParallelMigrations exclusively.
        [Range(1, 8)]
        public int MaxParallelCutovers { get; set; } = 1;

        // Per-cluster automatic migration timeouts, in minutes.
        [Range(5, 120)]
        public int GuestPrepTimeoutMinutes { get; set; } = 35;
        [Range(1, 120)]
        public int VmwareShutdownTimeoutMinutes { get; set; } = 15;
        [Range(5, 180)]
        public int GuestAgentStartupTimeoutMinutes { get; set; } = 90;
        [Range(5, 180)]
        public int GuestVerificationTimeoutMinutes { get; set; } = 90;

        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    public class MigrationQueueItem
    {
        [Key] public int Id { get; set; }

        // Evidence from this live import only. Never accepted from a request
        // or stored as a substitute for the durable migration attempt journal.
        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        [System.Text.Json.Serialization.JsonIgnore]
        public string? DestinationRegistrationReceipt { get; set; }

        public int? VmId { get; set; }
        [MaxLength(200)] public string? Name { get; set; }
        [MaxLength(100)] public string? CpuType { get; set; }
        // Prefer storing memory in MiB so we can write it straight to Proxmox.
        public int? MemoryMiB { get; set; }
        public int? Sockets { get; set; }
        public int? Cores { get; set; }

        [MaxLength(100)] public string? OsType { get; set; }

        // Historical nullable native-route override. The immutable queued
        // VM-wide output format is authoritative for new jobs.
        public bool? NativeQcow2Override { get; set; }

        // Immutable effective route saved when the VM enters the queue.
        // Existing rows migrate to false, preserving legacy Windows behavior.
        public bool NativeQcow2SelectedAtQueue { get; set; } = false;
        // Explicit VM-wide format for new automated jobs. Null preserves
        // the original route of historical/manual rows without backfilling.
        public int? OutputDiskModeAtQueue { get; set; }
        // Explicit opt-in. Existing jobs keep the VMware VMX unchanged.
        public bool UnmapSourceVmdksAtQueue { get; set; }
        [MaxLength(4096)] public string? ProxmoxTagsAtQueue { get; set; }
        public Guid? TemplateIdAtQueue { get; set; }
        public int? TemplateVersionAtQueue { get; set; }
        [MaxLength(65536)] public string? TemplatePlanJsonAtQueue { get; set; }


        // Per-job frozen destination context. Old rows migrate as null;
        // only future native attempts REQUIRE all fields to be present.
        public int? MigrationSelectionIdAtQueue { get; set; }
        public int? ClusterIdAtQueue { get; set; }
        public int? ProxmoxHostIdAtQueue { get; set; }
        [MaxLength(512)] public string? StorageIdentifierAtQueue { get; set; }
        public int? SelectedNetappVolumeIdAtQueue { get; set; }

        public bool PrepareVirtio { get; set; }
        public bool MountVirtioIso { get; set; }
        [MaxLength(500)] public string? VirtioIsoName { get; set; }

        [MaxLength(100)] public string? ScsiController { get; set; }
        [MaxLength(1024)] public string? VmxPath { get; set; }

        [MaxLength(100)] public string? Uuid { get; set; }
        public bool Uefi { get; set; }
        [MaxLength(512)] public string? GuestUsername { get; set; }
        public string? EncryptedGuestPassword { get; set; }

        // Dedicated migration store only. Server-issued guest attestation,
        // never accepted from a queue DTO or synthesized from VMX hints.
        [System.Text.Json.Serialization.JsonIgnore]
        public DateTime? GuestVerifiedUtc { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? GuestVerifiedFamily { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? GuestVerifiedRelease { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? GuestVerifiedPrivilegesJson { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? GuestVerifiedCredentialFingerprint { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? GuestVerifiedVcenterVmId { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? GuestVerifiedBiosUuid { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? GuestVerifiedToolsIdentity { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public long? GuestVerifiedProcessId { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? GuestVerifiedVcenterAuthority { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? GuestVerifiedSettingsFingerprint { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? GuestResolvedDriverSet { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? GuestResolvedLinuxBundle { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public bool? GuestResolvedLegacySata { get; set; }

        // JSON blobs for arrays
        public string DisksJson { get; set; } = "[]";
        public string NicsJson { get; set; } = "[]";

        [MaxLength(40)] public string Status { get; set; } = "Queued"; // Queued / Processing / Done / Failed
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    }

    public class MigrationQueueLog
    {
        public int Id { get; set; }

        public int ItemId { get; set; }                 // Historical migration ID; logs survive item deletion
        [MaxLength(200)] public string? ServerName { get; set; } // Persisted VM name independent of queue records
        public DateTime Utc { get; set; } = DateTime.UtcNow;

        [MaxLength(16)] public string Level { get; set; } = "Info";  // Info | Warning | Error
        [MaxLength(64)] public string Step { get; set; } = "";      // e.g. CheckVmid, Symlink[0]
        [MaxLength(2000)] public string Message { get; set; } = "";
        public string? DataJson { get; set; }                         // optional payload/context
    }

    // Global singleton for the optional migration vCenter connection.
    public sealed class MigrationVCenterSettings
    {
        [Key]
        public int Id { get; set; } = 1;
        [MaxLength(512)]
        public string Server { get; set; } = string.Empty;
        [MaxLength(512)]
        public string Username { get; set; } = string.Empty;
        public string EncryptedPassword { get; set; } = string.Empty;
        public bool AllowUntrustedCertificate { get; set; }
    }

    /// <summary>Append-only reusable preferences; contains no guest or attempt identity.</summary>
    public sealed class MigrationTemplateRevision
    {
        public Guid TemplateId { get; set; }
        public int Version { get; set; }
        public string PlanJson { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
    }


    // GuestPrep D3. No queue FK: approved queue removal explicitly deletes
    // unreferenced feature rows in the same transaction, after recovery checks.
    public sealed class MigrationGuestPrepFeatureVersion
    {
        public string Name { get; set; } = "";
        public int Version { get; set; }
    }

    public sealed class MigrationGuestVerificationSession
    {
        public string ProofHash { get; set; } = "";
        public string Actor { get; set; } = "";
        public string BiosUuid { get; set; } = "";
        public string Username { get; set; } = "";
        public string EncryptedPassword { get; set; } = "";
        public string VcenterAuthority { get; set; } = "";
        public string VcenterVmId { get; set; } = "";
        public string SettingsFingerprint { get; set; } = "";
        public string Provider { get; set; } = "";
        public DateTime VerifiedUtc { get; set; }
        public DateTime ExpiresUtc { get; set; }
        public DateTime? ConsumedUtc { get; set; }
        public DateTime? RevokedUtc { get; set; }
        public string? AttestationJson { get; set; }
        public string? CredentialFingerprint { get; set; }
    }

    public sealed class MigrationGuestDiscoveryRun
    {
        public string Id { get; set; } = "";
        public string SessionHash { get; set; } = "";
        public string Provider { get; set; } = "";
        public int SchemaVersion { get; set; }
        public string ProviderVersion { get; set; } = "";
        public string Nonce { get; set; } = "";
        public DateTime StartedUtc { get; set; }
        public DateTime DeadlineUtc { get; set; }
        public DateTime? FinishedUtc { get; set; }
        public long? ProcessId { get; set; }
        public string Status { get; set; } = "";
        public string OutcomeCode { get; set; } = "";
        public string? FailedStage { get; set; }
        public string? CleanupCode { get; set; }
        public string? TemporaryDirectory { get; set; }
        public DateTime? ObservedUtc { get; set; }
        public string? SourceFingerprint { get; set; }
    }

    public sealed class MigrationGuestDiscoverySection
    {
        public string RunId { get; set; } = "";
        public string SectionId { get; set; } = "";
        public bool Complete { get; set; }
        public string ReasonCode { get; set; } = "";
    }

    public sealed class MigrationGuestDiscoveryFact
    {
        public string RunId { get; set; } = "";
        public string SectionId { get; set; } = "";
        public int Ordinal { get; set; }
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
    }

    public sealed class MigrationGuestPrepPlanRevision
    {
        public int QueueItemId { get; set; }
        public int Revision { get; set; }
        public int SchemaVersion { get; set; }
        public string Mode { get; set; } = "";
        public string Provider { get; set; } = "";
        public string ProviderVersion { get; set; } = "";
        public string? DiscoveryRunId { get; set; }
        public string BiosUuid { get; set; } = "";
        public string CanonicalVmxPath { get; set; } = "";
        public string? VcenterAuthority { get; set; }
        public string? VcenterVmId { get; set; }
        public string? SettingsFingerprint { get; set; }
        public string Actor { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
        public bool SourceShutdownAuthorized { get; set; }
        public string? SourceFingerprint { get; set; }
        public string TargetFingerprint { get; set; } = "";
        public string PlanDigest { get; set; } = "";
        public string QueueFingerprint { get; set; } = "";
        public int MigrationSelectionId { get; set; }
        public int ClusterId { get; set; }
        public int ProxmoxHostId { get; set; }
        public string StorageIdentifier { get; set; } = "";
        public int? SelectedNetappVolumeId { get; set; }
        public int TargetVmId { get; set; }
        public string TargetName { get; set; } = "";
        public string? CpuType { get; set; }
        public string? OsType { get; set; }
        public bool Uefi { get; set; }
        public int? MemoryMiB { get; set; }
        public int? Sockets { get; set; }
        public int? Cores { get; set; }
        public string? ScsiController { get; set; }
        public int? OutputDiskMode { get; set; }
        public bool PrepareVirtio { get; set; }
        public bool MountVirtioIso { get; set; }
        public string? VirtioIsoName { get; set; }
        public string DisksJson { get; set; } = "";
        public string NicsJson { get; set; } = "";
    }

    public sealed class MigrationGuestPrepPlanOperation
    {
        public int QueueItemId { get; set; }
        public int Revision { get; set; }
        public string Operation { get; set; } = "";
        public bool Selected { get; set; }
        public string Phase { get; set; } = "";
        public string Assessment { get; set; } = "";
        public string ReasonCode { get; set; } = "";
    }

    public sealed class MigrationGuestPrepPlanPrecondition
    {
        public int QueueItemId { get; set; }
        public int Revision { get; set; }
        public string Operation { get; set; } = "";
        public int Ordinal { get; set; }
        public string Kind { get; set; } = "";
        public string ExpectedValue { get; set; } = "";
    }

    public sealed class MigrationGuestPrepPlanHead
    {
        public int QueueItemId { get; set; }
        public int Revision { get; set; }
    }

    public sealed class MigrationGuestPrepOperationResult
    {
        public int QueueItemId { get; set; }
        public int Revision { get; set; }
        public string Operation { get; set; } = "";
        public Guid AttemptToken { get; set; }
        public int Sequence { get; set; }
        public string State { get; set; } = "";
        public string ReasonCode { get; set; } = "";
        public DateTime ObservedUtc { get; set; }
    }

}
