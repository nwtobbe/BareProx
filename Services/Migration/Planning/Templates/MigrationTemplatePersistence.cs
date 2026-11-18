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


// ===== MigrationTemplateStore.cs (original declarations) =====
namespace BareProx.Services.Migration.Planning.Templates
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// Versioned preferences with explicit whole-template deletion.
/// Callers must authorize access and independently
/// validate live destinations before applying a template to a migration.
/// A stored template never schedules work or modifies an existing queue item.
/// </summary>
public sealed class MigrationTemplateStore(MigrationStoreDbContext migrationStore)
{
    private DbContext db => migrationStore.Db;
    public async Task<Guid> CreateAsync(MigrationTemplatePlan plan, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var id = Guid.NewGuid();
        await InsertAsync(id, plan with { Version = 1 }, ct);
        return id;
    }

    public async Task<MigrationTemplatePlan?> ReadAsync(
        Guid id, int? version = null, CancellationToken ct = default)
    {
        if (id == Guid.Empty || version is <= 0)
            throw new ArgumentException("Invalid migration template identity or version.");
        var query = db.Set<MigrationTemplateRevision>().AsNoTracking().Where(x => x.TemplateId == id);
        if (version.HasValue) query = query.Where(x => x.Version == version.Value);
        var row = await query.OrderByDescending(x => x.Version).FirstOrDefaultAsync(ct);
        if (row is null) return null;
        var plan = MigrationTemplateJson.Deserialize(row.PlanJson);
        if (plan.Version != row.Version)
            throw new InvalidDataException("Stored migration template revision does not match its document.");
        return plan;
    }

    public async Task<int> ReviseAsync(Guid id, int expectedVersion,
        MigrationTemplatePlan plan, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (id == Guid.Empty || expectedVersion < 1 || expectedVersion == int.MaxValue)
            throw new ArgumentException("Invalid migration template revision.");
        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        var latest = await db.Set<MigrationTemplateRevision>().AsNoTracking()
            .Where(x => x.TemplateId == id).MaxAsync(x => (int?)x.Version, ct);
        if (latest != expectedVersion)
            throw new DbUpdateConcurrencyException("Migration template changed or no longer exists.");
        var next = checked(expectedVersion + 1);
        // The composite primary key prevents two writers from appending the same
        // next revision even if both read the same latest revision above.
        await InsertAsync(id, plan with { Version = next }, ct);
        await tx.CommitAsync(ct);
        return next;
    }

    /// <summary>Delete all stored versions, including encrypted credentials.
    /// Queued migrations keep their own immutable preference snapshot.</summary>
    public async Task<int> DeleteAsync(Guid id, int expectedVersion, CancellationToken ct = default)
    {
        if (id == Guid.Empty || expectedVersion < 1)
            throw new ArgumentException("Invalid migration template identity or version.");
        // Share the revision writer's serializable boundary so a stale editor
        // cannot insert another version after deletion and resurrect a template.
        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        var latest = await db.Set<MigrationTemplateRevision>().AsNoTracking()
            .Where(x => x.TemplateId == id).MaxAsync(x => (int?)x.Version, ct);
        if (latest is null) return 0;
        if (latest != expectedVersion)
            throw new DbUpdateConcurrencyException("Template changed. Reload before deleting.");
        var removed = await db.Set<MigrationTemplateRevision>()
            .Where(x => x.TemplateId == id).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return removed;
    }

    private async Task InsertAsync(Guid id, MigrationTemplatePlan plan, CancellationToken ct)
    {
        var row = new MigrationTemplateRevision
        {
            TemplateId = id, Version = plan.Version,
            PlanJson = MigrationTemplateJson.SerializeForStorage(plan), CreatedUtc = DateTime.UtcNow
        };
        db.Set<MigrationTemplateRevision>().Add(row);
        try { await db.SaveChangesAsync(ct); }
        catch
        {
            db.Entry(row).State = EntityState.Detached;
            throw;
        }
    }
}
}

// ===== MigrationTemplateQueueBinding.cs (original declarations) =====
namespace BareProx.Services.Migration.Planning.Templates
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using BareProx.Models;


/// <summary>Validates a reviewed wizard plan against an exact reusable revision.</summary>
public static class MigrationTemplateQueueBinding
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static string Freeze(MigrationTemplatePlan template, MigrationSelection selection,
        VmxItemDto source, QueueItemDto requested, bool nativeSelected)
    {
        ValidateSelection(template, selection);
        if (!source.SnapshotCheckPassed || source.HasVmwareSnapshots)
            throw new InvalidDataException("Template application requires a verified snapshot-free source.");
        if ((int)template.DiskMode != (requested.OutputDiskMode ?? (nativeSelected ? 2 : 0)))
            throw new InvalidDataException("Reviewed format differs from the selected template version.");
        if (requested.PrepareVirtio != template.PrepareVirtio ||
            requested.MountVirtioIso != template.MountVirtioIso ||
            !string.Equals(requested.VirtioIsoName ?? "", template.VirtioIsoName ?? "", StringComparison.Ordinal))
            throw new InvalidDataException("Reviewed VirtIO preferences differ from the template.");
        var expected = template.MapVerifiedSourceNetworks(source.Nics);
        if (source.Nics.Any(x => string.IsNullOrWhiteSpace(x.Mac)))
            throw new InvalidDataException("Source NIC identity is incomplete; rescan before applying a template.");
        var json = requested.Nics is not null
            ? JsonSerializer.Serialize(requested.Nics) : requested.NicsJson ?? "[]";
        NicDto[] actual;
        try { actual = JsonSerializer.Deserialize<NicDto[]>(json, Json) ?? throw new JsonException(); }
        catch (JsonException ex) { throw new InvalidDataException("Reviewed NIC mappings are invalid.", ex); }
        if (actual.Length != expected.Count || actual.Where((nic, i) => nic is null ||
            !string.Equals(nic.Mac, expected[i].Mac, StringComparison.OrdinalIgnoreCase) ||
            nic.Model != expected[i].Model || nic.Bridge != expected[i].Bridge ||
            nic.Vlan != expected[i].Vlan).Any())
            throw new InvalidDataException("Reviewed network mappings differ from the template or rescanned source.");
        return MigrationTemplateJson.Serialize(template);
    }

    public static void ValidateSelection(MigrationTemplatePlan template, MigrationSelection selection)
    {
        template.Validate();
        if (!Enum.IsDefined(template.DiskMode))
            throw new InvalidDataException("Template output format is unsupported.");
        if (template.ClusterId != selection.ClusterId || template.ProxmoxHostId != selection.ProxmoxHostId ||
            template.StorageIdentifier != selection.StorageIdentifier ||
            template.SelectedNetappVolumeId != selection.SelectedNetappVolumeId)
            throw new InvalidDataException("Template destination differs from the configured migration datastore. Select matching migration settings.");
        // Both execution backends currently read their timeout policy from
        // MigrationSelection. Reject divergent preferences instead of ignoring them.
        if (template.GuestPrepTimeoutMinutes != selection.GuestPrepTimeoutMinutes ||
            template.ShutdownTimeoutMinutes != selection.VmwareShutdownTimeoutMinutes)
            throw new InvalidDataException("Template timeouts differ from migration settings. Align the settings before queueing.");
    }

    public static void ValidatePersisted(MigrationQueueItem item, MigrationSelection selection)
    {
        if (item.TemplateIdAtQueue is null && item.TemplateVersionAtQueue is null &&
            item.TemplatePlanJsonAtQueue is null) return;
        if (item.TemplateIdAtQueue is null || item.TemplateIdAtQueue == Guid.Empty ||
            item.TemplateVersionAtQueue is null || item.TemplatePlanJsonAtQueue is null)
            throw new InvalidDataException("Queued template identity is incomplete.");
        var plan = MigrationTemplateJson.Deserialize(item.TemplatePlanJsonAtQueue);
        ValidateSelection(plan, selection);
        if (plan.Version != item.TemplateVersionAtQueue ||
            item.OutputDiskModeAtQueue != (int)plan.DiskMode ||
            item.PrepareVirtio != plan.PrepareVirtio || item.MountVirtioIso != plan.MountVirtioIso ||
            (item.VirtioIsoName ?? "") != (plan.VirtioIsoName ?? ""))
            throw new InvalidDataException("Queued template version or reviewed preferences changed.");
    }
}
}
