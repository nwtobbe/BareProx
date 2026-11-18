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

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

/// <summary>Display-only original source MAC history. Separate from executable
/// NicsJson, queue fingerprints and source/target migration authorization.</summary>
internal static class QueueNicSourceMapping
{
    internal const string Step = "QueueNicSourceMapping";
    private const int MaxJsonCharacters = 65536;
    internal sealed record Pair(
        [property: JsonPropertyName("targetIndex")] int TargetIndex,
        [property: JsonPropertyName("destinationMac")] string DestinationMac,
        [property: JsonPropertyName("sourceMac")] string SourceMac);
    internal sealed record Receipt(int SchemaVersion, int QueueId, int? TargetVmid,
        string SourceBiosUuid, string SourceVmxPath, string TargetNicsSha256,
        bool Available, Pair[] Mappings, DateTime ObservedUtc);
    private sealed record StoredLog(int QueueId, int LogId, string Step, string? DataJson);

    internal static Receipt? Create(MigrationQueueItem queue, VmxItemDto? verifiedSource)
    {
        if (verifiedSource is null || verifiedSource.VmxPath != queue.VmxPath ||
            NormalizeUuid(verifiedSource.UuidBios) is not string sourceUuid ||
            sourceUuid != NormalizeUuid(queue.Uuid)) return null;
        Pair[] mappings = Array.Empty<Pair>();
        bool available = TryTargetMacs(queue.NicsJson, out var targets) &&
            verifiedSource.Nics is not null && verifiedSource.Nics.Count == targets.Length &&
            TryPairs(verifiedSource.Nics.Select(x => x?.Mac).ToArray(), targets, out mappings);
        // An explicit unavailable observation supersedes a previous mapping when
        // an authoritative edit cannot establish unique per-adapter correspondence.
        return new Receipt(1, queue.Id, queue.VmId, sourceUuid, queue.VmxPath!,
            TargetHash(queue.NicsJson), available, mappings, DateTime.UtcNow);
    }

    internal static async Task<IReadOnlyDictionary<int, IReadOnlyList<Pair>>> ReadAsync(
        DbContext db, IReadOnlyList<MigrationQueueItem> items, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyList<Pair>>();
        if (items.Count == 0) return result;
        var ids = items.Select(x => x.Id).ToArray();
        // At most the latest small mapping and latest Linux intent per queue.
        // Do not retrieve VMX/file manifests or enumerate the entire log history.
        // Database failures remain visible; only metadata parsing can yield unknown.
        var logs = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(log => ids.Contains(log.ItemId) &&
                (log.Step == Step || log.Step == NativeQcow2LinuxPreparationCoordinator.PreparationIntentStep) &&
                !db.Set<MigrationQueueLog>().Any(newer => newer.ItemId == log.ItemId &&
                    newer.Step == log.Step && newer.Id > log.Id))
            .Select(log => new StoredLog(log.ItemId, log.Id, log.Step,
                log.DataJson != null && log.DataJson.Length <= MaxJsonCharacters ? log.DataJson : null))
            .ToArrayAsync(ct);
        foreach (var item in items)
        {
            var mapping = logs.FirstOrDefault(x => x.QueueId == item.Id && x.Step == Step);
            if (mapping is not null)
            {
                result[item.Id] = ReadMapping(item, mapping.DataJson);
                continue;
            }
            var linux = logs.FirstOrDefault(x => x.QueueId == item.Id &&
                x.Step == NativeQcow2LinuxPreparationCoordinator.PreparationIntentStep);
            if (linux is not null) result[item.Id] = ReadLinuxMapping(item, linux.DataJson);
        }
        return result;
    }

    private static IReadOnlyList<Pair> ReadMapping(MigrationQueueItem item, string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxJsonCharacters ||
            NormalizeUuid(item.Uuid) is not string sourceUuid || string.IsNullOrWhiteSpace(item.VmxPath))
            return Array.Empty<Pair>();
        try
        {
            var receipt = JsonSerializer.Deserialize<Receipt>(json);
            if (receipt is null || receipt.SchemaVersion != 1 || !receipt.Available ||
                receipt.QueueId != item.Id || receipt.TargetVmid != item.VmId ||
                receipt.SourceBiosUuid != sourceUuid || receipt.SourceVmxPath != item.VmxPath ||
                receipt.TargetNicsSha256 != TargetHash(item.NicsJson) ||
                !TryTargetMacs(item.NicsJson, out var targets) || receipt.Mappings is null ||
                receipt.Mappings.Length != targets.Length) return Array.Empty<Pair>();
            var slots = new HashSet<int>();
            var sourceMacs = new HashSet<string>(StringComparer.Ordinal);
            var destinationMacs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in receipt.Mappings)
            {
                if (pair is null || pair.TargetIndex < 0 || pair.TargetIndex >= targets.Length ||
                    !slots.Add(pair.TargetIndex) || NormalizeMac(pair.SourceMac) is not string source ||
                    NormalizeMac(pair.DestinationMac) is not string destination || destination != targets[pair.TargetIndex] ||
                    source != pair.SourceMac || destination != pair.DestinationMac ||
                    !sourceMacs.Add(source) || !destinationMacs.Add(destination)) return Array.Empty<Pair>();
            }
            return receipt.Mappings.OrderBy(x => x.TargetIndex).ToArray();
        }
        catch (Exception error) when (MetadataError(error)) { return Array.Empty<Pair>(); }
    }

    private static IReadOnlyList<Pair> ReadLinuxMapping(MigrationQueueItem item, string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxJsonCharacters || item.OsType != "l26" ||
            NormalizeUuid(item.Uuid) is not string sourceUuid || string.IsNullOrWhiteSpace(item.VmxPath))
            return Array.Empty<Pair>();
        try
        {
            var intent = JsonSerializer.Deserialize<NativeQcow2LinuxPreparationCoordinator.PreparationIntent>(json);
            // This existing receipt explicitly pins the source/target arrays in
            // corresponding order. Match destination values back to current NICs.
            if (intent is null || intent.SchemaVersion != 1 || intent.QueueId != item.Id ||
                intent.VmId != item.VmId || intent.AttemptId == Guid.Empty ||
                NormalizeUuid(intent.BiosUuid) != sourceUuid || intent.VmxPath != item.VmxPath ||
                intent.QueueFingerprint != NativeQcow2LinuxAutomationHandoffService.Fingerprint(item) ||
                !TryTargetMacs(item.NicsJson, out var targets) || intent.SourceMacAddresses is null ||
                intent.DestinationMacAddresses is null || intent.DestinationMacAddresses.Length != targets.Length ||
                !intent.DestinationMacAddresses.Select(NormalizeMac).SequenceEqual(targets, StringComparer.Ordinal) ||
                !TryPairs(intent.SourceMacAddresses, targets, out var pairs)) return Array.Empty<Pair>();
            return pairs;
        }
        catch (Exception error) when (MetadataError(error)) { return Array.Empty<Pair>(); }
    }

    private static bool TryPairs(IReadOnlyList<string?> sources, string[] targets, out Pair[] pairs)
    {
        pairs = Array.Empty<Pair>();
        if (sources.Count != targets.Length || targets.Length is < 1 or > 32) return false;
        var sourceMacs = new HashSet<string>(StringComparer.Ordinal);
        var destinationMacs = new HashSet<string>(StringComparer.Ordinal);
        var result = new Pair[targets.Length];
        for (int i = 0; i < targets.Length; i++)
        {
            if (NormalizeMac(sources[i]) is not string source ||
                NormalizeMac(targets[i]) is not string destination ||
                !sourceMacs.Add(source) || !destinationMacs.Add(destination)) return false;
            result[i] = new Pair(i, destination, source);
        }
        pairs = result;
        return true;
    }
    private static bool TryTargetMacs(string? json, out string[] targets)
    {
        targets = Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(json) || json.Length > 2097152) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() is < 1 or > 32) return false;
            var values = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var nic in root.EnumerateArray())
            {
                if (nic.ValueKind != JsonValueKind.Object) return false;
                string? mac = null;
                bool found = false;
                foreach (var property in nic.EnumerateObject())
                    if (property.Name.Equals("Mac", StringComparison.OrdinalIgnoreCase))
                    {
                        if (found || property.Value.ValueKind != JsonValueKind.String) return false;
                        found = true;
                        mac = NormalizeMac(property.Value.GetString());
                    }
                if (mac is null || !seen.Add(mac)) return false;
                values.Add(mac);
            }
            targets = values.ToArray();
            return true;
        }
        catch (Exception error) when (MetadataError(error)) { return false; }
    }
    private static string TargetHash(string? json) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json ?? "")));
    private static string? NormalizeUuid(string? value)
    {
        var text = new string((value ?? "").Where(Uri.IsHexDigit).ToArray());
        return text.Length == 32 ? text.ToLowerInvariant() : null;
    }
    private static string? NormalizeMac(string? value)
    {
        var text = (value ?? "").Trim().Replace(":", "").Replace("-", "");
        if (text.Length != 12 || !text.All(Uri.IsHexDigit)) return null;
        return string.Join(":", Enumerable.Range(0, 6).Select(i => text.Substring(i * 2, 2))).ToUpperInvariant();
    }
    private static bool MetadataError(Exception error) => error is JsonException or
        InvalidOperationException or ArgumentException or FormatException or NotSupportedException;
}
