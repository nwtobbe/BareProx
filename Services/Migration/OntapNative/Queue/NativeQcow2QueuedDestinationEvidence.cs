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

// BareProx — consolidated QCOW2 queued-workflow preparation and evidence.
// Namespaces and original declarations are preserved; no queue execution changes.


// ===== NativeQcow2QueuedTargetEvidenceService.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Queue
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
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration;
using Microsoft.EntityFrameworkCore;
using BareProx.Services.Migration.Planning;


/// <summary>
/// Read-only ONTAP/Proxmox destination identity for ONE queued native VM.
/// Saved controller IDs or labels are not enough: an authenticated ONTAP
/// REST GET must confirm the exact cluster, volume UUID, name, SVM and state.
/// Actual Proxmox NFS mount, node and clone capability are independently
/// checked during the powered-off connected cutover.
/// </summary>
public sealed class NativeQcow2QueuedTargetEvidenceService
{
    public sealed record Evidence(
        int QueueId, int Vmid, int MigrationSelectionId,
        int ClusterId, int ProxmoxHostId,
        string ConfiguredProxmoxNode, string StorageIdentifier,
        int SelectedVolumeId, int OntapControllerId,
        Guid OntapClusterUuid, Guid OntapVolumeUuid,
        string OntapVolumeName, string OntapSvmName,
        DateTimeOffset VerifiedAtUtc);

    private readonly DbContext _db;
    private readonly ApplicationDbContext _infrastructure;
    private readonly NativeOntapControllerSessionFactory _controllers;

    public NativeQcow2QueuedTargetEvidenceService(
        MigrationStoreDbContext store, ApplicationDbContext infrastructure,
        NativeOntapControllerSessionFactory controllers)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _infrastructure = infrastructure ?? throw new ArgumentNullException(nameof(infrastructure));
        _controllers = controllers ?? throw new ArgumentNullException(nameof(controllers));
    }

    public async Task<Evidence> VerifyAsync(int queueId, CancellationToken ct, Guid? originalPreparingAttempt = null)
    {
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        bool admittedPreparing = false;
        if (originalPreparingAttempt is { } attempt && attempt != Guid.Empty &&
            (queue.Status is NativeQcow2ExclusiveQueueReservationService.NativeWindowsPreparing or NativeQcow2ExclusiveQueueReservationService.NativeLinuxPreparing))
        {
            var owner = await _db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                .SingleOrDefaultAsync(e => e.QueueItemId == queueId && e.AttemptToken == attempt, ct);
            var expectedMode = queue.Status == NativeQcow2ExclusiveQueueReservationService.NativeWindowsPreparing
                ? "NativeWindows" : "NativeLinux";
            admittedPreparing = owner is not null && owner.Mode == expectedMode && await NativeParallelOwnership.OwnsAsync(_db, queueId, attempt,
                owner.RunLeaseToken, owner.Mode, owner.WorkerOwner, ct, requireCutover: false);
        }
        if (queue.Id <= 0 || (queue.Status != "AutomationPending" && !admittedPreparing) ||
            !queue.NativeQcow2SelectedAtQueue ||
            queue.VmId is not >= 100 ||
            queue.MigrationSelectionIdAtQueue is not > 0)
            throw new InvalidDataException(
                "Native destination requires an untouched, uniquely selected queued VM.");
        var selection = await MigrationQueuedTargetResolver.ReadAsync(
            _db, queue, ct).ConfigureAwait(false);
        // The immutable queued disk mode, not the removed native-feature
        // toggle, authorizes this route. Preserve frozen destination and
        // selected ONTAP volume validation.
        if (selection.SelectedNetappVolumeId is not > 0 ||
            selection.SelectedNetappVolumeId != queue.SelectedNetappVolumeIdAtQueue ||
            string.IsNullOrWhiteSpace(selection.StorageIdentifier) ||
            selection.Id != queue.MigrationSelectionIdAtQueue)
            throw new InvalidOperationException(
                "Native migration has no frozen destination or pinned ONTAP volume.");

        var volume = await _infrastructure.SelectedNetappVolumes.AsNoTracking()
            .SingleAsync(x => x.Id == selection.SelectedNetappVolumeId.Value, ct)
            .ConfigureAwait(false);
        if (volume.Disabled == true ||
            volume.NetappControllerId <= 0 ||
            !Guid.TryParse(volume.Uuid, out var volumeUuid) ||
            volumeUuid == Guid.Empty ||
            string.IsNullOrWhiteSpace(volume.VolumeName) ||
            string.IsNullOrWhiteSpace(volume.Vserver))
            throw new InvalidDataException(
                "The selected ONTAP volume lacks a usable original controller, UUID or SVM.");
        var host = await _infrastructure.ProxmoxHosts.AsNoTracking()
            .SingleAsync(x => x.Id == selection.ProxmoxHostId, ct)
            .ConfigureAwait(false);
        var node = string.IsNullOrWhiteSpace(host.Hostname)
            ? host.HostAddress : host.Hostname;
        if (string.IsNullOrWhiteSpace(node) ||
            string.IsNullOrWhiteSpace(host.HostAddress))
            throw new InvalidDataException(
                "The queued Proxmox host is no longer configured.");

        // Optional tags are validated at final assignment, not a destination evidence gate.

        // The controller factory independently checks the same frozen
        // selection+volume relationship before authenticating. The REST
        // queries below are GET-only; they never snapshot, clone or mount.
        using var ontap = await _controllers.OpenForQueuedVolumeAsync(
            volume.NetappControllerId, queue, volumeUuid, ct)
            .ConfigureAwait(false);
        using var clusterResp = await ontap.GetAsync(
            "cluster?fields=uuid,name", ct).ConfigureAwait(false);
        clusterResp.EnsureSuccessStatusCode();
        using var clusterDoc = JsonDocument.Parse(
            await clusterResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var clusterUuid = RequiredUuid(clusterDoc.RootElement, "uuid");

        using var volumeResp = await ontap.GetAsync(
            "storage/volumes/" + volumeUuid.ToString("D") +
            "?fields=uuid,name,state,svm.name", ct).ConfigureAwait(false);
        volumeResp.EnsureSuccessStatusCode();
        using var volumeDoc = JsonDocument.Parse(
            await volumeResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var actual = volumeDoc.RootElement;
        if (RequiredUuid(actual, "uuid") != volumeUuid ||
            !string.Equals(RequiredText(actual, "name"),
                volume.VolumeName, StringComparison.Ordinal) ||
            !string.Equals(RequiredText(actual, "state"),
                "online", StringComparison.OrdinalIgnoreCase) ||
            !actual.TryGetProperty("svm", out var svm) ||
            !string.Equals(RequiredText(svm, "name"),
                volume.Vserver, StringComparison.Ordinal))
            throw new InvalidDataException(
                "Live ONTAP volume/SVM/online state changed since queued storage selection.");

        return new Evidence(queue.Id, queue.VmId.Value, selection.Id,
            selection.ClusterId, selection.ProxmoxHostId,
            node, selection.StorageIdentifier,
            volume.Id, volume.NetappControllerId, clusterUuid, volumeUuid,
            volume.VolumeName, volume.Vserver, DateTimeOffset.UtcNow);
    }

    private static Guid RequiredUuid(JsonElement obj, string property)
    {
        var value = RequiredText(obj, property);
        if (!Guid.TryParse(value, out var uuid) || uuid == Guid.Empty)
            throw new InvalidDataException("ONTAP REST response contains no valid UUID.");
        return uuid;
    }

    private static string RequiredText(JsonElement obj, string property)
    {
        if (obj.ValueKind != JsonValueKind.Object ||
            !obj.TryGetProperty(property, out var field) ||
            field.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(field.GetString()))
            throw new InvalidDataException(
                "Authenticated ONTAP REST response is missing identity data.");
        return field.GetString()!;
    }
}
}

// ===== NativeQcow2QueuedMountEvidenceService.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Queue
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
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Renci.SshNet;


/// <summary>
/// Read-only pre-shutdown Proxmox kernel/NFS mount attestation for an
/// immutable native queue destination. No local NFS mount, guest write,
/// ONTAP clone, SSH script installation or Proxmox file creation.
/// </summary>
public sealed class NativeQcow2QueuedMountEvidenceService
{
    public sealed record Evidence(
        int QueueId, Guid AttemptId,
        string ActualProxmoxNode, string SourceDatastoreRoot,
        string DestinationDatastoreRoot, Guid VolumeUuid,
        string DestinationSftpPartialPath, DateTimeOffset VerifiedAtUtc);

    private readonly DbContext _db;
    private readonly ApplicationDbContext _infrastructure;
    private readonly IEncryptionService _encryption;
    private readonly NativeOntapControllerSessionFactory _controllers;
    private readonly NativeQcow2QueuedTargetEvidenceService _targets;
    private readonly ILogger<NativeQcow2QueuedMountEvidenceService> _logger;

    public NativeQcow2QueuedMountEvidenceService(
        MigrationStoreDbContext store, ApplicationDbContext infrastructure,
        IEncryptionService encryption,
        NativeOntapControllerSessionFactory controllers,
        NativeQcow2QueuedTargetEvidenceService targets,
        ILogger<NativeQcow2QueuedMountEvidenceService> logger)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _infrastructure = infrastructure ?? throw new ArgumentNullException(nameof(infrastructure));
        _encryption = encryption ?? throw new ArgumentNullException(nameof(encryption));
        _controllers = controllers ?? throw new ArgumentNullException(nameof(controllers));
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<Evidence> VerifyAsync(
        int queueId, Guid attemptId, CancellationToken ct,
        long? maximumFallbackBytesPerDisk = null, bool recheckOriginalPreparingAttempt = false)
    {
        if (maximumFallbackBytesPerDisk is not null and not 0)
            throw new NotSupportedException("SFTP disk-data fallback is disabled; only complete ONTAP cloning is allowed.");
        if (queueId <= 0 || attemptId == Guid.Empty)
            throw new InvalidDataException("A unique native queue attempt is required.");
        var target = await _targets.VerifyAsync(queueId, ct, recheckOriginalPreparingAttempt ? attemptId : null).ConfigureAwait(false);
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        if (item.VmId != target.Vmid ||
            item.SelectedNetappVolumeIdAtQueue != target.SelectedVolumeId ||
            item.ProxmoxHostIdAtQueue != target.ProxmoxHostId ||
            item.ClusterIdAtQueue != target.ClusterId ||
            string.IsNullOrWhiteSpace(item.VmxPath))
            throw new InvalidDataException("Native NFS evidence no longer matches the frozen queue.");

        var host = await _infrastructure.ProxmoxHosts.AsNoTracking()
            .SingleAsync(x => x.Id == target.ProxmoxHostId, ct).ConfigureAwait(false);
        var cluster = await _infrastructure.ProxmoxClusters.AsNoTracking()
            .SingleAsync(x => x.Id == target.ClusterId, ct).ConfigureAwait(false);
        var user = BareProx.Services.ProxmoxSshAccess.Username(cluster);
        if (string.IsNullOrWhiteSpace(host.HostAddress) ||
            string.IsNullOrWhiteSpace(user) ||
            (!cluster.UseSshKey && string.IsNullOrWhiteSpace(cluster.PasswordHash)))
            throw new InvalidDataException("Configured Proxmox SSH credentials are incomplete.");
        var password = cluster.UseSshKey ? null : _encryption.Decrypt(cluster.PasswordHash);
        if ((!cluster.UseSshKey && string.IsNullOrEmpty(password)))
            throw new InvalidDataException("Configured Proxmox SSH password is empty.");

        // A stored host address proves only WHERE SSH was sent.
        // It is not evidence of WHICH Proxmox node accepted the session.
        // Require a configured node name; a raw IP/alias is insufficient
        // when choosing a VMID, host-local NFS mount and atomic publisher.
        var expectedNode = target.ConfiguredProxmoxNode.Trim();
        if (string.IsNullOrWhiteSpace(host.Hostname) ||
            string.IsNullOrWhiteSpace(expectedNode) ||
            System.Net.IPAddress.TryParse(expectedNode, out _) ||
            expectedNode.Length > 253 ||
            expectedNode.Any(ch => !(char.IsAsciiLetterOrDigit(ch) ||
                ch is '-' or '.')))
            throw new InvalidDataException(
                "Native migration requires the selected Proxmox host's configured DNS node identity.");

        var paths = NativeQcow2AttemptPaths.Create(
            target.Vmid, 0, target.StorageIdentifier, attemptId);
        using var proxmox = new BareProx.Services.ProxmoxSshClient(host, cluster, _encryption) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
        ct.ThrowIfCancellationRequested();
        await NativeSshConnect.ConnectAsync(proxmox, ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            // Resolve the node's own hostname, not the DNS/IP used to
            // reach SSH. Only fixed, read-only hostname queries are issued.
            // For a configured FQDN require hostname -f; for a short
            // Proxmox node ID require hostname -s. Never silently accept
            // different hostnames when their mounts look similar.
            bool expectedFqdn = expectedNode.Contains('.', StringComparison.Ordinal);
            using var hostnameCommand = proxmox.CreateCommand(
                expectedFqdn ? "/bin/hostname -f" : "/bin/hostname -s");
            var observedNode = (hostnameCommand.Execute() ?? "").Trim();
            if (hostnameCommand.ExitStatus != 0 ||
                observedNode.Length is < 1 or > 253 ||
                observedNode.Contains('\n') ||
                observedNode.Contains('\r') ||
                !string.Equals(observedNode, expectedNode,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "Selected Proxmox SSH node identity differs from the configured migration host.");
            ct.ThrowIfCancellationRequested();
            // ProxmoxMountInfoFetcher executes only /bin/cat on kernel
            // mount metadata. No NFS mount operation is performed.
            var mountInfo = ProxmoxMountInfoFetcher.ReadFromConnectedProxmox(proxmox);
            var mounts = ProxmoxNfsMountEvidenceReader.Parse(mountInfo);
            var source = ProxmoxNfsMountEvidenceReader.ResolveMount(
                mounts, item.VmxPath);
            var destination = ProxmoxNfsMountEvidenceReader.ResolveMount(
                mounts, paths.Partial);

            using var ontap = await _controllers.OpenForQueuedVolumeAsync(
                target.OntapControllerId, item, target.OntapVolumeUuid, ct)
                .ConfigureAwait(false);
            var map = await OntapNfsMountDiscovery.DiscoverAsync(
                ontap, target.OntapClusterUuid.ToString("D"),
                target.OntapVolumeUuid, mountInfo,
                item.VmxPath, paths.Partial, ct).ConfigureAwait(false);
            if (map.VolumeUuid != target.OntapVolumeUuid ||
                string.Equals(item.VmxPath, paths.Partial, StringComparison.Ordinal))
                throw new InvalidDataException(
                    "Verified source/destination NFS mapping changed.");
            _ = map.MapSourceFile(item.VmxPath);
            _ = map.MapDestinationFile(paths.Partial);

            // Read-only, metadata-only estimate while VMware is still
            // powered on, BEFORE GuestPrep, shutdown or either ONTAP cutover
            // operation. Any non-cloneable range must be rejected instead of
            // copying disk data over SFTP. Final cutover repeats this check.
            if (maximumFallbackBytesPerDisk is long limit)
            {
                var sourceDisks = NativeQcow2QueuedDiskSourceParser.Parse(
                    item.DisksJson);
                using var sftp = new BareProx.Services.ProxmoxSftpClient(host, cluster, _encryption) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
                ct.ThrowIfCancellationRequested();
                await NativeSshConnect.ConnectAsync(sftp, ct);
                try
                {
                    foreach (var diskPath in sourceDisks)
                    {
                        ct.ThrowIfCancellationRequested();
                        // The queued VMX and every VMDK must resolve to the
                        // SAME attested source ONTAP volume. A valid VMX path
                        // does not authorize reading a disk on another mount
                        // or a different backing volume.
                        ProxmoxNfsMountEvidenceReader.RequireSourceDiskOnSameMount(
                            mounts, source, diskPath);
                        // This second check binds the mount/export to the
                        // independently verified ONTAP volume identity.
                        _ = map.MapSourceFile(diskPath);
                        var chain = VmdkSftpMetadataChainLoader.Load(
                            sftp, source.MountPoint, diskPath, maximumLayers: 1);
                        var resolved = VmdkFlatExtentResolver.Resolve(
                            chain.BaseToActive);
                        if (item.OutputDiskModeAtQueue == 0)
                        {
                            var extents = chain.BaseToActive.Single().AllocatedGrains;
                            if (extents.Count != 1 || extents[0].Kind != VmdkGrainKind.Data ||
                                extents[0].SourceFileOffset != 0 || extents[0].Length != chain.VirtualBytes ||
                                extents[0].SourceFilePath != diskPath[..^5] + "-flat.vmdk")
                                throw new NotSupportedException("Existing VMDK import requires one zero-offset flat extent matching the source descriptor basename.");
                            continue;
                        }
                        // RAW/VMDK have their own all-disk extent/target
                        // preflight; do not apply QCOW2 allocation parity.
                        if (item.OutputDiskModeAtQueue is 1 or 3) continue;
                        _ = NativeQcow2Preflight.ValidateResolved(
                            resolved, chain.VirtualBytes);
                        long estimated = Qcow2CloneRangePlanner
                            .EstimateFallbackBytesForFlatQcow2(
                                resolved, OntapSubfileCloneClient.FileCloneBlockBytes);
                        _logger.LogInformation(
                            "Native pre-GuestPrep cloneability: queue {QueueId}, VMID {Vmid}, " +
                            "disk {Vmdk}, virtual {VirtualBytes} bytes, uncloneable " +
                            "{EstimatedFallbackBytes} bytes ({EstimatedPercent:F2}%), allowed " +
                            "{MaximumFallbackBytes} bytes. ONTAP adaptive-compression parity checked.",
                            queueId, item.VmId, diskPath, chain.VirtualBytes,
                            estimated, chain.VirtualBytes == 0
                                ? 0d : estimated * 100d / chain.VirtualBytes, limit);
                        if (estimated > limit)
                            throw new NotSupportedException(
                                $"Native snapshot-free VMDK '{diskPath}' requires " +
                                $"{estimated:N0} bytes that ONTAP cannot clone. " +
                                "Migration is rejected BEFORE GuestPrep and shutdown. " +
                                "Disk-data transfer over SFTP is prohibited; inspect " +
                                "source alignment/ONTAP compression compatibility.");
                    }
                }
                finally
                {
                    sftp.Disconnect();
                }
            }

            return new Evidence(item.Id, attemptId, observedNode,
                source.MountPoint, destination.MountPoint,
                map.VolumeUuid, paths.Partial, DateTimeOffset.UtcNow);
        }
        finally
        {
            proxmox.Disconnect();
        }
    }
}
}
