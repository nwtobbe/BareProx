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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Parses a descriptor as metadata. Resolving referenced files and parent
/// descriptors is delegated to the caller, which must enforce datastore
/// ownership and prohibit path traversal before opening anything.
/// </summary>
public static class VmdkDescriptorMetadataReader
{
    private static readonly Regex Extent = new(
        @"^\s*(?<access>RW|RDONLY|NOACCESS)\s+(?<sectors>[0-9]+)\s+(?<type>[A-Za-z0-9_]+)(?:\s+""(?<file>[^""]+)""(?:\s+(?<offset>[0-9]+))?)?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Cid = new(
        "^\\s*(?<key>CID|parentCID|parentFileNameHint|createType)\\s*=\\s*\\\"?(?<value>[^\\\"#\\r\\n]+)\\\"?\\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    public sealed record ExtentRecord(long Sectors, string Type, string File, long FlatOffsetSectors);
    public sealed record Descriptor(
        string Cid, string? ParentCid, string? ParentFileNameHint,
        string CreateType, IReadOnlyList<ExtentRecord> Extents, long VirtualBytes);

    // QEMU may rewrite a 32-bit VMDK CID using unpadded hex after guest
    // boot (CID=a3 instead of 000000a3). Strict by default: only the
    // already-booted reference VMDK completion verifier opts in for its
    // source and destination descriptor reads. ParentCID remains strict.
    public static Descriptor Parse(string text, bool allowUnpaddedQemuCid = false,
        bool requireExplicitFlatOffset = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        string? cid = null, parentCid = null, parentHint = null, createType = null;
        var descriptorProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var extents = new List<ExtentRecord>();
        long total = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var extent = Extent.Match(line);
            if (extent.Success)
            {
                var access = extent.Groups["access"].Value;
                if (!access.Equals("RW", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException("Non-read-write descriptor extent is not supported.");
                if (!long.TryParse(extent.Groups["sectors"].Value, NumberStyles.None,
                        CultureInfo.InvariantCulture, out var sectors) ||
                    (extent.Groups["offset"].Success &&
                     !long.TryParse(extent.Groups["offset"].Value, NumberStyles.None,
                         CultureInfo.InvariantCulture, out _)))
                    throw new InvalidDataException("VMDK extent has out-of-range numeric metadata.");
                long offset = 0;
                if (extent.Groups["offset"].Success)
                    offset = long.Parse(extent.Groups["offset"].Value, CultureInfo.InvariantCulture);
                if (sectors <= 0 || offset < 0)
                    throw new InvalidDataException("Invalid VMDK extent size/offset.");
                var type = extent.Groups["type"].Value.ToUpperInvariant();
                if (type is not ("FLAT" or "VMFS" or "ZERO"))
                    throw new NotSupportedException(
                        $"VMDK extent type {type} requires a sparse/snapshot conversion " +
                        "path that BareProx no longer supports. Consolidate VMware snapshots first.");
                var name = extent.Groups["file"].Value;
                if (type != "ZERO" && string.IsNullOrWhiteSpace(name))
                    throw new InvalidDataException("VMDK extent filename is missing.");
                if (requireExplicitFlatOffset && type == "FLAT" && !extent.Groups["offset"].Success)
                    throw new InvalidDataException("Destination VMDK flat extent is missing its explicit offset.");
                if (type == "ZERO" && (!string.IsNullOrEmpty(name) || offset != 0))
                    throw new InvalidDataException(
                        "ZERO VMDK extent cannot reference a backing file or physical offset.");
                extents.Add(new ExtentRecord(sectors, type, name, offset));
                total = checked(total + checked(sectors * 512L));
                continue;
            }
            // Never silently skip a malformed extent: a partially parsed
            // extent set would create an incomplete guest-visible disk.
            if (Regex.IsMatch(line, @"^(?:RW|RDONLY|NOACCESS)\s",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidDataException("Malformed VMDK extent declaration.");

            var property = Cid.Match(line);
            if (!property.Success)
            {
                // An unparseable identity assignment must not silently
                // disappear. In particular, a malformed parentCID could be
                // reinterpreted as a parentless base disk, losing snapshot
                // inheritance and guest data.
                if (Regex.IsMatch(line,
                    @"^(?:CID|parentCID|parentFileNameHint|createType)\s*=",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    throw new InvalidDataException(
                        "Malformed VMDK descriptor identity property.");
                continue;
            }
            var key = property.Groups["key"].Value.ToLowerInvariant();
            if (!descriptorProperties.Add(key))
                throw new InvalidDataException("Repeated VMDK identity metadata: " + key);
            var value = property.Groups["value"].Value.Trim().Trim('"').Trim();
            switch (key)
            {
                case "cid": cid = value; break;
                case "parentcid": parentCid = value; break;
                case "parentfilenamehint": parentHint = value; break;
                case "createtype": createType = value; break;
            }
        }
        if (string.IsNullOrWhiteSpace(cid) || string.IsNullOrWhiteSpace(createType) ||
            extents.Count == 0 || total <= 0)
            throw new InvalidDataException("VMDK descriptor missing required CID, createType or extents.");
        // VMware CIDs are eight-digit hexadecimal identifiers, not arbitrary
        // strings. A missing/garbled parent CID cannot safely mean "base".
        static bool ValidCid(string value) =>
            value.Length == 8 && value.All(Uri.IsHexDigit);
        bool validDestinationCid = allowUnpaddedQemuCid &&
            cid.Length is >= 1 and <= 8 && cid.All(Uri.IsHexDigit);
        if ((!ValidCid(cid) && !validDestinationCid) ||
            (parentCid is not null && !ValidCid(parentCid)))
            throw new InvalidDataException(
                allowUnpaddedQemuCid
                    ? "Post-boot VMDK CID must be 1–8 hexadecimal digits; parentCID must contain exactly eight."
                    : "VMDK CID/parentCID must contain eight hexadecimal digits.");
        // Normalize a QEMU-rewritten hexadecimal CID to the canonical
        // eight-digit form without changing its numeric identity.
        // Never repair, synthesize or relax parentCID/snapshot-chain links.
        if (validDestinationCid)
            cid = cid.PadLeft(8, '0');
        // Only conventional file-backed flat base VMDKs are eligible.
        // Keep this restriction at parse-time to avoid building metadata
        // for obsolete sparse/delta conversion paths.
        var supportedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "vmfs", "vmfsThin", "vmfsPreallocated",
            "vmfsEagerZeroedThick", "monolithicFlat", "twoGbMaxExtentFlat"
        };
        if (!supportedTypes.Contains(createType))
            throw new NotSupportedException(
                "Snapshot-free QCOW2 migration requires a flat VMDK createType: " +
                createType);
        // VMware descriptors represent a parentless base using parentCID
        // ffffffff; a descriptor with no parentCID is ambiguous and unsafe
        // when a snapshot set is expected. Require the explicit base marker.
        if (parentCid is null)
            throw new InvalidDataException(
                "VMDK descriptor has no explicit parentCID; refusing to infer a base disk.");
        bool hasParent = !parentCid.Equals(
            "ffffffff", StringComparison.OrdinalIgnoreCase);
        if (hasParent && string.IsNullOrWhiteSpace(parentHint))
            throw new InvalidDataException("VMDK delta has a parent CID but no parent filename.");
        if (!hasParent && !string.IsNullOrWhiteSpace(parentHint))
            throw new InvalidDataException("VMDK descriptor contains a parent filename without a valid parent CID.");
        return new Descriptor(cid, hasParent ? parentCid : null,
            parentHint, createType, extents, total);
    }

    public static VmdkLayerMetadata ReadLayer(
        string layerId, Descriptor descriptor, Func<string, Stream> openExtent)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(openExtent);
        if (string.IsNullOrWhiteSpace(layerId))
            throw new ArgumentException("Layer identifier required.", nameof(layerId));
        if (descriptor.ParentCid is not null ||
            descriptor.Extents.Any(e => e.Type is not ("FLAT" or "VMFS" or "ZERO")))
            throw new NotSupportedException(
                "Migration requires a flat, snapshot-free VMDK descriptor.");
        var allocated = new List<VmdkMappedGrain>();
        long guestOffset = 0;
        foreach (var extent in descriptor.Extents)
        {
            var bytes = checked(extent.Sectors * 512L);
            if (extent.Type == "ZERO")
            {
                allocated.Add(new VmdkMappedGrain(guestOffset, bytes, VmdkGrainKind.ExplicitZero));
            }
            else if (extent.Type is "FLAT" or "VMFS")
            {
                var physicalOffset = checked(extent.FlatOffsetSectors * 512L);
                using var file = openExtent(extent.File);
                if (!file.CanSeek || physicalOffset > file.Length || bytes > file.Length - physicalOffset)
                    throw new InvalidDataException($"Flat extent {extent.File} extends beyond the file.");
                allocated.Add(new VmdkMappedGrain(guestOffset, bytes, VmdkGrainKind.Data,
                    extent.File, physicalOffset));
            }
            else
            {
                // Native migration has no VMware snapshot-chain or sparse
                // container merge path. Do not read guest bytes from an
                // unsupported physical extent.
                throw new NotSupportedException(
                    "Only flat file-backed VMDK extents are supported for QCOW2 migration.");
            }
            guestOffset = checked(guestOffset + bytes);
        }
        if (guestOffset != descriptor.VirtualBytes)
            throw new InvalidDataException(
                "Flat VMDK extents do not cover the descriptor virtual disk size.");
        return new VmdkLayerMetadata(layerId, descriptor.VirtualBytes, allocated);
    }

}
