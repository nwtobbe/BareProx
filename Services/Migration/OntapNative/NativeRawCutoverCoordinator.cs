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
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using BareProx.Services.Proxmox.Migration;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>Fresh RAW conversion under its original Windows, Linux or manual owner. No retry/resume.</summary>
public sealed class NativeRawCutoverCoordinator(MigrationStoreDbContext store,
    ApplicationDbContext infrastructure,
    IEncryptionService encryption, NativeOntapControllerSessionFactory controllers,
    IProxmoxMigration pve, NativeRawQueuedConversionService raw)
{
    private DbContext db => store.Db;

    public sealed record Completed(NativeRawQueueReceipt.Receipt Raw,
        NativeSharedSnapshotSource? SharedSnapshotSource = null)
    {
        public int QueueId => Raw.QueueId;
        public int Vmid => Raw.Vmid;
        public Guid AttemptId => Raw.AttemptId;
        public Guid LeaseToken => Raw.LeaseToken;
        public string QueueSha256 => Raw.QueueSha256;
        public NativeOntapCutoverSnapshotService.SnapshotReceipt RecoverySnapshot => Raw.RecoverySnapshot;
    }
    private sealed record Disk(string? Source, string? Storage, string? Bus, int? Index);
    private sealed class Session : IDisposable
    {
        public required SshClient Ssh { get; init; }
        public required SftpClient Sftp { get; init; }
        public required HttpClient Ontap { get; init; }
        public required Func<SftpClient> CreateDiskSftp { get; init; }
        public required Func<SshClient> CreateDiskSsh { get; init; }
        public required string Node { get; init; }
        public required string ClusterIdentity { get; init; }
        public required Guid Volume { get; init; }
        public required string SourceRoot { get; init; }
        public void Dispose() { Sftp.Dispose(); Ssh.Dispose(); Ontap.Dispose(); }
    }
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private async Task<Session> OpenAsync(MigrationQueueItem item, CancellationToken ct)
    {
        if (item.OutputDiskModeAtQueue != 3 || !NativeDiskCutoverOwnership.AllowsClone(item) ||
            item.VmId is not >= 100 || string.IsNullOrWhiteSpace(item.VmxPath))
            throw new InvalidOperationException("A pinned RAW migration job is required.");
        var selection = await MigrationQueuedTargetResolver.ReadAsync(db, item, ct);
        // Only the queued RAW disk mode authorizes the operation.
        // Preserve the frozen ONTAP volume checks without
        // consulting the removed cluster feature setting.
        if (selection.SelectedNetappVolumeId is not > 0 ||
            item.SelectedNetappVolumeIdAtQueue != selection.SelectedNetappVolumeId)
            throw new InvalidOperationException("ONTAP cloning requires a frozen volume.");
        var volume = await infrastructure.SelectedNetappVolumes.AsNoTracking()
            .SingleAsync(x => x.Id == selection.SelectedNetappVolumeId.Value, ct);
        if (volume.Disabled == true || !Guid.TryParse(volume.Uuid, out var volumeId) || volumeId == Guid.Empty)
            throw new InvalidDataException("Queued ONTAP volume is invalid.");
        var host = await infrastructure.ProxmoxHosts.AsNoTracking().SingleAsync(x => x.Id == selection.ProxmoxHostId, ct);
        if (host.ClusterId != selection.ClusterId || string.IsNullOrWhiteSpace(host.Hostname) ||
            IPAddress.TryParse(host.Hostname, out _) || host.Hostname.Length > 253 ||
            host.Hostname.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
            throw new InvalidDataException("A configured Proxmox node identity is required.");
        var cluster = await infrastructure.ProxmoxClusters.AsNoTracking().SingleAsync(x => x.Id == selection.ClusterId, ct);
        var user = BareProx.Services.ProxmoxSshAccess.Username(cluster);
        string password = encryption.Decrypt(cluster.PasswordHash);
        if (string.IsNullOrWhiteSpace(user) || (!cluster.UseSshKey && string.IsNullOrEmpty(password)) ||
            string.IsNullOrWhiteSpace(host.HostAddress))
            throw new InvalidDataException("Configured Proxmox connection is incomplete.");
        HttpClient? ontap = null;
        SshClient? ssh = null;
        SftpClient? sftp = null;
        try
        {
            ontap = await controllers.OpenAsync(volume.NetappControllerId, ct);
            using var response = await ontap.GetAsync(
                $"storage/volumes/{volumeId:D}?fields=uuid,name,state,svm.name", ct);
            response.EnsureSuccessStatusCode();
            using var detail = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var actual = detail.RootElement;
            if (Guid.Parse(actual.GetProperty("uuid").GetString()!) != volumeId ||
                actual.GetProperty("name").GetString() != volume.VolumeName ||
                !string.Equals(actual.GetProperty("state").GetString(), "online", StringComparison.OrdinalIgnoreCase) ||
                actual.GetProperty("svm").GetProperty("name").GetString() != volume.Vserver)
                throw new InvalidDataException("Live ONTAP volume identity differs from the frozen destination.");
            using var clusterResponse = await ontap.GetAsync("cluster?fields=uuid", ct);
            clusterResponse.EnsureSuccessStatusCode();
            using var clusterInfo = JsonDocument.Parse(await clusterResponse.Content.ReadAsStringAsync(ct));
            string clusterId = clusterInfo.RootElement.GetProperty("uuid").GetString()!;
            if (!Guid.TryParse(clusterId, out var clusterGuid) || clusterGuid == Guid.Empty)
                throw new InvalidDataException("ONTAP cluster identity is missing.");
            ct.ThrowIfCancellationRequested();
            ssh = new BareProx.Services.ProxmoxSshClient(host, cluster, encryption) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
            await NativeSshConnect.ConnectAsync(ssh, ct);
            using var hostname = ssh.CreateCommand(host.Hostname.Contains('.') ? "/bin/hostname -f" : "/bin/hostname -s");
            hostname.CommandTimeout = TimeSpan.FromSeconds(20);
            if (!string.Equals(hostname.Execute().Trim(), host.Hostname, StringComparison.OrdinalIgnoreCase) ||
                hostname.ExitStatus != 0)
                throw new InvalidDataException("Actual Proxmox node differs from the selected node.");
            sftp = new BareProx.Services.ProxmoxSftpClient(host, cluster, encryption) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
            await NativeSshConnect.ConnectAsync(sftp, ct);
            var mounts = ProxmoxNfsMountEvidenceReader.Parse(
                ProxmoxMountInfoFetcher.ReadFromConnectedProxmox(ssh));
            var sourceMount = ProxmoxNfsMountEvidenceReader.ResolveMount(mounts, item.VmxPath);
            return new Session
            {
                Ssh = ssh, Sftp = sftp, Ontap = ontap, Node = host.Hostname,
                ClusterIdentity = clusterId, Volume = volumeId,
                SourceRoot = sourceMount.MountPoint,
                // Each worker builds its own PasswordConnectionInfo instead
                // of reusing the parent SFTP/SSH ConnectionInfo object.
                CreateDiskSftp = () => new BareProx.Services.ProxmoxSftpClient(host, cluster, encryption) { KeepAliveInterval = TimeSpan.FromSeconds(15) },
                CreateDiskSsh = () => new BareProx.Services.ProxmoxSshClient(host, cluster, encryption) { KeepAliveInterval = TimeSpan.FromSeconds(15) }
            };
        }
        catch { sftp?.Dispose(); ssh?.Dispose(); ontap?.Dispose(); throw; }
    }

    private async Task<string> ValidateAllDisksAsync(Session session,
        MigrationQueueItem item, Guid attempt, CancellationToken ct)
    {
        var disks = JsonSerializer.Deserialize<Disk[]>(item.DisksJson, Json)
            ?? throw new InvalidDataException("Queued disks are missing.");
        var paths = NativeQcow2QueuedDiskSourceParser.Parse(item.DisksJson);
        if (disks.Length is < 1 or > 256 || disks.Length != paths.Length)
            throw new InvalidDataException("A complete bounded VMware disk inventory is required.");
        string vmx = NativeMigrationMetadata.ReadText(session.Sftp, session.Ssh, item.VmxPath!);
        var active = VmxActiveDiskReader.Read(vmx, item.VmxPath!);
        NativeQcow2QueuedDiskSourceParser.RequireExactSourceSet(paths,
            active.Select(x => x.ActiveDescriptorPath).ToArray());
        var slots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var disk in disks)
        {
            string bus = (disk.Bus ?? "sata").ToLowerInvariant();
            int index = disk.Index ?? 0;
            NativeQcow2ProxmoxVmCreator.RequireSupportedDiskSlot(bus, index);
            if (!slots.Add(bus + index))
                throw new InvalidDataException("Clone target disk slots are duplicated.");
        }
        var mounts = ProxmoxMountInfoFetcher.ReadFromConnectedProxmox(session.Ssh);
        // Cache only these storage-wide reads within this invocation. Every
        // disk still gets fresh path/mount/extent checks, and later cutover
        // invocations repeat the storage probes rather than sharing a cache.
        var verifiedStorages = new HashSet<string>(StringComparer.Ordinal);
        void RequireTargetStorageReady(string storage)
        {
            if (!verifiedStorages.Add(storage)) return;
            NativeQcow2DestinationStoragePreflight.RequireReady(session.Ssh, storage, ct);
            NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(session.Ssh, "/mnt/pve/" + storage);
        }
        for (int i = 0; i < disks.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (disks[i].Source != paths[i] || string.IsNullOrWhiteSpace(disks[i].Storage))
                throw new InvalidDataException("Queued VMDK source/storage is ambiguous.");
            var targetRaw = NativeRawAttemptPaths.Create(item.VmId!.Value, i, disks[i].Storage!, attempt);
            var rawMap = await OntapNfsMountDiscovery.DiscoverAsync(session.Ontap,
                session.ClusterIdentity, session.Volume, mounts, paths[i], targetRaw.Partial, ct);
            RequireTargetStorageReady(disks[i].Storage!);
            if (session.Sftp.Exists(targetRaw.Partial) || session.Sftp.Exists(targetRaw.Published))
                throw new IOException("RAW target is occupied; GuestPrep/import is blocked.");
            var rawChain = VmdkSftpMetadataChainLoader.Load(session.Sftp,
                session.SourceRoot, paths[i], maximumLayers: 1);
            foreach (var sourcePath in rawChain.DescriptorPaths.Concat(rawChain.BaseToActive
                .SelectMany(x => x.AllocatedGrains).Where(x => x.Kind == VmdkGrainKind.Data)
                .Select(x => x.SourceFilePath!)).Distinct(StringComparer.Ordinal))
            {
                NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(session.Ssh, sourcePath);
                _ = rawMap.MapSourceFile(sourcePath);
            }
            var rawPlan = RawDiskLayout.Build(rawChain.BaseToActive,
                rawMap.MapSourceFile, OntapSubfileCloneClient.FileCloneBlockBytes);
            if (rawPlan.ClonePlan.FallbackBytes != 0)
                throw new NotSupportedException("RAW requires fully ONTAP-cloneable physical extents; SFTP copying is disabled.");
        }
        return vmx;
    }

    public async Task PreflightAsync(MigrationQueueItem item, CancellationToken ct)
    {
        if (await db.Set<MigrationQueueLog>().AnyAsync(x => x.ItemId == item.Id &&
            (x.Step == NativeVmdkQueueReceipt.StartedStep || x.Step == NativeRawQueueReceipt.StartedStep ||
             x.Step == "RawCutoverIntent" || x.Step == "VmdkCutoverIntent"), ct))
            throw new InvalidOperationException("A previous disk cutover attempt requires manual review.");
        using var session = await OpenAsync(item, ct);
        if (!await pve.IsVmidAvailableAsync(session.Node, item.VmId!.Value, ct))
            throw new InvalidOperationException("RAW destination VMID is already occupied.");
        _ = await ValidateAllDisksAsync(session, item, Guid.NewGuid(), ct);
    }

    public async Task<Completed> ConvertAfterShutdownAsync(
        MigrationQueueItem item, Func<CancellationToken, Task> assertSourceOff,
        CancellationToken ct, Guid? nativeAttemptId = null,
        NativeSharedSnapshotProvider? sharedSnapshotProvider = null)
    {
        if (sharedSnapshotProvider is null)
            throw new InvalidOperationException("RAW requires the common ONTAP wave snapshot; per-VM cutover snapshots are retired.");
        using var session = await OpenAsync(item, ct);
        var lease = await NativeParallelOwnership.ReadOsLeaseAsync(db, item.Id, nativeAttemptId ?? Guid.Empty, ct)
            ?? throw new InvalidOperationException("RAW disk conversion has no exact owner.");
        string leaseMode = NativeDiskCutoverOwnership.LeaseMode(item);
        if (lease.Mode != leaseMode || lease.Token == Guid.Empty)
            throw new InvalidOperationException("Original shared cutover owner is missing.");
        var attempt = nativeAttemptId ?? Guid.NewGuid();
        if (NativeDiskCutoverOwnership.IsNativeAlternative(item) &&
            (!nativeAttemptId.HasValue || lease.Owner != NativeDiskCutoverOwnership.LinuxOwner(attempt)))
            throw new InvalidOperationException("Linux disk backend does not own the original native attempt.");
        string vmx = await ValidateAllDisksAsync(session, item, attempt, ct);
        async Task AssertSource(CancellationToken token)
        {
            await assertSourceOff(token);
            if (NativeMigrationMetadata.ReadText(session.Sftp, session.Ssh, item.VmxPath!) != vmx)
                throw new InvalidDataException("VMX attachments changed after source power-off.");
        }
        async Task AssertDestination(CancellationToken token)
        {
            if (!await NativeParallelOwnership.OwnsAsync(db, item.Id, attempt,
                lease.Token, leaseMode, lease.Owner, token) ||
                !await pve.IsVmidAvailableAsync(session.Node, item.VmId!.Value, token))
                throw new InvalidOperationException("Shared owner or destination VMID changed.");
        }
        await AssertSource(ct);
        await AssertDestination(ct);
        await using (var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct))
        {
            if (await db.Set<MigrationQueueLog>().AnyAsync(x => x.ItemId == item.Id &&
                (x.Step == "VmdkCutoverIntent" || x.Step == "RawCutoverIntent" ||
                 x.Step == NativeRawQueueReceipt.StartedStep || x.Step == NativeVmdkQueueReceipt.StartedStep), ct))
                throw new InvalidOperationException("A prior disk cutover exists; automatic retry is disabled.");
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow,
                Step = "RawCutoverIntent", Level = "Info",
                Message = "Waiting for shared ONTAP wave snapshot; original conversion intent recorded, with no automatic retry.",
                DataJson = JsonSerializer.Serialize(new { AttemptId = attempt, LeaseToken = lease.Token })
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        NativeSharedSnapshotSource? sharedSource = null;
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot;
        sharedSource = await sharedSnapshotProvider(
            item.Id, session.Ontap, async token =>
            {
                await AssertSource(token);
                await AssertDestination(token);
                var current = await ValidateAllDisksAsync(session, item, attempt, token);
                if (current != vmx)
                    throw new InvalidDataException(
                        "RAW source flat-disk metadata changed before shared ONTAP snapshot.");
            }, ct);
        if (sharedSource.QueueId != item.Id ||
            sharedSource.Receipt.VolumeUuid != session.Volume)
            throw new InvalidDataException(
                "RAW source and common ONTAP snapshot volume/VM identity do not match.");
        await sharedSource.RequireAuthorizedAsync(ct);
        snapshot = sharedSource.Receipt;
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = "RawCutoverSnapshot", Level = "Info",
            Message = "Shared ONTAP wave snapshot verified: " + snapshot.Name,
            DataJson = JsonSerializer.Serialize(snapshot)
        });
        await db.SaveChangesAsync(ct);
        await AssertSource(ct);
        // RAW uses the same ONTAP subfile clone REST client as QCOW2;
        // the live witness must authorize the exact shared snapshot before
        // it submits ranges, without relaxing historical per-VM checks.
        using var sharedCloneWitness = sharedSource is null ? null :
            NativeCloneExecutionWitness.BindSharedSnapshot(
                item.Id, item.VmId!.Value, attempt, sharedSource);
        var converted = await raw.ExecuteAsync(item.Id, attempt, lease.Token, snapshot,
            session.SourceRoot, session.ClusterIdentity, session.Sftp, session.Ssh, session.Ontap,
            AssertSource, AssertDestination, ct, session.CreateDiskSftp, session.CreateDiskSsh,
            sharedSource);
        if (sharedSource is not null)
            await sharedSource.RequireAuthorizedAsync(ct);
        return new Completed(converted, sharedSource);
    }

    public async Task CompleteAfterImportAsync(MigrationQueueItem item,
        Completed completed, Func<CancellationToken, Task> assertSourceOff,
        CancellationToken ct)
    {
        using var session = await OpenAsync(item, ct);
        await assertSourceOff(ct);
        if (item.OutputDiskModeAtQueue != 3 || completed.Raw is null)
            throw new InvalidDataException("Cutover receipt format does not match the queued job.");
        var receipt = completed;
        var current = await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == item.Id, ct);
        if (current.Status != NativeDiskCutoverOwnership.ImportStatus(item) ||
            NativeVmdkQueueReceipt.Fingerprint(current) != receipt.QueueSha256 ||
            receipt.RecoverySnapshot.VolumeUuid != session.Volume ||
            (receipt.SharedSnapshotSource is null
                ? receipt.RecoverySnapshot.Name != $"bareprox-cutover-{receipt.Vmid}-{receipt.AttemptId:N}"
                : !receipt.RecoverySnapshot.Name.StartsWith("bareprox-wave-", StringComparison.Ordinal) ||
                  !receipt.SharedSnapshotSource.Matches(item.Id, receipt.RecoverySnapshot)))
            throw new InvalidDataException("Cutover identity changed after import; snapshot retained.");
        if (receipt.QueueId != item.Id || receipt.Vmid != item.VmId ||
            receipt.QueueSha256 != NativeVmdkQueueReceipt.Fingerprint(item) ||
            !await NativeParallelOwnership.OwnsAsync(db, item.Id, receipt.AttemptId,
                receipt.LeaseToken, NativeDiskCutoverOwnership.LeaseMode(item),
                NativeDiskCutoverOwnership.IsNativeAlternative(item) ? NativeDiskCutoverOwnership.LinuxOwner(receipt.AttemptId) : null, ct))
            throw new InvalidOperationException("RAW completion identity/ownership changed; snapshot retained.");
        string conf = await pve.ReadTextFileAsync(session.Node,
            $"/etc/pve/qemu-server/{receipt.Vmid}.conf", ct);
        var configurationLines = conf.Split('\n').Select(line => line.Trim()).ToArray();
        var disks = JsonSerializer.Deserialize<Disk[]>(item.DisksJson, Json)!;
        if (disks.Length != completed.Raw.Disks.Count) throw new InvalidDataException("Configured RAW disk count differs.");
        for (int i = 0; i < disks.Length; i++)
        {
            var rawDisk = completed.Raw!.Disks[i];
            var expected = NativeRawAttemptPaths.Create(receipt.Vmid, i, rawDisk.Storage, receipt.AttemptId);
            NativeRawQueueReceipt.RequireDisk(rawDisk, i, disks[i].Storage!, disks[i].Source!,
                receipt.Vmid, receipt.AttemptId, receipt.RecoverySnapshot);
            string rawName = expected.Published[(expected.Published.LastIndexOf('/') + 1)..];
            string rawSlot = (disks[i].Bus ?? "sata").ToLowerInvariant() + (disks[i].Index ?? 0);
            string rawReference = $"{rawDisk.Storage}:{receipt.Vmid}/{rawName}";
            if (!configurationLines.Any(line => line.StartsWith(rawSlot + ": " + rawReference + ",", StringComparison.Ordinal)))
                throw new InvalidDataException("Proxmox RAW references differ; snapshot retained.");
            await pve.RequirePublishedRawDiskAsync(session.Node, expected.Published, rawDisk.VirtualBytes, ct);
        }
        if (receipt.SharedSnapshotSource is not null)
        {
            // Per-VM cleanup is not allowed to DELETE a snapshot shared by
            // other conversions. Group-wide durable cleanup happens only
            // after every participant is independently verified.
            await receipt.SharedSnapshotSource.RequireAuthorizedAsync(ct);
            return;
        }
        // Durable attempt-bound cleanup record. SIS subfile clones may keep the
        // source snapshot busy beyond disk publication and even after guest boot.
        // Never make this maintenance operation a blocking prerequisite for VM
        // startup, and never force-delete a snapshot owned by SIS Clone.
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = "RawCutoverCleanupPending",
            Level = "Info",
            Message = "Cloned disks and Proxmox references verified. Final ONTAP cutover snapshot retained for deferred ownership-aware cleanup; migration may proceed to guest boot verification.",
            DataJson = JsonSerializer.Serialize(receipt.RecoverySnapshot)
        });
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = NativeOntapSnapshotCleanupWorker.PendingStep, Level = "Info",
            Message = "Final ONTAP snapshot enrolled for periodic cleanup after verified migration.",
            DataJson = JsonSerializer.Serialize(receipt.RecoverySnapshot)
        });
        await db.SaveChangesAsync(ct);
    }
}

