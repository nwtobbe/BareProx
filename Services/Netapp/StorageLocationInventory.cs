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

using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Netapp;

/// <summary>Read-only exact-UUID checks and durable retirement provenance.
/// A failed HTTP request never proves that a volume or snapshot is absent.</summary>
internal static class StorageLocationInventory
{
    internal sealed record Identity(int ControllerId, string VolumeName, string Uuid, string Vserver);
    internal static string RetirementKey(int controller, string volume) =>
        "StorageRetirement:" + controller + ":" + Uri.EscapeDataString(volume.ToUpperInvariant());

    internal static async Task<bool> ExistsAsync(HttpClient http, string baseUrl,
        Identity location, CancellationToken ct)
    {
        if (!Guid.TryParse(location.Uuid, out var uuid) || uuid == Guid.Empty)
            throw new InvalidDataException("The saved volume has no valid UUID; absence cannot be verified.");
        var uri = new Uri(new Uri(baseUrl), "storage/volumes?uuid=" + uuid.ToString("D") +
            "&fields=uuid,name,svm.name&max_records=2");
        using var response = await http.GetAsync(uri, ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = json.RootElement;
        if (!root.TryGetProperty("records", out var rows) || rows.ValueKind != JsonValueKind.Array ||
            root.TryGetProperty("_links", out var links) && links.TryGetProperty("next", out _))
            throw new InvalidDataException("Volume inventory is incomplete.");
        if (rows.GetArrayLength() == 0) return false;
        if (rows.GetArrayLength() != 1 ||
            !Guid.TryParse(rows[0].GetProperty("uuid").GetString(), out var observed) || observed != uuid ||
            !string.Equals(rows[0].GetProperty("name").GetString(), location.VolumeName, StringComparison.Ordinal) ||
            !string.Equals(rows[0].GetProperty("svm").GetProperty("name").GetString(), location.Vserver, StringComparison.Ordinal))
            throw new InvalidDataException("The saved volume identity changed. Review its new name/SVM before removal.");
        return true;
    }

    internal static async Task<HashSet<string>> SnapshotNamesAsync(HttpClient http, string baseUrl,
        Identity location, CancellationToken ct)
    {
        if (!await ExistsAsync(http, baseUrl, location, ct))
            return new(StringComparer.OrdinalIgnoreCase);
        var api = new Uri(baseUrl);
        string path = "storage/volumes/" + Guid.Parse(location.Uuid).ToString("D") + "/snapshots";
        var expected = new Uri(api, path).AbsolutePath;
        string? next = path + "?fields=name";
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (next is not null)
        {
            var page = new Uri(api, next);
            if (page.Scheme != api.Scheme || page.Host != api.Host || page.Port != api.Port ||
                !string.IsNullOrEmpty(page.UserInfo) || !string.IsNullOrEmpty(page.Fragment) ||
                page.AbsolutePath != expected || !visited.Add(page.AbsoluteUri))
                throw new InvalidDataException("Unexpected or repeated ONTAP snapshot page.");
            using var reply = await http.GetAsync(page, ct);
            reply.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(ct));
            var rows = json.RootElement.GetProperty("records");
            if (rows.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Snapshot inventory is incomplete.");
            foreach (var row in rows.EnumerateArray())
            {
                var name = row.GetProperty("name").GetString();
                if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("Snapshot identity is incomplete.");
                result.Add(name);
            }
            next = null;
            if (json.RootElement.TryGetProperty("_links", out var links) && links.TryGetProperty("next", out var link))
            {
                next = link.GetProperty("href").GetString();
                if (string.IsNullOrWhiteSpace(next)) throw new InvalidDataException("Snapshot pagination is incomplete.");
            }
        }
        return result;
    }

    internal static async Task<Identity?> RetiredAsync(QueryDbContext query, int controller,
        string volume, CancellationToken ct)
    {
        var key = RetirementKey(controller, volume);
        var value = await query.Set<InventoryMetadata>().AsNoTracking()
            .Where(x => x.Key == key).Select(x => x.Value).SingleOrDefaultAsync(ct);
        return value is null ? null : JsonSerializer.Deserialize<Identity>(value)
            ?? throw new InvalidDataException("Retired volume provenance is invalid.");
    }
}