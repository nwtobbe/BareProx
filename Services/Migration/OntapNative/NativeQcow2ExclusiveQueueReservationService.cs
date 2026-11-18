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
using System.IO;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Atomically reserves one native or legacy route for the shared automated
/// dispatcher. It does not start a worker or independently claim pending
/// jobs. The caller must hold the exclusive migration run lease and ensure
/// competing controllers cannot stage the same source or destination.
///
/// Reservation writes an immutable queue receipt; it does not modify the
/// VMware guest, snapshots or destination storage.
/// </summary>
public sealed class NativeQcow2ExclusiveQueueReservationService
{
    public const string ReceiptStep = "NativeRouteReservation";
    public const string NativeWindowsPreparing = "AutomationNativeWindowsPreparing";
    public const string NativeLinuxPreparing = "AutomationNativeLinuxPreparing";

    /// <summary>
    /// The shared dispatcher obtains this evidence independently from vCenter
    /// and the source guest BEFORE selection.
    /// Values must never be inferred from a VMX family hint or stale queue
    /// label. This record alone is not an authentication credential.
    /// </summary>
    public sealed record VerifiedInput(
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily Family,
        bool GuestFamilyIndependentlyVerified,
        bool VmwareIdentityVerified,
        bool SourceHardwareInventoryVerified,
        bool SourceNetworkMappingVerified,
        bool? PerVmUseNative);

    public sealed record Reservation(
        int QueueId, Guid AttemptId, int Vmid,
        NativeQcow2RouteSelectionPolicy.PlannedRoute Route,
        string ReservedStatus, string QueueSha256,
        DateTimeOffset ReservedAtUtc);

    private readonly DbContext _db;

    public NativeQcow2ExclusiveQueueReservationService(MigrationStoreDbContext store)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
    }

    /// <summary>
    /// Called only by the shared dispatcher after it acquires the exclusive
    /// run lease. Native requires explicit persisted cluster enablement plus
    /// the independent source, storage and identity proofs.
    /// </summary>
    public async Task<Reservation> ReserveAsync(
        int queueId, Guid attemptId,
        NativeQcow2RouteSelectionPolicy.GlobalPolicy global,
        VerifiedInput evidence, CancellationToken ct,
        NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch = null)
    {
        ArgumentNullException.ThrowIfNull(global);
        ArgumentNullException.ThrowIfNull(evidence);
        if (queueId <= 0 || attemptId == Guid.Empty)
            throw new InvalidDataException("Unique route reservation identity is required.");

        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);

        BareProx.Services.Migration.Planning.Policies.MigrationQueuedFormat.Resolve(
            item.OutputDiskModeAtQueue, item.NativeQcow2SelectedAtQueue, item.OsType == "l26");

        if (item.TemplateIdAtQueue.HasValue || item.TemplateVersionAtQueue.HasValue ||
            item.TemplatePlanJsonAtQueue is not null)
        {
            var settings = await _db.Set<MigrationSelection>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == item.MigrationSelectionIdAtQueue, ct)
                .ConfigureAwait(false) ?? throw new InvalidDataException("Queued template settings are missing.");
            BareProx.Services.Migration.Planning.Templates.MigrationTemplateQueueBinding.ValidatePersisted(item, settings);
        }

        // Recompute route against LIVE persisted queue state, never accept a
        // previously cached Decision with a stale disk/NIC identity.
        var candidate = new NativeQcow2RouteSelectionPolicy.Candidate(
            item, evidence.Family, evidence.GuestFamilyIndependentlyVerified,
            evidence.VmwareIdentityVerified, evidence.SourceHardwareInventoryVerified,
            evidence.SourceNetworkMappingVerified, evidence.PerVmUseNative);
        var decision = NativeQcow2RouteSelectionPolicy.Plan(global, candidate);
        // Caller-provided evidence is not enough to change a saved route.
        // The operator's effective route was saved when this item entered
        // the queue. Even if cluster settings change while it waits, the
        // dispatcher must not silently change Windows/native selection.
        if (item.NativeQcow2SelectedAtQueue != decision.MayUseNative)
            throw new InvalidOperationException(
                "Migration route differs from its immutable queued selection; remove and requeue after review.");

        string status = decision.Route switch
        {
            NativeQcow2RouteSelectionPolicy.PlannedRoute.ExistingWindowsAutomation =>
                "AutomationStaging",
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows =>
                NativeWindowsPreparing,
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux =>
                NativeLinuxPreparing,
            _ => throw new InvalidOperationException(
                "Migration route is blocked: " + decision.Reason)
        };

        // For new native jobs, the selected target cannot float when
        // migration settings change after queue admission.
        if (decision.MayUseNative &&
            (item.MigrationSelectionIdAtQueue is null ||
             item.ClusterIdAtQueue is null ||
             item.ProxmoxHostIdAtQueue is null ||
             string.IsNullOrWhiteSpace(item.StorageIdentifierAtQueue)))
            throw new InvalidDataException(
                "Native source has no immutable queued destination selection.");

        if (item.VmId is not >= 100 ||
            string.IsNullOrWhiteSpace(item.Uuid) ||
            string.IsNullOrWhiteSpace(item.VmxPath) ||
            string.IsNullOrWhiteSpace(item.DisksJson) ||
            string.IsNullOrWhiteSpace(item.NicsJson))
            throw new InvalidDataException("Queue snapshot lacks required immutable migration inventory.");

        // SERIALIZABLE queue ownership prevents two workers from reserving
        // different queue rows with the same destination VMID concurrently.
        // Run-lease exclusivity and this serializable transaction must both
        // hold; a second independent staging dispatcher is never permitted.
        await using var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct)
            .ConfigureAwait(false);

        if (decision.MayUseNative)
        {
            // Route receipt and per-VM Reserved -> Running must be written
            // only under the exact live native OS owner. In the existing
            // batch, the parent lease has already transferred to this
            // attempt; in a standalone native run it was acquired directly.
            // This check and the journal/status writes share one SERIALIZABLE
            // transaction, so a competing instance cannot interleave a
            // stop or ownership change after the admission read.
            var machine = Environment.MachineName;
            if (machine.Length > 64) machine = machine[..64];
            var expectedOwner = machine + ":" + Environment.ProcessId + ":" +
                attemptId.ToString("N");
            var expectedMode = decision.Route switch
            {
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows => "NativeWindows",
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux => "NativeLinux",
                _ => throw new InvalidOperationException(
                    "Native route reservation requires an exact supported OS.")
            };
            var liveLease = await _db.Set<MigrationRunLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == 1, ct).ConfigureAwait(false);
            bool parallel = inheritedBatch is not null &&
                await NativeParallelOwnership.IsAdmittedAsync(_db, queueId, inheritedBatch, ct);
            if (parallel)
            {
                await NativeParallelOwnership.RequireBatchAsync(_db, inheritedBatch!, ct);
                await NativeParallelOwnership.ReadPlanAsync(_db, item, inheritedBatch!, ct);
            }
            if (liveLease is null || liveLease.Token == Guid.Empty ||
                (!parallel && (liveLease.Mode != expectedMode || liveLease.Owner != expectedOwner)))
                throw new InvalidOperationException(
                    "Native route cannot be reserved without its exact active OS lease.");

            var globalTag = BareProx.Services.Migration.MigrationDistributedStopWatcher
                .LeaseTag(liveLease.Token);
            var attemptTag = BareProx.Services.Migration.MigrationDistributedStopWatcher
                .NativeAttemptTag(attemptId);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking()
                    .AnyAsync(log =>
                        log.Step == BareProx.Services.Migration
                            .MigrationDistributedStopWatcher.RequestStep &&
                        log.DataJson == globalTag, ct).ConfigureAwait(false) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking()
                    .AnyAsync(log => log.ItemId == queueId &&
                        log.Step == BareProx.Services.Migration
                            .MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                        log.DataJson == attemptTag, ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "A distributed batch or exact VM attempt stop was recorded; native route reservation is blocked.");
        }

        // Explicit batch ownership is not optional for batched native
        // attempts. An OS process can hold the singleton lease briefly
        // before a route receipt is written, but its per-VM Reserved claim
        // MUST still name this exact original batch and source/target.
        // Standalone callers must not reuse any batch-owned VM claim.
        if (inheritedBatch is not null)
        {
            if (!decision.MayUseNative ||
                inheritedBatch.Mode != "NativeBatch" ||
                inheritedBatch.Token == Guid.Empty ||
                string.IsNullOrWhiteSpace(inheritedBatch.Owner))
                throw new InvalidOperationException(
                    "Native batch route reservation has no exact original batch identity.");

            var sourceBios = NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid);
            if (!await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                .AnyAsync(x => x.QueueItemId == queueId &&
                    x.Token == attemptId &&
                    x.Owner == inheritedBatch.Owner &&
                    x.State == "Reserved" &&
                    x.SourceBiosUuid == sourceBios &&
                    x.SourceVmxPath == item.VmxPath &&
                    x.TargetVmId == item.VmId, ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "The batch native VM Reserved claim is missing or has changed. Route reservation is blocked.");
        }
        else if (await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                     .AnyAsync(x => x.QueueItemId == queueId, ct)
                     .ConfigureAwait(false))
            throw new InvalidOperationException(
                "A standalone route cannot use another native batch's durable VM claim.");

        // Old route receipts mean this queue already passed a cutover
        // selection boundary. Never reuse the item for a new attempt.
        if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queueId && x.Step == ReceiptStep, ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "Queue already contains a route reservation; manual reconciliation required.");

        // Also reject two queue items that would independently mutate
        // the SAME VMware guest, regardless of target VMIDs. Keep this
        // read inside the serializable ownership transaction.
        // Repeat the batch-wide evidence-aware collision policy at the
        // final SERIALIZABLE native reservation checkpoint. A terminal
        // Failed/Canceled status does not free a VMX source or VMID if
        // cutover/clone/cleanup intent still requires recovery.
        var conflictingQueueRows = BareProx.Services.Migration.Recovery
            .MigrationRecoveryEvidence.QueueRowsHoldingSourceOrTarget(_db);
        var liveSources = await conflictingQueueRows
            .Select(x => new { x.Id, x.Uuid, x.VmxPath })
            .ToListAsync(ct).ConfigureAwait(false);
        NativeQcow2SourceCollisionGuard.AssertUncontested(
            new[] { new NativeQcow2SourceCollisionGuard.Identity(
                item.Id, item.Uuid, item.VmxPath) },
            liveSources.Select(x => new NativeQcow2SourceCollisionGuard.Identity(
                x.Id, x.Uuid, x.VmxPath)).ToArray());

        // Reject competing queue entries for the same Proxmox VMID, even if
        // they would have selected DIFFERENT migration modes. Retained
        // abandoned nonterminal states intentionally block until operator
        // reconciliation. A single queue owner must also recheck the live
        // destination Proxmox VMID before touching the source.
        bool occupiedByOtherJob = await conflictingQueueRows
            .AnyAsync(x => x.Id != item.Id && x.VmId == item.VmId, ct)
            .ConfigureAwait(false);
        if (occupiedByOtherJob)
            throw new InvalidOperationException(
                "Another pending/in-progress queue item owns the requested destination Proxmox VMID.");

        // Future independent VM executors must consume a durable native
        // migration slot under this same SERIALIZABLE route/claim
        // transaction, never under an in-memory SemaphoreSlim alone.
        // Existing singleton execution remains authoritative. Counting
        // retained OS leases (including interrupted jobs) fails closed:
        // a crash must not silently free a configured VM capacity slot.
        if (decision.MayUseNative)
        {
            if (item.MigrationSelectionIdAtQueue is not int selectionId)
                throw new InvalidDataException(
                    "Native route has no pinned migration concurrency settings.");
            var configuredLimit = await _db.Set<MigrationSelection>()
                .AsNoTracking().Where(x => x.Id == selectionId)
                .Select(x => (int?)x.MaxParallelMigrations)
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (configuredLimit is null)
                throw new InvalidDataException(
                    "Native route concurrency settings disappeared before reservation.");
            // Match the 1..50 limit saved in migration settings and used by the wave scheduler.
            // The previous hard cap of 8 rejected valid 9..50-member waves after admission.
            var migrationLimit = Math.Clamp(configuredLimit.Value, 1, 50);
            if (inheritedBatch is not null)
            {
                // The original batch has already reserved THIS VM's unique
                // attempt, so the count includes this Reserved claim. Earlier
                // disk-ready VMs retain their execution ownership for guest
                // verification, but must NOT keep a preparation slot occupied.
                // CountBusyDiskSlotsAsync validates exact GUID-bound completion
                // receipts, rather than interpreting a Done label or ignoring
                // orphaned native workers.
                await NativeParallelOwnership.RequireBatchAsync(_db, inheritedBatch, ct)
                    .ConfigureAwait(false);
                var busy = await NativeParallelOwnership.CountBusyDiskSlotsAsync(
                    _db, cutover: false, ct).ConfigureAwait(false);
                if (busy > migrationLimit)
                    throw new InvalidOperationException(
                        "Native batch has more uncompleted disk preparations than configured capacity.");
            }
            else
            {
                // Standalone routes retain their original non-expiring lease
                // check. They cannot borrow another batch's disk-ready slot.
                var heldNativeExecutions = await _db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                    .CountAsync(ex => !_db.Set<MigrationNativeAttemptLease>().Any(a =>
                        a.QueueItemId == ex.QueueItemId && a.Token == ex.AttemptToken &&
                        a.State == NativeParallelOwnership.FailedRetainedState), ct)
                    .ConfigureAwait(false);
                if (heldNativeExecutions >= migrationLimit)
                    throw new InvalidOperationException(
                        "Native migration execution capacity is occupied by durable VM claims. " +
                        "Inspect the retained attempts instead of retrying, evicting a worker or bypassing MaxParallelMigrations.");
            }
        }

        var fingerprint = QueueFingerprint(item);
        var receipt = new Reservation(item.Id, attemptId, item.VmId.Value,
            decision.Route, status, fingerprint, DateTimeOffset.UtcNow);
        int claimed = await _db.Set<MigrationQueueItem>()
            .Where(x => x.Id == item.Id && x.Status == "AutomationPending" &&
                x.VmId == item.VmId && x.Uuid == item.Uuid &&
                x.VmxPath == item.VmxPath && x.DisksJson == item.DisksJson &&
                x.NicsJson == item.NicsJson &&
                x.TemplateIdAtQueue == item.TemplateIdAtQueue &&
                x.TemplateVersionAtQueue == item.TemplateVersionAtQueue &&
                x.TemplatePlanJsonAtQueue == item.TemplatePlanJsonAtQueue &&
                x.OutputDiskModeAtQueue == item.OutputDiskModeAtQueue &&
                x.NativeQcow2Override == item.NativeQcow2Override &&
                x.NativeQcow2SelectedAtQueue == item.NativeQcow2SelectedAtQueue &&
                x.MigrationSelectionIdAtQueue == item.MigrationSelectionIdAtQueue &&
                x.ClusterIdAtQueue == item.ClusterIdAtQueue &&
                x.ProxmoxHostIdAtQueue == item.ProxmoxHostIdAtQueue &&
                x.StorageIdentifierAtQueue == item.StorageIdentifierAtQueue &&
                x.SelectedNetappVolumeIdAtQueue == item.SelectedNetappVolumeIdAtQueue)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, status), ct)
            .ConfigureAwait(false);
        if (claimed != 1)
            throw new InvalidOperationException(
                "Queue status or inventory changed before exclusive route reservation.");

        // Commit the per-VM Running state atomically with the irreversible
        // route receipt. A started attempt must never be misidentified as an
        // unstarted claim during cancellation or crash recovery.
        // This is a durability checkpoint, NOT permission for concurrent
        // GuestPrep/cutover: the singleton native run lease still applies.
        if (decision.MayUseNative)
        {
            var held = await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                .AnyAsync(x => x.QueueItemId == queueId, ct).ConfigureAwait(false);
            if (inheritedBatch is not null && !held)
                throw new InvalidOperationException(
                    "Batch-owned native route cannot begin without a Reserved VM claim.");
            if (held)
            {
                // Capture only primitive SQLite query parameters; never
                // let EF try to evaluate/parameterize an inherited lease
                // object inside the SQL execution-time ownership check.
                bool batchOwned = inheritedBatch is not null;
                string? expectedClaimOwner = inheritedBatch?.Owner;
                var started = await _db.Set<MigrationNativeAttemptLease>()
                    .Where(x => x.QueueItemId == queueId &&
                        x.Token == attemptId && x.State == "Reserved" &&
                        (!batchOwned || x.Owner == expectedClaimOwner) &&
                        x.TargetVmId == item.VmId &&
                        x.SourceVmxPath == item.VmxPath &&
                        x.SourceBiosUuid ==
                            NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid))
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.State, "Running"), ct)
                    .ConfigureAwait(false);
                if (started != 1)
                    throw new InvalidOperationException(
                        "Native attempt ownership changed before durable route reservation.");

                // Bind an independent, durable native EXECUTION owner to
                // this exact VM at the same irreversible route checkpoint.
                // It records the active OS process owner and unchanged
                // parent run token separately from source/VMID reservation.
                // A crash preserves both ownership rows for reconciliation;
                // no timeout, retry or replacement is permitted.
                var nativeRun = await _db.Set<MigrationRunLease>()
                    .AsNoTracking().SingleAsync(x => x.Id == 1, ct)
                    .ConfigureAwait(false);
                var expectedMode = decision.Route switch
                {
                    NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows => "NativeWindows",
                    NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux => "NativeLinux",
                    _ => throw new InvalidDataException(
                        "Native execution ownership requires an exact OS route.")
                };
                var machine = Environment.MachineName;
                if (machine.Length > 64) machine = machine[..64];
                var expectedOwner = machine + ":" + Environment.ProcessId +
                    ":" + attemptId.ToString("N");
                bool parallel = inheritedBatch is not null &&
                    await NativeParallelOwnership.IsAdmittedAsync(_db, queueId, inheritedBatch, ct);
                if (nativeRun.Token == Guid.Empty ||
                    (!parallel && (nativeRun.Mode != expectedMode || nativeRun.Owner != expectedOwner)) ||
                    await _db.Set<MigrationNativeExecutionLease>()
                        .AnyAsync(x => x.QueueItemId == queueId, ct)
                        .ConfigureAwait(false))
                    throw new InvalidOperationException(
                        "Native execution owner is missing, changed or already reserved.");

                _db.Set<MigrationNativeExecutionLease>().Add(
                    new MigrationNativeExecutionLease
                    {
                        QueueItemId = queueId,
                        AttemptToken = attemptId,
                        RunLeaseToken = nativeRun.Token,
                        WorkerOwner = expectedOwner,
                        Mode = expectedMode,
                        AcquiredUtc = DateTime.UtcNow
                    });
            }
        }

        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id,
            ServerName = item.Name,
            Utc = DateTime.UtcNow,
            Level = "Info",
            Step = ReceiptStep,
            Message = "Exclusive route reserved: " + decision.Route +
                ". No guest preparation, shutdown or storage operation was started.",
            DataJson = JsonSerializer.Serialize(receipt)
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return receipt;
    }

    /// <summary>
    /// Read back the ONE route receipt and require its immutable queue
    /// identity to match current disk and NIC selections before the shared
    /// dispatcher invokes its selected worker.
    /// </summary>
    public async Task<Reservation> RequireReservationAsync(
        int queueId, Guid attemptId,
        NativeQcow2RouteSelectionPolicy.PlannedRoute expectedRoute,
        CancellationToken ct)
    {
        if (queueId <= 0 || attemptId == Guid.Empty ||
            expectedRoute == NativeQcow2RouteSelectionPolicy.PlannedRoute.Blocked)
            throw new InvalidDataException("Expected route and attempt are required.");
        var q = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        BareProx.Services.Migration.Planning.Policies.MigrationQueuedFormat.Resolve(
            q.OutputDiskModeAtQueue, q.NativeQcow2SelectedAtQueue, q.OsType == "l26");
        var entries = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == ReceiptStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => x.DataJson)
            .Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (entries.Count != 1 || string.IsNullOrWhiteSpace(entries[0]))
            throw new InvalidDataException("Exactly one route reservation is required.");
        Reservation? receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<Reservation>(entries[0]!);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Route reservation receipt is malformed.", ex);
        }

        if (receipt is null || receipt.QueueId != q.Id ||
            receipt.AttemptId != attemptId || receipt.Vmid != q.VmId ||
            receipt.Route != expectedRoute ||
            receipt.QueueSha256 != QueueFingerprint(q) ||
            receipt.ReservedAtUtc == default ||
            receipt.ReservedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException("Route receipt no longer matches the persisted queue.");

        // After reservation, a dedicated worker may advance its status.
        // Never accept switching between the two native OS routes.
        if (receipt.Route == NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux &&
            q.Status is not ("AutomationNativeLinuxPreparing" or
                "AutomationNativeLinuxPreparationRunning" or
                "AutomationNativeLinuxPrepared" or
                "AutomationNativeLinuxShutdownStarting" or
                "AutomationNativeLinuxShutdownPaused" or
                "AutomationNativeReady" or
                "AutomationNativeCutover" or GuestPrepHaCompletion.PendingStatus or
                "Done" or "Failed"))
            throw new InvalidDataException("Linux route is not in its reserved state family.");
        if (receipt.Route == NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows &&
            q.Status is not ("AutomationNativeWindowsPreparing" or
                "AutomationNativeWindowsStaging" or
                "AutomationNativeWindowsPrepRunning" or
                "AutomationNativeWindowsPrepared" or
                "AutomationNativeWindowsShutdownStarting" or
                "AutomationNativeWindowsShutdownPaused" or
                "AutomationNativeReady" or "AutomationNativeCutover" or
                GuestPrepHaCompletion.PendingStatus or
                "Done" or "Failed"))
            throw new InvalidDataException("Windows route is not in its reserved state family.");
        if (receipt.Route == NativeQcow2RouteSelectionPolicy.PlannedRoute.ExistingWindowsAutomation &&
            q.Status.StartsWith("AutomationNative", StringComparison.Ordinal))
            throw new InvalidDataException("Legacy route cannot own a native queue status.");
        return receipt;
    }

    private static string QueueFingerprint(MigrationQueueItem item)
    {
        var bytes = Encoding.UTF8.GetBytes(item.Id + "\n" + item.VmId +
            "\n" + item.Uuid + "\n" + item.VmxPath +
            "\n" + item.DisksJson + "\n" + item.NicsJson +
            "\n" + item.NativeQcow2SelectedAtQueue +
            "\n" + (item.NativeQcow2Override.HasValue
                ? item.NativeQcow2Override.Value.ToString() : "inherit") +
            "\n" + item.MigrationSelectionIdAtQueue +
            "\n" + item.ClusterIdAtQueue +
            "\n" + item.ProxmoxHostIdAtQueue +
            "\n" + item.StorageIdentifierAtQueue +
            "\n" + item.SelectedNetappVolumeIdAtQueue +
            (item.OutputDiskModeAtQueue.HasValue
                ? "\noutput-format-v1:" + item.OutputDiskModeAtQueue.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "") +
            (item.TemplatePlanJsonAtQueue is not null
                ? "\ntemplate-v1:" + item.TemplateIdAtQueue + ":" + item.TemplateVersionAtQueue +
                    "\n" + item.TemplatePlanJsonAtQueue
                : ""));
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
