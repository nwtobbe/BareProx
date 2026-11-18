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
using System.Text.Json;
using BareProx.Models;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Pure, side-effect-free candidate routing policy for the shared exclusive
/// automated-migration dispatcher. It does not reserve or mutate a queue item
/// or start a worker. The caller must hold the shared run lease and atomically
/// reserve a native route before starting guest preparation.
///
/// A second independent migration queue claimant must never be introduced.
/// </summary>
public static class NativeQcow2RouteSelectionPolicy
{
    public enum VerifiedGuestFamily
    {
        Unknown = 0,
        Windows = 1,
        Linux = 2,
        Unsupported = 3
    }

    public enum PlannedRoute
    {
        Blocked = 0,
        ExistingWindowsAutomation = 1,
        NativeWindows = 2,
        NativeLinux = 3
    }

    /// <summary>
    /// Feature remains disabled if no explicit policy is supplied. Native
    /// is opt-in by default and can be selected per VM after the operator
    /// enables the per-cluster feature. A per-VM opt-in never bypasses the
    /// global feature switch or operational source/storage safety checks.
    /// </summary>
    public sealed record GlobalPolicy(
        bool FeatureEnabled = false,
        bool UseNativeByDefault = false);

    /// <summary>
    /// The caller must determine the guest family from an authoritative guest
    /// observation, not a VMX guestOS nickname or an untrusted queue string.
    /// Verification details must be preserved by the eventual queue owner.
    /// PerVmUseNative null = global default; false = opt out; true = opt in.
    /// </summary>
    public sealed record Candidate(
        MigrationQueueItem Queue,
        VerifiedGuestFamily VerifiedFamily,
        bool GuestFamilyIndependentlyVerified,
        bool VmwareIdentityVerified,
        bool SourceHardwareInventoryVerified,
        bool SourceNetworkMappingVerified,
        bool? PerVmUseNative = null);

    public sealed record Decision(
        PlannedRoute Route,
        string Reason,
        bool RequiresExclusiveQueueDispatch,
        bool RequiresWindowsGuestPrep,
        bool RequiresLinuxGuestPreparation)
    {
        public bool MayUseNative =>
            Route is PlannedRoute.NativeWindows or PlannedRoute.NativeLinux;
    }

    /// <summary>
    /// A policy decision is NOT authorization to start migration. The shared
    /// dispatcher must bind the native attempt to its source identity,
    /// preparation evidence, immutable route and attempt ID before cutover.
    /// </summary>
    public static Decision Plan(GlobalPolicy? policy, Candidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(candidate.Queue);
        var queue = candidate.Queue;
        policy ??= new GlobalPolicy();

        static Decision Block(string reason) =>
            new(PlannedRoute.Blocked, reason, true, false, false);

        // Once a worker or preparation service has touched a queue item, it
        // must never be routed again by interpreting its status as pending.
        if (!string.Equals(queue.Status, "AutomationPending", StringComparison.Ordinal))
            return Block("Only an untouched AutomationPending item may be considered for initial dispatch.");

        if (queue.Id <= 0 || queue.VmId is not >= 100 ||
            string.IsNullOrWhiteSpace(queue.Name) ||
            string.IsNullOrWhiteSpace(queue.VmxPath) ||
            queue.VmxPath.Length > 4096)
            return Block("Queue item lacks a stable destination VMID or source VM identity.");

        // No native path silently falls back to legacy Windows automation if
        // native was explicitly requested. Conversely Linux is not sent down
        // a Windows-only GuestPrep path when the native feature is disabled.
        // An absent global configuration MUST preserve the current Windows
        // automation default. An explicit VM-level request cannot override a
        // globally disabled feature.
        if (!policy.FeatureEnabled && candidate.PerVmUseNative == true)
            return Block("Per-VM native opt-in cannot bypass the global feature switch.");
        bool requestedNative = policy.FeatureEnabled &&
            (candidate.PerVmUseNative ?? policy.UseNativeByDefault);
        if (requestedNative)
        {
            // This independent native preflight must not tighten or modify
            // legacy Windows automation's existing admission checks.
            try
            {
                _ = NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid);
                ValidateQueuedDiskAndNetworkInventory(queue.DisksJson, queue.NicsJson);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or
                JsonException or ArgumentException or NotSupportedException)
            {
                return Block("Native source/destination inventory is malformed or ambiguous.");
            }
            if (!candidate.GuestFamilyIndependentlyVerified ||
                !candidate.VmwareIdentityVerified ||
                !candidate.SourceHardwareInventoryVerified ||
                !candidate.SourceNetworkMappingVerified)
                return Block("Native migration needs independently verified guest OS, VMware identity, source hardware and original NIC mapping.");

            return candidate.VerifiedFamily switch
            {
                VerifiedGuestFamily.Windows => new Decision(
                    PlannedRoute.NativeWindows,
                    "Native Windows candidate. Existing Windows GuestPrep must be completed before an exclusively owned powered-off cutover.",
                    true, true, false),
                VerifiedGuestFamily.Linux => new Decision(
                    PlannedRoute.NativeLinux,
                    "Native Linux candidate. Linux source preparation and independent power-off proof are mandatory before clone-only cutover.",
                    true, false, true),
                _ => Block("No native preparation and first-boot proof exists for this guest family.")
            };
        }

        // Explicit opt-out is permitted only for the already supported
        // Windows automation. Unknown or Linux guests are NEVER sent to a
        // legacy Windows GuestPrep executor as an implicit fallback.
        if (candidate.VerifiedFamily != VerifiedGuestFamily.Windows ||
            !candidate.GuestFamilyIndependentlyVerified)
            return Block("Existing automated migration is Windows-only; guest is not independently verified as Windows.");

        return new Decision(PlannedRoute.ExistingWindowsAutomation,
            "Continue with the existing Windows automated staging and migration route.",
            true, true, false);
    }

    private static void ValidateQueuedDiskAndNetworkInventory(
        string? disksJson, string? nicsJson)
    {
        if (string.IsNullOrWhiteSpace(disksJson) ||
            string.IsNullOrWhiteSpace(nicsJson))
            throw new InvalidDataException("Missing queued disk or NIC inventory.");
        using var disks = JsonDocument.Parse(disksJson);
        using var nics = JsonDocument.Parse(nicsJson);
        if (disks.RootElement.ValueKind != JsonValueKind.Array ||
            disks.RootElement.GetArrayLength() is < 1 or > 256 ||
            nics.RootElement.ValueKind != JsonValueKind.Array ||
            nics.RootElement.GetArrayLength() is < 1 or > 32)
            throw new InvalidDataException("Queued disk/NIC inventory exceeds safe limits.");

        var slots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var disk in disks.RootElement.EnumerateArray())
        {
            if (disk.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Malformed queued disk.");
            var source = RequiredString(disk, "Source");
            var storage = RequiredString(disk, "Storage");
            var bus = RequiredString(disk, "Bus").ToLowerInvariant();
            if (source.Length > 4096 || storage.Length > 128 || bus.Length > 20 ||
                !TryGetPropertyIgnoreCase(disk, "Index", out var index) ||
                index.ValueKind != JsonValueKind.Number ||
                !index.TryGetInt32(out var slot))
                throw new InvalidDataException("Invalid target disk mapping.");
            NativeQcow2ProxmoxVmCreator.RequireSupportedDiskSlot(bus, slot);
            if (!slots.Add(bus + slot))
                throw new InvalidDataException("Duplicate queued destination disk slot.");
        }

        var macs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var nic in nics.RootElement.EnumerateArray())
        {
            if (nic.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Malformed queued NIC.");
            var mac = RequiredString(nic, "Mac");
            var hex = mac.Replace(":", "", StringComparison.Ordinal)
                .Replace("-", "", StringComparison.Ordinal);
            if (hex.Length != 12 || !hex.All(Uri.IsHexDigit) || !macs.Add(hex))
                throw new InvalidDataException("Unusable or duplicate queued target MAC identity.");
        }
    }

    private static string RequiredString(JsonElement element, string property)
    {
        if (!TryGetPropertyIgnoreCase(element, property, out var value) ||
            value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidDataException("Missing queued " + property + ".");
        return value.GetString()!;
    }

    private static bool TryGetPropertyIgnoreCase(
        JsonElement element, string name, out JsonElement result)
    {
        result = default;
        bool found = false;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (found)
                throw new InvalidDataException("Duplicate or ambiguous queued field " + name + ".");
            result = property.Value;
            found = true;
        }
        return found;
    }
}
