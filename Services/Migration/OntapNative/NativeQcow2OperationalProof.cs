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
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Formal coverage receipt for a native conversion. Relies on the semantics
/// of successfully completed ONTAP file-clone operations and a complete
/// explicit-fallback writer. It is NOT an independent cryptographic
/// comparison of every guest byte. QCOW2 structural and bounded readback
/// verification remain separate mandatory publication gates.
/// </summary>
public static class NativeQcow2OperationalProof
{
    public sealed record Receipt(
        long GuestVirtualBytes,
        long SourceDataBytes,
        long GuestZeroBytes,
        long OntapClonedBytes,
        long ExplicitFallbackBytes,
        long Qcow2AllocatedClusters,
        int CompletedCloneRanges)
    {
        // Compatibility only: validate receipts persisted by the retired
        // experimental sparse conversion. New conversions never set these fields.
        public long SnapshotProvenZeroBytes { get; init; }
        public string? SnapshotZeroProofSha256 { get; init; }
        public Guid? SnapshotZeroProofSnapshotUuid { get; init; }
    }

    public static Receipt Verify(
        IReadOnlyList<ResolvedGuestExtent> logicalSource,
        Qcow2StandaloneMetadataWriter.Layout layout,
        IReadOnlyList<Qcow2CloneRangePlanner.PlacedExtent> requestedPlacements,
        Qcow2CloneRangePlanner.ClonePlan plan,
        OntapCloneOperationLedger completed)
    {
        ArgumentNullException.ThrowIfNull(logicalSource);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(requestedPlacements);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(completed);

        long virtualCursor = 0, data = 0, zero = 0;
        foreach (var range in logicalSource)
        {
            if (range.GuestOffset != virtualCursor || range.Length <= 0 ||
                range.GuestOffset > layout.VirtualSize ||
                range.Length > layout.VirtualSize - range.GuestOffset)
                throw new InvalidDataException("Logical VMDK mapping contains an invalid guest interval.");
            virtualCursor = checked(virtualCursor + range.Length);
            if (range.Kind == ResolvedExtentKind.Data)
            {
                if (string.IsNullOrWhiteSpace(range.SourceFilePath) ||
                    range.SourceFileOffset < 0)
                    throw new InvalidDataException("Guest data has no resolved physical VMDK location.");
                data = checked(data + range.Length);
            }
            else if (range.Kind == ResolvedExtentKind.Zero)
                zero = checked(zero + range.Length);
            else
                throw new NotSupportedException("Unsupported logical VMDK extent kind.");
        }
        if (virtualCursor != layout.VirtualSize ||
            checked(data + zero) != layout.VirtualSize)
            throw new InvalidDataException("Source guest-visible disk coverage is incomplete.");
        Qcow2CloneCoverageLedger.Validate(requestedPlacements, plan);
        completed.RequireComplete();
        if (checked(plan.ClonableBytes + plan.FallbackBytes) != data)
            throw new InvalidDataException("Physical ONTAP + fallback bytes do not cover all source data.");

        // The same monotonic logical extents that constructed the original
        // sorted QCOW2 data allocation can be checked directly. Rebuilding
        // a second long[] here allocates 8 bytes per mapped cluster (another
        // ~128 MiB for 1 TiB) after the ONTAP clone has completed.
        long lastGuestCluster = -1;
        int allocationIndex = 0;
        foreach (var range in logicalSource)
        {
            if (range.Kind != ResolvedExtentKind.Data)
                continue;
            long first = range.GuestOffset /
                Qcow2StandaloneMetadataWriter.ClusterBytes;
            long last = checked(range.GuestOffset + range.Length - 1) /
                Qcow2StandaloneMetadataWriter.ClusterBytes;
            for (long guestCluster = first; guestCluster <= last; guestCluster++)
            {
                if (guestCluster == lastGuestCluster)
                    continue; // Adjacent data extents can share a cluster.
                if (guestCluster < lastGuestCluster ||
                    allocationIndex >= layout.DataClusters.Count ||
                    layout.DataClusters[allocationIndex].GuestClusterIndex != guestCluster)
                    throw new InvalidDataException(
                        "QCOW2 allocated guest cluster differs from VMDK data ranges.");
                lastGuestCluster = guestCluster;
                allocationIndex++;
            }
        }
        if (allocationIndex != layout.DataClusters.Count)
            throw new InvalidDataException(
                "QCOW2 data cluster count differs from guest data ownership.");

        return new Receipt(layout.VirtualSize, data, zero,
            plan.ClonableBytes, plan.FallbackBytes, layout.DataClusters.Count,
            completed.CompletedOperations);
    }
}
