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
/// Resolves exactly one snapshot-free flat VMDK layer into gap-free guest
/// data/zero extents. Never merges VMware snapshot parent/delta layers.
/// </summary>
public static class VmdkFlatExtentResolver
{
    public static IReadOnlyList<ResolvedGuestExtent> Resolve(
        IReadOnlyList<VmdkLayerMetadata> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        if (layers.Count != 1)
            throw new NotSupportedException(
                "QCOW2 migration requires exactly one snapshot-free VMDK layer.");
        return ResolveSingleLayer(layers[0]);
    }

    private static IReadOnlyList<ResolvedGuestExtent> ResolveSingleLayer(
        VmdkLayerMetadata layer)
    {
        if (layer is null || string.IsNullOrWhiteSpace(layer.Id) ||
            layer.VirtualSizeBytes <= 0 || layer.AllocatedGrains is null)
            throw new InvalidOperationException(
                "Snapshot-free VMDK source has invalid layer metadata.");

        var sorted = layer.AllocatedGrains
            .OrderBy(x => x.GuestOffset).ToArray();
        var resolved = new List<ResolvedGuestExtent>();
        long cursor = 0;
        foreach (var grain in sorted)
        {
            if (grain is null || grain.GuestOffset < cursor ||
                grain.GuestOffset < 0 || grain.Length <= 0 ||
                grain.GuestOffset > layer.VirtualSizeBytes ||
                grain.Length > layer.VirtualSizeBytes - grain.GuestOffset)
                throw new InvalidOperationException(
                    "Snapshot-free VMDK has overlapping or out-of-bounds grains.");
            if (grain.GuestOffset > cursor)
                AppendCoalesced(resolved,
                    new ResolvedGuestExtent(cursor,
                        checked(grain.GuestOffset - cursor),
                        ResolvedExtentKind.Zero, null, 0, null));
            if (grain.Kind == VmdkGrainKind.Data)
            {
                if (string.IsNullOrWhiteSpace(grain.SourceFilePath) ||
                    grain.SourceFileOffset < 0 ||
                    grain.SourceFileOffset > long.MaxValue - grain.Length)
                    throw new InvalidOperationException(
                        "Snapshot-free VMDK has an invalid physical data extent.");
                AppendCoalesced(resolved,
                    new ResolvedGuestExtent(grain.GuestOffset, grain.Length,
                        ResolvedExtentKind.Data, grain.SourceFilePath,
                        grain.SourceFileOffset, layer.Id));
            }
            else if (grain.Kind == VmdkGrainKind.ExplicitZero)
            {
                AppendCoalesced(resolved,
                    new ResolvedGuestExtent(grain.GuestOffset, grain.Length,
                        ResolvedExtentKind.Zero, null, 0, layer.Id));
            }
            else
            {
                throw new NotSupportedException(
                    "Snapshot-free VMDK contains an unknown grain type.");
            }
            cursor = checked(grain.GuestOffset + grain.Length);
        }
        if (cursor < layer.VirtualSizeBytes)
            AppendCoalesced(resolved,
                new ResolvedGuestExtent(cursor, layer.VirtualSizeBytes - cursor,
                    ResolvedExtentKind.Zero, null, 0, null));
        return resolved;
    }

    private static void AppendCoalesced(List<ResolvedGuestExtent> output, ResolvedGuestExtent candidate)
    {
        if (output.Count > 0)
        {
            var previous = output[^1];
            bool contiguous = previous.GuestOffset + previous.Length == candidate.GuestOffset;
            bool sameOwner = string.Equals(previous.OwningLayerId, candidate.OwningLayerId, StringComparison.Ordinal);
            bool sameSource = string.Equals(previous.SourceFilePath, candidate.SourceFilePath, StringComparison.Ordinal);
            bool sourceContiguous = previous.Kind == ResolvedExtentKind.Zero ||
                                    previous.SourceFileOffset + previous.Length == candidate.SourceFileOffset;

            if (contiguous && previous.Kind == candidate.Kind && sameOwner && sameSource && sourceContiguous)
            {
                output[^1] = previous with { Length = checked(previous.Length + candidate.Length) };
                return;
            }
        }
        output.Add(candidate);
    }
}
