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
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

internal sealed class MigrationMacInventoryEntry
{
    public int ClusterId { get; init; }
    public required string Mac { get; init; }
}

internal sealed class MigrationMacInventoryRefresh
{
    public int ClusterId { get; init; }
    public DateTime ScannedUtc { get; set; }
}

internal sealed class MigrationMacReservation
{
    public int ClusterId { get; init; }
    public required string Mac { get; init; }
    public int QueueItemId { get; init; }
}

internal static class MigrationMacAddresses
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly System.Text.RegularExpressions.Regex MacFormat = new(
        @"\A[0-9a-f][02468ace](?::[0-9a-f]{2}){5}\z",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string? Normalize(string? address)
    {
        var mac = address?.Trim();
        return mac is { Length: 17 } && mac != "00:00:00:00:00:00" && MacFormat.IsMatch(mac)
            ? mac.ToUpperInvariant() : null;
    }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<MigrationMacInventoryEntry>().ToTable("MigrationMacInventory")
            .HasKey(x => new { x.ClusterId, x.Mac });
        model.Entity<MigrationMacInventoryRefresh>().ToTable("MigrationMacInventoryRefreshes")
            .HasKey(x => x.ClusterId);
        model.Entity<MigrationMacInventoryRefresh>().Property(x => x.ClusterId).ValueGeneratedNever();
        model.Entity<MigrationMacReservation>().ToTable("MigrationMacReservations")
            .HasKey(x => new { x.ClusterId, x.Mac });
        model.Entity<MigrationMacReservation>().HasIndex(x => x.QueueItemId);
    }

    internal static Task EnsureSchemaAsync(MigrationDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "MigrationMacInventory" (
                "ClusterId" INTEGER NOT NULL, "Mac" TEXT NOT NULL,
                PRIMARY KEY ("ClusterId", "Mac")
            );
            CREATE TABLE IF NOT EXISTS "MigrationMacInventoryRefreshes" (
                "ClusterId" INTEGER NOT NULL PRIMARY KEY, "ScannedUtc" TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS "MigrationMacReservations" (
                "ClusterId" INTEGER NOT NULL, "Mac" TEXT NOT NULL, "QueueItemId" INTEGER NOT NULL,
                PRIMARY KEY ("ClusterId", "Mac")
            );
            CREATE INDEX IF NOT EXISTS "IX_MigrationMacReservations_QueueItemId"
                ON "MigrationMacReservations" ("QueueItemId");
            """, ct);

    // Called inside the same SQLite write transaction as the queue save.
    internal static async Task<string[]> PrepareQueueMacsAsync(MigrationDbContext db, int clusterId,
        MigrationQueueItem item, int? editedId, int[] autoIndexes, string[]? postedSourceMacs,
        IEnumerable<string?>? verifiedSourceMacs, CancellationToken ct)
    {
        var reservations = db.Set<MigrationMacReservation>();
        var previous = editedId.HasValue
            ? await reservations.Where(x => x.QueueItemId == editedId.Value).ToArrayAsync(ct)
            : Array.Empty<MigrationMacReservation>();
        var nics = ReadNics(item.NicsJson);
        if (nics is null)
        {
            if (autoIndexes.Length != 0 || previous.Length != 0)
                throw new InvalidDataException("The NIC configuration could not be read for MAC allocation.");
            return [];
        }

        var automatic = autoIndexes.ToHashSet();
        if (automatic.Count != autoIndexes.Length || automatic.Any(i => i < 0 || i >= nics.Length))
            throw new InvalidDataException("The automatic MAC selection does not match the NICs in this VM.");

        var otherReservations = reservations.AsNoTracking().Where(x => x.ClusterId == clusterId &&
            (!editedId.HasValue || x.QueueItemId != editedId.Value));
        var explicitMacs = nics.Where((_, index) => !automatic.Contains(index))
            .Select(nic => Normalize(nic?.Mac)).OfType<string>().ToArray();
        if (explicitMacs.Length != 0 && await otherReservations.AnyAsync(x => explicitMacs.Contains(x.Mac), ct))
            throw new InvalidDataException("A Proxmox MAC is reserved by another migration. Choose another address.");

        var allocated = new List<string>(autoIndexes.Length);
        if (automatic.Count != 0)
        {
            if (nics.Any(nic => nic is null))
                throw new InvalidDataException("Automatic MAC allocation requires a valid configuration for every NIC.");
            if (!await db.Set<MigrationMacInventoryRefresh>().AnyAsync(x => x.ClusterId == clusterId, ct))
                throw new InvalidDataException("The first Proxmox MAC inventory is still unavailable. Wait for its background refresh or choose Keep old or Manual.");

            if (explicitMacs.Length != nics.Length - automatic.Count ||
                explicitMacs.Distinct(StringComparer.Ordinal).Count() != explicitMacs.Length)
                throw new InvalidDataException("Each Keep old or Manual NIC needs a distinct valid unicast MAC.");
            var originalMacs = (verifiedSourceMacs ?? []).Select(Normalize).ToArray();
            if (originalMacs.Length != nics.Length || originalMacs.Any(mac => mac is null) ||
                originalMacs.Distinct(StringComparer.Ordinal).Count() != originalMacs.Length ||
                postedSourceMacs is null ||
                !postedSourceMacs.Select(Normalize).SequenceEqual(originalMacs, StringComparer.Ordinal))
                throw new InvalidDataException("The VMware source NICs changed or could not be verified. Reload before assigning Auto MACs.");

            var used = new HashSet<string>(explicitMacs, StringComparer.Ordinal);
            used.UnionWith(originalMacs.OfType<string>());
            used.UnionWith(await db.Set<MigrationMacInventoryEntry>().AsNoTracking()
                .Where(x => x.ClusterId == clusterId).Select(x => x.Mac).ToArrayAsync(ct));
            used.UnionWith(await reservations.AsNoTracking().Where(x => x.ClusterId == clusterId)
                .Select(x => x.Mac).ToArrayAsync(ct));
            var queuedNics = await db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.ClusterIdAtQueue == clusterId || x.ClusterIdAtQueue == null)
                .Select(x => x.NicsJson).ToArrayAsync(ct);
            foreach (var json in queuedNics)
                foreach (var nic in ReadNics(json) ?? [])
                    if (Normalize(nic?.Mac) is string queuedMac) used.Add(queuedMac);

            foreach (int index in autoIndexes)
            {
                string mac = Allocate(used);
                nics[index]!.Mac = mac;
                allocated.Add(mac);
            }
            item.NicsJson = JsonSerializer.Serialize(nics, JsonOptions);
        }

        // Edits of an unstarted queue entry keep reservations for unchanged MACs.
        var finalMacs = nics.Select(nic => Normalize(nic?.Mac)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        reservations.RemoveRange(previous.Where(x => x.ClusterId != clusterId || !finalMacs.Contains(x.Mac)));
        return allocated.ToArray();
    }

    private static NicDto?[]? ReadNics(string? json)
    {
        try { return JsonSerializer.Deserialize<NicDto?[]>(json ?? "[]", JsonOptions); }
        catch (JsonException) { return null; }
    }

    private static string Allocate(HashSet<string> used)
    {
        for (int attempt = 0; attempt < 32; attempt++)
        {
            string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(5));
            string mac = "02:" + string.Join(":", Enumerable.Range(0, 5).Select(i => suffix.Substring(2 * i, 2)));
            if (used.Add(mac)) return mac;
        }
        throw new InvalidDataException("A free random MAC could not be allocated. Try again.");
    }
}
