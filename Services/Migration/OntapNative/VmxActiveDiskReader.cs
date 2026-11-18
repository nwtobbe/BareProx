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

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Extracts the currently attached active VMDK descriptor for each VMware VMX
/// virtual disk. Read the VMX again AFTER source power-off; do not use stale
/// pre-staging descriptors or assume the base disk is the active layer.
/// </summary>
public static class VmxActiveDiskReader
{
    private static readonly Regex Pair = new(
        "^\\s*(?<key>[A-Za-z0-9_.:-]+)\\s*=\\s*\"(?<value>[^\"\\r\\n]*)\"\\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Device = new(
        "^(?<bus>scsi|sata|ide|nvme)(?<controller>[0-9]+):(?<slot>[0-9]+)\\.fileName$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public sealed record ActiveDisk(string Bus, int Controller, int Slot,
        string ActiveDescriptorPath, string VmxProperty);

    public static IReadOnlyList<ActiveDisk> Read(string vmxText, string verifiedVmxAbsolutePath)
    {
        ArgumentNullException.ThrowIfNull(vmxText);
        if (string.IsNullOrWhiteSpace(verifiedVmxAbsolutePath) ||
            !verifiedVmxAbsolutePath.StartsWith('/'))
            throw new ArgumentException("Absolute VMware VMX path required.");
        var vmxDirectory = verifiedVmxAbsolutePath[..verifiedVmxAbsolutePath.LastIndexOf('/')];
        var devices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in vmxText.Split('\n'))
        {
            var match = Pair.Match(line);
            if (!match.Success) continue;
            var key = match.Groups["key"].Value;
            var value = match.Groups["value"].Value;
            if (!devices.TryAdd(key, value))
                throw new InvalidDataException($"Repeated VMware VMX property {key}.");
        }
        var result = new List<ActiveDisk>();
        var attached = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in devices)
        {
            var device = Device.Match(item.Key);
            if (!device.Success) continue;
            var filename = item.Value;
            // The VMX may contain CD/DVD devices, RDM mappings, or disk-like
            // devices without a normal VMDK descriptor. Never silently skip
            // an ATTACHED hard disk because its filename extension is odd.
            string prefix = item.Key[..^".fileName".Length];
            if (!devices.TryGetValue(prefix + ".present", out var present) ||
                !(present.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ||
                  present.Equals("FALSE", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(
                    "VMX attachment has no explicit valid present property.");
            if (present.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
                continue;
            devices.TryGetValue(prefix + ".deviceType", out var deviceType);
            bool optical = deviceType is not null &&
                (deviceType.Contains("cdrom", StringComparison.OrdinalIgnoreCase) ||
                 deviceType.Contains("atapi", StringComparison.OrdinalIgnoreCase));
            if (optical)
            {
                if (filename.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException(
                        "An optical device references a VMDK and cannot be migrated as a guest disk.");
                continue;
            }
            if (!filename.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException(
                    "Attached VMware disk-like device is not a regular VMDK. Raw/RDM/pass-through media require explicit migration support.");

            // Independent disks bypass normal VMware snapshot semantics;
            // never silently incorporate them into the protected chain.
            if (devices.TryGetValue(prefix + ".mode", out var mode) &&
                !mode.Equals("persistent", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException(
                    "Nonpersistent, undoable or independent VMware VMDK mode is not eligible for safe powered-off snapshot-chain cloning.");

            if (devices.TryGetValue(prefix + ".deviceType", out var type) &&
                !type.Equals("disk", StringComparison.OrdinalIgnoreCase) &&
                !type.Equals("hardDisk", StringComparison.OrdinalIgnoreCase) &&
                !type.EndsWith("-hardDisk", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("VMX VMDK device type is not a recognized hard disk.");

            if (string.IsNullOrWhiteSpace(filename) || filename.StartsWith('/') ||
                filename.Contains('\\') || filename.Contains('\0') ||
                filename.Split('/').Any(segment => segment is "." or ".." or "") ||
                !attached.Add(vmxDirectory + "/" + filename))
                throw new InvalidDataException("VMX active VMDK is unsafe or attached more than once.");
            result.Add(new ActiveDisk(
                device.Groups["bus"].Value.ToLowerInvariant(),
                int.Parse(device.Groups["controller"].Value),
                int.Parse(device.Groups["slot"].Value),
                vmxDirectory + "/" + filename,
                item.Key));
        }
        // Reject an attached hard disk that has no .fileName property at
        // all. The first enumeration above only sees device filename keys;
        // this second bounded VMX-property scan closes that inventory hole.
        var presentKey = new Regex(
            @"^(?:scsi|sata|ide|nvme)[0-9]+:[0-9]+\.present$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (var property in devices)
        {
            if (!presentKey.IsMatch(property.Key) ||
                !property.Value.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
                continue;
            var prefix = property.Key[..^".present".Length];
            if (devices.ContainsKey(prefix + ".fileName"))
                continue;
            if (devices.TryGetValue(prefix + ".deviceType", out var type) &&
                (type.Contains("cdrom", StringComparison.OrdinalIgnoreCase) ||
                 type.Contains("atapi", StringComparison.OrdinalIgnoreCase)))
                continue;
            throw new NotSupportedException(
                "Attached VMware disk-like device has no file-backed VMDK descriptor and cannot be safely omitted.");
        }
        if (result.Count == 0)
            throw new InvalidDataException("No active VMDK attachments found in powered-off VMware VMX.");
        return result.OrderBy(d => d.Bus).ThenBy(d => d.Controller).ThenBy(d => d.Slot).ToArray();
    }
}
