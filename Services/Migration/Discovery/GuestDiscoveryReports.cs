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

// BareProx — consolidated migration-support helpers, source-only organization.
// Each original file retains a separate namespace block to isolate using scopes.


// ===== GuestDiscoveryReceipt.cs (original declarations) =====
namespace BareProx.Services.Migration.Discovery
{
// Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-only.
using BareProx.Services.Migration.Planning;


// Observation facts are authenticated operational data, never log payloads.
public sealed record GuestDiscoveryFact(string Name, string Value);
public sealed record GuestDiscoverySection(
    string Id, bool Complete, string ReasonCode, IReadOnlyList<GuestDiscoveryFact> Facts);
public sealed record GuestDiscoveryAssessment(
    GuestPrepOperation Operation, GuestPrepAssessment Assessment, string ReasonCode);
public sealed record GuestDiscoveryReceipt(
    int SchemaVersion, string ReceiptId, GuestPrepProvider Provider, string ProviderVersion,
    GuestPrepSourceBinding Source, DateTimeOffset ObservedAtUtc,
    DateTimeOffset ExpiresAtUtc, string SourceFingerprint,
    IReadOnlyList<GuestDiscoverySection> Sections,
    IReadOnlyList<GuestDiscoveryAssessment> Assessments);

public sealed record GuestDiscoveryOutcome(
    bool Ok, string Code, GuestDiscoveryReceipt? Receipt = null,
    string? CleanupWarning = null, string? TemporaryDirectory = null,
    string? FailedStage = null);
}

// ===== GuestDiscoveryReportReader.cs (original declarations) =====
namespace BareProx.Services.Migration.Discovery
{
// Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-only.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BareProx.Services.Migration.Planning;


internal static class GuestDiscoveryReportReader
{
    internal const int MaximumBytes = 256 * 1024;
    private static readonly string[] Sections = ["os", "privilege", "storage", "components", "network", "packages"];
    private static readonly IReadOnlyDictionary<string, string[]> AllowedFacts = new Dictionary<string, string[]>
    {
        ["os"] = ["architecture", "distro", "family", "version", "runningKernel"],
        ["privilege"] = ["uid", "sudoRootShell", "sudoShutdown"],
        ["storage"] = ["firmware", "disks", "mounts", "rootReference", "storageIndicator", "loadedOrBuiltinVirtio", "builtinVirtio", "initramfsVirtio", "installedKernels"],
        ["components"] = ["agentState", "vmwareToolsState", "initramfsTool", "vmwareModule"],
        ["network"] = ["links", "addresses", "routes", "dns", "networkService", "networkConfiguration"],
        ["packages"] = ["package", "packageManager", "installedPackages", "packageTool", "repositoryReachability"]
    };

    internal static GuestDiscoveryReceipt Read(byte[] data, string nonce,
        VerifiedGuestProof.DiscoveryAccess access)
    {
        if (access.Context.Provider != GuestPrepProvider.Linux)
            throw new InvalidDataException("GuestInventoryNotSupported");
        if (data.Length is 0 or > MaximumBytes) throw new InvalidDataException("DiscoveryReportSize");
        using var doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 12 });
        var root = doc.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != GuestPrepPlan.CurrentSchemaVersion ||
            root.GetProperty("nonce").GetString() != nonce ||
            root.GetProperty("provider").GetString() != access.Context.Provider.ToString())
            throw new InvalidDataException("DiscoveryReportBinding");
        var sections = new List<GuestDiscoverySection>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in root.GetProperty("sections").EnumerateArray())
        {
            var id = section.GetProperty("id").GetString() ?? "";
            if (!AllowedFacts.TryGetValue(id, out var allowed) || !seen.Add(id))
                throw new InvalidDataException("DiscoveryReportSection");
            var complete = section.GetProperty("complete").GetBoolean();
            var reason = section.GetProperty("reasonCode").GetString();
            if (reason != (complete ? "Observed" : "Partial"))
                throw new InvalidDataException("DiscoveryReportReason");
            var facts = new List<GuestDiscoveryFact>();
            foreach (var fact in section.GetProperty("facts").EnumerateArray())
            {
                var name = fact.GetProperty("name").GetString() ?? "";
                if (facts.Count >= 64 || (!allowed.Contains(name, StringComparer.Ordinal) && name != "unavailableProbe"))
                    throw new InvalidDataException("DiscoveryReportFact");
                var value = new UTF8Encoding(false, true).GetString(
                    Convert.FromBase64String(fact.GetProperty("valueBase64").GetString() ?? ""));
                if (value.Length > 2048 || value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
                    throw new InvalidDataException("DiscoveryReportValue");
                facts.Add(new(name, value));
            }
            string[] required = id switch
            {
                "os" => ["distro", "version", "architecture", "runningKernel"],
                "privilege" => ["uid"],
                "storage" => ["firmware", "disks", "mounts", "rootReference"],
                "components" => ["agentState", "vmwareToolsState"],
                "network" => ["links", "addresses", "routes"],
                "packages" => ["repositoryReachability"],
                _ => []
            };
            if (facts.Count == 0 || required.Any(name =>
                facts.Count(f => f.Name == name) != 1 || !facts.Any(f => f.Name == name && f.Value.Length > 0)))
            { complete = false; reason = "Partial"; }
            sections.Add(new(id, complete, reason!, facts.AsReadOnly()));
        }
        if (!seen.SetEquals(Sections)) throw new InvalidDataException("DiscoveryReportMissingSections");
        var source = new GuestPrepSourceBinding(access.Context.VcenterAuthority,
            access.Context.VcenterVmId, access.VmUuid);
        // Canonical observation hash only; never a signature, disk checksum,
        // executable plan or substitute for fresh cutover preconditions.
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new
        {
            source, access.Context.Provider, version = "1",
            sections = sections.OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => new
            {
                s.Id, s.Complete,
                facts = s.Facts.OrderBy(f => f.Name, StringComparer.Ordinal).ThenBy(f => f.Value, StringComparer.Ordinal)
            })
        });
        var hash = Convert.ToHexString(SHA256.HashData(canonical));
        return new(1, access.RunId, access.Context.Provider, "1", source,
            DateTimeOffset.UtcNow, access.ExpiresAtUtc, hash, sections.AsReadOnly(), Assess(sections, access.Context.Provider));
    }

    internal static IReadOnlyList<GuestDiscoveryAssessment> Assess(
        IReadOnlyList<GuestDiscoverySection> sections, GuestPrepProvider provider)
    {
        // Historical Windows observations remain in the database; no new
        // inventory assessment is derived from them.
        if (provider != GuestPrepProvider.Linux) return Array.Empty<GuestDiscoveryAssessment>();
        string? Value(string section, string name)
        {
            var found = sections.Single(s => s.Id == section);
            var matches = found.Facts.Where(f => f.Name == name).ToArray();
            return found.Complete && matches.Length == 1 ? matches[0].Value : null;
        }
        bool Known(string section, string name, string value) =>
            sections.Single(s => s.Id == section) is { Complete: true } found &&
            found.Facts.Count(f => f.Name == name) == 1 &&
            found.Facts.Any(f => f.Name == name && f.Value == value);
        GuestDiscoveryAssessment Unknown(GuestPrepOperation op, string reason) =>
            new(op, GuestPrepAssessment.UnknownUnsafe, reason);
        var osKnown = Value("os", "distro") is { Length: > 0 } && Value("os", "version") is { Length: > 0 };
        var supported = (Value("os", "distro"), Value("os", "version")) switch
        {
            ("ubuntu", "22.04" or "24.04" or "26.04") => true,
            ("debian", "12" or "13") => true,
            ("centos", { } version) => version == "10" ||
                version.StartsWith("10.", StringComparison.Ordinal) &&
                version.Length > 3 && version[3..].All(char.IsAsciiDigit),
            ("rhel", { } version) => version.Length <= 16 &&
                (version.Split('.') is [ "8" or "9" or "10" ] ||
                 version.Split('.') is [ "8" or "9" or "10", { Length: > 0 } minor ] && minor.All(char.IsAsciiDigit)),
            ("rocky" or "almalinux", { } version) => version.Split('.')[0] is "8" or "9" or "10",
            _ => false
        };
        var privileged = Known("privilege", "uid", "0") ||
            (Known("privilege", "sudoRootShell", "verified") &&
             Known("privilege", "sudoShutdown", "permitted"));
        if (!osKnown || !supported || !privileged)
            return Array.AsReadOnly(Enum.GetValues<GuestPrepOperation>().Select(operation =>
                new GuestDiscoveryAssessment(operation,
                    osKnown && !supported ? GuestPrepAssessment.Unsupported : GuestPrepAssessment.UnknownUnsafe,
                    !osKnown ? "GuestOsObservationIncomplete" : !supported ? "GuestReleaseOutsideCurrentPolicy" : "RequiredPrivilegeNotConfirmed")).ToArray());
        return Array.AsReadOnly(new[]
        {
            Unknown(GuestPrepOperation.InjectVirtioScsi, "TargetBootDriverNotValidated"),
            Unknown(GuestPrepOperation.OnlineDisks, "DiskIntentOrClusterOwnershipUnknown"),
            Unknown(GuestPrepOperation.InstallGuestAgentAndDrivers, "InstallationOrDriverCompatibilityNotAssessed"),
            Unknown(GuestPrepOperation.UninstallVmwareTools, "CleanupPhaseNotAuthorized"),
            Unknown(GuestPrepOperation.PreserveIpAddresses, "TargetNicMappingNotAssessed"),
            Unknown(GuestPrepOperation.RemoveUnwantedHardware, "NoHardwareRemovalPlan"),
            Unknown(GuestPrepOperation.RemoveVmci, "CleanupPhaseNotAuthorized")
        });
    }
}
}
