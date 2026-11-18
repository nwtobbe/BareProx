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

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Validates the exact standalone, noncompressed QCOW2 v3 layout emitted by
/// Qcow2StandaloneMetadataWriter. This checks all metadata pointers, all
/// virtual L2 mappings and all refcount entries, but does NOT read guest data
/// or prove VMDK guest-byte equivalence.
///
/// Every remote metadata read is cluster-sized. Never issue a separate SFTP
/// seek/read for each individual L1, L2 or refcount entry on a large VM.
/// </summary>
public static class Qcow2StructureValidator
{
    private const int ClusterBytes = Qcow2StandaloneMetadataWriter.ClusterBytes;
    private const int TableEntriesPerCluster = ClusterBytes / 8;
    private const int RefcountEntriesPerCluster = ClusterBytes / 2;
    private const ulong CopiedFlag = 1UL << 63;

    public static void Validate(Stream image, Qcow2StandaloneMetadataWriter.Layout layout)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(layout);
        if (!image.CanSeek || !image.CanRead)
            throw new ArgumentException(
                "QCOW2 validation requires a readable seekable stream.");
        if (layout.VirtualSize <= 0 || layout.MetadataClusters <= 0 ||
            image.Length != layout.FileLength ||
            image.Length <= 0 || image.Length % ClusterBytes != 0)
            throw new InvalidDataException(
                "QCOW2 image length or planned metadata layout is invalid.");

        var header = new byte[104];
        ReadAt(image, 0, header);
        if (U32(header, 0) != 0x514649fb ||
            U32(header, 4) != 3 ||
            U64(header, 8) != 0 ||
            U32(header, 16) != 0 ||
            U32(header, 20) != 16 ||
            U64(header, 24) != (ulong)layout.VirtualSize ||
            U32(header, 32) != 0 ||
            U32(header, 60) != 0 ||
            U64(header, 64) != 0 ||
            U64(header, 72) != 0 ||
            U64(header, 80) != 0 ||
            U64(header, 88) != 0 ||
            U32(header, 96) != 4 ||
            U32(header, 100) != 104)
            throw new InvalidDataException(
                "Unsupported or corrupt standalone QCOW2 v3 header.");

        long guestClusters = DivideUp(layout.VirtualSize, ClusterBytes);
        long l1Entries = DivideUp(guestClusters, TableEntriesPerCluster);
        long l1Clusters = DivideUp(checked(l1Entries * 8), ClusterBytes);
        long refTableOffset = checked((long)U64(header, 48));
        long l1Offset = checked((long)U64(header, 40));
        long refTableClusters = U32(header, 56);
        long physicalClusters = image.Length / ClusterBytes;
        long expectedRefBlocks = DivideUp(physicalClusters, RefcountEntriesPerCluster);
        long refBlocksOffset = layout.RefcountBlockOffset;
        long l2Offset = checked(refBlocksOffset +
            checked(expectedRefBlocks * ClusterBytes));
        long firstDataOffset = checked(layout.MetadataClusters * ClusterBytes);

        if (U32(header, 36) != l1Entries ||
            l1Offset != layout.L1Offset ||
            refTableOffset != layout.RefcountTableOffset ||
            l1Offset != ClusterBytes ||
            refTableOffset != checked(l1Offset + l1Clusters * ClusterBytes) ||
            refTableClusters != DivideUp(checked(expectedRefBlocks * 8), ClusterBytes) ||
            refBlocksOffset != checked(refTableOffset + refTableClusters * ClusterBytes) ||
            l2Offset < refBlocksOffset ||
            l2Offset > firstDataOffset ||
            firstDataOffset > image.Length ||
            !IsClusterAligned(refBlocksOffset))
            throw new InvalidDataException(
                "QCOW2 L1/refcount/L2 allocation differs from the planned layout.");

        var groups = new List<long>();
        long previousGuest = -1;
        long previousGroup = -1;
        for (int i = 0; i < layout.DataClusters.Count; i++)
        {
            var placement = layout.DataClusters[i];
            if (placement.GuestClusterIndex <= previousGuest ||
                placement.GuestClusterIndex >= guestClusters ||
                placement.FileOffset != checked(firstDataOffset +
                    checked((long)i * ClusterBytes)))
                throw new InvalidDataException(
                    "QCOW2 data cluster placement is missing, repeated or out of sequence.");

            long group = placement.GuestClusterIndex / TableEntriesPerCluster;
            if (group != previousGroup)
                groups.Add(group);
            previousGroup = group;
            previousGuest = placement.GuestClusterIndex;
        }
        if (checked(firstDataOffset +
                checked((long)layout.DataClusters.Count * ClusterBytes)) !=
            image.Length ||
            checked((long)groups.Count * ClusterBytes) != firstDataOffset - l2Offset)
            throw new InvalidDataException(
                "QCOW2 data or L2 table region differs from the planned metadata allocation.");

        // Verify every L1 slot (including empty slots) with ONE SFTP read per
        // metadata cluster. The writer assigns consecutive L2 clusters to
        // increasing nonempty guest L1 groups.
        var buffer = new byte[ClusterBytes];
        int nextGroup = 0;
        for (long l1Cluster = 0; l1Cluster < l1Clusters; l1Cluster++)
        {
            ReadAt(image, checked(l1Offset + l1Cluster * ClusterBytes), buffer);
            for (int entry = 0; entry < TableEntriesPerCluster; entry++)
            {
                long index = checked(l1Cluster * TableEntriesPerCluster + entry);
                ulong expected = 0;
                if (index < l1Entries &&
                    nextGroup < groups.Count && groups[nextGroup] == index)
                {
                    expected = checked((ulong)(l2Offset +
                        checked((long)nextGroup * ClusterBytes))) | CopiedFlag;
                    nextGroup++;
                }
                ulong actual = BinaryPrimitives.ReadUInt64BigEndian(
                    buffer.AsSpan(entry * 8, 8));
                if (actual != expected)
                    throw new InvalidDataException(
                        $"QCOW2 L1 group {index} has an unexpected pointer or flags.");
            }
        }
        if (nextGroup != groups.Count)
            throw new InvalidDataException("QCOW2 L1 references do not cover every L2 group.");

        // Verify all guest-visible L2 entries (including unallocated zeros)
        // using ONE SFTP read per L2 table. Only data clusters in the planned
        // guest map may point to allocated physical QCOW2 data clusters.
        int nextPlacement = 0;
        for (int tableIndex = 0; tableIndex < groups.Count; tableIndex++)
        {
            ReadAt(image, checked(l2Offset +
                checked((long)tableIndex * ClusterBytes)), buffer);
            long guestBase = checked(groups[tableIndex] * TableEntriesPerCluster);
            for (int entry = 0; entry < TableEntriesPerCluster; entry++)
            {
                long guestIndex = checked(guestBase + entry);
                ulong expected = 0;
                if (nextPlacement < layout.DataClusters.Count &&
                    layout.DataClusters[nextPlacement].GuestClusterIndex == guestIndex)
                {
                    expected = checked((ulong)layout.DataClusters[nextPlacement].FileOffset) |
                        CopiedFlag;
                    nextPlacement++;
                }
                ulong actual = BinaryPrimitives.ReadUInt64BigEndian(
                    buffer.AsSpan(entry * 8, 8));
                if (actual != expected)
                    throw new InvalidDataException(
                        $"QCOW2 guest cluster {guestIndex} is not mapped to its planned data block.");
            }
        }
        if (nextPlacement != layout.DataClusters.Count)
            throw new InvalidDataException("QCOW2 L2 tables omit allocated guest data.");

        // The generated refcount table is contiguous and followed by exactly
        // one 16-bit refcount block for each populated physical block range.
        // Check ALL table entries; no stray pointers may remain beyond the
        // last expected refcount block.
        long tableEntries = checked(refTableClusters * TableEntriesPerCluster);
        for (long tableCluster = 0; tableCluster < refTableClusters; tableCluster++)
        {
            ReadAt(image, checked(refTableOffset + tableCluster * ClusterBytes), buffer);
            for (int entry = 0; entry < TableEntriesPerCluster; entry++)
            {
                long index = checked(tableCluster * TableEntriesPerCluster + entry);
                ulong expected = index < expectedRefBlocks
                    ? checked((ulong)(refBlocksOffset +
                        checked(index * ClusterBytes))) : 0;
                ulong actual = BinaryPrimitives.ReadUInt64BigEndian(
                    buffer.AsSpan(entry * 8, 8));
                if (actual != expected)
                    throw new InvalidDataException(
                        $"QCOW2 refcount table entry {index} does not match allocation.");
            }
        }
        if (tableEntries < expectedRefBlocks)
            throw new InvalidDataException("QCOW2 refcount table is too small.");

        // Each refcount block is read once, not 32768 times. Unused entries
        // in the final block must stay zero and every real metadata/data
        // physical cluster must have refcount exactly one.
        for (long block = 0; block < expectedRefBlocks; block++)
        {
            ReadAt(image, checked(refBlocksOffset + block * ClusterBytes), buffer);
            long firstPhysical = checked(block * RefcountEntriesPerCluster);
            int used = checked((int)Math.Min(
                RefcountEntriesPerCluster, physicalClusters - firstPhysical));
            for (int entry = 0; entry < RefcountEntriesPerCluster; entry++)
            {
                ushort actual = BinaryPrimitives.ReadUInt16BigEndian(
                    buffer.AsSpan(entry * 2, 2));
                ushort expected = (ushort)(entry < used ? 1 : 0);
                if (actual != expected)
                    throw new InvalidDataException(
                        $"QCOW2 physical cluster {firstPhysical + entry} has an invalid refcount.");
            }
        }
    }

    private static long DivideUp(long n, long d) =>
        checked(n / d + (n % d == 0 ? 0 : 1));

    private static bool IsClusterAligned(long value) =>
        value >= 0 && value % ClusterBytes == 0;

    private static uint U32(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));

    private static ulong U64(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(offset, 8));

    private static void ReadAt(Stream stream, long offset, byte[] buffer)
    {
        if (offset < 0 || offset > stream.Length ||
            buffer.Length > stream.Length - offset)
            throw new InvalidDataException(
                "QCOW2 metadata pointer is beyond image length.");
        stream.Position = offset;
        stream.ReadExactly(buffer);
    }
}
