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

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Acceptance is explicit. The default requires caller-supplied independent
/// guest-data equivalence verification. The operational alternative relies
/// on ONTAP's successful same-volume file-clone semantics, exact extent
/// coverage, immutable cutover recovery evidence and bounded readback; it is
/// NOT a cryptographic comparison of every guest byte.
/// </summary>
public enum NativeQcow2IntegrityAcceptanceMode
{
    RequireExternalGuestDataProof = 0,
    RequireFullyNativeCloneOperationalProof = 1,
    RequireBoundedHybridOperationalProof = 2 // Reserved for historical conversion receipts; never dispatch
}

public static class NativeQcow2OperationalAcceptance
{

    /// <summary>
    /// Historical mode 2 is retained for API/receipt compatibility but cannot
    /// be activated. Disk-data SFTP fallback is permanently prohibited.
    /// </summary>
    public static void RequireBoundedHybrid(
        NativeQcow2OperationalProof.Receipt receipt,
        NativeOntapCutoverSnapshotService.SnapshotReceipt? sourceSnapshot,
        Guid expectedOntapVolume,
        long expectedVirtualSize,
        long maximumFallbackBytes)
    {
        throw new NotSupportedException(
            "Hybrid ONTAP/SFTP conversion is retired. All disk data must be cloned by ONTAP.");
    }

    public static void RequireFullyNative(
        NativeQcow2OperationalProof.Receipt receipt,
        NativeOntapCutoverSnapshotService.SnapshotReceipt? sourceSnapshot,
        Guid expectedOntapVolume,
        long expectedVirtualSize)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (sourceSnapshot is null ||
            sourceSnapshot.SnapshotUuid == Guid.Empty ||
            sourceSnapshot.VolumeUuid != expectedOntapVolume ||
            expectedOntapVolume == Guid.Empty ||
            string.IsNullOrWhiteSpace(sourceSnapshot.Name))
            throw new InvalidOperationException(
                "Operational proof requires the verified final ONTAP source recovery snapshot.");

        if (receipt.GuestVirtualBytes != expectedVirtualSize ||
            expectedVirtualSize <= 0 ||
            receipt.SourceDataBytes < 0 ||
            receipt.GuestZeroBytes < 0 ||
            receipt.SourceDataBytes > long.MaxValue - receipt.GuestZeroBytes ||
            receipt.SourceDataBytes + receipt.GuestZeroBytes != expectedVirtualSize)
            throw new InvalidDataException("Operational proof does not cover the guest disk.");

        if (receipt.SnapshotProvenZeroBytes < 0 ||
            receipt.SnapshotProvenZeroBytes > receipt.GuestZeroBytes ||
            (receipt.SnapshotProvenZeroBytes == 0
                ? receipt.SnapshotZeroProofSha256 is not null || receipt.SnapshotZeroProofSnapshotUuid is not null
                : receipt.SnapshotZeroProofSnapshotUuid != sourceSnapshot.SnapshotUuid ||
                  receipt.SnapshotZeroProofSha256 is not { Length: 64 } digest ||
                  !System.Linq.Enumerable.All(digest, Uri.IsHexDigit)))
            throw new InvalidDataException("Snapshot-proven QCOW2 zero coverage lacks exact snapshot evidence.");

        if (receipt.ExplicitFallbackBytes != 0 ||
            receipt.OntapClonedBytes != receipt.SourceDataBytes ||
            receipt.CompletedCloneRanges < 0)
            throw new NotSupportedException(
                "Storage-native operational acceptance requires 100% ONTAP cloning, no SFTP fallback.");
        if (receipt.SourceDataBytes > 0 && receipt.CompletedCloneRanges == 0)
            throw new InvalidDataException("No confirmed ONTAP clone operations for guest data.");

        // The remaining requirements (canonical source paths, exact mapped
        // source/destination coverage, unchanged VMware chain, structural and
        // sampled readback validation) are enforced before this check by
        // the pipeline, coordinator and their mandatory source state gates.
    }
}
