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
using System.Text.RegularExpressions;
using System.Linq;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;

namespace BareProx.Services.Migration
{
    public interface IProxmoxFileScanner
    {
        Task<IReadOnlyList<VmxItemDto>> ScanForVmxAsync(int clusterId, int hostId, string storageIdentifier, CancellationToken ct = default);
        Task<IReadOnlyList<VmxItemDto>> ScanExactVmxAsync(int clusterId, int hostId, string storageIdentifier, string vmxPath, CancellationToken ct = default);
        Task<DatastoreVmScan> ScanInventoryAsync(int clusterId, int hostId, string storageIdentifier,
            Func<VmxItemDto, CancellationToken, Task> publish, CancellationToken ct);
    }

    public sealed record DatastoreVmScan(IReadOnlyList<string> Paths, IReadOnlyList<VmxItemDto> Items);

    public class ProxmoxFileScanner : IProxmoxFileScanner
    {
        // VMX files can contain hundreds of properties. Reuse the same
        // immutable patterns across every VM and request instead of
        // constructing fresh Regex instances inside every parser pass.
        private static readonly Regex VmxPropertyPattern = new(
            @"^\s*([A-Za-z0-9\.\-:_]+)\s*=\s*""(.*)""\s*$", RegexOptions.Compiled);
        private static readonly Regex VmxDiskPattern = new(
            @"^(?<prefix>(scsi|sata|ide|nvme)\d+:\d+)\.fileName$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex VmxNicPattern = new(
            @"^ethernet(?<i>\d+)\.", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex VmxScsiControllerPattern = new(
            @"^scsi(?<i>\d+)\.virtualDev$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex VmxBusControllerPattern = new(
            @"^(?<type>sata|nvme)(?<i>\d+)\.present$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex VmwareSnapshotDiskPattern = new(
            @"-\d{6}(?:-delta|-sesparse)?\.vmdk$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly ApplicationDbContext _db;
        private readonly IEncryptionService _enc;

        public ProxmoxFileScanner(ApplicationDbContext db, IEncryptionService enc)
        {
            _db = db;
            _enc = enc;
        }

        // Cutover checks need only ONE current VMX. Reopen its original
        // metadata, snapshot markers and power-lock evidence on every call,
        // without enumerating unrelated VMware guests.
        public async Task<IReadOnlyList<VmxItemDto>> ScanForVmxAsync(
            int clusterId, int hostId, string storageIdentifier, CancellationToken ct = default) =>
            (await ScanCoreAsync(clusterId, hostId, storageIdentifier, null, null, ct)).Items;

        public async Task<IReadOnlyList<VmxItemDto>> ScanExactVmxAsync(
            int clusterId, int hostId, string storageIdentifier, string vmxPath,
            CancellationToken ct = default) =>
            (await ScanCoreAsync(clusterId, hostId, storageIdentifier, vmxPath, null, ct)).Items;

        public Task<DatastoreVmScan> ScanInventoryAsync(
            int clusterId, int hostId, string storageIdentifier,
            Func<VmxItemDto, CancellationToken, Task> publish, CancellationToken ct) =>
            ScanCoreAsync(clusterId, hostId, storageIdentifier, null, publish, ct);

        private async Task<DatastoreVmScan> ScanCoreAsync(
            int clusterId, int hostId, string storageIdentifier, string? exactVmxPath,
            Func<VmxItemDto, CancellationToken, Task>? publish, CancellationToken ct)
        {
            // Check POSIX syntax even if the operator builds on Windows.
            // The resolved remote path is also verified against the NFS mount
            // to reject traversal and symlinks outside the selected volume.
            var basePath = $"/mnt/pve/{storageIdentifier}";
            if (exactVmxPath is not null &&
                (string.IsNullOrWhiteSpace(storageIdentifier) ||
                 storageIdentifier is "." or ".." ||
                 storageIdentifier.Contains('/') || storageIdentifier.Contains('\\') ||
                 string.IsNullOrWhiteSpace(exactVmxPath) ||
                 !exactVmxPath.StartsWith(basePath + "/", StringComparison.Ordinal) ||
                 !exactVmxPath.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase) ||
                 exactVmxPath.Contains('\\') || exactVmxPath.Contains('\0') ||
                 exactVmxPath.Contains('\r') || exactVmxPath.Contains('\n') ||
                 exactVmxPath[(basePath.Length + 1)..].Split('/').Any(x =>
                     x is "" or "." or ".." or ".snapshot")))
                throw new InvalidDataException(
                    "Exact migration VMX must be a canonical path inside its pinned NFS datastore.");
            var host = await _db.ProxmoxHosts.AsNoTracking().SingleAsync(
                h => h.Id == hostId && h.ClusterId == clusterId, ct);
            var cluster = await _db.ProxmoxClusters.AsNoTracking().FirstAsync(c => c.Id == clusterId, ct);

            // Always use HostAddress for SSH (never Hostname)
            var node = host.HostAddress ?? throw new InvalidOperationException("ProxmoxHost.HostAddress is null/empty.");

            // Normalize SSH username (strip realm like @pam/@pve if present)
            var usernameRaw = cluster.Username ?? throw new InvalidOperationException("ProxmoxCluster.Username is null/empty.");
            var username = usernameRaw.Split('@')[0];

            var password = _enc.Decrypt(cluster.PasswordHash) ?? string.Empty;

            using var ssh = new SshClient(node, username, password);
            ct.ThrowIfCancellationRequested();
            ssh.Connect();
            ct.ThrowIfCancellationRequested();

            // Preflight: ensure base path exists
            var ok = RunText(ssh, $"test -d {Q(basePath)} && echo OK || echo NO").Trim();
            if (!string.Equals(ok, "OK", StringComparison.Ordinal))
            {
                if (publish is not null)
                    throw new IOException("The configured VMware datastore is unavailable.");
                return new([], []);
            }

            // Follow symlinks and match case-insensitively, but never
            // descend into ONTAP .snapshot trees. Filtering with -not -path
            // still walks all historical snapshot directory contents.
            List<string> vmxPaths;
            if (exactVmxPath is null)
            {
                using var listing = ssh.CreateCommand(
                    (publish is null ? "" : $"mountpoint -q -- {Q(basePath)} && ") +
                    $"find -L {Q(basePath)} -type d -name '.snapshot' -prune -o -type f -iname '*.vmx' -print0");
                var found = listing.Execute();
                if (listing.ExitStatus != 0)
                    throw new IOException("The VMware datastore listing did not complete.");
                vmxPaths = found.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Distinct(StringComparer.Ordinal).ToList();
            }
            else
            {
                // Both paths resolve on the actual Proxmox node, not the
                // BareProx server. Fail closed if the VMX has been moved,
                // replaced with an escaping symlink or otherwise disappeared.
                var canonicalRoot = RunText(ssh, "readlink -f -- " + Q(basePath)).Trim();
                var canonicalVmx = RunText(ssh, "readlink -f -- " + Q(exactVmxPath)).Trim();
                if (string.IsNullOrWhiteSpace(canonicalRoot) ||
                    string.IsNullOrWhiteSpace(canonicalVmx) ||
                    !canonicalVmx.StartsWith(canonicalRoot.TrimEnd('/') + "/", StringComparison.Ordinal) ||
                    canonicalVmx.Split('/').Any(x => x == ".snapshot") ||
                    RunText(ssh, "test -f " + Q(exactVmxPath) + " && echo OK || echo NO").Trim() != "OK")
                    throw new InvalidDataException(
                        "Exact migration VMX is missing or resolves outside its pinned NFS datastore.");
                vmxPaths = new List<string> { exactVmxPath };
            }
            ct.ThrowIfCancellationRequested();
            var items = new List<VmxItemDto>();
            // Shared descriptor references need only one remote capacity
            // lookup within this datastore scan; no cross-request staleness.
            var vmdkSizeCache = new Dictionary<string, long?>(StringComparer.Ordinal);

            var canonicalDatastore = publish is null ? null :
                RunText(ssh, "readlink -f -- " + Q(basePath)).Trim();
            if (publish is not null && string.IsNullOrWhiteSpace(canonicalDatastore))
                throw new IOException("The VMware datastore path could not be resolved.");

            foreach (var batch in vmxPaths.Chunk(16))
            {
                ct.ThrowIfCancellationRequested();
                var files = publish is null ? null : ReadVmxBatch(ssh, batch, canonicalDatastore!);
                for (int index = 0; index < batch.Length; index++)
                {
                    var vmxPath = batch[index];
                    ct.ThrowIfCancellationRequested();
                    VmxItemDto item;
                    try
                    {
                        var vmxText = files is null ? RunText(ssh, $"cat {Q(vmxPath)}") : files[index];
                        if (string.IsNullOrWhiteSpace(vmxText)) continue;
                        var dict = ParseVmx(vmxText);

                        var name = dict.TryGetValue("displayname", out var nm) ? nm : Path.GetFileNameWithoutExtension(vmxPath);

                        // guestOS (or guestos) → friendly
                        var guestRaw = dict.TryGetValue("guestOS", out var osCap) ? osCap :
                                       (dict.TryGetValue("guestos", out var osLow) ? osLow : "");
                        // VMware guestOS identifiers are not OS release years.
                        // e.g. windows2022srvNext-64 = Windows Server 2025.
                        var guestLabel = MapGuestOsLabel(guestRaw);
                        // Prefer a verified VMware Tools guest description over the configured VMX
                        // guestOS identifier. windows8srv-64 can describe either 2012 or 2012 R2.
                        // Never claim R2 solely from that identifier.
                        if (dict.TryGetValue("guestInfo.detailed.data", out var detailedData))
                        {
                            var detailOs = Regex.Match(detailedData,
                                @"Windows Server\s+(2012\s*R2|2012|2016|2019|2022|2025)\b",
                                RegexOptions.IgnoreCase);
                            if (detailOs.Success)
                            {
                                var release = Regex.Replace(detailOs.Groups[1].Value.Trim(), @"\s+", " ");
                                guestLabel = "Windows Server " + release.ToUpperInvariant();
                            }
                            else if (guestLabel == "Windows Server 2012 / 2012 R2" &&
                                     Regex.IsMatch(detailedData, @"(?:^|[;,\s])(?:version|build|osVersion)\s*=\s*[^;,\s]*6\.3\.9600\b", RegexOptions.IgnoreCase))
                            {
                                guestLabel = "Windows Server 2012 R2";
                            }
                        }

                        // VMware omits numvcpus for the default single-vCPU configuration.
                        // Preserve explicit positive values; never expose missing/invalid counts as blank.
                        var configuredCpu = TryInt(dict, "numvcpus");
                        var cpu = configuredCpu.GetValueOrDefault() > 0 ? configuredCpu.Value : 1;
                        var mem = TryInt(dict, "memsize");

                        // Disks
                        var disks = BuildDisks(dict, storageIdentifier, vmxPath);
                        long sumGiB = 0;
                        // VMX cutover identity checks need exact disk references,
                        // but not the costly per-disk virtual capacity probes.
                        foreach (var d in disks.Where(d => exactVmxPath is null &&
                            !string.IsNullOrWhiteSpace(d.Source)))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!vmdkSizeCache.TryGetValue(d.Source, out var sizeGiB))
                            {
                                sizeGiB = GetVmdkSizeGiB(ssh, d.Source);
                                vmdkSizeCache[d.Source] = sizeGiB;
                            }
                            if (sizeGiB.HasValue && sizeGiB.Value > 0)
                            {
                                d.SizeGiB = sizeGiB.Value;
                                sumGiB += sizeGiB.Value;
                            }
                        }

                        ct.ThrowIfCancellationRequested();
                        // Independently inspect VMware snapshot artifacts over SSH (no vCenter).
                        var snapshot = InspectVmwareSnapshots(ssh, vmxPath, dict);

                        ct.ThrowIfCancellationRequested();
                        // Advisory NFS lock-file evidence. Lock presence does not prove the
                        // VM is on and absence does not prove it is off.
                        var lockStatus = InspectDatastoreLocks(ssh, vmxPath);

                        // NICs
                        var nics = BuildNics(dict);

                        // Extra metadata
                        var uuidBios = dict.TryGetValue("uuid.bios", out var ub) ? ub : null;
                        var vcUuid = dict.TryGetValue("vc.uuid", out var vu) ? vu : null;
                        var firmware = dict.TryGetValue("firmware", out var fw) ? fw : null; // "efi" or "bios"
                        var secureBoot = TryBool(dict, "uefi.secureBoot.enabled");
                        var tpm2 = TryBool(dict, "tpm2.present") ?? TryBool(dict, "tpm.present");
                        var nvram = dict.TryGetValue("nvram", out var nv) ? nv : null;
                        var diskUuid = TryBool(dict, "disk.EnableUUID");

                        var controllers = BuildControllers(dict);

                        item = new VmxItemDto
                        {
                            Name = name,
                            VmxPath = vmxPath,
                            DatastoreLockStatus = lockStatus,
                            GuestOs = guestLabel,
                            SnapshotCheckPassed = snapshot.checkPassed,
                            HasVmwareSnapshots = snapshot.hasSnapshots,
                            SnapshotWarning = snapshot.warning,
                            GuestOsRaw = string.IsNullOrWhiteSpace(guestRaw) ? null : guestRaw,

                            CpuCores = cpu,
                            MemoryMiB = mem,
                            // Never advertise a partial sum as the total capacity
                            // when one of the attached VMDKs could not be sized.
                            DiskSizeGiB = disks.Count > 0 &&
                                disks.All(d => d.SizeGiB.HasValue && d.SizeGiB.Value > 0) &&
                                sumGiB <= int.MaxValue ? (int)sumGiB : null,
                            Disks = disks,
                            Nics = nics,

                            UuidBios = uuidBios,
                            VcUuid = vcUuid,
                            Firmware = firmware,
                            SecureBoot = secureBoot,
                            Tpm2Present = tpm2,
                            NvramPath = nvram,
                            DiskEnableUuid = diskUuid,
                            Controllers = controllers,

                            Status = "Not queued"
                        };
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // An unreadable VMX is reported separately from a missing path.
                        continue;
                    }

                    items.Add(item);
                    if (publish is not null) await publish(item, ct);
                }
            }

            if (publish is not null &&
                RunText(ssh, $"mountpoint -q -- {Q(basePath)} && printf mounted") != "mounted")
                throw new IOException("The VMware datastore was unmounted during the scan.");
            return new(vmxPaths, items);
        }

        private static string?[] ReadVmxBatch(SshClient ssh, string[] paths, string root)
        {
            // One record per path, even if a VMX disappeared during the scan.
            // The canonical path must still belong to this datastore.
            var command = "root=" + Q(root.TrimEnd('/') + "/") +
                "; for path in " + string.Join(" ", paths.Select(Q)) +
                "; do resolved=$(readlink -f -- \"$path\") || resolved=; " +
                "case \"$resolved\" in \"$root\"*) " +
                "case \"$resolved\" in */.snapshot/*) printf '%s\\n' '-';; " +
                "*) if body=$(base64 -w0 -- \"$path\"); then printf '+%s\\n' \"$body\"; " +
                "else printf '%s\\n' '-'; fi;; esac;; *) printf '%s\\n' '-';; esac; done";
            using var read = ssh.CreateCommand(command);
            var rows = read.Execute().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (read.ExitStatus != 0 || rows.Length != paths.Length)
                throw new IOException("The VMware VMX batch could not be read completely.");
            return rows.Select(row => row.Length > 1 && row[0] == '+'
                ? Encoding.UTF8.GetString(Convert.FromBase64String(row[1..])) : null).ToArray();
        }

        // Checking file-system artifacts is deliberately conservative. A snapshot
        // can be represented by a delta VMDK, .vmsn, populated .vmsd or a VMX
        // disk reference to *-000001.vmdk. Never infer safety from a failed scan.
        private static string InspectDatastoreLocks(SshClient ssh, string vmxPath)
        {
            // Read-only advisory evidence. VMware NFS lock artifacts may be
            // files or directories. The per-VM .vmx.lck path is checked directly
            // before inspecting additional files such as .vswp and .scoreboard.
            // None of these is conclusive proof of live VM power state.
            var directory = Path.GetDirectoryName(vmxPath);
            if (string.IsNullOrWhiteSpace(directory)) return "Unknown";
            try
            {
                using var cmd = ssh.CreateCommand(
                    "if test -e " + Q(vmxPath + ".lck") + "; then echo LOCK; " +
                    "elif find " + Q(directory) +
                    " -maxdepth 1 \\( -name '.lck-*' -o -name '*.lck' " +
                    "-o -name '*.vswp' -o -name '*.scoreboard' \\) -print -quit 2>/dev/null | grep -q .; " +
                    "then echo LOCK; else echo NONE; fi");
                var output = cmd.Execute()?.Trim();
                if (cmd.ExitStatus != 0) return "Unknown";
                return output == "LOCK" ? "LocksDetected"
                    : output == "NONE" ? "NoLocksDetected" : "Unknown";
            }
            catch (Exception)
            {
                return "Unknown";
            }
        }

        private static (bool checkPassed, bool hasSnapshots, string? warning) InspectVmwareSnapshots(
            SshClient ssh, string vmxPath, Dictionary<string, string> vmx)
        {
            var vmDir = vmxPath[..vmxPath.LastIndexOf('/')];
            var reasons = new List<string>();
            var snapshotDisk = VmwareSnapshotDiskPattern;
            foreach (var item in vmx)
            {
                if (Regex.IsMatch(item.Key, @"^(scsi|sata|ide|nvme)\d+:\d+\.fileName$", RegexOptions.IgnoreCase) &&
                    snapshotDisk.IsMatch(item.Value ?? ""))
                    reasons.Add("A disk uses a VMware snapshot VMDK");
            }
            // One-level search prevents warnings from unrelated VMs/directories.
            // Explicit exit codes are critical: inaccessible directories are NOT 'snapshot free'.
            var command = "find " + Q(vmDir) + " -maxdepth 1 -type f " +
                "\\( -iname '*-00000*.vmdk' -o -iname '*-0000*.vmdk' " +
                "-o -iname '*-delta.vmdk' -o -iname '*-sesparse.vmdk' " +
                "-o -iname '*.vmsn' -o -iname '*.vmsd' \\) -print";
            using var cmd = ssh.CreateCommand(command);
            var output = cmd.Execute() ?? "";
            if (cmd.ExitStatus != 0)
                return (false, true, "Could not verify VMware snapshots on the datastore");
            var candidates = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var path in candidates)
            {
                if (!path.EndsWith(".vmsd", StringComparison.OrdinalIgnoreCase))
                {
                    reasons.Add("VMware snapshot/delta file found");
                    continue;
                }
                using var metadataCommand = ssh.CreateCommand("cat " + Q(path));
                var metadata = metadataCommand.Execute() ?? "";
                if (metadataCommand.ExitStatus != 0)
                    return (false, true, "Could not inspect VMware snapshot metadata (.vmsd)");
                // Empty VMSD files, or files recording zero snapshots, are not blockers.
                var countMatch = Regex.Match(metadata, @"(?im)^\s*snapshot\.numSnapshots\s*=\s*""?(\d+)");
                if (countMatch.Success && int.TryParse(countMatch.Groups[1].Value, out var count) && count > 0)
                    reasons.Add("VMware snapshot metadata reports " + count + " snapshots");
                else if (!countMatch.Success && Regex.IsMatch(metadata, @"(?im)^\s*snapshot\d+\."))
                    reasons.Add("VMware snapshot metadata contains snapshot entries");
            }
            return reasons.Count == 0
                ? (true, false, null)
                : (true, true, "VMware snapshot detected: " + string.Join("; ", reasons.Distinct()) + ". Consolidate/remove snapshots in VMware before queueing.");
        }

        // ---- helpers ----
        private static string Q(string p) => $"'{p.Replace("'", "'\"'\"'")}'";

        private static string RunText(SshClient ssh, string cmd)
        {
            using var c = ssh.CreateCommand(cmd);
            return c.Execute() ?? "";
        }

        private static Dictionary<string, string> ParseVmx(string text)
        {
            var rx = VmxPropertyPattern;
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var sr = new StringReader(text);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                var m = rx.Match(line);
                if (m.Success) d[m.Groups[1].Value.Trim()] = m.Groups[2].Value.Trim();
            }
            return d;
        }

        private static int? TryInt(Dictionary<string, string> d, string key)
            => d.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : null;

        private static bool? TryBool(Dictionary<string, string> d, string key)
        {
            if (!d.TryGetValue(key, out var v)) return null;
            var x = v.Trim();
            if (x.Equals("TRUE", StringComparison.OrdinalIgnoreCase)) return true;
            if (x.Equals("FALSE", StringComparison.OrdinalIgnoreCase)) return false;
            if (x == "1") return true;
            if (x == "0") return false;
            return null;
        }

        private static List<VmxDiskDto> BuildDisks(Dictionary<string, string> d, string storageIdentifier, string vmxPath)
        {
            var list = new List<VmxDiskDto>();
            var vmxDir = vmxPath[..vmxPath.LastIndexOf('/')];

            // scsi0:0.fileName, sata1:2.fileName, ide0:1.fileName, nvme0:0.fileName
            var rx = VmxDiskPattern;

            foreach (var kv in d)
            {
                var m = rx.Match(kv.Key);
                if (!m.Success) continue;

                var prefix = m.Groups["prefix"].Value; // e.g., scsi0:0

                // Require present when present flag exists
                if (d.TryGetValue($"{prefix}.present", out var presentStr) &&
                    !presentStr.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Skip non-hardDisk devices
                if (d.TryGetValue($"{prefix}.deviceType", out var devType) &&
                    !devType.Contains("hardDisk", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var file = (kv.Value ?? "").Trim();
                var lower = file.ToLowerInvariant();

                // Skip placeholders/empty backing
                if (string.IsNullOrEmpty(file) ||
                    lower == "emptybackingstring" ||
                    lower.EndsWith("/emptybackingstring"))
                {
                    continue;
                }

                // Only consider VMDK descriptors
                if (!lower.EndsWith(".vmdk"))
                    continue;

                var full = file.StartsWith("/", StringComparison.Ordinal) ? file : $"{vmxDir}/{file}";

                var bus = new string(prefix.TakeWhile(char.IsLetter).ToArray()); // scsi|sata|ide|nvme
                var index = prefix.Split(':').LastOrDefault() ?? "0";

                list.Add(new VmxDiskDto
                {
                    Source = full,
                    Storage = storageIdentifier,
                    Bus = bus,
                    Index = index
                });
            }
            return list;
        }

        private static List<VmxNicDto> BuildNics(Dictionary<string, string> d)
        {
            var idxs = new HashSet<int>();
            var rxIdx = VmxNicPattern;
            foreach (var k in d.Keys)
            {
                var m = rxIdx.Match(k);
                if (m.Success && int.TryParse(m.Groups["i"].Value, out var i)) idxs.Add(i);
            }

            var list = new List<VmxNicDto>();
            foreach (var i in idxs.OrderBy(x => x))
            {
                var p = $"ethernet{i}.";

                if (!d.TryGetValue(p + "present", out var present) ||
                    !present.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                d.TryGetValue(p + "virtualDev", out var model);
                if (string.IsNullOrWhiteSpace(model)) model = "vmxnet3";

                // Prefer address; fall back to generatedAddress (common with addressType=vpx)
                string? mac = null;
                if (!d.TryGetValue(p + "address", out mac) || string.IsNullOrWhiteSpace(mac))
                    d.TryGetValue(p + "generatedAddress", out mac);

                // VMX ethernetX.networkName is the VMware network label. It is not
                // a Proxmox bridge and must never be used as the target bridge.
                d.TryGetValue(p + "networkName", out var sourceNetwork);
                // Distributed portgroups carry an ID in the VMX, not necessarily
                // their display name. Do not invent a VMware network name.
                if (string.IsNullOrWhiteSpace(sourceNetwork) &&
                    d.TryGetValue(p + "dvs.portgroupId", out var dvsPortgroupId) &&
                    !string.IsNullOrWhiteSpace(dvsPortgroupId))
                {
                    sourceNetwork = "DVS / Not available";
                }
                list.Add(new VmxNicDto
                {
                    Model = model!,
                    Mac = mac,
                    SourceNetwork = string.IsNullOrWhiteSpace(sourceNetwork) ? null : sourceNetwork
                });
            }
            return list;
        }

        private static List<VmxControllerDto> BuildControllers(Dictionary<string, string> d)
        {
            var list = new List<VmxControllerDto>();

            // SCSI controllers with model
            var rxScsi = VmxScsiControllerPattern;
            foreach (var kv in d)
            {
                var m = rxScsi.Match(kv.Key);
                if (!m.Success) continue;

                var i = int.Parse(m.Groups["i"].Value);
                var present = true;
                if (d.TryGetValue($"scsi{i}.present", out var pr))
                    present = pr.Equals("TRUE", StringComparison.OrdinalIgnoreCase);

                list.Add(new VmxControllerDto
                {
                    Type = "scsi",
                    Index = i,
                    Model = kv.Value,
                    Present = present
                });
            }

            // SATA / NVMe presence
            var rxBus = VmxBusControllerPattern;
            foreach (var kv in d)
            {
                var m = rxBus.Match(kv.Key);
                if (!m.Success) continue;

                var type = m.Groups["type"].Value.ToLowerInvariant();
                var i = int.Parse(m.Groups["i"].Value);
                var present = kv.Value.Equals("TRUE", StringComparison.OrdinalIgnoreCase);

                list.Add(new VmxControllerDto
                {
                    Type = type,
                    Index = i,
                    Present = present
                });
            }

            return list.OrderBy(x => x.Type).ThenBy(x => x.Index).ToList();
        }

        /// <summary>
        /// Computes VMDK virtual capacity in GiB from descriptor "RW &lt;sectors&gt;" lines.
        /// Falls back to stat of "-flat.vmdk". Never use the tiny descriptor
        /// text file's size as virtual capacity.
        /// </summary>
        private static long? GetVmdkSizeGiB(SshClient ssh, string descriptorPath)
        {
            // 1) Sum virtual sectors from descriptor
            var awkCmd =
                $"awk 'BEGIN{{sum=0}} " +
                @"/^RW[[:space:]]+[0-9]+/ { sum += $2 } " +
                "END{ print sum }' " + Q(descriptorPath) + " 2>/dev/null";
            var sectorsStr = RunText(ssh, awkCmd).Trim();

            if (long.TryParse(sectorsStr, out var sectors) && sectors > 0)
            {
                var bytes = sectors * 512L;
                return (long)Math.Ceiling(bytes / 1024.0 / 1024.0 / 1024.0);
            }

            // 2) Fallback: stat the -flat.vmdk if present
            var flatPath = Regex.Replace(descriptorPath, @"\.vmdk$", "-flat.vmdk", RegexOptions.IgnoreCase);
            var flatBytesStr = RunText(ssh, $"stat -c %s {Q(flatPath)} 2>/dev/null").Trim();
            if (long.TryParse(flatBytesStr, out var flatBytes) && flatBytes > 0)
            {
                return (long)Math.Ceiling(flatBytes / 1024.0 / 1024.0 / 1024.0);
            }

            // Unknown capacity is better than inventing a 1 GiB disk from
            // the descriptor text file's few hundred bytes. UI shows a
            // missing total rather than concealing an incomplete scan.
            return null;
        }

        /// <summary>
        /// Maps VMware VMX guestOS IDs to friendly labels (covers windows9srv-64 → Windows Server 2016).
        /// </summary>
        internal static string MapGuestOsLabel(string? guestRaw)
        {
            if (string.IsNullOrWhiteSpace(guestRaw)) return "Other";
            var s = guestRaw.Trim();
            var x = s.ToLowerInvariant();
            var vmwareId = Regex.Replace(x, @"[\s_.-]", "");

            // Explicit VMware guestOS mapping (also recognizes identifiers without Guest suffix).
            // These "srvNext" identifiers refer to the *next* Windows Server release.
            if (vmwareId.StartsWith("windows2022srvnext64", StringComparison.Ordinal))
                return "Windows Server 2025";
            if (vmwareId.StartsWith("windows2019srvnext64", StringComparison.Ordinal))
                return "Windows Server 2022";
            if (vmwareId.StartsWith("windows2019srv64", StringComparison.Ordinal))
                return "Windows Server 2019";
            if (vmwareId.StartsWith("windows9server64", StringComparison.Ordinal) ||
                vmwareId.StartsWith("windows9srv64", StringComparison.Ordinal))
                return "Windows Server 2016";

            // ---------- Windows Server ----------
            var isServer = x.Contains("server") || x.Contains("srv");
            if (isServer || x.Contains("windows9server") || x.Contains("windows9srv"))
            {
                if (x.Contains("2025")) return "Windows Server 2025";
                if (x.Contains("2022")) return "Windows Server 2022";
                if (x.Contains("2019")) return "Windows Server 2019";
                if (x.Contains("2016") || x.Contains("windows9server") || x.Contains("windows9srv"))
                    return "Windows Server 2016";
                if (Regex.IsMatch(x, @"2012\s*r2", RegexOptions.IgnoreCase))
                    return "Windows Server 2012 R2";
                if (vmwareId.StartsWith("windows8srv64", StringComparison.Ordinal))
                    return "Windows Server 2012 / 2012 R2";

                if (vmwareId.StartsWith("windows8server64", StringComparison.Ordinal))
                    return "Windows Server 2012 R2";
                if (x.Contains("2008") || x.Contains("longhorn")) return "Windows Server 2008 / 2008 R2";
                if (x.Contains("2003") || x.Contains("winnet")) return "Windows Server 2003";
                return $"Windows Server ({s})";
            }

            // ---------- Windows Desktop ----------
            if (x.Contains("windows11") || x.Contains("win11") || x.Contains("windows11_64")) return "Windows 11";
            if (x.Contains("windows9_64") || x.Contains("windows10") || x.Contains("win10")) return "Windows 10";
            if (x.Contains("win81") || x.Contains("8.1")) return "Windows 8.1";
            if (x.Contains("win8") || x.Contains("windows8")) return "Windows 8";
            if (x.Contains("win7") || x.Contains("windows7")) return "Windows 7";
            if (x.Contains("vista")) return "Windows Vista";
            if (x.Contains("xp")) return "Windows XP";

            // ---------- Linux ----------
            if (x.Contains("ubuntu")) return "Ubuntu";
            if (x.Contains("debian")) return "Debian";
            if (x.Contains("rhel") || x.Contains("redhat") || x.Contains("red hat")) return "Red Hat Enterprise Linux";
            if (x.Contains("centos")) return "CentOS";
            if (x.Contains("rocky")) return "Rocky Linux";
            if (x.Contains("alma")) return "AlmaLinux";
            if (x.Contains("centos")) return "CentOS";
            if (x.Contains("sles") || x.Contains("suse")) return "SUSE Linux Enterprise / openSUSE";
            if (x.Contains("oracle")) return "Oracle Linux";
            if (x.Contains("fedora")) return "Fedora";
            if (x.Contains("arch")) return "Arch Linux";
            if (x.Contains("otherlinux") || x.Contains("linux")) return "Linux";

            // ---------- BSD / Unix ----------
            if (x.Contains("freebsd")) return "FreeBSD";
            if (x.Contains("openbsd")) return "OpenBSD";
            if (x.Contains("netbsd")) return "NetBSD";
            if (x.Contains("solaris")) return "Solaris";

            // ---------- macOS ----------
            if (x.Contains("darwin") || x.Contains("macos")) return "macOS";

            return $"Other ({s})";
        }
    }
}
