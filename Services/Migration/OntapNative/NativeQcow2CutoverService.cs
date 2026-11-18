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
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Post-shutdown native conversion under the existing exclusive queue owner.
/// Retains the final recovery snapshot through first boot and enrolls deferred
/// cleanup after every disk and the destination VM configuration are journaled.
/// </summary>
public sealed class NativeQcow2CutoverService
{
    private const int MaximumVmxTextBytes = 1024 * 1024;
    private readonly NativeQcow2AutomatedImportCoordinator _import;
    private readonly NativeOntapCutoverSnapshotService _snapshots;
    private readonly NativeQcow2QueueReportService _reports;
    private readonly MigrationStoreDbContext _store;

    public NativeQcow2CutoverService(
        NativeQcow2AutomatedImportCoordinator import,
        NativeOntapCutoverSnapshotService snapshots,
        NativeQcow2QueueReportService reports,
        MigrationStoreDbContext store)
    {
        _import = import ?? throw new ArgumentNullException(nameof(import));
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
        _reports = reports ?? throw new ArgumentNullException(nameof(reports));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public sealed record Options(
        string VerifiedProxmoxNode,
        string AbsoluteVmxPathOnProxmox,
        string SourceDatastoreRoot,
        string OntapClusterIdentity,
        Guid ExpectedOntapVolumeUuid,
        int CloneBlockBytes,
        TimeSpan PerCloneJobTimeout,
        long MaximumFallbackBytesPerDisk,
        Guid AttemptId,
        bool UseNativeCloneOperationalProof = false,
        bool VerifyWindowsFirstBoot = false,
        bool VerifyLinuxBoot = false,
        Guid? ManualLeaseToken = null,
        int MaximumParallelDiskConversions = 1,
        NativeSharedSnapshotProvider? SharedSnapshotProvider = null,
        Func<CancellationToken, Task>? OnDisksReady = null,
        bool LegacyWindowsSataBoot = false,
        Func<CancellationToken, Task>? RequireDestinationOwner = null);

    public async Task<IReadOnlyList<NativeQcow2AutomatedImportCoordinator.DiskResult>> ExecuteAsync(
        MigrationQueueItem queuedVm,
        Options options,
        SftpClient proxmoxSftp,
        SshClient proxmoxSsh,
        HttpClient authenticatedOntap,
        Func<CancellationToken, Task> assertSourcePoweredOff,
        Func<int, Stream, CancellationToken, Task> proveGuestDiskEquivalent,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(queuedVm);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(proxmoxSftp);
        ArgumentNullException.ThrowIfNull(proxmoxSsh);
        ArgumentNullException.ThrowIfNull(authenticatedOntap);
        ArgumentNullException.ThrowIfNull(assertSourcePoweredOff);
        ArgumentNullException.ThrowIfNull(proveGuestDiskEquivalent);
        var waveProvider = options.SharedSnapshotProvider ??
            throw new InvalidOperationException("QCOW2 requires the common ONTAP wave snapshot; per-VM cutover snapshots are retired.");
        if (options.VerifyWindowsFirstBoot && options.VerifyLinuxBoot)
            throw new NotSupportedException(
                "A native VM may not request both Windows and Linux first-boot verification.");
        if (queuedVm.VmId is not > 0 || options.AttemptId == Guid.Empty)
            throw new InvalidOperationException("VMID and unique migration attempt are required.");
        if (options.MaximumFallbackBytesPerDisk != 0)
            throw new NotSupportedException("QCOW2 disk data must be cloned entirely by ONTAP; SFTP fallback is disabled.");

        var db = _store.Db;
        var clusterId = queuedVm.ClusterIdAtQueue ??
            (await MigrationQueuedTargetResolver.ReadAsync(db, queuedVm, ct).ConfigureAwait(false)).ClusterId;
        var verificationHundredths = await MigrationDiskVerificationSettings
            .ReadAsync(db, clusterId, ct).ConfigureAwait(false);

        string ReadVmx(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var stream = proxmoxSftp.OpenRead(options.AbsoluteVmxPathOnProxmox);
            if (stream.Length <= 0 || stream.Length > MaximumVmxTextBytes)
                throw new InvalidDataException("VMX metadata exceeds maximum safe size.");
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if (bytes.Contains((byte)0))
                throw new InvalidDataException("VMX file unexpectedly contains binary data.");
            return Encoding.UTF8.GetString(bytes);
        }

        async Task<string> ReadCurrentVmxAsync(CancellationToken token)
        {
            await assertSourcePoweredOff(token).ConfigureAwait(false);
            return ReadVmx(token);
        }

        await assertSourcePoweredOff(ct).ConfigureAwait(false);
        var cutoverVmxText = await ReadCurrentVmxAsync(ct).ConfigureAwait(false);
        var vmxHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cutoverVmxText)));
        System.Diagnostics.Trace.TraceInformation(
            "Native VMX cutover queue {0}: path={1}, bytes={2}, sha256={3}, scsi0:0.fileName={4}, scsi0:0.present={5}",
            queuedVm.Id, options.AbsoluteVmxPathOnProxmox,
            Encoding.UTF8.GetByteCount(cutoverVmxText), vmxHash,
            cutoverVmxText.Contains("scsi0:0.fileName", StringComparison.OrdinalIgnoreCase),
            cutoverVmxText.Contains("scsi0:0.present", StringComparison.OrdinalIgnoreCase));
        var active = VmxActiveDiskReader.Read(
            cutoverVmxText, options.AbsoluteVmxPathOnProxmox);
        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
            proxmoxSsh, options.AbsoluteVmxPathOnProxmox);
        var cutoverSourceFingerprints = new Dictionary<string, string>(
            StringComparer.Ordinal);
        foreach (var disk in active)
        {
            // Pin the exact snapshot-free VMDK physical source BEFORE creating
            // the final powered-off ONTAP snapshot. A changed active backing
            // or source map must not silently change the bytes being cloned.
            var verified = NativeQcow2SourceFileIdentityGuard.Verify(
                proxmoxSftp, proxmoxSsh,
                options.SourceDatastoreRoot, disk.ActiveDescriptorPath,
                requireFullyNativeClone: true,
                options.MaximumFallbackBytesPerDisk);
            if (!cutoverSourceFingerprints.TryAdd(
                    disk.ActiveDescriptorPath, verified.SourceMetadataSha256))
                throw new InvalidDataException(
                    "Repeated active VMDK descriptor in source cutover set.");
        }

        // Metadata rereads are deliberately limited to CUTOVER boundaries,
        // not every ONTAP clone batch. Requiring a full grain-table scan on
        // every storage-clone request would destroy the native fast path.
        void RequireSourceChainsMatchSnapshot()
        {
            foreach (var disk in active)
            {
                var current = NativeQcow2SourceFileIdentityGuard.Verify(
                    proxmoxSftp, proxmoxSsh,
                    options.SourceDatastoreRoot, disk.ActiveDescriptorPath);
                if (!string.Equals(current.SourceMetadataSha256,
                        cutoverSourceFingerprints[disk.ActiveDescriptorPath],
                        StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        "Snapshot-free VMware VMDK physical source mapping changed after cutover was pinned. Native destination cannot be accepted.");
            }
        }
        using var settingsJson = JsonDocument.Parse(queuedVm.DisksJson);
        if (settingsJson.RootElement.ValueKind != JsonValueKind.Array ||
            settingsJson.RootElement.GetArrayLength() != active.Count)
            throw new InvalidDataException("Queued disk count does not match final VMX.");

        // Resolve each requested Proxmox storage independently. Different
        // NFS mounts may expose directories within the SAME ONTAP volume,
        // but a matching storage name or export path alone is not proof.
        var diskStorages = new List<string>(active.Count);
        for (int index = 0; index < active.Count; index++)
        {
            var queuedDisk = settingsJson.RootElement[index];
            if (queuedDisk.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Queued disk must be an object.");
            string? storageId = null;
            foreach (var property in queuedDisk.EnumerateObject())
            {
                if (!property.Name.Equals("Storage", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (storageId is not null || property.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Repeated or invalid destination storage property.");
                storageId = property.Value.GetString();
            }
            if (string.IsNullOrWhiteSpace(storageId))
                throw new InvalidDataException("Queue disk has no destination storage.");
            // Validates storage ID, disk index, attempt ID and canonical path.
            _ = NativeQcow2AttemptPaths.Create(
                queuedVm.VmId.Value, index, storageId, options.AttemptId);
            diskStorages.Add(storageId);
        }

        var firstPaths = NativeQcow2AttemptPaths.Create(
            queuedVm.VmId.Value, 0, diskStorages[0], options.AttemptId);
        var mountinfo = ProxmoxMountInfoFetcher.ReadFromConnectedProxmox(proxmoxSsh);
        var paths = await OntapNfsMountDiscovery.DiscoverAsync(authenticatedOntap,
            options.OntapClusterIdentity, options.ExpectedOntapVolumeUuid,
            mountinfo, options.AbsoluteVmxPathOnProxmox, firstPaths.Partial, ct)
            .ConfigureAwait(false);
        var byStorage = new Dictionary<string, VerifiedOntapVolumePathMap>(
            StringComparer.Ordinal)
        {
            [diskStorages[0]] = paths
        };
        for (int index = 1; index < diskStorages.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var storageId = diskStorages[index];
            if (byStorage.ContainsKey(storageId))
                continue;
            var diskPaths = NativeQcow2AttemptPaths.Create(
                queuedVm.VmId.Value, index, storageId, options.AttemptId);
            var verified = await OntapNfsMountDiscovery.DiscoverAsync(authenticatedOntap,
                options.OntapClusterIdentity, options.ExpectedOntapVolumeUuid,
                mountinfo, options.AbsoluteVmxPathOnProxmox, diskPaths.Partial, ct)
                .ConfigureAwait(false);
            if (verified.VolumeUuid != paths.VolumeUuid)
                throw new NotSupportedException(
                    "A queued destination datastore maps to a different ONTAP volume.");
            byStorage.Add(storageId, verified);
        }

        // Every storage must have passed NFS/ONTAP discovery BEFORE creating
        // any destination directory or final cutover recovery snapshot.
        var prepared = NativeQcow2QueueRequestBuilder.Build(
            queuedVm, active, options.SourceDatastoreRoot, paths,
            options.CloneBlockBytes, options.PerCloneJobTimeout,
            options.MaximumFallbackBytesPerDisk, options.AttemptId,
            id => byStorage.TryGetValue(id, out var map) ? map :
                throw new InvalidDataException("Unverified destination storage selected."));

        NativeQcow2ProxmoxVmCreator.RequireValidConfiguration(
            queuedVm, prepared.Disks.Select(d => d.ProxmoxDisk).ToArray(),
            prepared.Nics);
        NativeQcow2BootSourcePin.RequireQueuedPrimaryMatchesSource(
            await ReadCurrentVmxAsync(ct).ConfigureAwait(false), queuedVm.Uefi,
            active, prepared.Disks[0].Conversion.ActiveVmdkDescriptor);

        var storageIds = prepared.Disks.Select(d => d.ProxmoxDisk.Storage)
            .Distinct(StringComparer.Ordinal).ToArray();
        // A correct NFS mount/ONTAP UUID alone does not prove that Proxmox
        // has enabled the storage for VM images. Reject disabled/non-image
        // storage before allocating a protected snapshot or cloned output.
        foreach (var storageId in storageIds)
            NativeQcow2DestinationStoragePreflight.RequireReady(
                proxmoxSsh, storageId, ct);
        foreach (var disk in prepared.Disks)
        {
            var map = byStorage[disk.ProxmoxDisk.Storage];
            var expected = map.MapDestinationFile(disk.Conversion.DestinationSftpPartialPath);
            if (!string.Equals(expected, disk.Conversion.DestinationVolumeRelativePath,
                StringComparison.Ordinal))
                throw new InvalidDataException(
                    "Native disk destination differs from its independently verified ONTAP volume.");
        }
        // Missing or inaccessible VirtIO installation media must fail
        // before snapshot creation or costly native disk conversion.
        NativeQcow2DestinationMediaPreflight.RequireAvailable(
            queuedVm, proxmoxSftp, proxmoxSsh, ct);

        // No ONTAP snapshot is created for an occupied Proxmox VMID or
        // a collision with an earlier partial/published QCOW2 attempt.
        if (options.MaximumFallbackBytesPerDisk != 0)
            throw new NotSupportedException("QCOW2 disk-data SFTP fallback is disabled.");
        await _import.AssertDestinationAvailableAsync(
            queuedVm.VmId, options.VerifiedProxmoxNode,
            prepared.Disks, proxmoxSftp, ct, queuedVm.ClusterIdAtQueue).ConfigureAwait(false);

        // Validate the final powered-off VMX disk set before creating any
        // ONTAP snapshot. A source mismatch should not leave a needless
        // recovery snapshot or any converted files.
        var pin = new VmxCutoverDiskPin(options.AbsoluteVmxPathOnProxmox,
            assertSourcePoweredOff, token => Task.FromResult(ReadVmx(token)));
        await pin.PinAsync(prepared.Disks, ct).ConfigureAwait(false);

        // Pin a final ONTAP recovery point AFTER VMware shutdown and AFTER
        // proving the source NFS path resolves to the expected volume.
        // Never delete or overwrite this snapshot after a failed migration.
        // A shared snapshot must be the actual immutable source of EVERY
        // cloned extent. Without the native-clone acceptance route, this
        // converter may read the live VMDK instead of the wave snapshot.
        // Reject that mismatch before submitting ANY group snapshot POST.
        if (options.SharedSnapshotProvider is not null &&
            !options.UseNativeCloneOperationalProof)
            throw new InvalidOperationException(
                "Shared cutover requires snapshot-backed ONTAP native clone verification; live-source conversion is prohibited.");

        NativeSharedSnapshotSource? sharedSource = null;
        NativeOntapCutoverSnapshotService.SnapshotReceipt recovery;
        // Shared ONTAP cutover requires every participant's own
        // powered-off, pinned flat-chain proof BEFORE the first POST.
        // The coordinator returns an internally minted snapshot source
        // capability only after exact shared group SQLite journaling.
        sharedSource = await waveProvider(
            queuedVm.Id, authenticatedOntap, async token =>
            {
                await pin.AssertUnchangedAsync(token).ConfigureAwait(false);
                RequireSourceChainsMatchSnapshot();
            }, ct).ConfigureAwait(false);
        if (sharedSource.QueueId != queuedVm.Id ||
            sharedSource.Receipt.VolumeUuid != paths.VolumeUuid)
            throw new InvalidDataException(
                "Shared ONTAP wave snapshot is not bound to the verified source volume and queue.");
        await sharedSource.RequireAuthorizedAsync(ct).ConfigureAwait(false);
        recovery = sharedSource.Receipt;
        await _reports.RecordSourceCutoverSnapshotAsync(
            queuedVm.Id, recovery, ct).ConfigureAwait(false);
        await assertSourcePoweredOff(ct).ConfigureAwait(false);
        await pin.AssertUnchangedAsync(ct).ConfigureAwait(false);
        RequireSourceChainsMatchSnapshot();
        NativeQcow2BootSourcePin.RequireQueuedPrimaryMatchesSource(
            await ReadCurrentVmxAsync(ct).ConfigureAwait(false), queuedVm.Uefi,
            active, prepared.Disks[0].Conversion.ActiveVmdkDescriptor);
        if (options.UseNativeCloneOperationalProof)
        {
            // Explicit programmatic opt-in. UI/global defaults remain deferred.
            // The pipeline independently verifies all required evidence
            // again just before QCOW2 publication.
            prepared = prepared with
            {
                Disks = prepared.Disks.Select(d => d with
                {
                    Conversion = d.Conversion with
                    {
                        AcceptanceMode = NativeQcow2IntegrityAcceptanceMode.RequireFullyNativeCloneOperationalProof,
                        RecoverySnapshot = recovery,
                        SharedSource = sharedSource,
                        DiskVerificationHundredths = verificationHundredths,
                        MaximumHybridFallbackBytes = options.MaximumFallbackBytesPerDisk
                    }
                }).ToArray()
            };
        }

        foreach (var storageId in storageIds)
            NativeQcow2DestinationDirectoryProvisioner.EnsureVmDirectory(
                proxmoxSsh, proxmoxSftp, storageId, queuedVm.VmId.Value);

        var directory = firstPaths.Partial[..firstPaths.Partial.LastIndexOf('/')];
        var journal = new NativeQcow2AttemptJournal(
            proxmoxSftp, queuedVm.VmId.Value, directory, options.AttemptId,
            recovery, prepared.Disks.Count, sharedSource);
        // The original queue worker has already verified the durable shared
        // group and original source-off proofs. Bind that exact group receipt
        // to its clone operation witness; do not make every wave member look
        // like the historical per-VM cutover snapshot.
        using var sharedCloneWitness = sharedSource is null ? null :
            NativeCloneExecutionWitness.BindSharedSnapshot(
                queuedVm.Id, queuedVm.VmId.Value, options.AttemptId, sharedSource);
        var completed = await _import.ConvertFromConnectedHostAsync(
            queuedVm, options.VerifiedProxmoxNode, prepared.Disks, prepared.Nics,
            proxmoxSftp, proxmoxSsh, authenticatedOntap,
            options.OntapClusterIdentity, pin.AssertUnchangedAsync,
            proveGuestDiskEquivalent, ct, journal,
            token => _snapshots.RequireStillPresentAsync(
                authenticatedOntap, recovery, token),
            options.MaximumParallelDiskConversions).ConfigureAwait(false);
        await assertSourcePoweredOff(ct).ConfigureAwait(false);
        await pin.AssertUnchangedAsync(ct).ConfigureAwait(false);
        RequireSourceChainsMatchSnapshot();
        NativeQcow2BootSourcePin.RequireQueuedPrimaryMatchesSource(
            await ReadCurrentVmxAsync(ct).ConfigureAwait(false), queuedVm.Uefi,
            active, prepared.Disks[0].Conversion.ActiveVmdkDescriptor);
        await _snapshots.RequireStillPresentAsync(
            authenticatedOntap, recovery, ct).ConfigureAwait(false);
        if (sharedSource is not null)
            await sharedSource.RequireAuthorizedAsync(ct).ConfigureAwait(false);

        // Keep the exact recovery snapshot through FIRST-BOOT validation.
        // The pre-boot guard independently requires it to remain present.
        // Enroll cleanup only after all disks and qm.conf are journaled; the
        // shared worker additionally requires durable guest success and Done.
        ct.ThrowIfCancellationRequested();
        if (sharedSource is null)
            await _reports.RecordSnapshotCleanupPendingAsync(
                queuedVm.Id, journal.Current, ct, options.ManualLeaseToken).ConfigureAwait(false);
        // A shared snapshot is NEVER enrolled in the historical per-VM
        // cleanup queue. Group-aware retention and one-DELETE ownership
        // must independently verify all of its participating VMs.
        return completed;
    }
}
