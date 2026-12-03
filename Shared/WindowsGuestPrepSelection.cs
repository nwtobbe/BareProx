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

namespace BareProx.GuestPrep.Contracts;

// Shared by the server and Windows helper. Null means the historical bundle;
// an explicit selection is never expanded into that bundle by a worker.
public static class WindowsGuestPrepSelection
{
    public const string Mode = "SelectedWindowsOperations";
    public static IReadOnlyList<string> Operations { get; } = Array.AsReadOnly(new[]
    {
        "InjectVirtioScsi", "OnlineDisks", "InstallGuestAgentAndDrivers",
        "UninstallVmwareTools", "PreserveIpAddresses", "RemoveUnwantedHardware",
        "RemoveVmci", "RemoveVmciAfterFirstBoot", "EnableHa"
    });
    public static IReadOnlyList<string> FirstBoot { get; } = Array.AsReadOnly(new[]
    {
        "OnlineDisks", "PreserveIpAddresses", "RemoveUnwantedHardware", "RemoveVmciAfterFirstBoot", "EnableHa"
    });
    public static string? Error(IReadOnlyList<string> selected, bool validateNewSelection = false,
        bool requireGuestSoftware = true)
    {
        if (selected.Count == 0 || selected.Distinct(StringComparer.Ordinal).Count() != selected.Count ||
            selected.Any(x => !Operations.Contains(x, StringComparer.Ordinal)))
            return "Select recognized Guest Prep operations without duplicates.";
        // InjectVirtioScsi remains a required internal boot-critical stage for
        // existing persisted plan and GuestPrep result compatibility. The UI
        // exposes only the combined mandatory guest-software operation.
        if (!selected.Contains("InjectVirtioScsi", StringComparer.Ordinal))
            return "Automatic Windows migration requires internal VirtIO SCSI preparation.";
        if (requireGuestSoftware &&
            !selected.Contains("InstallGuestAgentAndDrivers", StringComparer.Ordinal))
            return "Automatic Windows migration requires Install QEMU Guest Agent and drivers.";
        if (selected.Any(x => FirstBoot.Contains(x, StringComparer.Ordinal)) &&
            !selected.Contains("InstallGuestAgentAndDrivers", StringComparer.Ordinal))
            return "First-boot actions require Install QEMU Guest Agent and drivers.";
        if (selected.Any(x => x is "RemoveVmci" or "RemoveVmciAfterFirstBoot" or "RemoveUnwantedHardware") &&
            !selected.Contains("UninstallVmwareTools", StringComparer.Ordinal))
            return "VMCI and unwanted hardware cleanup require Uninstall VMware Tools.";
        // The UI now includes pre-shutdown VMCI disable inside Uninstall
        // VMware Tools. New clients must persist the internal RemoveVmci ID
        // whenever that operation is selected. Old frozen plans stay readable.
        if (validateNewSelection && selected.Contains("UninstallVmwareTools", StringComparer.Ordinal) &&
            !selected.Contains("RemoveVmci", StringComparer.Ordinal))
            return "Uninstall VMware Tools includes the required internal Disable VMCI operation.";
        if (validateNewSelection && selected.Contains("RemoveVmciAfterFirstBoot", StringComparer.Ordinal) &&
            !selected.Contains("RemoveVmci", StringComparer.Ordinal))
            return "Removing VMCI on first boot requires disabling VMCI before shutdown.";
        return null;
    }
    public static string Canonical(IReadOnlyList<string> selected)
    {
        var error = Error(selected);
        if (error is not null) throw new ArgumentException(error);
        return string.Join(",", Operations.Where(x => selected.Contains(x, StringComparer.Ordinal)));
    }
    public static string[] Parse(string value)
    {
        var selected = value.Split(',');
        if (Canonical(selected) != value) throw new ArgumentException("Guest Prep selection is not canonical.");
        return selected;
    }
    public static string[] InitialStages(IReadOnlyList<string> selected, bool deferVirtio = false)
    {
        _ = Canonical(selected);
        var stages = deferVirtio
            ? new List<string> { "legacy-guest-software" }
            : new List<string> { "scsi", "verify-scsi" };
        if (!deferVirtio && selected.Contains("InstallGuestAgentAndDrivers", StringComparer.Ordinal))
            stages.Add("guest-software");
        if (selected.Contains("PreserveIpAddresses", StringComparer.Ordinal))
            stages.Add("network-capture");
        if (selected.Contains("OnlineDisks", StringComparer.Ordinal))
            stages.Add("storage-capture");
        // Internal runner verifies the destination and removes the temporary
        // SCSI device. It needs no optional capture unless the matching
        // operation was selected.
        stages.Add("firstboot");
        return stages.ToArray();
    }
    public static string Arguments(IReadOnlyList<string> selected, string staging, bool finalCutover, bool deferVirtio = false)
    {
        if (staging.Contains('"') || staging.Contains('\r') || staging.Contains('\n'))
            throw new ArgumentException("Invalid staging path.");
        string result = "autoprep-selected --selected-operations " + Canonical(selected) +
            " --workdir \"" + staging + "\" --apply --yes";
        if (deferVirtio)
        {
            if (!selected.Contains("InstallGuestAgentAndDrivers", StringComparer.Ordinal))
                throw new ArgumentException("Server 2012 R2 requires guest drivers and QEMU Guest Agent.");
            result += " --defer-virtio";
        }
        if (finalCutover) return result + " --selected-finalize --shutdown";
        if (!deferVirtio)
        {
            result += " --virtio-scsi --inf \"" + staging + @"\vioscsi\vioscsi.inf" + "\"";
            if (selected.Contains("InstallGuestAgentAndDrivers", StringComparer.Ordinal))
                result += " --virtio-drivers --drivers-msi \"" + staging + @"\virtio-win-gt-x64.msi" +
                    "\" --qemu-agent --agent-msi \"" + staging + @"\qemu-ga-x86_64.msi" + "\"";
        }
        if (selected.Contains("PreserveIpAddresses", StringComparer.Ordinal))
            result += " --network --mapping-json \"" + staging + @"\mac-table.json" + "\"";
        result += " --firstboot";
        if (!deferVirtio) result += " --cleanup-workdir \"" + staging + "\"";
        return result;
    }
}
