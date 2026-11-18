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

// BareProx — consolidated native source/boot integrity and ONTAP sessions.
// Individual namespace scopes preserve original imports and declarations.


// ===== NativeMigrationMetadata.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Guards
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;
using System.IO;
using System.Text;
using Renci.SshNet;


/// <summary>Bounded migration metadata reads, with distinct NFS-path and node-local configuration rules.</summary>
public static class NativeMigrationMetadata
{
    private const int MaximumTextBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string ReadText(SftpClient sftp, SshClient ssh, string path)
    {
        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, path);
        return ReadBoundedText(sftp, path);
    }

    // QEMU rewrites the CID in place and can leave stale bytes after the
    // first NUL when the descriptor becomes shorter. QEMU reads only the
    // text before that terminator. The post-boot verifier must still parse
    // that entire prefix and verify the exact flat extent and size.
    public static string ReadDestinationVmdkDescriptor(SftpClient sftp, SshClient ssh, string path)
    {
        if (!path.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("-flat.vmdk", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Destination descriptor requires a VMDK metadata path.");
        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, path);
        return ReadBoundedText(sftp, path, nulTerminated: true);
    }

    public static string ReadVmConfiguration(SftpClient sftp, int vmId)
    {
        if (vmId < 100)
            throw new InvalidDataException("Migration configuration requires a valid destination VMID.");
        // pmxcfs deliberately maps qemu-server to this connected node's
        // configuration directory. It is not an NFS disk path, so readlink
        // equality would reject the normal Proxmox alias. Accept only this
        // generated VMID path; never expose an arbitrary-path bypass.
        return ReadBoundedText(sftp, $"/etc/pve/qemu-server/{vmId}.conf");
    }

    private static string ReadBoundedText(SftpClient sftp, string path, bool nulTerminated = false)
    {
        using var stream = sftp.OpenRead(path);
        long length = stream.Length;
        // QEMU bounds its textual descriptor read to 1 MiB minus one byte.
        var maximumLength = nulTerminated ? MaximumTextBytes - 1 : MaximumTextBytes;
        if (length <= 0 || length > maximumLength)
            throw new InvalidDataException("Migration metadata is missing or oversized.");
        var bytes = new byte[checked((int)length)];
        stream.ReadExactly(bytes);
        int terminator = Array.IndexOf(bytes, (byte)0);
        if (terminator < 0)
            return StrictUtf8.GetString(bytes);
        if (!nulTerminated)
            throw new InvalidDataException("Migration metadata contains binary data.");
        if (terminator == 0)
            throw new InvalidDataException("Destination VMDK descriptor contains no text.");
        return StrictUtf8.GetString(bytes, 0, terminator);
    }
}
}

// ===== NativeQcow2CanonicalPathGuard.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Guards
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
using System.IO;
using System.Linq;
using Renci.SshNet;


/// <summary>
/// Confirms that the file or directory resolved on the actual Proxmox node
/// is exactly its asserted absolute path. This catches symlinks that would
/// make an ONTAP volume-relative string refer to a different backing file.
/// No NFS mounts or file contents are changed.
/// </summary>
public static class NativeQcow2CanonicalPathGuard
{
    public static void RequireCanonicalExistingPath(
        SshClient connectedProxmoxSsh, string absolutePath)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        if (!connectedProxmoxSsh.IsConnected)
            throw new InvalidOperationException("Proxmox SSH connection is not active.");
        if (string.IsNullOrWhiteSpace(absolutePath) ||
            !absolutePath.StartsWith('/') ||
            absolutePath.Split('/').Any(segment => segment is "." or "..") ||
            absolutePath.Contains('\0') || absolutePath.Contains('\r') ||
            absolutePath.Contains('\n'))
            throw new InvalidDataException("Invalid absolute Proxmox NFS file path.");

        // Strictly require the path to already exist. A separate verifier
        // should validate the existing parent folder for a new .partial file.
        var quoted = "'" + absolutePath.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        using var command = connectedProxmoxSsh.CreateCommand(
            "/usr/bin/readlink -e -- " + quoted);
        command.CommandTimeout = TimeSpan.FromSeconds(15);
        var output = command.Execute().TrimEnd('\r', '\n');
        if (command.ExitStatus != 0 ||
            !string.Equals(output, absolutePath, StringComparison.Ordinal))
            throw new NotSupportedException(
                "Proxmox path resolves through a symlink, is missing, or differs from the verified NFS path.");
    }

    public static void RequireCanonicalParentForNewFile(
        SshClient connectedProxmoxSsh, string absoluteNewFilePath)
    {
        if (string.IsNullOrWhiteSpace(absoluteNewFilePath) ||
            !absoluteNewFilePath.StartsWith('/') ||
            absoluteNewFilePath.LastIndexOf('/') <= 0)
            throw new ArgumentException("Absolute destination file path required.");
        RequireCanonicalExistingPath(connectedProxmoxSsh,
            absoluteNewFilePath[..absoluteNewFilePath.LastIndexOf('/')]);
    }
}
}

// ===== NativeQcow2SourceFileIdentityGuard.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Guards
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
using System.IO;
using System.Linq;
using Renci.SshNet;


/// <summary>
/// Verifies that every physical VMDK source file in the final snapshot chain
/// actually resolves to its expected canonical NFS path on Proxmox. Checking
/// only the active .vmdk descriptor is insufficient because older parent
/// descriptors can reference different physical flat or delta extent files.
/// </summary>
public static class NativeQcow2SourceFileIdentityGuard
{
    public sealed record VerifiedSource(
        long VirtualBytes,
        string SourceMetadataSha256,
        int DescriptorCount,
        int PhysicalSourceFileCount);

    public static VerifiedSource Verify(
        SftpClient connectedSftp,
        SshClient connectedSsh,
        string verifiedSourceDatastoreRoot,
        string activeDescriptorPath,
        bool requireFullyNativeClone = false,
        long? maximumFallbackBytesPerDisk = null,
        bool allowPostBootQemuCid = false)
    {
        ArgumentNullException.ThrowIfNull(connectedSftp);
        ArgumentNullException.ThrowIfNull(connectedSsh);
        var chain = VmdkSftpMetadataChainLoader.Load(
            connectedSftp, verifiedSourceDatastoreRoot, activeDescriptorPath,
            maximumLayers: 1, allowPostBootQemuCid: allowPostBootQemuCid);
        // Reject unexpected child/parent VMDK chains before creating the
        // final powered-off ONTAP cutover snapshot. Never silently use base
        // contents when a VMware delta holds newer guest data.
        if (chain.BaseToActive.Count != 1 || chain.DescriptorPaths.Count != 1)
            throw new NotSupportedException(
                "Native migration requires a snapshot-free flat VMDK. " +
                "Existing VMware delta/parent disks must be consolidated " +
                "outside BareProx before migration.");
        // Preflight the single flat VMDK before creating the final ONTAP
        // cutover recovery snapshot. Reject incomplete source mapping.
        var resolved = VmdkFlatExtentResolver.Resolve(chain.BaseToActive);
        var coverage = NativeQcow2Preflight.ValidateResolved(
            resolved, chain.VirtualBytes);
        if (maximumFallbackBytesPerDisk is not null and not 0)
            throw new NotSupportedException("Disk-data SFTP fallback is disabled; clone-only eligibility is required.");
        long requiredFallbackBytes = 0;
        if (requireFullyNativeClone || maximumFallbackBytesPerDisk is not null)
        {
            // Share the same 4-KiB residue and adaptive-compression
            // block-parity preflight with the definitive QCOW2 clone planner.
            // Every physical QCOW2 cluster starts on a 64-KiB boundary.
            requiredFallbackBytes =
                Qcow2CloneRangePlanner.EstimateFallbackBytesForFlatQcow2(
                    resolved, OntapSubfileCloneClient.FileCloneBlockBytes);
            if (requireFullyNativeClone && requiredFallbackBytes != 0)
                throw new NotSupportedException(
                    $"Snapshot-free VMDK requires {requiredFallbackBytes:N0} " +
                    "bytes that ONTAP cannot clone due to block alignment/compression parity. " +
                    "Clone-only cutover refused before the final ONTAP snapshot.");
        }
        // Calculate the WHOLE disk uncloneable requirement before comparing
        // with zero; no disk-data fallback transport is permitted.
        if (maximumFallbackBytesPerDisk is long limit &&
            requiredFallbackBytes > limit)
            throw new NotSupportedException(
                $"Snapshot-free VMDK has {requiredFallbackBytes:N0} uncloneable bytes " +
                $"({(double)requiredFallbackBytes / chain.VirtualBytes:P2} of virtual disk). " +
                "Disk-data SFTP fallback is disabled; conversion refused before final ONTAP snapshot.");

        if (coverage.VirtualBytes != chain.VirtualBytes ||
            coverage.SourceLayerCount != chain.DescriptorPaths.Count)
            throw new InvalidDataException(
                "Physical source chain identity disagrees with resolved virtual-disk coverage.");

        var paths = new HashSet<string>(
            chain.DescriptorPaths, StringComparer.Ordinal);
        foreach (var layer in chain.BaseToActive)
        {
            foreach (var grain in layer.AllocatedGrains)
            {
                if (grain.Kind != VmdkGrainKind.Data)
                    continue;
                if (string.IsNullOrWhiteSpace(grain.SourceFilePath))
                    throw new InvalidDataException("Mapped VMDK data grain lacks a physical source path.");
                paths.Add(grain.SourceFilePath);
            }
        }
        foreach (var path in paths)
            NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
                connectedSsh, path);

        return new VerifiedSource(chain.VirtualBytes,
            NativeSourceMetadataFingerprint.Compute(chain),
            chain.DescriptorPaths.Count,
            paths.Count);
    }
}
}

// ===== NativeSourceMetadataFingerprint.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Guards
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
using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO;
using System.Security.Cryptography;
using System.Text;


/// <summary>
/// Shared metadata-only SHA-256 fingerprint of a VMware VMDK source chain.
/// Used by QCOW2 and RAW migration to pin descriptor IDs, CIDs and physical
/// grain mappings; this is not a disk cloning backend or guest-data proof.
/// Preserve the exact v1 byte encoding and domain tag for previously stored
/// conversion receipts and recovery fingerprints.
/// </summary>
public static class NativeSourceMetadataFingerprint
{
    public static string Compute(VmdkSftpMetadataChainLoader.LoadedChain chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (chain.DescriptorPaths.Count != chain.BaseToActive.Count ||
            chain.DescriptorCids.Count != chain.BaseToActive.Count ||
            chain.BaseToActive.Count == 0)
            throw new InvalidDataException("Incomplete source chain fingerprint metadata.");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Keep v1 fingerprints BYTE-FOR-BYTE compatible with old journals.
        // Each UTF-8 value has a four-byte LE length prefix. Repeated grain
        // path/owner values are encoded once, while per-grain decimal offsets
        // are formatted directly to stack memory with no temporary strings.
        var encoded = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void ValueText(string? text)
        {
            var value = text ?? "";
            if (!encoded.TryGetValue(value, out var bytes))
            {
                bytes = Encoding.UTF8.GetBytes(value);
                if (encoded.Count < 4096 && value.Length <= 4096)
                    encoded.Add(value, bytes);
            }
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        void ValueNumber(long number)
        {
            Span<byte> bytes = stackalloc byte[32];
            if (!Utf8Formatter.TryFormat(number, bytes, out int count))
                throw new InvalidDataException("Cannot encode VMDK numeric fingerprint.");
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, count);
            hash.AppendData(length);
            hash.AppendData(bytes[..count]);
        }
        ValueText("BareProx-VMDK-source-v1");
        ValueNumber(chain.VirtualBytes);
        for (int i = 0; i < chain.BaseToActive.Count; i++)
        {
            var layer = chain.BaseToActive[i];
            ValueText(chain.DescriptorPaths[i]);
            ValueText(chain.DescriptorCids[i]);
            ValueText(layer.Id);
            ValueNumber(layer.VirtualSizeBytes);
            ValueNumber(layer.AllocatedGrains.Count);
            foreach (var grain in layer.AllocatedGrains)
            {
                ValueNumber(grain.GuestOffset);
                ValueNumber(grain.Length);
                ValueNumber((int)grain.Kind);
                ValueText(grain.SourceFilePath);
                ValueNumber(grain.SourceFileOffset);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static void RequireMatching(string pinnedSha256,
        VmdkSftpMetadataChainLoader.LoadedChain current)
    {
        if (string.IsNullOrWhiteSpace(pinnedSha256) ||
            pinnedSha256.Length != 64 ||
            !string.Equals(Compute(current), pinnedSha256,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "Source VMDK descriptor/grain-chain fingerprint differs from the pinned cutover.");
    }
}
}

// ===== VmdkChainStabilityGuard.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Guards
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
using System.IO;


/// <summary>
/// Verifies that a pinned, snapshot-free flat VMDK still resolves to the
/// same descriptor CID and physical extents. It never permits a parent/delta
/// chain and does not replace source shutdown or ONTAP identity verification.
/// </summary>
public static class VmdkChainStabilityGuard
{
    public static void AssertEquivalent(
        VmdkSftpMetadataChainLoader.LoadedChain original,
        VmdkSftpMetadataChainLoader.LoadedChain current)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(current);
        if (original.BaseToActive.Count != 1 ||
            current.BaseToActive.Count != 1 ||
            original.DescriptorPaths.Count != 1 ||
            current.DescriptorPaths.Count != 1 ||
            original.DescriptorCids.Count != 1 ||
            current.DescriptorCids.Count != 1)
            throw new NotSupportedException(
                "Only a single snapshot-free flat VMDK descriptor may be verified.");
        if (original.VirtualBytes != current.VirtualBytes ||
            original.BaseToActive.Count != current.BaseToActive.Count ||
            original.DescriptorPaths.Count != current.DescriptorPaths.Count ||
            original.DescriptorCids.Count != current.DescriptorCids.Count)
            throw new InvalidDataException("VMware flat VMDK source metadata changed during conversion.");

        for (int i = 0; i < original.DescriptorPaths.Count; i++)
        {
            if (!string.Equals(original.DescriptorPaths[i], current.DescriptorPaths[i],
                StringComparison.Ordinal))
                throw new InvalidDataException("VMware flat VMDK descriptor identity changed.");
            if (!string.Equals(original.DescriptorCids[i], current.DescriptorCids[i],
                StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("VMware descriptor CID changed during conversion.");
            var before = original.BaseToActive[i];
            var after = current.BaseToActive[i];
            if (!string.Equals(before.Id, after.Id, StringComparison.Ordinal) ||
                before.VirtualSizeBytes != after.VirtualSizeBytes ||
                before.AllocatedGrains.Count != after.AllocatedGrains.Count)
                throw new InvalidDataException("VMware flat VMDK extent inventory changed.");

            for (int j = 0; j < before.AllocatedGrains.Count; j++)
            {
                if (before.AllocatedGrains[j] != after.AllocatedGrains[j])
                    throw new InvalidDataException(
                        "VMware grain allocation or physical extent mapping changed.");
            }
        }
    }
}
}
