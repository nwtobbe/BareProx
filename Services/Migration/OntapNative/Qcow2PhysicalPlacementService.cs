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

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Joins logical guest extents to QCOW2 physical data allocation, splitting
/// each source run at guest cluster boundaries without reading guest bytes.
/// </summary>
public static class Qcow2PhysicalPlacementService
{
    public static long[] SelectDataClusters(IReadOnlyList<ResolvedGuestExtent> extents, long virtualSize)
    {
        ArgumentNullException.ThrowIfNull(extents);
        ValidateCoverage(extents, virtualSize);
        // ResolvedGuestExtent intervals are already ordered, disjoint and
        // gap-free (ValidateCoverage). Their data cluster indices are thus
        // monotonic. A SortedSet<long> inserts millions of heap nodes for
        // a large VM; append/deduplicate into one packed list instead.
        var indexes = new List<long>();
        long previous = -1;
        foreach (var e in extents)
        {
            if (e.Kind != ResolvedExtentKind.Data) continue;
            var last = checked(e.GuestOffset + e.Length - 1);
            for (long i = e.GuestOffset / Qcow2StandaloneMetadataWriter.ClusterBytes;
                 i <= last / Qcow2StandaloneMetadataWriter.ClusterBytes; i++)
            {
                if (i == previous) continue;
                if (i < previous)
                    throw new InvalidOperationException(
                        "QCOW2 data cluster selection is not ordered.");
                indexes.Add(i);
                previous = i;
            }
        }
        return indexes.ToArray();
    }

    public static IReadOnlyList<Qcow2CloneRangePlanner.PlacedExtent> BuildPlacements(
        IReadOnlyList<ResolvedGuestExtent> extents,
        Qcow2StandaloneMetadataWriter.Layout layout,
        Func<string, string> verifiedPhysicalToOntapPath)
    {
        ArgumentNullException.ThrowIfNull(extents);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(verifiedPhysicalToOntapPath);
        ValidateCoverage(extents, layout.VirtualSize);
        var placements = new List<Qcow2CloneRangePlanner.PlacedExtent>();
        // A resolved source VMDK may contribute millions of small QCOW2
        // slices. Map its canonical ONTAP source path only ONCE, retaining
        // the same immutable string for all slices of that physical file.
        // This dictionary grows by distinct physical VMDK files, never
        // by guest clusters or snapshot grains.
        var mappedSources = new Dictionary<string, string>(StringComparer.Ordinal);
        // A dictionary per allocated QCOW2 cluster substantially duplicates
        // layout memory for large sparse disks. Data extents walk guest
        // offsets monotonically, so a forward-only placement cursor gives
        // O(extents + clusters) mapping with constant additional memory.
        int allocationCursor = 0;
        foreach (var e in extents)
        {
            if (e.Kind != ResolvedExtentKind.Data) continue;
            if (string.IsNullOrWhiteSpace(e.SourceFilePath))
                throw new InvalidOperationException("Data extent missing physical source.");
            if (!mappedSources.TryGetValue(e.SourceFilePath, out var sourceOnOntap))
            {
                sourceOnOntap = verifiedPhysicalToOntapPath(e.SourceFilePath);
                if (string.IsNullOrWhiteSpace(sourceOnOntap))
                    throw new InvalidDataException(
                        "Physical VMware extent has no verified ONTAP source path.");
                mappedSources.Add(e.SourceFilePath, sourceOnOntap);
            }
            long end = checked(e.GuestOffset + e.Length);
            for (long start = e.GuestOffset; start < end;)
            {
                long guestCluster = start / Qcow2StandaloneMetadataWriter.ClusterBytes;
                while (allocationCursor < layout.DataClusters.Count &&
                       layout.DataClusters[allocationCursor].GuestClusterIndex < guestCluster)
                    allocationCursor++;
                if (allocationCursor == layout.DataClusters.Count ||
                    layout.DataClusters[allocationCursor].GuestClusterIndex != guestCluster)
                    throw new InvalidDataException(
                        "QCOW2 physical placement has no allocated cluster for guest data.");
                long physical = layout.DataClusters[allocationCursor].FileOffset;
                long available = Qcow2StandaloneMetadataWriter.ClusterBytes -
                    start % Qcow2StandaloneMetadataWriter.ClusterBytes;
                long length = Math.Min(available, end - start);
                var slice = e with {
                    GuestOffset = start, Length = length,
                    SourceFileOffset = checked(e.SourceFileOffset + start - e.GuestOffset)
                };
                AppendContiguous(placements,
                    new Qcow2CloneRangePlanner.PlacedExtent(
                        slice, sourceOnOntap,
                        checked(physical + start % Qcow2StandaloneMetadataWriter.ClusterBytes)));
                start = checked(start + length);
            }
        }
        return placements;
    }

    /// <summary>
    /// Contiguous VMware source runs and sequentially placed QCOW2 physical
    /// data clusters form ONE cloneable physical range. Do not preserve an
    /// artificial 64-KiB object boundary in the allocation plan: a 1-TiB
    /// flat VMDK would otherwise create about 16 million placement objects.
    /// Never merge across a guest hole, physical QCOW2 gap, different VMDK
    /// offset/file, source layer or ONTAP source mapping.
    /// </summary>
    private static void AppendContiguous(
        List<Qcow2CloneRangePlanner.PlacedExtent> placements,
        Qcow2CloneRangePlanner.PlacedExtent next)
    {
        if (placements.Count != 0)
        {
            var prior = placements[^1];
            if (prior.Source.Kind == ResolvedExtentKind.Data &&
                next.Source.Kind == ResolvedExtentKind.Data &&
                string.Equals(prior.Source.SourceFilePath,
                    next.Source.SourceFilePath, StringComparison.Ordinal) &&
                string.Equals(prior.Source.OwningLayerId,
                    next.Source.OwningLayerId, StringComparison.Ordinal) &&
                string.Equals(prior.VerifiedOntapSourcePath,
                    next.VerifiedOntapSourcePath, StringComparison.Ordinal) &&
                checked(prior.Source.GuestOffset + prior.Source.Length) ==
                    next.Source.GuestOffset &&
                checked(prior.Source.SourceFileOffset + prior.Source.Length) ==
                    next.Source.SourceFileOffset &&
                checked(prior.DestinationQcow2FileOffset + prior.Source.Length) ==
                    next.DestinationQcow2FileOffset)
            {
                placements[^1] = prior with
                {
                    Source = prior.Source with
                    {
                        Length = checked(prior.Source.Length + next.Source.Length)
                    }
                };
                return;
            }
        }
        placements.Add(next);
    }

    private static void ValidateCoverage(IReadOnlyList<ResolvedGuestExtent> extents, long size)
    {
        if (size <= 0 || extents.Count == 0)
            throw new InvalidOperationException("Missing virtual disk coverage.");
        long next = 0;
        foreach (var e in extents)
        {
            if (e.GuestOffset != next || e.Length <= 0 || e.Length > size - next)
                throw new InvalidOperationException("Resolved extent map has gaps, overlaps or invalid lengths.");
            next = checked(next + e.Length);
        }
        if (next != size)
            throw new InvalidOperationException("Resolved extent map does not cover virtual disk.");
    }
}
