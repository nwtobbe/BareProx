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
using BareProx.Repositories;
using BareProx.Services.Jobs;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Notifications;
using BareProx.Services.Proxmox;
using BareProx.Services.Proxmox.Ops;
using BareProx.Services.Proxmox.Snapshots;
using BareProx.Services.Restore;
using Renci.SshNet;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;

namespace BareProx.Services.Backup
{
    public class BackupService : IBackupService
    {
        public const string WaitingForOntapClonesStatus = "Waiting for ONTAP SIS/file clones";
        public const string WaitingForVmBackupGatesStatus = "Waiting for another VM backup";
        private static readonly ConcurrentDictionary<int, byte> ReservedSchedules = new();
        internal static bool TryReserveSchedule(int scheduleId) => ReservedSchedules.TryAdd(scheduleId, 0);
        internal static void ReleaseSchedule(int scheduleId) => ReservedSchedules.TryRemove(scheduleId, out _);
        private static readonly ConcurrentDictionary<(int ClusterId, string Storage), byte> ReservedAdHocBackups = new();
        internal static bool TryReserveAdHocBackup(int clusterId, string storage) =>
            ReservedAdHocBackups.TryAdd((clusterId, storage.Trim().ToUpperInvariant()), 0);
        internal static void ReleaseAdHocBackup(int clusterId, string storage) =>
            ReservedAdHocBackups.TryRemove((clusterId, storage.Trim().ToUpperInvariant()), out _);
        internal static bool HasActiveBackups => !ReservedSchedules.IsEmpty || !ReservedAdHocBackups.IsEmpty;
        // Prevent overlapping backups of the same VM from deleting each other's snapshots.
        private static readonly ConcurrentDictionary<(int ClusterId, int VmId), SemaphoreSlim> VmBackupGates = new();
        private readonly IHostApplicationLifetime _lifetime;
        private readonly IDbContextFactory<ApplicationDbContext> _dbf;
        private readonly IQueryDbFactory _qdbf;
        private readonly ProxmoxService _proxmoxService;
        private readonly IProxmoxOpsService _proxmoxOps;
        private readonly INetappSnapmirrorService _netAppSnapmirrorService;
        private readonly INetappSnapshotService _netAppSnapshotService;
        private readonly IProxmoxSnapshotsService _proxmoxSnapshotsService;
        private readonly IBackupRepository _backupRepository;
        private readonly ILogger<BackupService> _logger;
        private readonly TimeZoneInfo _timeZoneInfo;
        private readonly string _timeZoneId;
        private readonly IAppTimeZoneService _tz;
        private readonly IProxmoxInventoryCache _invCache;
        private readonly IJobService _jobs;
        private readonly IEmailSender _email;
        private readonly IProxmoxSnapChains _snapChains;
        private readonly INodeSnapshotGateManager _gateManager;
        private readonly IOptionsMonitor<BackupThrottlesOptions> _throttles;
        private readonly INetappVolumeService _volumeService;
        private readonly IEncryptionService _encryption;

        public BackupService(
            IDbContextFactory<ApplicationDbContext> dbf,
            ProxmoxService proxmoxService,
            IProxmoxOpsService proxmoxOps,
            INetappSnapmirrorService netAppSnapmirrorService,
            INetappSnapshotService netAppSnapshotService,
            IProxmoxSnapshotsService proxmoxSnapshotsService,
            IBackupRepository backupRepository,
            ILogger<BackupService> logger,
            IConfiguration configuration,
            IAppTimeZoneService tz,
            IProxmoxInventoryCache invCache,
            IJobService jobs,
            IEmailSender email,
            IProxmoxSnapChains snapChains,
            INodeSnapshotGateManager gateManager,
            IOptionsMonitor<BackupThrottlesOptions> throttles,
            IQueryDbFactory qdbf,
            IHostApplicationLifetime lifetime,
            INetappVolumeService volumeService,
            IEncryptionService encryption)
        {
            _dbf = dbf;
            _proxmoxService = proxmoxService;
            _proxmoxOps = proxmoxOps;
            _netAppSnapmirrorService = netAppSnapmirrorService;
            _netAppSnapshotService = netAppSnapshotService;
            _proxmoxSnapshotsService = proxmoxSnapshotsService;
            _backupRepository = backupRepository;
            _logger = logger;
            _timeZoneId = configuration["AppSettings:TimeZone"] ?? "UTC";
            _timeZoneInfo = TimeZoneInfo.FindSystemTimeZoneById(_timeZoneId);
            _tz = tz;
            _invCache = invCache;
            _jobs = jobs;
            _email = email;
            _snapChains = snapChains;
            _gateManager = gateManager;
            _throttles = throttles;
            _qdbf = qdbf;
            _lifetime = lifetime;
            _volumeService = volumeService;
            _encryption = encryption;
        }

        public async Task<bool> StartBackupAsync(
            // identity / scope
            string storageName,
            int? selectedNetappVolumeId,
            string? volumeUuid,

            // context
            bool isApplicationAware,
            string label,
            int clusterId,
            int netappControllerId,

            // policy
            int retentionCount,
            string retentionUnit,

            // behavior
            bool enableIoFreeze,
            bool useProxmoxSnapshot,
            bool withMemory,
            bool dontTrySuspend,

            // scheduling / replication / locking
            int scheduleId,
            bool replicateToSecondary,
            bool enableLocking,
            int? lockRetentionCount,
            string? lockRetentionUnit,

            // extras
            IEnumerable<string>? excludedVmIds = null,
            CancellationToken ct = default
        )
        {


            // ---- Identity split: Proxmox vs NetApp ----
            var proxmoxStorageId = storageName;
            string? netappVolumeName = null;
            int effectiveNetappControllerId = netappControllerId;
            string? effectiveVolumeUuid = volumeUuid;
            string? svmName = null;

            ProxmoxCluster? cluster = null;
            List<ProxmoxVM>? vms = null;

            // Track every exact, job-owned snapshot name before issuing its create request.
            // A timeout or lost response does not prove that a snapshot was not created.
            var proxmoxSnapshotNames = new ConcurrentDictionary<int, string>();
            var completedSnapshotVmIds = new ConcurrentDictionary<int, byte>();

            var pausedVmIds = new HashSet<int>();
            var heldVmGates = new List<SemaphoreSlim>();
            void ReleaseVmGates()
            {
                foreach (var gate in heldVmGates) gate.Release();
                heldVmGates.Clear();
            }
            var hadWarnings = false;
            var vmHadWarnings = new ConcurrentDictionary<int, byte>();
            var deletedVms = new ConcurrentDictionary<int, byte>();
            var statusFailures = new ConcurrentDictionary<int, string>();
            var vmRows = new Dictionary<int, int>();
            var skippedCount = 0;
            string? createdSnapshotName = null;

            var excludedSet = new HashSet<int>();
            if (excludedVmIds != null)
            {
                foreach (var s in excludedVmIds)
                    if (int.TryParse(s, out var id)) excludedSet.Add(id);
            }

            int jobId = 0;

            async Task<bool> SkipDeletedVmAsync(ProxmoxVM vm, CancellationToken token)
            {
                if (deletedVms.ContainsKey(vm.Id)) return true;
                if (cluster == null || !await ConfirmBackupVmDeletedAsync(cluster, vm, token)) return false;
                if (deletedVms.TryAdd(vm.Id, 1))
                {
                    vmHadWarnings.TryRemove(vm.Id, out _);
                    _logger.LogInformation("Backup job {JobId}: VM {VmId} was deleted during backup; skipping.", jobId, vm.Id);
                    if (vmRows.TryGetValue(vm.Id, out var row))
                    {
                        try
                        {
                            await _jobs.MarkVmSkippedAsync(row, "VM deleted during backup", token);
                            await _jobs.LogVmAsync(row, "VM deleted during backup; skipped.", "Info", token);
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            _logger.LogWarning(ex, "Could not record skipped status for deleted VM {VmId}.", vm.Id);
                        }
                    }
                }
                return true;
            }

            // Finalization tracking
            string? finalStatus = null;          // e.g. "Completed", "Completed with warnings", "Failed"
            string? finalErrorMessage = null;

            // Helper: detect transient Proxmox snapshot errors
            static bool IsTransientProxmoxSnapshotError(Exception ex)
            {
                var msg = ex.ToString();
                return msg.Contains("got no worker upid", StringComparison.OrdinalIgnoreCase) ||
                       msg.Contains("start worker failed", StringComparison.OrdinalIgnoreCase) ||
                       msg.Contains("VM is locked (snapshot)", StringComparison.OrdinalIgnoreCase) ||
                       msg.Contains("VM is locked", StringComparison.OrdinalIgnoreCase) ||
                       (msg.Contains("snapshot", StringComparison.OrdinalIgnoreCase) && msg.Contains("locked", StringComparison.OrdinalIgnoreCase));
            }

            // Helper: retry wrapper
            static async Task<T> RetryAsync<T>(
                Func<Task<T>> action,
                Func<Exception, bool> isTransient,
                CancellationToken token,
                int maxAttempts = 5,
                int maxDelayMs = 15000)
            {
                var delayMs = 1000;

                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    token.ThrowIfCancellationRequested();

                    try
                    {
                        return await action();
                    }
                    catch (Exception ex) when (attempt < maxAttempts && isTransient(ex))
                    {
                        var jitter = Random.Shared.Next(0, 250);
                        await Task.Delay(delayMs + jitter, token);
                        delayMs = Math.Min(delayMs * 2, maxDelayMs);
                    }
                }

                // last attempt (throws if fails)
                return await action();
            }

            // Helper: safely mark a VM warning
            void MarkVmWarning(int vmid)
            {
                hadWarnings = true;
                vmHadWarnings.TryAdd(vmid, 1);
            }

            try
            {
                jobId = await _jobs.CreateJobAsync(
                    type: "Backup",
                    relatedVm: proxmoxStorageId,
                    payloadJson: JsonSerializer.Serialize(new { storageName = proxmoxStorageId, label, excludedCount = excludedSet.Count, scheduleId }),
                    ct);

                // ---- Resolve SelectedNetappVolumeId / Disabled enforcement ----
                using (var db0 = await _dbf.CreateDbContextAsync(ct))
                {
                    SelectedNetappVolumes? sel = null;

                    if (selectedNetappVolumeId is int selId && selId > 0)
                    {
                        sel = await db0.SelectedNetappVolumes
                            .AsNoTracking()
                            .FirstOrDefaultAsync(v => v.Id == selId, ct);

                        var check = ValidateSelectedVolumeRow(sel, null);
                        if (check.error is not null)
                             await FailAndThrowAsync(jobId, proxmoxStorageId, label, check.error, scheduleId, ct);

                        if (check.row is null)
                             await FailAndThrowAsync(jobId, proxmoxStorageId, label, "SelectedNetappVolumeId not found.", scheduleId, ct);

                        var row = check.row;

                        if (!string.IsNullOrWhiteSpace(effectiveVolumeUuid) &&
                            !string.IsNullOrWhiteSpace(row.Uuid) &&
                            !string.Equals(effectiveVolumeUuid, row.Uuid, StringComparison.OrdinalIgnoreCase))
                        {
                             await FailAndThrowAsync(
                                jobId, proxmoxStorageId, label,
                                $"Volume UUID mismatch for '{row.VolumeName}' on controller {row.NetappControllerId}: param='{effectiveVolumeUuid}', db='{row.Uuid}'.",
                                scheduleId, ct);
                        }

                        netappVolumeName = row.VolumeName;
                        effectiveNetappControllerId = row.NetappControllerId;

                        if (string.IsNullOrWhiteSpace(effectiveVolumeUuid) && !string.IsNullOrWhiteSpace(row.Uuid))
                            effectiveVolumeUuid = row.Uuid;

                        if (string.IsNullOrWhiteSpace(svmName) && !string.IsNullOrWhiteSpace(row.Vserver))
                            svmName = row.Vserver;
                    }
                    else
                    {
                        sel = await db0.SelectedNetappVolumes
                            .AsNoTracking()
                            .FirstOrDefaultAsync(v =>
                                v.Disabled != true &&
                                v.NetappControllerId == netappControllerId &&
                                v.VolumeName == storageName,
                                ct);

                        var check = ValidateSelectedVolumeRow(sel, storageName);
                        if (check.error is not null)
                             await FailAndThrowAsync(jobId, proxmoxStorageId, label, check.error, scheduleId, ct);

                        var row = check.row;
                        if (row != null)
                        {
                            if (!string.IsNullOrWhiteSpace(effectiveVolumeUuid) &&
                                !string.IsNullOrWhiteSpace(row.Uuid) &&
                                !string.Equals(effectiveVolumeUuid, row.Uuid, StringComparison.OrdinalIgnoreCase))
                            {
                                 await FailAndThrowAsync(
                                    jobId, proxmoxStorageId, label,
                                    $"Volume UUID mismatch for '{storageName}' on controller {netappControllerId}: param='{effectiveVolumeUuid}', db='{row.Uuid}'.",
                                    scheduleId, ct);
                            }

                            netappVolumeName = row.VolumeName;
                            effectiveNetappControllerId = row.NetappControllerId;

                            if (string.IsNullOrWhiteSpace(effectiveVolumeUuid) && !string.IsNullOrWhiteSpace(row.Uuid))
                                effectiveVolumeUuid = row.Uuid;

                            if (string.IsNullOrWhiteSpace(svmName) && !string.IsNullOrWhiteSpace(row.Vserver))
                                svmName = row.Vserver;
                        }
                    }
                }

                // ---- Fallback: use Query DB to resolve UUID + NetApp volume name ----
                if (string.IsNullOrWhiteSpace(effectiveVolumeUuid) || string.IsNullOrWhiteSpace(netappVolumeName))
                {
                    await using var qdb0 = await _qdbf.CreateAsync(ct);

                    var invUuid = await qdb0.InventoryStorages
                        .AsNoTracking()
                        .Where(s => s.ClusterId == clusterId && s.StorageId == proxmoxStorageId)
                        .Select(s => s.NetappVolumeUuid)
                        .FirstOrDefaultAsync(ct);

                    if (!string.IsNullOrWhiteSpace(invUuid))
                        effectiveVolumeUuid ??= invUuid;

                    if (!string.IsNullOrWhiteSpace(effectiveVolumeUuid) &&
                        (string.IsNullOrWhiteSpace(netappVolumeName) || effectiveNetappControllerId == 0))
                    {
                        var nav = await qdb0.InventoryNetappVolumes
                            .AsNoTracking()
                            .FirstOrDefaultAsync(v => v.VolumeUuid == effectiveVolumeUuid, ct);

                        if (nav != null)
                        {
                            netappVolumeName ??= nav.VolumeName;
                            if (effectiveNetappControllerId == 0)
                                effectiveNetappControllerId = nav.NetappControllerId;
                            if (string.IsNullOrWhiteSpace(svmName))
                                svmName = nav.SvmName;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(netappVolumeName))
                    netappVolumeName = proxmoxStorageId;

                using (var db = await _dbf.CreateDbContextAsync(ct))
                {
                    cluster = await db.ProxmoxClusters
                        .Include(c => c.Hosts)
                        .AsNoTracking()
                        .FirstOrDefaultAsync(c => c.Id == clusterId, ct);
                }
                if (cluster == null)
                     await FailAndThrowAsync(jobId, proxmoxStorageId, label, $"Cluster with ID {clusterId} not found.", scheduleId, ct);

                var storageWithVms = await _invCache.GetEligibleBackupStorageWithVMsAsync(
                    cluster,
                    effectiveNetappControllerId,
                    new[] { proxmoxStorageId },
                    ct);

                if (!storageWithVms.TryGetValue(proxmoxStorageId, out vms) || vms is null || vms.Count == 0)
                {
                     await FailAndThrowAsync(jobId, proxmoxStorageId, label,
                        $"No VMs found in storage '{proxmoxStorageId}'. (Tip: ensure storage name is correct and mounted on at least one online host.)",
                        scheduleId, ct);
                }

                if (cluster.Hosts == null || !cluster.Hosts.Any())
                     await FailAndThrowAsync(jobId, proxmoxStorageId, label, "Cluster not properly configured.", scheduleId, ct);

                // Create per-VM rows
                vmRows.EnsureCapacity(vms.Count);
                foreach (var vm in vms)
                {
                    var rowId = await _jobs.BeginVmAsync(jobId, vm.Id, vm.Name, vm.HostName, proxmoxStorageId, ct);
                    vmRows[vm.Id] = rowId;
                }

                var statusMap = new ConcurrentDictionary<int, string>();
                var blockedSnapshotReasons = new ConcurrentDictionary<int, string>();
                var expectedVmdkSnapshotSkips = new ConcurrentDictionary<int, byte>();
                bool snapChainActive = false;
                var savedConfigs = new ConcurrentDictionary<int, string>();
                var configErrors = new ConcurrentDictionary<int, string>();
                SnapshotResult snapshotResult;
                bool cleanupEligible = false;
                var cleanupVms = vms.Where(vm => !excludedSet.Contains(vm.Id)).DistinctBy(vm => vm.Id).OrderBy(vm => vm.Id).ToList();
                try
                {
                    // Acquire in VMID order before readiness/preparation. Jobs with
                    // disjoint VMs can still run in parallel, including across datastores.
                    bool waitingForVmGate = false;
                    using (var gateCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.ApplicationStopping))
                    {
                        foreach (var vm in cleanupVms)
                        {
                            var gate = VmBackupGates.GetOrAdd((clusterId, vm.Id), _ => new SemaphoreSlim(1, 1));
                            while (!await gate.WaitAsync(TimeSpan.FromSeconds(1), gateCancellation.Token))
                            {
                                await using var db = await _dbf.CreateDbContextAsync(gateCancellation.Token);
                                if (await db.Jobs.AsNoTracking().AnyAsync(x => x.Id == jobId && x.Status == "Cancelled", gateCancellation.Token))
                                    throw new OperationCanceledException("Backup was cancelled while waiting for another VM backup.", gateCancellation.Token);
                                if (!waitingForVmGate)
                                {
                                    var changed = await db.Jobs.Where(x => x.Id == jobId && x.Status == "Running")
                                        .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, WaitingForVmBackupGatesStatus), gateCancellation.Token);
                                    if (changed != 1)
                                        throw new OperationCanceledException("Backup was cancelled while waiting for another VM backup.", gateCancellation.Token);
                                    waitingForVmGate = true;
                                    _logger.LogInformation("Backup job {JobId} is waiting for another backup of VM {VmId}.", jobId, vm.Id);
                                }
                            }
                            heldVmGates.Add(gate);
                        }
                        if (waitingForVmGate)
                        {
                            await using var db = await _dbf.CreateDbContextAsync(gateCancellation.Token);
                            var changed = await db.Jobs.Where(x => x.Id == jobId && x.Status == WaitingForVmBackupGatesStatus)
                                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "Running"), gateCancellation.Token);
                            if (changed != 1)
                                throw new OperationCanceledException("Backup was cancelled while waiting for another VM backup.", gateCancellation.Token);
                        }
                    }
                    // Wait for ONTAP before pausing VMs or creating Proxmox snapshots.
                    bool reportedCloneWait = false;
                    using (var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.ApplicationStopping))
                    {
                        effectiveVolumeUuid = await _netAppSnapshotService.WaitForBackupSnapshotReadyAsync(
                            effectiveNetappControllerId, netappVolumeName!, effectiveVolumeUuid, svmName,
                            TimeSpan.FromMinutes(_throttles.CurrentValue.OntapCloneWaitTimeoutMinutes),
                            async token =>
                            {
                                await using var db = await _dbf.CreateDbContextAsync(token);
                                if (await db.Jobs.AsNoTracking().AnyAsync(x => x.Id == jobId && x.Status == "Cancelled", token))
                                    throw new OperationCanceledException("Backup was cancelled while waiting for ONTAP file clones.", token);
                            },
                            async (count, token) =>
                            {
                                token.ThrowIfCancellationRequested();
                                if (reportedCloneWait) return;
                                _logger.LogInformation("Backup job {JobId} is waiting for ONTAP file-clone splits/SIS snapshot owners ({Count} outstanding). No Proxmox snapshots have been requested.",
                                    jobId, count);
                                await using var db = await _dbf.CreateDbContextAsync(token);
                                await db.Jobs.Where(x => x.Id == jobId && x.Status == "Running")
                                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, WaitingForOntapClonesStatus), token);
                                reportedCloneWait = true;
                            }, waitCancellation.Token);
                    }
                    if (reportedCloneWait)
                    {
                        await using var db = await _dbf.CreateDbContextAsync(ct);
                        var resumed = await db.Jobs.Where(x => x.Id == jobId && x.Status == WaitingForOntapClonesStatus)
                            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "Running"), ct);
                        if (resumed != 1)
                            throw new OperationCanceledException("Backup was cancelled while waiting for ONTAP file clones.", ct);
                    }

                    cleanupEligible = true;
                    _logger.LogInformation("Backup job {JobId}: ONTAP file-clone readiness confirmed for volume {VolumeUuid}. Starting VM preparation.", jobId, effectiveVolumeUuid);

                    // Share each storage definition read across the current backup attempt.
                    var chainModes = new ConcurrentDictionary<string, Lazy<Task<bool>>>(StringComparer.Ordinal);
                    Task<bool> ReadChainModeAsync(string storageId) => chainModes.GetOrAdd(storageId,
                        id => new Lazy<Task<bool>>(() => _snapChains.IsSnapshotChainActiveFromDefAsync(cluster!, id, ct))).Value;

                    try
                    {
                        snapChainActive = await ReadChainModeAsync(proxmoxStorageId);
                        _logger.LogInformation("Snapshot-as-volume-chain on '{Storage}': {Active}",
                            proxmoxStorageId, snapChainActive);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        snapChainActive = false;
                        _logger.LogWarning(ex, "Could not determine snapshot-as-volume-chain state for storage '{Storage}'. Recording false.",
                            proxmoxStorageId);
                    }

                    // Power status (throttled)
                    statusMap.Clear();
                    blockedSnapshotReasons.Clear();
                    expectedVmdkSnapshotSkips.Clear();
                    // Excluded VMIDs may no longer exist in Proxmox. Do not query their
                    // power state: they are already recorded as skipped below.
                    await Parallel.ForEachAsync(
                        vms.Where(vm => !excludedSet.Contains(vm.Id)),
                        new ParallelOptions { MaxDegreeOfParallelism = _throttles.CurrentValue.MaxParallelVmStatus, CancellationToken = ct },

                        async (vm, token) =>
                        {
                            try
                            {
                                var st = await _proxmoxService.GetVmStatusAsync(cluster, vm.HostName, vm.HostAddress, vm.Id, token);
                                if (string.IsNullOrWhiteSpace(st))
                                    throw new InvalidDataException("Proxmox did not return a VM power status.");
                                statusMap[vm.Id] = st;
                            }
                            catch (Exception ex) when (!token.IsCancellationRequested)
                            {
                                if (await SkipDeletedVmAsync(vm, token)) return;
                                var reason = $"VM power status could not be verified on '{vm.HostName}': {ex.Message}";
                                statusFailures[vm.Id] = reason;
                                MarkVmWarning(vm.Id);
                                await _jobs.MarkVmFailureAsync(vmRows[vm.Id], reason, token);
                                await _jobs.LogVmAsync(vmRows[vm.Id], reason, "Error", token);
                                _logger.LogWarning(ex, "Backup job {JobId}: skipping unverified VM {VmId}.", jobId, vm.Id);
                            }
                        });

                    // 3) Pause (IO-freeze) — sequential; if one fails, continue
                    if (isApplicationAware && enableIoFreeze)
                    {
                        foreach (var vm in vms)
                        {
                            if (excludedSet.Contains(vm.Id) || deletedVms.ContainsKey(vm.Id) || statusFailures.ContainsKey(vm.Id)) continue;

                            var isStopped = statusMap.TryGetValue(vm.Id, out var st) &&
                                            string.Equals(st, "stopped", StringComparison.OrdinalIgnoreCase);
                            if (isStopped) continue;

                            try
                            {
                                if (!await _proxmoxService.PauseVmAsync(cluster, vm.HostName, vm.HostAddress, vm.Id,
                                    () =>
                                    {
                                        pausedVmIds.Add(vm.Id);
                                    }, ct))
                                    continue;
                                await _jobs.SetIoFreezeResultAsync(vmRows[vm.Id], attempted: true, succeeded: true, wasRunning: true, ct);
                                await _jobs.LogVmAsync(vmRows[vm.Id], "IO freeze requested", "Info", ct);
                            }
                            catch (Exception ex) when (!ct.IsCancellationRequested)
                            {
                                if (await SkipDeletedVmAsync(vm, ct))
                                {
                                    pausedVmIds.Remove(vm.Id);
                                    continue;
                                }
                                await _jobs.SetIoFreezeResultAsync(vmRows[vm.Id], attempted: true, succeeded: false, wasRunning: true, ct);
                                await _jobs.LogVmAsync(vmRows[vm.Id], $"IO freeze failed: {ex.Message}", "Warning", ct);
                                _logger.LogWarning(ex, "Pause failed for VM {VmId} on {Host}", vm.Id, vm.HostName);
                                MarkVmWarning(vm.Id);
                            }
                        }

                        if (pausedVmIds.Count > 0)
                            await _jobs.UpdateJobStatusAsync(jobId, "Paused VMs", null, ct);
                    }

                    // 4) Proxmox snapshots (optional)
                    // Unique to this backup attempt, retaining the restore-recognized prefix.
                    var nonce = Guid.NewGuid().ToString("N")[..12];
                    var proxmoxSnapshotName = $"BareProx-{jobId}-{nonce}";

                    if (isApplicationAware && useProxmoxSnapshot)
                    {
                        await _jobs.UpdateJobStatusAsync(jobId, "Creating Proxmox snapshots", null, ct);

                        var eligible = vms.Where(vm =>
                        {
                            if (excludedSet.Contains(vm.Id) || deletedVms.ContainsKey(vm.Id) || statusFailures.ContainsKey(vm.Id)) return false;
                            var st = statusMap.TryGetValue(vm.Id, out var s) ? s : "";
                            if (string.Equals(st, "stopped", StringComparison.OrdinalIgnoreCase)) return false;
                            return true;
                        }).ToList();

                        await Parallel.ForEachAsync(
                            eligible,
                            new ParallelOptions { MaxDegreeOfParallelism = _throttles.CurrentValue.MaxParallelProxmoxSnapshotCreates, CancellationToken = ct },
                            async (vm, token) =>
                            {
                                // Per-node serialize create+wait (this is the big win)
                                using var nodeGate = await _gateManager.AcquireCreateAsync(vm.HostName, token);
                                try
                                {
                                    // VM lock poll (best-effort)
                                    try
                                    {
                                        await WaitForVmUnlockedAsync(
                                            cluster!,
                                            vm,
                                            timeout: TimeSpan.FromMinutes(5),
                                            pollInterval: TimeSpan.FromMilliseconds(750),
                                            ct: token);
                                    }
                                    catch (Exception ex)
                                    {
                                        _logger.LogDebug(ex, "Lock polling failed for VM {VmId} (continuing).", vm.Id);
                                    }

                                    string? blockReason = null;
                                    bool expectedVmdkSkip = false;
                                    try
                                    {
                                        var (hasVmdk, tpmStorage) = await _proxmoxService.GetVmSnapshotCompatibilityAsync(cluster!, vm, token);
                                        expectedVmdkSkip = hasVmdk;
                                        if (tpmStorage is not null && await ReadChainModeAsync(tpmStorage))
                                        {
                                            blockReason = $"TPM state is on '{tpmStorage}', which uses snapshots as volume chains. " +
                                                "Proxmox cannot delete the newest TPM snapshot while the VM is running.";
                                        }
                                    }
                                    catch (Exception ex) when (!token.IsCancellationRequested)
                                    {
                                        if (await SkipDeletedVmAsync(vm, token)) return;
                                        _logger.LogWarning(ex, "Could not verify TPM snapshot compatibility for VM {VmId} on {Host}.",
                                            vm.Id, vm.HostName);
                                        blockReason = "Could not verify the active disk format and TPM datastore snapshot mode.";
                                    }

                                    if (blockReason is not null)
                                    {
                                        var reason = $"Proxmox snapshot disabled: {blockReason}";
                                        blockedSnapshotReasons[vm.Id] = reason;
                                        MarkVmWarning(vm.Id);
                                        await _jobs.LogVmAsync(vmRows[vm.Id],
                                            $"{reason} Continuing with the ONTAP backup.",
                                            "Warning", token);
                                        return;
                                    }

                                    if (expectedVmdkSkip)
                                    {
                                        expectedVmdkSnapshotSkips.TryAdd(vm.Id, 1);
                                        await _jobs.LogVmAsync(vmRows[vm.Id],
                                            "Proxmox snapshot skipped: VMDK disks use an ONTAP-only snapshot without memory capture.",
                                            "Info", token);
                                        return;
                                    }

                                    // Create snapshot with retry for "worker failed"/"locked"
                                    // Never delete a pre-existing snapshot, even on a name collision.
                                    if (await _proxmoxSnapshotsService.SnapshotExistsAsync(
                                        cluster!, vm.HostName, vm.HostAddress, vm.Id, proxmoxSnapshotName, token))
                                        throw new InvalidOperationException("Backup snapshot name already exists.");
                                    await _jobs.MarkVmSnapshotRequestedAsync(vmRows[vm.Id], proxmoxSnapshotName, null, token);
                                    proxmoxSnapshotNames[vm.Id] = proxmoxSnapshotName;
                                    string? upid = null;
                                    string? createError = null;
                                    try
                                    {
                                        upid = await RetryAsync(
                                            async () => await _proxmoxSnapshotsService.CreateSnapshotAsync(
                                                cluster!, vm.HostName, vm.HostAddress, vm.Id,
                                                proxmoxSnapshotName,
                                                "Backup created via BareProx",
                                                withMemory,
                                                dontTrySuspend,
                                                token),
                                            IsTransientProxmoxSnapshotError,
                                            token);
                                    }
                                    catch (Exception ex) when (!token.IsCancellationRequested)
                                    {
                                        // The request may have succeeded despite a lost response
                                        // (including a transport timeout or an "already used" error on retry).
                                        createError = ex.Message;
                                        _logger.LogWarning(ex, "Snapshot create response was unsuccessful for VM {VmId}; checking actual state.", vm.Id);
                                    }

                                    await _jobs.MarkVmSnapshotRequestedAsync(vmRows[vm.Id], proxmoxSnapshotName, upid, token);
                                    await _jobs.LogVmAsync(vmRows[vm.Id], $"Snapshot requested (UPID={upid ?? "n/a"})", "Info", token);

                                    // Wait ONCE when a task ID exists; otherwise use the same
                                    // exact-name + unlocked post-check as an unsuccessful task.
                                    var ok = !string.IsNullOrWhiteSpace(upid) &&
                                        await _proxmoxOps.WaitForTaskCompletionAsync(
                                            cluster!, vm.HostName, vm.HostAddress, upid,
                                            TimeSpan.FromMinutes(_throttles.CurrentValue.ProxmoxSnapshotWaitTimeoutMinutes),
                                            _logger, token);
                                    var outcome = createError != null ? $"Snapshot create returned an error ({createError})"
                                        : string.IsNullOrWhiteSpace(upid) ? "Snapshot create returned no UPID"
                                        : "Snapshot wait timed out/not-OK";

                                    if (!ok)
                                    {
                                        if (await SkipDeletedVmAsync(vm, token)) return;
                                        // Post-check (FAST) instead of waiting again.
                                        bool snapExists = false;
                                        string? lockState = null;

                                        try
                                        {
                                            snapExists = await _proxmoxSnapshotsService.SnapshotExistsAsync(
                                                cluster!, vm.HostName, vm.HostAddress, vm.Id, proxmoxSnapshotName, token);
                                        }
                                        catch (Exception ex)
                                        {
                                            _logger.LogDebug(ex, "Post-check SnapshotExistsAsync failed for VM {VmId}", vm.Id);
                                        }

                                        try
                                        {
                                            lockState = await ReadBackupVmLockAsync(cluster!, vm, token);
                                        }
                                        catch (Exception ex)
                                        {
                                            lockState = "unverified";
                                            _logger.LogDebug(ex, "Post-check VM lock verification failed for VM {VmId}", vm.Id);
                                        }

                                        if (snapExists && string.IsNullOrWhiteSpace(lockState))
                                        {
                                            // Task wait timed out/not-ok, but snapshot exists => treat as success with warning
                                            MarkVmWarning(vm.Id);
                                            await _jobs.LogVmAsync(vmRows[vm.Id],
                                                $"{outcome}, but snapshot exists and VM is unlocked (treating as success).",
                                                "Warning", token);

                                            ok = true;
                                        }
                                        else if (!string.IsNullOrWhiteSpace(lockState))
                                        {
                                            // Unknown/transient-ish state (still locked) => warning, keep ok=false
                                            MarkVmWarning(vm.Id);
                                            await _jobs.LogVmAsync(vmRows[vm.Id],
                                                $"{outcome}; VM lock status is {lockState}.",
                                                "Warning", token);

                                            ok = false;
                                        }
                                        else
                                        {
                                            // Real failure: no snapshot, no lock
                                            await _jobs.LogVmAsync(vmRows[vm.Id],
                                                $"{outcome}; snapshot completion not verified.",
                                                "Error", token);

                                            MarkVmWarning(vm.Id);
                                            ok = false;
                                        }
                                    }

                                    if (ok && !await _proxmoxSnapshotsService.SnapshotExistsAsync(
                                        cluster!, vm.HostName, vm.HostAddress, vm.Id, proxmoxSnapshotName, token))
                                    {
                                        if (await SkipDeletedVmAsync(vm, token)) return;
                                        MarkVmWarning(vm.Id);
                                        await _jobs.LogVmAsync(vmRows[vm.Id], "Proxmox snapshot creation could not be verified.", "Warning", token);
                                        ok = false;
                                    }
                                    if (ok)
                                    {
                                        completedSnapshotVmIds.TryAdd(vm.Id, 1);

                                        await _jobs.MarkVmSnapshotTakenAsync(vmRows[vm.Id], token);
                                        await _jobs.LogVmAsync(vmRows[vm.Id], "Snapshot completed", "Info", token);
                                    }
                                }
                                catch (Exception ex) when (!token.IsCancellationRequested)
                                {
                                    if (await SkipDeletedVmAsync(vm, token)) return;
                                    await _jobs.LogVmAsync(vmRows[vm.Id], $"Snapshot failed: {ex.Message}", "Error", token);
                                    _logger.LogWarning(ex, "Snapshot create/wait failed for VM {VmId}", vm.Id);
                                    MarkVmWarning(vm.Id);
                                }
                            });

                        await _jobs.UpdateJobStatusAsync(jobId, "Proxmox snapshot phase completed", null, ct);
                    }

                    // Never take a storage snapshot while a submitted Proxmox
                    // snapshot operation has an unconfirmed outcome.
                    foreach (var vm in vms.Where(vm => proxmoxSnapshotNames.ContainsKey(vm.Id) &&
                        !completedSnapshotVmIds.ContainsKey(vm.Id) && !deletedVms.ContainsKey(vm.Id)))
                        await SkipDeletedVmAsync(vm, ct);
                    if (proxmoxSnapshotNames.Keys.Any(id => !completedSnapshotVmIds.ContainsKey(id) && !deletedVms.ContainsKey(id)))
                        throw new InvalidOperationException("Proxmox snapshot creation could not be confirmed for every attempted VM. Cleaning up before failing the backup.");

                    // 5a) NetApp snapshot (storage-wide)
                    LogUuidFallbackIfNeeded(effectiveVolumeUuid, effectiveNetappControllerId, netappVolumeName!);

                    await _jobs.UpdateJobStatusAsync(jobId, "Creating NetApp snapshot", null, ct);
                    snapshotResult = await _netAppSnapshotService.CreateSnapshotAsync(
                        effectiveNetappControllerId,
                        netappVolumeName!,
                        label,
                        snapLocking: enableLocking,
                        lockRetentionCount: enableLocking ? lockRetentionCount : null,
                        lockRetentionUnit: enableLocking ? lockRetentionUnit : null,
                        volumeUuid: effectiveVolumeUuid,
                        svmName: svmName,
                        ct: ct,
                        verifyBackupCloneReadiness: true);
                    if (snapshotResult.Success)
                    {
                        createdSnapshotName = snapshotResult.SnapshotName;
                        await _jobs.UpdateJobStatusAsync(jobId, "NetApp snapshot created", null, ct);
                        foreach (var vm in vms)
                            await _jobs.LogVmAsync(vmRows[vm.Id], $"Storage snapshot created: {snapshotResult.SnapshotName}", "Info", ct);
                    }
                    else
                        _logger.LogWarning("Backup job {JobId}: ONTAP snapshot failed. Cleaning up Proxmox snapshots: {Reason}", jobId, snapshotResult.ErrorMessage);
                }
                catch (NativeOntapSnapshotCloneBusyRejectedException ex)
                {
                    _logger.LogWarning(ex, "Backup job {JobId}: ONTAP clone activity began after preflight. Cleaning up; this backup will not restart.", jobId);
                    throw;
                }
                finally
                {
                    // Always release guest preparation immediately after the storage
                    // snapshot attempt (or a failed/cancelled preparation). Never wait
                    // for indexing, backup-record validation or SnapMirror replication.
                    using (var resumeCts = new CancellationTokenSource(TimeSpan.FromMinutes(10)))
                        await ResumeBackupGuestsAsync(cluster!, vms, pausedVmIds, resumeCts.Token, deletedVms, SkipDeletedVmAsync);

                    foreach (var id in pausedVmIds)
                    {
                        MarkVmWarning(id);
                        _logger.LogWarning("Backup job {JobId}: resume could not be confirmed for VM {VmId}.", jobId, id);
                    }

                    // Capture the configuration while snapshot sections still exist, but
                    // after releasing I/O freeze. Only a successful storage snapshot
                    // needs restore metadata. Cancellation must not bypass cleanup.
                    if (createdSnapshotName != null)
                    {
                        try
                        {
                            await Parallel.ForEachAsync(vms.Where(vm => !deletedVms.ContainsKey(vm.Id) && !statusFailures.ContainsKey(vm.Id)),
                                new ParallelOptions { MaxDegreeOfParallelism = _throttles.CurrentValue.MaxParallelVmStatus, CancellationToken = ct },
                                async (vm, token) =>
                                {
                                    try
                                    {
                                        var config = await _proxmoxService.GetVmConfigAsync(cluster!, vm.HostName, vm.Id, token);
                                        using var json = JsonDocument.Parse(config);
                                        if (!json.RootElement.TryGetProperty("config", out var current) ||
                                            current.ValueKind != JsonValueKind.Object || !current.EnumerateObject().Any())
                                            throw new InvalidDataException("Proxmox returned an empty VM configuration.");
                                        savedConfigs[vm.Id] = config;
                                    }
                                    catch (Exception ex) when (!token.IsCancellationRequested)
                                    {
                                        if (!excludedSet.Contains(vm.Id) && await SkipDeletedVmAsync(vm, token)) return;
                                        configErrors[vm.Id] = ex.Message;
                                        if (excludedSet.Contains(vm.Id))
                                            _logger.LogInformation("Excluded VM {VmId}: configuration capture skipped after error: {Reason}", vm.Id, ex.Message);
                                        else
                                            MarkVmWarning(vm.Id);
                                    }
                                });
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            _logger.LogInformation("Backup job {JobId}: configuration capture cancelled; snapshot cleanup will continue.", jobId);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Backup job {JobId}: configuration capture interrupted; snapshot cleanup will continue.", jobId);
                            hadWarnings = true;
                        }
                    }

                    // Sweep every included VM, even when no new Proxmox snapshot
                    // was requested (e.g. powered off, VMDK/TPM skip or storage-only).
                    // Never modify VMs if initial ONTAP readiness was not confirmed.
                    var cleanupCandidates = cleanupVms.Where(vm => !deletedVms.ContainsKey(vm.Id) && !statusFailures.ContainsKey(vm.Id)).ToList();
                    if (cleanupEligible && cleanupCandidates.Count > 0)
                    {
                        try
                        {
                            await _jobs.UpdateJobStatusAsync(jobId, "Cleaning up Proxmox snapshots", null, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Could not update cleanup status for backup job {JobId}.", jobId);
                        }

                        var verified = new HashSet<int>();
                        using (var cleanupCts = new CancellationTokenSource(TimeSpan.FromMinutes(_throttles.CurrentValue.CleanupBudgetMinutes)))
                        {
                            try
                            {
                                verified = await CleanupProxmoxSnapshotsWithResultsAsync(
                                    cluster!, cleanupCandidates, proxmoxSnapshotNames, completedSnapshotVmIds, cleanupCts.Token,
                                    _throttles.CurrentValue.MaxParallelProxmoxSnapshotDeletes,
                                    _throttles.CurrentValue.DelayBetweenDeletesMs,
                                    SkipDeletedVmAsync,
                                    async (vmid, name) =>
                                    {
                                        try
                                        {
                                            await _jobs.LogVmAsync(vmRows[vmid], $"Proxmox snapshot deleted (verified): {name}", "Info", CancellationToken.None);
                                        }
                                        catch (Exception ex)
                                        {
                                            _logger.LogWarning(ex, "Could not record deletion of snapshot {Snapshot} for VM {VmId}.", name, vmid);
                                        }
                                    });
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Proxmox snapshot cleanup interrupted for backup job {JobId}.", jobId);
                            }
                        }

                        foreach (var vm in cleanupCandidates.Where(vm => !verified.Contains(vm.Id) && !deletedVms.ContainsKey(vm.Id)))
                        {
                            MarkVmWarning(vm.Id);
                            try
                            {
                                await _jobs.LogVmAsync(vmRows[vm.Id],
                                    "Proxmox BareProx snapshot cleanup NOT verified. Inspect remaining snapshots and pending tasks.",
                                    "Warning", CancellationToken.None);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Could not record cleanup warning for VM {VmId}.", vm.Id);
                            }
                        }
                        _logger.LogInformation("Proxmox snapshot cleanup: VMs checked={Checked}, all BareProx snapshots absent={Verified}, deleted VMs skipped={Deleted}, job={JobId}.",
                            cleanupCandidates.Count, verified.Count, deletedVms.Count, jobId);
                    }
                    if (pausedVmIds.Count == 0)
                        ReleaseVmGates();
                }

                // Mark skipped
                foreach (var vm in vms)
                {
                    var rowId = vmRows[vm.Id];

                    if (deletedVms.ContainsKey(vm.Id))
                    {
                        await _jobs.MarkVmSkippedAsync(rowId, "VM deleted during backup", ct);
                        skippedCount++;
                        continue;
                    }
                    if (statusFailures.ContainsKey(vm.Id)) continue;

                    if (excludedSet.Contains(vm.Id))
                    {
                        await _jobs.MarkVmSkippedAsync(rowId, "Excluded by user", ct);
                        skippedCount++;
                        continue;
                    }

                    var st = statusMap.TryGetValue(vm.Id, out var s) ? s : "";
                    if (string.Equals(st, "stopped", StringComparison.OrdinalIgnoreCase))
                    {
                        await _jobs.MarkVmSkippedAsync(rowId, "VM is powered off", ct);
                        skippedCount++;
                    }
                }

                if (!snapshotResult.Success)
                     await FailAndThrowAsync(jobId, proxmoxStorageId, label, snapshotResult.ErrorMessage, scheduleId, ct);

                // Persist backup records only after the temporary snapshot cleanup phase.
                await _jobs.UpdateJobStatusAsync(jobId, "Saving backup records", null, ct);
                foreach (var vm in vms)
                {
                    if (deletedVms.ContainsKey(vm.Id) || statusFailures.ContainsKey(vm.Id)) continue;
                    var isStopped = statusMap.TryGetValue(vm.Id, out var st) &&
                                    string.Equals(st, "stopped", StringComparison.OrdinalIgnoreCase);
                    var isExcluded = excludedSet.Contains(vm.Id);

                    var snapshotBlocked = blockedSnapshotReasons.ContainsKey(vm.Id) ||
                        expectedVmdkSnapshotSkips.ContainsKey(vm.Id);
                    var perVmFreeze = !isExcluded && !isStopped && enableIoFreeze;
                    var perVmIsAppAware = !isExcluded && !isStopped && isApplicationAware &&
                        (!snapshotBlocked || perVmFreeze);
                    var perVmUseProxSnap = !isExcluded && !isStopped && completedSnapshotVmIds.ContainsKey(vm.Id);
                    var perVmWithMemory = perVmUseProxSnap && withMemory;

                    try
                    {
                        if (!savedConfigs.TryGetValue(vm.Id, out var cfg))
                        {
                            var reason = configErrors.GetValueOrDefault(vm.Id) ?? "VM configuration was not captured.";
                            if (isExcluded)
                            {
                                await _jobs.LogVmAsync(vmRows[vm.Id], $"Excluded VM configuration not recorded: {reason}", "Info", ct);
                                continue;
                            }
                            throw new InvalidDataException(reason);
                        }
                        // A storage snapshot alone is not proof of a complete
                        // retained VMDK backup. Verify the descriptor and actual
                        // extent inside that exact snapshot before recording it.
                        if (RetainedVmdkBackupLayout.HasVmdk(cfg))
                        {
                            if (!Guid.TryParse(effectiveVolumeUuid, out var verifiedVolume) || verifiedVolume == Guid.Empty)
                                throw new InvalidDataException("Retained VMDK backup requires an exact ONTAP volume UUID.");
                            var refs = RetainedVmdkBackupLayout.ReadDisks(cfg, vm.Id);
                            if (refs.Length == 0 || refs.Any(d => d.Storage != proxmoxStorageId))
                                throw new InvalidDataException("Retained VMDK backup requires all disks on the backed-up datastore.");
                            var mounts = await _volumeService.GetVolumesWithMountInfoByUuidAsync(
                                effectiveNetappControllerId, verifiedVolume.ToString("D"), ct);
                            using var ssh = new BareProx.Services.ProxmoxSshClient(BareProx.Services.ProxmoxSshAccess.FindHost(cluster!, vm.HostAddress, vm.HostName), cluster!, _encryption);
                            await ssh.ConnectAsync(ct);
                            if (!string.Equals(await RestoreService.RunRestoreCommandAsync(ssh, "hostname -s", ct),
                                vm.HostName, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Backup SSH host differs from the VM owner.");
                            string path = await RestoreService.RunRestoreCommandAsync(ssh,
                                "pvesm path " + RestoreService.QuoteRestoreArg($"{refs[0].Storage}:{vm.Id}/{refs[0].Name}"), ct);
                            string suffix = $"/images/{vm.Id}/{refs[0].Name}";
                            if (!path.StartsWith('/') || !path.EndsWith(suffix, StringComparison.Ordinal))
                                throw new InvalidDataException("Backup disk does not resolve to its VM image directory.");
                            string root = path[..^suffix.Length];
                            await RestoreService.RequireRestoreMountAsync(ssh, root, mounts, ct);
                            if (!System.Text.RegularExpressions.Regex.IsMatch(snapshotResult.SnapshotName, @"^[A-Za-z0-9_][A-Za-z0-9_.-]*\z"))
                                throw new InvalidDataException("Invalid backup snapshot name.");
                            var flats = await RetainedVmdkBackupLayout.InspectAsync(ssh, root,
                                $"{root}/.snapshot/{snapshotResult.SnapshotName}", root, cfg,
                                vm.Id, proxmoxStorageId, ct);
                            if (flats.Length > 0)
                                await _jobs.LogVmAsync(vmRows[vm.Id],
                                    $"Verified {flats.Length} retained VMDK extent(s) in the ONTAP backup snapshot.", "Info", ct);
                        }
                        await _backupRepository.StoreBackupInfoAsync(new BackupRecord
                        {
                            JobId = jobId,
                            VMID = vm.Id,
                            VmName = vm.Name,
                            HostName = vm.HostName,

                            StorageName = netappVolumeName!,
                            VolumeUuid = effectiveVolumeUuid,
                            SelectedNetappVolumeId = selectedNetappVolumeId,
                            Label = label,
                            RetentionCount = retentionCount,
                            RetentionUnit = retentionUnit,
                            TimeStamp = DateTime.UtcNow,
                            ControllerId = effectiveNetappControllerId,
                            SnapshotName = snapshotResult.SnapshotName,
                            ConfigurationJson = cfg,

                            IsApplicationAware = perVmIsAppAware,
                            EnableIoFreeze = perVmFreeze,
                            UseProxmoxSnapshot = perVmUseProxSnap,
                            WithMemory = perVmWithMemory,

                            ScheduleId = scheduleId,
                            ReplicateToSecondary = replicateToSecondary,
                            SnapshotAsvolumeChain = snapChainActive
                        });

                        if (isExcluded || isStopped)
                        {
                            await _jobs.LogVmAsync(vmRows[vm.Id], "BackupRecord stored (VM skipped earlier)", "Info", ct);
                            continue;
                        }

                        if (vmHadWarnings.ContainsKey(vm.Id))
                            await _jobs.MarkVmWarningAsync(vmRows[vm.Id],
                                blockedSnapshotReasons.TryGetValue(vm.Id, out var snapshotReason)
                                    ? snapshotReason : "Completed with warnings", ct);
                        else
                            await _jobs.MarkVmSuccessAsync(vmRows[vm.Id], backupRecordId: null, ct);

                        await _jobs.LogVmAsync(vmRows[vm.Id], "BackupRecord stored", "Info", ct);
                    }
                    catch (Exception ex)
                    {
                        await _jobs.MarkVmFailureAsync(vmRows[vm.Id], $"Failed to persist BackupRecord: {ex.Message}", ct);
                        MarkVmWarning(vm.Id);
                    }
                }

                // --- Track NetApp snapshot in QUERY DB ---
                {
                    await using var qdb = await _qdbf.CreateAsync(ct);

                    qdb.NetappSnapshots.Add(new NetappSnapshot
                    {
                        JobId = jobId,
                        PrimaryVolume = netappVolumeName!,
                        SnapshotName = snapshotResult.SnapshotName,
                        CreatedAt = _tz.ConvertUtcToApp(DateTime.UtcNow),
                        PrimaryControllerId = effectiveNetappControllerId,
                        SnapmirrorLabel = label,
                        ExistsOnPrimary = true,
                        ExistsOnSecondary = false,
                        LastChecked = _tz.ConvertUtcToApp(DateTime.UtcNow),
                        IsReplicated = false
                    });

                    for (int i = 0; i < 3; i++)
                    {
                        try { await qdb.SaveChangesAsync(ct); break; }
                        catch (DbUpdateException ey) when (ey.InnerException is Microsoft.Data.Sqlite.SqliteException se && se.SqliteErrorCode == 5)
                        { if (i == 2) throw; await Task.Delay(500, ct); }
                    }
                }

                // 5d) Index storage disks — unchanged
                try
                {
                    var anyVm = vms.FirstOrDefault();
                    var nodeName = anyVm?.HostName ?? cluster.Hosts.First().Hostname;

                    var disks = await _proxmoxService.GetStorageDisksAsync(cluster, nodeName, proxmoxStorageId, ct);
                    if (disks.Count > 0)
                    {
                        using (var db = await _dbf.CreateDbContextAsync(ct))
                        {
                            var nowUtc = DateTime.UtcNow;

                            foreach (var d in disks)
                            {
                                db.ProxmoxStorageDiskSnapshots.Add(new ProxmoxStorageDiskSnapshot
                                {
                                    JobId = jobId,
                                    ClusterId = cluster.Id,
                                    NodeName = nodeName,
                                    StorageId = proxmoxStorageId,
                                    VMID = int.TryParse(d.vmid, out var vmidVal) ? vmidVal : (int?)null,
                                    VolId = d.volid,
                                    ContentType = d.content,
                                    Format = d.format,
                                    SizeBytes = d.size,
                                    CapturedAtUtc = nowUtc
                                });
                            }

                            await db.SaveChangesAsync(ct);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to index Proxmox storage disks for job {JobId} on storage {Storage}.", jobId, proxmoxStorageId);
                }

                // 6) Replicate — unchanged
                if (replicateToSecondary)
                {
                    using (var db = await _dbf.CreateDbContextAsync(ct))
                    {
                        var relation = await db.SnapMirrorRelations
                            .AsNoTracking()
                            .FirstOrDefaultAsync(r =>
                                r.SourceVolume == netappVolumeName &&
                                r.SourceControllerId == effectiveNetappControllerId, ct);

                        if (relation == null)
                        {
                            _logger.LogWarning("SnapMirror: no relation found for source volume '{Volume}' (controller {ControllerId}). Replication skipped.",
                                netappVolumeName, effectiveNetappControllerId);
                            await _jobs.UpdateJobStatusAsync(jobId, "Replication skipped (no SnapMirror relation)", null, ct);
                            foreach (var vm in vms)
                                await _jobs.LogVmAsync(vmRows[vm.Id], "Replication skipped (no SnapMirror relation)", "Info", ct);
                            hadWarnings = true;
                        }
                        else
                        {
                            await _jobs.UpdateJobStatusAsync(jobId, "Triggering SnapMirror update", null, ct);

                            var triggered = await _netAppSnapmirrorService.TriggerSnapMirrorUpdateAsync(relation.Uuid, ct);
                            if (!triggered)
                            {
                                _logger.LogWarning("SnapMirror: failed to trigger update for relation {RelationUuid}. Replication skipped.", relation.Uuid);
                                await _jobs.UpdateJobStatusAsync(jobId, "Replication skipped (trigger failed)", null, ct);
                                foreach (var vm in vms)
                                    await _jobs.LogVmAsync(vmRows[vm.Id], "Replication skipped (trigger failed)", "Warning", ct);
                                hadWarnings = true;
                            }
                            else
                            {
                                await _jobs.UpdateJobStatusAsync(jobId, "Waiting for SnapMirror to catch up", null, ct);

                                var secondaryVolume = relation.DestinationVolume;
                                var secondarySnap = snapshotResult.SnapshotName;
                                var secondaryControllerId = relation.DestinationControllerId;
                                var replicated = false;

                                var sw = Stopwatch.StartNew();
                                while (sw.Elapsed < TimeSpan.FromMinutes(120))
                                {
                                    ct.ThrowIfCancellationRequested();
                                    await Task.Delay(TimeSpan.FromSeconds(10), ct);

                                    var updated = await _netAppSnapmirrorService.GetSnapMirrorRelationAsync(relation.Uuid, ct);
                                    var isMirrored = updated is not null &&
                                                     string.Equals(updated.state, "snapmirrored", StringComparison.OrdinalIgnoreCase);
                                    var isSuccess = string.Equals(updated?.transfer?.State, "success", StringComparison.OrdinalIgnoreCase);

                                    if (isMirrored && isSuccess)
                                    {
                                        var snaps = await _netAppSnapshotService.GetSnapshotsAsync(secondaryControllerId, secondaryVolume, ct)
                                                   ?? Enumerable.Empty<string>();

                                        if (!string.IsNullOrWhiteSpace(secondarySnap) &&
                                            snaps.Any(s => string.Equals(s, secondarySnap, StringComparison.OrdinalIgnoreCase)))
                                        {
                                            replicated = true;
                                            break;
                                        }
                                    }
                                }

                                if (replicated)
                                {
                                    var nowApp = _tz.ConvertUtcToApp(DateTime.UtcNow);

                                    await using (var qdb = await _qdbf.CreateAsync(ct))
                                    {
                                        var snapRow = await qdb.NetappSnapshots
                                            .FirstOrDefaultAsync(s =>
                                                s.SnapshotName == secondarySnap
                                                && s.PrimaryVolume == netappVolumeName
                                                && s.PrimaryControllerId == effectiveNetappControllerId, ct);

                                        if (snapRow != null)
                                        {
                                            snapRow.ExistsOnSecondary = true;
                                            snapRow.SecondaryVolume = secondaryVolume;
                                            snapRow.SecondaryControllerId = secondaryControllerId;
                                            snapRow.IsReplicated = true;
                                            snapRow.LastChecked = nowApp;

                                            for (int i = 0; i < 3; i++)
                                            {
                                                try { await qdb.SaveChangesAsync(ct); break; }
                                                catch (DbUpdateException ey) when (ey.InnerException is Microsoft.Data.Sqlite.SqliteException se && se.SqliteErrorCode == 5)
                                                { if (i == 2) throw; await Task.Delay(500, ct); }
                                            }
                                        }
                                    }

                                    await db.BackupRecords
                                        .Where(br => br.JobId == jobId)
                                        .ExecuteUpdateAsync(s => s.SetProperty(b => b.ReplicateToSecondary, true), ct);

                                    await _jobs.UpdateJobStatusAsync(jobId, "Replication completed", null, ct);

                                    foreach (var vm in vms)
                                        await _jobs.LogVmAsync(vmRows[vm.Id], $"Replicated to secondary ({secondaryVolume})", "Info", ct);
                                }
                                else
                                {
                                    await _jobs.UpdateJobStatusAsync(jobId, "Replication not confirmed (timeout/no snapshot)", null, ct);
                                    foreach (var vm in vms)
                                        await _jobs.LogVmAsync(vmRows[vm.Id], "Replication not confirmed (timeout/no snapshot)", "Warning", ct);
                                    hadWarnings = true;
                                }
                            }
                        }
                    }
                }

                // 7) Cancellation check (MAIN DB) — keep, but don’t prevent cleanup
                using (var db = await _dbf.CreateDbContextAsync(ct))
                {
                    var jobRow = await db.Jobs.FindAsync(new object?[] { jobId }, ct);
                    if (string.Equals(jobRow?.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
                         await FailAndThrowAsync(jobId, proxmoxStorageId, label, "Job was cancelled.", scheduleId, ct);
                }

                // Reconcile late per-VM warnings (for example, snapshot cleanup after
                // BackupRecord persistence). Never leave an affected VM marked Success.
                foreach (var vmid in vmHadWarnings.Keys)
                {
                    if (excludedSet.Contains(vmid) || deletedVms.ContainsKey(vmid) || statusFailures.ContainsKey(vmid) ||
                        !vmRows.TryGetValue(vmid, out var vmRowId))
                        continue;
                    if (statusMap.TryGetValue(vmid, out var powerState) &&
                        string.Equals(powerState, "stopped", StringComparison.OrdinalIgnoreCase))
                        continue;

                    await _jobs.MarkVmWarningAsync(vmRowId,
                        blockedSnapshotReasons.TryGetValue(vmid, out var snapshotReason)
                            ? snapshotReason : null, ct);
                }

                // 8) Complete job
                if (hadWarnings)
                    await _jobs.CompleteJobAsync(jobId, "Warning", ct);
                else
                    await _jobs.CompleteJobAsync(jobId, ct);

                var warnedCount = vmHadWarnings.Count;
                var final = hadWarnings ? "Warning" : "Success";

                await TryNotifyAsync(
                    jobId,
                    netappVolumeName ?? proxmoxStorageId,
                    label,
                    final,
                    errorOrNote: null,
                    snapshotName: createdSnapshotName,
                    totalVms: vms?.Count ?? 0,
                    skippedVms: skippedCount,
                    warnedVms: warnedCount,
                    scheduleId: scheduleId,
                    ct: ct);

                return true;
            }
            catch (OperationCanceledException)
            {
                // IMPORTANT: cancellation should NOT prevent final state + completedAt from being written.
                if (jobId > 0)
                {
                    finalStatus = "Cancelled";
                    finalErrorMessage = "Job was cancelled.";

                    try
                    {
                        await _jobs.FailJobAsync(jobId, finalErrorMessage, CancellationToken.None);
                    }
                    catch (Exception ex2)
                    {
                        _logger.LogWarning(ex2, "FailJobAsync failed for cancelled Job {JobId}", jobId);
                    }

                    try
                    {
                        await TryNotifyAsync(
                            jobId,
                            netappVolumeName ?? proxmoxStorageId,
                            label,
                            "Error",
                            finalErrorMessage,
                            snapshotName: createdSnapshotName,
                            totalVms: vms?.Count ?? 0,
                            skippedVms: skippedCount,
                            warnedVms: vmHadWarnings.Count,
                            scheduleId: scheduleId,
                            ct: CancellationToken.None);
                    }
                    catch (Exception ex2)
                    {
                        _logger.LogWarning(ex2, "TryNotifyAsync failed for cancelled Job {JobId}", jobId);
                    }

                    return false;
                }

                throw;
            }
            catch (Exception ex)
            {
                if (jobId > 0)
                {
                    finalStatus = "Failed";
                    finalErrorMessage = ex.Message;
                    _logger.LogError(ex,
                        "Backup job {JobId} failed for storage {Storage} (Proxmox cluster {ClusterId}, ONTAP controller {ControllerId}).",
                        jobId, proxmoxStorageId, clusterId, effectiveNetappControllerId);

                    // Mark failed (best-effort; DO NOT let this throw and skip finally)
                    try
                    {
                        await _jobs.FailJobAsync(jobId, finalErrorMessage, ct);
                    }
                    catch (Exception ex2)
                    {
                        _logger.LogWarning(ex2, "FailJobAsync failed for Job {JobId}", jobId);
                    }

                    // Notify (best-effort)
                    try
                    {
                        await TryNotifyAsync(
                            jobId,
                            netappVolumeName ?? proxmoxStorageId,
                            label,
                            "Error",
                            finalErrorMessage,
                            snapshotName: createdSnapshotName,
                            totalVms: vms?.Count ?? 0,
                            skippedVms: skippedCount,
                            warnedVms: vmHadWarnings.Count,
                            scheduleId: scheduleId,
                            ct: ct);
                    }
                    catch (Exception ex2)
                    {
                        _logger.LogWarning(ex2, "TryNotifyAsync failed for Job {JobId}", jobId);
                    }

                    return false;
                }

                _logger.LogError(ex, "StartBackupAsync failed before Job creation. storage={Storage}", storageName);
                return false;
            }
            finally
            {
                if (cluster != null && vms != null)
                {
                    // Unpause should be best-effort and ignore job cancellation
                    try
                    {
                        using var unpauseCts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                        await ResumeBackupGuestsAsync(cluster, vms, pausedVmIds, unpauseCts.Token, deletedVms, SkipDeletedVmAsync);
                    }
                    catch { /* best effort */ }

                }

                ReleaseVmGates();

                // HARD FINALIZER: force CompletedAt + final Status even if cancelled/cleanup failed.
                if (jobId > 0)
                {
                    try
                    {
                        // If success path never set these, infer something safe.
                        var statusToWrite =
                            !string.IsNullOrWhiteSpace(finalStatus)
                                ? finalStatus
                                : (hadWarnings ? "Completed with warnings" : "Completed");

                        await FinalizeJobNoCancelAsync(jobId, statusToWrite, finalErrorMessage);
                    }
                    catch (Exception ex2)
                    {
                        _logger.LogError(ex2, "FinalizeJobNoCancelAsync failed for Job {JobId}", jobId);
                    }
                }
            }

        }
        

        // ---------- Helper: validate SelectedNetappVolumes row ----------
        private static (SelectedNetappVolumes? row, string? error) ValidateSelectedVolumeRow(SelectedNetappVolumes? row, string? nameForMsg)
        {
            if (row is null) return (null, null);
            if (row.Disabled == true)
            {
                var vol = string.IsNullOrWhiteSpace(nameForMsg) ? row.VolumeName : nameForMsg;
                return (null, $"Volume '{vol}' on controller #{row.NetappControllerId} is not selected.");
            }
            return (row, null);
        }

        private void LogUuidFallbackIfNeeded(string? volumeUuid, int controllerId, string storageName)
        {
            if (string.IsNullOrWhiteSpace(volumeUuid))
                _logger.LogWarning("[No UUID] Falling back to name-based NetApp ops: volume='{Storage}' controller={ControllerId}", storageName, controllerId);
        }

        // An HTTP 500 "configuration does not exist" can also mean a node
        // move. Confirm cluster-wide absence before treating it as deletion.
        // Read via the same verified node and check pmxcfs as well as inventory.
        private async Task<bool> ConfirmBackupVmDeletedAsync(ProxmoxCluster cluster, ProxmoxVM vm, CancellationToken ct)
        {
            try
            {
                using var ssh = new BareProx.Services.ProxmoxSshClient(BareProx.Services.ProxmoxSshAccess.FindHost(cluster!, vm.HostAddress, vm.HostName), cluster!, _encryption);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                await ssh.ConnectAsync(deadline.Token);
                var token = deadline.Token;
                if (!string.Equals(await RestoreService.RunRestoreCommandAsync(ssh, "hostname -s", token),
                    vm.HostName, StringComparison.OrdinalIgnoreCase))
                    return false;
                using var inventory = JsonDocument.Parse(await RestoreService.RunRestoreCommandAsync(
                    ssh, "pvesh get /cluster/resources --type vm --output-format json", token));
                if (inventory.RootElement.ValueKind != JsonValueKind.Array) return false;
                foreach (var item in inventory.RootElement.EnumerateArray())
                {
                    if (!item.TryGetProperty("vmid", out var id) ||
                        !int.TryParse(id.ToString(), out var number))
                        return false;
                    if (number == vm.Id) return false;
                }
                // Require a mounted pmxcfs and a successful search of every
                // node, including LXC, so an absent inventory row is insufficient.
                var paths = await RestoreService.RunRestoreCommandAsync(ssh,
                    "test -d /etc/pve/nodes && mountpoint -q /etc/pve && " +
                    $"find /etc/pve/nodes -mindepth 3 -maxdepth 3 \\( -path '*/qemu-server/{vm.Id}.conf' -o -path '*/lxc/{vm.Id}.conf' \\) -print", token);
                return string.IsNullOrWhiteSpace(paths);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Could not confirm cluster-wide deletion of VM {VmId}; not treating it as deleted.", vm.Id);
                return false;
            }
        }

        private sealed record BackupSnapshotNode(string Name, string? Parent, long Created);

        // Read the authoritative tree, not a possibly empty best-effort UI list.
        private async Task<Dictionary<string, BackupSnapshotNode>> ReadBackupSnapshotTreeAsync(
            ProxmoxCluster cluster, ProxmoxVM vm, CancellationToken ct)
        {
            var url = $"https://{vm.HostAddress}:8006/api2/json/nodes/{Uri.EscapeDataString(vm.HostName)}/qemu/{vm.Id}/snapshot";
            using var response = await _proxmoxOps.SendWithRefreshAsync(cluster, HttpMethod.Get, url, null, ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Proxmox snapshot tree could not be verified.");
            var tree = new Dictionary<string, BackupSnapshotNode>(StringComparer.Ordinal);
            foreach (var item in data.EnumerateArray())
            {
                if (!item.TryGetProperty("name", out var nameField) || nameField.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(nameField.GetString()))
                    throw new InvalidDataException("Proxmox snapshot tree contains an invalid name.");
                var name = nameField.GetString()!;
                string? parent = null;
                if (item.TryGetProperty("parent", out var p) && p.ValueKind != JsonValueKind.Null)
                {
                    if (p.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("Invalid Proxmox snapshot parent.");
                    parent = p.GetString();
                    if (string.IsNullOrEmpty(parent)) parent = null;
                }
                long created = 0;
                if (item.TryGetProperty("snaptime", out var t))
                {
                    if (t.ValueKind == JsonValueKind.Number) t.TryGetInt64(out created);
                    else if (t.ValueKind == JsonValueKind.String) long.TryParse(t.GetString(), out created);
                }
                if (!tree.TryAdd(name, new(name, parent, created)))
                    throw new InvalidDataException("Duplicate Proxmox snapshot names.");
            }
            if (!tree.ContainsKey("current"))
                throw new InvalidDataException("Proxmox snapshot tree does not contain the current VM state.");
            foreach (var entry in tree.Values)
                SnapshotDepth(tree, entry);
            return tree;
        }

        private static int SnapshotDepth(Dictionary<string, BackupSnapshotNode> tree, BackupSnapshotNode entry)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { entry.Name };
            int depth = 0;
            var parent = entry.Parent;
            while (parent != null)
            {
                if (parent == "current" || !seen.Add(parent) || !tree.TryGetValue(parent, out var ancestor))
                    throw new InvalidDataException("Proxmox snapshot tree has an unresolved or cyclic parent.");
                depth++;
                parent = ancestor.Parent;
            }
            return depth;
        }

        private static bool IsBareProxSnapshot(string name) =>
            name.StartsWith("BareProx", StringComparison.OrdinalIgnoreCase);

        private async Task<HashSet<int>> CleanupProxmoxSnapshotsWithResultsAsync(
            ProxmoxCluster cluster,
            List<ProxmoxVM> vms,
            ConcurrentDictionary<int, string> attemptedSnapshots,
            ConcurrentDictionary<int, byte> completedSnapshotVmIds,
            CancellationToken ct,
            int maxDegreeOfParallelism,
            int delayBetweenDeletesMs,
            Func<ProxmoxVM, CancellationToken, Task<bool>> skipDeleted,
            Func<int, string, Task> reportDeleted)
        {
            var verified = new ConcurrentDictionary<int, byte>();
            var deadline = DateTime.UtcNow.AddMinutes(_throttles.CurrentValue.CleanupBudgetMinutes);
            try
            {
                await Parallel.ForEachAsync(vms,
                    new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism, CancellationToken = ct },
                    async (vm, token) =>
                    {
                        try
                        {
                            var tree = await ReadBackupSnapshotTreeAsync(cluster, vm, token);
                            var targets = tree.Keys.Where(IsBareProxSnapshot).ToHashSet(StringComparer.Ordinal);
                            // A create with no confirmed outcome might still appear later.
                            bool uncertainCreate = attemptedSnapshots.TryGetValue(vm.Id, out var attempted) &&
                                !completedSnapshotVmIds.ContainsKey(vm.Id) && !tree.ContainsKey(attempted);
                            if (targets.Count == 0)
                            {
                                if (!uncertainCreate) verified[vm.Id] = 1;
                                return;
                            }

                            using var nodeGate = await _gateManager.AcquireDeleteAsync(vm.HostName, token);
                            if (!await WaitForVmUnlockedAsync(cluster, vm, TimeSpan.FromMinutes(5),
                                TimeSpan.FromMilliseconds(750), token))
                                return;

                            // Re-read after waiting for the gate/lock. Do not remove a
                            // snapshot that appeared while waiting.
                            tree = await ReadBackupSnapshotTreeAsync(cluster, vm, token);
                            if (tree.Keys.Any(n => IsBareProxSnapshot(n) && !targets.Contains(n)))
                                return;
                            targets.IntersectWith(tree.Keys);
                            while (targets.Count > 0)
                            {
                                token.ThrowIfCancellationRequested();
                                if (DateTime.UtcNow >= deadline) return;
                                // Use actual ancestry, not the name or clock. Descendants
                                // precede ancestors, with newest timestamp as branch tie-break.
                                var next = tree.Values.Where(s => targets.Contains(s.Name))
                                    .OrderByDescending(s => SnapshotDepth(tree, s))
                                    .ThenByDescending(s => s.Created)
                                    .ThenBy(s => s.Name, StringComparer.Ordinal)
                                    .FirstOrDefault();
                                if (next == null) return;
                                var name = next.Name;
                                bool absent = false;
                                for (int attempt = 1; attempt <= 3; attempt++)
                                {
                                    token.ThrowIfCancellationRequested();
                                    if (DateTime.UtcNow >= deadline) return;
                                    try
                                    {
                                        // Exactly one Proxmox deletion at a time per VM.
                                        // Never force delete, unlock or touch other snapshots.
                                        var upid = await _proxmoxSnapshotsService.DeleteSnapshotAsync(
                                            cluster, vm.HostName, vm.HostAddress, vm.Id, name, token);
                                        var remaining = deadline - DateTime.UtcNow;
                                        if (!string.IsNullOrWhiteSpace(upid) && remaining > TimeSpan.Zero)
                                            await _proxmoxOps.WaitForTaskCompletionAsync(cluster, vm.HostName,
                                                vm.HostAddress, upid, remaining, _logger, token);
                                    }
                                    catch (Exception ex) when (!token.IsCancellationRequested)
                                    {
                                        _logger.LogWarning(ex, "Delete request failed for VM {VmId}, snapshot {Snapshot}; verifying actual state.", vm.Id, name);
                                    }

                                    if (!await WaitForVmUnlockedAsync(cluster, vm, TimeSpan.FromMinutes(5),
                                        TimeSpan.FromMilliseconds(750), token))
                                        return;
                                    tree = await ReadBackupSnapshotTreeAsync(cluster, vm, token);
                                    if (!tree.ContainsKey(name))
                                    {
                                        absent = true;
                                        break;
                                    }
                                    if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(2), token);
                                }
                                if (!absent) return; // Never advance past a failed deletion.
                                targets.Remove(name);
                                await reportDeleted(vm.Id, name);
                                _logger.LogInformation("Verified Proxmox snapshot {Snapshot} removed from VM {VmId}.", name, vm.Id);
                                // A new BareProx snapshot appearing during cleanup might
                                // belong to an external concurrent job; don't delete it.
                                if (tree.Keys.Any(n => IsBareProxSnapshot(n) && !targets.Contains(n)))
                                    return;
                                if (delayBetweenDeletesMs > 0)
                                    await Task.Delay(delayBetweenDeletesMs, token);
                            }
                            var finalTree = await ReadBackupSnapshotTreeAsync(cluster, vm, token);
                            if (!uncertainCreate && !finalTree.Keys.Any(IsBareProxSnapshot))
                                verified[vm.Id] = 1;
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            if (await skipDeleted(vm, token)) return;
                            _logger.LogWarning(ex, "Could not verify BareProx snapshot cleanup for VM {VmId}.", vm.Id);
                        }
                    });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _logger.LogWarning("Proxmox snapshot cleanup budget expired; unverified VMs require review.");
            }
            return verified.Keys.ToHashSet();
        }


        private async Task<string?> ReadBackupVmLockAsync(ProxmoxCluster cluster, ProxmoxVM vm, CancellationToken ct)
        {
            var url = $"https://{vm.HostAddress}:8006/api2/json/nodes/{Uri.EscapeDataString(vm.HostName)}/qemu/{vm.Id}/status/current";
            using var response = await _proxmoxOps.SendWithRefreshAsync(cluster, HttpMethod.Get, url, null, ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Proxmox VM lock status could not be verified.");
            if (!data.TryGetProperty("lock", out var state)) return null;
            if (state.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Invalid Proxmox VM lock status.");
            return state.GetString();
        }

        private async Task<bool> WaitForVmUnlockedAsync(
            ProxmoxCluster cluster,
            ProxmoxVM vm,
            TimeSpan timeout,
            TimeSpan pollInterval,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();

            while (sw.Elapsed < timeout)
            {
                ct.ThrowIfCancellationRequested();

                var lockState = await ReadBackupVmLockAsync(cluster, vm, ct);

                if (string.IsNullOrWhiteSpace(lockState))
                    return true;

                _logger.LogDebug(
                    "VM {VmId} on {Node} locked ({Lock}); waiting…",
                    vm.Id, vm.HostName, lockState);

                await Task.Delay(pollInterval, ct);
            }

            _logger.LogWarning(
                "VM {VmId} on {Node} still locked after {Timeout}",
                vm.Id, vm.HostName, timeout);

            return false;
        }

        private async Task FailAndThrowAsync(
            int jobId,
            string storageName,
            string label,
            string error,
            int scheduleId,
            CancellationToken ct)
        {
            try { await _jobs.FailJobAsync(jobId, error, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "FailJobAsync failed for Job {JobId}", jobId); }

            try
            {
                await TryNotifyAsync(
                    jobId, storageName, label,
                    finalStatus: "Error",
                    errorOrNote: error,
                    snapshotName: null,
                    totalVms: 0, skippedVms: 0, warnedVms: 0,
                    scheduleId: scheduleId,
                    ct: ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "TryNotifyAsync failed for Job {JobId}", jobId);
            }

            throw new InvalidOperationException(error);
        }


        private async Task TryNotifyAsync(
            int jobId,
            string storageName,
            string label,
            string finalStatus,          // "Success" | "Warning" | "Error"
            string? errorOrNote,
            string? snapshotName,
            int totalVms,
            int skippedVms,
            int warnedVms,
            int scheduleId,
            CancellationToken ct)
        {
            try
            {
                using var db = await _dbf.CreateDbContextAsync(ct);

                var settings = await db.EmailSettings
                    .AsNoTracking()
                    .FirstOrDefaultAsync(e => e.Id == 1, ct);

                if (settings == null || !settings.Enabled)
                    return;

                const int ManualScheduleId = 999;
                bool isManual = scheduleId == ManualScheduleId;

                BackupSchedule? schedule = null;
                if (!isManual && scheduleId > 0)
                {
                    schedule = await db.BackupSchedules
                        .AsNoTracking()
                        .FirstOrDefaultAsync(s => s.Id == scheduleId, ct);

                    if (schedule == null || schedule.NotificationsEnabled != true)
                        return;
                }

                // Decide recipients
                string recipientsRaw;
                bool sendAllowed;

                if (isManual)
                {
                    recipientsRaw = settings.DefaultRecipients ?? string.Empty;
                    sendAllowed = finalStatus switch
                    {
                        "Success" => settings.OnBackupSuccess,
                        "Warning" or "Error" => BackupNotificationSeverity.Allows(
                            settings.BackupNotificationSeverity, settings.OnBackupFailure, finalStatus),
                        _ => false
                    };
                }
                else
                {
                    recipientsRaw = !string.IsNullOrWhiteSpace(schedule!.NotificationEmails)
                        ? schedule.NotificationEmails!
                        : (settings.DefaultRecipients ?? string.Empty);

                    sendAllowed = finalStatus switch
                    {
                        "Success" => schedule.NotifyOnSuccess == true,
                        "Warning" or "Error" => BackupNotificationSeverity.Allows(
                            schedule.NotificationSeverity, schedule.NotifyOnError, finalStatus),
                        _ => false
                    };
                }

                if (!sendAllowed)
                    return;

                var recipients = (recipientsRaw ?? string.Empty)
                    .Split(new[] { ';', ',' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (recipients.Length == 0)
                    return;

                var nowApp = _tz.ConvertUtcToApp(DateTime.UtcNow);
                var tzName = _timeZoneId;
                var schedTag = (!isManual && schedule != null) ? $" [Schedule: {schedule.Name}]" : "";

                var subject =
                    $"BareProx: Backup {finalStatus} — {storageName} ({label}){schedTag} [Job #{jobId}]";

                var details = new List<(string Label, string Value)>
                {
                    ("Job", "#" + jobId),
                    ("Storage", storageName),
                    ("Backup label", label),
                    ("Snapshot", string.IsNullOrWhiteSpace(snapshotName) ? "—" : snapshotName),
                    ("Finished at", nowApp.ToString("yyyy-MM-dd HH:mm:ss") + " " + tzName)
                };
                if (!isManual && schedule is not null)
                    details.Insert(1, ("Schedule", schedule.Name));

                var metrics = new (string Label, string Value)[]
                {
                    ("Total VMs", totalVms.ToString()),
                    ("Skipped", skippedVms.ToString()),
                    ("VMs with warnings", warnedVms.ToString())
                };
                var title = finalStatus switch
                {
                    "Success" => "Backup completed",
                    "Warning" => "Backup completed with warnings",
                    _ => "Backup failed"
                };
                var email = NotificationEmailTemplate.Build(
                    category: "Backup notification",
                    title: title,
                    status: finalStatus,
                    summary: "Backup result for " + storageName + " (" + label + ").",
                    details: details,
                    notes: errorOrNote,
                    metrics: metrics);

                foreach (var r in recipients)
                    await _email.SendAsync(r, subject, email.Html, email.PlainText, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "TryNotifyAsync failed for Job {JobId}", jobId);
            }
        }
        private async Task ResumeBackupGuestsAsync(ProxmoxCluster cluster, IEnumerable<ProxmoxVM> vms,
            HashSet<int> pausedVmIds, CancellationToken ct, ConcurrentDictionary<int, byte> deletedVms,
            Func<ProxmoxVM, CancellationToken, Task<bool>> skipDeleted)
        {
            foreach (var vm in vms.Where(vm => pausedVmIds.Contains(vm.Id)))
            {
                if (deletedVms.ContainsKey(vm.Id))
                {
                    pausedVmIds.Remove(vm.Id);
                    continue;
                }
                try
                {
                    await _proxmoxService.UnpauseVmAsync(cluster, vm.HostName, vm.HostAddress, vm.Id, ct);
                    pausedVmIds.Remove(vm.Id);
                }
                catch (Exception ex)
                {
                    try
                    {
                        if (!ct.IsCancellationRequested && await skipDeleted(vm, ct))
                        {
                            pausedVmIds.Remove(vm.Id);
                            continue;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // Resume is best-effort. An expired confirmation budget
                        // must not prevent subsequent snapshot cleanup.
                    }
                    _logger.LogWarning(ex, "Could not confirm resume of backup-paused VM {VmId}.", vm.Id);
                }
            }
        }

        private async Task FinalizeJobNoCancelAsync(int jobId, string finalStatus, string? finalError)
        {
            await using var db = await _dbf.CreateDbContextAsync(CancellationToken.None);

            // Adjust DbSet name if not "Jobs"
            var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, CancellationToken.None);
            if (job == null) return;

            if (job.CompletedAt == null)
                job.CompletedAt = DateTime.UtcNow;

            // Always override the "stuck" status
            job.Status = finalStatus;

            if (!string.IsNullOrWhiteSpace(finalError))
                job.ErrorMessage = finalError;

            await db.SaveChangesAsync(CancellationToken.None);
        }


    }
}
