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
using System.Text;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Reads exactly one snapshot-free VMware VMDK descriptor and its
/// physical extent metadata using Proxmox SFTP, without scanning guest data.
/// Parent/delta descriptors and non-flat physical layouts fail closed.
/// </summary>
public static class VmdkSftpMetadataChainLoader
{
    private const int MaxDescriptorBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public sealed record LoadedChain(
        IReadOnlyList<VmdkLayerMetadata> BaseToActive,
        IReadOnlyList<string> DescriptorPaths,
        IReadOnlyList<string> DescriptorCids,
        long VirtualBytes);

    public static LoadedChain Load(SftpClient client, string verifiedDatastoreRoot,
        string activeDescriptorPath, int maximumLayers = 1,
        bool allowPostBootQemuCid = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!client.IsConnected)
            throw new InvalidOperationException("Proxmox SFTP connection is not active.");
        if (maximumLayers != 1)
            throw new NotSupportedException(
                "Only one snapshot-free VMware VMDK layer is supported.");

        var root = NormalizeRoot(verifiedDatastoreRoot);
        string path = ValidateInside(root, activeDescriptorPath);
        // Only final verification of an already-booted existing-VMDK
        // import opts in. The original source admission and cutover
        // guards still reject unpadded CIDs and NUL-padded descriptors.
        var descriptor = VmdkDescriptorMetadataReader.Parse(
            ReadDescriptor(client, path, allowPostBootQemuCid),
            allowUnpaddedQemuCid: allowPostBootQemuCid);
        if (descriptor.ParentCid is not null ||
            !string.IsNullOrWhiteSpace(descriptor.ParentFileNameHint))
            throw new NotSupportedException(
                "VMware snapshot/delta VMDK detected. Consolidate or remove " +
                "VMware snapshots before migrating.");
        if (descriptor.Extents.Any(e => e.Type is not ("FLAT" or "VMFS" or "ZERO")))
            throw new NotSupportedException(
                "The fast ONTAP QCOW2 migration requires flat VMDK extents. " +
                "Sparse snapshot containers and non-flat base disks are unsupported.");

        // Resolve physical filenames under the independently verified
        // datastore root; even snapshot-free input cannot escape this root.
        var extents = descriptor.Extents.Select(e =>
            e with
            {
                File = e.Type == "ZERO" ? "" : ResolveChildPath(root, path, e.File)
            }).ToArray();
        var normalized = descriptor with { Extents = extents };
        var layer = VmdkDescriptorMetadataReader.ReadLayer(
            path, normalized, file => client.OpenRead(file));
        return new LoadedChain(
            new[] { layer }, new[] { path }, new[] { descriptor.Cid },
            descriptor.VirtualBytes);
    }

    private static string ReadDescriptor(SftpClient client, string path,
        bool allowPostBootQemuCid)
    {
        using var file = client.OpenRead(path);
        return ReadFlatDescriptorStream(file, allowTrailingZeroPadding: allowPostBootQemuCid);
    }

    // This format boundary is deliberately stream-based so the production
    // SFTP loader and isolated tests apply the same fail-closed checks.
    public static string ReadFlatDescriptorStream(Stream file, bool allowTrailingZeroPadding = false)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!file.CanRead || !file.CanSeek)
            throw new InvalidDataException(
                "VMDK descriptor must be a seekable, readable file.");
        if (file.Length >= 4)
        {
            var marker = new byte[4];
            file.ReadExactly(marker);
            file.Position = 0;
            if (marker[0] == (byte)'K' && marker[1] == (byte)'D' &&
                marker[2] == (byte)'M' && marker[3] == (byte)'V')
                throw new NotSupportedException(
                    "Sparse VMDK containers are not supported by the flat-only QCOW2 " +
                    "migration path. Use a snapshot-free flat VMDK source.");
        }
        if (file.Length <= 0 || file.Length > MaxDescriptorBytes)
            throw new NotSupportedException("VMDK descriptor is empty or exceeds allowed metadata size.");
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        int textLength = bytes.Length;
        if (allowTrailingZeroPadding)
        {
            // The only caller opting in is final reference-VMDK validation,
            // after QEMU may rewrite the CID in a fixed-size descriptor.
            while (textLength > 0 && bytes[textLength - 1] == 0)
                textLength--;
            if (textLength == 0)
                throw new InvalidDataException("Post-boot VMDK descriptor contains no text.");
        }
        if (Array.IndexOf(bytes, (byte)0, 0, textLength) >= 0)
            throw new InvalidDataException("VMDK descriptor has embedded nulls.");
        try { return StrictUtf8.GetString(bytes, 0, textLength); }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("VMDK descriptor contains invalid UTF-8.", ex);
        }
    }

    private static string NormalizeRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !root.StartsWith('/'))
            throw new ArgumentException("Datastore root must be an absolute Proxmox path.");
        var result = Canonicalize(root);
        if (result == "/")
            throw new ArgumentException("Datastore root must not be the filesystem root.");
        return result;
    }

    private static string ValidateInside(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/'))
            throw new ArgumentException("VMDK path must be absolute.");
        var normalized = Canonicalize(path);
        if (!normalized.StartsWith(root + "/", StringComparison.Ordinal))
            throw new InvalidOperationException("VMDK path escapes verified source datastore.");
        return normalized;
    }

    private static string ResolveChildPath(string root, string currentDescriptor, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference) ||
            reference.Contains('\0') || reference.Contains('\\') ||
            reference.StartsWith('/'))
            throw new InvalidDataException("VMDK reference must be a safe relative POSIX path.");
        var folder = currentDescriptor[..currentDescriptor.LastIndexOf('/')];
        return ValidateInside(root, folder + "/" + reference);
    }

    private static string Canonicalize(string path)
    {
        var parts = new List<string>();
        foreach (var segment in path.Split('/'))
        {
            if (segment == "" || segment == ".") continue;
            if (segment == "..")
            {
                if (parts.Count == 0) throw new InvalidDataException("Path escapes filesystem root.");
                parts.RemoveAt(parts.Count - 1);
            }
            else parts.Add(segment);
        }
        return "/" + string.Join("/", parts);
    }
}
