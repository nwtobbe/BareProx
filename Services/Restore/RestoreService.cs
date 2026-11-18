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

using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Background;
using BareProx.Services.Netapp;
using BareProx.Services.Notifications;
using BareProx.Services.Proxmox;
using BareProx.Services.Proxmox.Restore;
using BareProx.Services.Proxmox.Ops;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Collections.Concurrent;

namespace BareProx.Services.Restore
{
    public partial class RestoreService : IRestoreService
    {
        private readonly IDbContextFactory<ApplicationDbContext> _dbf;
        private readonly IQueryDbFactory _qdbf;
        private readonly IBackgroundServiceQueue _taskQueue;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<RestoreService> _logger;
        private readonly INetappVolumeService _netappVolumeService;
        private readonly IAppTimeZoneService _tz;

        public RestoreService(
            IDbContextFactory<ApplicationDbContext> dbf,
            IQueryDbFactory qdbf,
            IBackgroundServiceQueue taskQueue,
            IServiceScopeFactory scopeFactory,
            ILogger<RestoreService> logger,
            INetappVolumeService netappVolumeService,
            IAppTimeZoneService tz)
        {
            _dbf = dbf;
            _qdbf = qdbf;
            _taskQueue = taskQueue;
            _scopeFactory = scopeFactory;
            _logger = logger;
            _netappVolumeService = netappVolumeService;
            _tz = tz;
        }

        // A reservation survives database status changes (including Jobs/Cancel).
        // The lock makes acquiring both VMIDs and the backup ID atomic.
        private sealed class RestoreReservation
        {
            public int JobId { get; set; }
        }
        private static readonly object ReservationSync = new();
        private static readonly ConcurrentDictionary<(int ClusterId, int VmId), RestoreReservation> ReservedVmIds = new();
        private static readonly ConcurrentDictionary<int, RestoreReservation> ReservedBackupIds = new();

        internal static bool HasActiveRestores => !ReservedBackupIds.IsEmpty;

        private static bool IsRestoreVmidReserved(int clusterId, int vmid, int? ownJobId)
        {
            lock (ReservationSync)
                return ReservedVmIds.TryGetValue((clusterId, vmid), out var reservation) &&
                    (!ownJobId.HasValue || reservation.JobId != ownJobId.Value);
        }

        public async Task<bool> RunRestoreAsync(RestoreFormViewModel model, CancellationToken ct)
        {
            if (!int.TryParse(model.VmId, out var sourceId) || sourceId <= 0)
                throw new ArgumentException("The source VMID is invalid.", nameof(model.VmId));
            var targetId = model.NewVmId ?? sourceId;
            var clusterId = model.ClusterId;
            var backupId = model.BackupId;
            var reservation = new RestoreReservation();
            lock (ReservationSync)
            {
                if (ReservedBackupIds.ContainsKey(backupId) ||
                    ReservedVmIds.ContainsKey((clusterId, sourceId)) ||
                    ReservedVmIds.ContainsKey((clusterId, targetId)))
                    return false;
                ReservedBackupIds.TryAdd(backupId, reservation);
                ReservedVmIds.TryAdd((clusterId, sourceId), reservation);
                ReservedVmIds.TryAdd((clusterId, targetId), reservation);
            }

            void ReleaseReservation()
            {
                lock (ReservationSync)
                {
                    ReservedVmIds.TryRemove((clusterId, sourceId), out _);
                    ReservedVmIds.TryRemove((clusterId, targetId), out _);
                    ReservedBackupIds.TryRemove(backupId, out _);
                }
            }

            int jobId;
            try
            {
                await using (var db = await _dbf.CreateDbContextAsync(ct))
                {
                    var job = new Job
                    {
                        Type = "Restore",
                        Status = "Queued",
                        RelatedVm = model.VmName,
                        PayloadJson = JsonSerializer.Serialize(model),
                        StartedAt = DateTime.UtcNow
                    };

                    db.Jobs.Add(job);
                    await db.SaveChangesAsync(ct);
                    jobId = job.Id;
                }
                lock (ReservationSync) reservation.JobId = jobId;

                model.JobId = jobId; // never trust a posted job ID
                _taskQueue.QueueBackgroundWorkItem(async backgroundCt =>
                {
                    try
                    {
                using var scope = _scopeFactory.CreateScope();

                var ctxFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
                await using var ctx = await ctxFactory.CreateDbContextAsync(backgroundCt);
                await using var qdb = await _qdbf.CreateAsync(backgroundCt);

                var netappFlexClone = scope.ServiceProvider.GetRequiredService<INetappFlexCloneService>();
                var proxmox = scope.ServiceProvider.GetRequiredService<ProxmoxService>();
                var proxmoxRestore = scope.ServiceProvider.GetRequiredService<IProxmoxRestore>();
                var netappVolumeSvc = scope.ServiceProvider.GetRequiredService<INetappVolumeService>();
                var netappExportNfs = scope.ServiceProvider.GetRequiredService<INetappExportNFSService>();

                var backgroundJob = await ctx.Jobs.FindAsync(new object[] { jobId }, backgroundCt);
                if (backgroundJob == null)
                    return;

                var vmid = targetId;

                var vmResult = new JobVmResult
                {
                    JobId = jobId,
                    VMID = vmid,
                    VmName = model.VmName ?? "",
                    HostName = model.HostAddress ?? "",
                    StorageName = model.VolumeName ?? "",
                    Status = "Running",
                    Reason = "",
                    ErrorMessage = null,
                    WasRunning = false,
                    IoFreezeAttempted = false,
                    IoFreezeSucceeded = false,
                    SnapshotRequested = false,
                    SnapshotTaken = false,
                    ProxmoxSnapshotName = null,
                    SnapshotUpid = null,
                    StartedAtUtc = DateTime.UtcNow,
                    CompletedAtUtc = null
                };

                ctx.JobVmResults.Add(vmResult);
                await ctx.SaveChangesAsync(backgroundCt);
                var vmResultId = vmResult.Id;

                await UpdateJobStatusAsync(ctx, backgroundJob, "Running", null, backgroundCt);
                await LogVmAsync(ctx, vmResultId, "Info", "Restore job started.", backgroundCt);

                string? cloneName = null;
                bool restoreCompleted = false;
                bool cloneCleanupAttempted = false;
                RestoreHaResource? savedHa = null;
                bool haDisableAttempted = false;
                bool haRemoveAttempted = false;
                bool destructiveReplacementStarted = false;
                void MarkReplacementStarted() => destructiveReplacementStarted = true;
                var restoreWarnings = new List<string>();
                async Task LogRestoreProgressAsync(string level, string message)
                {
                    if (string.Equals(level, "Warning", StringComparison.OrdinalIgnoreCase))
                        restoreWarnings.Add(message);
                    await LogVmAsync(ctx, vmResultId, level, message, CancellationToken.None);
                }

                try
                {
                    var backupMeta = await ctx.BackupRecords.AsNoTracking()
                        .FirstOrDefaultAsync(b => b.Id == model.BackupId, backgroundCt);

                    if (backupMeta == null)
                        throw new InvalidOperationException($"Backup record #{model.BackupId} not found.");

                    var clusterInfo = await ctx.ProxmoxClusters
                        .Include(c => c.Hosts)
                        .FirstOrDefaultAsync(c => c.Id == model.ClusterId, backgroundCt)
                        ?? throw new InvalidOperationException($"Proxmox cluster {model.ClusterId} not found.");

                    ProxmoxHost? origHost = null;

                    var targetHost = clusterInfo.Hosts
                        .FirstOrDefault(h => h.HostAddress == model.HostAddress)
                        ?? throw new InvalidOperationException("Selected target host not found in cluster.");

                    model.UseGuestIdentity = await ReadGuestIdentitySupportAsync(clusterInfo, targetHost,
                        scope.ServiceProvider.GetRequiredService<IEncryptionService>(), backgroundCt);
                    model.OriginalConfig = backupMeta.ConfigurationJson;
                    using (var savedConfig = JsonDocument.Parse(backupMeta.ConfigurationJson))
                    {
                        if (!savedConfig.RootElement.TryGetProperty("config", out var savedRoot) &&
                            !savedConfig.RootElement.TryGetProperty("data", out savedRoot))
                            throw new InvalidOperationException("The backup lacks a saved VM configuration.");
                        var savedMeta = scope.ServiceProvider.GetRequiredService<
                            BareProx.Services.Proxmox.Helpers.IProxmoxHelpersService>().FlattenConfig(savedRoot)
                            .GetValueOrDefault("meta");
                        if (ReadRestoreGuestUid(savedMeta) is not null && !model.UseGuestIdentity)
                        {
                            if (model.RestoreType != RestoreType.CreateNew)
                                throw new InvalidOperationException("This backup contains a Proxmox guest UID. Restore it to Proxmox 9.3 or later to preserve guest identity.");
                            await LogVmAsync(ctx, vmResultId, "Info",
                                "Restoring as a new VM on an older Proxmox node; the backup's guest UID is not carried over.", backgroundCt);
                        }
                    }

                    if (model.RestoreType == RestoreType.ReplaceOriginal)
                        await RequireRestoreVmidUnclaimedAsync(scope.ServiceProvider, clusterInfo.Id, backupMeta.VMID, jobId, backgroundCt);

                    // Validate original VMID cluster-wide BEFORE any clone/restore.
                    // Never silently switch "Replace Existing" to a new VMID.
                    if (model.RestoreType == RestoreType.ReplaceOriginal)
                    {
                        origHost = await FindVerifiedOriginalVmHostAsync(
                            scope.ServiceProvider, clusterInfo, targetHost, backupMeta, backgroundCt);
                        bool exists = origHost != null;
                        model.OriginalVmMissing = !exists;
                        if (origHost != null)
                        {
                            // The live owner is the source of shutdown and
                            // configuration ownership, not the landing node.
                            await LogVmAsync(ctx, vmResultId, "Info",
                                $"VMID {backupMeta.VMID} is currently on '{origHost.Hostname}' (backup node: '{backupMeta.HostName}'). Restore target: '{targetHost.Hostname}'.",
                                backgroundCt);
                            model.OriginalHostAddress = origHost.HostAddress;
                            model.OriginalHostName = origHost.Hostname!;
                            if (origHost.Id != targetHost.Id &&
                                await ReadGuestIdentitySupportAsync(clusterInfo, origHost,
                                    scope.ServiceProvider.GetRequiredService<IEncryptionService>(), backgroundCt) != model.UseGuestIdentity)
                                throw new InvalidOperationException("Restore across nodes with different guest identity support is not safe. Upgrade the destination and original node first.");
                        }
                        else if (model.UseGuestIdentity)
                        {
                            // A deleted VMID is a new allocation in PVE 9.3.
                            // Refuse enforced range/unique policy conflicts before staging or cloning.
                            try
                            {
                                await CheckNewRestoreVmidAsync(scope.ServiceProvider,
                                    scope.ServiceProvider.GetRequiredService<IProxmoxOpsService>(), clusterInfo,
                                    targetHost.HostAddress, backupMeta.VMID, backgroundCt, jobId);
                            }
                            catch (InvalidOperationException error)
                            {
                                throw new InvalidOperationException(
                                    "The deleted original VMID could not be allocated. Check the Proxmox enforced guest ID policy or restore as a new VM with an allowed ID.", error);
                            }
                        }
                        await LogVmAsync(ctx, vmResultId, "Info",
                            exists
                                ? $"Original VM {backupMeta.VMID} exists and matches its saved configuration. Replacement requires the submitted confirmation."
                                : $"Original VM {backupMeta.VMID} is absent cluster-wide. Restore will recreate the saved VM with the SAME VMID; no other VM will be removed.",
                            backgroundCt);
                    }

                    if (model.RestoreType == RestoreType.ReplaceOriginal)
                    {
                        savedHa = await CaptureRestoreHaAsync(scope.ServiceProvider, clusterInfo, targetHost,
                            backupMeta.VMID, !model.OriginalVmMissing, backgroundCt);
                        if (savedHa != null)
                        {
                            if (origHost == null)
                                throw new InvalidOperationException("Original HA node is not configured.");
                            await LogVmAsync(ctx, vmResultId, "Info",
                                "Saved HA configuration: " + JsonSerializer.Serialize(savedHa), backgroundCt);
                            await DisableRestoreHaAsync(scope.ServiceProvider, clusterInfo, targetHost, savedHa,
                                () => haDisableAttempted = true, backgroundCt);
                            await LogVmAsync(ctx, vmResultId, "Info",
                                $"HA resource vm:{savedHa.Vmid} disabled and VM stopped.", backgroundCt);
                        }
                    }

                    if (model.RestoreType == RestoreType.CreateNew)
                    {
                        model.NewVmId = await CheckNewRestoreVmidAsync(scope.ServiceProvider,
                            scope.ServiceProvider.GetRequiredService<IProxmoxOpsService>(),
                            clusterInfo, targetHost.HostAddress, model.NewVmId, backgroundCt, jobId);
                        if (string.Equals(model.Target, "Primary", StringComparison.OrdinalIgnoreCase))
                            await RequireNewPrimaryImageDirectoryAbsentAsync(scope.ServiceProvider, clusterInfo, targetHost,
                                backupMeta, model.NewVmId.Value, backgroundCt);
                        vmResult.VMID = model.NewVmId.Value;
                        await LogVmAsync(ctx, vmResultId, "Info", $"New VMID {model.NewVmId.Value} verified.", backgroundCt);
                    }

                    var fileRestoreVmid = await TryRestorePrimaryFilesAsync(
                        scope.ServiceProvider, ctx, backupMeta, model, clusterInfo, targetHost, origHost, jobId,
                        MarkReplacementStarted, LogRestoreProgressAsync,
                        backgroundCt);
                    if (fileRestoreVmid is { } fileOutcome)
                    {
                        vmResult.VMID = fileOutcome.Vmid;
                        if (fileOutcome.RestoredRaw)
                            vmResult.Reason = "Restored as RAW (ONTAP file clone).";
                        await CompleteAsync(targetHost);
                        return;
                    }

                    cloneName = $"restore_{jobId}_{DateTime.UtcNow:yyyyMMddHHmmss}";
                    model.CloneVolumeName = cloneName;

                    await LogVmAsync(
                        ctx,
                        vmResultId,
                        "Info",
                        $"Cloning volume '{model.VolumeName}' from snapshot '{model.SnapshotName}' → '{cloneName}'.",
                        backgroundCt);

                    var snapChainActive = backupMeta.SnapshotAsvolumeChain;

                    var cloneResult = await netappFlexClone.CloneVolumeFromSnapshotAsync(
                        model.VolumeName,
                        model.SnapshotName,
                        cloneName,
                        model.ControllerId,
                        backgroundCt);

                    if (!cloneResult.Success)
                        throw new InvalidOperationException(cloneResult.Message);

                    await LogVmAsync(ctx, vmResultId, "Info", $"Clone created: '{cloneName}'.", backgroundCt);
                    await UpdateJobStatusAsync(ctx, backgroundJob, "Cloned volume", null, backgroundCt);

                    // 4) Copy or ensure export policy
                    if (string.Equals(model.Target, "Secondary", StringComparison.OrdinalIgnoreCase))
                    {
                        await LogVmAsync(ctx, vmResultId, "Info", "Applying export policy on secondary.", backgroundCt);

                        var snap = await qdb.NetappSnapshots
                            .AsNoTracking()
                            .Where(s =>
                                s.JobId == backupMeta.JobId &&
                                s.SnapshotName == model.SnapshotName)
                            .OrderByDescending(s => s.CreatedAt)
                            .FirstOrDefaultAsync(backgroundCt);

                        var primaryCtrl = snap?.PrimaryControllerId
                            ?? await ctx.SnapMirrorRelations
                                .AsNoTracking()
                                .Where(r =>
                                    r.DestinationControllerId == model.ControllerId &&
                                    r.DestinationVolume == model.VolumeName)
                                .Select(r => r.SourceControllerId)
                                .FirstOrDefaultAsync(backgroundCt);

                        var primaryVol = snap?.PrimaryVolume
                            ?? await ctx.SnapMirrorRelations
                                .AsNoTracking()
                                .Where(r =>
                                    r.DestinationControllerId == model.ControllerId &&
                                    r.DestinationVolume == model.VolumeName)
                                .Select(r => r.SourceVolume)
                                .FirstOrDefaultAsync(backgroundCt);

                        if (primaryCtrl == 0 || string.IsNullOrWhiteSpace(primaryVol))
                            throw new InvalidOperationException(
                                $"Could not resolve primary source volume for secondary restore of {model.VolumeName}@{model.ControllerId}.");

                        var primaryMeta = await ctx.SelectedNetappVolumes
                            .AsNoTracking()
                            .Where(v => v.NetappControllerId == primaryCtrl && v.VolumeName == primaryVol)
                            .Select(v => new
                            {
                                v.ExportPolicyName,
                                v.Vserver
                            })
                            .FirstOrDefaultAsync(backgroundCt)
                            ?? throw new InvalidOperationException(
                                $"No export-policy metadata for {primaryVol}@{primaryCtrl}.");

                        var primaryPolicy = primaryMeta.ExportPolicyName
                            ?? throw new InvalidOperationException(
                                $"No export policy for {primaryVol}@{primaryCtrl}.");

                        var primarySvmName = primaryMeta.Vserver
                            ?? throw new InvalidOperationException(
                                $"Missing primary SVM for {primaryVol}@{primaryCtrl}.");

                        var secondarySvmName = await ctx.SelectedNetappVolumes
                            .AsNoTracking()
                            .Where(v => v.NetappControllerId == model.ControllerId && v.VolumeName == model.VolumeName)
                            .Select(v => v.Vserver)
                            .FirstOrDefaultAsync(backgroundCt)
                            ?? throw new InvalidOperationException("Missing SVM on secondary.");

                        _logger.LogInformation(
                            "Restore secondary export-policy resolve: policy={Policy}, primary={PrimaryCtrl}/{PrimaryVol}/{PrimarySvm}, secondary={SecondaryCtrl}/{SecondaryVol}/{SecondarySvm}, clone={Clone}",
                            primaryPolicy,
                            primaryCtrl,
                            primaryVol,
                            primarySvmName,
                            model.ControllerId,
                            model.VolumeName,
                            secondarySvmName,
                            cloneName);

                        var ensured = await netappExportNfs.EnsureExportPolicyExistsOnSecondaryAsync(
                            exportPolicyName: primaryPolicy,
                            primaryControllerId: primaryCtrl,
                            secondaryControllerId: model.ControllerId,
                            primarySvmName: primarySvmName,
                            secondarySvmName: secondarySvmName,
                            ct: backgroundCt);

                        if (!ensured)
                        {
                            cloneCleanupAttempted = true;
                            await TryDeleteCloneAsync(
                                netappVolumeSvc,
                                cloneName,
                                model.ControllerId,
                                ctx,
                                vmResultId,
                                "Failed to prepare export policy on secondary. Clone delete attempted.",
                                backgroundCt);

                            throw new InvalidOperationException("Failed to prepare export policy on secondary.");
                        }

                        var setOk = await netappExportNfs.SetExportPolicyAsync(
                            volumeName: cloneName,
                            exportPolicyName: primaryPolicy,
                            controllerId: model.ControllerId,
                            ct: backgroundCt);

                        if (!setOk)
                        {
                            cloneCleanupAttempted = true;
                            await TryDeleteCloneAsync(
                                netappVolumeSvc,
                                cloneName,
                                model.ControllerId,
                                ctx,
                                vmResultId,
                                "Failed to set export policy on cloned volume (secondary). Clone delete attempted.",
                                backgroundCt);

                            throw new InvalidOperationException("Failed to set export policy on cloned volume (secondary).");
                        }
                    }
                    else
                    {
                        await LogVmAsync(ctx, vmResultId, "Info", "Copying export policy on primary.", backgroundCt);

                        var policyOk = await netappExportNfs.CopyExportPolicyAsync(
                            model.VolumeName,
                            cloneName,
                            model.ControllerId,
                            backgroundCt);

                        if (!policyOk)
                        {
                            cloneCleanupAttempted = true;
                            await TryDeleteCloneAsync(
                                netappVolumeSvc,
                                cloneName,
                                model.ControllerId,
                                ctx,
                                vmResultId,
                                "Failed to apply export policy on primary clone. Clone delete attempted.",
                                backgroundCt);

                            throw new InvalidOperationException("Failed to apply export policy on primary clone.");
                        }
                    }

                    await UpdateJobStatusAsync(ctx, backgroundJob, "Export policy applied", null, backgroundCt);

                    // 5) Ensure export path
                    var volInfo = await netappVolumeSvc.LookupVolumeAsync(cloneName, model.ControllerId, backgroundCt)
                        ?? throw new InvalidOperationException($"UUID not found for clone '{cloneName}'.");

                    var exportPath = $"/{cloneName}";
                    await LogVmAsync(ctx, vmResultId, "Info", $"Setting export path '{exportPath}'.", backgroundCt);

                    var exported = await netappExportNfs.SetVolumeExportPathAsync(
                        volInfo.Uuid,
                        exportPath,
                        model.ControllerId,
                        backgroundCt);

                    if (!exported)
                    {
                        cloneCleanupAttempted = true;
                        await TryDeleteCloneAsync(
                            netappVolumeSvc,
                            cloneName,
                            model.ControllerId,
                            ctx,
                            vmResultId,
                            $"Failed to export clone '{cloneName}'. Clone delete attempted.",
                            backgroundCt);

                        throw new InvalidOperationException($"Failed to export clone '{cloneName}'.");
                    }

                    await UpdateJobStatusAsync(ctx, backgroundJob, "Export path set", null, backgroundCt);

                    // 6) Mount on target host
                    var mounts = await netappVolumeSvc.GetVolumesWithMountInfoAsync(model.ControllerId, backgroundCt);
                    var cloneMount = mounts.FirstOrDefault(m =>
                        m.VolumeName.Equals(cloneName, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException($"Mount info not found for clone '{cloneName}'.");

                    await LogVmAsync(
                        ctx,
                        vmResultId,
                        "Info",
                        $"Mounting NFS on host '{targetHost.Hostname}' ({targetHost.HostAddress}).",
                        backgroundCt);

                    var mountSuccess = await proxmox.MountNfsStorageViaApiAsync(
                        clusterInfo,
                        targetHost.Hostname!,
                        cloneName,
                        cloneMount.MountIp,
                        exportPath,
                        snapChainActive);

                    if (!mountSuccess)
                    {
                        cloneCleanupAttempted = true;
                        await TryDeleteCloneAsync(
                            netappVolumeSvc,
                            cloneName,
                            model.ControllerId,
                            ctx,
                            vmResultId,
                            "Failed to mount clone on target host. Clone delete attempted.",
                            backgroundCt);

                        throw new InvalidOperationException("Failed to mount clone on target host.");
                    }

                    await UpdateJobStatusAsync(ctx, backgroundJob, "Mounted on target host", null, backgroundCt);

                    // Retained flat VMDKs must be made self-contained inside
                    // the mounted clone before any live VM can be replaced.
                    if (RetainedVmdkBackupLayout.HasVmdk(backupMeta.ConfigurationJson))
                    {
                        // An uncertain result may already reference this clone.
                        // Never let generic failure cleanup delete it.
                        cloneCleanupAttempted = true;
                        await LogVmAsync(ctx, vmResultId, "Info",
                            $"Retained VMDK recovery: preserving clone '{cloneName}' on interruption.", backgroundCt);
                        var retainedVmid = await TryRestoreRetainedCloneAsync(scope.ServiceProvider,
                            backupMeta, model, clusterInfo, targetHost, origHost, cloneName, volInfo.Uuid, jobId,
                            MarkReplacementStarted, LogRestoreProgressAsync,
                            backgroundCt);
                        if (retainedVmid is int restoredRetainedVmid)
                        {
                            vmResult.VMID = restoredRetainedVmid;
                            vmResult.Reason = $"Restored as VMDK. Runs from FlexClone {cloneName}; split or migrate it later.";
                            await CompleteAsync(targetHost);
                            return;
                        }
                        cloneCleanupAttempted = false;
                    }

                    // 7) Perform restore
                    await LogVmAsync(
                        ctx,
                        vmResultId,
                        "Info",
                        $"Starting restore to host '{targetHost.Hostname}' (type: {model.RestoreType}).",
                        backgroundCt);

                    await RequireRestoreVmidUnclaimedAsync(scope.ServiceProvider, clusterInfo.Id,
                        model.RestoreType == RestoreType.CreateNew ? model.NewVmId!.Value : backupMeta.VMID, jobId, backgroundCt);
                    bool restored;
                    if (model.RestoreType == RestoreType.ReplaceOriginal)
                    {
                        // Second authoritative check before destructive replacement
                        // or original-ID creation. Any change since admission blocks.
                        var currentOwner = await FindVerifiedOriginalVmHostAsync(
                            scope.ServiceProvider, clusterInfo, targetHost, backupMeta, backgroundCt);
                        bool existsNow = currentOwner != null;
                        if (existsNow == model.OriginalVmMissing || (existsNow && currentOwner!.Id != origHost?.Id))
                            throw new InvalidOperationException(
                                "Original VMID ownership changed during restore. Nothing will be replaced.");
                        if (existsNow)
                        {
                            if (origHost == null)
                                throw new InvalidOperationException("Original Proxmox node is not configured.");
                            await LogVmAsync(ctx, vmResultId, "Info",
                                model.UseGuestIdentity
                                    ? $"Verified original VM {model.VmId}; replacing its configuration under lock on '{origHost.Hostname}' while preserving its guest identity; superseded disks will be removed after restore."
                                    : $"Verified original VM {model.VmId} still matches; shutting it down and removing it on '{origHost.Hostname}'.",
                                backgroundCt);
                            if (savedHa != null)
                            {
                                await RemoveRestoreHaAsync(scope.ServiceProvider, clusterInfo, origHost, savedHa,
                                    () => haRemoveAttempted = true, backgroundCt);
                                await LogVmAsync(ctx, vmResultId, "Info",
                                    $"HA resource vm:{savedHa.Vmid} temporarily removed without purging rules.", backgroundCt);
                            }
                            await RequireRestoreVmidUnclaimedAsync(scope.ServiceProvider, clusterInfo.Id, backupMeta.VMID, jobId, backgroundCt);
                            if (!await OriginalVmExistsAndMatchesAsync(scope.ServiceProvider, clusterInfo, origHost, backupMeta, backgroundCt))
                                throw new InvalidOperationException("Original VM disappeared before replacement.");
                            MarkReplacementStarted();
                            if (!model.UseGuestIdentity)
                                await proxmox.ShutdownAndRemoveVmAsync(
                                    clusterInfo, origHost.Hostname!, int.Parse(model.VmId), backgroundCt, purge: savedHa == null);
                        }
                        else
                        {
                            await LogVmAsync(ctx, vmResultId, "Info",
                                $"Verified VMID {model.VmId} still has no VM configuration. Recreating original VMID without removing anything.",
                                backgroundCt);
                        }

                        cloneCleanupAttempted = true;
                        restored = await proxmoxRestore.RestoreVmFromConfigWithOriginalIdAsync(
                            model, targetHost.HostAddress, cloneName,
                            snapshotChainActive: snapChainActive, backgroundCt,
                            log: LogRestoreProgressAsync);
                    }
                    else
                    {
                        // Publication can leave an owned config pointing into this
                        // clone even if a later SSH response/unlock fails.
                        cloneCleanupAttempted = true;
                        restored = await proxmoxRestore.RestoreVmFromConfigAsync(
                            model, targetHost.HostAddress, cloneName,
                            snapshotChainActive: snapChainActive, backgroundCt,
                            log: LogRestoreProgressAsync);
                    }

                    if (!restored)
                        throw new InvalidOperationException("VM restore failed.");

                    await CompleteAsync(targetHost);
                }
                catch (Exception ex)
                {
                    if (!restoreCompleted && !cloneCleanupAttempted && !string.IsNullOrWhiteSpace(cloneName))
                    {
                        await TryDeleteCloneAsync(
                            netappVolumeSvc,
                            cloneName,
                            model.ControllerId,
                            ctx,
                            vmResultId,
                            $"Cleanup after restore failure: attempted to delete clone '{cloneName}'.",
                            backgroundCt);
                    }

                    if (savedHa != null && haDisableAttempted)
                    {
                        if (!destructiveReplacementStarted && !restoreCompleted)
                        {
                            try
                            {
                                // Independent recovery budget, even if the restore
                                // was canceled. Reverify original guest identity
                                // before re-enabling any HA resource.
                                using var recovery = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                                var recoveryCluster = await ctx.ProxmoxClusters.Include(c => c.Hosts)
                                    .SingleAsync(c => c.Id == model.ClusterId, recovery.Token);
                                var recoveryHost = recoveryCluster.Hosts.Single(h => h.HostAddress == model.HostAddress);
                                var recoveryBackup = await ctx.BackupRecords.AsNoTracking()
                                    .SingleAsync(b => b.Id == model.BackupId, recovery.Token);
                                var liveRecoveryHost = await FindVerifiedOriginalVmHostAsync(scope.ServiceProvider, recoveryCluster,
                                    recoveryHost, recoveryBackup, recovery.Token);
                                if (liveRecoveryHost == null)
                                    throw new InvalidOperationException("The original VM is no longer present.");
                                await RestoreSavedHaAsync(scope.ServiceProvider, recoveryCluster, liveRecoveryHost,
                                    savedHa, haRemoveAttempted, savedHa.State, recovery.Token,
                                    recoveringBeforeReplacement: true);
                                await LogVmAsync(ctx, vmResultId, "Info",
                                    $"Restore failed before destructive replacement. HA resource vm:{savedHa.Vmid} restored to saved requested state '{savedHa.State}'.", CancellationToken.None);
                            }
                            catch (Exception recoveryError)
                            {
                                await LogVmAsync(ctx, vmResultId, "Warning",
                                    $"Could not restore saved HA state for vm:{savedHa.Vmid} after an early restore failure: {recoveryError.Message}. Review saved HA configuration and current state.", CancellationToken.None);
                            }
                        }
                        else
                            await LogVmAsync(ctx, vmResultId, "Warning",
                                $"HA recovery for vm:{savedHa.Vmid}: replacement has started; saved HA state will not be automatically reactivated after a restore failure. Review current HA state.", CancellationToken.None);
                    }
                    await LogVmAsync(ctx, vmResultId, "Error", ex.Message, CancellationToken.None);
                    vmResult.Status = "Failed";
                    vmResult.ErrorMessage = ex.Message;
                    vmResult.CompletedAtUtc = DateTime.UtcNow;
                    backgroundJob.Status = "Failed";
                    backgroundJob.ErrorMessage = ex.Message;
                    backgroundJob.CompletedAt = DateTime.UtcNow;
                    await ctx.SaveChangesAsync(CancellationToken.None);
                    await TryNotifyAsync(
                        services: scope.ServiceProvider,
                        jobId: jobId,
                        finalStatus: "Error",
                        vmName: model.VmName ?? "",
                        storageName: model.VolumeName ?? "",
                        snapshotName: model.SnapshotName ?? "",
                        targetHost: model.HostAddress ?? "",
                        errorOrNote: ex.Message,
                        ct: backgroundCt);
                }

                async Task CompleteAsync(ProxmoxHost targetHost)
                {
                    // Disk/config restore is complete; never delete the restored
                    // clone just because HA registration or notification fails.
                    restoreCompleted = true;
                    if (savedHa != null)
                    {
                        var restoreCluster = await ctx.ProxmoxClusters.Include(c => c.Hosts)
                            .SingleAsync(c => c.Id == model.ClusterId, backgroundCt);
                        // Never resume HA autostart implicitly. Preserve saved
                        // non-starting states instead of forcing HA management.
                        var requestedState = savedHa.State is "started" or "enabled"
                            ? "stopped" : savedHa.State;
                        await RestoreSavedHaAsync(scope.ServiceProvider, restoreCluster, targetHost,
                            savedHa, haRemoveAttempted, requestedState, backgroundCt);
                        await LogVmAsync(ctx, vmResultId, "Info",
                            $"HA resource vm:{savedHa.Vmid} restored to requested state '{requestedState}' (saved original state: '{savedHa.State}').", CancellationToken.None);
                    }
                    var hasWarnings = restoreWarnings.Count > 0;
                    var warningNote = hasWarnings ? string.Join("\n", restoreWarnings) : null;
                    var completionMessage = hasWarnings ? "Restore completed with warnings. Review restore logs." : "Restore completed.";
                    if (!string.IsNullOrWhiteSpace(vmResult.Reason))
                        completionMessage += " " + vmResult.Reason;
                    if (hasWarnings)
                        vmResult.Reason = string.IsNullOrWhiteSpace(vmResult.Reason)
                            ? warningNote : vmResult.Reason + "\n" + warningNote;
                    vmResult.Status = hasWarnings ? "Warning" : "Success";
                    vmResult.CompletedAtUtc = DateTime.UtcNow;
                    backgroundJob.Status = hasWarnings ? "Completed with warnings" : "Completed";
                    backgroundJob.CompletedAt = DateTime.UtcNow;
                    await LogVmAsync(ctx, vmResultId, hasWarnings ? "Warning" : "Info",
                        completionMessage, CancellationToken.None);

                    await TryNotifyAsync(
                        services: scope.ServiceProvider,
                        jobId: jobId,
                        finalStatus: hasWarnings ? "Warning" : "Success",
                        vmName: model.VmName ?? "",
                        storageName: model.VolumeName ?? "",
                        snapshotName: model.SnapshotName ?? "",
                        targetHost: targetHost.Hostname ?? model.HostAddress ?? "",
                        errorOrNote: warningNote,
                        ct: backgroundCt);
                }
                    }
                    finally { ReleaseReservation(); }
                });
                return true;
            }
            catch
            {
                ReleaseReservation();
                throw;
            }
        }

        private async Task TryDeleteCloneAsync(
            INetappVolumeService netappVolumeSvc,
            string? cloneName,
            int controllerId,
            ApplicationDbContext ctx,
            int jobVmResultId,
            string infoMessage,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(cloneName))
                return;

            try
            {
                await netappVolumeSvc.DeleteVolumeAsync(cloneName, controllerId, ct);
                await LogVmAsync(ctx, jobVmResultId, "Warning", infoMessage, ct);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(
                    cleanupEx,
                    "Failed to delete clone '{CloneName}' on controller {ControllerId}.",
                    cloneName,
                    controllerId);
            }
        }

        private static async Task UpdateJobStatusAsync(
            ApplicationDbContext ctx,
            Job job,
            string status,
            string? error,
            CancellationToken ct)
        {
            job.Status = status;
            if (!string.IsNullOrWhiteSpace(error))
                job.ErrorMessage = error;

            await ctx.SaveChangesAsync(ct);
        }

        private static async Task LogVmAsync(
            ApplicationDbContext ctx,
            int jobVmResultId,
            string level,
            string message,
            CancellationToken ct)
        {
            ctx.JobVmLogs.Add(new JobVmLog
            {
                JobVmResultId = jobVmResultId,
                Level = level,
                Message = message,
                TimestampUtc = DateTime.UtcNow
            });

            await ctx.SaveChangesAsync(ct);
        }

        private async Task TryNotifyAsync(
            IServiceProvider services,
            int jobId,
            string finalStatus,
            string vmName,
            string storageName,
            string snapshotName,
            string targetHost,
            string? errorOrNote,
            CancellationToken ct)
        {
            try
            {
                // Resolve dependencies from the active background restore scope.
                var dbf = services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
                await using var db = await dbf.CreateDbContextAsync(ct);

                var s = await db.EmailSettings
                    .AsNoTracking()
                    .FirstOrDefaultAsync(e => e.Id == 1, ct);

                if (s is null || !s.Enabled)
                    return;

                var finalRank = SevRank(finalStatus);
                var minRank = SevRank(s.MinSeverity ?? "Info");

                var send =
                    (finalStatus == "Success" && s.OnRestoreSuccess && finalRank >= minRank) ||
                    (finalStatus == "Warning" && s.OnWarnings && finalRank >= minRank) ||
                    (finalStatus == "Error" && s.OnRestoreFailure && finalRank >= minRank);

                if (!send)
                    return;

                var recipients = (s.DefaultRecipients ?? "")
                    .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

                if (recipients.Length == 0)
                    return;

                var nowApp = _tz.ConvertUtcToApp(DateTime.UtcNow);

                var subj = $"BareProx: Restore {finalStatus} — {vmName} ({storageName}:{snapshotName}) [Job #{jobId}]";
                var details = new List<(string Label, string Value)>
                {
                    ("Job", "#" + jobId),
                    ("VM", vmName),
                    ("Storage", storageName),
                    ("Snapshot", snapshotName),
                    ("Target host", targetHost),
                    ("Finished at (application time)", nowApp.ToString("yyyy-MM-dd HH:mm:ss"))
                };
                var message = NotificationEmailTemplate.Build(
                    category: "Restore notification",
                    title: finalStatus switch
                    {
                        "Success" => "Restore completed",
                        "Warning" => "Restore completed with warnings",
                        _ => "Restore failed"
                    },
                    status: finalStatus,
                    summary: "Restore result for " + vmName + ".",
                    details: details,
                    notes: errorOrNote);

                var email = services.GetRequiredService<IEmailSender>();
                foreach (var r in recipients)
                    await email.SendAsync(r, subj, message.Html, message.PlainText, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "TryNotifyAsync (Restore) failed for Job {JobId}", jobId);
            }
        }

        private static int SevRank(string s) => s?.ToLowerInvariant() switch
        {
            "critical" => 4,
            "error" => 3,
            "warning" => 2,
            _ => 1
        };
    }
}
