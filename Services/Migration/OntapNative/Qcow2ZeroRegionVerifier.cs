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

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Bounded validation of explicit-zero or inherited-unallocated guest regions
/// that share a QCOW2 physical cluster with data. Unallocated L2 clusters
/// already read as zero by QCOW2 specification; shared clusters require
/// zero-initialized physical bytes. This is a sampling gate, not a substitute
/// for complete integrity evidence.
/// </summary>
public static class Qcow2ZeroRegionVerifier
{
    public static Task<int> SampleAsync(Stream qcow2,
        IReadOnlyList<ResolvedGuestExtent> resolved,
        Qcow2StandaloneMetadataWriter.Layout layout,
        int maximumSamples,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(qcow2);
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(layout);
        if (!qcow2.CanRead || !qcow2.CanSeek ||
            maximumSamples < 0 || maximumSamples > 4096)
            throw new ArgumentException("Invalid QCOW2 zero-region verification context.");

        var clusters = layout.DataClusters;
        if (maximumSamples == 0 || clusters.Count == 0)
            return Task.FromResult(0);

        // First count partial zero regions which share a cluster with real
        // mapped data. The layout already contains ordered guest clusters:
        // avoid constructing an additional per-cluster dictionary and array.
        long candidateCount = 0;
        foreach (var region in resolved)
        {
            ct.ThrowIfCancellationRequested();
            if (region.Kind != ResolvedExtentKind.Zero)
                continue;
            if (region.GuestOffset < 0 || region.Length <= 0 ||
                region.GuestOffset > long.MaxValue - region.Length)
                throw new InvalidDataException("Invalid QCOW2 guest zero extent.");
            long last = (region.GuestOffset + region.Length - 1) /
                Qcow2StandaloneMetadataWriter.ClusterBytes;
            int cursor = LowerBound(clusters,
                region.GuestOffset / Qcow2StandaloneMetadataWriter.ClusterBytes);
            while (cursor < clusters.Count &&
                   clusters[cursor].GuestClusterIndex <= last)
            {
                candidateCount = checked(candidateCount + 1);
                cursor++;
            }
        }
        if (candidateCount == 0)
            return Task.FromResult(0);

        // Spread bounded probes over the ENTIRE guest virtual address range,
        // not only the first 64 zero/data boundaries. For each selected
        // candidate check both beginning and end, still at most 4 KiB each.
        int selectedCandidates = checked((int)Math.Min(
            candidateCount, (maximumSamples + 1L) / 2L));
        long nextRank = selectedCandidates == 1 ? candidateCount / 2 : 0;
        int selected = 0;
        long candidateRank = 0;
        int comparisons = 0;
        var buffer = new byte[4096];
        foreach (var region in resolved)
        {
            if (selected >= selectedCandidates)
                break;
            ct.ThrowIfCancellationRequested();
            if (region.Kind != ResolvedExtentKind.Zero)
                continue;
            long end = checked(region.GuestOffset + region.Length);
            long last = (end - 1) / Qcow2StandaloneMetadataWriter.ClusterBytes;
            int cursor = LowerBound(clusters,
                region.GuestOffset / Qcow2StandaloneMetadataWriter.ClusterBytes);
            while (cursor < clusters.Count &&
                   clusters[cursor].GuestClusterIndex <= last)
            {
                ct.ThrowIfCancellationRequested();
                if (candidateRank == nextRank)
                {
                    var physicalCluster = clusters[cursor];
                    long clusterStart = checked(physicalCluster.GuestClusterIndex *
                        Qcow2StandaloneMetadataWriter.ClusterBytes);
                    long begin = Math.Max(region.GuestOffset, clusterStart);
                    long finish = Math.Min(end,
                        checked(clusterStart + Qcow2StandaloneMetadataWriter.ClusterBytes));
                    if (finish <= begin)
                        throw new InvalidDataException("Invalid zero/data cluster intersection.");

                    void VerifyAt(long guestStart)
                    {
                        int take = checked((int)Math.Min(buffer.Length, finish - guestStart));
                        long offset = checked(physicalCluster.FileOffset + guestStart - clusterStart);
                        if (offset < 0 || offset > qcow2.Length - take)
                            throw new InvalidDataException("QCOW2 zero region maps past physical image.");
                        qcow2.Position = offset;
                        qcow2.ReadExactly(buffer.AsSpan(0, take));
                        for (int i = 0; i < take; i++)
                            if (buffer[i] != 0)
                                throw new InvalidDataException(
                                    $"Nonzero QCOW2 data found in guest zero region at {guestStart}.");
                        comparisons++;
                    }

                    VerifyAt(begin);
                    if (comparisons < maximumSamples && finish - begin > buffer.Length)
                        VerifyAt(Math.Max(begin, finish - buffer.Length));
                    selected++;
                    if (selected >= selectedCandidates)
                        break;
                    nextRank = checked((long)selected * (candidateCount - 1) /
                        (selectedCandidates - 1));
                }
                candidateRank++;
                cursor++;
            }
        }
        if (selected != selectedCandidates)
            throw new InvalidDataException(
                "QCOW2 zero/data extent mapping changed during bounded readback.");
        return Task.FromResult(comparisons);
    }
    public static async Task VerifyAllocatedAsync(Stream qcow2,
        IReadOnlyList<ResolvedGuestExtent> resolved,
        Qcow2StandaloneMetadataWriter.Layout layout,
        CancellationToken ct)
    {
        const int clusterBytes = Qcow2StandaloneMetadataWriter.ClusterBytes;
        byte[]? buffer = null;
        var clusters = layout.DataClusters;
        var fileLength = qcow2.Length;
        foreach (var region in resolved)
        {
            ct.ThrowIfCancellationRequested();
            if (region.Kind != ResolvedExtentKind.Zero)
                continue;
            long end = checked(region.GuestOffset + region.Length);
            long last = (end - 1) / clusterBytes;
            int first = LowerBound(clusters, region.GuestOffset / clusterBytes);
            for (int i = first; i < clusters.Count && clusters[i].GuestClusterIndex <= last; i++)
            {
                ct.ThrowIfCancellationRequested();
                var cluster = clusters[i];
                long clusterStart = checked(cluster.GuestClusterIndex * clusterBytes);
                long begin = Math.Max(region.GuestOffset, clusterStart);
                int length = (int)(Math.Min(end, checked(clusterStart + clusterBytes)) - begin);
                long offset = checked(cluster.FileOffset + begin - clusterStart);
                if (length <= 0 || offset < 0 || offset > fileLength - length)
                    throw new InvalidDataException("QCOW2 zero region maps outside the allocated image.");

                buffer ??= new byte[clusterBytes];
                qcow2.Position = offset;
                await qcow2.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                if (buffer.AsSpan(0, length).IndexOfAnyExcept((byte)0) >= 0)
                    throw new InvalidDataException($"Nonzero QCOW2 data found in guest zero region at {begin}.");
            }
        }
    }

    private static int LowerBound(
        IReadOnlyList<Qcow2StandaloneMetadataWriter.ClusterPlacement> clusters,
        long guestIndex)
    {
        int low = 0, high = clusters.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (clusters[mid].GuestClusterIndex < guestIndex)
                low = mid + 1;
            else
                high = mid;
        }
        return low;
    }

}
