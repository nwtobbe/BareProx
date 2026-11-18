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
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Isolated ONTAP-first conversion entry point. Does not change the existing
/// automatic migration executor or enable an unverified conversion by default.
/// Caller must assert power-off/source identity and validate ONTAP volume
/// ownership. Data-integrity verification is mandatory before publication.
/// </summary>
public sealed class NativeQcow2MigrationPipeline
{
    public sealed record Input(
        string VerifiedSourceDatastoreRoot,
        string ActiveVmdkDescriptor,
        Guid VerifiedCommonOntapVolumeUuid,
        string DestinationVolumeRelativePath,
        string DestinationSftpPartialPath,
        string DestinationSftpPublishedPath,
        int ConfirmedOntapCloneBlockBytes,
        TimeSpan CloneJobTimeout,
        NativeQcow2IntegrityAcceptanceMode AcceptanceMode =
            NativeQcow2IntegrityAcceptanceMode.RequireExternalGuestDataProof,
        NativeOntapCutoverSnapshotService.SnapshotReceipt? RecoverySnapshot = null,
        long MaximumHybridFallbackBytes = 0,
        NativeSharedSnapshotSource? SharedSource = null,
        int? DiskVerificationHundredths = null);

    /// <summary>
    /// Converts from a prevalidated, powered-off VMDK snapshot chain.
    /// Caller retains ownership of SFTP/HTTP clients throughout this call.
    /// The callback must establish data equivalence to the pinned source
    /// snapshot chain, not merely validate QCOW2 structural metadata.
    /// </summary>
    /// <summary>
    /// ONTAP-only disk-data conversion. The historical fallback-budget API
    /// remains callable for compatibility, but any nonzero budget is rejected.
    /// </summary>
    public async Task<OntapQcow2CloneCoordinator.Result> ConvertWithFallbackBudgetAsync(
        Input input,
        SftpClient connectedProxmoxSftp,
        HttpClient authenticatedOntapRestClient,
        string verifiedOntapClusterIdentity,
        string trustedProxmoxMountInfo,
        long maximumFallbackBytes,
        Func<CancellationToken, Task> verifySourceVmOffAndChainPinned,
        Func<Stream, CancellationToken, Task> proveGuestDataEquivalent,
        CancellationToken ct,
        Action<string> verifyCanonicalPhysicalSource,
        SshClient? connectedPublishSsh = null,
        Func<long, long, int, CancellationToken, Task>? onCloneProgress = null,
        Func<string, long, long, CancellationToken, Task>? onFallbackProgress = null,
        Func<long, long, CancellationToken, Task>? onReadbackProgress = null)
    {
        if (maximumFallbackBytes != 0)
            throw new NotSupportedException("QCOW2 disk-data SFTP fallback is disabled; ONTAP cloning must cover every data range.");
        return await ConvertWithDiscoveredMountsAsync(input,
            connectedProxmoxSftp, authenticatedOntapRestClient,
            verifiedOntapClusterIdentity, trustedProxmoxMountInfo,
            verifySourceVmOffAndChainPinned, null, proveGuestDataEquivalent,
            ct, verifyCanonicalPhysicalSource, connectedPublishSsh,
            onCloneProgress, onReadbackProgress).ConfigureAwait(false);
    }

    /// <summary>
    /// Discovers the ONTAP identity of source/destination NFS mounts on the
    /// actual Proxmox node before enabling storage-side cloning. Mountinfo
    /// must be obtained through a trusted shell on that same node.
    /// </summary>
    public async Task<OntapQcow2CloneCoordinator.Result> ConvertWithDiscoveredMountsAsync(
        Input input,
        SftpClient connectedProxmoxSftp,
        HttpClient authenticatedOntapRestClient,
        string verifiedOntapClusterIdentity,
        string trustedProxmoxMountInfo,
        Func<CancellationToken, Task> verifySourceVmOffAndChainPinned,
        Func<IReadOnlyList<Qcow2CloneRangePlanner.PlacedExtent>, CancellationToken, Task>? explicitlyApprovedFallback,
        Func<Stream, CancellationToken, Task> proveGuestDataEquivalent,
        CancellationToken ct,
        Action<string> verifyCanonicalPhysicalSource,
        SshClient? connectedPublishSsh = null,
        Func<long, long, int, CancellationToken, Task>? onCloneProgress = null,
        Func<long, long, CancellationToken, Task>? onReadbackProgress = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        var verifiedPaths = await OntapNfsMountDiscovery.DiscoverAsync(
            authenticatedOntapRestClient, verifiedOntapClusterIdentity,
            input.VerifiedCommonOntapVolumeUuid, trustedProxmoxMountInfo,
            input.ActiveVmdkDescriptor, input.DestinationSftpPartialPath, ct)
            .ConfigureAwait(false);
        return await ConvertAsync(input, connectedProxmoxSftp, authenticatedOntapRestClient,
            verifiedPaths, verifySourceVmOffAndChainPinned, explicitlyApprovedFallback,
            proveGuestDataEquivalent, ct, verifyCanonicalPhysicalSource,
            connectedPublishSsh, onCloneProgress, onReadbackProgress).ConfigureAwait(false);
    }

    public async Task<OntapQcow2CloneCoordinator.Result> ConvertAsync(
        Input input,
        SftpClient connectedProxmoxSftp,
        HttpClient authenticatedOntapRestClient,
        VerifiedOntapVolumePathMap verifiedPaths,
        Func<CancellationToken, Task> verifySourceVmOffAndChainPinned,
        Func<IReadOnlyList<Qcow2CloneRangePlanner.PlacedExtent>, CancellationToken, Task>? explicitlyApprovedFallback,
        Func<Stream, CancellationToken, Task> proveGuestDataEquivalent,
        CancellationToken ct,
        Action<string> verifyCanonicalPhysicalSource,
        SshClient? connectedPublishSsh = null,
        Func<long, long, int, CancellationToken, Task>? onCloneProgress = null,
        Func<long, long, CancellationToken, Task>? onReadbackProgress = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(connectedProxmoxSftp);
        ArgumentNullException.ThrowIfNull(authenticatedOntapRestClient);
        ArgumentNullException.ThrowIfNull(verifiedPaths);
        ArgumentNullException.ThrowIfNull(verifySourceVmOffAndChainPinned);
        ArgumentNullException.ThrowIfNull(proveGuestDataEquivalent);
        ArgumentNullException.ThrowIfNull(verifyCanonicalPhysicalSource);
        if (input.DiskVerificationHundredths is < 0 or > NativeDiskReadbackVerifier.FullCoverage)
            throw new ArgumentOutOfRangeException(nameof(input.DiskVerificationHundredths));
        if (input.DiskVerificationHundredths.HasValue &&
            input.AcceptanceMode != NativeQcow2IntegrityAcceptanceMode.RequireFullyNativeCloneOperationalProof)
            throw new InvalidOperationException("Custom readback requires snapshot-backed ONTAP clone verification.");
        if (!Enum.IsDefined(input.AcceptanceMode))
            throw new NotSupportedException("Unrecognized native QCOW2 integrity acceptance mode.");
        if (input.MaximumHybridFallbackBytes != 0 || explicitlyApprovedFallback is not null ||
            input.AcceptanceMode == NativeQcow2IntegrityAcceptanceMode.RequireBoundedHybridOperationalProof)
            throw new NotSupportedException("QCOW2 SFTP disk-data fallback and hybrid conversion are disabled. Only complete ONTAP cloning is supported.");
        if (input.AcceptanceMode ==
            NativeQcow2IntegrityAcceptanceMode.RequireFullyNativeCloneOperationalProof &&
            (input.RecoverySnapshot is null ||
             input.RecoverySnapshot.VolumeUuid != input.VerifiedCommonOntapVolumeUuid ||
             explicitlyApprovedFallback is not null))
            throw new NotSupportedException(
                "Storage-native operational proof requires a verified matching ONTAP recovery snapshot and no fallback.");

        if (input.ConfirmedOntapCloneBlockBytes <= 0 ||
            input.VerifiedCommonOntapVolumeUuid == Guid.Empty ||
            input.VerifiedCommonOntapVolumeUuid != verifiedPaths.VolumeUuid)
            throw new InvalidOperationException("ONTAP clone eligibility has not been proven.");
        await verifySourceVmOffAndChainPinned(ct).ConfigureAwait(false);

        var chain = VmdkSftpMetadataChainLoader.Load(connectedProxmoxSftp,
            input.VerifiedSourceDatastoreRoot, input.ActiveVmdkDescriptor,
            maximumLayers: 1);
        // Defense in depth: even direct callers bypassing queue admission
        // must never convert or silently ignore VMware parent/delta disks.
        if (chain.BaseToActive.Count != 1 || chain.DescriptorPaths.Count != 1)
            throw new NotSupportedException(
                "Standalone QCOW2 conversion now requires a snapshot-free VMDK " +
                "source. Consolidate VMware snapshots externally and retry.");
        _ = NativeQcow2Preflight.Validate(chain.BaseToActive);
        var pinnedSourceFingerprint = NativeSourceMetadataFingerprint.Compute(chain);
        // Resolve all physical source files on the real Proxmox node, not
        // merely by string concatenation under the NFS mount root.
        foreach (var descriptor in chain.DescriptorPaths.Distinct(StringComparer.Ordinal))
            verifyCanonicalPhysicalSource(descriptor);
        foreach (var physical in chain.BaseToActive
                     .SelectMany(layer => layer.AllocatedGrains)
                     .Where(grain => grain.Kind == VmdkGrainKind.Data)
                     .Select(grain => grain.SourceFilePath)
                     .Where(path => !string.IsNullOrWhiteSpace(path))
                     .Distinct(StringComparer.Ordinal))
            verifyCanonicalPhysicalSource(physical!);

        if (!string.Equals(verifiedPaths.MapDestinationFile(input.DestinationSftpPartialPath),
                input.DestinationVolumeRelativePath, StringComparison.Ordinal))
            throw new InvalidOperationException("SFTP partial file and ONTAP destination path disagree.");
        // Clone-only acceptance must read the immutable final powered-off
        // ONTAP recovery snapshot, not the live NFS file whose contents can
        // independently change even if the original VMware guest is stopped.
        // ONTAP storage/file/clone supports "./.snapshot/<name>/<file>" as
        // a source path. Explicit percentage readback uses that same
        // snapshot. Default diagnostic samples retain the live source path.
        Func<string, string> sourcePathForClone = verifiedPaths.MapSourceFile;
        if (input.AcceptanceMode == NativeQcow2IntegrityAcceptanceMode.RequireFullyNativeCloneOperationalProof)
        {
            var receipt = input.RecoverySnapshot ??
                throw new InvalidDataException(
                    "Clone-only conversion has no retained immutable ONTAP source snapshot.");
            bool shared = input.SharedSource is not null;
            if (receipt.VolumeUuid != verifiedPaths.VolumeUuid ||
                receipt.SnapshotUuid == Guid.Empty ||
                receipt.Name.Length > 128 ||
                receipt.Name.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')) ||
                (shared
                    ? !receipt.Name.StartsWith("bareprox-wave-", StringComparison.Ordinal) ||
                      !input.SharedSource!.Matches(input.SharedSource.QueueId, receipt)
                    : !receipt.Name.StartsWith("bareprox-cutover-", StringComparison.Ordinal)))
                throw new InvalidDataException(
                    "Native cutover snapshot source name, volume or immutable shared-wave authority is invalid.");
            if (shared)
                await input.SharedSource!.RequireAuthorizedAsync(ct).ConfigureAwait(false);
            await new NativeOntapCutoverSnapshotService().RequireStillPresentAsync(
                authenticatedOntapRestClient, receipt, ct).ConfigureAwait(false);
            string snapshotPrefix = "./.snapshot/" + receipt.Name + "/";
            sourcePathForClone = absolutePath =>
                snapshotPrefix + verifiedPaths.MapSourceFile(absolutePath);
        }

        var staging = new Qcow2SftpStagingFile(connectedProxmoxSftp,
            input.DestinationSftpPartialPath, input.DestinationSftpPublishedPath,
            connectedPublishSsh);
        var cloneClient = new OntapSubfileCloneClient(authenticatedOntapRestClient,
            input.ConfirmedOntapCloneBlockBytes);
        var coordinator = new OntapQcow2CloneCoordinator(cloneClient,
            input.ConfirmedOntapCloneBlockBytes);

        async Task VerifyPinnedChain(CancellationToken token)
        {
            if (input.SharedSource is not null)
                await input.SharedSource.RequireAuthorizedAsync(token).ConfigureAwait(false);
            await verifySourceVmOffAndChainPinned(token).ConfigureAwait(false);
            var current = VmdkSftpMetadataChainLoader.Load(connectedProxmoxSftp,
                input.VerifiedSourceDatastoreRoot, input.ActiveVmdkDescriptor,
                maximumLayers: 1);
            VmdkChainStabilityGuard.AssertEquivalent(chain, current);
            NativeSourceMetadataFingerprint.RequireMatching(pinnedSourceFingerprint, current);
        }

        var completed = await coordinator.ConvertAsync(chain.BaseToActive, staging.CreateNew,
            input.VerifiedCommonOntapVolumeUuid, input.DestinationVolumeRelativePath,
            sourcePathForClone, VerifyPinnedChain,
            explicitlyApprovedFallback,
            async (layout, operationalProof, token) =>
            {
                using var file = staging.OpenForValidation();
                Qcow2StructureValidator.Validate(file, layout);
                var resolvedForReadback = VmdkFlatExtentResolver.Resolve(chain.BaseToActive);
                if (input.DiskVerificationHundredths == NativeDiskReadbackVerifier.FullCoverage)
                {
                    await Qcow2ZeroRegionVerifier.VerifyAllocatedAsync(file,
                        resolvedForReadback, layout, token).ConfigureAwait(false);
                }
                else
                {
                    await Qcow2ZeroRegionVerifier.SampleAsync(file,
                        resolvedForReadback, layout, 64, token).ConfigureAwait(false);
                }

                if (input.DiskVerificationHundredths != 0)
                {
                    var physicalForReadback = Qcow2PhysicalPlacementService.BuildPlacements(
                        resolvedForReadback, layout, verifiedPaths.MapSourceFile);
                    if (input.DiskVerificationHundredths is int hundredths)
                    {
                        await NativeDiskReadbackVerifier.VerifyAsync(connectedProxmoxSftp,
                            file, physicalForReadback, hundredths, source =>
                            {
                                var path = verifiedPaths.MapSourceSnapshotFile(source, input.RecoverySnapshot!.Name);
                                verifyCanonicalPhysicalSource(path);
                                return path;
                            }, onReadbackProgress, token).ConfigureAwait(false);
                    }
                    else
                    {
                        await Qcow2DataSampleVerifier.VerifyAsync(connectedProxmoxSftp,
                            file, physicalForReadback, 64, token).ConfigureAwait(false);
                    }
                }
                file.Position = 0;
                if (input.AcceptanceMode == NativeQcow2IntegrityAcceptanceMode.RequireFullyNativeCloneOperationalProof)
                {
                    // Operational clone and snapshot evidence are required
                    // for every configured level of data readback.
                    NativeQcow2OperationalAcceptance.RequireFullyNative(
                        operationalProof, input.RecoverySnapshot,
                        input.VerifiedCommonOntapVolumeUuid, layout.VirtualSize);
                    var snapshotVerifier = new NativeOntapCutoverSnapshotService();
                    await snapshotVerifier.RequireStillPresentAsync(
                        authenticatedOntapRestClient, input.RecoverySnapshot!, token)
                        .ConfigureAwait(false);
                    await VerifyPinnedChain(token).ConfigureAwait(false);
                }
                else
                {
                    // Default policy retains independent caller-supplied
                    // guest-data equivalence verification.
                    await proveGuestDataEquivalent(file, token).ConfigureAwait(false);
                }
            },
            token =>
            {
                token.ThrowIfCancellationRequested();
                staging.Publish();
                return Task.CompletedTask;
            },
            verifySourceVmOffAndChainPinned,
            input.CloneJobTimeout, ct, onCloneProgress).ConfigureAwait(false);
        if (input.SharedSource is not null)
            await input.SharedSource.RequireAuthorizedAsync(ct).ConfigureAwait(false);
        return completed with { SourceMetadataSha256 = pinnedSourceFingerprint };
    }
}
