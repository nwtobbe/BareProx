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


// ===== ManualCloneWaveSourcePreflight.cs (original declarations) =====
namespace BareProx.Services.Migration.Execution
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;


/// <summary>
/// Read-only original VMware source preflight for a future NativeBatch
/// manual QCOW2/RAW wave worker. This is not a migration dispatcher.
/// A powered-off vCenter response alone cannot prove the source is free
/// of VMware snapshot/delta disks or still attaches the queued VMDKs.
/// </summary>
internal sealed class ManualCloneWaveSourcePreflight(
    MigrationStoreDbContext store,
    ManualVmPowerPreflight power,
    IProxmoxFileScanner scanner)
{
    internal async Task VerifyQueuedAsync(
        MigrationQueueItem item, CancellationToken ct)
    {
        RequireManualClone(item, "Queued");
        // vCenter POWERED_OFF is authoritative when configured; otherwise
        // ManualVmPowerPreflight requires fresh, unambiguous lock evidence.
        await power.CheckQueuedAsync(item, ct).ConfigureAwait(false);
        var savedSource = await power.ReadPlaySourceAsync(item, ct).ConfigureAwait(false);
        if (savedSource is null)
            await VerifyDiskInventoryAsync(item, ct).ConfigureAwait(false);
        else
            RequireExactSnapshotFreeDiskInventory(item, [savedSource]);
    }

    internal async Task VerifyRunningAsync(
        MigrationQueueItem item, CancellationToken ct)
    {
        RequireManualClone(item, "Processing");
        await power.CheckAsync(item, ct).ConfigureAwait(false);
        await VerifyDiskInventoryAsync(item, ct).ConfigureAwait(false);
    }

    private async Task VerifyDiskInventoryAsync(
        MigrationQueueItem item, CancellationToken ct)
    {
        var target = await MigrationQueuedTargetResolver.ReadAsync(
            store.Db, item, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(target.StorageIdentifier))
            throw new InvalidDataException(
                "Manual clone wave source datastore is not pinned.");
        var inventory = await scanner.ScanExactVmxAsync(
            target.ClusterId, target.ProxmoxHostId,
            target.StorageIdentifier, item.VmxPath!, ct).ConfigureAwait(false);
        RequireExactSnapshotFreeDiskInventory(item, inventory);
    }

    internal static void RequireExactSnapshotFreeDiskInventory(
        MigrationQueueItem item, IReadOnlyList<VmxItemDto> inventory)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(inventory);
        if (item.OutputDiskModeAtQueue is not (2 or 3) ||
            item.NativeQcow2SelectedAtQueue ||
            string.IsNullOrWhiteSpace(item.VmxPath) ||
            string.IsNullOrWhiteSpace(item.Uuid))
            throw new InvalidDataException(
                "Snapshot-free clone inventory requires a pinned original manual QCOW2/RAW source.");

        var expectedBios = NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid);
        if (expectedBios.Length != 32 || !expectedBios.All(Uri.IsHexDigit))
            throw new InvalidDataException(
                "Manual wave lacks a valid original VMware BIOS UUID.");
        var matched = inventory.Where(x =>
            string.Equals(x.VmxPath, item.VmxPath, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (matched.Length != 1 ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(matched[0].UuidBios) != expectedBios)
            throw new InvalidDataException(
                "Manual wave source VMX/BIOS UUID is missing or ambiguous in fresh datastore inventory.");
        var active = matched[0];
        if (!active.SnapshotCheckPassed || active.HasVmwareSnapshots)
            throw new InvalidDataException(
                "Manual wave source VMware snapshot or delta chain is present or cannot be ruled out.");
        if (active.Disks is null ||
            active.Disks.Any(x => x is null || string.IsNullOrWhiteSpace(x.Source)))
            throw new InvalidDataException(
                "Manual wave current VMware disk attachment inventory is incomplete.");

        var queued = NativeQcow2QueuedDiskSourceParser.Parse(item.DisksJson);
        NativeQcow2QueuedDiskSourceParser.RequireExactSourceSet(
            queued, active.Disks.Select(x => x.Source).ToArray());
    }

    private static void RequireManualClone(MigrationQueueItem item, string status)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Status != status || item.NativeQcow2SelectedAtQueue ||
            item.OutputDiskModeAtQueue is not (2 or 3))
            throw new InvalidOperationException(
                "Manual wave source preflight requires its original queued/processing QCOW2 or RAW job.");
    }
}
}

// ===== ManualVmPowerPreflight.cs (original declarations) =====
namespace BareProx.Services.Migration.Execution
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// Per-VM, read-only manual migration power check. vCenter is authoritative
/// when available; datastore VMX lock evidence is the conservative fallback
/// when no vCenter is configured or it cannot be reached over the network.
/// Never power off the source, remove locks or trust an old browser status.
/// </summary>
public sealed class ManualVmPowerPreflight(
    MigrationStoreDbContext store,
    VCenterSettingsStore settings,
    NativeQcow2AuthenticatedVcenterSessionFactory sessions,
    IProxmoxFileScanner scanner,
    MigrationDatastoreInventoryService inventory)
{
    public sealed record Result(string Source, string Evidence);

    // Only these exact observed source-power mismatches are eligible for
    // removal from an untouched Play selection. Unknown identity, login,
    // timeout or datastore evidence failures remain fail-closed.
    internal static bool IsInitialPowerStateMismatch(Exception error) =>
        error is InvalidOperationException &&
        (error.Message == "The matching VMware source does not have the required power state." ||
         error.Message == "Manual migration requires VMware powered off: VMX/datastore lock files were detected.");

    // Do not mark a read-only source check as a migration attempt. The
    // current owner (or absence of any lease for the manual dispatcher),
    // untouched status, and absence of external-operation evidence are
    // checked in a SERIALIZABLE SQLite transaction before writing a warning.
    // The caller must then remove this item from the current Play selection.
    internal static async Task<bool> DeferUnstartedPowerMismatchAsync(
        Microsoft.EntityFrameworkCore.DbContext db, int queueId,
        Guid? nativeBatchToken, CancellationToken ct,
        MigrationInventoryConflictException? inventoryConflict = null)
    {
        if (db is not MigrationDbContext || !db.Database.IsSqlite() || queueId <= 0)
            return false;
        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        var lease = await db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        if ((nativeBatchToken is null && lease is not null) ||
            (nativeBatchToken is not null &&
             (lease is null || lease.Mode != "NativeBatch" ||
              lease.Token != nativeBatchToken.Value)))
            return false;
        if (await MigrationRecoveryEvidence.QueueIdsRequiringRetention(db)
                .AnyAsync(x => x == queueId, ct))
            return false;
        var item = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueId, ct);
        if (item is null || item.Status != "Queued" ||
            item.NativeQcow2SelectedAtQueue ||
            await db.Set<MigrationNativeAttemptLease>().AnyAsync(x => x.QueueItemId == queueId, ct) ||
            await db.Set<MigrationNativeExecutionLease>().AnyAsync(x => x.QueueItemId == queueId, ct) ||
            await db.Set<MigrationNativeCutoverLease>().AnyAsync(x => x.QueueItemId == queueId, ct) ||
            await db.Set<MigrationQueueLog>().AnyAsync(x => x.ItemId == queueId &&
                (x.Step == BareProx.Services.Migration.Planning.NativeParallelOwnership.AdmissionStep ||
                 x.Step == BareProx.Services.Migration.Planning.NativeParallelOwnership.PlanStep ||
                 x.Step == BareProx.Services.Migration.Planning.NativeMixedManualVmdkWorker.AdmissionStep ||
                 x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep), ct))
            return false;
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = inventoryConflict is null ? "ManualInitialPowerStateDeferred" : "ManualInventoryReadinessDeferred",
            Level = "Warning",
            DataJson = nativeBatchToken is null ? null :
                MigrationDistributedStopWatcher.LeaseTag(nativeBatchToken.Value),
            Message = inventoryConflict is not null ? inventoryConflict.Message + " VM excluded from this Play selection." :
                "Initial manual VMware source power-state check failed: source is not confirmed POWERED_OFF. " +
                "VM excluded from this Play selection. Power off the original VMware VM and press Play again. " +
                "No safety snapshot, import or Proxmox VM creation was started for this VM."
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public Task<Result> CheckAsync(MigrationQueueItem item, CancellationToken ct) =>
        CheckCoreAsync(item, "Processing", ct);

    internal Task<Result> CheckWithSnapshotInventoryAsync(MigrationQueueItem item, CancellationToken ct) =>
        CheckCoreAsync(item, "Processing", ct, verifySnapshotInventory: true);

    internal Task<VmxItemDto?> ReadPlaySourceAsync(MigrationQueueItem item, CancellationToken ct) =>
        inventory.ReadForPlayAsync(item, ct);

    public async Task<Result> CheckQueuedAsync(MigrationQueueItem item, CancellationToken ct)
    {
        var source = await ReadPlaySourceAsync(item, ct).ConfigureAwait(false);
        if (item.Status == "Queued" && !item.NativeQcow2SelectedAtQueue && item.VmId is >= 100 && source is not null)
        {
            if (string.Equals(source.PowerStatus, "POWERED_OFF", StringComparison.OrdinalIgnoreCase))
                return new Result("Datastore inventory", "Latest vCenter inventory reports POWERED_OFF.");
            if (source.DatastoreLockStatus == "NoLocksDetected")
            {
                var config = await settings.ReadAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(config.Server) && string.IsNullOrWhiteSpace(config.Username) &&
                    string.IsNullOrWhiteSpace(config.EncryptedPassword))
                    return new Result("Datastore inventory", "Latest datastore scan found no VMX lock artifacts.");
            }
        }
        return await CheckCoreAsync(item, "Queued", ct).ConfigureAwait(false);
    }

    private async Task<Result> CheckCoreAsync(
        MigrationQueueItem item, string requiredStatus, CancellationToken ct,
        bool verifySnapshotInventory = false)
    {
        if (item.Status != requiredStatus ||
            item.NativeQcow2SelectedAtQueue ||
            item.VmId is not >= 100 ||
            string.IsNullOrWhiteSpace(item.VmxPath) ||
            string.IsNullOrWhiteSpace(item.Uuid))
            throw new InvalidDataException(
                "Manual power preflight requires an untouched queued or original claimed, fully identified manual VM.");

        string expectedBios = NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid);
        var selected = await MigrationQueuedTargetResolver.ReadAsync(store.Db, item, ct)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(selected.StorageIdentifier))
            throw new InvalidDataException("Manual power preflight has no pinned VMware datastore.");

        // Optional tags are validated at final assignment, not a cutover gate.

        var cfg = await settings.ReadAsync(ct).ConfigureAwait(false);
        bool configured = !string.IsNullOrWhiteSpace(cfg.Server) &&
                          !string.IsNullOrWhiteSpace(cfg.Username) &&
                          !string.IsNullOrWhiteSpace(cfg.EncryptedPassword);

        if (configured)
        {
            try
            {
                await using var session = await sessions.OpenAsync(ct).ConfigureAwait(false);
                // This resolves the immutable source BIOS UUID to exactly ONE
                // VM and demands live POWERED_OFF from the vCenter REST API.
                await session.RequireExactPoweredOffVmAsync(item,
                    item.Name ?? "", ct).ConfigureAwait(false);
                if (verifySnapshotInventory)
                    _ = await ReadSnapshotFreeSourceAsync(
                        item, selected.ClusterId, selected.ProxmoxHostId, selected.StorageIdentifier, expectedBios, ct);
                return new Result("vCenter", "POWERED_OFF confirmed for the exact source BIOS UUID.");
            }
            // Only a genuine transport problem permits lock-file fallback.
            // A powered-on response, wrong UUID, HTTP authentication/permission
            // denial or an unsupported API is NOT permission to bypass vCenter.
            catch (HttpRequestException ex) when (ex.StatusCode is null)
            {
                // vCenter unreachable: fresh datastore lock read below.
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                // vCenter read timed out: fresh datastore lock read below.
            }
        }
        else if (!string.IsNullOrWhiteSpace(cfg.Server) ||
                 !string.IsNullOrWhiteSpace(cfg.Username) ||
                 !string.IsNullOrWhiteSpace(cfg.EncryptedPassword))
        {
            throw new InvalidOperationException(
                "vCenter is partly configured. Fix its settings or explicitly remove the connection before manual migration.");
        }

        // Lock evidence must be FRESH for the same VMX path and exact BIOS
        // UUID. Scanner also performs the source VMware snapshot/delta check.
        var source = await ReadSnapshotFreeSourceAsync(
            item, selected.ClusterId, selected.ProxmoxHostId, selected.StorageIdentifier, expectedBios, ct);
        if (source.DatastoreLockStatus != "NoLocksDetected")
            throw new InvalidOperationException(source.DatastoreLockStatus == "LocksDetected"
                ? "Manual migration requires VMware powered off: VMX/datastore lock files were detected."
                : "Manual migration cannot verify power-off: VMware lock-file evidence is unavailable.");
        return new Result("Datastore locks",
            "No VMware VMX/datastore lock artifacts detected for the exact queued source. Lock absence is fallback evidence, not authoritative power-state proof.");
    }

    private async Task<VmxItemDto> ReadSnapshotFreeSourceAsync(MigrationQueueItem item,
        int clusterId, int hostId, string storage, string expectedBios, CancellationToken ct)
    {
        var inventory = await scanner.ScanExactVmxAsync(clusterId,
            hostId, storage, item.VmxPath!, ct)
            .ConfigureAwait(false);
        var samePath = inventory.Where(x =>
            string.Equals(x.VmxPath, item.VmxPath, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (samePath.Length != 1 ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(samePath[0].UuidBios) != expectedBios)
            throw new InvalidDataException(
                "Manual migration source VMX/BIOS UUID could not be uniquely verified for lock-file power fallback.");
        var source = samePath[0];
        if (!source.SnapshotCheckPassed || source.HasVmwareSnapshots)
            throw new InvalidDataException(
                "Manual migration source snapshot state is unknown or snapshots/delta disks exist.");
        return source;
    }
}
}
