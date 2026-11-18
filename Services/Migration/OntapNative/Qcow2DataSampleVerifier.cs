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
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Bounded readback of physical source-byte ranges against their QCOW2 target
/// positions, for additional diagnostics. NOT a complete data integrity proof.
/// Must never be used alone as the successful migration acceptance criterion.
/// </summary>
public static class Qcow2DataSampleVerifier
{
    public static async Task<int> VerifyAsync(
        SftpClient connectedProxmox,
        Stream qcow2PartialFile,
        IReadOnlyList<Qcow2CloneRangePlanner.PlacedExtent> physicalPlacements,
        int maximumSamples,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmox);
        ArgumentNullException.ThrowIfNull(qcow2PartialFile);
        ArgumentNullException.ThrowIfNull(physicalPlacements);
        if (!connectedProxmox.IsConnected || !qcow2PartialFile.CanRead ||
            !qcow2PartialFile.CanSeek || maximumSamples < 0 || maximumSamples > 1024)
            throw new ArgumentException("Invalid QCOW2 source verification context.");
        if (maximumSamples == 0 || physicalPlacements.Count == 0)
            return 0;

        const int maxSampleLength = 4096;
        // Placement records may now span hundreds of GiB of contiguous
        // guest data. Choosing one sample per *record* would accidentally
        // reduce a large disk's diagnostics to a single 4-KiB comparison.
        // Select bounded samples by total mapped guest DATA bytes instead.
        long totalDataBytes = 0;
        foreach (var placement in physicalPlacements)
        {
            if (placement.Source.Kind != ResolvedExtentKind.Data ||
                string.IsNullOrWhiteSpace(placement.Source.SourceFilePath) ||
                placement.Source.Length <= 0 ||
                placement.Source.SourceFileOffset < 0 ||
                placement.DestinationQcow2FileOffset < 0)
                throw new InvalidDataException("Invalid QCOW2 physical source mapping.");
            totalDataBytes = checked(totalDataBytes + placement.Source.Length);
        }
        int comparisons = checked((int)Math.Min((long)maximumSamples,
            totalDataBytes / maxSampleLength +
            (totalDataBytes % maxSampleLength != 0 ? 1 : 0)));
        var sourceBuffer = new byte[maxSampleLength];
        var destinationBuffer = new byte[maxSampleLength];
        int placementIndex = 0;
        long previousBytes = 0;
        // A flat source disk commonly contributes all bounded samples.
        // Reopening the same VMDK 64 times over SFTP adds metadata lookups
        // and SSH handle traffic without improving independent readback.
        // Keep only ONE read-only physical source handle open at a time.
        Stream? physicalSource = null;
        string? openPhysicalPath = null;
        try
        {
        for (int i = 0; i < comparisons; i++)
        {
            ct.ThrowIfCancellationRequested();
            // Integer-only evenly spaced sample ranks, avoiding multiplication
            // of full guest disk size by sample index (potential overflow).
            long rank = comparisons == 1 ? totalDataBytes / 2 :
                checked(((totalDataBytes - 1) / (comparisons - 1)) * i +
                    (((totalDataBytes - 1) % (comparisons - 1)) * i) /
                    (comparisons - 1));
            while (placementIndex < physicalPlacements.Count &&
                   rank >= checked(previousBytes +
                       physicalPlacements[placementIndex].Source.Length))
            {
                previousBytes = checked(previousBytes +
                    physicalPlacements[placementIndex].Source.Length);
                placementIndex++;
            }
            if (placementIndex == physicalPlacements.Count)
                throw new InvalidDataException(
                    "QCOW2 data sampling ran beyond mapped source coverage.");
            var p = physicalPlacements[placementIndex];
            int size = checked((int)Math.Min(maxSampleLength, p.Source.Length));
            // Position within the selected run; clamp to its final complete
            // sample window when the evenly spaced rank hits the tail.
            long within = Math.Min(rank - previousBytes,
                p.Source.Length - size);
            long sourceOffset = checked(p.Source.SourceFileOffset + within);
            long destinationOffset = checked(p.DestinationQcow2FileOffset + within);
            if (!string.Equals(openPhysicalPath,
                    p.Source.SourceFilePath, StringComparison.Ordinal))
            {
                physicalSource?.Dispose();
                physicalSource = null;
                openPhysicalPath = null;
                physicalSource = connectedProxmox.OpenRead(p.Source.SourceFilePath);
                openPhysicalPath = p.Source.SourceFilePath;
            }
            if (physicalSource is null || sourceOffset < 0 ||
                sourceOffset > physicalSource.Length - size)
                throw new InvalidDataException(
                    "Physical source sample lies outside VMDK file.");
            physicalSource.Position = sourceOffset;
            physicalSource.ReadExactly(sourceBuffer.AsSpan(0, size));
            if (destinationOffset < 0 ||
                destinationOffset > qcow2PartialFile.Length - size)
                throw new InvalidDataException("QCOW2 sample lies outside image.");
            qcow2PartialFile.Position = destinationOffset;
            qcow2PartialFile.ReadExactly(destinationBuffer.AsSpan(0, size));
            if (!sourceBuffer.AsSpan(0, size).SequenceEqual(destinationBuffer.AsSpan(0, size)))
                throw new InvalidDataException(
                    $"QCOW2 source data sample disagrees at destination offset {destinationOffset}.");
        }
        }
        finally
        {
            physicalSource?.Dispose();
        }
        await Task.CompletedTask;
        return comparisons;
    }
}
