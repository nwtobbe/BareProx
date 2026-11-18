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

using System.Diagnostics;
using BareProx.Services.Migration.OntapNative.Contracts;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>Compares the requested share of mapped guest data before the disk is published.</summary>
internal static class NativeDiskReadbackVerifier
{
    internal const int FullCoverage = 10_000;

    public static async Task VerifyAsync(SftpClient sftp, Stream destination,
        IReadOnlyList<Qcow2CloneRangePlanner.PlacedExtent> placements, int hundredths,
        Func<string, string> resolveSource,
        Func<long, long, CancellationToken, Task>? reportProgress, CancellationToken ct)
    {
        if (hundredths is < 1 or > FullCoverage)
            throw new ArgumentOutOfRangeException(nameof(hundredths));
        if (!sftp.IsConnected || !destination.CanRead || !destination.CanSeek)
            throw new ArgumentException("Disk verification requires readable source and destination streams.");

        long totalBytes = 0;
        foreach (var placement in placements)
        {
            ct.ThrowIfCancellationRequested();
            var source = placement.Source;
            if (source.Kind != ResolvedExtentKind.Data || source.Length <= 0 ||
                string.IsNullOrWhiteSpace(source.SourceFilePath) || source.SourceFileOffset < 0 ||
                placement.DestinationQcow2FileOffset < 0)
                throw new InvalidDataException("Invalid physical mapping for disk verification.");
            totalBytes = checked(totalBytes + source.Length);
        }
        if (totalBytes == 0)
            return;

        const int bufferSize = 1024 * 1024;
        const long maxWindowSize = 64L * 1024 * 1024;
        long windowCount = hundredths == FullCoverage ? 1 : Math.Min(totalBytes,
            Math.Max(64, 1 + (totalBytes - 1) / maxWindowSize));
        long windowSize = Math.DivRem(totalBytes, windowCount, out long extraWindowBytes);
        long expectedBytes = VerificationBytes(totalBytes, hundredths);
        var sourceBuffer = new byte[bufferSize];
        var destinationBuffer = new byte[bufferSize];
        var destinationLength = destination.Length;
        long checkedBytes = 0;
        long lastProgress = Stopwatch.GetTimestamp();
        if (reportProgress is not null)
            await reportProgress(checkedBytes, expectedBytes, ct).ConfigureAwait(false);

        Stream? sourceStream = null;
        string? openedPath = null;
        long sourceLength = 0;
        int placementIndex = 0;
        long placementStart = 0;
        try
        {
            for (long window = 0, start = 0; window < windowCount; window++)
            {
                ct.ThrowIfCancellationRequested();
                long windowEnd = start + windowSize + (window < extraWindowBytes ? 1 : 0);
                long length = VerificationBytes(windowEnd, hundredths) - VerificationBytes(start, hundredths);
                long offset = start + (windowEnd - start - length) / 2;
                start = windowEnd;

                // Rounding the cumulative share gives a total of exactly
                // ceil(mapped bytes * hundredths / 10,000), with no overlapping samples.
                while (length > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    while (placementIndex < placements.Count &&
                           offset >= placementStart + placements[placementIndex].Source.Length)
                        placementStart += placements[placementIndex++].Source.Length;
                    if (placementIndex == placements.Count)
                        throw new InvalidDataException("Disk verification exceeded the mapped data.");

                    var placement = placements[placementIndex];
                    var source = placement.Source;
                    var sourcePath = source.SourceFilePath!;
                    if (sourceStream is null || !string.Equals(openedPath, sourcePath, StringComparison.Ordinal))
                    {
                        sourceStream?.Dispose();
                        sourceStream = null;
                        sourceStream = sftp.OpenRead(resolveSource(sourcePath));
                        openedPath = sourcePath;
                        sourceLength = sourceStream.Length;
                    }

                    long within = offset - placementStart;
                    int count = (int)Math.Min(bufferSize, Math.Min(length, source.Length - within));
                    long sourceOffset = checked(source.SourceFileOffset + within);
                    long destinationOffset = checked(placement.DestinationQcow2FileOffset + within);
                    if (sourceOffset > sourceLength - count || destinationOffset > destinationLength - count)
                        throw new InvalidDataException("Disk verification range lies outside the source or destination file.");

                    if (sourceStream.Position != sourceOffset)
                        sourceStream.Position = sourceOffset;
                    if (destination.Position != destinationOffset)
                        destination.Position = destinationOffset;
                    await sourceStream.ReadExactlyAsync(sourceBuffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    await destination.ReadExactlyAsync(destinationBuffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    if (!sourceBuffer.AsSpan(0, count).SequenceEqual(destinationBuffer.AsSpan(0, count)))
                        throw new InvalidDataException(
                            $"Disk data verification failed in the range beginning at guest byte {source.GuestOffset + within}.");

                    checkedBytes += count;
                    offset += count;
                    length -= count;
                    if (reportProgress is not null &&
                        (checkedBytes == expectedBytes || Stopwatch.GetElapsedTime(lastProgress) >= TimeSpan.FromSeconds(2)))
                    {
                        await reportProgress(checkedBytes, expectedBytes, ct).ConfigureAwait(false);
                        lastProgress = Stopwatch.GetTimestamp();
                    }
                }
            }
        }
        finally
        {
            sourceStream?.Dispose();
        }
    }

    private static long VerificationBytes(long bytes, int hundredths) =>
        bytes / FullCoverage * hundredths +
        (bytes % FullCoverage * hundredths + FullCoverage - 1) / FullCoverage;
}
