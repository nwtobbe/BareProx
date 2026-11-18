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

namespace BareProx.Services.Migration.Planning;

// Configuration/identity evidence only. No TCP, DNS or application probes.
internal static class D4SourceNicOwnership
{
    internal sealed record Evidence(string InventorySha256, int NicCount);

    internal static Evidence Verify(byte[] sourceCapture, byte[] mapping,
        IReadOnlyList<string> vcenterSourceMacs)
    {
        if (sourceCapture.Length is < 64 or > 8_388_608 || mapping.Length is < 2 or > 65_536 ||
            vcenterSourceMacs.Count is < 1 or > 32)
            throw new InvalidDataException("D4 source NIC evidence exceeds supported bounds.");
        using var source = JsonDocument.Parse(sourceCapture, new JsonDocumentOptions { MaxDepth = 48 });
        using var map = JsonDocument.Parse(mapping, new JsonDocumentOptions { MaxDepth = 16 });
        RequireUniqueProperties(source.RootElement);
        if (!source.RootElement.TryGetProperty("SchemaVersion", out var schema) ||
            !schema.TryGetInt32(out var version) || version != 1 ||
            !source.RootElement.TryGetProperty("NetworkAdaptersByMac", out var adapters) ||
            adapters.ValueKind != JsonValueKind.Object ||
            map.RootElement.ValueKind != JsonValueKind.Array || map.RootElement.GetArrayLength() is < 1 or > 32)
            throw new InvalidDataException("D4 original source NIC capture or mapping is malformed.");
        var inventory = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in adapters.EnumerateObject())
            if (!inventory.TryAdd(CanonicalMac(group.Name, requireUnicast: false), group.Value))
                throw new InvalidDataException("D4 source NIC capture contains duplicate MAC groups.");
        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mac in vcenterSourceMacs)
            if (!live.Add(CanonicalMac(mac)))
                throw new InvalidDataException("vCenter source NIC inventory is ambiguous.");
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var interfaceIds = new HashSet<Guid>();
        var interfaceIndexes = new HashSet<int>();
        foreach (var pair in map.RootElement.EnumerateArray())
        {
            RequireUniqueProperties(pair);
            if (pair.EnumerateObject().Count() != 2 ||
                !pair.TryGetProperty("SourceMac", out var sourceMac) || sourceMac.ValueKind != JsonValueKind.String ||
                !pair.TryGetProperty("DestinationMac", out var targetMac) || targetMac.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("D4 original source mapping properties are invalid.");
            var src = CanonicalMac(sourceMac.GetString());
            var dst = CanonicalMac(targetMac.GetString());
            if (!sources.Add(src) || !targets.Add(dst) || !live.Contains(src) ||
                !inventory.TryGetValue(src, out var group) || group.ValueKind != JsonValueKind.Array ||
                group.GetArrayLength() != 1)
                throw new InvalidDataException("D4 mapped source NIC is absent or ambiguous in independent inventories.");
            var nic = group[0];
            RequireUniqueProperties(nic);
            if (!nic.TryGetProperty("MacAddress", out var macValue) || macValue.ValueKind != JsonValueKind.String ||
                !string.Equals(CanonicalMac(macValue.GetString()), src, StringComparison.Ordinal) ||
                !nic.TryGetProperty("InterfaceGuid", out var guid) || guid.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(guid.GetString(), out var id) || id == Guid.Empty || !interfaceIds.Add(id) ||
                !nic.TryGetProperty("InterfaceIndex", out var index) || !index.TryGetInt32(out var value) ||
                value <= 0 || !interfaceIndexes.Add(value) ||
                !nic.TryGetProperty("HardwareInterface", out var hardware) || hardware.ValueKind != JsonValueKind.True)
                throw new InvalidDataException("D4 source NIC identity does not describe a unique hardware interface.");
        }
        if (!sources.SetEquals(live))
            throw new InvalidDataException("D4 mapping does not cover the exact current VMware source NIC set.");
        return FingerprintInventory(sources.ToArray());
    }

    internal static Evidence FingerprintInventory(IReadOnlyList<string> sourceMacs)
    {
        if (sourceMacs.Count is < 1 or > 32)
            throw new InvalidDataException("D4 source NIC inventory count is unsupported.");
        var sources = sourceMacs.Select(mac => CanonicalMac(mac)).ToArray();
        if (sources.Distinct(StringComparer.Ordinal).Count() != sources.Length)
            throw new InvalidDataException("D4 source NIC inventory contains duplicate MACs.");
        var canonical = "BareProx/D4/SourceNicInventory/v1\n" +
            string.Join("\n", sources.OrderBy(x => x, StringComparer.Ordinal));
        return new Evidence(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))), sources.Length);
    }

    internal static async Task<string[]> ReadVcenterMacsAsync(
        HttpClient vcenter, string exactVmId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(exactVmId) || exactVmId.Length > 128 ||
            exactVmId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
            vcenter.BaseAddress is not { Scheme: "https", AbsolutePath: "/", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 } ||
            !vcenter.DefaultRequestHeaders.Contains("vmware-api-session-id"))
            throw new InvalidOperationException("D4 source inventory requires the original authenticated vCenter session.");
        var path = "/api/vcenter/vm/" + Uri.EscapeDataString(exactVmId) + "/hardware/ethernet";
        using var list = await ReadJsonAsync(vcenter, path, ct).ConfigureAwait(false);
        if (list.RootElement.ValueKind != JsonValueKind.Array || list.RootElement.GetArrayLength() is < 1 or > 32)
            throw new InvalidDataException("D4 vCenter source NIC list is invalid.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var macs = new List<string>();
        foreach (var entry in list.RootElement.EnumerateArray())
        {
            RequireUniqueProperties(entry);
            if (!entry.TryGetProperty("nic", out var nic) || nic.ValueKind != JsonValueKind.String ||
                nic.GetString() is not { Length: > 0 and <= 128 } id ||
                id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) || !ids.Add(id))
                throw new InvalidDataException("D4 vCenter source NIC ID is invalid or duplicated.");
            using var detail = await ReadJsonAsync(vcenter, path + "/" + Uri.EscapeDataString(id), ct)
                .ConfigureAwait(false);
            RequireUniqueProperties(detail.RootElement);
            if (!detail.RootElement.TryGetProperty("mac_address", out var mac) || mac.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("D4 vCenter source NIC MAC is missing.");
            macs.Add(CanonicalMac(mac.GetString()));
        }
        if (macs.Distinct(StringComparer.Ordinal).Count() != macs.Count)
            throw new InvalidDataException("D4 vCenter source NIC MACs are duplicated.");
        return macs.ToArray();
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + read > 65_536) throw new InvalidDataException("D4 vCenter NIC response exceeded bounds.");
            bytes.Write(buffer, 0, read);
        }
        return JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
    }

    private static string CanonicalMac(string? mac, bool requireUnicast = true)
    {
        if (mac is not { Length: 17 } || Enumerable.Range(0, 17).Any(i =>
            i % 3 == 2 ? mac[i] != ':' : !Uri.IsHexDigit(mac[i])))
            throw new InvalidDataException("D4 NIC MAC format is invalid.");
        var canonical = mac.ToUpperInvariant();
        if (requireUnicast && (canonical == "00:00:00:00:00:00" || (Convert.ToByte(canonical[..2], 16) & 1) != 0))
            throw new InvalidDataException("D4 NIC MAC must identify a unicast interface.");
        return canonical;
    }

    private static void RequireUniqueProperties(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("D4 NIC evidence object required.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!names.Add(property.Name)) throw new InvalidDataException("D4 NIC evidence has duplicate properties.");
    }
}
