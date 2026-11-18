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

// BareProx — consolidated migration configuration and recovery evidence.
// Original declarations and per-file namespaces remain independently scoped.


// ===== MigrationTemplatePlan.cs (original declarations) =====
namespace BareProx.Services.Migration.Planning.Templates
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BareProx.Models;


/// <summary>
/// A reusable, source-agnostic migration preference. Never persist VMware
/// identity, verification tokens or an ONTAP snapshot here. Selective template
/// credentials are encrypted only through the private storage codec.
/// Template application must still run fresh per-VM preflight and queue
/// admission, and must freeze a separate immutable attempt plan.
/// </summary>
public sealed record MigrationTemplateNetworkRule(
    string SourceNetwork, string TargetBridge, int? TargetVlan);

public sealed partial record MigrationTemplatePlan
{
    private static readonly Regex StorageName = new(
        @"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BridgeName = new(
        @"\A[A-Za-z_][A-Za-z0-9_.-]{0,63}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex MacAddress = new(
        @"\A(?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public required string Name { get; init; }
    public int Version { get; init; } = 1;
    public int ClusterId { get; init; }
    public int ProxmoxHostId { get; init; }
    public required string StorageIdentifier { get; init; }
    public int? SelectedNetappVolumeId { get; init; }
    public MigrationDiskMode DiskMode { get; init; } = MigrationDiskMode.Qcow2;
    public string TargetNicModel { get; init; } = "virtio";
    public IReadOnlyList<MigrationTemplateNetworkRule> NetworkRules { get; init; } =
        Array.Empty<MigrationTemplateNetworkRule>();
    public bool PrepareVirtio { get; init; }
    public bool MountVirtioIso { get; init; }
    public string? VirtioIsoName { get; init; }
    public int GuestPrepTimeoutMinutes { get; init; } = 35;
    public int ShutdownTimeoutMinutes { get; init; } = 15;

    /// <summary>Validate only shape and bounds, not external cluster state.</summary>
    public void Validate(bool requireCurrentGuestSoftware = true)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 200 ||
            Name != Name.Trim() || Name.Any(char.IsControl))
            throw new InvalidDataException("Migration template name is invalid.");
        if (IsSelective) { ValidateSelective(requireCurrentGuestSoftware); return; }
        if (Version < 1 || ClusterId <= 0 || ProxmoxHostId <= 0 ||
            SelectedNetappVolumeId is <= 0 ||
            !StorageName.IsMatch(StorageIdentifier ?? ""))
            throw new InvalidDataException("Migration template destination is incomplete or invalid.");
        if (!Enum.IsDefined(DiskMode))
            throw new InvalidDataException("Migration template disk format is unknown.");
        if (GuestPrepTimeoutMinutes is < 5 or > 120 ||
            ShutdownTimeoutMinutes is < 1 or > 120)
            throw new InvalidDataException("Migration template timeouts are out of range.");
        if (TargetNicModel is not ("virtio" or "e1000" or "e1000e" or "vmxnet3" or "rtl8139"))
            throw new InvalidDataException("Migration template target NIC model is unsupported.");
        if (NetworkRules is null || NetworkRules.Count > 32)
            throw new InvalidDataException("Migration template network rules are missing or excessive.");

        var sourceNetworks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in NetworkRules)
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.SourceNetwork) ||
                rule.SourceNetwork.Length > 256 || rule.SourceNetwork.Any(char.IsControl) ||
                !sourceNetworks.Add(rule.SourceNetwork) ||
                !BridgeName.IsMatch(rule.TargetBridge ?? "") ||
                rule.TargetVlan is < 1 or > 4094)
                throw new InvalidDataException(
                    "Migration template contains an invalid or duplicate VMware network mapping.");
        }
        // ISO and its Proxmox storage identity require fresh target-side
        // verification before queue admission. Do not treat a saved template
        // as authority for any external media or NFS path.
        if (MountVirtioIso && string.IsNullOrWhiteSpace(VirtioIsoName))
            throw new InvalidDataException("Requested VirtIO ISO is not configured.");
        if (VirtioIsoName is { Length: > 500 } ||
            (VirtioIsoName?.Any(char.IsControl) ?? false))
            throw new InvalidDataException("Migration template ISO reference is invalid.");
    }

    /// <summary>
    /// The verified guest family and current per-cluster feature gate decide
    /// whether a template's selected output format is executable.
    /// </summary>
    public MigrationBackend RequireAvailableBackend(
        bool nativeEnabledForCluster, bool isWindowsGuest)
    {
        Validate();
        if (IsSelective) throw new InvalidOperationException("Apply selective settings to a VM review before resolving its backend.");
        return MigrationBackendSelection.Resolve(
            DiskMode, nativeEnabledForCluster, isWindowsGuest);
    }

    /// <summary>
    /// Deterministic mapping of independently scanned VMware NICs. No
    /// guessed bridge, network-name case folding, or credential propagation.
    /// Unmapped NICs fail before any queue write or source shutdown.
    /// </summary>
    public IReadOnlyList<NicDto> MapVerifiedSourceNetworks(
        IReadOnlyList<VmxNicDto> sourceNics)
    {
        Validate();
        if (IsSelective) throw new InvalidOperationException("Selective templates preserve each VM's network mapping.");
        ArgumentNullException.ThrowIfNull(sourceNics);
        if (sourceNics.Count > 32)
            throw new InvalidDataException("VMware NIC count exceeds migration limits.");
        var byNetwork = NetworkRules.ToDictionary(
            x => x.SourceNetwork, StringComparer.Ordinal);
        var result = new List<NicDto>(sourceNics.Count);
        var sourceMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var nic in sourceNics)
        {
            if (nic is null || string.IsNullOrWhiteSpace(nic.SourceNetwork) ||
                !byNetwork.TryGetValue(nic.SourceNetwork, out var rule))
                throw new InvalidDataException(
                    "VMware source NIC has no exact template network mapping.");
            if (!string.IsNullOrWhiteSpace(nic.Mac) &&
                (!MacAddress.IsMatch(nic.Mac) || !sourceMacs.Add(nic.Mac)))
                throw new InvalidDataException(
                    "VMware source NIC has an invalid or duplicate MAC address.");
            result.Add(new NicDto
            {
                Model = TargetNicModel,
                Mac = nic.Mac,
                Bridge = rule.TargetBridge,
                Vlan = rule.TargetVlan
            });
        }
        return result;
    }
}
}

// ===== MigrationTemplateOptions.cs (original declarations) =====
namespace BareProx.Services.Migration.Planning.Templates
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System.Text.Json.Serialization;
using BareProx.GuestPrep.Contracts;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;


/// <summary>Null means leave the current VM value unchanged; false is an explicit setting.</summary>
public sealed record MigrationTemplateOptions
{
    public string? CpuType { get; init; }
    // Retained for reading earlier revisions; current presets never apply it.
    public string? OsType { get; init; }
    public int? MemoryMiB { get; init; }
    public int? Sockets { get; init; }
    public int? Cores { get; init; }
    public string? ScsiController { get; init; }
    public bool? PrepareVirtio { get; init; }
    public bool? MountVirtioIso { get; init; }
    public string? VirtioIsoName { get; init; }
    public MigrationDiskMode? DiskMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UnmapSourceVmdks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProxmoxTags { get; init; }
    public string? DiskBus { get; init; }
    public string? TargetNicModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultNicMacMode { get; init; }
    public IReadOnlyList<string>? GuestPrepOperations { get; init; }
}

public sealed partial record MigrationTemplatePlan
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GuestFamily { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MigrationMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MigrationTemplateOptions? Options { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseSavedCredentials { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GuestUsername { get; init; }
    // Storage codec handles ciphertext separately; never serialize it to a view,
    // application response or frozen queue preference document.
    [JsonIgnore]
    public string? EncryptedGuestPassword { get; init; }
    [JsonIgnore]
    public bool IsSelective => Options is not null;

    [JsonIgnore]
    public MigrationTemplateOptions? ApplicableOptions => Options is null ? null : Options with
    {
        OsType = null,
        ScsiController = MigrationMode == "Automatic" ? null : Options.ScsiController,
        DiskBus = MigrationMode == "Automatic" ? null : Options.DiskBus,
        TargetNicModel = MigrationMode == "Automatic" ? null : Options.TargetNicModel,
        PrepareVirtio = MigrationMode == "Automatic" ? null : Options.PrepareVirtio,
        MountVirtioIso = MigrationMode == "Automatic" ? null : Options.MountVirtioIso,
        VirtioIsoName = MigrationMode == "Automatic" ? null : Options.VirtioIsoName
    };

    private void ValidateSelective(bool requireCurrentGuestSoftware)
    {
        if (Version < 1 || GuestFamily is not ("Linux" or "Windows") ||
            MigrationMode is not ("Manual" or "Automatic"))
            throw new InvalidDataException("Choose Linux or Windows and Manual or Automatic.");
        var o = Options!;
        _ = BareProx.Services.Proxmox.Migration.ProxmoxVmTags.Normalize(o.ProxmoxTags);
        if (o.CpuType is not null && !System.Text.RegularExpressions.Regex.IsMatch(
                o.CpuType, @"\A[A-Za-z0-9][A-Za-z0-9_.+-]{0,99}\z") ||
            o.MemoryMiB is < 4 || o.Sockets is < 1 || o.Cores is < 1)
            throw new InvalidDataException("Selected CPU or memory values are invalid.");
        if (o.OsType is not null && (!CapabilityCatalog.DefaultOs.Any(x => x.Value == o.OsType) ||
            (GuestFamily == "Linux" ? o.OsType is not ("l24" or "l26") :
                !o.OsType.StartsWith("win", StringComparison.Ordinal) &&
                !o.OsType.StartsWith("w2k", StringComparison.Ordinal) &&
                o.OsType is not ("wxp" or "wvista"))))
            throw new InvalidDataException("The selected OS type does not match the template's guest family.");
        if (o.ScsiController is not null && !CapabilityCatalog.DefaultScsi.Any(x => x.Value == o.ScsiController) ||
            o.TargetNicModel is not null && !CapabilityCatalog.DefaultNics.Any(x => x.Value == o.TargetNicModel) ||
            o.DiskBus is not null && o.DiskBus is not ("scsi" or "sata" or "virtio" or "ide") ||
            o.DiskMode is not null && !Enum.IsDefined(o.DiskMode.Value))
            throw new InvalidDataException("A selected storage or network option is unsupported.");
        if (o.DefaultNicMacMode is not (null or "Keep" or "Auto"))
            throw new InvalidDataException("Choose Keep old or Auto for the NIC MAC default.");
        if (o.UnmapSourceVmdks.HasValue && o.DiskMode is not (null or MigrationDiskMode.UseVmdks))
            throw new InvalidDataException("Disabling VMware VMDKs applies only to Use existing VMDKs.");
        if (o.VirtioIsoName is { Length: > 500 } || (o.VirtioIsoName?.Any(char.IsControl) ?? false) ||
            o.MountVirtioIso == true && o.VirtioIsoName == "")
            throw new InvalidDataException("The selected VirtIO ISO reference is invalid.");
        if (o.PrepareVirtio == true &&
            (o.ScsiController is not null and not "virtio-scsi-single" ||
             o.DiskBus is not null and not "sata" ||
             o.TargetNicModel is not null and not "virtio"))
            throw new InvalidDataException("Prepare for VirtIO requires VirtIO SCSI single, SATA disks and VirtIO NICs.");
        if (MigrationMode == "Automatic")
        {
            // Existing automatic workers require this hardware. Never save a
            // preference that would be silently overridden by those workers.
            if (o.ScsiController is not null and not "virtio-scsi-single" ||
                o.DiskBus is not null and not "scsi" ||
                o.TargetNicModel is not null and not "virtio" ||
                o.PrepareVirtio == true || o.MountVirtioIso == true || o.VirtioIsoName is not null)
                throw new InvalidDataException("Automatic migration requires VirtIO SCSI single, SCSI disks and VirtIO NICs; manual preparation and ISO mounting belong to Manual templates.");
            if (o.OsType is not null && (GuestFamily == "Linux" ? o.OsType != "l26" : o.OsType is not ("win10" or "win11")))
                throw new InvalidDataException("Automatic templates require a supported Linux or Windows Server 2016–2025 OS type.");
            if (o.GuestPrepOperations is null)
                throw new InvalidDataException("Choose the automatic Guest Prep operations.");
            var error = GuestFamily == "Linux"
                ? GuestPrepBundledSelection.Matches(o.GuestPrepOperations, true) ? null :
                    "Linux automatic templates require the supported Linux preparation bundle."
                : WindowsGuestPrepSelection.Error(o.GuestPrepOperations,
                    validateNewSelection: requireCurrentGuestSoftware,
                    requireGuestSoftware: requireCurrentGuestSoftware);
            if (error is not null) throw new InvalidDataException(error);
        }
        else if (UseSavedCredentials || GuestUsername is not null || o.GuestPrepOperations is not null)
            throw new InvalidDataException("Credentials and Guest Prep operations belong to Automatic templates.");
        if (UseSavedCredentials && (string.IsNullOrWhiteSpace(GuestUsername) ||
            GuestUsername.Length > 512 || GuestUsername != GuestUsername.Trim() || GuestUsername.Any(char.IsControl) ||
            GuestFamily == "Linux" && !NativeLinuxGuestSudoPolicy.IsValidUsername(GuestUsername)))
            throw new InvalidDataException(GuestFamily == "Linux"
                ? "Enter a valid Linux account name (root or a sudo-capable account)."
                : @"Enter a valid Windows account name (local user, DOMAIN\user or user@domain).");
        if (!UseSavedCredentials && GuestUsername is not null)
            throw new InvalidDataException("Select saved credentials before supplying a username.");
    }
}
}

// ===== MigrationTemplateJson.cs (original declarations) =====
namespace BareProx.Services.Migration.Planning.Templates
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;


/// <summary>
/// Versioned storage boundary for reusable preferences, not execution authority.
/// Database CRUD and queue admission must independently enforce ownership and preflight.
/// </summary>
public static class MigrationTemplateJson
{
    public const int SchemaVersion = 2;
    public const int MaximumUtf8Bytes = 65536;
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };

    private sealed record Document
    {
        public required int SchemaVersion { get; init; }
        public required MigrationTemplatePlan Plan { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? EncryptedGuestPassword { get; init; }
    }

    public static string Serialize(MigrationTemplatePlan plan)
        => SerializeCore(plan, includeCredentials: false);

    internal static string SerializeForStorage(MigrationTemplatePlan plan)
        => SerializeCore(plan, includeCredentials: true);

    private static string SerializeCore(MigrationTemplatePlan plan, bool includeCredentials)
    {
        ArgumentNullException.ThrowIfNull(plan);
        plan.Validate();
        if (includeCredentials && plan.UseSavedCredentials && string.IsNullOrEmpty(plan.EncryptedGuestPassword))
            throw new InvalidDataException("Selected template credentials have no encrypted password.");
        var json = JsonSerializer.Serialize(
            new Document { SchemaVersion = plan.IsSelective ? SchemaVersion : 1, Plan = plan,
                EncryptedGuestPassword = includeCredentials && plan.UseSavedCredentials
                    ? plan.EncryptedGuestPassword : null }, Options);
        RequireBounded(json);
        return json;
    }

    public static MigrationTemplatePlan Deserialize(string json)
    {
        RequireBounded(json);
        try
        {
            using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            RejectDuplicateProperties(parsed.RootElement);
            var document = JsonSerializer.Deserialize<Document>(json, Options)
                ?? throw new InvalidDataException("Migration template document is null.");
            if ((document.SchemaVersion != 1 && document.SchemaVersion != SchemaVersion) || document.Plan is null ||
                (document.SchemaVersion == SchemaVersion) != document.Plan.IsSelective)
                throw new InvalidDataException("Unsupported migration template schema or missing plan.");
            // Historical revisions must stay readable and editable even when
            // current automatic-migration admission policies have tightened.
            // Structural/type/operation validation remains enforced; new
            // serializations and queue admissions still use strict Validate().
            document.Plan.Validate(requireCurrentGuestSoftware: false);
            // Detach the list from deserializer-owned mutable collections.
            return document.Plan with
            {
                EncryptedGuestPassword = document.EncryptedGuestPassword,
                NetworkRules = Array.AsReadOnly(
                    System.Linq.Enumerable.ToArray(document.Plan.NetworkRules ?? Array.Empty<MigrationTemplateNetworkRule>()))
            };
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Invalid migration template document.", ex);
        }
    }

    private static void RequireBounded(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaximumUtf8Bytes ||
            Encoding.UTF8.GetByteCount(json) > MaximumUtf8Bytes)
            throw new InvalidDataException("Migration template document is empty or exceeds 64 KiB.");
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("Duplicate migration template JSON property.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                RejectDuplicateProperties(item);
    }
}
}
