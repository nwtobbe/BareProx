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

// BareProx — mechanically consolidated native disk contracts and storage helpers.
// Each original namespace block retains its own using directives.


// ===== NativeVmdkQueueReceipt.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Contracts
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BareProx.Models;


public static class NativeVmdkQueueReceipt
{
    public const string StartedStep = "VmdkCloneStarted";
    public const string DiskStep = "VmdkCloneDisk";
    public const string CompletedStep = "VmdkCloneCompleted";
    public sealed record Disk(int DiskIndex, string Storage, string SourceDescriptor,
        string DescriptorPath, string DataPath, long VirtualBytes,
        long PhysicalFileBytes, long FlatOffsetSectors, string SourceMetadataSha256);
    public sealed record Receipt(int QueueId, int Vmid, Guid AttemptId, Guid LeaseToken,
        string QueueSha256, NativeOntapCutoverSnapshotService.SnapshotReceipt RecoverySnapshot,
        IReadOnlyList<Disk> Disks);

    public static string Fingerprint(MigrationQueueItem item) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            item.Id, item.VmId, item.Name, item.Uuid, item.VmxPath,
            item.DisksJson, item.NicsJson, item.OutputDiskModeAtQueue,
            item.NativeQcow2SelectedAtQueue, item.NativeQcow2Override,
            item.MigrationSelectionIdAtQueue, item.ClusterIdAtQueue,
            item.ProxmoxHostIdAtQueue, item.StorageIdentifierAtQueue,
            item.SelectedNetappVolumeIdAtQueue, item.PrepareVirtio,
            item.MountVirtioIso, item.VirtioIsoName, item.ScsiController,
            item.CpuType, item.OsType, item.MemoryMiB, item.Sockets, item.Cores, item.Uefi
        }))));
}
}

// ===== NativeRawQueueReceipt.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Contracts
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

public static class NativeRawQueueReceipt
{
    public const string StartedStep = "RawConversionStarted";
    public const string DiskStartedStep = "RawConversionDiskStarted";
    public const string DiskStep = "RawConversionDisk";
    public const string CompletedStep = "RawConversionCompleted";
    public sealed record Disk(int DiskIndex, string Storage, string SourceDescriptor,
        string PublishedPath, long VirtualBytes, string SourceMetadataSha256,
        NativeRawOperationalProof.Receipt OperationalProof);
    public sealed record Receipt(int QueueId, int Vmid, Guid AttemptId, Guid LeaseToken,
        string QueueSha256, NativeOntapCutoverSnapshotService.SnapshotReceipt RecoverySnapshot,
        IReadOnlyList<Disk> Disks);
    public static void RequireDisk(Disk saved, int index, string storage, string source,
        int vmid, Guid attempt, NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot)
    {
        if (saved is null || saved.DiskIndex != index || saved.Storage != storage ||
            saved.SourceDescriptor != source || saved.VirtualBytes <= 0 ||
            saved.VirtualBytes % 512 != 0 || saved.SourceMetadataSha256 is not { Length: 64 } ||
            !saved.SourceMetadataSha256.All(Uri.IsHexDigit) || saved.OperationalProof is null)
            throw new InvalidDataException("RAW receipt differs from the queued source/destination.");
        var expected = NativeRawAttemptPaths.Create(vmid, index, storage, attempt);
        var proof = saved.OperationalProof;
        if (saved.PublishedPath != expected.Published ||
            proof.VolumeUuid != snapshot.VolumeUuid || proof.SnapshotUuid != snapshot.SnapshotUuid ||
            proof.VirtualBytes != saved.VirtualBytes || proof.ClonedBytes < 0 ||
            proof.ZeroBytes < 0 || proof.ClonedBytes > saved.VirtualBytes ||
            proof.ZeroBytes != saved.VirtualBytes - proof.ClonedBytes ||
            (proof.ClonedBytes > 0 ? proof.CompletedRanges <= 0 : proof.CompletedRanges != 0))
            throw new InvalidDataException("RAW proof does not cover this disk and pinned snapshot.");
    }
}
}

// ===== NativeRawOperationalProof.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Contracts
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;
using System.IO;
using System.Linq;


/// <summary>Storage completion/coverage evidence, not an independent data checksum.</summary>
public static class NativeRawOperationalProof
{
    public sealed record Receipt(Guid VolumeUuid, Guid SnapshotUuid,
        long VirtualBytes, long ClonedBytes, long ZeroBytes, int CompletedRanges);

    public static Receipt RequireComplete(RawDiskLayout.Plan plan,
        OntapCloneOperationLedger ledger,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(snapshot);
        Qcow2CloneCoverageLedger.Validate(plan.Placements, plan.ClonePlan);
        ledger.RequireComplete();
        long data = plan.Extents.Where(x => x.Kind == ResolvedExtentKind.Data).Sum(x => x.Length);
        long zero = plan.Extents.Where(x => x.Kind == ResolvedExtentKind.Zero).Sum(x => x.Length);
        if (snapshot.VolumeUuid == Guid.Empty || snapshot.SnapshotUuid == Guid.Empty ||
            plan.ClonePlan.FallbackBytes != 0 || plan.ClonePlan.ClonableBytes != data ||
            checked(data + zero) != plan.VirtualBytes ||
            ledger.CompletedOperations != plan.ClonePlan.Clonable.Count)
            throw new InvalidDataException("RAW clone-only evidence does not cover every guest byte.");
        return new(snapshot.VolumeUuid, snapshot.SnapshotUuid, plan.VirtualBytes,
            data, zero, ledger.CompletedOperations);
    }
}
}

// ===== NativeDiskCutoverOwnership.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Contracts
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;
using BareProx.Models;


/// <summary>Shared backend ownership under the existing OS-specific dispatcher.</summary>
public static class NativeDiskCutoverOwnership
{
    public static bool IsLinux(MigrationQueueItem item) =>
        item.NativeQcow2SelectedAtQueue && item.OsType == "l26" &&
        item.OutputDiskModeAtQueue is 0 or 3;
    public static bool IsWindowsRaw(MigrationQueueItem item) =>
        item.NativeQcow2SelectedAtQueue && item.OsType != "l26" && item.OutputDiskModeAtQueue == 3;
    public static bool IsWindowsAlternative(MigrationQueueItem item) =>
        item.NativeQcow2SelectedAtQueue && item.OsType != "l26" && item.OutputDiskModeAtQueue is 0 or 3;
    public static bool IsNativeAlternative(MigrationQueueItem item) => IsLinux(item) || IsWindowsAlternative(item);

    public static bool AllowsClone(MigrationQueueItem item) =>
        item.OutputDiskModeAtQueue == 3 &&
        (!item.NativeQcow2SelectedAtQueue || IsNativeAlternative(item));

    public static bool IsManual(MigrationQueueItem item) =>
        !item.NativeQcow2SelectedAtQueue && item.OutputDiskModeAtQueue is (2 or 3) &&
        item.Status is ("Queued" or "Processing");

    public static string LeaseMode(MigrationQueueItem item) => IsManual(item) ? "Manual" : IsLinux(item) ? "NativeLinux" : IsWindowsAlternative(item) ? "NativeWindows" : "LegacyWindows";
    public static string ImportStatus(MigrationQueueItem item) => IsManual(item) ? "Processing" : IsNativeAlternative(item) ? "AutomationNativeCutover" : "AutomationImporting";

    public static string LinuxOwner(Guid attempt)
    {
        if (attempt == Guid.Empty) throw new ArgumentException("Exact native Linux attempt required.");
        var machine = Environment.MachineName;
        return machine[..Math.Min(machine.Length, 64)] + ":" + Environment.ProcessId + ":" + attempt.ToString("N");
    }

    // Validate the ORIGINAL persisted identity. Regenerating LinuxOwner after
    // restart substitutes this process/host for the worker that actually ran.
    // This binds an owner to an attempt; separate evidence must prove exit.
    internal static bool IsAttemptOwner(string? owner, Guid attempt)
    {
        if (attempt == Guid.Empty || string.IsNullOrWhiteSpace(owner)) return false;
        var parts = owner.Split(':');
        return parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[0]) && parts[0].Length <= 64 &&
            int.TryParse(parts[1], out var pid) && pid > 0 &&
            string.Equals(parts[2], attempt.ToString("N"), StringComparison.Ordinal);
    }
}
}
