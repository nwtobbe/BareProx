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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Produces standalone, non-compressed QCOW2 v3 metadata for an explicitly
/// allocated set of guest clusters. Writes only metadata; caller must populate
/// every allocated data cluster and validate it before publication.
/// </summary>
public static class Qcow2StandaloneMetadataWriter
{
    public const int ClusterBits = 16;
    public const int ClusterBytes = 1 << ClusterBits;
    private const long L2Entries = ClusterBytes / 8;
    private const long RefcountEntries = ClusterBytes / 2; // refcount_order=4 (16-bit)
    private const ulong QcowMagic = 0x514649fb;
    private const ulong CopiedFlag = 1UL << 63;

    // A full 1-TiB QCOW2 contains 16,777,216 allocated 64-KiB data
    // clusters. Storing every placement as a separate class allocates that
    // many objects plus list references. A readonly value record stores both
    // 64-bit offsets inline in the list without per-cluster object headers.
    public readonly record struct ClusterPlacement(long GuestClusterIndex, long FileOffset);
    public sealed record Layout(long VirtualSize, long FileLength,
        IReadOnlyList<ClusterPlacement> DataClusters, long L1Offset,
        long RefcountTableOffset, long RefcountBlockOffset, long MetadataClusters);

    public static Layout Create(Stream target, long virtualSize, IReadOnlyCollection<long> allocatedGuestClusters)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(allocatedGuestClusters);
        if (!target.CanSeek || !target.CanWrite)
            throw new ArgumentException("QCOW2 staging file must be writable and seekable.", nameof(target));
        // This writer never overwrites/reuses an old disk. A freshly created
        // empty file is essential: all referenced metadata clusters are
        // completely rewritten below, while data holes initially read zero.
        if (target.Length != 0)
            throw new InvalidOperationException(
                "QCOW2 metadata writer requires an exclusive new empty staging file.");
        if (virtualSize <= 0 || virtualSize > (1L << 54))
            throw new ArgumentOutOfRangeException(nameof(virtualSize));

        long guestClusterCount = DivideUp(virtualSize, ClusterBytes);
        // The native physical planner supplies an ascending long[] already.
        // Re-sorting and copying it doubles the 8-bytes-per-cluster guest
        // index memory burden (about 128 MiB for 1 TiB fully allocated).
        // Reuse only a provably ascending caller-owned array; preserve the
        // existing sort semantics for any unordered external collection.
        static bool IsAscending(long[] values)
        {
            for (int i = 1; i < values.Length; i++)
                if (values[i] <= values[i - 1])
                    return false;
            return true;
        }
        var guests = allocatedGuestClusters is long[] ready && IsAscending(ready)
            ? ready : allocatedGuestClusters.OrderBy(x => x).ToArray();
        // Validate bounds and distinctness before creating any target file.
        for (int i = 0; i < guests.Length; i++)
            if (guests[i] < 0 || guests[i] >= guestClusterCount ||
                (i != 0 && guests[i] <= guests[i - 1]))
                throw new InvalidDataException(
                    "Duplicate or out-of-bounds allocated guest cluster.");

        // Each distinct ordered group owns exactly one physical L2 cluster.
        // Compute these groups only once and reuse their numeric indices
        // for all L1 and L2 metadata writes.
        var l2Groups = guests.Select(g => g / L2Entries)
            .Distinct().ToArray();
        long l1Entries = DivideUp(guestClusterCount, L2Entries);
        if (l1Entries > uint.MaxValue)
            throw new NotSupportedException("QCOW2 L1 entry count too large.");
        long l1Clusters = DivideUp(checked(l1Entries * 8), ClusterBytes);
        long l2Clusters = l2Groups.LongLength;
        long refTableClusters = 1;
        long refBlocks;
        long metadata;
        while (true)
        {
            // Cluster 0 header, then L1, then refcount table, refcount blocks, and L2.
            long nonRef = checked(1 + l1Clusters + refTableClusters + l2Clusters + guests.LongLength);
            refBlocks = DivideUp(nonRef, RefcountEntries - 1); // conservative fixed point start
            while (true)
            {
                long needed = DivideUp(checked(nonRef + refBlocks), RefcountEntries);
                if (needed == refBlocks) break;
                refBlocks = needed;
            }
            long neededTable = DivideUp(checked(refBlocks * 8), ClusterBytes);
            if (neededTable == refTableClusters) break;
            refTableClusters = neededTable;
        }
        if (refBlocks > refTableClusters * (ClusterBytes / 8L))
            throw new NotSupportedException("Refcount table capacity exceeded.");

        long l1Start = 1;
        long refTableStart = checked(l1Start + l1Clusters);
        long refBlocksStart = checked(refTableStart + refTableClusters);
        long l2Start = checked(refBlocksStart + refBlocks);
        long dataStart = checked(l2Start + l2Clusters);
        metadata = dataStart;
        long totalClusters = checked(dataStart + guests.LongLength);
        if (totalClusters > RefcountEntries * refBlocks)
            throw new InvalidOperationException("Refcount block layout underallocated.");
        long finalLength = checked(totalClusters * ClusterBytes);

        target.SetLength(finalLength);
        // Do not zero every metadata cluster and then immediately write it
        // again over SSH/SFTP. L1, L2, refcount table and refcount blocks are
        // ALL written below as complete zero-filled 64-KiB clusters, exactly
        // once. Likewise write one complete header cluster so even its
        // reserved bytes are explicitly zero rather than depending on
        // storage-server extension or sparse-hole behavior.
        var header = new byte[ClusterBytes];
        W32(header, 0, checked((uint)QcowMagic));
        W32(header, 4, 3); // QCOW2 v3
        W64(header, 8, 0); // No backing file
        W32(header, 16, 0);
        W32(header, 20, ClusterBits);
        W64(header, 24, checked((ulong)virtualSize));
        W32(header, 32, 0); // No encryption
        W32(header, 36, checked((uint)l1Entries));
        W64(header, 40, checked((ulong)l1Start * ClusterBytes));
        W64(header, 48, checked((ulong)refTableStart * ClusterBytes));
        W32(header, 56, checked((uint)refTableClusters));
        W32(header, 60, 0); // No snapshots
        W64(header, 64, 0);
        W64(header, 72, 0); // incompatible_features
        W64(header, 80, 0); // compatible_features
        W64(header, 88, 0); // autoclear_features
        W32(header, 96, 4); // refcount_order = 4 => 16 bit entries
        W32(header, 100, 104);
        WriteAt(target, 0, header);

        // Write each refcount table cluster once. Individual seek/write calls
        // over SFTP become prohibitively expensive with large images.
        for (long tableCluster = 0; tableCluster < refTableClusters; tableCluster++)
        {
            var tableBytes = new byte[ClusterBytes];
            long firstBlock = checked(tableCluster * (ClusterBytes / 8L));
            long entries = Math.Min(ClusterBytes / 8L, refBlocks - firstBlock);
            for (long i = 0; i < entries; i++)
            {
                var pointer = checked((ulong)(refBlocksStart + firstBlock + i) * ClusterBytes);
                BinaryPrimitives.WriteUInt64BigEndian(
                    tableBytes.AsSpan(checked((int)i * 8), 8), pointer);
            }
            WriteAt(target, checked((refTableStart + tableCluster) * ClusterBytes), tableBytes);
        }

        // One buffered write per refcount block, rather than one SFTP
        // operation per physical cluster.
        for (long block = 0; block < refBlocks; block++)
        {
            var counts = new byte[ClusterBytes];
            long firstPhysical = checked(block * RefcountEntries);
            long used = Math.Min(RefcountEntries, totalClusters - firstPhysical);
            for (long i = 0; i < used; i++)
                BinaryPrimitives.WriteUInt16BigEndian(
                    counts.AsSpan(checked((int)i * 2), 2), 1);
            WriteAt(target, checked((refBlocksStart + block) * ClusterBytes), counts);
        }

        // Buffer the entire L1 table cluster by cluster. L2 groups are
        // already sorted with physical group N at l2Start + N, avoiding a
        // second per-group dictionary and its heap allocation overhead.
        // Walk the sorted non-empty L1 entries once. A sparse multi-TB
        // guest must not repeatedly scan all L2 groups for each L1 cluster.
        long groupCursor = 0;
        for (long l1Cluster = 0; l1Cluster < l1Clusters; l1Cluster++)
        {
            var entries = new byte[ClusterBytes];
            long firstGroup = checked(l1Cluster * L2Entries);
            long endGroup = checked(firstGroup + L2Entries);
            while (groupCursor < l2Groups.LongLength &&
                   l2Groups[groupCursor] < endGroup)
            {
                var group = l2Groups[groupCursor];
                if (group < firstGroup)
                    throw new InvalidDataException("Unsorted QCOW2 L2 groups.");
                long l2PhysicalIndex = checked(l2Start + groupCursor);
                groupCursor++;
                BinaryPrimitives.WriteUInt64BigEndian(
                    entries.AsSpan(checked((int)(group - firstGroup) * 8), 8),
                    checked((ulong)l2PhysicalIndex * ClusterBytes) | CopiedFlag);
            }
            WriteAt(target, checked((l1Start + l1Cluster) * ClusterBytes), entries);
        }

        // Each L2 cluster is written once after its guest mappings are built.
        var placed = new List<ClusterPlacement>(guests.Length);
        long guestCursor = 0;
        for (int groupNumber = 0; groupNumber < l2Groups.Length; groupNumber++)
        {
            var group = l2Groups[groupNumber];
            var entries = new byte[ClusterBytes];
            while (guestCursor < guests.LongLength && guests[guestCursor] / L2Entries == group)
            {
                long index = guests[guestCursor];
                long physical = checked(dataStart + guestCursor);
                long fileOffset = checked(physical * ClusterBytes);
                BinaryPrimitives.WriteUInt64BigEndian(
                    entries.AsSpan(checked((int)(index % L2Entries) * 8), 8),
                    checked((ulong)fileOffset) | CopiedFlag);
                placed.Add(new ClusterPlacement(index, fileOffset));
                guestCursor++;
            }
            WriteAt(target, checked((l2Start + groupNumber) * ClusterBytes), entries);
        }

        target.Flush();
        return new Layout(virtualSize, finalLength, placed, l1Start * ClusterBytes,
            refTableStart * ClusterBytes, refBlocksStart * ClusterBytes, metadata);
    }

    private static long DivideUp(long n, long d) => checked(n / d + (n % d == 0 ? 0 : 1));
    private static void WriteAt(Stream stream, long offset, byte[] bytes)
    {
        stream.Position = offset;
        stream.Write(bytes);
    }
    private static void WriteU64(Stream stream, long offset, ulong v)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, v);
        WriteAt(stream, offset, bytes);
    }
    private static void WriteU16(Stream stream, long offset, ushort v)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, v);
        WriteAt(stream, offset, bytes);
    }
    private static void W32(byte[] b, int p, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(p, 4), v);
    private static void W64(byte[] b, int p, ulong v) => BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(p, 8), v);
}
