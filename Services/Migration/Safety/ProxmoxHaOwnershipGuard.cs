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
using System.Globalization;
using System.Text.Json;
using System.Threading;
using Renci.SshNet;

namespace BareProx.Services.Migration;

/// <summary>Read-only exclusion of pre-existing Proxmox HA ownership. A stopped,
/// disabled or stale HA resource still owns its VMID and can intercept qm start.
/// This guard never removes, adopts, changes or starts any HA resource.</summary>
public static class ProxmoxHaOwnershipGuard
{
    private const int MaximumJsonCharacters = 2 * 1024 * 1024;

    // A positively identified occupied ID is different from an unreadable or
    // malformed HA inventory.
    public sealed class ExistingHaResourceException : InvalidOperationException
    {
        public int Vmid { get; }
        internal ExistingHaResourceException(int vmid) : base(
            $"VMID {vmid} remains registered with Proxmox HA (vm:{vmid}), even when stopped or disabled. " +
            "Resolve the existing HA entry before migration. BareProx will not remove, adopt or bypass it; " +
            "HA registration is only performed as the final step of a clean migration.")
        {
            Vmid = vmid;
        }
    }

    public static InvalidOperationException Unavailable(int vmid) => new(
        $"Proxmox HA ownership could not be verified for VMID {vmid}. Migration is blocked. " +
        "Ensure the selected cluster's HA configuration can be read, then review the VMID before migration. " +
        "No HA resource was changed or bypassed.");

    public static void RequireUnmanagedApiResponse(string json, int vmid)
    {
        RequireValidVmid(vmid);
        try
        {
            using var document = Parse(json, vmid);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Unavailable(vmid);
            JsonElement resources = default;
            int dataFields = 0;
            foreach (var property in root.EnumerateObject())
            {
                if (!property.NameEquals("data")) continue;
                dataFields++;
                resources = property.Value;
            }
            if (dataFields != 1) throw Unavailable(vmid);
            if (ReadManagedVmids(resources, vmid).Contains(vmid))
                throw new ExistingHaResourceException(vmid);
        }
        catch (JsonException) { throw Unavailable(vmid); }
    }

    public static void RequireUnmanagedBeforeStart(SshClient connectedSsh,
        int vmid, CancellationToken ct)
    {
        if (ReadManagedVmids(connectedSsh, vmid, ct).Contains(vmid))
            throw new ExistingHaResourceException(vmid);
    }

    internal static HashSet<int> ReadManagedVmids(SshClient connectedSsh, int vmid, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedSsh);
        RequireValidVmid(vmid);
        ct.ThrowIfCancellationRequested();
        string json;
        try
        {
            if (!connectedSsh.IsConnected) throw Unavailable(vmid);
            using var command = connectedSsh.CreateCommand(
                "pvesh get /cluster/ha/resources --output-format json");
            command.CommandTimeout = TimeSpan.FromSeconds(30);
            json = command.Execute();
            ct.ThrowIfCancellationRequested();
            if (command.ExitStatus != 0) throw Unavailable(vmid);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // Remote stderr/body and connection details are not needed for
            // this ownership diagnostic and may contain sensitive material.
            ct.ThrowIfCancellationRequested();
            throw Unavailable(vmid);
        }
        try
        {
            using var document = Parse(json, vmid);
            var managed = ReadManagedVmids(document.RootElement, vmid);
            ct.ThrowIfCancellationRequested();
            return managed;
        }
        catch (JsonException) { throw Unavailable(vmid); }
    }

    public static void RequireDirectStartResponse(string? output, int vmid)
    {
        RequireValidVmid(vmid);
        // Catch ownership acquired between the read-only pre-start check and
        // qm start. A queued HA request is not evidence that Windows booted or
        // crashed. Retain the original attempt; never submit a second start.
        if (output?.Contains("Requesting HA start", StringComparison.OrdinalIgnoreCase) == true)
            throw new InvalidOperationException(
                $"Proxmox delegated the first start of VMID {vmid} to HA after the ownership check. " +
                "The HA request is asynchronous and does not confirm VM startup. " +
                "Inspect the existing HA entry and target before recovery; no automatic retry. " +
                "HA registration must remain the last step of a clean migration.");
    }

    private static JsonDocument Parse(string json, int vmid)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaximumJsonCharacters)
            throw Unavailable(vmid);
        return JsonDocument.Parse(json);
    }

    // API data and pvesh's direct array use exactly the same strict SID parser.
    // Resource state does not release ownership, and quorum is not consulted.
    private static HashSet<int> ReadManagedVmids(JsonElement resources, int vmid)
    {
        if (resources.ValueKind != JsonValueKind.Array || resources.GetArrayLength() > 10000)
            throw Unavailable(vmid);
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var managed = new HashSet<int>();
        foreach (var resource in resources.EnumerateArray())
        {
            if (resource.ValueKind != JsonValueKind.Object) throw Unavailable(vmid);
            string? sid = null;
            int sidFields = 0;
            foreach (var property in resource.EnumerateObject())
            {
                if (!property.NameEquals("sid")) continue;
                sidFields++;
                if (property.Value.ValueKind != JsonValueKind.String) throw Unavailable(vmid);
                sid = property.Value.GetString();
            }
            if (sidFields != 1 || string.IsNullOrEmpty(sid)) throw Unavailable(vmid);
            int separator = sid.IndexOf(':');
            if (separator != 2 || sid[..separator] is not ("vm" or "ct") ||
                !int.TryParse(sid[(separator + 1)..], NumberStyles.None,
                    CultureInfo.InvariantCulture, out int resourceVmid) ||
                resourceVmid is < 100 or > 999999999 ||
                sid[(separator + 1)..] != resourceVmid.ToString(CultureInfo.InvariantCulture) ||
                !identities.Add(sid))
                throw Unavailable(vmid);
            if (sid.StartsWith("vm:", StringComparison.Ordinal))
                managed.Add(resourceVmid);
        }
        return managed;
    }

    private static void RequireValidVmid(int vmid)
    {
        if (vmid is < 100 or > 999999999) throw new ArgumentOutOfRangeException(nameof(vmid));
    }
}
