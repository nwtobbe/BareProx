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
using System.Text.RegularExpressions;
using BareProx.Models;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Read-only reconciliation of the complete Proxmox disk attachment inventory
/// against a pinned native attempt journal. Expected disks must be attached
/// exactly once at their original bus/slot. Foreign disks or boot addresses
/// force human review; efidisk and a genuine ide2 CD-ROM are allowed.
/// </summary>
public static class NativeQcow2ProxmoxConfigurationReconciler
{
    private static readonly Regex DiskLine = new(
        @"^\s*(?<key>(?:scsi|virtio|sata|ide)[0-9]+)\s*:\s*(?<rest>[^\r\n]*)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase |
        RegexOptions.CultureInvariant);
    private static readonly Regex BootLine = new(
        @"\A[ \t]*boot[ \t]*:[ \t]*order[ \t]*=[ \t]*(?<order>[^\r\n]*)\z",
        RegexOptions.Compiled | RegexOptions.IgnoreCase |
        RegexOptions.CultureInvariant);
    private static readonly Regex Storage = new(
        "^[A-Za-z][A-Za-z0-9_-]{0,63}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HardwareLine = new(
        @"^[ \t]*(?<key>machine|name|scsihw|sockets|cores|memory|cpu|smbios1|bios|agent|efidisk0|ide2)[ \t]*:[ \t]*(?<value>[^\r\n]*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex UnjournaledDevice = new(
        @"^(?:hostpci|usb|unused|virtiofs|tpmstate)[0-9]+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Windows-hosted StringBuilder.AppendLine wrote CRLF in older native
    // configs. Strip only line terminators before matching values; otherwise
    // a correct boot/NIC line ends in a CR excluded by the anchored regex.
    internal static IEnumerable<string> ReadLines(string config) =>
        config.Split('\n').Select(line => line.TrimEnd('\r'));

    // Adapter slots are keyed identities. Tolerate CRLF and configuration-line
    // ordering only; all model/MAC/bridge/VLAN/options values remain exact, and
    // duplicate, missing, extra or malformed adapter keys still fail closed.
    private static readonly Regex NicLine = new(
        @"\A[ \t]*(?<key>net[0-9]+)[ \t]*:[ \t]*(?<value>[^\r\n]*)\z",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NicCandidate = new(
        @"\A[ \t]*net[0-9]+\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static void RequireExpectedNicLines(string configuration,
        IReadOnlyList<string> expectedLines, string failureMessage)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(expectedLines);
        if (configuration.Length is 0 or > 1024 * 1024 || expectedLines.Count > 32)
            throw new InvalidDataException(failureMessage);
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in expectedLines)
        {
            var match = NicLine.Match(line.TrimEnd('\r', '\n'));
            if (!match.Success || !expected.TryAdd(match.Groups["key"].Value,
                    match.Groups["value"].Value.Trim()))
                throw new InvalidDataException(failureMessage);
        }
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in ReadLines(configuration))
        {
            if (!NicCandidate.IsMatch(line)) continue;
            var match = NicLine.Match(line);
            if (!match.Success || !actual.TryAdd(match.Groups["key"].Value,
                    match.Groups["value"].Value.Trim()))
                throw new InvalidDataException(failureMessage);
        }
        if (actual.Count != expected.Count)
            throw new InvalidDataException(failureMessage);
        foreach (var nic in expected)
            if (!actual.TryGetValue(nic.Key, out var value) ||
                !string.Equals(value, nic.Value, StringComparison.Ordinal))
                throw new InvalidDataException(failureMessage);
    }

    /// <summary>
    /// Check the same boot-critical VM firmware, guest-agent and optional
    /// UEFI/virtio ISO devices that were requested by the queued migration.
    /// A separate EFI disk is not a QCOW2 guest disk, but its disappearance
    /// can still make an otherwise healthy UEFI guest unbootable.
    /// </summary>
    public static IReadOnlyList<string> FindBootHardwareProblems(
        string config, MigrationQueueItem vm, string primaryStorage)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(vm);
        if (config.Length is 0 or > 1024 * 1024 || !Storage.IsMatch(primaryStorage))
            throw new InvalidDataException("Invalid native firmware inspection context.");
        var problems = new List<string>();
        // Index all boot-critical values in one pass, preserving every
        // occurrence. Repeated keys must still fail each exact-count check;
        // a last-value-wins dictionary would conceal unsafe duplicates.
        var values = ReadLines(config)
            .Select(line => HardwareLine.Match(line))
            .Where(match => match.Success)
            .ToLookup(match => match.Groups["key"].Value,
                match => match.Groups["value"].Value.Trim(), StringComparer.OrdinalIgnoreCase);
        string[] FindValues(string key) => values[key].ToArray();

        // The original native configuration is pinned to a selected Q35
        // chipset, SCSI controller, CPU/memory envelope and VM identity.
        // Reject edits to these boot-critical properties before first power
        // on; they can alter disk-driver detection even when the QCOW2
        // attachment filenames themselves still match the journal.
        var machine = FindValues("machine");
        if (machine.Length != 1 ||
            !(machine[0].Equals("q35", StringComparison.OrdinalIgnoreCase) ||
              machine[0].StartsWith("pc-q35-", StringComparison.OrdinalIgnoreCase)) ||
            machine[0].Any(ch => !(char.IsAsciiLetterOrDigit(ch) ||
                                   ch is '-' or '.' or '_' or '+')))
            problems.Add("Proxmox machine type is missing or no longer a supported Q35 chipset.");

        var name = FindValues("name");
        if (name.Length != 1 ||
            !string.Equals(name[0], vm.Name, StringComparison.Ordinal))
            problems.Add("Proxmox machine name differs from the queued VM identity.");

        var scsiController = FindValues("scsihw");
        var expectedScsi = string.IsNullOrWhiteSpace(vm.ScsiController)
            ? "virtio-scsi-single" : vm.ScsiController;
        if (scsiController.Length != 1 ||
            !string.Equals(scsiController[0], expectedScsi, StringComparison.Ordinal))
            problems.Add("Proxmox SCSI controller was changed after native cutover.");

        if (vm.Sockets is > 0 && vm.Cores is > 0)
        {
            var sockets = FindValues("sockets");
            var cores = FindValues("cores");
            if (sockets.Length != 1 || cores.Length != 1 ||
                sockets[0] != vm.Sockets.Value.ToString(
                    System.Globalization.CultureInfo.InvariantCulture) ||
                cores[0] != vm.Cores.Value.ToString(
                    System.Globalization.CultureInfo.InvariantCulture))
                problems.Add("Proxmox CPU topology differs from the source VM sockets and cores.");
        }
        if (vm.MemoryMiB is > 0)
        {
            var memory = FindValues("memory");
            if (memory.Length != 1 ||
                !string.Equals(memory[0], vm.MemoryMiB.Value.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                    StringComparison.Ordinal))
                problems.Add("Proxmox guest memory differs from queued VM configuration.");
        }
        if (!string.IsNullOrWhiteSpace(vm.CpuType))
        {
            var cpu = FindValues("cpu");
            if (cpu.Length != 1 ||
                !string.Equals(cpu[0], vm.CpuType, StringComparison.Ordinal))
                problems.Add("Proxmox CPU type differs from queued guest configuration.");
        }
        if (!string.IsNullOrWhiteSpace(vm.Uuid) &&
            Guid.TryParse(vm.Uuid, out var expectedUuid))
        {
            var smbios = FindValues("smbios1");
            if (smbios.Length != 1 ||
                !string.Equals(smbios[0], "uuid=" +
                    expectedUuid.ToString("D"), StringComparison.OrdinalIgnoreCase))
                problems.Add("Proxmox SMBIOS guest UUID differs from the queued VMware identity.");
        }

        var bios = FindValues("bios");
        var expectedBios = vm.Uefi ? "ovmf" : "seabios";
        if (bios.Length != 1 ||
            !string.Equals(bios[0], expectedBios, StringComparison.OrdinalIgnoreCase))
            problems.Add("Proxmox firmware no longer matches the queued VMware BIOS/UEFI mode.");

        var agents = FindValues("agent");
        if (agents.Length != 1 ||
            !(agents[0].Equals("1", StringComparison.Ordinal) ||
              agents[0].StartsWith("1,", StringComparison.Ordinal) ||
              agents[0].Equals("enabled=1", StringComparison.OrdinalIgnoreCase) ||
              agents[0].StartsWith("enabled=1,", StringComparison.OrdinalIgnoreCase)))
            problems.Add("Proxmox QEMU guest agent is absent or disabled.");

        var efi = FindValues("efidisk0");
        if (vm.Uefi)
        {
            if (efi.Length != 1 ||
                !efi[0].StartsWith(primaryStorage + ":", StringComparison.Ordinal) ||
                efi[0].StartsWith(primaryStorage + ":none", StringComparison.OrdinalIgnoreCase))
                problems.Add("UEFI VM has no verified EFI variable disk on the selected target storage.");
        }
        else if (efi.Length != 0)
        {
            problems.Add("Legacy BIOS VM unexpectedly contains an EFI variable disk.");
        }

        var optical = FindValues("ide2");
        if (optical.Length != 1 ||
            !optical[0].Split(',').Any(x =>
                x.Trim().Equals("media=cdrom", StringComparison.OrdinalIgnoreCase)))
        {
            problems.Add("Native VM is missing its reserved IDE2 optical device.");
        }
        else if (vm.MountVirtioIso)
        {
            var iso = vm.VirtioIsoName ?? "";
            var expectedVolume = iso.Contains(':')
                ? iso : "local:iso/" + iso;
            if (string.IsNullOrWhiteSpace(iso) ||
                !string.Equals(optical[0].Split(',')[0].Trim(),
                    expectedVolume, StringComparison.Ordinal))
                problems.Add("Proxmox virtio ISO differs from the requested installation media.");
        }
        else if (!optical[0].StartsWith("none,", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("Unexpected ISO or optical volume was added before first boot.");
        }
        return problems;
    }

    public static IReadOnlyList<string> FindProblems(
        string config, int vmid,
        IReadOnlyList<NativeQcow2AttemptJournalInspector.DiskInspection> journaled,
        NativeLegacyWindowsBootSwitch? legacyWindowsBoot = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(journaled);
        if (vmid <= 0 || config.Length is 0 or > 1024 * 1024)
            throw new InvalidDataException("Invalid Proxmox config reconciliation context.");

        var lines = ReadLines(config).ToArray();
        var problems = new List<string>();
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var disk in journaled)
        {
            if (disk.TargetBus is null || disk.TargetSlot is null ||
                disk.PublishedSftpPath is null)
                continue; // The journal inspector already reports missing evidence.
            string suffix = "/images/" + vmid + "/" + disk.Filename;
            if (!disk.PublishedSftpPath.StartsWith("/mnt/pve/", StringComparison.Ordinal) ||
                !disk.PublishedSftpPath.EndsWith(suffix, StringComparison.Ordinal))
            {
                problems.Add($"Disk {disk.Index} has an invalid published path.");
                continue;
            }
            string storage = disk.PublishedSftpPath[
                "/mnt/pve/".Length..^suffix.Length];
            if (!Storage.IsMatch(storage))
            {
                problems.Add($"Disk {disk.Index} has an invalid destination storage.");
                continue;
            }
            string key = disk.TargetBus + disk.TargetSlot.Value;
            if (!expected.TryAdd(key, storage + ":" + vmid + "/" + disk.Filename))
                problems.Add($"Multiple journaled disks claim {key}.");
        }

        var primary = journaled.FirstOrDefault(x => x.Index == 0);
        var primaryKey = primary?.TargetBus is { Length: > 0 } && primary.TargetSlot is not null
            ? primary.TargetBus + primary.TargetSlot.Value : null;

        // A verified Server 2012 R2 handoff moved the exact journaled sata0
        // volume to scsi0 after the first boot. Accept only that move, and for
        // a single-disk VM only the one attempt-owned dummy volume kept unused.
        string? allowedUnusedVolume = null;
        if (legacyWindowsBoot is not null)
        {
            if (!string.Equals(primaryKey, "sata0", StringComparison.OrdinalIgnoreCase) ||
                !expected.TryGetValue("sata0", out var sataVolume) ||
                !string.Equals(sataVolume, legacyWindowsBoot.BootVolume, StringComparison.Ordinal) ||
                expected.ContainsKey("scsi0") ||
                (legacyWindowsBoot.DummyVolume is { } dummy &&
                    (expected.Count != 1 || expected.ContainsValue(dummy) ||
                     !dummy.Contains(":" + vmid + "/", StringComparison.Ordinal))))
            {
                problems.Add("The Server 2012 R2 boot-volume switch does not match the journaled SATA boot disk.");
            }
            else
            {
                expected.Remove("sata0");
                expected.Add("scsi0", sataVolume);
                primaryKey = "scsi0";
                allowedUnusedVolume = legacyWindowsBoot.DummyVolume;
            }
        }
        if (primaryKey is null || !expected.ContainsKey(primaryKey))
            problems.Add("Native journal does not prove the selected primary boot disk.");

        // The native builder never requests uncontrolled hardware,
        // automatic boot after a node reboot, or executable QEMU/hook
        // overrides. These must not appear after conversion but before
        // source-recovery protection and guest verification are complete.
        int onbootLines = 0;
        int allowedUnusedLines = 0;
        foreach (string line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;
            int colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            var key = trimmed[..colon].Trim();
            var value = trimmed[(colon + 1)..].Trim();
            if (key.Equals("onboot", StringComparison.OrdinalIgnoreCase))
            {
                onbootLines++;
                if (onbootLines != 1 ||
                    !string.Equals(value, "0", StringComparison.Ordinal))
                    problems.Add(
                        "Native destination must not be configured for automatic host-reboot startup.");
                continue;
            }
            if (allowedUnusedVolume is not null &&
                key.StartsWith("unused", StringComparison.OrdinalIgnoreCase) &&
                UnjournaledDevice.IsMatch(key) &&
                string.Equals(value, allowedUnusedVolume, StringComparison.Ordinal))
            {
                allowedUnusedLines++;
                continue;
            }
            if (key.Equals("args", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("hookscript", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("startup", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("template", StringComparison.OrdinalIgnoreCase) ||
                UnjournaledDevice.IsMatch(key))
                problems.Add(
                    "Unexpected Proxmox startup override or unjournaled device: " + key);
        }

        if (onbootLines != 1)
            problems.Add(
                "Native destination must retain exactly one explicit onboot: 0 setting.");
        if (allowedUnusedVolume is not null && allowedUnusedLines != 1)
            problems.Add("The Server 2012 R2 dummy disk is not kept exactly once as an unused volume.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int bootLines = 0;
        bool startsWithPublishedDisk = false;
        foreach (string line in lines)
        {
            var match = DiskLine.Match(line);
            if (match.Success)
            {
                string key = match.Groups["key"].Value;
                string rest = match.Groups["rest"].Value.Trim();
                if (!seen.Add(key))
                {
                    problems.Add($"Proxmox config contains repeated disk controller {key}.");
                    continue;
                }

                var comma = rest.IndexOf(',');
                string volume = (comma >= 0 ? rest[..comma] : rest).Trim();
                string options = comma >= 0 ? rest[(comma + 1)..] : "";
                // The creator always reserves IDE2 for an optical device.
                // Reject an IDE2 guest data disk even if it has a valid volume.
                if (key.Equals("ide2", StringComparison.OrdinalIgnoreCase) &&
                    options.Split(',').Any(x =>
                        x.Trim().Equals("media=cdrom", StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (!expected.TryGetValue(key, out var wanted) ||
                    !string.Equals(volume, wanted, StringComparison.Ordinal))
                    problems.Add($"Unexpected or changed Proxmox disk attachment {key}.");
                continue;
            }
            var boot = BootLine.Match(line);
            if (!boot.Success) continue;
            bootLines++;
            var entries = boot.Groups["order"].Value.Split(';')
                .Select(x => x.Trim()).Where(x => x.Length != 0).ToArray();
            // The VM creator, like the existing manual importer, explicitly
            // writes the boot order when it creates the destination VM.
            // At this final read-only gate verify that Proxmox still starts
            // from a published migrated disk, without treating journal index 0
            // as a second authority for firmware boot priority.
            if (entries.Length > 0 && expected.ContainsKey(entries[0]))
                startsWithPublishedDisk = true;
        }
        foreach (var disk in expected.Keys)
            if (!seen.Contains(disk))
                problems.Add($"Journaled Proxmox disk {disk} is missing from the VM configuration.");

        if (bootLines != 1 || !startsWithPublishedDisk)
            problems.Add("Proxmox boot order is missing or does not start with a published migrated disk.");
        return problems;
    }
}
