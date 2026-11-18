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

using System.Data;
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Proxmox.Migration;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Called only after the runner awaited and disposed the exact VM worker.
/// Re-reads source power, ONTAP job completion, destination disks/configuration
/// and guest network over fresh configured connections. It never retries a
/// clone, powers a VM, deletes a snapshot or releases the global batch owner.
/// Operational coverage and bounded readback are NOT a full-disk checksum.
/// </summary>
internal sealed class NativeParallelCompletionVerifier(
    MigrationStoreDbContext store, ApplicationDbContext infrastructure,
    IEncryptionService encryption, NativeOntapControllerSessionFactory controllers,
    NativeVmwarePowerGuard sourcePower, NativeQcow2GuestNetworkVerifier network,
    IProxmoxMigration pve, NativeQcow2ExclusiveQueueReservationService reservations,
    NativeQcow2QueueReportService reports, RetainedVmdkSourceDetach sourceDetach)
{
    private DbContext db => store.Db;
    private sealed record Disk(string Source, string Storage, string? Bus, int? Index);
    private sealed record TerminalProof(int QueueId, Guid Attempt, string BatchTag,
        string QueueSha256, DateTime VerifiedUtc, NativeCloneExecutionWitness.Job[] Operations);

    internal async Task VerifyAndRetireAsync(int id,
        NativeMigrationAttemptClaimService.Claim claim,
        NativeQcow2DatabaseRunLeaseService.Lease batch,
        NativeQcow2MigrationExecutionFlow.Completed returned,
        NativeCloneExecutionWitness.Job[] operations, CancellationToken ct)
    {
        var item = await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == id, ct);
        var plan = await NativeParallelOwnership.ReadPlanAsync(db, item, batch, ct);
        var sharedSource = returned.SharedSnapshotSource ??
            returned.ClonedDisks?.SharedSnapshotSource;
        if (sharedSource is not null)
        {
            if (sharedSource.QueueId != id)
                throw new InvalidDataException("Returned common ONTAP snapshot belongs to another VM.");
            await sharedSource.RequireAuthorizedAsync(ct);
        }
        // The temporary shared snapshot may have been independently deleted
        // after ALL wave disks finished, while this VM was still verifying
        // Windows/Linux. Wait for any outstanding fenced DELETE intent,
        // rather than racing the ONTAP API and misclassifying a normal cleanup
        // as a failed final migration.
        var sharedDeleted = sharedSource is not null &&
            await WaitSharedSnapshotStateAsync(sharedSource, ct);
        if (sharedDeleted)
        {
            var original = await NativeSharedWaveDisksReadyJournal.ReadCompleteAsync(
                db, sharedSource!.Cohort, sharedSource.Receipt, ct) ??
                throw new InvalidDataException(
                    "Shared snapshot was retired without exact disk-ready wave proof.");
            var member = original.Single(x => x.QueueId == id);
            var journalJobs = member.Jobs.OrderBy(x => x.Volume)
                .ThenBy(x => x.JobId)
                .ThenBy(x => x.Source, StringComparer.Ordinal)
                .ThenBy(x => x.Destination, StringComparer.Ordinal).ToArray();
            var workerJobs = operations.OrderBy(x => x.Volume)
                .ThenBy(x => x.JobId)
                .ThenBy(x => x.Source, StringComparer.Ordinal)
                .ThenBy(x => x.Destination, StringComparer.Ordinal).ToArray();
            if (!journalJobs.SequenceEqual(workerJobs))
                throw new InvalidDataException(
                    "Completed worker clone jobs differ from the disk-only cleanup proof.");
        }
        string mode = item.OsType == "l26" ? "NativeLinux" : "NativeWindows";
        bool pendingHa = item.Status == GuestPrepHaCompletion.PendingStatus &&
            await GuestPrepPlanStore.HasHaSelectionAsync(db, item, ct);
        // Only a fully validated, immutable Windows selection permits boot-only
        // acceptance. Historical, Linux and agent-selected attempts remain QGA-gated.
        bool requireGuestAgent = await reports.ShouldRequireGuestAgentAsync(id, ct);
        if (returned.Boot.AgentResponded != requireGuestAgent)
            throw new InvalidDataException("Original guest agent selection differs from worker boot receipt.");
        if ((!pendingHa && item.Status != "Done") || item.VmId != claim.TargetVmId ||
            returned.AttemptId != claim.Token || returned.Boot.VmId != claim.TargetVmId ||
            returned.Boot.VmState != "running" || returned.ExpectedNics is not { Count: > 0 } ||
            string.IsNullOrWhiteSpace(returned.SourceVcenterVmId) ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(returned.SourceBiosUuid) != claim.SourceBiosUuid ||
            !await NativeParallelOwnership.OwnsAsync(db, id, claim.Token, batch.Token, mode,
                NativeParallelOwnership.Owner(claim.Token), ct))
            throw new InvalidOperationException("Returned native worker does not prove exact completed ownership.");
        await reservations.RequireReservationAsync(id, claim.Token,
            item.OsType == "l26" ? NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux :
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows, ct);
        var disks = JsonSerializer.Deserialize<Disk[]>(item.DisksJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Completed native disk inventory is missing.");
        if (disks.Length is < 1 or > 256)
            throw new InvalidDataException("Completed native disk inventory is out of range.");
        var selected = await MigrationQueuedTargetResolver.ReadAsync(db, item, ct);
        var host = await infrastructure.ProxmoxHosts.AsNoTracking().SingleAsync(x => x.Id == selected.ProxmoxHostId, ct);
        var cluster = await infrastructure.ProxmoxClusters.AsNoTracking().SingleAsync(x => x.Id == selected.ClusterId, ct);
        var volume = await infrastructure.SelectedNetappVolumes.AsNoTracking()
            .SingleAsync(x => x.Id == item.SelectedNetappVolumeIdAtQueue, ct);
        if (host.ClusterId != selected.ClusterId || string.IsNullOrWhiteSpace(host.Hostname) ||
            !Guid.TryParse(volume.Uuid, out var volumeId))
            throw new InvalidDataException("Completed native destination configuration is invalid.");
        using var ontap = await controllers.OpenForQueuedVolumeAsync(volume.NetappControllerId, item, volumeId, ct);
        using var ssh = new SshClient(host.HostAddress, (cluster.Username ?? "").Split('@')[0], encryption.Decrypt(cluster.PasswordHash)) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
        using var sftp = new SftpClient(host.HostAddress, (cluster.Username ?? "").Split('@')[0], encryption.Decrypt(cluster.PasswordHash)) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
        ct.ThrowIfCancellationRequested();
        await NativeSshConnect.ConnectAsync(ssh, ct);
        await NativeSshConnect.ConnectAsync(sftp, ct);
        using (var hostname = ssh.CreateCommand(host.Hostname.Contains('.') ? "/bin/hostname -f" : "/bin/hostname -s"))
        {
            hostname.CommandTimeout = TimeSpan.FromSeconds(20);
            if (!string.Equals(hostname.Execute().Trim(), host.Hostname, StringComparison.OrdinalIgnoreCase) || hostname.ExitStatus != 0)
                throw new InvalidDataException("Completed native Proxmox node identity changed.");
        }
        await sourcePower.AssertPoweredOffAsync(returned.SourceVcenterVmId, claim.SourceBiosUuid, ct);
        foreach (var operation in operations)
        {
            if (operation.Volume != volumeId)
                throw new InvalidDataException("Completed clone operation belongs to a different ONTAP volume.");
            // The early shared-wave DELETE already required independent
            // SUCCESS for the exact sealed job ledger. ONTAP may retire these
            // short-lived job IDs while Windows first boot continues; do not
            // require a second live job UUID after a verified DELETE receipt.
            if (sharedDeleted) continue;
            if (operation.JobId is not Guid jobId) continue; // Verified synchronous HTTP 201.
            using var response = await ontap.GetAsync($"cluster/jobs/{jobId:D}?fields=state,code", ct);
            response.EnsureSuccessStatusCode();
            using var job = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = job.RootElement;
            if (!string.Equals(root.GetProperty("state").GetString(), "success", StringComparison.OrdinalIgnoreCase) ||
                (root.TryGetProperty("code", out var code) && code.ToString() != "0"))
                throw new InvalidDataException("Exact ONTAP clone job is not independently confirmed successful.");
        }
        NativeOntapCutoverSnapshotService.SnapshotReceipt? snapshot = null;
        if (item.OutputDiskModeAtQueue is null or 2)
        {
            if (returned.Disks.Count != disks.Length || returned.ClonedDisks is not null)
                throw new InvalidDataException("Returned QCOW2 disk count differs from the frozen VM.");
            if (returned.Disks.Any(x => x.OntapClonedBytes > 0) && operations.Length == 0)
                throw new InvalidDataException("QCOW2 clone data has no exact completed operation witness.");
            foreach (var disk in returned.Disks)
            {
                var proof = disk.OperationalProof;
                if (proof is null || proof.GuestVirtualBytes != disk.VirtualBytes ||
                    proof.SourceDataBytes < 0 || proof.GuestZeroBytes < 0 ||
                    proof.SourceDataBytes > disk.VirtualBytes ||
                    proof.GuestZeroBytes != disk.VirtualBytes - proof.SourceDataBytes ||
                    proof.OntapClonedBytes != disk.OntapClonedBytes ||
                    proof.ExplicitFallbackBytes != disk.SftpFallbackBytes ||
                    proof.OntapClonedBytes < 0 || proof.OntapClonedBytes > proof.SourceDataBytes ||
                    proof.ExplicitFallbackBytes != proof.SourceDataBytes - proof.OntapClonedBytes ||
                    disk.AcceptanceMode == NativeQcow2IntegrityAcceptanceMode.RequireExternalGuestDataProof)
                    throw new InvalidDataException("Returned QCOW2 disk lacks complete operational data coverage.");
            }
            string directory = $"/mnt/pve/{disks[0].Storage}/images/{claim.TargetVmId}";
            var observation = await NativeCutoverLiveInfrastructureInspector.InspectForOwnedParallelCompletionAsync(item, claim.Token,
                disks.Length, directory, sftp, ssh, ontap, async token => {
                    await sourcePower.AssertPoweredOffAsync(returned.SourceVcenterVmId, claim.SourceBiosUuid, token);
                    return true;
                }, ct, sharedSource, sharedDeleted, pendingHa,
                allowBootOnlyCompletion: !requireGuestAgent,
                legacyWindowsBoot: returned.LegacyWindowsBoot);
            if (observation.Problems.Count != 0 || !observation.SourceOffAndExactOntapSnapshotPresent ||
                !observation.ProxmoxVmRunning || !observation.GuestVerifiedRemoteJournal ||
                !observation.ProxmoxDiskPathsAndConfigurationMatch)
                throw new InvalidDataException("Fresh QCOW2 source, snapshot, disk or guest inspection failed.");
            if (sharedSource is null)
            {
                var pending = await db.Set<MigrationQueueLog>().AsNoTracking().Where(x => x.ItemId == id &&
                    x.Step == NativeOntapSnapshotCleanupWorker.PendingStep).Select(x => x.DataJson).SingleAsync(ct);
                snapshot = JsonSerializer.Deserialize<NativeOntapCutoverSnapshotService.SnapshotReceipt>(pending!);
            }
            else
            {
                snapshot = sharedSource.Receipt;
                if (!sharedDeleted)
                    await new NativeOntapCutoverSnapshotService().RequireStillPresentAsync(
                        ontap, snapshot, ct);
            }
        }
        else if (item.OutputDiskModeAtQueue == 3)
        {
            var clone = returned.ClonedDisks ?? throw new InvalidDataException("Native clone completion is missing.");
            if (clone.QueueId != id || clone.Vmid != item.VmId || clone.AttemptId != claim.Token ||
                clone.LeaseToken != batch.Token || clone.QueueSha256 != plan.QueueSha256 ||
                (operations.Length == 0 &&
                    (clone.Raw is null || clone.Raw.Disks.Any(x => x.OperationalProof.ClonedBytes > 0))))
                throw new InvalidDataException("Native clone completion differs from the exact returned worker.");
            snapshot = clone.RecoverySnapshot;
            string conf = await pve.ReadTextFileAsync(host.Hostname,
                $"/etc/pve/qemu-server/{claim.TargetVmId}.conf", ct);
            var lines = conf.Split('\n').Select(x => x.Trim()).ToArray();
            if (clone.Raw?.Disks.Count != disks.Length)
                throw new InvalidDataException("RAW completion disk count differs.");
            for (int i = 0; i < disks.Length; i++)
            {
                var saved = clone.Raw.Disks[i];
                NativeRawQueueReceipt.RequireDisk(saved, i, disks[i].Storage, disks[i].Source,
                    claim.TargetVmId, claim.Token, snapshot);
                var attachment = i == 0 && returned.LegacyWindowsBoot is not null
                    ? disks[i] with { Bus = "scsi", Index = 0 }
                    : disks[i];
                RequireAttachment(lines, attachment, saved.PublishedPath, claim.TargetVmId);
                await pve.RequirePublishedRawDiskAsync(host.Hostname, saved.PublishedPath, saved.VirtualBytes, ct);
            }
            if (!sharedDeleted)
                await new NativeOntapCutoverSnapshotService().RequireStillPresentAsync(ontap, snapshot, ct);
        }
        else if (item.OutputDiskModeAtQueue != 0 || returned.ClonedDisks is not null || operations.Length != 0)
            throw new InvalidDataException("Unexpected native completion format.");
        if (item.OutputDiskModeAtQueue is 0 or 3)
            VerifyAlternativeConfiguration(item, disks, returned, sftp, ssh, ct);
        using (var status = ssh.CreateCommand("qm status " + claim.TargetVmId))
        {
            status.CommandTimeout = TimeSpan.FromSeconds(30);
            if (status.Execute().Trim() != "status: running" || status.ExitStatus != 0)
                throw new InvalidDataException("Destination guest is no longer running.");
        }
        if (requireGuestAgent)
            NativeGuestCompletionPolicy.RequireRunningAgent(ssh, claim.TargetVmId, ct);
        else
            NativeGuestCompletionPolicy.RequireRunningTarget(ssh, claim.TargetVmId, ct);
        if (requireGuestAgent && await reports.ShouldVerifyGuestNetworkAsync(item.Id, ct))
        {
        var networkObservation = await NativeGuestCompletionPolicy.ObserveAsync(
            () => network.VerifyAsync(ssh, claim.TargetVmId, returned.ExpectedNics,
                TimeSpan.FromSeconds(60), ct), ssh, claim.TargetVmId, "Final guest network", ct);
        if (networkObservation.Warning is not null)
            await reports.RecordPostBootWarningAsync(id, claim.TargetVmId,
                "CompletedWithWarnings", networkObservation.Warning, ct);
        }
        await sourcePower.AssertPoweredOffAsync(returned.SourceVcenterVmId, claim.SourceBiosUuid, ct);
        var proofOfExit = new TerminalProof(id, claim.Token, MigrationDistributedStopWatcher.LeaseTag(batch.Token), plan.QueueSha256, DateTime.UtcNow, operations);
        if (pendingHa)
        {
            // All independent disk/config/source/running/agent/network checks
            // have now finished. Their warning logs suppress HA enrollment.
            await NativeParallelOwnership.RequireBatchAsync(db, batch, ct);
            if (!await NativeParallelOwnership.OwnsAsync(db, id, claim.Token, batch.Token, mode,
                NativeParallelOwnership.Owner(claim.Token), ct))
                throw new InvalidOperationException("Parallel ownership lost before final HA registration.");
            await GuestPrepHaCompletion.CompleteAsync(db, infrastructure, pve, item,
                !string.IsNullOrWhiteSpace(returned.FirstBootWarning), ct, claim.Token);
        }
        await RetireAsync(item, claim, batch, proofOfExit, snapshot, ct, sharedSource);
        if (item.OutputDiskModeAtQueue == 0)
            await sourceDetach.RunAfterCompletionAsync(db, item, batch.Token, "NativeBatch", ct);
    }

    private async Task<bool> WaitSharedSnapshotStateAsync(
        NativeSharedSnapshotSource shared, CancellationToken ct)
    {
        var group = shared.Cohort;
        var snapshot = shared.Receipt;
        var ids = group.Members.Select(x => x.QueueId).ToArray();
        var json = JsonSerializer.Serialize(
            new NativeSharedCutoverWaveJournal.SharedSnapshotReceipt(
                group.WaveId, group.BatchToken, group.VolumeUuid, snapshot.Name,
                snapshot.SnapshotUuid, ids, snapshot.VerifiedAtUtc));
        // The cleanup worker can take up to ten minutes to resolve an ONTAP
        // DELETE job. Only the matching, latest exact wave intent is awaited.
        // A rejected/absent intent means the snapshot should still be live.
        for (int attempt = 0; attempt < 210; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (await NativeSharedWaveDisksReadyJournal.IsDeletedAsync(
                    db, group, snapshot, ct))
                return true;
            var latest = await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.DataJson == json &&
                    (x.Step == NativeSharedWaveSnapshotCleanupWorker.DeleteIntentStep ||
                     x.Step == NativeSharedWaveSnapshotCleanupWorker.ExplicitlyRejectedStep ||
                     x.Step == NativeSharedWaveSnapshotCleanupWorker.DeletedStep))
                .OrderByDescending(x => x.Id).Select(x => x.Step)
                .FirstOrDefaultAsync(ct);
            if (latest != NativeSharedWaveSnapshotCleanupWorker.DeleteIntentStep)
                return false;
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
        throw new TimeoutException(
            "Original ONTAP wave snapshot DELETE has an unresolved exact operation; final verification is paused for recovery.");
    }

    private static void VerifyAlternativeConfiguration(MigrationQueueItem item, Disk[] disks,
        NativeQcow2MigrationExecutionFlow.Completed returned, SftpClient sftp, SshClient ssh, CancellationToken ct)
    {
        var expected = new List<NativeQcow2AttemptJournalInspector.DiskInspection>();
        for (int i = 0; i < disks.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            string path = returned.ClonedDisks?.Raw?.Disks[i].PublishedPath ??
                $"/mnt/pve/{disks[i].Storage}/images/{item.VmId}/vm-{item.VmId}-disk-{disks[i].Index}.vmdk";
            NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, path);
            long bytes = sftp.GetAttributes(path).Size;
            long virtualBytes;
            if (item.OutputDiskModeAtQueue == 0)
            {
                if (string.IsNullOrWhiteSpace(returned.SourceDatastoreRoot))
                    throw new InvalidDataException("Reference import has no independently pinned source root.");
                // The original source and new descriptor were both strictly
                // checked before boot. QEMU can rewrite a CID without leading
                // zeroes. The source reread accepts zero padding and the
                // destination reread follows QEMU's first-NUL terminator.
                NativeQcow2SourceFileIdentityGuard.VerifiedSource source;
                try
                {
                    source = NativeQcow2SourceFileIdentityGuard.Verify(sftp, ssh,
                        returned.SourceDatastoreRoot, disks[i].Source,
                        allowPostBootQemuCid: true);
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException(
                        $"Final reference-VMDK source metadata failed for disk {i}: {ex.Message}", ex);
                }
                VmdkDescriptorMetadataReader.Descriptor descriptor;
                try
                {
                    descriptor = VmdkDescriptorMetadataReader.Parse(
                        NativeMigrationMetadata.ReadDestinationVmdkDescriptor(sftp, ssh, path),
                        allowUnpaddedQemuCid: true, requireExplicitFlatOffset: true);
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException(
                        $"Final destination VMDK descriptor failed for disk {i}: {ex.Message}", ex);
                }
                if (descriptor.Extents.Count != 1 || descriptor.Extents[0].Type != "FLAT" ||
                    descriptor.Extents[0].File != disks[i].Source[..^5] + "-flat.vmdk" ||
                    descriptor.Extents[0].FlatOffsetSectors != 0 || descriptor.VirtualBytes != source.VirtualBytes ||
                    !string.Equals(descriptor.CreateType, "monolithicFlat", StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrWhiteSpace(descriptor.ParentFileNameHint) ||
                    (descriptor.ParentCid is not null && !string.Equals(descriptor.ParentCid, "ffffffff", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Completed reference import points to a different source extent.");
                virtualBytes = source.VirtualBytes;
            }
            else
                virtualBytes = returned.ClonedDisks?.Raw?.Disks[i].VirtualBytes ??
                    throw new InvalidDataException("Completed RAW disk receipt is missing.");
            if (bytes <= 0) throw new InvalidDataException("Completed native disk is empty.");
            expected.Add(new(i, Path.GetFileName(path), true, bytes, bytes, path,
                disks[i].Bus, disks[i].Index, virtualBytes));
        }
        string config = NativeMigrationMetadata.ReadVmConfiguration(sftp, item.VmId!.Value);
        var problems = NativeQcow2ProxmoxConfigurationReconciler.FindProblems(config, item.VmId.Value, expected,
                returned.LegacyWindowsBoot)
            .Concat(NativeQcow2ProxmoxConfigurationReconciler.FindBootHardwareProblems(config, item, disks[0].Storage));
        if (problems.Any()) throw new InvalidDataException("Completed native VM configuration differs from frozen disk/hardware settings.");
        var nics = JsonSerializer.Deserialize<List<NativeQcow2ProxmoxVmCreator.Nic>>(item.NicsJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidDataException("Queued NICs missing.");
        NativeQcow2ProxmoxConfigurationReconciler.RequireExpectedNicLines(config,
            NativeQcow2ProxmoxVmCreator.BuildNicLines(nics),
            "Completed native guest NIC mapping changed.");
    }

    private static void RequireAttachment(string[] lines, Disk disk, string path, int vmid)
    {
        string slot = (disk.Bus ?? "sata").ToLowerInvariant() + (disk.Index ?? 0);
        string reference = $"{disk.Storage}:{vmid}/{Path.GetFileName(path)}";
        if (!lines.Any(x => x.StartsWith(slot + ": " + reference + ",", StringComparison.Ordinal)))
            throw new InvalidDataException("Completed native VM disk attachment changed.");
    }

    private async Task RetireAsync(MigrationQueueItem item, NativeMigrationAttemptClaimService.Claim claim,
        NativeQcow2DatabaseRunLeaseService.Lease batch, TerminalProof proof,
        NativeOntapCutoverSnapshotService.SnapshotReceipt? snapshot, CancellationToken ct,
        NativeSharedSnapshotSource? sharedSource = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await NativeParallelOwnership.RequireBatchAsync(db, batch, ct);
        var current = await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == item.Id, ct);
        await NativeParallelOwnership.ReadPlanAsync(db, current, batch, ct);
        string owner = NativeParallelOwnership.Owner(claim.Token);
        string mode = current.OsType == "l26" ? "NativeLinux" : "NativeWindows";
        if (proof.QueueId != item.Id || proof.Attempt != claim.Token || proof.BatchTag != MigrationDistributedStopWatcher.LeaseTag(batch.Token) ||
            proof.QueueSha256 != NativeVmdkQueueReceipt.Fingerprint(current) || current.Status != item.Status ||
            current.Status is not ("Done" or GuestPrepHaCompletion.PendingStatus) ||
            DateTime.UtcNow - proof.VerifiedUtc > TimeSpan.FromSeconds(60) ||
            !await NativeParallelOwnership.OwnsAsync(db, item.Id, claim.Token, batch.Token, mode, owner, ct) ||
            await db.Set<MigrationQueueLog>().AnyAsync(x => x.ItemId == item.Id &&
                (x.Step == "NativeFailure" || x.Step == NativeParallelOwnership.RetiredStep ||
                 x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep), ct))
            throw new InvalidOperationException("Native terminal evidence, ownership or stop state changed before retirement.");
        if (snapshot is not null)
        {
            string payload = JsonSerializer.Serialize(snapshot);
            var cleanup = await db.Set<MigrationQueueLog>().AsNoTracking().Where(x => x.ItemId == item.Id &&
                (x.Step == NativeOntapSnapshotCleanupWorker.PendingStep ||
                 x.Step == NativeOntapSnapshotCleanupWorker.Qcow2ReadyStep)).ToListAsync(ct);
            if (sharedSource is null)
            {
                if (snapshot.VolumeUuid == Guid.Empty || snapshot.SnapshotUuid == Guid.Empty ||
                    snapshot.Name != $"bareprox-cutover-{claim.TargetVmId}-{claim.Token:N}" ||
                    cleanup.Count != 2 || cleanup.Select(x => x.Step).Distinct().Count() != 2 ||
                    cleanup.Any(x => x.Level != "Info" || x.DataJson != payload || x.Utc > proof.VerifiedUtc))
                    throw new InvalidDataException("Native final snapshot lacks exact complete cleanup enrollment; retain ownership.");
            }
            else
            {
                // Shared ONTAP snapshots have a separate immutable group
                // receipt. Never require or accept old per-VM DELETE cleanup
                // intents for a snapshot used by other native VM attempts.
                if (snapshot.VolumeUuid == Guid.Empty || snapshot.SnapshotUuid == Guid.Empty ||
                    !sharedSource.Matches(item.Id, snapshot) ||
                    cleanup.Count != 0 ||
                    await db.Set<MigrationQueueLog>().AsNoTracking().CountAsync(x =>
                        x.ItemId == item.Id &&
                        x.Step == NativeSharedCutoverWaveJournal.SnapshotStep &&
                        x.Level == "Info", ct) != 1)
                    throw new InvalidDataException("Shared ONTAP snapshot is not durably owned by the original wave.");
            }
        }
        // An exact source/target claim, execution owner and cutover slot are
        // removed together, or transaction disposal restores all three.
        if (current.Status == GuestPrepHaCompletion.PendingStatus)
        {
            if (await db.Set<MigrationQueueItem>().Where(x => x.Id == item.Id && x.Status == GuestPrepHaCompletion.PendingStatus)
                .ExecuteUpdateAsync(up => up.SetProperty(x => x.Status, "Done"), ct) != 1)
                throw new InvalidOperationException("Parallel completion state changed before Done.");
        }
        // The inner Windows/Linux handoff can persist a provisional Done
        // state after guest boot, before THIS independent destination VMDK,
        // configuration, source-power and claim-retirement verification.
        // Never emit Finished there: journal it only in this transaction,
        // which is rolled back unless every exact worker lease is retired.
        bool alreadyFinished = await db.Set<MigrationQueueLog>().AnyAsync(
            x => x.ItemId == item.Id && x.Step == "Finished", ct);
        if (!alreadyFinished)
        {
            bool warning = await db.Set<MigrationQueueLog>().AnyAsync(
                x => x.ItemId == item.Id && x.Level == "Warning" &&
                    !NativeVerificationTimeoutPause.TimeoutActivitySteps.Contains(x.Step), ct);
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                ItemId = item.Id, ServerName = item.Name,
                Utc = DateTime.UtcNow, Step = "Finished", Level = warning ? "Warning" : "Info",
                Message = warning ? "Migration completed with warnings; review migration logs." : "Migration completed successfully."
            });
        }
        int slots = await db.Set<MigrationNativeCutoverLease>().Where(x => x.QueueItemId == item.Id &&
            x.AttemptToken == claim.Token && x.BatchRunLeaseToken == batch.Token && x.Owner == owner &&
            x.TargetVmId == claim.TargetVmId && x.ClusterId == item.ClusterIdAtQueue).ExecuteDeleteAsync(ct);
        int workers = await db.Set<MigrationNativeExecutionLease>().Where(x => x.QueueItemId == item.Id &&
            x.AttemptToken == claim.Token && x.RunLeaseToken == batch.Token && x.WorkerOwner == owner &&
            x.Mode == mode).ExecuteDeleteAsync(ct);
        int attempts = await db.Set<MigrationNativeAttemptLease>().Where(x => x.QueueItemId == item.Id &&
            x.Token == claim.Token && x.Owner == batch.Owner && x.State == "Running" &&
            x.SourceBiosUuid == claim.SourceBiosUuid && x.SourceVmxPath == claim.SourceVmxPath &&
            x.TargetVmId == claim.TargetVmId).ExecuteDeleteAsync(ct);
        if (slots != 1 || workers != 1 || attempts != 1)
            throw new InvalidOperationException("Exact native ownership retirement failed; all changes rolled back.");
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = NativeParallelOwnership.RetiredStep, Level = "Info",
            Message = "Native VM worker exited; clone operations and destination rechecked; exact VM ownership retired.",
            DataJson = JsonSerializer.Serialize(proof)
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}


