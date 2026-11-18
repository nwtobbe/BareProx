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

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Proxmox.Helpers;
using BareProx.Services.Proxmox.Ops;
using BareProx.Services.Restore;
using BareProx.Services.Proxmox.Snapshots;
using BareProx.Services.Proxmox; // for ProxmoxService (temp rename helper)
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Proxmox.Restore
{
    public sealed class ProxmoxRestore : IProxmoxRestore
    {
        private readonly IDbContextFactory<ApplicationDbContext> _dbf;
        private readonly IEncryptionService _enc;
        private readonly IProxmoxHelpersService _helpers;
        private readonly IProxmoxOpsService _ops;
        private readonly IProxmoxSnapshotsService _snaps;
        private readonly IProxmoxSnapChains _snapChains;     // NEW: snapshot-chain ops
        private readonly ProxmoxService _proxmox;             // TEMP: for RenameVmDirectoryAndFilesAsync
        private readonly ILogger<ProxmoxRestore> _log;
        private readonly IServiceProvider _services;

        public ProxmoxRestore(
            IDbContextFactory<ApplicationDbContext> dbf,
            IEncryptionService enc,
            IProxmoxHelpersService helpers,
            IProxmoxOpsService ops,
            IProxmoxSnapshotsService snaps,
            IProxmoxSnapChains snapChains,
            ProxmoxService proxmox, // TEMP until rename helper is moved out
            ILogger<ProxmoxRestore> log, IServiceProvider services)
        {
            _dbf = dbf;
            _enc = enc;
            _helpers = helpers;
            _ops = ops;
            _snaps = snaps;
            _snapChains = snapChains;
            _proxmox = proxmox;
            _log = log;
            _services = services;
        }

        public async Task<bool> RestoreVmFromConfigAsync(
            RestoreFormViewModel model,
            string hostAddress,
            string cloneStorageName,
            bool snapshotChainActive = false,
            CancellationToken ct = default,
            Func<string, string, Task>? log = null)
        {
            using var db = await _dbf.CreateDbContextAsync(ct);

            using var rootDoc = JsonDocument.Parse(model.OriginalConfig);
            if (!rootDoc.RootElement.TryGetProperty("config", out var config))
                return false;

            var cluster = await db.ProxmoxClusters.Include(c => c.Hosts).SingleOrDefaultAsync(x => x.Id == model.ClusterId, ct);
            if (cluster == null) return false;
            var host = cluster.Hosts.FirstOrDefault(h => h.HostAddress == hostAddress);
            if (host?.Hostname is null) return false;
            var nodeName = host.Hostname;

            var anyQueryable = (await _helpers.GetQueryableHostsAsync(cluster, ct)).Any();
            var anyConfigured = cluster.Hosts?.Any() ?? false;

            if (!anyQueryable && !anyConfigured) return false;


            if (!model.NewVmId.HasValue)
                throw new InvalidOperationException("A valid new VMID is required.");
            var vmid = (await RestoreService.CheckNewRestoreVmidAsync(
                _services, _ops, cluster, hostAddress, model.NewVmId, ct, model.JobId)).ToString(System.Globalization.CultureInfo.InvariantCulture);

            var payload = _helpers.FlattenConfig(config);
            payload.Remove("lock");

            // Detect old storage name from any disk line
            string? oldStorageName = null;
            var diskKeys = payload.Keys
                .Where(k => Regex.IsMatch(k, @"^(scsi|virtio|sata|efidisk|tpmstate)\d+$", RegexOptions.IgnoreCase))
                .ToList();

            foreach (var key in diskKeys)
            {
                var val = payload[key];
                if (!string.IsNullOrEmpty(val) && val.Contains(":"))
                {
                    oldStorageName = val.Split(':', 2)[0].Trim();
                    break;
                }
            }
            if (string.IsNullOrEmpty(oldStorageName))
                throw new InvalidOperationException("Failed to determine oldStorageName from config.");

            payload["name"] = model.NewVmName;
            var backupMeta = payload.GetValueOrDefault("meta") ?? "";
            payload.Remove("meta");
            payload.Remove("digest");
            payload["protection"] = "0";

            // Disconnect NICs if requested
            if (model.StartDisconnected)
            {
                foreach (var netKey in payload.Keys.Where(k => Regex.IsMatch(k, @"^net\d+$", RegexOptions.IgnoreCase)).ToList())
                {
                    var def = payload[netKey];
                    payload[netKey] = Regex.IsMatch(def, @"\blink_down=\d")
                        ? Regex.Replace(def, @"\blink_down=\d", "link_down=1")
                        : def + ",link_down=1";
                }
            }

            var oldVmid = _helpers.ExtractOldVmidFromConfig(payload)
                         ?? throw new InvalidOperationException("Failed to determine oldVmid from config.");

            // TEMP call (still lives in ProxmoxService)
            await RestoreService.RequireRestoreVmidUnclaimedAsync(_services, cluster.Id, int.Parse(vmid), model.JobId, ct);
            if (!await _proxmox.RenameVmDirectoryAndFilesAsync(nodeName, cloneStorageName, oldVmid, vmid, ct))
                throw new InvalidOperationException($"Could not prepare the clone image directory for VMID {vmid}.");

            _helpers.UpdateDiskPathsInConfig(payload, oldVmid, vmid, cloneStorageName);

            // Global remap old → new storage
            foreach (var key in payload.Keys.ToList())
            {
                var val = payload[key];
                if (!string.IsNullOrEmpty(val))
                    payload[key] = val.Replace(oldStorageName, cloneStorageName, StringComparison.OrdinalIgnoreCase);
            }

            // Explicit vmstate
            if (payload.ContainsKey("vmstate"))
            {
                payload["vmstate"] = RemapStorageAndVmid(payload["vmstate"], oldStorageName!, cloneStorageName, oldVmid, vmid);
            }

            // New IDs
            string? newUuid = null, newVmgen = null;
            if (model.GenerateNewUuid)
            {
                newUuid = Guid.NewGuid().ToString("D");
                newVmgen = Guid.NewGuid().ToString("D");

                if (payload.TryGetValue("smbios1", out var smbios))
                {
                    var parts = smbios.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                      .Where(p => !p.StartsWith("uuid=", StringComparison.OrdinalIgnoreCase));
                    payload["smbios1"] = string.Join(",", parts.Append($"uuid={newUuid}"));
                }
                else
                {
                    payload["smbios1"] = $"uuid={newUuid}";
                }
                payload["vmgenid"] = newVmgen!;
            }

            // Build .conf

            if (!string.IsNullOrWhiteSpace(model.NewVmName))
                payload["name"] = model.NewVmName.Trim();

            var sb = new StringBuilder();
            foreach (var kv in payload) sb.AppendLine($"{kv.Key}: {kv.Value}");

            // Snapshots
            if (rootDoc.RootElement.TryGetProperty("snapshots", out var snapElem) &&
                snapElem.ValueKind == JsonValueKind.Object)
            {
                foreach (var snapProp in snapElem.EnumerateObject())
                {
                    sb.AppendLine($"[{snapProp.Name}]");

                    var snapDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var snapLine in snapProp.Value.EnumerateObject())
                        snapDict[snapLine.Name] = snapLine.Value.GetString() ?? "";

                    // Snapshot rollback can restore the saved VM name.
                    if (snapDict.ContainsKey("name"))
                        snapDict["name"] = payload["name"];

                    if (model.StartDisconnected)
                    {
                        foreach (var netKey in snapDict.Keys.Where(k => Regex.IsMatch(k, @"^net\d+$", RegexOptions.IgnoreCase)).ToList())
                        {
                            var def = snapDict[netKey];
                            snapDict[netKey] = Regex.IsMatch(def, @"\blink_down=\d")
                                ? Regex.Replace(def, @"\blink_down=\d", "link_down=1")
                                : def + ",link_down=1";
                        }
                    }

                    if (newUuid != null && newVmgen != null)
                    {
                        if (snapDict.TryGetValue("smbios1", out var smbiosSnap))
                        {
                            var parts = smbiosSnap.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                                  .Where(p => !p.StartsWith("uuid=", StringComparison.OrdinalIgnoreCase));
                            snapDict["smbios1"] = string.Join(",", parts.Append($"uuid={newUuid}"));
                        }
                        else
                        {
                            snapDict["smbios1"] = $"uuid={newUuid}";
                        }
                        snapDict["vmgenid"] = newVmgen;
                    }

                    _helpers.UpdateDiskPathsInConfig(snapDict, oldVmid, vmid, cloneStorageName);

                    foreach (var k in snapDict.Keys.ToList())
                    {
                        var v = snapDict[k];
                        if (!string.IsNullOrEmpty(v))
                            snapDict[k] = v.Replace(oldStorageName, cloneStorageName, StringComparison.OrdinalIgnoreCase);
                    }

                    if (snapDict.TryGetValue("vmstate", out var vmstateValue))
                    {
                        snapDict["vmstate"] = RemapStorageAndVmid(vmstateValue, oldStorageName!, cloneStorageName, oldVmid, vmid);
                    }

                    foreach (var snapKvp in snapDict)
                        sb.AppendLine($"{snapKvp.Key}: {snapKvp.Value}");
                }
            }

            if (!payload.ContainsKey("storage"))
                payload["storage"] = cloneStorageName;

            // Upload config
            var configContent = sb.ToString();

            await PublishFlexCloneRestoreConfigAsync(model, cluster, host, vmid, configContent,
                backupMeta, restoreOriginal: false, ct);

            // Snapshot-chain repair is best-effort; requested rollback must succeed.
            // Post-rollback snapshot deletion failures are reported as warnings.
            try
            {
                var vmidInt = int.Parse(vmid);
                var snaps = await _snaps.GetSnapshotListAsync(cluster, nodeName, hostAddress, vmidInt, ct);
                if (snaps != null && snaps.Count > 0)
                {
                    var bareproxSnap = snaps
                        .Where(s => !string.IsNullOrWhiteSpace(s.Name) && s.Name.StartsWith("BareProx-", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(s => s.Snaptime)
                        .FirstOrDefault();

                    var newestNonCurrent = snaps
                        .Where(s => !string.Equals(s.Name, "current", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(s => s.Snaptime)
                        .FirstOrDefault();

                    if (newestNonCurrent != null)
                    {
                        try
                        {
                            // UPDATED: use the new snap-chains service
                            await _snapChains.RepairExternalSnapshotChainAsync(nodeName, cloneStorageName, vmidInt, ct);
                            _log.LogInformation("Repaired external snapshot chain for VMID {Vmid}.", vmidInt);
                        }
                        catch (Exception ex)
                        {
                            _log.LogWarning(ex, "Snapshot chain repair failed for VMID {Vmid}; continuing.", vmidInt);
                        }
                    }

                    if (model.RollbackSnapshot)
                    {
                        var targetSnap = bareproxSnap ?? newestNonCurrent;
                        await RestoreService.CompleteRestoreSnapshotRollbackAsync(
                            _snaps, _ops, cluster, nodeName, hostAddress, vmidInt,
                            targetSnap?.Name, _log, log, ct);
                    }
                }
                else if (model.RollbackSnapshot)
                {
                    throw new InvalidOperationException("The VM was restored, but no Proxmox snapshot was found for the requested rollback.");
                }
            }
            catch (Exception ex) when (!model.RollbackSnapshot && !ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Optional post-restore snapshot handling skipped due to error.");
            }

            // Optional: regenerate MACs
            if (model.GenerateNewMacAddresses)
            {
                var netKeys = payload.Keys.Where(k => Regex.IsMatch(k, @"^net\d+$", RegexOptions.IgnoreCase))
                                          .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                                          .ToList();

                if (netKeys.Count > 0)
                {
                    var sshUser2 = cluster.Username.Split('@')[0];
                    var sshPass2 = _enc.Decrypt(cluster.PasswordHash);

                    using var ssh2 = new Renci.SshNet.SshClient(hostAddress, sshUser2, sshPass2);
                    ssh2.Connect();

                    foreach (var netKey in netKeys)
                    {
                        var def = payload[netKey];
                        var parts = def.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                        if (parts.Count == 0) continue;

                        var modelToken = parts[0];
                        var modelOnly = modelToken.Split('=', 2)[0];

                        var tail = parts.Skip(1);
                        var newNetValue = string.Join(",", new[] { modelOnly }.Concat(tail));

                        var netIdx = Regex.Match(netKey, @"^net(\d+)$", RegexOptions.IgnoreCase).Groups[1].Value;
                        var qmCmd = $"qm set {vmid} -net{netIdx} \"{newNetValue}\"";

                        using var cmd2 = ssh2.CreateCommand(qmCmd);
                        var _ = cmd2.Execute();
                        if (cmd2.ExitStatus != 0)
                        {
                            _log.LogWarning("Failed to regenerate MAC for {NetKey} on VMID {Vmid}. Exit={Exit} Error={Err}",
                                netKey, vmid, cmd2.ExitStatus, cmd2.Error);
                        }
                        else
                        {
                            _log.LogInformation("Regenerated MAC for {NetKey} on VMID {Vmid} using '{NewVal}'.",
                                netKey, vmid, newNetValue);
                        }
                    }

                    ssh2.Disconnect();
                }
            }

            return true;
        }

        public async Task<bool> RestoreVmFromConfigWithOriginalIdAsync(
            RestoreFormViewModel model,
            string hostAddress,
            string cloneStorageName,
            bool snapshotChainActive = false,
            CancellationToken ct = default,
            Func<string, string, Task>? log = null)
        {
            using var db = await _dbf.CreateDbContextAsync(ct);

            using var rootDoc = JsonDocument.Parse(model.OriginalConfig);
            if (!rootDoc.RootElement.TryGetProperty("config", out var config) &&
                !rootDoc.RootElement.TryGetProperty("data", out config))
                return false;

            var cluster = await db.ProxmoxClusters.Include(c => c.Hosts).SingleOrDefaultAsync(x => x.Id == model.ClusterId, ct);
            if (cluster == null) return false;
            var host = cluster.Hosts.FirstOrDefault(h => h.HostAddress == hostAddress);
            if (host?.Hostname is null) return false;
            var nodeName = host.Hostname;

            var anyQueryable = (await _helpers.GetQueryableHostsAsync(cluster, ct)).Any();
            var anyConfigured = cluster.Hosts?.Any() ?? false;

            if (!anyQueryable && !anyConfigured) return false;


            var vmid = int.Parse(model.VmId).ToString();
            var payload = _helpers.FlattenConfig(config);
            payload.Remove("lock");

            if (model.StartDisconnected)
            {
                foreach (var netKey in payload.Keys.Where(k => Regex.IsMatch(k, @"^net\d+$", RegexOptions.IgnoreCase)).ToList())
                {
                    var def = payload[netKey];
                    payload[netKey] = Regex.IsMatch(def, @"\blink_down=\d")
                        ? Regex.Replace(def, @"\blink_down=\d", "link_down=1")
                        : def + ",link_down=1";
                }
            }

            // Detect old storage
            string? oldStorageName = null;
            var diskKeys = payload.Keys
                .Where(k => Regex.IsMatch(k, @"^(scsi|virtio|ide|sata|efidisk|tpmstate)\d+$", RegexOptions.IgnoreCase))
                .ToList();

            foreach (var key in diskKeys)
            {
                var val = payload[key];
                if (!string.IsNullOrEmpty(val) && val.Contains(":"))
                {
                    oldStorageName = val.Split(':', 2)[0].Trim();
                    break;
                }
            }
            if (string.IsNullOrEmpty(oldStorageName))
                throw new InvalidOperationException("Failed to determine oldStorageName from config.");

            var backupMeta = payload.GetValueOrDefault("meta") ?? "";
            payload.Remove("meta");
            payload.Remove("digest");
            payload["protection"] = "0";
            payload["storage"] = cloneStorageName;

            // Remap disk paths in main config
            foreach (var diskKey in diskKeys)
            {
                var diskVal = payload[diskKey];
                if (!diskVal.Contains(":")) continue;

                // keep filename/options
                var parts = diskVal.Split(new[] { ':' }, 2);
                var diskDef = parts[1];
                var sub = diskDef.Split(new[] { ',' }, 2);
                var filenameWithExt = sub[0];
                var options = sub.Length > 1 ? "," + sub[1] : string.Empty;

                payload[diskKey] = $"{cloneStorageName}:{filenameWithExt}{options}";
            }

            // Global replace
            foreach (var key in payload.Keys.ToList())
            {
                var val = payload[key];
                if (!string.IsNullOrEmpty(val))
                    payload[key] = val.Replace(oldStorageName, cloneStorageName, StringComparison.OrdinalIgnoreCase);
            }

            if (payload.ContainsKey("vmstate"))
            {
                payload["vmstate"] = RemapStorageAndVmid(payload["vmstate"], oldStorageName!, cloneStorageName, vmid, vmid);
            }

            // Build .conf
            var sb = new StringBuilder();
            foreach (var kv in payload) sb.AppendLine($"{kv.Key}: {kv.Value}");

            // Snapshots
            if (rootDoc.RootElement.TryGetProperty("snapshots", out var snapElem) &&
                snapElem.ValueKind == JsonValueKind.Object)
            {
                foreach (var snapProp in snapElem.EnumerateObject())
                {
                    sb.AppendLine($"[{snapProp.Name}]");

                    var snapDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var snapLine in snapProp.Value.EnumerateObject())
                        snapDict[snapLine.Name] = snapLine.Value.GetString() ?? "";

                    if (model.StartDisconnected)
                    {
                        foreach (var netKey in snapDict.Keys.Where(k => Regex.IsMatch(k, @"^net\d+$", RegexOptions.IgnoreCase)).ToList())
                        {
                            var def = snapDict[netKey];
                            snapDict[netKey] = Regex.IsMatch(def, @"\blink_down=\d")
                                ? Regex.Replace(def, @"\blink_down=\d", "link_down=1")
                                : def + ",link_down=1";
                        }
                    }

                    var snapDiskKeys = snapDict.Keys
                        .Where(k => Regex.IsMatch(k, @"^(scsi|virtio|ide|sata|efidisk|tpmstate)\d+$", RegexOptions.IgnoreCase))
                        .ToList();

                    foreach (var diskKey in snapDiskKeys)
                    {
                        var diskVal = snapDict[diskKey];
                        if (!diskVal.Contains(":")) continue;

                        // skip plain CD-ROMs unless cloud-init
                        if (diskVal.Contains("media=cdrom", StringComparison.OrdinalIgnoreCase) &&
                            !diskVal.Contains("cloudinit", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var parts = diskVal.Split(new[] { ':' }, 2);
                        var diskDef = parts[1];
                        var sub = diskDef.Split(new[] { ',' }, 2);
                        var filenameWithExt = sub[0];
                        var options = sub.Length > 1 ? "," + sub[1] : string.Empty;

                        snapDict[diskKey] = $"{cloneStorageName}:{filenameWithExt}{options}";
                    }

                    foreach (var key in snapDict.Keys.ToList())
                    {
                        var val = snapDict[key];
                        if (!string.IsNullOrEmpty(val))
                            snapDict[key] = val.Replace(oldStorageName, cloneStorageName, StringComparison.OrdinalIgnoreCase);
                    }

                    if (snapDict.TryGetValue("vmstate", out var vmstateValue))
                    {
                        snapDict["vmstate"] = RemapStorageAndVmid(vmstateValue, oldStorageName!, cloneStorageName, vmid, vmid);
                    }

                    foreach (var snapKvp in snapDict)
                        sb.AppendLine($"{snapKvp.Key}: {snapKvp.Value}");
                }
            }

            // Upload config
            var configContent = sb.ToString();

            var originalDisks = await PublishFlexCloneRestoreConfigAsync(model, cluster, host, vmid, configContent,
                backupMeta, restoreOriginal: true, ct);
            if (originalDisks is { Volumes.Length: > 0 })
            {
                var message = $"Original disks pending removal after restore: {string.Join(", ", originalDisks.Volumes)}";
                _log.LogInformation("{RestoreDiskProgress}", message);
                if (log is not null) await log("Info", message);
            }

            // Snapshot-chain repair is best-effort; requested rollback must succeed.
            // Post-rollback snapshot deletion failures are reported as warnings.
            try
            {
                var vmidInt = int.Parse(vmid);
                var snaps = await _snaps.GetSnapshotListAsync(cluster, nodeName, hostAddress, vmidInt, ct);
                if (snaps != null && snaps.Count > 0)
                {
                    var bareproxSnap = snaps
                        .Where(s => !string.IsNullOrWhiteSpace(s.Name) && s.Name.StartsWith("BareProx-", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(s => s.Snaptime)
                        .FirstOrDefault();

                    var newestNonCurrent = snaps
                        .Where(s => !string.Equals(s.Name, "current", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(s => s.Snaptime)
                        .FirstOrDefault();

                    if (newestNonCurrent != null)
                    {
                        try
                        {
                            // UPDATED: use the new snap-chains service
                            await _snapChains.RepairExternalSnapshotChainAsync(nodeName, cloneStorageName, vmidInt, ct);
                            _log.LogInformation("Repaired external snapshot chain for VMID {Vmid}.", vmidInt);
                        }
                        catch (Exception ex)
                        {
                            _log.LogWarning(ex, "Snapshot chain repair failed for VMID {Vmid}; continuing.", vmidInt);
                        }
                    }

                    if (model.RollbackSnapshot)
                    {
                        var targetSnap = bareproxSnap ?? newestNonCurrent;
                        await RestoreService.CompleteRestoreSnapshotRollbackAsync(
                            _snaps, _ops, cluster, nodeName, hostAddress, vmidInt,
                            targetSnap?.Name, _log, log, ct);
                    }
                }
                else if (model.RollbackSnapshot)
                {
                    throw new InvalidOperationException("The VM was restored, but no Proxmox snapshot was found for the requested rollback.");
                }
            }
            catch (Exception ex) when (!model.RollbackSnapshot && !ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Optional post-restore snapshot handling skipped due to error.");
            }

            if (originalDisks is { Volumes.Length: > 0 })
                await RemoveReplacedOriginalDisksAsync(model, cluster, host, int.Parse(vmid), originalDisks, log, ct);

            return true;
        }

        private sealed record OriginalDiskCleanup(string Uid, string[] Volumes);
        private const string OriginalDiskReceiptPrefix = "BP_ORIGINAL_DISKS:";

        // Preserve the assigned UID during configuration publication. On 9.3+
        // replacing an existing guest is an in-place config update, not a
        // destroy/recreate (which can violate enforced unique VMID policy).
        private async Task<OriginalDiskCleanup?> PublishFlexCloneRestoreConfigAsync(RestoreFormViewModel model,
            ProxmoxCluster cluster, ProxmoxHost host, string vmid, string configContent,
            string backupMeta, bool restoreOriginal, CancellationToken ct)
        {
            var id = int.Parse(vmid);
            bool replacing = model.UseGuestIdentity && restoreOriginal && !model.OriginalVmMissing;
            var owner = replacing ? cluster.Hosts.Single(h =>
                h.HostAddress == model.OriginalHostAddress && h.Hostname == model.OriginalHostName) : host;
            var sshUser = cluster.Username.Split('@')[0];
            var sshPass = _enc.Decrypt(cluster.PasswordHash);
            using var ssh = new Renci.SshNet.SshClient(owner.HostAddress, sshUser, sshPass);
            await ssh.ConnectAsync(ct);
            if (!string.Equals(await RestoreService.RunRestoreCommandAsync(ssh, "hostname -s", ct),
                owner.Hostname, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Restore SSH identity differs from the configuration owner.");
            var target = owner.Id == host.Id ? "" : host.Hostname!;
            using var destinationSsh = owner.Id != host.Id
                ? new Renci.SshNet.SshClient(host.HostAddress, sshUser, sshPass) : null;
            if (destinationSsh != null) await destinationSsh.ConnectAsync(ct);
            var landing = destinationSsh ?? ssh;
            if (!string.Equals(await RestoreService.RunRestoreCommandAsync(landing, "hostname -s", ct),
                host.Hostname, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Restore target SSH identity differs from the selected node.");
            var expected = "";
            await RestoreService.RequireRestoreVmidUnclaimedAsync(_services, cluster.Id, id, model.JobId, ct);
            if (replacing)
            {
                var savedUid = RestoreService.ReadRestoreGuestUid(backupMeta);
                // Recheck the live UID before shutdown, then again under the
                // configuration lock. Never overwrite another guest.
                var liveConfig = await RestoreService.RunRestoreCommandAsync(ssh,
                    $"cat -- /etc/pve/qemu-server/{id}.conf", ct);
                var liveUid = RestoreService.ReadRestoreGuestUid(RestoreService.ReadCurrentRestoreMeta(liveConfig));
                if (savedUid != null && !string.Equals(savedUid, liveUid, StringComparison.Ordinal))
                    throw new InvalidOperationException("Existing Proxmox guest UID differs from the backup; replacement refused.");
                if (await RestoreService.RunRestoreCommandAsync(ssh, $"qm status {id}", ct) != "status: stopped")
                    await RestoreService.RunRestoreCommandAsync(ssh, $"qm shutdown {id} --timeout 120", ct);
                const string acquire = """
                    my ($id, $uid) = @ARGV;
                    PVE::Cluster::check_cfs_quorum();
                    PVE::QemuConfig->lock_config($id, sub {
                        my $conf = PVE::QemuConfig->load_config($id);
                        PVE::QemuConfig->check_lock($conf);
                        die "VM is running\n" if PVE::QemuServer::check_running($id);
                        my $path = PVE::QemuConfig->config_file($id);
                        my $identity = PVE::GuestIdentity::parse_identity_from_raw_config(PVE::Tools::file_get_contents($path));
                        die "Guest UID mismatch; replacement refused\n" if length($uid) &&
                            (!$identity || $identity->{uid} ne $uid);
                        $conf->{lock} = 'create';
                        PVE::QemuConfig->write_config($id, $conf);
                        print MIME::Base64::encode_base64(PVE::Tools::file_get_contents($path), '');
                    });
                    """;
                expected = await RestoreService.RunRestoreCommandAsync(ssh,
                    $"perl -MPVE::Cluster -MPVE::QemuConfig -MPVE::QemuServer -MPVE::Tools -MPVE::GuestIdentity -MMIME::Base64 -e {RestoreService.QuoteRestoreArg(acquire)} -- {id} {RestoreService.QuoteRestoreArg(liveUid ?? "")}", ct);
            }
            else
                expected = await RestoreService.ReserveRestoreConfigAsync(ssh, id, model.UseGuestIdentity, ct);

            const string install = RestoreService.RestoreIdentityFunctions + "\n" + """
                # Collect references from the active, snapshot and pending
                # sections. Use the PVE drive parser rather than splitting
                # arbitrary drive option strings. Keep superseded volumes as
                # temporary unused entries until rollback/deletion succeeds.
                sub bp_collect_volumes {
                    my ($raw) = @_;
                    my (%volumes, %slots);
                    for my $line (split(/\n/, $raw)) {
                        $line =~ s/\r\z//;
                        next unless $line =~ /\A((?:scsi|virtio|sata|ide|efidisk|tpmstate|unused)\d+|vmstate):\s*(.*?)\s*\z/;
                        my ($key, $value) = ($1, $2);
                        $slots{$key} = 1 if $key =~ /\Aunused\d+\z/;
                        my $vol;
                        if ($key eq 'vmstate') {
                            $vol = $value;
                        } else {
                            my $drive = PVE::QemuServer::Drive::parse_drive($key, $value);
                            die "Could not verify original or restored drive reference: $key\n" unless $drive && defined($drive->{file});
                            next if PVE::QemuServer::Drive::drive_is_cdrom($drive, 1);
                            $vol = $drive->{file};
                        }
                        next if $vol eq 'none' || $vol eq 'cdrom';
                        die "Empty restore volume reference\n" unless length($vol);
                        $volumes{$vol} = 1;
                    }
                    return (\%volumes, \%slots);
                }
                sub bp_stage_original_volumes {
                    my ($current, $restored) = @_;
                    my ($old, undef) = bp_collect_volumes($current);
                    my ($new, $slots) = bp_collect_volumes($restored);
                    my @retained = sort grep { !$new->{$_} } keys %$old;
                    my @lines;
                    for my $vol (@retained) {
                        my $key;
                        for my $index (0 .. $PVE::QemuServer::Drive::MAX_UNUSED_DISKS - 1) {
                            my $candidate = "unused$index";
                            next if $slots->{$candidate};
                            $key = $candidate;
                            last;
                        }
                        die "Not enough unused disk slots to retain all original volumes\n" unless defined($key);
                        my $drive = PVE::QemuServer::Drive::parse_drive($key, $vol);
                        die "Original volume cannot be represented as an unused disk\n"
                            unless $drive && $drive->{file} eq $vol;
                        $slots->{$key} = 1;
                        push @lines, "$key: $vol\n";
                    }
                    # Insert only in the active configuration, before any
                    # pending/snapshot section; never replace existing unusedN.
                    return (join('', @lines) . $restored, \@retained);
                }
                my ($id, $raw, $expected, $mode, $backup_meta, $existing, $adopt, $target) = @ARGV;
                PVE::QemuConfig->lock_config($id, sub {
                    my $conf = PVE::QemuConfig->load_config($id);
                    die "VM restore lock is missing\n" if ($conf->{lock} // '') ne 'create';
                    die "VM is running\n" if PVE::QemuServer::check_running($id);
                    my $path = PVE::QemuConfig->config_file($id);
                    my $current = PVE::Tools::file_get_contents($path);
                    die "Unexpected reserved configuration\n" unless $current eq MIME::Base64::decode_base64($expected);
                    my $target_path = "/etc/pve/nodes/$target/qemu-server/$id.conf";
                    die "Target configuration already exists or target node is unavailable\n"
                        if length($target) && (-e $target_path || -l $target_path || !-d "/etc/pve/nodes/$target/qemu-server");
                    my ($restored, $assigned, $uid) = bp_identity_config(
                        "lock: create\n" . MIME::Base64::decode_base64($raw), $current,
                        $mode, $backup_meta, $existing, $target);
                    my $retained = [];
                    if ($mode && $existing) {
                        ($restored, $retained) = bp_stage_original_volumes($current, $restored);
                    }
                    PVE::Tools::file_set_contents($path, $restored);
                    bp_adopt_restore_uid($id, $mode, $adopt, $assigned, $uid);
                    if (length($target)) {
                        die "Target config appeared during restore\n" if -e $target_path || -l $target_path;
                        rename($path, $target_path) or die "Could not transfer locked restored config: $!\n";
                    }
                    if ($mode && $existing) {
                        print "BP_ORIGINAL_DISKS:" . JSON::PP::encode_json({
                            Uid => $assigned->{uid}, Volumes => $retained
                        }) . "\n";
                    }
                });
                """;
            OriginalDiskCleanup? cleanup = null;
            try
            {
                await RestoreService.RequireRestoreVmidUnclaimedAsync(_services, cluster.Id, id, model.JobId, ct);
                var outcome = await RestoreService.RunRestoreCommandAsync(ssh,
                    $"perl -MPVE::QemuConfig -MPVE::QemuServer -MPVE::QemuServer::Drive -MPVE::Tools -MMIME::Base64 -MJSON::PP -e {RestoreService.QuoteRestoreArg(install)} -- " +
                    $"{id} {RestoreService.QuoteRestoreArg(Convert.ToBase64String(Encoding.UTF8.GetBytes(configContent)))} " +
                    $"{RestoreService.QuoteRestoreArg(expected)} {(model.UseGuestIdentity ? 1 : 0)} {RestoreService.QuoteRestoreArg(backupMeta)} " +
                    $"{(replacing ? 1 : 0)} {(restoreOriginal && !replacing ? 1 : 0)} {RestoreService.QuoteRestoreArg(target)}", ct);
                var lines = outcome.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
                if (replacing)
                {
                    var receipt = lines.SingleOrDefault(line => line.StartsWith(OriginalDiskReceiptPrefix, StringComparison.Ordinal))
                        ?? throw new InvalidOperationException("Original disk cleanup evidence missing after publication; inspect VM before retrying.");
                    cleanup = JsonSerializer.Deserialize<OriginalDiskCleanup>(receipt[OriginalDiskReceiptPrefix.Length..]);
                    if (cleanup is null || !Regex.IsMatch(cleanup.Uid ?? "", @"\A[a-z2-7]{20}\z") ||
                        cleanup.Volumes is null || cleanup.Volumes.Any(string.IsNullOrWhiteSpace) ||
                        cleanup.Volumes.Distinct(StringComparer.Ordinal).Count() != cleanup.Volumes.Length)
                        throw new InvalidOperationException("Invalid original disk cleanup evidence; inspect VM before retrying.");
                }
                var diagnostic = string.Join("\n", lines.Where(line => !line.StartsWith(OriginalDiskReceiptPrefix, StringComparison.Ordinal)));
                if (!string.IsNullOrWhiteSpace(diagnostic))
                    _log.LogInformation("Restore VMID {Vmid} publication: {Outcome}", id, diagnostic);
            }
            catch
            {
                // Never remove an existing guest or a changed/published config.
                // For new reservations only, exact byte equality proves the
                // placeholder still belongs to this attempt.
                if (!replacing)
                {
                    const string release = """
                        PVE::Cluster::check_cfs_quorum();
                        my ($id, $expected) = @ARGV;
                        PVE::QemuConfig->lock_config($id, sub {
                            my $path = PVE::QemuConfig->config_file($id);
                            if (-f $path && PVE::Tools::file_get_contents($path) eq MIME::Base64::decode_base64($expected)) {
                                unlink($path) or die "Could not remove restore reservation: $!\n";
                                print "released\n";
                            } else { print "retained\n"; }
                        });
                        """;
                    try
                    {
                        using var reservationCleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        var outcome = await RestoreService.RunRestoreCommandAsync(ssh,
                            $"perl -MPVE::Cluster -MPVE::QemuConfig -MPVE::Tools -MMIME::Base64 -e {RestoreService.QuoteRestoreArg(release)} -- {id} {RestoreService.QuoteRestoreArg(expected)}", reservationCleanup.Token);
                        _log.LogInformation("Failed restore VMID {Vmid} reservation cleanup: {Outcome}.", id, outcome);
                    }
                    catch (Exception error)
                    {
                        _log.LogWarning(error, "Could not safely release failed restore VMID {Vmid} reservation.", id);
                    }
                }
                throw;
            }

            var path = $"/etc/pve/nodes/{host.Hostname}/qemu-server/{id}.conf";
            var configs = await RestoreService.RunRestoreCommandAsync(landing,
                $"find /etc/pve/nodes -mindepth 3 -maxdepth 3 \\( -path '*/qemu-server/{id}.conf' -o -path '*/lxc/{id}.conf' \\) -print", ct);
            if (!string.Equals(configs, path, StringComparison.Ordinal))
                throw new InvalidOperationException("Restored configuration ownership could not be verified; lock retained.");
            await RestoreService.RunRestoreCommandAsync(landing, $"qm config {id} >/dev/null && qm unlock {id}", ct);
            return cleanup;
        }

        // Only the exact old volume IDs captured during locked publication are
        // eligible. Rollback may renumber unused entries, so resolve them again
        // against the same guest UID and use PVE's digest-guarded native delete.
        private async Task RemoveReplacedOriginalDisksAsync(RestoreFormViewModel model,
            ProxmoxCluster cluster, ProxmoxHost host, int vmid, OriginalDiskCleanup cleanup,
            Func<string, string, Task>? log, CancellationToken ct)
        {
            // The replacement is already published. A failed precheck, delete,
            // or absence verification must not turn it into a failed restore.
            // Never replay the original deletion or weaken its safety checks.
            try
            {
                await RemoveReplacedOriginalDisksCoreAsync(model, cluster, host, vmid, cleanup, log, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var message = $"VM restored, but original disk cleanup failed or is unconfirmed. Inspect the VM and storage before retrying. Original disks: {string.Join(", ", cleanup.Volumes)}. {ex.Message}";
                _log.LogWarning(ex, "{RestoreDiskProgress}", message);
                if (log is not null) await log("Warning", message);
            }
        }

        private async Task RemoveReplacedOriginalDisksCoreAsync(RestoreFormViewModel model,
            ProxmoxCluster cluster, ProxmoxHost host, int vmid, OriginalDiskCleanup cleanup,
            Func<string, string, Task>? log, CancellationToken ct)
        {
            await RestoreService.RequireRestoreVmidUnclaimedAsync(_services, cluster.Id, vmid, model.JobId, ct);
            using var ssh = new Renci.SshNet.SshClient(host.HostAddress, cluster.Username.Split('@')[0],
                _enc.Decrypt(cluster.PasswordHash));
            await ssh.ConnectAsync(ct);
            if (!string.Equals(await RestoreService.RunRestoreCommandAsync(ssh, "hostname -s", ct),
                host.Hostname, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Original disk cleanup SSH identity differs from the restored VM owner.");

            const string script = """
                my ($id, $uid, $node, $source, $encoded) = @ARGV;
                my $wanted = JSON::PP::decode_json(MIME::Base64::decode_base64($encoded));
                my %wanted = map { $_ => 1 } @$wanted;
                sub bp_cleanup_config {
                    PVE::Cluster::check_cfs_quorum();
                    my @owners = (glob("/etc/pve/nodes/*/qemu-server/$id.conf"),
                        glob("/etc/pve/nodes/*/lxc/$id.conf"));
                    die "Restored VM ownership changed\n" unless @owners == 1 &&
                        $owners[0] eq "/etc/pve/nodes/$node/qemu-server/$id.conf";
                    my $conf = PVE::QemuConfig->load_config($id);
                    PVE::QemuConfig->check_lock($conf);
                    die "Restored VM is running\n" if PVE::QemuServer::check_running($id);
                    my $identity = PVE::GuestIdentity::parse_identity($conf->{meta});
                    die "Restored guest UID changed\n" unless $identity && $identity->{uid} eq $uid;
                    return $conf;
                }
                my $conf = bp_cleanup_config();
                die "Pending VM changes prevent safe original disk cleanup\n" if keys %{$conf->{pending} // {}};
                my $storecfg = PVE::Storage::config();
                my %slots;
                my %storages;
                for my $key (keys %$conf) {
                    next unless $key =~ /\Aunused\d+\z/;
                    my $drive = PVE::QemuServer::Drive::parse_drive($key, $conf->{$key});
                    die "Invalid unused disk reference\n" unless $drive && defined($drive->{file});
                    my $vol = $drive->{file};
                    next unless $wanted{$vol};
                    die "Duplicate original disk reference: $vol\n" if exists $slots{$vol};
                    my ($sid) = PVE::Storage::parse_volume_id($vol);
                    my $scfg = PVE::Storage::storage_check_enabled($storecfg, $sid, $node);
                    die "Original disk storage is not shared across restore nodes: $vol\n"
                        if $source ne $node && !$scfg->{shared};
                    my ($path, $owner) = PVE::Storage::path($storecfg, $vol);
                    die "Original disk is not owned by the restored VM: $vol\n"
                        unless $path && defined($owner) && $owner == $id;
                    die "Original disk is still referenced by restored configuration: $vol\n"
                        if PVE::QemuServer::Drive::is_volume_in_use($storecfg, $conf, $key, $vol);
                    $slots{$vol} = $key;
                    $storages{$sid} = 1;
                }
                die "Original disk cleanup references changed; inspect unused disks\n"
                    unless keys(%slots) == keys(%wanted);
                sub bp_list_original_disks {
                    my %present;
                    for my $sid (keys %storages) {
                        my $cfg = PVE::Storage::config();
                        PVE::Storage::storage_check_enabled($cfg, $sid, $node);
                        my $listed = PVE::Storage::vdisk_list($cfg, $sid, $id);
                        die "Original disk storage listing unavailable: $sid\n"
                            unless ref($listed->{$sid}) eq 'ARRAY';
                        $present{$_->{volid}} = 1 for @{$listed->{$sid}};
                    }
                    return \%present;
                }
                my $present = bp_list_original_disks();
                for my $vol (@$wanted) {
                    die "Original disk presence cannot be verified: $vol\n" unless $present->{$vol};
                }
                my $digest = $conf->{digest};
                die "Missing VM configuration digest\n" unless $digest && $digest =~ /\A[0-9a-f]{40}\z/i;
                # Unlinking unused entries through native update_vm physically
                # frees owned volumes, checks snapshots, protection and digest.
                # No raw file deletion or unrestricted rescan/destroy.
                system('qm', 'set', $id, '--delete', join(',', sort values %slots),
                    '--digest', $digest) == 0 or die "Native original disk deletion failed; inspect before retrying\n";
                my $after = bp_cleanup_config();
                for my $key (keys %$after) {
                    next unless $key =~ /\Aunused\d+\z/;
                    my $drive = PVE::QemuServer::Drive::parse_drive($key, $after->{$key});
                    die "Invalid unused disk reference after cleanup\n" unless $drive && defined($drive->{file});
                    die "Original disk still registered: $drive->{file}\n" if $wanted{$drive->{file}};
                }
                # Some storage plugins finalize deletion asynchronously.
                # Never repeat a deletion request; only poll for absence.
                for (my $attempt = 0; $attempt < 60; $attempt++) {
                    my $remaining = bp_list_original_disks();
                    if (!grep { $remaining->{$_} } @$wanted) {
                        print "BP_ORIGINAL_DISKS_REMOVED\n";
                        exit 0;
                    }
                    sleep 5;
                }
                die "Original disk deletion could not be verified; inspect storage before retrying\n";
                """;
            var message = $"Removing original disks: {string.Join(", ", cleanup.Volumes)}";
            _log.LogInformation("{RestoreDiskProgress}", message);
            if (log is not null) await log("Info", message);
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(cleanup.Volumes)));
            var output = await RestoreService.RunRestoreCommandAsync(ssh,
                $"perl -MPVE::Cluster -MPVE::QemuConfig -MPVE::QemuServer -MPVE::QemuServer::Drive -MPVE::GuestIdentity -MPVE::Storage -MJSON::PP -MMIME::Base64 -e {RestoreService.QuoteRestoreArg(script)} -- " +
                $"{vmid} {RestoreService.QuoteRestoreArg(cleanup.Uid)} {RestoreService.QuoteRestoreArg(host.Hostname!)} " +
                $"{RestoreService.QuoteRestoreArg(model.OriginalHostName)} {RestoreService.QuoteRestoreArg(encoded)}",
                ct, commandTimeout: TimeSpan.FromMinutes(20));
            if (!output.Split('\n').Any(line => line.TrimEnd('\r') == "BP_ORIGINAL_DISKS_REMOVED"))
                throw new InvalidOperationException("Original disk removal returned no completion evidence.");
            message = $"Original disks removed: {string.Join(", ", cleanup.Volumes)}";
            _log.LogInformation("{RestoreDiskProgress}", message);
            if (log is not null) await log("Info", message);
        }

        // ----- helpers -----

        private static string RemapStorageAndVmid(
            string input,
            string oldStorage,
            string newStorage,
            string oldVmid,
            string newVmid)
        {
            if (string.IsNullOrEmpty(input)) return input;
            var updated = input;

            if (!string.IsNullOrEmpty(oldStorage) && !string.IsNullOrEmpty(newStorage))
            {
                var storagePrefix = new Regex(@"(?i)(?<![A-Za-z0-9_])" + Regex.Escape(oldStorage) + @"(?=:)",
                    RegexOptions.CultureInvariant);
                updated = storagePrefix.Replace(updated, newStorage);
            }

            if (!string.IsNullOrEmpty(oldVmid) && !string.IsNullOrEmpty(newVmid))
            {
                var vmidSegment = new Regex(@"(?:(?<=^)|(?<=:)|(?<=/)|(?<=\\))" + Regex.Escape(oldVmid) + @"(?=(/|\\))",
                    RegexOptions.CultureInvariant);
                updated = vmidSegment.Replace(updated, newVmid);

                var vmToken = new Regex(@"(?i)\bvm-" + Regex.Escape(oldVmid) + "-",
                    RegexOptions.CultureInvariant);
                updated = vmToken.Replace(updated, $"vm-{newVmid}-");
            }

            return updated;
        }
    }
}
