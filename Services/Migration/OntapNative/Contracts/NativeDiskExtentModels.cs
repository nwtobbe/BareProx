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


// ===== Qcow2ExtentModel.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Contracts
{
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


/// <summary>
/// A VMDK parser must supply these physical-file-backed mappings from grain metadata.
/// Offsets and lengths are bytes; no field is an ONTAP block index.
/// A chain is ordered from base disk (first) to active child (last).
/// </summary>
public sealed record VmdkMappedGrain(
    long GuestOffset,
    long Length,
    VmdkGrainKind Kind,
    string? SourceFilePath = null,
    long SourceFileOffset = 0);

public enum VmdkGrainKind
{
    Data = 1,
    ExplicitZero = 2
}

/// <summary>
/// Physical mappings for one snapshot layer. Unlisted guest ranges inherit a parent
/// when one exists, otherwise read as zero. ExplicitZero shadows parent data.
/// Parent-child/CID validation is the caller's responsibility until a descriptor
/// parser and chain validator are implemented.
/// </summary>
public sealed record VmdkLayerMetadata(
    string Id,
    long VirtualSizeBytes,
    IReadOnlyList<VmdkMappedGrain> AllocatedGrains);

public enum ResolvedExtentKind
{
    Data = 1,
    Zero = 2
}

public sealed record ResolvedGuestExtent(
    long GuestOffset,
    long Length,
    ResolvedExtentKind Kind,
    string? SourceFilePath,
    long SourceFileOffset,
    string? OwningLayerId);
}

// ===== RawDiskLayout.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Contracts
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;


/// <summary>Headerless RAW: destination file offset equals the guest byte offset.</summary>
public static class RawDiskLayout
{
    public sealed record Plan(long VirtualBytes,
        IReadOnlyList<ResolvedGuestExtent> Extents,
        IReadOnlyList<Qcow2CloneRangePlanner.PlacedExtent> Placements,
        Qcow2CloneRangePlanner.ClonePlan ClonePlan);

    public static Plan Build(IReadOnlyList<VmdkLayerMetadata> layers,
        Func<string, string> verifiedSourcePath, int cloneBlockBytes)
    {
        ArgumentNullException.ThrowIfNull(verifiedSourcePath);
        var extents = VmdkFlatExtentResolver.Resolve(layers).ToArray();
        long size = layers[0].VirtualSizeBytes, cursor = 0;
        var placements = new List<Qcow2CloneRangePlanner.PlacedExtent>();
        foreach (var extent in extents)
        {
            if (extent.GuestOffset != cursor || extent.Length <= 0 ||
                extent.Length > size - cursor)
                throw new InvalidDataException("RAW guest coverage contains gaps, overlap or out-of-bounds bytes.");
            cursor = checked(cursor + extent.Length);
            if (extent.Kind == ResolvedExtentKind.Data)
                placements.Add(new Qcow2CloneRangePlanner.PlacedExtent(
                    extent, verifiedSourcePath(extent.SourceFilePath!), extent.GuestOffset));
            else if (extent.Kind != ResolvedExtentKind.Zero)
                throw new InvalidDataException("Unknown RAW guest extent.");
        }
        if (size <= 0 || cursor != size)
            throw new InvalidDataException("RAW plan does not cover the full virtual disk.");
        // This planner's names predate RAW, but its alignment/parity and
        // provenance logic is physical-file based and shared unchanged.
        var clonePlan = Qcow2CloneRangePlanner.Build(placements, cloneBlockBytes);
        Qcow2CloneCoverageLedger.Validate(placements, clonePlan);
        return new Plan(size, Array.AsReadOnly(extents), placements.AsReadOnly(), clonePlan);
    }

    public static void RequireLength(Stream image, Plan plan)
    {
        if (!image.CanRead || !image.CanSeek || image.Length != plan.VirtualBytes)
            throw new InvalidDataException("RAW file length differs from its virtual disk size.");
    }

    public static void VerifyZeroRegions(Stream image, Plan plan, CancellationToken ct)
    {
        RequireLength(image, plan);
        var buffer = new byte[1024 * 1024];
        foreach (var extent in plan.Extents.Where(x => x.Kind == ResolvedExtentKind.Zero))
        {
            image.Position = extent.GuestOffset;
            long remaining = extent.Length;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, remaining);
                image.ReadExactly(buffer.AsSpan(0, count));
                for (int i = 0; i < count; i++)
                    if (buffer[i] != 0) throw new InvalidDataException("RAW zero region contains nonzero data.");
                remaining -= count;
            }
        }
    }
}
}
