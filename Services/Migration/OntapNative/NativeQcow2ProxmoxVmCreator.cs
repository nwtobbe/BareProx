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
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using BareProx.Services.Proxmox.Migration;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Proxmox configuration for previously published, independent QCOW2 files.
/// Deliberately separate from the existing VMDK-descriptor importer.
/// The caller owns finished disk creation and data verification first.
/// </summary>
public sealed class NativeQcow2ProxmoxVmCreator
{
    private readonly IProxmoxMigration _pve;
    private readonly NativeQcow2QueueReportService _reports;
    // Use absolute regex anchors: '$' can match BEFORE a trailing newline,
    // allowing a control character into an otherwise valid qm.conf value.
    private static readonly Regex ValidName = new(@"\A[A-Za-z0-9._-]{1,128}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ValidStorage = new(@"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ValidMac = new(
        @"\A(?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ValidBridge = new(
        @"\A[A-Za-z_][A-Za-z0-9_.-]{0,63}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public sealed record ConvertedDisk(
        string Storage, string PublishedFilename, string Bus, int Slot);

    public sealed record Nic(
        string Model, string? Mac, string? Bridge, int? Vlan);

    /// <summary>
    /// Reject invalid Proxmox disk device slots before allocating any QCOW2
    /// file. IDE2 is reserved for the generated CD/DVD definition.
    /// Limits match the Proxmox qm disk keys, not the VMware controller slots.
    /// </summary>
    public static void RequireSupportedDiskSlot(string bus, int slot)
    {
        bool supported = bus switch
        {
            "scsi" => slot is >= 0 and <= 30,
            "virtio" => slot is >= 0 and <= 15,
            "sata" => slot is >= 0 and <= 5,
            "ide" => slot is >= 0 and <= 3 && slot != 2,
            _ => false
        };
        if (!supported)
            throw new NotSupportedException(
                $"Unsupported or reserved Proxmox disk address {bus}{slot}.");
    }

    /// <summary>
    /// Deterministic validation performed before the source recovery
    /// snapshot or first QCOW2 file is created. Target VM name, firmware,
    /// storage/slot identity and every guest NIC setting must already be
    /// representable in a safe Proxmox configuration.
    /// </summary>
    public static void RequireValidConfiguration(
        MigrationQueueItem item,
        IReadOnlyList<ConvertedDisk> disks,
        IReadOnlyList<Nic> nics)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(disks);
        ArgumentNullException.ThrowIfNull(nics);
        if (item.VmId is null or <= 0 || disks.Count is < 1 or > 256 ||
            !ValidName.IsMatch(item.Name ?? ""))
            throw new InvalidDataException(
                "Native migration needs a valid VMID, Proxmox VM name and disk inventory.");

        // Native VM import must never silently adopt Proxmox's defaults
        // (typically one vCPU and a small amount of RAM) merely because the
        // source VM hardware inventory was not captured in the queue.
        // These bounds also reject nonsensical numbers before costly cloning.
        if (item.MemoryMiB is null or < 128 or > 4_194_304 ||
            item.Sockets is null or < 1 or > 256 ||
            item.Cores is null or < 1 or > 256 ||
            (long)item.Sockets.Value * item.Cores.Value > 1024)
            throw new InvalidDataException(
                "Native cutover needs explicit positive source memory, CPU sockets and CPU cores; Proxmox defaults are not safe.");
        if (!string.IsNullOrWhiteSpace(item.ScsiController) &&
            !string.Equals(item.ScsiController, "virtio-scsi-single",
                StringComparison.Ordinal))
            throw new NotSupportedException(
                "The native fast path currently requires the virtio-scsi-single controller matched to GuestPrep boot drivers.");

        var occupied = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < disks.Count; i++)
        {
            var disk = disks[i] ??
                throw new InvalidDataException("Native target disk mapping is missing.");
            RequireSupportedDiskSlot(disk.Bus, disk.Slot);
            if (!ValidStorage.IsMatch(disk.Storage ?? "") ||
                !string.Equals(disk.PublishedFilename,
                    $"vm-{item.VmId.Value}-disk-{i}.qcow2", StringComparison.Ordinal) ||
                !occupied.Add(disk.Bus + disk.Slot.ToString(CultureInfo.InvariantCulture)))
                throw new InvalidDataException(
                    "Native target QCOW2 storage, file identity or controller slot is invalid.");
        }

        if (nics.Count > 32)
            throw new NotSupportedException("Native Proxmox VM has more than 32 network interfaces.");
        if (item.MountVirtioIso)
            _ = RequireSafeIsoVolume(item.VirtioIsoName);

        // A purely in-memory rendition detects unrepresentable names,
        // adapters, bridge identifiers, OS type and CPU/controller strings
        // before ONTAP snapshotting or conversion begins.
        _ = BuildConf(item, disks, nics, "q35");
    }

    public NativeQcow2ProxmoxVmCreator(IProxmoxMigration proxmox, NativeQcow2QueueReportService reports)
    {
        _pve = proxmox ?? throw new ArgumentNullException(nameof(proxmox));
        _reports = reports ?? throw new ArgumentNullException(nameof(reports));
    }

    /// <summary>
    /// Validate the selected cluster's concrete Q35 machine version BEFORE
    /// publishing QCOW2 data, not after gigabytes of ONTAP clone operations.
    /// Read the same persisted cluster capability during final VM creation.
    /// </summary>
    public async Task<string> RequireCommonQ35MachineAsync(
        string verifiedProxmoxNode, CancellationToken ct, int? expectedClusterId = null)
    {
        if (string.IsNullOrWhiteSpace(verifiedProxmoxNode))
            throw new ArgumentException("Verified Proxmox node is required.");
        var machine = await _pve.GetLatestCommonQ35MachineAsync(
            verifiedProxmoxNode, ct, expectedClusterId).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(machine) ||
            machine.Length > 80 ||
            !(machine.Equals("q35", StringComparison.OrdinalIgnoreCase) ||
              machine.StartsWith("pc-q35-", StringComparison.OrdinalIgnoreCase)) ||
            machine.Any(x => !(char.IsAsciiLetterOrDigit(x) ||
                               x is '.' or '-' or '_' or '+')))
            throw new NotSupportedException(
                "The selected Proxmox cluster has no verified safe common Q35 machine type.");
        return machine;
    }

    public async Task AssertVmidAvailableAsync(
        string verifiedProxmoxNode, int vmid, CancellationToken ct)
    {
        if (vmid <= 0 || string.IsNullOrWhiteSpace(verifiedProxmoxNode))
            throw new ArgumentException("A valid Proxmox node and VMID are required.");
        if (!await _pve.IsVmidAvailableAsync(
                verifiedProxmoxNode, vmid, ct).ConfigureAwait(false))
            throw new IOException(
                $"Destination Proxmox VMID {vmid} is already in use. No native conversion may begin.");
    }

    public async Task CreateAsync(string verifiedProxmoxNode, MigrationQueueItem item,
        IReadOnlyList<ConvertedDisk> disks, IReadOnlyList<Nic> nics,
        SftpClient connectedProxmoxSftp, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSftp);
        if (!connectedProxmoxSftp.IsConnected)
            throw new InvalidOperationException("Native Proxmox VM config publishing requires connected SFTP.");
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(disks);
        ArgumentNullException.ThrowIfNull(nics);
        if (item.VmId is null or <= 0 || disks.Count == 0 ||
            string.IsNullOrWhiteSpace(verifiedProxmoxNode) ||
            !ValidName.IsMatch(item.Name ?? ""))
            throw new InvalidOperationException("Valid VMID, VM name, node and converted disks are mandatory.");

        RequireValidConfiguration(item, disks, nics);
        int vmid = item.VmId.Value;
        await AssertVmidAvailableAsync(
            verifiedProxmoxNode, vmid, ct).ConfigureAwait(false);

        var deviceSlots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in disks)
        {
            RequireSupportedDiskSlot(d.Bus, d.Slot);
            if (!ValidStorage.IsMatch(d.Storage) ||
                d.Bus is not ("scsi" or "sata" or "virtio" or "ide") ||
                !ValidName.IsMatch(d.PublishedFilename) ||
                !d.PublishedFilename.EndsWith(".qcow2", StringComparison.OrdinalIgnoreCase) ||
                d.PublishedFilename.Contains(".partial", StringComparison.OrdinalIgnoreCase) ||
                !deviceSlots.Add(d.Bus + d.Slot.ToString(CultureInfo.InvariantCulture)))
                throw new InvalidOperationException("Invalid or duplicate published QCOW2 disk mapping.");
            if (!d.PublishedFilename.StartsWith($"vm-{vmid}-disk-", StringComparison.Ordinal))
                throw new InvalidOperationException("QCOW2 filename does not match destination VMID.");
        }

        var machine = await RequireCommonQ35MachineAsync(
            verifiedProxmoxNode, ct, item.ClusterIdAtQueue).ConfigureAwait(false);

        // Proxmox shows a disk's size only from its size= option. Ask Proxmox
        // for each published volume's virtual size; unknown sizes are omitted.
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var d in disks)
        {
            var size = await _pve.GetVolumeVirtualSizeAsync(verifiedProxmoxNode, d.Storage,
                $"{d.Storage}:{vmid}/{d.PublishedFilename}", ct).ConfigureAwait(false);
            if (size is > 0)
                sizes[d.Bus + d.Slot.ToString(CultureInfo.InvariantCulture)] = size.Value;
        }
        var conf = BuildConf(item, disks, nics, machine, sizes);
        var confPath = $"/etc/pve/qemu-server/{vmid}.conf";
        // Ensure the destination directory exists but never create or import
        // a VMDK descriptor; QCOW2 disk data must already be published.
        foreach (var storage in disks.Select(d => d.Storage).Distinct(StringComparer.Ordinal))
            await _pve.EnsureDirectoryAsync(verifiedProxmoxNode,
                $"/mnt/pve/{storage}/images/{vmid}", ct);
        // Native PVE reservation assigns a fresh UID and records the VMID
        // on 9.3+. Older versions retain exclusive raw config creation.
        item.DestinationRegistrationReceipt = await _pve.PublishMigrationVmConfigAsync(
            verifiedProxmoxNode, item.ClusterIdAtQueue ??
                throw new InvalidOperationException("Native migration requires a pinned cluster."),
            vmid, conf, ct).ConfigureAwait(false);
        var written = await _pve.ReadTextFileAsync(verifiedProxmoxNode, confPath, ct);
        foreach (var disk in disks)
            if (!written.Contains($"{disk.Bus}{disk.Slot}: {disk.Storage}:{vmid}/{disk.PublishedFilename}",
                    StringComparison.Ordinal))
                throw new InvalidOperationException("Proxmox QCOW2 attachment is missing after config write.");

        if (!string.IsNullOrWhiteSpace(item.ProxmoxTagsAtQueue))
        {
            try
            {
                using var tagDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tagDeadline.CancelAfter(TimeSpan.FromSeconds(30));
                await _pve.SetVmTagsAsync(verifiedProxmoxNode, item.ClusterIdAtQueue!.Value, vmid,
                    item.ProxmoxTagsAtQueue, tagDeadline.Token).ConfigureAwait(false);
                await _reports.RecordProgressAsync(item.Id, "Proxmox tags", "Requested tags applied and verified.", ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                var reason = error is InvalidDataException ? error.Message : error.GetType().Name;
                await _reports.RecordProgressAsync(item.Id, "Proxmox tags",
                    "Tag assignment failed or could not be verified: " + reason + ". Migration continues.",
                    CancellationToken.None, warning: true);
            }
        }

        if (item.Uefi)
            await _pve.AddEfiDiskAsync(verifiedProxmoxNode, vmid,
                disks[0].Storage, "qcow2", ct);
        await _pve.RequireMigrationVmIdentityAsync(verifiedProxmoxNode, item.ClusterIdAtQueue!.Value,
            item, ct).ConfigureAwait(false);
        // VirtIO ISO selection is already written atomically into the
        // initial ide2 configuration. A second API-based CD-ROM mutation
        // is not needed and could race the final pre-boot identity guard.
        // PrepareVirtio belongs to the pre-cutover VMware GuestPrep stage.
        // The old helper finds a free *virtio* slot but AddDummyDiskAsync
        // actually writes --scsi{slot}, which could overwrite scsi0 and lose
        // an already cloned guest disk. Native final import must never add
        // an unjournaled scratch disk. A selected SCSI bus is present on first
        // boot when one of the journaled target disks is attached to scsi.
        // The legacy migration executor retains its original behavior.
    }

    private static string BuildConf(MigrationQueueItem vm, IReadOnlyList<ConvertedDisk> disks,
        IReadOnlyList<Nic> nics, string machine, IReadOnlyDictionary<string, long>? sizes = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"name: {vm.Name}");
        sb.AppendLine($"machine: {machine}");
        sb.AppendLine($"bios: {(vm.Uefi ? "ovmf" : "seabios")}");
        // A successfully converted destination must NOT unexpectedly start
        // after host reboot while the VMware recovery snapshot or guest
        // OS readiness still requires manual reconciliation.
        sb.AppendLine("onboot: 0");
        sb.AppendLine("agent: 1,fstrim_cloned_disks=1");
        sb.AppendLine("vga: std");
        sb.AppendLine(vm.MountVirtioIso
            ? "ide2: " + RequireSafeIsoVolume(vm.VirtioIsoName) + ",media=cdrom"
            : "ide2: none,media=cdrom");
        if (!string.IsNullOrWhiteSpace(vm.OsType))
            sb.AppendLine($"ostype: {SingleLine(vm.OsType)}");
        if (!string.IsNullOrWhiteSpace(vm.CpuType))
            sb.AppendLine($"cpu: {SingleLine(vm.CpuType)}");
        if (vm.MemoryMiB is > 0)
            sb.AppendLine($"memory: {vm.MemoryMiB.Value}");
        if (!string.IsNullOrWhiteSpace(vm.Uuid) && Guid.TryParse(vm.Uuid, out var uid))
            sb.AppendLine($"smbios1: uuid={uid:D}");

        var sockets = IntProperty(vm, "Sockets", "CpuSockets");
        var cores = IntProperty(vm, "Cores", "CpuCores");
        if (sockets > 0 && cores > 0)
        {
            sb.AppendLine($"sockets: {sockets}");
            sb.AppendLine($"cores: {cores}");
        }
        else
        {
            var vcpu = IntProperty(vm, "Vcpu", "vCpu", "TotalCpu", "TotalVcpu");
            if (vcpu > 0)
            {
                sb.AppendLine("sockets: 1");
                sb.AppendLine($"cores: {vcpu}");
            }
        }
        var scsi = string.IsNullOrWhiteSpace(vm.ScsiController) ? "virtio-scsi-single" :
            SingleLine(vm.ScsiController);
        sb.AppendLine($"scsihw: {scsi}");

        // A disk with a numerically lower controller slot may have been
        // queued after the primary disk on a different bus. Preserve the
        // explicitly queued disk order, not cross-bus slot-number ordering.
        // An eventual source-boot-order inventory may provide stronger proof.
        var first = disks[0];
        foreach (var disk in disks.OrderBy(d => d.Bus).ThenBy(d => d.Slot))
        {
            var opts = disk.Bus is "virtio" or "scsi"
                ? "iothread=1,discard=on,ssd=1" : "discard=on,ssd=1";
            if (sizes is not null &&
                sizes.TryGetValue(disk.Bus + disk.Slot.ToString(CultureInfo.InvariantCulture), out var bytes))
                opts += ",size=" + FormatSize(bytes);
            sb.AppendLine($"{disk.Bus}{disk.Slot}: {disk.Storage}:{vm.VmId}/{disk.PublishedFilename},{opts}");
        }
        sb.AppendLine($"boot: order={first.Bus}{first.Slot}");

        foreach (var nicLine in BuildNicLines(nics))
            sb.AppendLine(nicLine);
        // qm.conf is a Linux text file even when BareProx runs on Windows.
        return sb.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// Same deterministic NIC renderer used both for initial VM creation
    /// and the final read-only pre-boot configuration reconciliation.
    /// </summary>
    public static IReadOnlyList<string> BuildNicLines(IReadOnlyList<Nic> nics)
    {
        ArgumentNullException.ThrowIfNull(nics);
        if (nics.Count > 32)
            throw new NotSupportedException("Native Proxmox VM has too many network interfaces.");
        var lines = new List<string>(nics.Count);
        var macs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < nics.Count; i++)
        {
            var nic = nics[i] ??
                throw new InvalidDataException("Native VM network adapter mapping is missing.");
            var model = string.IsNullOrWhiteSpace(nic.Model) ? "virtio" : SingleLine(nic.Model).Trim().ToLowerInvariant();
            var mac = NormalizeMac(nic.Mac);
            var bridge = CleanBridge(nic.Bridge);
            if (model is not ("virtio" or "e1000" or "e1000e" or "vmxnet3" or "rtl8139"))
                throw new NotSupportedException("Unsupported target network adapter type.");
            if (!string.IsNullOrWhiteSpace(mac) &&
                (!ValidMac.IsMatch(mac) || !macs.Add(mac)))
                throw new InvalidOperationException(
                    "Invalid or duplicate native VM MAC address.");
            if (nic.Vlan is < 0 or > 4094)
                throw new InvalidOperationException(
                    "Native destination NIC has an invalid VLAN tag.");
            if (!string.IsNullOrWhiteSpace(bridge) &&
                !ValidBridge.IsMatch(bridge))
                throw new InvalidOperationException(
                    "Invalid native Proxmox network bridge identifier.");
            var args = new List<string>
            {
                string.IsNullOrWhiteSpace(mac) ? model : model + "=" + mac
            };
            if (!string.IsNullOrWhiteSpace(bridge))
                args.Add("bridge=" + bridge);
            if (nic.Vlan is > 0 and <= 4094) args.Add("tag=" + nic.Vlan);
            lines.Add($"net{i}: {string.Join(",", args)}");
        }
        return lines;
    }

    /// <summary>
    /// The effective, syntax-validated Proxmox ISO volume ID selected for
    /// this native VM. Null means no installation media was requested.
    /// Used before ONTAP snapshot creation and again before first boot.
    /// </summary>
    public static string? GetRequestedIsoVolid(MigrationQueueItem vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        return vm.MountVirtioIso ? RequireSafeIsoVolume(vm.VirtioIsoName) : null;
    }

    /// <summary>
    /// Proxmox VM CD-ROMs reference an ISO content volume, not a guest
    /// disk image. Reject path traversal, parameter delimiters and arbitrary
    /// Proxmox volid types before writing a configuration line.
    /// </summary>
    private static string RequireSafeIsoVolume(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 500 ||
            candidate.Any(ch => ch is '\\' or '\0' or '\r' or '\n' or ',' or ';' ||
                                char.IsControl(ch)))
            throw new InvalidDataException("VirtIO ISO name is invalid.");
        string volume;
        if (candidate.Contains(':'))
        {
            var pieces = candidate.Split(':');
            if (pieces.Length != 2 ||
                !ValidStorage.IsMatch(pieces[0]) ||
                !pieces[1].StartsWith("iso/", StringComparison.Ordinal))
                throw new InvalidDataException(
                    "VirtIO ISO volid must be storage:iso/<filename>.iso.");
            volume = candidate;
        }
        else
        {
            volume = "local:iso/" + candidate;
        }
        var isoPath = volume[(volume.IndexOf("iso/", StringComparison.Ordinal) + 4)..];
        if (isoPath.Length == 0 ||
            !isoPath.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) ||
            isoPath.Split('/').Any(part => part.Length == 0 ||
                part is "." or ".." ||
                part.Any(ch => !(char.IsAsciiLetterOrDigit(ch) ||
                                  ch is '-' or '_' or '.'))))
            throw new InvalidDataException(
                "VirtIO ISO volume has an unsafe filename or traversal segment.");
        return volume;
    }

    // Match dev_BareProx/master's migration handoff: normalize MAC spelling
    // and remove the UI's trailing bridge description before validating the
    // actual identifier. Never copy display labels into qm.conf.
    private static string NormalizeMac(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        if (value.Any(char.IsControl))
            throw new InvalidOperationException("Invalid native VM MAC address.");
        var hex = Regex.Replace(value, "[^A-Fa-f0-9]", "");
        if (hex.Length != 12)
            throw new InvalidOperationException("Invalid native VM MAC address.");
        return string.Join(":", Enumerable.Range(0, 6)
            .Select(i => hex.Substring(i * 2, 2).ToUpperInvariant()));
    }

    private static string CleanBridge(string? value)
    {
        if (value is null) return "";
        if (value.Any(char.IsControl))
            throw new InvalidOperationException("Invalid native Proxmox network bridge identifier.");
        return Regex.Replace(value.Trim(), @"\s*\(.*?\)\s*$", "").Trim();
    }

    /// <summary>Proxmox size= notation: largest exact T/G/M/K unit, else bytes.</summary>
    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        foreach (var (unit, factor) in new[] { ("T", 1L << 40), ("G", 1L << 30), ("M", 1L << 20), ("K", 1L << 10) })
            if (bytes % factor == 0) return (bytes / factor).ToString(CultureInfo.InvariantCulture) + unit;
        return bytes.ToString(CultureInfo.InvariantCulture);
    }

    private static string SingleLine(string value)
    {
        if (value.Any(ch => ch is '\r' or '\n' or ',' or ':' || char.IsControl(ch)))
            throw new InvalidOperationException("Invalid Proxmox configuration value.");
        return value;
    }
    private static int IntProperty(object value, params string[] names)
    {
        foreach (var name in names)
        {
            var property = value.GetType().GetProperty(name);
            if (property?.GetValue(value) is { } item &&
                int.TryParse(item.ToString(), out var parsed) && parsed > 0)
                return parsed;
        }
        return 0;
    }
}
