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
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.OntapNative.Contracts;
using BareProx.Services.Migration.OntapNative.Guards;
using BareProx.Services.Migration.OntapNative.Storage;
using BareProx.Services.Migration.Planning;
using BareProx.Services.Migration.Recovery;
using BareProx.Services.Netapp;
using BareProx.Services.Proxmox.Migration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace BareProx.Services.Migration;

/// <summary>
/// One-shot, fail-closed restore of the original VMware file set from its
/// immutable ONTAP safety snapshot. Never starts VMware, removes a snapshot,
/// copies guest data through SFTP, or automatically replays an uncertain write.
/// Every remote mutation is preceded by a durable queue journal intent.
/// </summary>
internal static class MigrationRevertExecution
{
    private const string Started = "MigrationRevertStarted";
    private const string Finished = "MigrationRevertFinished";
    private const string JournalStep = "MigrationRevertOperation";
    internal const string SplitPreflightStep = "MigrationRevertCloneSplitPreflight";
    private static readonly SemaphoreSlim LocalGate = new(1, 1);

    private sealed record FilePlan(MigrationSourceManifestService.SourceFile File,
        string Staged, string Preserved, string StageRelative);
    internal sealed record Outcome(Guid Attempt, int FileCount, int RemovedCount, int RemovedDirectoryCount, bool RegistrationRequired);

    internal const string QueueLockedMessage =
        "Revert is locked until the migration queue has finished and its execution ownership is released.";

    internal sealed class QueueLockedException() : InvalidOperationException(QueueLockedMessage) { }
    internal sealed class DirectoryMountException(bool snapshot) : IOException(snapshot
        ? "The safety snapshot path is not on the verified NFS export or a matching snapshot submount."
        : "The live recovery path is not on the verified datastore mount.") { }

    internal static bool IsQueueLocked(IMigrationQueueRunner runner, MigrationRunLease? held, bool nativeOwners) =>
        MigrationStoppedJobReleaseService.LocalBusy(runner) ||
        (held is not null && held.Mode != "Revert") || nativeOwners;

    internal static async Task<bool> IsQueueLockedAsync(MigrationDbContext db,
        IMigrationQueueRunner runner, CancellationToken ct)
    {
        if (MigrationStoppedJobReleaseService.LocalBusy(runner)) return true;
        var held = await db.Set<MigrationRunLease>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        return IsQueueLocked(runner, held, await HasNativeOwnersAsync(db, ct));
    }

    private static async Task<bool> HasNativeOwnersAsync(MigrationDbContext db, CancellationToken ct) =>
        await db.Set<MigrationNativeAttemptLease>().AsNoTracking().AnyAsync(ct) ||
        await db.Set<MigrationNativeExecutionLease>().AsNoTracking().AnyAsync(ct) ||
        await db.Set<MigrationNativeCutoverLease>().AsNoTracking().AnyAsync(ct);

    internal static bool IsCandidate(string? status)
    {
        var state = (status ?? "").Trim().ToLowerInvariant();
        return state is "done" or "completed" or "canceled" or "cancelled" or
            "automationcanceled" or "automationcancelled" ||
            state.EndsWith("failed", StringComparison.Ordinal);
    }

    internal static async Task<bool> AlreadyStartedAsync(MigrationDbContext db, int id, CancellationToken ct) =>
        await db.Set<MigrationQueueLog>().AsNoTracking()
            .AnyAsync(x => x.ItemId == id && x.Step == Started, ct);

    internal sealed record VmwareSource(string? VmId, string BiosUuid, string Authority, bool Manual)
    {
        internal bool RegistrationRequired => VmId is null;
    }

    internal static async Task<VmwareSource> ResolveVmwareSourceAsync(
        MigrationDbContext db, MigrationQueueItem queue, MigrationSourceManifestService.Manifest manifest,
        NativeQcow2AuthenticatedVcenterSessionFactory sessions, CancellationToken ct)
    {
        var saved = await GuestPrepPlanStore.ReadHeadAsync(db, queue.Id, ct);
        bool manual = saved?.Mode == "Manual";
        if (manual)
        {
            if (saved is null || queue.NativeQcow2SelectedAtQueue || saved.SourceShutdownAuthorized ||
                saved.QueueFingerprint != GuestPrepPlanStore.QueueFingerprint(queue) ||
                saved.BiosUuid != manifest.SourceBiosUuid || saved.CanonicalVmxPath != manifest.VmxPath ||
                saved.TargetVmId != manifest.TargetVmid)
                throw new InvalidDataException("The saved Manual plan no longer matches the original VMware source.");
        }
        else
        {
            saved = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(db, queue, ct);
            if (saved is null || string.IsNullOrWhiteSpace(saved.VcenterVmId) ||
                saved.BiosUuid != manifest.SourceBiosUuid)
                throw new InvalidDataException("Exact original VMware identity proof is unavailable.");
        }
        await using var session = await sessions.OpenAsync(ct);
        var authority = session.Client.BaseAddress!.GetLeftPart(UriPartial.Authority);
        if (!string.IsNullOrWhiteSpace(saved.VcenterAuthority) &&
            !string.Equals(saved.VcenterAuthority, authority, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The configured vCenter differs from the saved VMware authority.");
        var vmId = await session.ResolveRevertInventoryAsync(manifest.SourceBiosUuid, saved.VcenterVmId, ct);
        if (vmId is not null && !string.IsNullOrWhiteSpace(saved.VcenterVmId) && saved.VcenterVmId != vmId)
            throw new InvalidDataException("vCenter resolved a different VMware VM ID than the saved plan.");
        // Historical Manual plans may not have a saved vCenter authority.
        // Review must expose the live authority and execution must match the
        // operator-confirmed authority, rather than inventing historical proof.
        if (vmId is null && !manual && string.IsNullOrWhiteSpace(saved.VcenterAuthority))
            throw new InvalidDataException("Missing VMware registration requires a saved vCenter authority.");
        return new VmwareSource(vmId, manifest.SourceBiosUuid, authority, manual);
    }

    internal static async Task<Outcome> ExecuteAsync(
        MigrationDbContext db, ApplicationDbContext infra, IMigrationQueueRunner runner,
        IProxmoxMigration proxmox, NativeVmwarePowerGuard vmware,
        NativeQcow2AuthenticatedVcenterSessionFactory sessions, NativeOntapRestClientFactory factory,
        IEncryptionService encryption,
        int queueId, Guid expectedSnapshot, bool recoverPrevious, bool registrationRequired, string? reviewedAuthority, int reviewedStartId, string? actor, ILogger logger,
        CancellationToken ct)
    {
        if (expectedSnapshot == Guid.Empty)
            throw new InvalidDataException("Select and confirm the exact reviewed safety snapshot.");
        // Requests are serialized within this instance. Durable start receipts
        // fence retries, including requests received by another process.
        if (!await LocalGate.WaitAsync(0, ct))
            throw new InvalidOperationException("Another revert is already executing on this server.");
        try
        {
            logger.LogInformation("Revert {QueueId}: checking source ownership, safety snapshot and NFS staging paths.", queueId);
            var queue = await db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == queueId, ct)
                ?? throw new InvalidDataException("The original migration entry no longer exists.");
            if (!IsCandidate(queue.Status))
                throw new InvalidOperationException("Revert requires a Done, Failed, or Canceled migration.");
            var receipts = await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId && x.Step == MigrationSourceManifestService.Step)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct);
            if (receipts.Length != 1)
                throw new InvalidDataException("Exactly one complete source manifest is required.");
            var manifest = MigrationRevertManifest.Read(queue, receipts[0]);
            if (manifest.SnapshotUuid != expectedSnapshot ||
                queue.SelectedNetappVolumeIdAtQueue is not > 0)
                throw new InvalidDataException("The reviewed safety snapshot or selected storage changed.");
            if (!recoverPrevious)
                await CheckOwnershipAsync(db, runner, ct);
            else if (await IsQueueLockedAsync(db, runner, ct))
                throw new QueueLockedException();

            var selected = await infra.SelectedNetappVolumes.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == queue.SelectedNetappVolumeIdAtQueue, ct);
            if (selected is null || selected.Disabled == true ||
                selected.NetappControllerId != manifest.NetappControllerId ||
                !Guid.TryParse(selected.Uuid, out Guid liveVolume) ||
                liveVolume != manifest.VolumeUuid)
                throw new InvalidDataException("The original ONTAP volume mapping changed.");
            var controller = await infra.NetappControllers.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == manifest.NetappControllerId, ct)
                ?? throw new InvalidDataException("The original ONTAP controller is unavailable.");
            using var ontap = factory.Create(controller);
            await RequireFlexVolAsync(ontap, manifest.VolumeUuid, ct);
            await CheckSnapshotAsync(ontap, manifest, ct);
            var history = await MigrationRevertPriorAttempt.ReadHistoryAsync(db, queueId, manifest, ct);
            if (history.LatestStartId != reviewedStartId)
                throw new InvalidOperationException("Revert history changed since Review. Review and confirm again.");
            Guid? prior = recoverPrevious
                ? await MigrationRevertPriorAttempt.VerifyStageOnlyAsync(db, queue, manifest, ontap, ct)
                : null;
            if (recoverPrevious && prior is null)
                throw new InvalidOperationException("No previous stage-only Revert is eligible for supervised restart.");
            if (!recoverPrevious && history.HasUnresolvedAttempt)
                throw new InvalidOperationException("An unresolved Revert still exists; open Review to inspect its recovery status.");
            await CheckOwnershipAsync(db, runner, ct, prior);

            var target = await MigrationQueuedTargetResolver.ReadAsync(db, queue, ct);
            var host = await infra.ProxmoxHosts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == target.ProxmoxHostId && x.ClusterId == target.ClusterId, ct);
            if (host is null || target.ClusterId != manifest.ClusterId ||
                target.ProxmoxHostId != manifest.ProxmoxHostId ||
                !string.Equals(host.Hostname, manifest.ProxmoxNode, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(host.HostAddress) || queue.VmId is not >= 100)
                throw new InvalidDataException("Original target cluster/node evidence changed.");
            var sourceVm = await ResolveVmwareSourceAsync(db, queue, manifest, sessions, ct);
            if (sourceVm.RegistrationRequired != registrationRequired ||
                (registrationRequired && !string.Equals(sourceVm.Authority, reviewedAuthority, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("VMware registration or vCenter authority changed since Review. Review and confirm again.");

            Guid? activeRevertLease = prior;
            async Task CheckWritersAsync(CancellationToken token)
            {
                await RequireFlexVolAsync(ontap, manifest.VolumeUuid, token);
                await CheckOwnershipAsync(db, runner, token, activeRevertLease);
                if (!await proxmox.IsVmidAbsentAsync(host.Hostname, queue.VmId.Value, token,
                    expectedClusterId: target.ClusterId))
                    throw new InvalidOperationException("Target VMID exists on Proxmox; revert stopped.");
                if (sourceVm.VmId is string registered)
                    await vmware.AssertPoweredOffAsync(registered, sourceVm.BiosUuid, sourceVm.Authority, token);
                else
                {
                    await using var session = await sessions.OpenAsync(token);
                    if (!string.Equals(session.Client.BaseAddress!.GetLeftPart(UriPartial.Authority),
                        sourceVm.Authority, StringComparison.OrdinalIgnoreCase) ||
                        await session.ResolveRevertInventoryAsync(sourceVm.BiosUuid, null, token) is not null)
                        throw new InvalidOperationException("VMware registration or authority changed during Revert.");
                }
            }
            await CheckWritersAsync(ct);

            // Wait before opening NFS connections or claiming a durable Revert attempt.
            // A previous staging-only attempt keeps its lease until the new attempt starts.
            async Task RecordSplitPreflightAsync(string message, CancellationToken token)
            {
                var entry = db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                    Level = "Info", Step = SplitPreflightStep, Message = message
                });
                await db.SaveChangesAsync(token);
                entry.State = EntityState.Detached;
                logger.LogInformation("Revert {QueueId}: {Progress}", queueId, message);
            }

            int? lastPendingSplits = null;
            bool waitedForSplits = await NativeOntapSnapshotSplitWait.WaitForClearAsync(
                ontap, manifest.VolumeUuid, async (pending, _, eta, token) =>
                {
                    if (lastPendingSplits == pending)
                        return;
                    await RecordSplitPreflightAsync(
                        $"Waiting for ONTAP file-clone splits on the Revert volume ({pending} pending). " +
                        NativeOntapSnapshotSplitWait.EtaLabel(eta), token);
                    lastPendingSplits = pending;
                }, ct);
            if (waitedForSplits)
                await RecordSplitPreflightAsync(
                    "ONTAP file-clone splits finished. Checking the staging paths and source ownership.", ct);

            var cluster = await infra.ProxmoxClusters.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == target.ClusterId, ct)
                ?? throw new InvalidDataException("Original Proxmox cluster is missing.");
            string sshUser = BareProx.Services.ProxmoxSshAccess.Username(cluster);
            string sshPassword = encryption.Decrypt(cluster.PasswordHash);
            if (string.IsNullOrWhiteSpace(sshUser) || (!cluster.UseSshKey && string.IsNullOrEmpty(sshPassword)))
                throw new InvalidDataException("Proxmox NFS access credentials are unavailable.");
            using var ssh = new BareProx.Services.ProxmoxSshClient(host, cluster, encryption);
            ssh.ConnectionInfo.Timeout = TimeSpan.FromSeconds(20);
            await ssh.ConnectAsync(ct);
            using (var cmd = ssh.CreateCommand(host.Hostname.Contains('.') ? "/bin/hostname -f" : "/bin/hostname -s"))
            {
                cmd.CommandTimeout = TimeSpan.FromSeconds(20);
                if (!string.Equals(cmd.Execute().Trim(), host.Hostname, StringComparison.OrdinalIgnoreCase) ||
                    cmd.ExitStatus != 0)
                    throw new InvalidDataException("Connected Proxmox node identity does not match the manifest.");
            }
            using var sftp = new BareProx.Services.ProxmoxSftpClient(host, cluster, encryption);
            sftp.ConnectionInfo.Timeout = TimeSpan.FromSeconds(20);
            sftp.OperationTimeout = TimeSpan.FromSeconds(30);
            await sftp.ConnectAsync(ct);
            string mountInfo = ProxmoxMountInfoFetcher.ReadFromConnectedProxmox(ssh);
            var mounts = ProxmoxNfsMountEvidenceReader.Parse(mountInfo);
            var mount = ProxmoxNfsMountEvidenceReader.ResolveMount(mounts, queue.VmxPath);
            var mapping = await OntapNfsMountDiscovery.DiscoverAsync(ontap, manifest.OntapClusterUuid,
                manifest.VolumeUuid, mountInfo, queue.VmxPath, queue.VmxPath, ct);

            void VerifyManualOriginalVmx()
            {
                if (!sourceVm.Manual && !sourceVm.RegistrationRequired) return;
                if (sourceVm.RegistrationRequired && !sftp.Exists(manifest.VmxPath)) return;
                NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, manifest.VmxPath);
                var currentVmx = NativeMigrationMetadata.ReadText(sftp, ssh, manifest.VmxPath);
                MigrationRevertManifest.RequireVmxBiosUuid(currentVmx, sourceVm.BiosUuid);
            }
            VerifyManualOriginalVmx();

            // Missing parents are verified against the snapshot before being
            // created individually under the durable recovery lease.
            string snapshotRoot = mount.MountPoint + "/.snapshot/" + manifest.SnapshotName;
            string SnapshotAbsolute(string source) =>
                snapshotRoot + source[mount.MountPoint.Length..];
            var files = manifest.Files.Where(f => f.Kind == "File" && !MigrationRevertManifest.IsRuntimeFile(f))
                .OrderBy(f => f.SourcePath == queue.VmxPath ? 1 : 0)
                .ThenBy(f => f.SourcePath, StringComparer.Ordinal).ToArray();
            if (files.Length == 0)
                throw new InvalidDataException("No non-runtime source files were certified.");
            // The per-attempt suffix is never reused, even across VM restores.
            Guid attempt = Guid.NewGuid();
            string suffix = ".bareprox-revert-" + queueId + "-" + attempt.ToString("N");
            var planFiles = new List<FilePlan>(files.Length);
            var missingDirectories = new HashSet<string>(StringComparer.Ordinal);
            string Parent(string path) => path[..path.LastIndexOf('/')];
            string Quote(string path) => "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
            // Linux NFS can instantiate a separate mount when entering an
            // ONTAP .snapshot directory. Such a mount is valid for reads only,
            // and must resolve to the corresponding path on the verified LIF
            // and export. Never permit a nested mount at a live write path.
            void RequirePathMount(string path, bool snapshot)
            {
                using var cmd = ssh.CreateCommand("findmnt --json --target " + Quote(path) + " --output TARGET");
                cmd.CommandTimeout = TimeSpan.FromSeconds(15);
                var json = cmd.Execute();
                if (cmd.ExitStatus != 0)
                    throw new DirectoryMountException(snapshot);
                using var mountsDoc = JsonDocument.Parse(json);
                var filesystems = mountsDoc.RootElement.GetProperty("filesystems");
                if (filesystems.GetArrayLength() != 1)
                    throw new DirectoryMountException(snapshot);
                var target = filesystems[0].GetProperty("target").GetString();
                if (string.IsNullOrEmpty(target) ||
                    (target != path && !path.StartsWith(target + "/", StringComparison.Ordinal)))
                    throw new DirectoryMountException(snapshot);
                string snapshotContainer = mount.MountPoint + "/.snapshot";
                bool snapshotSubmount = snapshot && (target == snapshotContainer ||
                    target == snapshotRoot || target.StartsWith(snapshotRoot + "/", StringComparison.Ordinal));
                if (target != mount.MountPoint && !snapshotSubmount)
                {
                    logger.LogWarning("Revert {QueueId}: unexpected mount target {MountTarget} for {RecoveryPath}; expected datastore {DatastoreMount}.",
                        queueId, target, path, mount.MountPoint);
                    throw new DirectoryMountException(snapshot);
                }
                var currentMounts = ProxmoxNfsMountEvidenceReader.Parse(
                    ProxmoxMountInfoFetcher.ReadFromConnectedProxmox(ssh));
                var exact = currentMounts.Where(x => x.MountPoint == target).ToArray();
                string expectedExport = target == mount.MountPoint ? mount.ExportPath :
                    mount.ExportPath.TrimEnd('/') + target[mount.MountPoint.Length..];
                if (exact.Length != 1 ||
                    !string.Equals(exact[0].NfsServer, mount.NfsServer, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(exact[0].ExportPath.TrimEnd('/'), expectedExport.TrimEnd('/'), StringComparison.Ordinal) ||
                    exact[0].Protocol != mount.Protocol)
                {
                    logger.LogWarning("Revert {QueueId}: NFS mount evidence differs for {MountTarget}; expected export {ExpectedExport}, observed {ObservedExport}.",
                        queueId, target, expectedExport, exact.Length == 1 ? exact[0].ExportPath : "(missing or ambiguous)");
                    throw new DirectoryMountException(snapshot);
                }
            }
            void RequireDirectory(string path)
            {
                NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, path);
                if (!sftp.GetAttributes(path).IsDirectory)
                    throw new InvalidDataException("Recovery parent is not a directory.");
                RequirePathMount(path, snapshot: false);
            }
            void RequireSnapshotPath(string path, bool directory)
            {
                if (path != snapshotRoot && !path.StartsWith(snapshotRoot + "/", StringComparison.Ordinal))
                    throw new InvalidDataException("Recovery read is outside the exact safety snapshot.");
                NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, path);
                var attrs = sftp.GetAttributes(path);
                if (directory ? !attrs.IsDirectory : !attrs.IsRegularFile)
                    throw new InvalidDataException("Snapshot recovery path has an unexpected type.");
                RequirePathMount(path, snapshot: true);
            }
            bool IsAbsent(string path)
            {
                // A permission failure must not masquerade as absence.
                using var cmd = ssh.CreateCommand("test -r " + Quote(Parent(path)) + " && test -x " +
                    Quote(Parent(path)) + " || exit 1; if test -e " + Quote(path) + " || test -L " +
                    Quote(path) + "; then printf present; else printf absent; fi");
                cmd.CommandTimeout = TimeSpan.FromSeconds(15);
                var result = cmd.Execute().Trim();
                if (cmd.ExitStatus != 0 || result is not ("present" or "absent"))
                    throw new IOException("Unable to verify recovery path.");
                return result == "absent";
            }
            RequireDirectory(mount.MountPoint);
            // Verify the actual VMX content BEFORE creating any directory or cloning.
            RequireSnapshotPath(SnapshotAbsolute(manifest.VmxPath), directory: false);
            var snapshotVmx = NativeMigrationMetadata.ReadText(sftp, ssh, SnapshotAbsolute(manifest.VmxPath));
            if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotVmx))) != manifest.VmxSha256)
                throw new InvalidDataException("Snapshot VMX differs from the sealed manifest.");
            void PlanParent(string path)
            {
                if (path == mount.MountPoint) return;
                if (!path.StartsWith(mount.MountPoint + "/", StringComparison.Ordinal))
                    throw new InvalidDataException("Recovery directory is outside the verified datastore.");
                ProxmoxNfsMountEvidenceReader.RequireSourceDiskOnSameMount(mounts, mount, path);
                PlanParent(Parent(path));
                if (!missingDirectories.Contains(Parent(path)) && !IsAbsent(path))
                {
                    RequireDirectory(path);
                    return;
                }
                RequireSnapshotPath(SnapshotAbsolute(path), directory: true);
                missingDirectories.Add(path);
            }
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                ProxmoxNfsMountEvidenceReader.RequireSourceDiskOnSameMount(mounts, mount, file.SourcePath);
                if (mapping.MapSourceFile(file.SourcePath) != file.VolumeRelativePath ||
                    !file.SourcePath.StartsWith(mount.MountPoint + "/", StringComparison.Ordinal))
                    throw new InvalidDataException("Source file no longer maps to the original NFS/ONTAP volume.");
                string sourceSnapshot = SnapshotAbsolute(file.SourcePath);
                RequireSnapshotPath(sourceSnapshot, directory: false);
                var snapshotAttrs = sftp.GetAttributes(sourceSnapshot);
                if (!snapshotAttrs.IsRegularFile || snapshotAttrs.Size != file.Bytes)
                    throw new InvalidDataException("Snapshot source file type or length differs from the sealed manifest.");
                string stage = file.SourcePath + suffix + ".staged";
                string preserved = file.SourcePath + suffix + ".original";
                if (stage.Length > 4096 || preserved.Length > 4096 ||
                    stage[(stage.LastIndexOf('/') + 1)..].Length > 255 ||
                    preserved[(preserved.LastIndexOf('/') + 1)..].Length > 255 ||
                    sftp.Exists(stage) || sftp.Exists(preserved))
                    throw new InvalidDataException("A reserved staging/preservation path is unavailable.");
                PlanParent(Parent(stage));
                if (sftp.Exists(file.SourcePath))
                {
                    NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, file.SourcePath);
                    if (!sftp.GetAttributes(file.SourcePath).IsRegularFile)
                        throw new InvalidDataException("An existing original is not a regular file.");
                }
                string stageRelative = file.VolumeRelativePath + suffix + ".staged";
                if (!string.Equals(mapping.MapDestinationFile(stage), stageRelative,
                    StringComparison.Ordinal))
                    throw new InvalidDataException(
                        "Revert staging file maps to a different ONTAP volume-relative path.");
                planFiles.Add(new FilePlan(file, stage, preserved, stageRelative));
            }
            // Sweep only the dedicated, fully inventoried VM folder. Never
            // sweep a datastore root or the parents of external attached disks.
            string vmDirectory = Parent(manifest.VmxPath);
            if (vmDirectory == mount.MountPoint)
                throw new InvalidDataException("Revert cleanup requires a dedicated VM directory.");
            bool InsideVmDirectory(string path) => path.StartsWith(vmDirectory + "/", StringComparison.Ordinal);
            var requiredFiles = files.Select(f => f.SourcePath).ToHashSet(StringComparer.Ordinal);
            var requiredDirectories = new HashSet<string>(StringComparer.Ordinal) { vmDirectory };
            foreach (var file in requiredFiles.Where(InsideVmDirectory))
                for (string parent = Parent(file); parent != vmDirectory; parent = Parent(parent))
                    requiredDirectories.Add(parent);
            if (manifest.Files.Any(f => f.Kind == "File" && InsideVmDirectory(f.SourcePath) &&
                f.SourcePath.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase) && f.SourcePath != manifest.VmxPath))
                throw new InvalidDataException("Snapshot VM folder contains another VMware configuration.");

            (Dictionary<string, (long Bytes, DateTime Modified)> Files, HashSet<string> Directories) ReadVmDirectory()
            {
                var liveFiles = new Dictionary<string, (long Bytes, DateTime Modified)>(StringComparer.Ordinal);
                var liveDirectories = new HashSet<string>(StringComparer.Ordinal);
                void Walk(string directory, int depth)
                {
                    ct.ThrowIfCancellationRequested();
                    if (depth > 32) throw new InvalidDataException("Revert cleanup directory nesting exceeds its limit.");
                    RequireDirectory(directory);
                    foreach (var entry in sftp.ListDirectory(directory))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (entry.Name is "." or ".." or ".snapshot") continue;
                        if (liveFiles.Count + liveDirectories.Count >= 20000 ||
                            string.IsNullOrWhiteSpace(entry.Name) || entry.Name.Contains('/') ||
                            entry.Name.Contains('\\') || entry.Name.Any(char.IsControl))
                            throw new InvalidDataException("Invalid or excessive Revert cleanup inventory.");
                        string path = directory + "/" + entry.Name;
                        if (entry.IsSymbolicLink || (!entry.IsDirectory && !entry.IsRegularFile))
                            throw new InvalidDataException("Revert cleanup refuses symbolic links and special files.");
                        if (entry.Name.StartsWith(".lck-", StringComparison.OrdinalIgnoreCase) ||
                            entry.Name.EndsWith(".lck", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("VMware lock artifacts require operator review before Revert.");
                        if (entry.IsDirectory)
                        {
                            if (!liveDirectories.Add(path)) throw new InvalidDataException("Duplicate directory.");
                            Walk(path, depth + 1);
                        }
                        else
                        {
                            if (entry.Name.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase) && path != manifest.VmxPath)
                                throw new InvalidDataException("Live VM folder contains another VMware configuration.");
                            NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, path);
                            var attrs = sftp.GetAttributes(path);
                            if (!attrs.IsRegularFile) throw new InvalidDataException("Cleanup inventory file changed.");
                            liveFiles.Add(path, (attrs.Size, attrs.LastWriteTimeUtc));
                        }
                    }
                }
                Walk(vmDirectory, 0);
                return (liveFiles, liveDirectories);
            }

            var originalFolder = missingDirectories.Contains(vmDirectory)
                ? (Files: new Dictionary<string, (long Bytes, DateTime Modified)>(StringComparer.Ordinal),
                    Directories: new HashSet<string>(StringComparer.Ordinal))
                : ReadVmDirectory();
            var cleanupFiles = originalFolder.Files.Where(x => !requiredFiles.Contains(x.Key))
                .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
            var cleanupDirectories = originalFolder.Directories.Where(p => !requiredDirectories.Contains(p))
                .ToHashSet(StringComparer.Ordinal);

            // Earlier staging-only attempts were independently verified terminal.
            // For external disks remove only their exact old staging names.
            if (prior.HasValue)
            {
                var priorStarts = await db.Set<MigrationQueueLog>().AsNoTracking()
                    .Where(x => x.ItemId == queueId && x.Step == Started && x.Id > history.CompletedThroughId)
                    .OrderBy(x => x.Id).Select(x => x.DataJson).ToArrayAsync(ct);
                foreach (var receipt in priorStarts)
                {
                    using var document = JsonDocument.Parse(receipt ?? "");
                    var priorAttempt = document.RootElement.GetProperty("Attempt").GetGuid();
                    foreach (var file in planFiles.Where(f => !InsideVmDirectory(f.File.SourcePath)))
                    {
                        string oldStage = file.File.SourcePath + ".bareprox-revert-" + queueId + "-" +
                            priorAttempt.ToString("N") + ".staged";
                        if (missingDirectories.Contains(Parent(oldStage)) || IsAbsent(oldStage)) continue;
                        RequireDirectory(Parent(oldStage));
                        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, oldStage);
                        var attrs = sftp.GetAttributes(oldStage);
                        if (!attrs.IsRegularFile) throw new InvalidDataException("Old staging path is not a regular file.");
                        cleanupFiles.Add(oldStage, (attrs.Size, attrs.LastWriteTimeUtc));
                    }
                }
            }
            await CheckSnapshotAsync(ontap, manifest, ct);
            await CheckWritersAsync(ct);
            var splitStatus = await NativeOntapSnapshotSplitWait.ReadStatusAsync(ontap, manifest.VolumeUuid, ct);
            if (splitStatus.PendingSplits != 0)
                throw new InvalidOperationException(
                    $"ONTAP reported {splitStatus.PendingSplits} new pending file-clone split(s) during Revert preflight. " +
                    "Open Revert review and confirm again to wait for them.");
            // One-way durable intent is created before the FIRST external
            // mutation. Never automatically restart after any outcome.
            // Gate queue admission in this process while atomically claiming
            // the existing singleton database lease. Unknown recovery states
            // retain that lease; stopped-job reconciliation cannot release
            // the new Revert mode without independent operator recovery.
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await CheckOwnershipAsync(db, runner, ct, prior);
                var current = await db.Set<MigrationQueueItem>().AsNoTracking()
                    .SingleAsync(x => x.Id == queueId, ct);
                var currentHistory = await MigrationRevertPriorAttempt.ReadHistoryAsync(db, queueId, manifest, ct);
                if (currentHistory != history)
                    throw new InvalidOperationException("Revert history changed during preflight; reopen Review.");
                if (NativeVmdkQueueReceipt.Fingerprint(queue) != NativeVmdkQueueReceipt.Fingerprint(current) ||
                    current.Status != queue.Status ||
                    await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == queueId &&
                        (x.Step == MigrationSafetySnapshotRemoval.DeferredRevertRemovalStep ||
                         x.Step == MigrationQueueRemovalService.DeferredUntilSnapshotCleanupStep), ct) ||
                    (prior is null && currentHistory.HasUnresolvedAttempt))
                    throw new InvalidOperationException("This VM changed or has an unresolved Revert attempt; manual inspection required.");
                if (prior is Guid previous)
                {
                    int changed = await db.Set<MigrationRunLease>()
                        .Where(x => x.Id == 1 && x.Token == previous &&
                            x.Mode == "Revert" && x.Owner == "revert-" + previous.ToString("N"))
                        .ExecuteUpdateAsync(update => update
                            .SetProperty(x => x.Token, attempt)
                            .SetProperty(x => x.Owner, "revert-" + attempt.ToString("N"))
                            .SetProperty(x => x.AcquiredUtc, DateTime.UtcNow), ct);
                    if (changed != 1)
                        throw new InvalidOperationException("Previous Revert ownership changed during safe restart.");
                    db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                    {
                        ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                        Step = "MigrationRevertStageRetry", Level = "Warning",
                        Message = "Prior staging-only Revert was checked against terminal ONTAP jobs. Starting a new isolated clone attempt; old staged files retained until verified cleanup.",
                        DataJson = JsonSerializer.Serialize(new { PreviousAttempt = previous, Attempt = attempt })
                    });
                }
                else
                {
                    db.Set<MigrationRunLease>().Add(new MigrationRunLease
                    {
                        Id = 1, Token = attempt, Mode = "Revert",
                        Owner = "revert-" + attempt.ToString("N"), AcquiredUtc = DateTime.UtcNow
                    });
                }
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                    Level = "Warning", Step = Started,
                    Message = "Revert requested: safety snapshot clones and source preservation will run under an exclusive migration lease.",
                    DataJson = JsonSerializer.Serialize(new { Attempt = attempt, Actor = actor, manifest.SnapshotUuid,
                        manifest.VolumeUuid, manifest.QueueSha256, Files = files.Length, RegistrationRequired = sourceVm.RegistrationRequired,
                        VcenterAuthority = sourceVm.Authority })
                });
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                activeRevertLease = attempt;
            }
            finally { MigrationQueueControlGate.Sync.Release(); }

            async Task RecordAsync(string operation, string? path, string message, string level = "Info", Guid? job = null)
            {
                db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                    Level = level, Step = JournalStep, Message = message,
                    DataJson = JsonSerializer.Serialize(new { Attempt = attempt, Operation = operation, Path = path, Job = job })
                });
                // Cancellation MUST NOT erase the one-way operation intent.
                await db.SaveChangesAsync(CancellationToken.None);
                // Thousands of file receipts must not remain tracked for the
                // entire multi-file restore and slow down later DB writes.
                db.ChangeTracker.Clear();
                if (level == "Info")
                    logger.LogDebug("Revert {QueueId}: {Progress} File: {Path}", queueId, message, path);
            }

            try
            {
                foreach (var directory in missingDirectories.OrderBy(p => p.Count(ch => ch == '/')).ThenBy(p => p, StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    await CheckSnapshotAsync(ontap, manifest, ct);
                    await CheckWritersAsync(ct);
                    RequireDirectory(Parent(directory));
                    RequireSnapshotPath(SnapshotAbsolute(directory), directory: true);
                    if (!IsAbsent(directory))
                        throw new InvalidOperationException("A missing recovery directory appeared after preflight.");
                    await RecordAsync("DirectoryIntent", directory, "Creating verified missing VMware directory.");
                    sftp.CreateDirectory(directory);
                    RequireDirectory(directory);
                    await RecordAsync("DirectoryCreated", directory, "Missing VMware directory recreated and verified.");
                }
                logger.LogInformation("Revert {QueueId}: staging {FileCount} files from the ONTAP snapshot.",
                    queueId, planFiles.Count);
                // Submit every clone without waiting for its ONTAP job.
                // POSTs remain ordered so the durable intent and accepted-job
                // receipts are never written concurrently through this DbContext.
                var submitted = new List<(FilePlan File, Guid? Job)>(planFiles.Count);
                foreach (var file in planFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    int fileNumber = submitted.Count + 1;
                    RequireDirectory(Parent(file.Staged));
                    if (!IsAbsent(file.Staged) || !IsAbsent(file.Preserved))
                        throw new InvalidOperationException("A reserved recovery file appeared after preflight.");
                    await RecordAsync("CloneIntent", file.File.SourcePath,
                        $"Submitting ONTAP snapshot file clone {fileNumber}/{planFiles.Count}.");
                    var cloneJob = await NetappFileClone.SubmitWholeFileAsync(ontap, manifest.VolumeUuid,
                        file.File.SnapshotRelativePath, file.StageRelative,
                        accepted => RecordAsync("CloneAccepted", file.File.SourcePath,
                            "ONTAP accepted the full-file clone as job " + accepted.ToString("D") + ".",
                            job: accepted), ct);
                    submitted.Add((file, cloneJob));
                }

                // All requests have been issued. Observe accepted jobs without
                // holding up submission of later files. Bound concurrent REST
                // reads and do not touch the DbContext or SSH/SFTP in these tasks.
                using (var readers = new SemaphoreSlim(8, 8))
                using (var verification = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var checks = submitted.Select(async (entry, index) =>
                    {
                        if (entry.Job is not Guid job) return;
                        await readers.WaitAsync(verification.Token);
                        try
                        {
                            await NetappFileClone.WaitForWholeFileCloneAsync(ontap, job, verification.Token,
                                (jobId, state, elapsed) => logger.LogDebug(
                                    "Revert {QueueId}: waiting for ONTAP clone {FileNumber}/{FileCount}; job {JobId}, state {State}, elapsed {ElapsedSeconds:F0}s.",
                                    queueId, index + 1, planFiles.Count, jobId, state, elapsed.TotalSeconds));
                        }
                        catch
                        {
                            // Stop only our read-only observers, never cancel
                            // remote jobs or replay a POST. Retain the lease.
                            verification.Cancel();
                            throw;
                        }
                        finally { readers.Release(); }
                    }).ToArray();
                    await Task.WhenAll(checks);
                }

                // No publication until every accepted job succeeded and all
                // staged files are independently visible with the correct size.
                for (int index = 0; index < submitted.Count; index++)
                {
                    var (file, cloneJob) = submitted[index];
                    int fileNumber = index + 1;
                    logger.LogDebug("Revert {QueueId}: ONTAP clone {FileNumber}/{FileCount} complete; checking NFS visibility for {StagedPath}.",
                        queueId, fileNumber, planFiles.Count, file.Staged);
                    await RequireStagedCloneVisibleAsync(ssh, sftp,
                        file.Staged, file.File.Bytes, cloneJob, elapsed =>
                            logger.LogDebug("Revert {QueueId}: waiting for NFS staging file {FileNumber}/{FileCount}; elapsed {ElapsedSeconds:F0}s, job {JobId}, path {StagedPath}.",
                                queueId, fileNumber, planFiles.Count, elapsed.TotalSeconds, cloneJob, file.Staged), ct);
                    await RecordAsync("CloneVerified", file.File.SourcePath,
                        "Snapshot file clone completed; exact NFS path and file length verified.");
                }
                await CheckSnapshotAsync(ontap, manifest, ct);
                await CheckWritersAsync(ct);
                foreach (var file in planFiles)
                {
                    NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, file.Staged);
                    if (sftp.GetAttributes(file.Staged).Size != file.File.Bytes)
                        throw new InvalidDataException("A staged restore file changed before publication.");
                }
                logger.LogInformation("Revert {QueueId}: all staged files verified; preserving originals and publishing the restored files.", queueId);
                // Phase 2: old files are never overwritten or deleted. Rename
                // each existing original into a unique recoverable sibling.
                // Write a durable intent BEFORE each NFS metadata operation.
                var preservedFiles = new Dictionary<string, (long Bytes, DateTime Modified)>(StringComparer.Ordinal);
                foreach (var file in planFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    await CheckWritersAsync(ct);
                    VerifyManualOriginalVmx();
                    RequireDirectory(Parent(file.File.SourcePath));
                    if (!IsAbsent(file.File.SourcePath))
                    {
                        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, file.File.SourcePath);
                        var original = sftp.GetAttributes(file.File.SourcePath);
                        if (!original.IsRegularFile || !IsAbsent(file.Preserved))
                            throw new InvalidDataException("Original changed or preservation target already exists.");
                        await RecordAsync("PreserveIntent", file.File.SourcePath, "Preserving original file before publication.");
                        sftp.RenameFile(file.File.SourcePath, file.Preserved);
                        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, file.Preserved);
                        preservedFiles.Add(file.Preserved, (original.Size, original.LastWriteTimeUtc));
                        await RecordAsync("Preserved", file.File.SourcePath, "Original temporarily preserved beside staged restore file.");
                    }
                    await RecordAsync("PublishIntent", file.File.SourcePath, "Publishing staged safety-snapshot clone.");
                    // No overwrite: if another writer creates the name after
                    // our preflight, SFTP rename must fail rather than replace it.
                    if (!IsAbsent(file.File.SourcePath))
                        throw new InvalidOperationException("A writer recreated an original file during revert.");
                    sftp.RenameFile(file.Staged, file.File.SourcePath);
                    NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, file.File.SourcePath);
                    var published = sftp.GetAttributes(file.File.SourcePath);
                    if (!published.IsRegularFile || published.Size != file.File.Bytes)
                        throw new InvalidDataException("Published file length differs from the manifest.");
                    await RecordAsync("Published", file.File.SourcePath, "Snapshot clone installed; preserved original retained.");
                }
                await CheckWritersAsync(ct);
                string vmx = NativeMigrationMetadata.ReadText(sftp, ssh, manifest.VmxPath);
                string vmxHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(vmx)));
                if (!string.Equals(vmxHash, manifest.VmxSha256, StringComparison.Ordinal))
                    throw new InvalidDataException("Restored VMX content did not match the original safety snapshot.");
                await RecordAsync("Verified", manifest.VmxPath, "All selected files restored and VMX digest verified.");

                // Destructive cleanup starts only after ALL replacements verify.
                // Any interrupted cleanup retains the exact Revert lease.
                await CheckSnapshotAsync(ontap, manifest, ct);
                await CheckWritersAsync(ct);
                foreach (var file in planFiles)
                {
                    RequireDirectory(Parent(file.File.SourcePath));
                    NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, file.File.SourcePath);
                    var attrs = sftp.GetAttributes(file.File.SourcePath);
                    if (!attrs.IsRegularFile || attrs.Size != file.File.Bytes || !IsAbsent(file.Staged))
                        throw new InvalidDataException("Restored file set changed before cleanup.");
                }
                foreach (var saved in preservedFiles)
                    cleanupFiles.Add(saved.Key, saved.Value);
                var beforeCleanup = ReadVmDirectory();
                if (!beforeCleanup.Files.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(
                        requiredFiles.Where(InsideVmDirectory).Concat(cleanupFiles.Keys.Where(InsideVmDirectory))) ||
                    !beforeCleanup.Directories.SetEquals(requiredDirectories.Where(p => p != vmDirectory).Concat(cleanupDirectories)))
                    throw new InvalidOperationException("VM folder inventory changed during Revert; cleanup was not started.");
                void VerifyCleanupFile(string path, (long Bytes, DateTime Modified) expected)
                {
                    RequireDirectory(Parent(path));
                    NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, path);
                    var attrs = sftp.GetAttributes(path);
                    if (!attrs.IsRegularFile || attrs.Size != expected.Bytes ||
                        attrs.LastWriteTimeUtc != expected.Modified || requiredFiles.Contains(path))
                        throw new InvalidDataException("Cleanup file changed after it was identified.");
                }
                foreach (var candidate in cleanupFiles)
                    VerifyCleanupFile(candidate.Key, candidate.Value);
                int removedCount = 0, removedDirectoryCount = 0;
                await RecordAsync("CleanupStarted", manifest.VmxPath,
                    $"Cleaning {cleanupFiles.Count} unnecessary files and {cleanupDirectories.Count} directories.");
                foreach (var candidate in cleanupFiles.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    await CheckWritersAsync(ct);
                    VerifyCleanupFile(candidate.Key, candidate.Value);
                    await RecordAsync("CleanupFileIntent", candidate.Key, "Removing unnecessary file after verified recovery.");
                    sftp.DeleteFile(candidate.Key);
                    if (!IsAbsent(candidate.Key)) throw new IOException("Cleanup deletion could not be verified.");
                    removedCount++;
                    await RecordAsync("CleanupFileRemoved", candidate.Key, "Unnecessary file removed and absence verified.");
                }
                foreach (var directory in cleanupDirectories.OrderByDescending(p => p.Count(ch => ch == '/')).ThenBy(p => p, StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    await CheckWritersAsync(ct);
                    RequireDirectory(directory);
                    if (sftp.ListDirectory(directory).Any(x => x.Name is not ("." or "..")))
                        throw new InvalidOperationException("Cleanup directory is not empty.");
                    await RecordAsync("CleanupDirectoryIntent", directory, "Removing unnecessary empty directory.");
                    sftp.DeleteDirectory(directory);
                    if (!IsAbsent(directory)) throw new IOException("Directory deletion could not be verified.");
                    removedDirectoryCount++;
                    await RecordAsync("CleanupDirectoryRemoved", directory, "Unnecessary empty directory removed.");
                }
                await CheckWritersAsync(ct);
                await CheckSnapshotAsync(ontap, manifest, ct);
                var finalFolder = ReadVmDirectory();
                if (!finalFolder.Files.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(requiredFiles.Where(InsideVmDirectory)) ||
                    !finalFolder.Directories.SetEquals(requiredDirectories.Where(p => p != vmDirectory)))
                    throw new InvalidDataException("Cleaned VM directory does not match the required restored inventory.");
                foreach (var file in planFiles)
                {
                    RequireDirectory(Parent(file.File.SourcePath));
                    NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, file.File.SourcePath);
                    var attrs = sftp.GetAttributes(file.File.SourcePath);
                    if (!attrs.IsRegularFile || attrs.Size != file.File.Bytes)
                        throw new InvalidDataException("Restored file changed during cleanup.");
                }
                var finalVmx = NativeMigrationMetadata.ReadText(sftp, ssh, manifest.VmxPath);
                if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(finalVmx))) != manifest.VmxSha256)
                    throw new InvalidDataException("Restored VMX changed during cleanup.");
                await RecordAsync("CleanupVerified", manifest.VmxPath, "Restored VM folder and cleanup verified.");
                // Finishing the receipt and releasing the exact Revert lease
                // are ONE transaction. A crash before commit preserves the
                // lease, requiring manual recovery instead of a false Done.
                await using (var complete = await db.Database.BeginTransactionAsync(
                    IsolationLevel.Serializable, CancellationToken.None))
                {
                    db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                    {
                        ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                        Level = "Info", Step = Finished,
                        Message = sourceVm.RegistrationRequired
                            ? "Crash-consistent source file revert completed. Manually register the restored VMX in VMware. Unnecessary files and temporary recovery copies removed."
                            : "Crash-consistent source file revert completed. VMware remains powered off. Unnecessary files and temporary recovery copies removed.",
                        DataJson = JsonSerializer.Serialize(new { Attempt = attempt, manifest.SnapshotUuid,
                            RestoredFiles = files.Length, RemovedFiles = removedCount, RemovedDirectories = removedDirectoryCount, RegistrationRequired = sourceVm.RegistrationRequired })
                    });
                    await db.SaveChangesAsync(CancellationToken.None);
                    int released = await db.Set<MigrationRunLease>()
                        .Where(x => x.Id == 1 && x.Token == attempt && x.Mode == "Revert")
                        .ExecuteDeleteAsync(CancellationToken.None);
                    if (released != 1)
                        throw new InvalidOperationException("Exact Revert lease was not held at finalization.");
                    await complete.CommitAsync(CancellationToken.None);
                }
                logger.LogInformation("Revert {QueueId}: restored {FileCount} files and removed {RemovedCount} unnecessary files.",
                    queueId, files.Length, removedCount);
                return new Outcome(attempt, files.Length, removedCount, removedDirectoryCount, sourceVm.RegistrationRequired);
            }
            catch (Exception failure)
            {
                // Discard any tracked completion row from a rolled-back
                // transaction before appending the failure journal.
                db.ChangeTracker.Clear();
                try
                {
                    await RecordAsync("Stopped", null,
                        "Revert stopped before completion. Examine the durable operation journal and preserved files; do not retry automatically.",
                        "Error");
                }
                catch { /* Keep the original failure. The start receipt still fences replays. */ }
                throw new InvalidOperationException(
                    "Revert stopped with " + failure.GetType().Name +
                    "; inspect the recovery journal and staged/preserved files before manual recovery.", failure);
            }
        }
        finally { LocalGate.Release(); }
    }

    /// <summary>
    /// ONTAP clone completion does not guarantee immediate NFS client directory
    /// cache visibility. This is a read-only, bounded observation, never a
    /// clone retry. If the file exists but fails canonical path verification,
    /// reject immediately: symlink/permission/path errors must not be hidden.
    /// </summary>
    private static async Task RequireStagedCloneVisibleAsync(
        SshClient ssh, SftpClient sftp, string stagedPath,
        long expectedBytes, Guid? cloneJob, Action<TimeSpan> reportWaiting, CancellationToken ct)
    {
        const int visibilityWaitSeconds = 120;
        var wait = Stopwatch.StartNew();
        var nextReport = TimeSpan.FromSeconds(15);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (sftp.Exists(stagedPath))
            {
                NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, stagedPath);
                var attributes = sftp.GetAttributes(stagedPath);
                if (!attributes.IsRegularFile || attributes.Size != expectedBytes)
                    throw new InvalidDataException(
                        "ONTAP staged clone is visible on NFS but its type or length differs from the safety snapshot.");
                return;
            }
            if (wait.Elapsed >= TimeSpan.FromSeconds(visibilityWaitSeconds))
                throw new IOException(
                    $"ONTAP confirmed its file clone, but the staged NFS path is still missing " +
                    $"after {visibilityWaitSeconds} seconds: '{stagedPath}'. " +
                    $"ONTAP clone job: {cloneJob?.ToString("D") ?? "no job ID returned"}. " +
                    "Inspect the ONTAP destination and NFS mount before recovery.");
            if (wait.Elapsed >= nextReport)
            {
                reportWaiting(wait.Elapsed);
                nextReport = wait.Elapsed + TimeSpan.FromSeconds(15);
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    private static async Task CheckOwnershipAsync(MigrationDbContext db,
        IMigrationQueueRunner runner, CancellationToken ct, Guid? ownRevertLease = null)
    {
        var held = await db.Set<MigrationRunLease>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (IsQueueLocked(runner, held, await HasNativeOwnersAsync(db, ct)))
            throw new QueueLockedException();
        if (held is not null && !(ownRevertLease.HasValue && held.Mode == "Revert" &&
            held.Token == ownRevertLease.Value))
            throw new InvalidOperationException("A Revert recovery owner still exists.");
    }

    // Query the exact live volume; cached selections do not prove its style.
    // Used by both availability/review and execution before any recovery writes.
    internal static async Task RequireFlexVolAsync(HttpClient ontap, Guid volumeUuid,
        CancellationToken ct)
    {
        if (volumeUuid == Guid.Empty)
            throw new InvalidDataException("The original ONTAP volume UUID is missing.");
        using var reply = await ontap.GetAsync(
            $"storage/volumes/{volumeUuid:D}?fields=uuid,style", ct);
        reply.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(ct));
        var volume = doc.RootElement;
        if (!volume.TryGetProperty("uuid", out var uuid) ||
            !Guid.TryParse(uuid.GetString(), out var liveUuid) || liveUuid != volumeUuid ||
            !volume.TryGetProperty("style", out var style) ||
            !string.Equals(style.GetString(), "flexvol", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Migration Revert requires a verified FlexVol; FlexGroup volumes are not supported.");
    }

    private static async Task CheckSnapshotAsync(HttpClient ontap,
        MigrationSourceManifestService.Manifest manifest, CancellationToken ct)
    {
        await CheckSnapshotClusterAsync(ontap, manifest, ct);
        if (await MigrationSourceManifestService.FindSnapshotAsync(ontap,
            manifest.VolumeUuid, manifest.SnapshotName, ct) != manifest.SnapshotUuid)
            throw new InvalidDataException("Exact ONTAP safety snapshot UUID proof failed.");
    }

    private static async Task CheckSnapshotClusterAsync(HttpClient ontap,
        MigrationSourceManifestService.Manifest manifest, CancellationToken ct)
    {
        using var reply = await ontap.GetAsync("cluster?fields=uuid", ct);
        reply.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(ct));
        if (!Guid.TryParse(doc.RootElement.GetProperty("uuid").GetString(), out var cluster) ||
            !Guid.TryParse(manifest.OntapClusterUuid, out var expectedCluster) || cluster != expectedCluster)
            throw new InvalidDataException("Exact ONTAP cluster UUID proof failed.");
    }

    /// <summary>
    /// A completed stage-only Revert has made no original-file changes.
    /// Only after ALL earlier ONTAP clone jobs are proven terminal may the
    /// operator choose Remove. This action only releases the exact recovery
    /// lease and journals its disposition; the normal QueueRemove endpoint
    /// still handles queue/GuestPrep deletion under the queue gate.
    /// </summary>
    internal static async Task<bool> ReconcileStageOnlyForRemovalAsync(
        MigrationDbContext db, ApplicationDbContext infra, IMigrationQueueRunner runner,
        int queueId, NativeOntapRestClientFactory factory, CancellationToken ct)
    {
        if (!await LocalGate.WaitAsync(0, ct))
            throw new InvalidOperationException("A Revert worker is still active.");
        try
        {
            var held = await db.Set<MigrationRunLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == 1, ct);
            if (held is not { Mode: "Revert" }) return false;
            if (MigrationStoppedJobReleaseService.LocalBusy(runner))
                throw new InvalidOperationException("Migration workers are still active.");
            var queue = await db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == queueId, ct)
                ?? throw new InvalidDataException("Migration queue entry no longer exists.");
            var receipts = await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId && x.Step == MigrationSourceManifestService.Step)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct);
            if (receipts.Length != 1)
                throw new InvalidDataException("A single complete source manifest is required to remove a stopped Revert.");
            var manifest = MigrationRevertManifest.Read(queue, receipts[0]);
            var controller = await infra.NetappControllers.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == manifest.NetappControllerId, ct)
                ?? throw new InvalidDataException("Original ONTAP controller is missing.");
            var volume = await infra.SelectedNetappVolumes.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == queue.SelectedNetappVolumeIdAtQueue, ct);
            if (volume is null || volume.Disabled == true ||
                volume.NetappControllerId != manifest.NetappControllerId ||
                !Guid.TryParse(volume.Uuid, out var volumeUuid) ||
                volumeUuid != manifest.VolumeUuid)
                throw new InvalidDataException("Original ONTAP storage mapping has changed.");
            using var ontap = factory.Create(controller);
            // Snapshot existence is required for replay, while removal needs the
            // original cluster and terminal clone evidence even after snapshot loss.
            await CheckSnapshotClusterAsync(ontap, manifest, ct);
            Guid? prior = await MigrationRevertPriorAttempt.VerifyStageOnlyAsync(
                db, queue, manifest, ontap, ct);
            if (prior is null || prior != held.Token)
                throw new InvalidOperationException("Original-file preservation or an unknown clone job prevents safe queue removal.");

            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var current = await db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleAsync(x => x.Id == queueId, ct);
            if (current.Status != queue.Status ||
                NativeVmdkQueueReceipt.Fingerprint(queue) != NativeVmdkQueueReceipt.Fingerprint(current))
                throw new InvalidOperationException("Queue identity changed during Revert removal reconciliation.");
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = MigrationRevertPriorAttempt.ReconciledRemovalStep, Level = "Warning",
                Message = "Operator removed a staging-only Revert after verifying that no original file was changed and every accepted ONTAP clone job was terminal. Orphan staged clones are retained for audit.",
                DataJson = JsonSerializer.Serialize(new { PreviousAttempt = prior.Value, manifest.SnapshotUuid })
            });
            await db.SaveChangesAsync(ct);
            int cleared = await db.Set<MigrationRunLease>()
                .Where(x => x.Id == 1 && x.Mode == "Revert" &&
                    x.Token == prior.Value && x.Owner == "revert-" + prior.Value.ToString("N"))
                .ExecuteDeleteAsync(ct);
            if (cleared != 1)
                throw new InvalidOperationException("Revert recovery lease changed before queue removal.");
            await tx.CommitAsync(ct);
            return true;
        }
        finally { LocalGate.Release(); }
    }
}
