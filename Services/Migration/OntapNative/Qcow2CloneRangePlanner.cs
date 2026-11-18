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
using System.Linq;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Converts verified *physical* VMDK extent offsets and predetermined QCOW2
/// data placements into storage clone operations. Does not attempt to infer
/// QCOW2 physical placements; those must be allocated by the QCOW2 writer.
/// </summary>
public static class Qcow2CloneRangePlanner
{
    public sealed record PlacedExtent(
        ResolvedGuestExtent Source,
        string VerifiedOntapSourcePath,
        long DestinationQcow2FileOffset);

    public sealed record CloneTask(
        string SourcePath,
        long SourceFileOffset,
        long DestinationFileOffset,
        long Length);

    public sealed record ClonePlan(
        IReadOnlyList<CloneTask> Clonable,
        IReadOnlyList<PlacedExtent> RequiresExplicitFallback,
        long ClonableBytes,
        long FallbackBytes);

    /// <summary>
    /// Predict how many VMDK data bytes require verified fallback before a
    /// QCOW2 file is allocated. The writer places every data cluster on a
    /// 64-KiB boundary; the destination 4-KiB alignment and compressed
    /// block parity therefore match the guest byte offset modulo 8 KiB.
    /// This predicts the same 4-KiB residue + parity checks as Build(),
    /// including a partial leading/trailing 4-KiB block.
    /// It is an eligibility estimate, not a substitute for the final
    /// complete placement plan and coverage ledger.
    /// </summary>
    public static long EstimateFallbackBytesForFlatQcow2(
        IReadOnlyList<ResolvedGuestExtent> sourceExtents,
        int confirmedOntapBlockBytes)
    {
        ArgumentNullException.ThrowIfNull(sourceExtents);
        if (confirmedOntapBlockBytes != OntapSubfileCloneClient.FileCloneBlockBytes ||
            Qcow2StandaloneMetadataWriter.ClusterBytes % (2 * confirmedOntapBlockBytes) != 0)
            throw new NotSupportedException(
                "Flat-QCOW2 parity estimate requires 4-KiB ONTAP blocks and 64-KiB QCOW2 clusters.");
        long fallback = 0;
        long compressionUnit = checked(2L * confirmedOntapBlockBytes);
        foreach (var extent in sourceExtents)
        {
            if (extent.Kind != ResolvedExtentKind.Data)
                continue;
            if (extent.Length <= 0 || extent.GuestOffset < 0 ||
                extent.SourceFileOffset < 0 ||
                string.IsNullOrWhiteSpace(extent.SourceFilePath) ||
                extent.GuestOffset > long.MaxValue - extent.Length ||
                extent.SourceFileOffset > long.MaxValue - extent.Length)
                throw new InvalidDataException(
                    "Invalid VMDK physical extent for QCOW2 fallback estimate.");

            long required;
            if (extent.GuestOffset % compressionUnit !=
                extent.SourceFileOffset % compressionUnit)
            {
                // Misaligned 4-KiB residues OR mismatched even/odd
                // 4-KiB block parity make the entire extent ineligible.
                required = extent.Length;
            }
            else
            {
                long lead = Math.Min(extent.Length,
                    (confirmedOntapBlockBytes -
                     extent.SourceFileOffset % confirmedOntapBlockBytes) %
                    confirmedOntapBlockBytes);
                long remaining = extent.Length - lead;
                required = checked(lead + remaining % confirmedOntapBlockBytes);
            }
            fallback = checked(fallback + required);
        }
        return fallback;
    }

    public static ClonePlan Build(IReadOnlyList<PlacedExtent> placements, int confirmedOntapBlockBytes)
    {
        ArgumentNullException.ThrowIfNull(placements);
        if (confirmedOntapBlockBytes != OntapSubfileCloneClient.FileCloneBlockBytes)
            throw new NotSupportedException(
                "The selected ONTAP file-clone block size must be 4096 bytes.");
        var clones = new List<CloneTask>();
        var fallback = new List<PlacedExtent>();
        long cloned = 0, fallbackBytes = 0;
        foreach (var p in placements)
        {
            if (p.Source.Kind != ResolvedExtentKind.Data)
                continue;
            if (p.Source.Length <= 0 || p.Source.GuestOffset < 0 ||
                p.Source.SourceFileOffset < 0 ||
                string.IsNullOrWhiteSpace(p.Source.SourceFilePath) ||
                string.IsNullOrWhiteSpace(p.VerifiedOntapSourcePath) ||
                p.DestinationQcow2FileOffset < 0 ||
                p.DestinationQcow2FileOffset > long.MaxValue - p.Source.Length ||
                p.Source.SourceFileOffset > long.MaxValue - p.Source.Length ||
                p.Source.GuestOffset > long.MaxValue - p.Source.Length)
                throw new InvalidDataException(
                    "Invalid, unverified or out-of-range QCOW2 physical placement.");
            void RecordFallback(long startInExtent, long count)
            {
                if (count <= 0) return;
                var slice = p.Source with {
                    GuestOffset = checked(p.Source.GuestOffset + startInExtent),
                    SourceFileOffset = checked(p.Source.SourceFileOffset + startInExtent),
                    Length = count
                };
                fallback.Add(p with {
                    Source = slice,
                    DestinationQcow2FileOffset = checked(p.DestinationQcow2FileOffset + startInExtent)
                });
                fallbackBytes = checked(fallbackBytes + count);
            }

            if (p.Source.SourceFileOffset % confirmedOntapBlockBytes !=
                p.DestinationQcow2FileOffset % confirmedOntapBlockBytes)
            {
                RecordFallback(0, p.Source.Length);
                continue;
            }

            long lead = (confirmedOntapBlockBytes -
                p.Source.SourceFileOffset % confirmedOntapBlockBytes) %
                confirmedOntapBlockBytes;
            lead = Math.Min(lead, p.Source.Length);
            RecordFallback(0, lead);
            long possible = p.Source.Length - lead;
            long interior = possible - possible % confirmedOntapBlockBytes;
            if (interior != 0)
            {
                long sourceAligned = checked(p.Source.SourceFileOffset + lead);
                long destinationAligned = checked(p.DestinationQcow2FileOffset + lead);
                // Adaptive-compressed ONTAP volumes additionally require
                // source and destination 4-KiB start blocks to have matching
                // parity (both even or both odd). The difference between
                // their block indices is invariant across the whole extent.
                // Enforce this conservatively for every source volume so
                // settings changes cannot silently invalidate a clone plan.
                // Mismatched ranges use the separately verified SFTP writer.
                if ((sourceAligned / confirmedOntapBlockBytes) % 2 !=
                    (destinationAligned / confirmedOntapBlockBytes) % 2)
                {
                    RecordFallback(lead, interior);
                }
                else
                {
                    clones.Add(new CloneTask(p.VerifiedOntapSourcePath,
                        sourceAligned, destinationAligned, interior));
                    cloned = checked(cloned + interior);
                }
            }
            RecordFallback(checked(lead + interior), possible - interior);
        }

        // Validate the COMPLETE requested destination map, not only ranges
        // eligible for ONTAP cloning. A parity-incompatible range routed to
        // SFTP must not overlap a cloned range or another fallback write.
        long previousEnd = -1;
        foreach (var run in placements
                     .Where(p => p.Source.Kind == ResolvedExtentKind.Data)
                     .OrderBy(p => p.DestinationQcow2FileOffset))
        {
            if (run.DestinationQcow2FileOffset < previousEnd)
                throw new InvalidOperationException(
                    "QCOW2 clone/fallback destination placements overlap.");
            previousEnd = checked(
                run.DestinationQcow2FileOffset + run.Source.Length);
        }

        // ONTAP forbids overlapping destination intervals; no silent last-wins clone.
        var ordered = clones.OrderBy(c => c.DestinationFileOffset).ToArray();
        for (int i = 1; i < ordered.Length; i++)
            if (ordered[i].DestinationFileOffset < ordered[i - 1].DestinationFileOffset + ordered[i - 1].Length)
                throw new InvalidOperationException("QCOW2 clone placements overlap.");
        var compact = new List<CloneTask>();
        foreach (var run in ordered)
        {
            if (compact.Count > 0)
            {
                var prior = compact[^1];
                if (string.Equals(prior.SourcePath, run.SourcePath, StringComparison.Ordinal)
                    && checked(prior.SourceFileOffset + prior.Length) == run.SourceFileOffset
                    && checked(prior.DestinationFileOffset + prior.Length) == run.DestinationFileOffset)
                {
                    compact[^1] = prior with { Length = checked(prior.Length + run.Length) };
                    continue;
                }
            }
            compact.Add(run);
        }
        // Bound ONTAP clone tuples by their verified source type. The
        // immutable BareProx cutover snapshot permits conservatively larger
        // ranges than active-file cloning; other sources retain 128-MiB
        // limits. Split source/destination offsets together, never altering
        // cloned guest-byte coverage or source provenance.
        var bounded = new List<CloneTask>();
        foreach (var run in compact)
        {
            for (long cursor = 0; cursor < run.Length;)
            {
                long take = Math.Min(
                    run.Length - cursor,
                    OntapSubfileCloneClient.MaximumBytesForSource(run.SourcePath));
                bounded.Add(new CloneTask(
                    run.SourcePath,
                    checked(run.SourceFileOffset + cursor),
                    checked(run.DestinationFileOffset + cursor), take));
                cursor = checked(cursor + take);
            }
        }
        // Coalesce physically adjacent fallback slices before SFTP. This
        // removes needless seek/read/write cycles for large runs composed of
        // many small snapshot grains, without changing any source identity or
        // relaxing the complete fallback readback requirement.
        var compactFallback = new List<PlacedExtent>(fallback.Count);
        foreach (var run in fallback)
        {
            if (compactFallback.Count != 0)
            {
                var prior = compactFallback[^1];
                if (string.Equals(prior.Source.SourceFilePath,
                        run.Source.SourceFilePath, StringComparison.Ordinal) &&
                    string.Equals(prior.Source.OwningLayerId,
                        run.Source.OwningLayerId, StringComparison.Ordinal) &&
                    string.Equals(prior.VerifiedOntapSourcePath,
                        run.VerifiedOntapSourcePath, StringComparison.Ordinal) &&
                    checked(prior.Source.SourceFileOffset + prior.Source.Length) ==
                        run.Source.SourceFileOffset &&
                    checked(prior.Source.GuestOffset + prior.Source.Length) ==
                        run.Source.GuestOffset &&
                    checked(prior.DestinationQcow2FileOffset + prior.Source.Length) ==
                        run.DestinationQcow2FileOffset)
                {
                    compactFallback[^1] = prior with
                    {
                        Source = prior.Source with
                        {
                            Length = checked(prior.Source.Length + run.Source.Length)
                        }
                    };
                    continue;
                }
            }
            compactFallback.Add(run);
        }
        return new ClonePlan(bounded, compactFallback, cloned, fallbackBytes);
    }
}
