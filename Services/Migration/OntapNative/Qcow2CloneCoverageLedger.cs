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
/// Checks that ONTAP clone runs plus explicitly approved fallback runs exactly
/// cover each physical destination byte requested by the QCOW2 placement plan.
/// This is a coverage proof, NOT a cryptographic data-integrity proof.
/// </summary>
public static class Qcow2CloneCoverageLedger
{
    public static void Validate(
        IReadOnlyList<Qcow2CloneRangePlanner.PlacedExtent> requested,
        Qcow2CloneRangePlanner.ClonePlan plan)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(plan);
        var target = new List<(long Start, long End)>();
        foreach (var p in requested)
        {
            if (p.Source.Kind != ResolvedExtentKind.Data) continue;
            Add(target, p.DestinationQcow2FileOffset, p.Source.Length);
        }
        var actual = new List<(long Start, long End)>();
        long cloned = 0, fallback = 0;
        foreach (var run in plan.Clonable)
        {
            if (string.IsNullOrWhiteSpace(run.SourcePath) || run.SourceFileOffset < 0)
                throw new InvalidDataException("Clone plan references an invalid source file extent.");
            Add(actual, run.DestinationFileOffset, run.Length);
            cloned = checked(cloned + run.Length);
        }
        foreach (var p in plan.RequiresExplicitFallback)
        {
            if (p.Source.Kind != ResolvedExtentKind.Data)
                throw new InvalidDataException("Fallback plan references a non-data guest extent.");
            Add(actual, p.DestinationQcow2FileOffset, p.Source.Length);
            fallback = checked(fallback + p.Source.Length);
        }
        if (cloned != plan.ClonableBytes || fallback != plan.FallbackBytes)
            throw new InvalidDataException("Clone/fallback byte totals differ from the plan.");

        target.Sort(CompareRange);
        actual.Sort(CompareRange);
        if (target.Count == 0 && actual.Count == 0) return;
        RequireNonOverlapping(target);
        RequireNonOverlapping(actual);
        // Comparing coalesced destination intervals permits segmentation at
        // ONTAP block boundaries without losing a byte or accepting a hole.
        var wanted = Coalesce(target);
        var written = Coalesce(actual);
        if (wanted.Count != written.Count)
            throw new InvalidDataException("Destination clone coverage contains gaps or extra ranges.");
        for (int i = 0; i < wanted.Count; i++)
            if (wanted[i] != written[i])
                throw new InvalidDataException("QCOW2 data destination coverage is incomplete.");

        // Destination-only coverage does not prove provenance. A broken
        // planner could clone the wrong physical VMDK blocks into exactly
        // the right QCOW2 addresses while satisfying all byte totals.
        // Verify the entire ordered map: ONTAP source path, original VMDK
        // source byte offset and every destination interval must agree.
        RequireSourceProvenance(requested, plan);
    }

    private sealed record PhysicalWrite(
        long Start, long End, long SourceStart,
        string OntapSourcePath, string? PhysicalSourceFile, bool Fallback);

    private static void RequireSourceProvenance(
        IReadOnlyList<Qcow2CloneRangePlanner.PlacedExtent> requested,
        Qcow2CloneRangePlanner.ClonePlan plan)
    {
        var actual = new List<PhysicalWrite>(
            checked(plan.Clonable.Count + plan.RequiresExplicitFallback.Count));
        foreach (var clone in plan.Clonable)
        {
            if (string.IsNullOrWhiteSpace(clone.SourcePath) ||
                clone.SourceFileOffset < 0 ||
                clone.Length <= 0 ||
                clone.SourceFileOffset > long.MaxValue - clone.Length)
                throw new InvalidDataException(
                    "QCOW2 clone plan has invalid source provenance.");
            actual.Add(new PhysicalWrite(clone.DestinationFileOffset,
                checked(clone.DestinationFileOffset + clone.Length),
                clone.SourceFileOffset, clone.SourcePath, null, false));
        }
        foreach (var fallback in plan.RequiresExplicitFallback)
        {
            if (fallback.Source.Kind != ResolvedExtentKind.Data ||
                string.IsNullOrWhiteSpace(fallback.Source.SourceFilePath) ||
                string.IsNullOrWhiteSpace(fallback.VerifiedOntapSourcePath) ||
                fallback.Source.SourceFileOffset < 0 ||
                fallback.Source.Length <= 0 ||
                fallback.Source.SourceFileOffset > long.MaxValue - fallback.Source.Length)
                throw new InvalidDataException(
                    "QCOW2 fallback plan has invalid physical source provenance.");
            actual.Add(new PhysicalWrite(fallback.DestinationQcow2FileOffset,
                checked(fallback.DestinationQcow2FileOffset + fallback.Source.Length),
                fallback.Source.SourceFileOffset,
                fallback.VerifiedOntapSourcePath,
                fallback.Source.SourceFilePath, true));
        }
        actual.Sort((a, b) => a.Start.CompareTo(b.Start));
        var expected = requested
            .Where(p => p.Source.Kind == ResolvedExtentKind.Data)
            .OrderBy(p => p.DestinationQcow2FileOffset)
            .ToArray();

        // A correctly coalesced ONTAP clone can cross an expected placement
        // boundary. Compare intersections rather than demanding a clone task
        // end exactly when each owning VMDK layer's placement ends.
        int nextWrite = 0;
        long cursor = actual.Count != 0 ? actual[0].Start : 0;
        foreach (var placement in expected)
        {
            if (string.IsNullOrWhiteSpace(placement.Source.SourceFilePath) ||
                string.IsNullOrWhiteSpace(placement.VerifiedOntapSourcePath) ||
                placement.Source.SourceFileOffset < 0 ||
                placement.Source.Length <= 0 ||
                placement.Source.SourceFileOffset > long.MaxValue - placement.Source.Length)
                throw new InvalidDataException(
                    "QCOW2 requested placement has invalid source identity.");
            long end = checked(placement.DestinationQcow2FileOffset +
                placement.Source.Length);
            if (cursor != placement.DestinationQcow2FileOffset)
                throw new InvalidDataException(
                    "QCOW2 source provenance has a missing or extra destination range.");
            while (cursor < end)
            {
                if (nextWrite >= actual.Count)
                    throw new InvalidDataException(
                        "Clone/fallback plan ended before requested QCOW2 source mapping.");
                var write = actual[nextWrite];
                if (write.Start > cursor || write.End <= cursor)
                    throw new InvalidDataException(
                        "Clone/fallback segment differs from requested QCOW2 destination interval.");
                long expectedSource = checked(placement.Source.SourceFileOffset +
                    (cursor - placement.DestinationQcow2FileOffset));
                long actualSource = checked(write.SourceStart +
                    (cursor - write.Start));
                if (actualSource != expectedSource ||
                    !string.Equals(write.OntapSourcePath,
                        placement.VerifiedOntapSourcePath, StringComparison.Ordinal) ||
                    (write.Fallback &&
                     !string.Equals(write.PhysicalSourceFile,
                         placement.Source.SourceFilePath, StringComparison.Ordinal)))
                    throw new InvalidDataException(
                        "QCOW2 clone/fallback would read incorrect VMDK source bytes.");
                cursor = Math.Min(write.End, end);
                if (cursor == write.End)
                {
                    nextWrite++;
                    // A sparse QCOW2 layout may have a physical offset gap
                    // before the next requested DATA placement.
                    if (cursor == end && nextWrite < actual.Count)
                        cursor = actual[nextWrite].Start;
                }
            }
        }
        if (nextWrite != actual.Count)
            throw new InvalidDataException(
                "QCOW2 clone plan contains additional unrequested source ranges.");
    }

    private static void Add(List<(long Start, long End)> ranges, long start, long bytes)
    {
        if (start < 0 || bytes <= 0 || start > long.MaxValue - bytes)
            throw new InvalidDataException("Invalid destination interval.");
        ranges.Add((start, start + bytes));
    }
    private static int CompareRange((long Start, long End) a, (long Start, long End) b) =>
        a.Start.CompareTo(b.Start);
    private static void RequireNonOverlapping(List<(long Start, long End)> sorted)
    {
        for (int i = 1; i < sorted.Count; i++)
            if (sorted[i].Start < sorted[i - 1].End)
                throw new InvalidDataException("Overlapping QCOW2 physical destination intervals.");
    }
    private static List<(long Start, long End)> Coalesce(List<(long Start, long End)> sorted)
    {
        var result = new List<(long Start, long End)>();
        foreach (var interval in sorted)
        {
            if (result.Count > 0 && result[^1].End == interval.Start)
            {
                var prior = result[^1];
                result[^1] = (prior.Start, interval.End);
            }
            else result.Add(interval);
        }
        return result;
    }
}
