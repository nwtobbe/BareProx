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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Per-disk RAW backend. The shared migration owner must supply power-off,
/// source identity and exclusive destination evidence. This API neither
/// dispatches a VM nor deletes its initial/final recovery snapshots.
/// </summary>
public sealed class NativeRawMigrationPipeline
{
    public sealed record Input(int Vmid, int DiskIndex, string Storage, Guid AttemptId,
        string VerifiedSourceDatastoreRoot, string ActiveVmdkDescriptor,
        NativeOntapCutoverSnapshotService.SnapshotReceipt RecoverySnapshot,
        int ConfirmedOntapCloneBlockBytes, TimeSpan CloneJobTimeout,
        long MaximumFallbackBytes = 0,
        bool RequireCloneOnlyOperationalProof = false,
        NativeSharedSnapshotSource? SharedSource = null,
        int? DiskVerificationHundredths = null);

    public sealed record Result(string PublishedPath, long VirtualBytes,
        long ClonedBytes, long VerifiedFallbackBytes, int CloneJobs,
        string SourceMetadataSha256, NativeRawOperationalProof.Receipt? OperationalProof = null);

    /// <summary>
    /// Caller keeps transports alive. proveAllGuestBytesEquivalent MUST
    /// establish full equivalence against the exact pinned recovery snapshot,
    /// not merely inspect an image header or sample a few bytes.
    /// An explicit clone-only mode additionally requires complete ONTAP range
    /// evidence and validated zero regions against a retained snapshot.
    /// </summary>
    public async Task<Result> ConvertAsync(
        Input input, SftpClient sftp, SshClient ssh, HttpClient ontap,
        VerifiedOntapVolumePathMap paths,
        Func<CancellationToken, Task> assertSourceOffAndPinned,
        Func<CancellationToken, Task> assertExclusiveDestination,
        Func<Stream, VmdkSftpMetadataChainLoader.LoadedChain,
            NativeOntapCutoverSnapshotService.SnapshotReceipt, CancellationToken, Task> proveAllGuestBytesEquivalent,
        CancellationToken ct,
        Func<string, long, long, CancellationToken, Task>? onProgress = null,
        Func<long, long, CancellationToken, Task>? onReadbackProgress = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(sftp);
        ArgumentNullException.ThrowIfNull(ssh);
        ArgumentNullException.ThrowIfNull(ontap);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(assertSourceOffAndPinned);
        ArgumentNullException.ThrowIfNull(assertExclusiveDestination);
        ArgumentNullException.ThrowIfNull(proveAllGuestBytesEquivalent);
        if (input.DiskVerificationHundredths is < 0 or > NativeDiskReadbackVerifier.FullCoverage)
            throw new ArgumentOutOfRangeException(nameof(input.DiskVerificationHundredths));
        if (!sftp.IsConnected || !ssh.IsConnected || input.CloneJobTimeout <= TimeSpan.Zero ||
            input.ConfirmedOntapCloneBlockBytes != OntapSubfileCloneClient.FileCloneBlockBytes ||
            input.MaximumFallbackBytes != 0)
            throw new ArgumentException("RAW transport, alignment or timeout invalid; disk-data SFTP fallback is disabled.");
        var destination = NativeRawAttemptPaths.Create(input.Vmid, input.DiskIndex,
            input.Storage, input.AttemptId);
        var recovery = input.RecoverySnapshot ??
            throw new InvalidDataException("RAW conversion requires a pinned ONTAP cutover snapshot.");
        if (recovery.VolumeUuid != paths.VolumeUuid || recovery.SnapshotUuid == Guid.Empty ||
            (input.SharedSource is null
                ? recovery.Name != $"bareprox-cutover-{input.Vmid}-{input.AttemptId:N}"
                : !recovery.Name.StartsWith("bareprox-wave-", StringComparison.Ordinal) ||
                  !input.SharedSource.Matches(input.SharedSource.QueueId, recovery)))
            throw new InvalidDataException(
                "RAW source snapshot does not belong to the original attempt or journaled wave.");
        if (input.SharedSource is not null)
            await input.SharedSource.RequireAuthorizedAsync(ct);
        ct.ThrowIfCancellationRequested();
        await assertExclusiveDestination(ct).ConfigureAwait(false);
        await assertSourceOffAndPinned(ct).ConfigureAwait(false);
        var snapshotGuard = new NativeOntapCutoverSnapshotService();
        await snapshotGuard.RequireStillPresentAsync(ontap, recovery, ct).ConfigureAwait(false);
        NativeQcow2DestinationStoragePreflight.RequireReady(ssh, input.Storage, ct);
        NativeQcow2CanonicalPathGuard.RequireCanonicalParentForNewFile(ssh, destination.Partial);
        NativeQcow2CanonicalPathGuard.RequireCanonicalParentForNewFile(ssh, destination.Published);
        var targetPath = paths.MapDestinationFile(destination.Partial);
        var chain = VmdkSftpMetadataChainLoader.Load(sftp, input.VerifiedSourceDatastoreRoot,
            input.ActiveVmdkDescriptor, maximumLayers: 1);
        var fingerprint = NativeSourceMetadataFingerprint.Compute(chain);
        foreach (var source in chain.DescriptorPaths.Concat(chain.BaseToActive
            .SelectMany(x => x.AllocatedGrains).Where(x => x.Kind == VmdkGrainKind.Data)
            .Select(x => x.SourceFilePath!)).Distinct(StringComparer.Ordinal))
        {
            NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, source);
            var mapped = paths.MapSourceFile(source);
            if (mapped == targetPath || mapped == paths.MapDestinationFile(destination.Published))
                throw new InvalidDataException("RAW destination aliases a VMware source file.");
        }
        var plan = RawDiskLayout.Build(chain.BaseToActive,
            file => "./.snapshot/" + recovery.Name + "/" + paths.MapSourceFile(file),
            input.ConfirmedOntapCloneBlockBytes);
        long dataBytes = checked(plan.ClonePlan.ClonableBytes + plan.ClonePlan.FallbackBytes);
        if (plan.ClonePlan.FallbackBytes != 0 ||
            (dataBytes > 0 && plan.ClonePlan.ClonableBytes == 0))
            throw new NotSupportedException("RAW has data ranges ONTAP cannot clone; SFTP disk-data fallback is disabled.");

        async Task RequirePinned(CancellationToken token)
        {
            if (input.SharedSource is not null)
                await input.SharedSource.RequireAuthorizedAsync(token).ConfigureAwait(false);
            await assertSourceOffAndPinned(token).ConfigureAwait(false);
            var current = VmdkSftpMetadataChainLoader.Load(sftp,
                input.VerifiedSourceDatastoreRoot, input.ActiveVmdkDescriptor, maximumLayers: 1);
            VmdkChainStabilityGuard.AssertEquivalent(chain, current);
            NativeSourceMetadataFingerprint.RequireMatching(fingerprint, current);
            await snapshotGuard.RequireStillPresentAsync(ontap, recovery, token).ConfigureAwait(false);
        }

        // Complete ONTAP-only clone coverage is validated BEFORE creating
        // an exclusive, distinct destination inode.
        await RequirePinned(ct).ConfigureAwait(false);
        var staging = new NativeDiskSftpStagingFile(sftp, destination.Partial, destination.Published, ssh);
        using (var file = staging.CreateNew())
        {
            if (file.Length != 0) throw new InvalidDataException("RAW staging file is not empty.");
            file.SetLength(plan.VirtualBytes);
            file.Flush();
        }
        var ledger = new OntapCloneOperationLedger(plan.ClonePlan.Clonable);
        var clone = new OntapSubfileCloneClient(ontap, input.ConfirmedOntapCloneBlockBytes);
        long cloned = 0;
        int jobs = 0;
        foreach (var group in plan.ClonePlan.Clonable.GroupBy(x => x.SourcePath, StringComparer.Ordinal))
        {
            var batch = new System.Collections.Generic.List<OntapSubfileCloneClient.CloneRange>(32);
            long sourceEnd = -1;
            async Task Flush()
            {
                if (batch.Count == 0) return;
                ct.ThrowIfCancellationRequested();
                await RequirePinned(ct).ConfigureAwait(false);
                var submitted = batch.ToArray();
                await clone.CloneAndWaitAsync(paths.VolumeUuid, group.Key, targetPath,
                    submitted, input.CloneJobTimeout, ct).ConfigureAwait(false);
                ledger.ConfirmCompleted(group.Key, submitted);
                cloned = checked(cloned + submitted.Sum(x => x.ByteCount));
                jobs++;
                if (onProgress is not null && (jobs == 1 || jobs % 16 == 0 ||
                    cloned == plan.ClonePlan.ClonableBytes))
                    await onProgress("Cloning RAW", cloned, plan.ClonePlan.ClonableBytes, ct).ConfigureAwait(false);
                batch.Clear();
                sourceEnd = -1;
            }
            foreach (var range in group.OrderBy(x => x.SourceFileOffset))
            {
                ct.ThrowIfCancellationRequested();
                if (batch.Count == 32 || range.SourceFileOffset < sourceEnd)
                    await Flush().ConfigureAwait(false);
                batch.Add(new OntapSubfileCloneClient.CloneRange(
                    range.SourceFileOffset, range.DestinationFileOffset, range.Length));
                sourceEnd = checked(range.SourceFileOffset + range.Length);
            }
            await Flush().ConfigureAwait(false);
        }
        ledger.RequireComplete();
        await RequirePinned(ct).ConfigureAwait(false);
        NativeRawOperationalProof.Receipt? proof = null;
        using (var image = staging.OpenForValidation())
        {
            RawDiskLayout.VerifyZeroRegions(image, plan, ct);
            image.Position = 0;
            if (input.RequireCloneOnlyOperationalProof)
            {
                proof = NativeRawOperationalProof.RequireComplete(plan, ledger, recovery);
                if (input.DiskVerificationHundredths is null)
                {
                    await Qcow2DataSampleVerifier.VerifyAsync(sftp, image,
                        plan.Placements, 64, ct).ConfigureAwait(false);
                }
                else if (input.DiskVerificationHundredths is int hundredths && hundredths > 0)
                {
                    await NativeDiskReadbackVerifier.VerifyAsync(sftp, image, plan.Placements, hundredths,
                        source =>
                        {
                            var path = paths.MapSourceSnapshotFile(source, recovery.Name);
                            NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, path);
                            return path;
                        }, onReadbackProgress, ct).ConfigureAwait(false);
                }
            }
            else
                await proveAllGuestBytesEquivalent(image, chain, recovery, ct).ConfigureAwait(false);
            RawDiskLayout.RequireLength(image, plan);
        }
        await RequirePinned(ct).ConfigureAwait(false);
        await assertExclusiveDestination(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        staging.Publish();
        using (var published = sftp.OpenRead(destination.Published))
            RawDiskLayout.RequireLength(published, plan);
        return new Result(destination.Published, plan.VirtualBytes, cloned,
            plan.ClonePlan.FallbackBytes, jobs, fingerprint, proof);
    }

    public Task<Result> ConvertCloneOnlyAsync(Input input, SftpClient sftp,
        SshClient ssh, HttpClient ontap, VerifiedOntapVolumePathMap paths,
        Func<CancellationToken, Task> assertSourceOffAndPinned,
        Func<CancellationToken, Task> assertExclusiveDestination,
        CancellationToken ct,
        Func<string, long, long, CancellationToken, Task>? onProgress = null,
        Func<long, long, CancellationToken, Task>? onReadbackProgress = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.MaximumFallbackBytes != 0)
            throw new InvalidOperationException("RAW does not permit disk-data SFTP fallback.");
        return ConvertAsync(input with { RequireCloneOnlyOperationalProof = true },
            sftp, ssh, ontap, paths, assertSourceOffAndPinned, assertExclusiveDestination,
            (_, _, _, _) => throw new InvalidOperationException("External RAW data proof was selected unexpectedly."),
            ct, onProgress, onReadbackProgress);
    }

    public async Task<Result> ConvertWithDiscoveredMountsAsync(
        Input input, SftpClient sftp, SshClient ssh, HttpClient ontap,
        string verifiedOntapClusterIdentity,
        Func<CancellationToken, Task> assertSourceOffAndPinned,
        Func<CancellationToken, Task> assertExclusiveDestination,
        Func<Stream, VmdkSftpMetadataChainLoader.LoadedChain,
            NativeOntapCutoverSnapshotService.SnapshotReceipt, CancellationToken, Task> proveAllGuestBytesEquivalent,
        CancellationToken ct,
        Func<string, long, long, CancellationToken, Task>? onProgress = null,
        Func<long, long, CancellationToken, Task>? onReadbackProgress = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.RecoverySnapshot);
        var destination = NativeRawAttemptPaths.Create(input.Vmid, input.DiskIndex,
            input.Storage, input.AttemptId);
        var mounts = ProxmoxMountInfoFetcher.ReadFromConnectedProxmox(ssh);
        var paths = await OntapNfsMountDiscovery.DiscoverAsync(ontap,
            verifiedOntapClusterIdentity, input.RecoverySnapshot.VolumeUuid,
            mounts, input.ActiveVmdkDescriptor, destination.Partial, ct).ConfigureAwait(false);
        return await ConvertAsync(input, sftp, ssh, ontap, paths, assertSourceOffAndPinned,
            assertExclusiveDestination, proveAllGuestBytesEquivalent, ct, onProgress, onReadbackProgress).ConfigureAwait(false);
    }
}
