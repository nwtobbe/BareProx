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
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Proxmox.Migration; // IProxmoxMigration (node-aware)
using BareProx.Services.Helpers;           // ProxmoxSshException
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration
{
    /// <summary>
    /// Orchestrates preparing a Proxmox VM from VMware-sourced artifacts (VMDK descriptors).
    /// Executes on the original destination selected when the queue item was added
    /// (historic unpinned queues retain first-MigrationSelection behavior).
    /// </summary>
    public sealed class ProxmoxMigrationExecutor : IMigrationExecutor
    {
        private const string HardcodedFallbackStorage = "vm_migration";
        private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

        // ----------- Compiled regexes (hot paths) -----------
        private static readonly Regex ReRwFlatLine = new(
            @"^(?<p>\s*RW\s+)(?<sectors>\d+)\s+(?<kind>\S+)\s+""[^""]+""(?:\s+\d+)?\s*$",
            RegexOptions.Multiline | RegexOptions.Compiled);

        private static readonly Regex ReCreateType = new(
            @"createType\s*=\s*""[^""]+""",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ReCdromNone = new(
            @"^\s*ide2:\s*none,media=cdrom\s*$",
            RegexOptions.Multiline | RegexOptions.Compiled);

        private static readonly Regex ReCdromPresent = new(
            @"^\s*ide2:\s*.+,media=cdrom",
            RegexOptions.Multiline | RegexOptions.Compiled);

        private static readonly Regex ReEfidisk = new(
            @"^\s*efidisk0:\s*",
            RegexOptions.Multiline | RegexOptions.Compiled);

        private readonly DbContext _db;
        private readonly ApplicationDbContext _infrastructure;
        private readonly IProxmoxMigration _pve;
        private readonly ILogger<ProxmoxMigrationExecutor> _logger;

        public ProxmoxMigrationExecutor(
            MigrationStoreDbContext store,
            ApplicationDbContext infrastructure,
            IProxmoxMigration pve,
            ILogger<ProxmoxMigrationExecutor> logger)
        {
            _db = store.Db;
            _infrastructure = infrastructure;
            _pve = pve;
            _logger = logger;
        }

        /// <summary>
        /// Executes the full migration preparation pipeline for one queue item.
        /// Node and default storage come from MigrationSelections:
        ///   - Node: ProxmoxHosts[ProxmoxHostId].Hostname ?? HostAddress
        ///   - Default storage: MigrationSelections.StorageIdentifier (fallback to "vm_migration")
        /// </summary>
        public Task ExecuteAsync(MigrationQueueItem item, CancellationToken ct) => ExecuteCoreAsync(item, null, ct);

        public Task ExecuteWithSharedRawSnapshotAsync(MigrationQueueItem item,
            NativeSharedSnapshotSource sharedSource, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(sharedSource);
            if (item.OutputDiskModeAtQueue != 3)
                throw new InvalidOperationException("Common-wave RAW authorization cannot be used for another disk format.");
            return ExecuteCoreAsync(item, sharedSource, ct);
        }

        private async Task ExecuteCoreAsync(MigrationQueueItem item, NativeSharedSnapshotSource? sharedSource, CancellationToken ct)
        {
            // Resolve the concrete node and default storage we will act on
            var (clusterId, node, defaultStorage) = await ResolveNodeAndDefaultAsync(item, ct);

            var disks = Deserialize<List<DiskSpec>>(item.DisksJson) ?? new();
            var nics = Deserialize<List<NicSpec>>(item.NicsJson) ?? new();

            // ---- 1) Validate input & VMID availability (on target node)
            await Step(item, "Validate", async () =>
            {
                if (item.VmId is null or <= 0) throw new InvalidOperationException("VMID missing.");
                if (string.IsNullOrWhiteSpace(item.Name)) throw new InvalidOperationException("Name missing.");
                if (disks.Count == 0) _logger.LogWarning("No disks defined for item {Id}", item.Id);
                await Task.CompletedTask;
            });

            var vmid = item.VmId!.Value;
            if (item.OutputDiskModeAtQueue is not (null or 0 or 3))
                throw new InvalidOperationException("This disk output format cannot use the VMDK importer.");
            var publishedDiskNames = item.OutputDiskModeAtQueue == 3
                ? await RequireRawDisksAsync(item, node, disks, sharedSource, ct) : null;

            await Step(item, "CheckVmid", async () =>
            {
                // An existing VMDK import must never re-use a directory left
                // behind by an older VM or failed import. RAW is checked
                // before conversion by its own publishing workflow; checking
                // it here would reject the RAW files just created by this job.
                var targetStorages = item.OutputDiskModeAtQueue is null or 0
                    ? disks.Select(x => string.IsNullOrWhiteSpace(x.Storage)
                            ? defaultStorage : x.Storage!)
                        .Distinct(StringComparer.Ordinal).ToArray()
                    : new[] { (string?)null };
                foreach (var storage in targetStorages)
                {
                    var free = await _pve.IsVmidAvailableAsync(node, vmid, ct,
                        expectedClusterId: item.ClusterIdAtQueue,
                        destinationStorageId: storage);
                    if (!free)
                        throw new InvalidOperationException(
                            $"VMID {vmid} is already in use or has an existing images/{vmid} directory on storage '{storage}'.");
                }
            });

            // Select an explicit Q35 version before writing any VM files.
            string machineType = string.Empty;
            await Step(item, "SelectMachineType", async () =>
            {
                machineType = await _pve.GetLatestCommonQ35MachineAsync(node, ct, clusterId);
                await Log(item, "SelectMachineType", $"Selected {machineType} for all cluster nodes.", "Info", ct);
            });

            // ---- 2) Copy & rewrite descriptors (on target node)
            for (int i = 0; i < disks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var d = disks[i];

                await Step(item, $"PlaceDescriptor[{i}]", async () =>
                {
                    if (string.IsNullOrWhiteSpace(d.Source))
                        throw new InvalidOperationException($"Disk[{i}] Source missing.");
                    if (string.IsNullOrWhiteSpace(d.Storage))
                        d.Storage = defaultStorage; // respect MigrationSelections storage

                    var baseDir = $"/mnt/pve/{d.Storage}/images/{vmid}";
                    _logger.LogInformation("Using node '{Node}' for storage '{Storage}' base '{BaseDir}'", node, d.Storage, baseDir);

                    await _pve.EnsureDirectoryAsync(node, baseDir, ct);

                    if (publishedDiskNames is not null)
                    {
                        // Already validated/published by the ONTAP VMDK/RAW stage.
                        // Never rewrite it to refer back to VMware data.
                        d.Source = publishedDiskNames[i];
                        return;
                    }

                    // Keep VMware path for the flat VMDK, but generate a clean name on Proxmox side
                    var originalDescriptorPath = d.Source!;
                    var absFlat = AbsoluteFlatPath(originalDescriptorPath);

                    var diskIndex = d.Index ?? i; // use the logical index if set, else the loop index
                    var safeFileName = MakeSafeDiskFileName(vmid, diskIndex);

                    var destDesc = $"{baseDir}/{safeFileName}";

                    var original = await _pve.ReadTextFileAsync(node, originalDescriptorPath, ct);
                    var rewritten = RewriteVmdkDescriptor(original, absFlat);
                    await _pve.WriteTextFileAsync(node, destDesc, rewritten, ct);

                    var verify = await _pve.ReadTextFileAsync(node, destDesc, ct);
                    var ok = verify.Contains("createType=\"monolithicFlat\"", StringComparison.OrdinalIgnoreCase)
                             && ReRwFlatLine.IsMatch(verify);
                    if (!ok) throw new InvalidOperationException("Descriptor copy/rewrite verification failed.");

                    // From now on, treat Source as the Proxmox-side descriptor name (no path)
                    d.Source = safeFileName;
                });

            }

            // ---- 3) Write base QEMU config (on target node)
            await Step(item, "WriteConf", async () =>
            {
                var confPath = $"/etc/pve/qemu-server/{vmid}.conf";
                // size= is how Proxmox displays a disk's size; omitted when unknown.
                var sizes = new Dictionary<DiskSpec, long>();
                foreach (var d in disks)
                {
                    var storage = string.IsNullOrWhiteSpace(d.Storage) ? defaultStorage : d.Storage!;
                    var size = await _pve.GetVolumeVirtualSizeAsync(node, storage,
                        $"{storage}:{vmid}/{FileNamePosix(d.Source ?? "")}", ct);
                    if (size is > 0) sizes[d] = size.Value;
                }
                var conf = BuildQemuConf(item, disks, nics, defaultStorage, machineType, sizes);
                _logger.LogInformation("Writing config for VMID {Vmid} on node '{Node}' → {Path}", vmid, node, confPath);

                item.DestinationRegistrationReceipt = await _pve.PublishMigrationVmConfigAsync(
                    node, clusterId, vmid, conf, ct);

                var back = await _pve.ReadTextFileAsync(node, confPath, ct);
                if (!back.Contains($"name: {item.Name}", StringComparison.Ordinal))
                    _logger.LogWarning("Config name differs/missing for vmid {Vmid}", vmid);
                if (!ReCdromNone.IsMatch(back))
                    throw new InvalidOperationException("CD-ROM (ide2) not present in config.");
            });

            if (!string.IsNullOrWhiteSpace(item.ProxmoxTagsAtQueue))
            {
                try
                {
                    if (item.ClusterIdAtQueue is not > 0 || item.ClusterIdAtQueue != clusterId)
                        throw new InvalidDataException("A pinned destination cluster is required for tags.");
                    using var tagDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    tagDeadline.CancelAfter(TimeSpan.FromSeconds(30));
                    await _pve.SetVmTagsAsync(node, clusterId, vmid, item.ProxmoxTagsAtQueue, tagDeadline.Token);
                    await Log(item, "Proxmox tags", "Requested tags applied and verified.", "Info", CancellationToken.None);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    var reason = error is InvalidDataException ? error.Message : error.GetType().Name;
                    await Log(item, "Proxmox tags", "Tag assignment failed or could not be verified: " + reason +
                        ". Migration continues.", "Warning", CancellationToken.None);
                }
            }

            // A one-disk manual import needs a real SCSI device to expose the
            // VirtIO SCSI controller while the system disk remains on SATA.
            // Multi-disk manual imports use their existing SCSI data disks.
            if (NativeDiskCutoverOwnership.IsManual(item) && item.PrepareVirtio && disks.Count == 1 &&
                string.Equals(disks[0].Bus, "sata", StringComparison.OrdinalIgnoreCase))
            {
                await Step(item, "AddDummyDisk", async () =>
                {
                    var storage = string.IsNullOrWhiteSpace(disks[0].Storage)
                        ? defaultStorage : disks[0].Storage!;
                    await _pve.AddDummyDiskAsync(node, vmid, storage, 0, 1, ct);
                });
            }

            // ---- 5) Optional: mount VirtIO ISO (on target node)
            if (item.MountVirtioIso && !string.IsNullOrWhiteSpace(item.VirtioIsoName))
            {
                await Step(item, "MountISO", async () =>
                {
                    var confPath = $"/etc/pve/qemu-server/{vmid}.conf";
                    await _pve.SetCdromAsync(node, vmid, item.VirtioIsoName!, ct);
                    var conf = await _pve.ReadTextFileAsync(node, confPath, ct);
                    if (!ReCdromPresent.IsMatch(conf))
                        throw new InvalidOperationException("CD-ROM not present after ISO mount.");
                });
            }

            // ---- 6) UEFI: ensure efidisk0 exists (idempotent, on target node)
            if (item.Uefi)
            {
                await Step(item, "AddEfiDisk", async () =>
                {
                    var confPath = $"/etc/pve/qemu-server/{vmid}.conf";
                    var conf = await _pve.ReadTextFileAsync(node, confPath, ct);

                    if (!ReEfidisk.IsMatch(conf))
                    {
                        var storage = disks.FirstOrDefault()?.Storage ?? defaultStorage;
                        var mode = (Planning.Policies.MigrationDiskMode)(item.OutputDiskModeAtQueue ?? 0);
                        var efiFormat = Planning.Policies.MigrationFormatPolicy.EfiImageFormat(mode);
                        await _pve.AddEfiDiskAsync(node, vmid, storage, efiFormat, ct);

                        conf = await _pve.ReadTextFileAsync(node, confPath, ct);
                        if (!ReEfidisk.IsMatch(conf))
                            throw new InvalidOperationException("efidisk0 missing after add.");
                    }
                    else
                    {
                        _logger.LogInformation("efidisk0 already present for VMID {Vmid}", vmid);
                    }
                });
            }

            await _pve.RequireMigrationVmIdentityAsync(node, clusterId, item, ct);
            await Log(item, "Finalize",
                $"VM {vmid} prepared on node {node} (default storage: {defaultStorage}).",
                "Info", ct);
        }

        // --------------------------------------------------------------------
        // Resolve node + default storage from MigrationSelections
        // --------------------------------------------------------------------
        private async Task<(int clusterId, string node, string defaultStorage)> ResolveNodeAndDefaultAsync(
            MigrationQueueItem item, CancellationToken ct)
        {
            // An importer is the LAST place where a wrong cluster is safe
            // to detect; previously it discarded the queue's pinned target
            // and selected the first configured MigrationSelection row.
            // Historical unpinned manual/legacy queues retain old behavior.
            var sel = await MigrationQueuedTargetResolver.ReadAsync(_db, item, ct)
                .ConfigureAwait(false);

            var host = await _infrastructure.ProxmoxHosts.AsNoTracking()
                          .SingleOrDefaultAsync(h => h.Id == sel.ProxmoxHostId && h.ClusterId == sel.ClusterId, ct)
                       ?? throw new InvalidOperationException($"Selected ProxmoxHostId {sel.ProxmoxHostId} not found.");

            var node = !string.IsNullOrWhiteSpace(host.Hostname) ? host.Hostname! :
                       !string.IsNullOrWhiteSpace(host.HostAddress) ? host.HostAddress! :
                       throw new InvalidOperationException("Selected host has neither Hostname nor HostAddress.");

            var storage = string.IsNullOrWhiteSpace(sel.StorageIdentifier)
                ? HardcodedFallbackStorage
                : sel.StorageIdentifier!;

            _logger.LogInformation("Resolved MigrationSelections → node '{Node}', default storage '{Storage}'", node, storage);
            return (sel.ClusterId, node, storage);
        }

        private async Task<string[]> RequireRawDisksAsync(MigrationQueueItem item,
            string node, List<DiskSpec> disks, NativeSharedSnapshotSource? sharedSource, CancellationToken ct)
        {
            const string step = BareProx.Services.Migration.OntapNative.Contracts.NativeRawQueueReceipt.CompletedStep;
            var logs = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == item.Id && x.Step == step)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToListAsync(ct);
            if (logs.Count != 1 || string.IsNullOrWhiteSpace(logs[0]) || logs[0]!.Length > 2097152)
                throw new InvalidOperationException("A single complete RAW all-disk receipt is required; original disks will not be used.");
            BareProx.Services.Migration.OntapNative.Contracts.NativeRawQueueReceipt.Receipt receipt;
            try
            {
                receipt = JsonSerializer.Deserialize<
                    BareProx.Services.Migration.OntapNative.Contracts.NativeRawQueueReceipt.Receipt>(logs[0]!)
                    ?? throw new JsonException("Empty RAW receipt.");
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("RAW receipt is invalid; import stopped.", ex);
            }
            var current = await _db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == item.Id, ct);
            string hash = BareProx.Services.Migration.OntapNative.Contracts.NativeVmdkQueueReceipt.Fingerprint(item);
            if (receipt.QueueId != item.Id || receipt.Vmid != item.VmId ||
                receipt.AttemptId == Guid.Empty || receipt.LeaseToken == Guid.Empty ||
                receipt.RecoverySnapshot is null || receipt.RecoverySnapshot.SnapshotUuid == Guid.Empty ||
                receipt.RecoverySnapshot.VolumeUuid == Guid.Empty ||
                (sharedSource is null
                    ? receipt.RecoverySnapshot.Name != $"bareprox-cutover-{receipt.Vmid}-{receipt.AttemptId:N}"
                    : !sharedSource.Matches(item.Id, receipt.RecoverySnapshot) ||
                      !sharedSource.BelongsToAttempt(item.Id, receipt.Vmid, receipt.AttemptId)) ||
                receipt.QueueSha256 != hash ||
                BareProx.Services.Migration.OntapNative.Contracts.NativeVmdkQueueReceipt.Fingerprint(current) != hash ||
                receipt.Disks is null || receipt.Disks.Count != disks.Count || disks.Count is < 1 or > 256 ||
                !NativeDiskCutoverOwnership.AllowsClone(item) || current.Status != NativeDiskCutoverOwnership.ImportStatus(item) ||
                !await BareProx.Services.Migration.Planning.NativeParallelOwnership.OwnsAsync(
                    _db, item.Id, receipt.AttemptId, receipt.LeaseToken,
                    NativeDiskCutoverOwnership.LeaseMode(item),
                    sharedSource is null ? null : BareProx.Services.Migration.Planning.NativeParallelOwnership.Owner(receipt.AttemptId), ct))
                throw new InvalidOperationException("RAW receipt no longer matches the original claimed queue job.");
            if (sharedSource is not null) await sharedSource.RequireAuthorizedAsync(ct);
            var names = new string[disks.Count];
            for (int i = 0; i < disks.Count; i++)
            {
                var saved = receipt.Disks[i];
                BareProx.Services.Migration.OntapNative.Contracts.NativeRawQueueReceipt.RequireDisk(
                    saved, i, disks[i].Storage!, disks[i].Source!, receipt.Vmid,
                    receipt.AttemptId, receipt.RecoverySnapshot);
                await _pve.RequirePublishedRawDiskAsync(node, saved.PublishedPath, saved.VirtualBytes, ct);
                names[i] = FileNamePosix(saved.PublishedPath);
            }
            if (sharedSource is not null) await sharedSource.RequireAuthorizedAsync(ct);
            return names;
        }

        // ---------------- Step wrapper & logging ----------------

        private async Task Step(MigrationQueueItem item, string step, Func<Task> action)
        {
            await Log(item, step, "START", "Info", CancellationToken.None);
            try
            {
                await action();
                await Log(item, step, "OK", "Info", CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                await Log(item, step, "CANCELED", "Warning", CancellationToken.None);
                throw;
            }
            catch (ProxmoxSshException ex)
            {
                await Log(item, step, $"ERROR SSH: {ex.Message}", "Error", CancellationToken.None);
                throw;
            }
            catch (Exception ex)
            {
                await Log(item, step, $"ERROR: {ex.Message}", "Error", CancellationToken.None);
                throw;
            }
        }

        private async Task Log(MigrationQueueItem item, string step, string message, string level, CancellationToken ct)
        {
            var lvl = level.Equals("Error", StringComparison.OrdinalIgnoreCase) ? LogLevel.Error
                    : level.Equals("Warning", StringComparison.OrdinalIgnoreCase) ? LogLevel.Warning
                    : LogLevel.Information;

            _logger.Log(lvl, "[{Step}] {Msg} (item:{Id})", step, message, item.Id);

            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = item.Id,
                Step = step,
                Level = level,
                Message = message,
                Utc = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(ct);
        }

        // ---------------- Utilities ----------------

        private static T? Deserialize<T>(string? json)
        {
            try { return JsonSerializer.Deserialize<T>(json ?? "[]", JsonOpts); }
            catch { return default; }
        }

        private static string ToPosix(string p) => (p ?? "").Replace('\\', '/');

        private static string DirPosix(string p)
        {
            p = ToPosix(p);
            var i = p.LastIndexOf('/');
            if (i < 0) return "/";
            return i == 0 ? "/" : p[..i];
        }

        private static string FileNamePosix(string p)
        {
            p = ToPosix(p);
            var i = p.LastIndexOf('/');
            return i < 0 ? p : p[(i + 1)..];
        }

        private static string AbsoluteFlatPath(string descriptorPath)
        {
            var dir = DirPosix(descriptorPath);
            var name = FileNamePosix(descriptorPath);
            if (name.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase)) name = name[..^5];
            return $"{dir}/{name}-flat.vmdk";
        }

        private static string RewriteVmdkDescriptor(string content, string absFlat)
        {
            var s = content ?? string.Empty;
            s = ReCreateType.Replace(s, "createType=\"monolithicFlat\"");
            s = ReRwFlatLine.Replace(s, m =>
                $"{m.Groups["p"].Value}{m.Groups["sectors"].Value} FLAT \"{ToPosix(absFlat)}\" 0");
            return s;
        }

        private static string NormalizeUuid(string? uuid)
        {
            if (string.IsNullOrWhiteSpace(uuid)) return string.Empty;
            if (Guid.TryParse(uuid, out var g)) return g.ToString("D");
            var hex = Regex.Replace(uuid, @"[^A-Fa-f0-9]", "");
            return hex.Length == 32 && Guid.TryParseExact(hex, "N", out var g2)
                 ? g2.ToString("D")
                 : uuid;
        }

        private static string NormalizeMac(string? mac)
        {
            if (string.IsNullOrWhiteSpace(mac)) return "";
            var hex = Regex.Replace(mac, @"[^A-Fa-f0-9]", "");
            if (hex.Length != 12) return mac.ToUpperInvariant();
            return string.Join(":", Enumerable.Range(0, 6)
                                              .Select(i => hex.Substring(i * 2, 2).ToUpperInvariant()));
        }

        private static string CleanBridge(string? b)
        {
            var s = (b ?? "").Trim();
            s = Regex.Replace(s, @"\s*\(.*?\)\s*$", "");
            return s;
        }

        private static string BuildQemuConf(MigrationQueueItem item, List<DiskSpec> disks, List<NicSpec> nics, string defaultStorage, string machineType,
            IReadOnlyDictionary<DiskSpec, long>? sizes = null)
        {
            var sb = new StringBuilder();
            var vmid = item.VmId!.Value;

            sb.AppendLine($"name: {item.Name}");
            if (item.NativeQcow2SelectedAtQueue || NativeDiskCutoverOwnership.IsManual(item)) sb.AppendLine("onboot: 0");
            sb.AppendLine($"machine: {machineType}");
            sb.AppendLine($"bios: {(item.Uefi ? "ovmf" : "seabios")}");

            // NEW: write ostype if specified (must be a valid Proxmox code like l26, win11, win10, etc.)
            if (!string.IsNullOrWhiteSpace(item.OsType))
                sb.AppendLine($"ostype: {item.OsType}");

            sb.AppendLine("agent: 1,fstrim_cloned_disks=1");
            sb.AppendLine("vga: std");
            sb.AppendLine("ide2: none,media=cdrom");

            if (!string.IsNullOrWhiteSpace(item.Uuid))
            {
                var uuid = NormalizeUuid(item.Uuid);
                if (!string.IsNullOrEmpty(uuid)) sb.AppendLine($"smbios1: uuid={uuid}");
            }

            if (!string.IsNullOrWhiteSpace(item.CpuType))
                sb.AppendLine($"cpu: {item.CpuType}");

            if (item.MemoryMiB is > 0)
                sb.AppendLine($"memory: {item.MemoryMiB}");

            var sockets = GetIntOpt(item, "Sockets", "CpuSockets");
            var cores = GetIntOpt(item, "Cores", "CpuCores");
            var vcpu = GetIntOpt(item, "Vcpu", "vCpu", "VCPU", "TotalCpu", "TotalVcpu");

            if (sockets is > 0 && cores is > 0)
            {
                sb.AppendLine($"sockets: {sockets}");
                sb.AppendLine($"cores: {cores}");
            }
            else if (vcpu is > 0)
            {
                sb.AppendLine("sockets: 1");
                sb.AppendLine($"cores: {vcpu}");
            }

            var scsihw = item.ScsiController;
            if (string.IsNullOrWhiteSpace(scsihw))
            {
                if (item.PrepareVirtio ||
                    disks.Any(d => string.Equals(d.Bus, "scsi", StringComparison.OrdinalIgnoreCase)))
                {
                    scsihw = "virtio-scsi-single";
                }
            }
            if (!string.IsNullOrWhiteSpace(scsihw))
                sb.AppendLine($"scsihw: {scsihw}");

            string? firstBoot = null;
            foreach (var d in item.NativeQcow2SelectedAtQueue || NativeDiskCutoverOwnership.IsManual(item)
                ? disks : disks.OrderBy(d => d.Index ?? 0).ToList())
            {
                var bus = (d.Bus ?? "sata").ToLowerInvariant();
                var idx = d.Index ?? 0;
                var storage = string.IsNullOrWhiteSpace(d.Storage) ? defaultStorage : d.Storage!;
                var desc = FileNamePosix(d.Source ?? "");

                var useIoThread = bus is "scsi" or "virtio";
                var opts = (useIoThread ? "iothread=1," : "") + "discard=on,ssd=1";
                if (sizes is not null && sizes.TryGetValue(d, out var bytes))
                    opts += ",size=" + NativeQcow2ProxmoxVmCreator.FormatSize(bytes);

                sb.AppendLine($"{bus}{idx}: {storage}:{vmid}/{desc},{opts}");
                firstBoot ??= $"{bus}{idx}";
            }
            if (firstBoot != null)
                sb.AppendLine($"boot: order={firstBoot}");

            if (item.NativeQcow2SelectedAtQueue || NativeDiskCutoverOwnership.IsManual(item))
            {
                foreach (var line in NativeQcow2ProxmoxVmCreator.BuildNicLines(nics.Select(n =>
                    new NativeQcow2ProxmoxVmCreator.Nic(n.Model ?? "virtio", n.Mac, n.Bridge, n.Vlan)).ToArray()))
                    sb.AppendLine(line);
            }
            else for (int i = 0; i < nics.Count; i++)
            {
                var n = nics[i];
                var parts = new List<string>();
                var model = string.IsNullOrWhiteSpace(n.Model) ? "virtio" : n.Model!;
                var mac = NormalizeMac(n.Mac);
                var bridge = CleanBridge(n.Bridge);

                parts.Add(string.IsNullOrWhiteSpace(mac) ? model : $"{model}={mac}");
                if (!string.IsNullOrWhiteSpace(bridge)) parts.Add($"bridge={bridge}");
                if (n.Vlan is > 0) parts.Add($"tag={n.Vlan}");
                //parts.Add("firewall=1");

                sb.AppendLine($"net{i}: {string.Join(",", parts)}");
            }

            // qm.conf is a Linux text file even when BareProx runs on Windows.
            return sb.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
        }


        private static int? GetIntOpt(object obj, params string[] propertyNames)
        {
            var t = obj.GetType();
            foreach (var name in propertyNames)
            {
                var p = t.GetProperty(name);
                if (p == null) continue;

                var v = p.GetValue(obj);
                if (v == null) continue;

                try { return Convert.ToInt32(v); }
                catch { }
            }
            return null;
        }

        private static string MakeSafeDiskFileName(int vmid, int index)
        {
            // Keep it simple & safe: no spaces, short, predictable.
            // Example: vm-118-disk-0.vmdk
            return $"vm-{vmid}-disk-{index}.vmdk";
        }

        // ---------------- Internal DTOs ----------------

        private sealed class DiskSpec
        {
            public string? Source { get; set; }
            public string? Storage { get; set; }
            public string? Bus { get; set; }
            public int? Index { get; set; }
        }

        private sealed class NicSpec
        {
            public string? Model { get; set; }
            public string? Mac { get; set; }
            public string? Bridge { get; set; }
            public int? Vlan { get; set; }
        }
    }
}
