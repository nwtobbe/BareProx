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
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Read-only database reconciliation for native migration queue states.
/// This inspector NEVER starts GuestPrep, replays a shutdown, writes a
/// snapshot, creates a QCOW2, starts a VM, changes a queue status or
/// automatically resumes an interrupted attempt.
///
/// It inspects only BareProx queue/log evidence. Actual VMware source
/// power, ONTAP cutover snapshot, published QCOW2 and Proxmox guest
/// journal MUST be inspected independently before manual recovery.
/// </summary>
public sealed class NativeQcow2ExclusiveQueueRecoveryInspector
{
    public enum Classification
    {
        NoQueueRow,
        NoNativeRoute,
        NativeInProgressManualReview,
        NativeFailedManualReview,
        NativeCompletedPendingInfrastructureAudit,
        InconsistentEvidenceManualReview
    }

    public sealed record Result(
        int QueueId,
        string? QueueStatus,
        Guid? AttemptId,
        NativeQcow2RouteSelectionPolicy.PlannedRoute? Route,
        Classification State,
        bool RequiresManualReview,
        IReadOnlyList<string> MissingEvidence,
        string Explanation);

    private readonly DbContext _db;
    private readonly NativeQcow2ExclusiveQueueReservationService _reservations;

    public NativeQcow2ExclusiveQueueRecoveryInspector(
        MigrationStoreDbContext store,
        NativeQcow2ExclusiveQueueReservationService reservations)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _reservations = reservations ??
            throw new ArgumentNullException(nameof(reservations));
    }

    public async Task<Result> InspectAsync(int queueId, CancellationToken ct)
    {
        if (queueId <= 0)
            throw new ArgumentException("Positive queue item ID is required.", nameof(queueId));

        var q = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var receipts = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => new { x.Step, x.Level, x.DataJson })
            .ToListAsync(ct).ConfigureAwait(false);

        var claims = receipts.Where(x =>
            x.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep)
            .ToArray();

        // A stop requested for an earlier/unknown attempt still requires
        // operator reconciliation when the original route receipt was lost.
        // Do not trust a terminal status to imply cancellation was observed.
        var nativeStopReceipts = receipts.Where(x =>
            x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep)
            .ToArray();

        // An independent cutover slot is recovery evidence even when its
        // original queue/route/OS claim disappeared. The extra table exists
        // only in the dedicated migration store, not legacy MainDB.
        var cutoverSlot = _db is MigrationDbContext
            ? await _db.Set<MigrationNativeCutoverLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == queueId, ct)
                .ConfigureAwait(false)
            : null;

        if (q is null)
        {
            // The queue identity can be gone while an exact migration-only
            // source/VMID or OS owner survives (for example after a forced
            // recovery). Classify it as inconsistent ownership, rather than
            // reporting only a missing row and obscuring the recovery lock.
            var sourceOwner = await _db.Set<MigrationNativeAttemptLease>()
                .AsNoTracking().AnyAsync(x => x.QueueItemId == queueId, ct)
                .ConfigureAwait(false);
            var orphanExecutionOwner = await _db.Set<MigrationNativeExecutionLease>()
                .AsNoTracking().AnyAsync(x => x.QueueItemId == queueId, ct)
                .ConfigureAwait(false);
            if (sourceOwner || orphanExecutionOwner ||
                cutoverSlot is not null || nativeStopReceipts.Length != 0)
                return Inconsistent(queueId, null, cutoverSlot?.AttemptToken, null,
                    new[] { "Queued VM identity for retained native ownership" },
                    "The migration queue row is missing, but native ownership or stop-request recovery evidence survives. " +
                    "Do not reuse the VMware source or Proxmox VMID. Inspect surviving leases/stops and external " +
                    "VMware/ONTAP/Proxmox state before manual recovery.");
            return new Result(queueId, null, null, null,
                Classification.NoQueueRow, true,
                Array.Empty<string>(),
                "Queue row no longer exists. Migration logs may survive Clear Queue; inspect retained snapshots and guest state manually.");
        }

        bool nativeStatus = (q.Status ?? "").StartsWith(
            "AutomationNative", StringComparison.Ordinal);

        if (claims.Length == 0)
        {
            // A crash between per-VM source/target admission and route
            // reservation may leave a durable Reserved attempt, but no
            // immutable NativeRouteReservation journal. A queue status
            // changed to Failed on restart must never hide that owner.
            var retainedClaim = await _db.Set<MigrationNativeAttemptLease>()
                .AsNoTracking().AnyAsync(x => x.QueueItemId == queueId, ct)
                .ConfigureAwait(false);
            var retainedExecution = await _db.Set<MigrationNativeExecutionLease>()
                .AsNoTracking().AnyAsync(x => x.QueueItemId == queueId, ct)
                .ConfigureAwait(false);
            if (nativeStatus || retainedClaim || retainedExecution ||
                cutoverSlot is not null || nativeStopReceipts.Length != 0)
                return new Result(queueId, q.Status, cutoverSlot?.AttemptToken, null,
                    Classification.InconsistentEvidenceManualReview, true,
                    new[] { "NativeRouteReservation" },
                    "A native route receipt is absent while native phase, cutover slot, stop-request or durable per-VM ownership evidence survives. Do not remove, retry or release this VM until VMware/ONTAP/Proxmox and retained evidence are reconciled.");
            return new Result(queueId, q.Status, null, null,
                Classification.NoNativeRoute, false,
                Array.Empty<string>(),
                "No native route receipt or live native claim was found. This is not proof that a legacy job or external operation can safely be retried.");
        }

        if (claims.Length != 1 ||
            claims[0].Level != "Info" ||
            string.IsNullOrWhiteSpace(claims[0].DataJson))
            return Inconsistent(queueId, q.Status, null, null,
                new[] { NativeQcow2ExclusiveQueueReservationService.ReceiptStep },
                "Route reservation is duplicated, malformed or unsuccessful.");

        NativeQcow2ExclusiveQueueReservationService.Reservation? claim;
        try
        {
            claim = JsonSerializer.Deserialize<
                NativeQcow2ExclusiveQueueReservationService.Reservation>(
                    claims[0].DataJson!);
        }
        catch (JsonException)
        {
            return Inconsistent(queueId, q.Status, null, null,
                new[] { NativeQcow2ExclusiveQueueReservationService.ReceiptStep },
                "Unable to decode the unique native route reservation.");
        }

        if (claim is null || claim.AttemptId == Guid.Empty ||
            claim.QueueId != queueId ||
            claim.Route is not (
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux or
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows))
            return Inconsistent(queueId, q.Status, claim?.AttemptId,
                claim?.Route, Array.Empty<string>(),
                "This route reservation does not represent a valid native attempt.");

        // Validate the actual persisted queue/disk/NIC fingerprint against
        // the original route receipt. Never trust status or log message text
        // without the immutable identity check.
        try
        {
            await _reservations.RequireReservationAsync(
                queueId, claim.AttemptId, claim.Route, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or
            InvalidOperationException or JsonException)
        {
            return Inconsistent(queueId, q.Status, claim.AttemptId,
                claim.Route, Array.Empty<string>(),
                "Native queue/route ownership and immutable inventory no longer agree.");
        }

        // Per-VM attempt ownership and OS execution ownership are
        // independent durable records. A future multi-VM scheduler MUST
        // reconcile their identity as a pair before permitting any
        // checkpoint continuation. Do not infer safety from Queue.Status
        // or an unrelated global singleton lease.
        var vmOwner = await _db.Set<MigrationNativeAttemptLease>()
            .AsNoTracking().SingleOrDefaultAsync(
                x => x.QueueItemId == queueId, ct).ConfigureAwait(false);
        var executionOwner = await _db.Set<MigrationNativeExecutionLease>()
            .AsNoTracking().SingleOrDefaultAsync(
                x => x.QueueItemId == queueId, ct).ConfigureAwait(false);

        // The native-stop journal persists across crashes even when the
        // current queue status says Done. An old/malformed stop for the same
        // queue ID is also recovery evidence; never silently ignore it.
        if (nativeStopReceipts.Length != 0)
            return Inconsistent(queueId, q.Status, claim.AttemptId,
                claim.Route, new[] { "Native VM stop-request reconciliation" },
                "The VM has a durable native attempt stop request. Queue status and worker exit do not prove external VMware/ONTAP/Proxmox completion; retain all ownership and recovery journals.");

        // A global batch stop may be recorded with ItemId=0 or another queue
        // identity. Match its durable SHA tag to the exact original run token,
        // not to a name, timestamp or the currently visible row.
        var runToken = cutoverSlot?.BatchRunLeaseToken ??
            executionOwner?.RunLeaseToken ?? Guid.Empty;
        if (runToken != Guid.Empty)
        {
            var globalStopTag = MigrationDistributedStopWatcher.LeaseTag(runToken);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking()
                    .AnyAsync(x =>
                        x.Step == MigrationDistributedStopWatcher.RequestStep &&
                        x.DataJson == globalStopTag, ct).ConfigureAwait(false))
                return Inconsistent(queueId, q.Status, claim.AttemptId,
                    claim.Route, new[] { "Exact batch stop-request reconciliation" },
                    "The original native batch has a durable global stop request. Do not use Done or retained lease metadata as external completion proof.");
        }

        // A retained cutover slot must agree with the immutable route,
        // per-VM source/target, original batch and exact worker identity.
        // No terminal queue status may convert a stale slot into success.
        if (cutoverSlot is not null &&
            (cutoverSlot.AttemptToken != claim.AttemptId ||
             cutoverSlot.BatchRunLeaseToken == Guid.Empty ||
             cutoverSlot.ClusterId != q.ClusterIdAtQueue ||
             cutoverSlot.TargetVmId != q.VmId ||
             string.IsNullOrWhiteSpace(cutoverSlot.Owner) ||
             vmOwner is null ||
             vmOwner.Token != cutoverSlot.AttemptToken ||
             vmOwner.TargetVmId != cutoverSlot.TargetVmId ||
             (executionOwner is not null &&
                 (executionOwner.AttemptToken != cutoverSlot.AttemptToken ||
                  executionOwner.RunLeaseToken != cutoverSlot.BatchRunLeaseToken ||
                  executionOwner.WorkerOwner != cutoverSlot.Owner))))
            return Inconsistent(queueId, q.Status, claim.AttemptId,
                claim.Route, new[] { "Exact native cutover-slot ownership" },
                "A retained cutover slot disagrees with the original route, VM source/target, batch or OS worker. Preserve its owner and infrastructure journals; supervised recovery is required.");

        if (vmOwner is not null &&
            (vmOwner.Token != claim.AttemptId ||
             vmOwner.State is not ("Reserved" or "Running") ||
             vmOwner.TargetVmId != q.VmId ||
             !string.Equals(vmOwner.SourceVmxPath, q.VmxPath,
                 StringComparison.Ordinal) ||
             !string.Equals(vmOwner.SourceBiosUuid,
                 NativeVmwarePowerGuard.NormalizeBiosUuid(q.Uuid),
                 StringComparison.Ordinal)))
            return Inconsistent(queueId, q.Status, claim.AttemptId,
                claim.Route, new[] { "Matching native source/target ownership" },
                "The retained native VM claim disagrees with the immutable route or queued VMware source/Proxmox target. Never release or reuse this identity automatically.");

        // A committed native route receipt and Running claim are created
        // in one transaction. Reserved with a route receipt is not an
        // authorized pause point, even when no OS execution row survives.
        if (vmOwner?.State == "Reserved")
            return Inconsistent(queueId, q.Status, claim.AttemptId,
                claim.Route, new[] { "Native Running handoff with route receipt" },
                "A route receipt exists but native VM ownership is still Reserved. Treat this as an interrupted/inconsistent handoff, not permission to stage GuestPrep again.");

        if (executionOwner is not null || vmOwner?.State == "Running")
        {
            var expectedMode = claim.Route ==
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows
                    ? "NativeWindows" : "NativeLinux";
            if (vmOwner?.State != "Running" ||
                executionOwner is null ||
                executionOwner.AttemptToken != claim.AttemptId ||
                executionOwner.RunLeaseToken == Guid.Empty ||
                executionOwner.Mode != expectedMode ||
                string.IsNullOrWhiteSpace(executionOwner.WorkerOwner) ||
                !executionOwner.WorkerOwner.EndsWith(
                    ":" + claim.AttemptId.ToString("N"),
                    StringComparison.Ordinal))
                return Inconsistent(queueId, q.Status, claim.AttemptId,
                    claim.Route, new[] { "Matching native OS execution ownership" },
                    "The native VM reservation and independent OS execution lease are missing or inconsistent. Retain both recovery records and verify the original worker and infrastructure before manual reconciliation.");
        }

        // Per-VM execution ownership alone is insufficient: the original
        // singleton lease must still agree with its exact token and OS
        // worker identity. A verified Done job can briefly retain both
        // per-VM rows while transferring its owner back to NativeBatch.
        // This is database-only diagnostic evidence, not worker liveness
        // or permission to retry/release infrastructure resources.
        if (executionOwner is not null)
        {
            var globalOwner = await _db.Set<MigrationRunLease>().AsNoTracking()
                .Where(x => x.Id == 1)
                .Select(x => new { x.Token, x.Mode, x.Owner })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            var exactOsOwner = globalOwner is not null &&
                globalOwner.Token == executionOwner.RunLeaseToken &&
                globalOwner.Mode == executionOwner.Mode &&
                globalOwner.Owner == executionOwner.WorkerOwner;
            var verifiedDoneHandoff = q.Status == "Done" &&
                vmOwner is not null && globalOwner is not null &&
                globalOwner.Token == executionOwner.RunLeaseToken &&
                globalOwner.Mode == "NativeBatch" &&
                globalOwner.Owner == vmOwner.Owner;
            var exactParallelOwner = vmOwner is not null && globalOwner is not null &&
                globalOwner.Mode == "NativeBatch" && globalOwner.Owner == vmOwner.Owner &&
                await NativeParallelOwnership.OwnsAsync(_db, queueId, claim.AttemptId,
                    executionOwner.RunLeaseToken, executionOwner.Mode,
                    executionOwner.WorkerOwner, ct, requireCutover: false);
            if (!exactOsOwner && !verifiedDoneHandoff && !exactParallelOwner)
                return Inconsistent(queueId, q.Status, claim.AttemptId,
                    claim.Route, new[] { "Matching native batch/OS owner lease" },
                    "The exact OS execution owner is retained, but the shared migration lease is missing or disagrees with it. Preserve all claims and journals; reconcile VMware, ONTAP and Proxmox before any retry, removal or lease release.");
        }

        string[] required = claim.Route switch
        {
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows =>
                new[]
                {
                    NativeQcow2SourceOsContinuityGuard.ReceiptStep,
                    "NativeWindowsStaging",
                    "NativeWindowsPreparation",
                    NativeQcow2WindowsNativeCheckpointService.ShutdownIntentStep,
                    "NativeWindowsShutdown"
                },
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux =>
                new[]
                {
                    NativeQcow2SourceOsContinuityGuard.ReceiptStep,
                    "NativeLinuxPreparation",
                    "NativeLinuxShutdownIntent",
                    NativeQcow2LinuxGracefulShutdownService.ShutdownStartedStep,
                    "NativeLinuxShutdown"
                },
            _ => Array.Empty<string>()
        };

        // A READY or terminal-success state must have all corresponding
        // guest/source receipts. An earlier intermediate phase is not
        // expected to have later receipts and is always manual review.
        bool readyOrCompleted = q.Status is "AutomationNativeReady" or
            "AutomationNativeCutover" or "Done";
        var missing = new List<string>();
        foreach (var step in required)
        {
            var matches = receipts.Where(x => x.Step == step &&
                x.Level == "Info" && !string.IsNullOrWhiteSpace(x.DataJson))
                .ToArray();
            if (readyOrCompleted && matches.Length != 1)
                missing.Add(step);
            if (matches.Length > 1)
                missing.Add(step + " (duplicate)");
        }

        if (missing.Count != 0)
            return Inconsistent(queueId, q.Status, claim.AttemptId,
                claim.Route, missing,
                "Required unique guest preparation/shutdown evidence is missing or duplicated. No automatic recovery.");

        // A terminal queue label does not retire an independent cutover
        // slot. Even if every earlier journal agrees, this retained owner
        // is a database recovery blocker, not a completed ownership release.
        if (cutoverSlot is not null &&
            q.Status is "Done" or "Completed" or "Archived")
            return Inconsistent(queueId, q.Status, claim.AttemptId,
                claim.Route, new[] { "Verified retirement of native cutover slot" },
                "The queue is terminal but the exact native cutover slot remains owned. Retain the source/target conflict and require operator review of the completion journal, slot owner and VMware/ONTAP/Proxmox state before any release.");

        if (q.Status == "Done")
            return new Result(queueId, q.Status, claim.AttemptId,
                claim.Route, Classification.NativeCompletedPendingInfrastructureAudit,
                true, Array.Empty<string>(),
                "Queue marks the native attempt Done, but this database-only inspection DOES NOT validate ONTAP snapshot retention, QCOW2 publication, Proxmox boot or live guest health. Complete an independent infrastructure audit before closure.");

        var currentStatus = (q.Status ?? "").Trim();
        if (currentStatus.EndsWith("Failed", StringComparison.OrdinalIgnoreCase) ||
            currentStatus is "Canceled" or "Cancelled" or
                "AutomationCanceled" or "AutomationCancelled")
            return new Result(queueId, q.Status, claim.AttemptId,
                claim.Route, Classification.NativeFailedManualReview,
                true, Array.Empty<string>(),
                "Native attempt was interrupted, failed or canceled. Inspect VMware power, ONTAP recovery snapshots and clone jobs, the selected disk-format journal and Proxmox guest before removal or any new attempt. No automatic continuation is authorized.");

        return new Result(queueId, q.Status, claim.AttemptId,
            claim.Route, Classification.NativeInProgressManualReview,
            true, Array.Empty<string>(),
            "Native attempt has an intermediate state; treat as interrupted until an operator confirms recovery. Never auto-resume GuestPrep, cloning or source power.");
    }

    private static Result Inconsistent(
        int queueId, string? queueStatus,
        Guid? attemptId,
        NativeQcow2RouteSelectionPolicy.PlannedRoute? route,
        IReadOnlyList<string> missing, string reason) =>
        new(queueId, queueStatus, attemptId, route,
            Classification.InconsistentEvidenceManualReview, true,
            missing, reason);
}
