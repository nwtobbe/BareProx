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
using System.Data;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Dormant, read-only preflight for retirement of a durable native cutover
/// reservation. There is deliberately NO Delete, release or "approved"
/// operation: DB receipts cannot prove that VMware, ONTAP or Proxmox has
/// completed outstanding work. Not registered with the dispatcher/UI.
/// </summary>
public sealed class NativeMigrationCutoverRetirementInspector
{
    public sealed record Evidence(
        int QueueItemId,
        bool DatabaseEvidenceConsistent,
        bool IndependentInfrastructureAuditRequired,
        IReadOnlyList<string> Blockers);

    private readonly IDbContextFactory<MigrationDbContext> _factory;

    public NativeMigrationCutoverRetirementInspector(
        IDbContextFactory<MigrationDbContext> factory)
        => _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>
    /// Read the exact queue/slot/attempt/OS/batch ownership and durable
    /// journals under one SQLite snapshot. The result may be stale as soon as
    /// the transaction ends and MUST NEVER serve as a later DELETE permit.
    /// Any eventual retirement must repeat its predicates in the SAME
    /// transaction as deletion and require independently verified completion.
    /// </summary>
    public async Task<Evidence> InspectAsync(
        int queueItemId, Guid attemptToken, Guid batchToken,
        string cutoverWorkerOwner, CancellationToken ct)
    {
        if (queueItemId <= 0 || attemptToken == Guid.Empty ||
            batchToken == Guid.Empty ||
            string.IsNullOrWhiteSpace(cutoverWorkerOwner) ||
            cutoverWorkerOwner.Length > 128 ||
            cutoverWorkerOwner.Any(char.IsControl))
            throw new InvalidDataException(
                "Cutover retirement preflight requires the exact queue, attempt, batch and worker owner.");

        await using var db = await _factory.CreateDbContextAsync(ct)
            .ConfigureAwait(false);
        if (!db.Database.IsSqlite())
            throw new InvalidOperationException(
                "Cutover retirement preflight requires the dedicated migration SQLite store.");

        await using var tx = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false);

        var blockers = new List<string>();
        // The dormant handback writer requires one and only one retained
        // cutover slot. Retirement inspection must not imply consistency
        // when another VM's unresolved cutover still occupies this batch.
        var retainedSlotCount = await db.MigrationNativeCutoverLeases
            .AsNoTracking().OrderBy(x => x.QueueItemId).Take(2).CountAsync(ct).ConfigureAwait(false);
        if (retainedSlotCount != 1)
            blockers.Add("Independent cutover ownership is not exclusive; unresolved additional slots require recovery.");

        var slot = await db.MigrationNativeCutoverLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueItemId, ct)
            .ConfigureAwait(false);
        if (slot is null)
        {
            blockers.Add("The exact durable native cutover slot is absent. No retirement is permitted.");
            return new Evidence(queueItemId, false, true, blockers);
        }

        if (slot.AttemptToken != attemptToken ||
            slot.BatchRunLeaseToken != batchToken ||
            slot.Owner != cutoverWorkerOwner ||
            !cutoverWorkerOwner.EndsWith(
                ":" + attemptToken.ToString("N"), StringComparison.Ordinal) ||
            slot.ClusterId <= 0 || slot.TargetVmId < 100)
            blockers.Add("The retained cutover slot does not match the requested exact worker, attempt, batch and target.");

        var queue = await db.MigrationQueueItems.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueItemId, ct)
            .ConfigureAwait(false);
        if (queue is null)
        {
            blockers.Add("The pinned migration queue row is missing.");
        }
        else
        {
            if (queue.Status != "Done")
                blockers.Add("The native queue is not in its completed Done state.");
            if (!queue.NativeQcow2SelectedAtQueue ||
                queue.NativeQcow2Override == false ||
                queue.OutputDiskModeAtQueue is not (null or 2) ||
                queue.VmId != slot.TargetVmId ||
                queue.ClusterIdAtQueue != slot.ClusterId ||
                queue.MigrationSelectionIdAtQueue is null ||
                string.IsNullOrWhiteSpace(queue.VmxPath) ||
                string.IsNullOrWhiteSpace(queue.Uuid))
                blockers.Add("The queued native source, cluster, selection or target differs from the cutover slot.");
        }

        var attempt = await db.MigrationNativeAttemptLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueItemId, ct)
            .ConfigureAwait(false);
        if (attempt is null)
        {
            blockers.Add("The original native source/target attempt lease is missing.");
        }
        else
        {
            if (attempt.Token != attemptToken ||
                attempt.State != "Running" ||
                attempt.TargetVmId != slot.TargetVmId ||
                string.IsNullOrWhiteSpace(attempt.Owner) ||
                queue is not null &&
                (attempt.SourceVmxPath != queue.VmxPath ||
                 attempt.SourceBiosUuid !=
                    NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid)))
                blockers.Add("The original running native attempt does not match the pinned VMware source and target.");
        }

        var execution = await db.MigrationNativeExecutionLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueItemId, ct)
            .ConfigureAwait(false);
        if (execution is null)
        {
            blockers.Add("The exact native OS execution lease is missing.");
        }
        else if (execution.AttemptToken != attemptToken ||
                 execution.RunLeaseToken != batchToken ||
                 execution.WorkerOwner != cutoverWorkerOwner ||
                 execution.Mode is not ("NativeWindows" or "NativeLinux"))
        {
            blockers.Add("The native OS execution lease does not match the original attempt, batch and worker.");
        }

        var global = await db.MigrationRunLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct)
            .ConfigureAwait(false);
        // Only the original batch owner may hold the singleton lease after
        // a verified Done handback. A still-active OS owner is NOT a
        // retirement milestone, even if its token and worker match.
        if (global is null || global.Token != batchToken ||
            attempt is null || global.Mode != "NativeBatch" ||
            global.Owner != attempt.Owner)
            blockers.Add("The exact global NativeBatch owner was not restored after the OS worker.");

        var logs = await db.MigrationQueueLogs.AsNoTracking()
            .Where(x => x.ItemId == queueItemId)
            .Select(x => new { x.Step, x.Level, x.Utc, x.DataJson })
            .ToListAsync(ct).ConfigureAwait(false);

        // The append-only handback witness records only the exact
        // database owner transition and the saved guest/clone journals.
        // It is NOT a certificate that external resources are quiescent.
        // An absent, duplicate, malformed or wrong-run witness blocks any
        // possible future retirement even when the current queue says Done.
        var handbacks = logs.Where(x =>
            x.Step == NativeCutoverBatchHandbackJournal.ReceiptStep).ToArray();
        if (handbacks.Length != 1 || handbacks[0].Level != "Info" ||
            string.IsNullOrWhiteSpace(handbacks[0].DataJson))
        {
            blockers.Add("A unique successful original batch handback witness is missing.");
        }
        else
        {
            try
            {
                var handback = JsonSerializer.Deserialize<
                    NativeCutoverBatchHandbackJournal.Receipt>(
                        handbacks[0].DataJson!);
                if (handback is null ||
                    handback.QueueItemId != queueItemId ||
                    handback.AttemptToken != attemptToken ||
                    handback.BatchRunLeaseToken != batchToken ||
                    handback.WorkerOwner != cutoverWorkerOwner ||
                    handback.ClusterId != slot.ClusterId ||
                    handback.TargetVmId != slot.TargetVmId ||
                    handback.RecordedUtc == default ||
                    attempt is null ||
                    handback.BatchOwner != attempt.Owner)
                    blockers.Add("The saved batch handback witness disagrees with the original ownership.");
            }
            catch (JsonException)
            {
                blockers.Add("The saved batch handback witness cannot be decoded.");
            }
        }

        // This is a saved OBSERVATION, not an infrastructure terminal
        // certificate. It proves neither continued VMware source shutdown
        // nor that the OS worker exited and all ONTAP clone tasks stopped.
        // Future slot retirement must repeat live/ownership/stop checks in
        // the same transaction that conditionally deletes exact owner rows.
        var liveObservations = logs.Where(x =>
            x.Step == NativeCutoverLiveObservationJournal.ReceiptStep).ToArray();
        if (liveObservations.Length != 1 ||
            liveObservations[0].Level != "Info" ||
            string.IsNullOrWhiteSpace(liveObservations[0].DataJson))
        {
            blockers.Add("A unique successful current-attempt live infrastructure observation receipt is missing.");
        }
        else
        {
            try
            {
                var observed = JsonSerializer.Deserialize<
                    NativeCutoverLiveObservationJournal.Receipt>(
                        liveObservations[0].DataJson!);
                if (observed is null ||
                    observed.QueueItemId != queueItemId ||
                    observed.AttemptToken != attemptToken ||
                    observed.BatchRunLeaseToken != batchToken ||
                    observed.WorkerOwner != cutoverWorkerOwner ||
                    observed.ClusterId != slot.ClusterId ||
                    observed.TargetVmId != slot.TargetVmId ||
                    observed.RecordedAtUtc != liveObservations[0].Utc ||
                    observed.RecordedAtUtc == default ||
                    observed.ObservedAtUtc == default ||
                    observed.ObservedAtUtc.Kind != DateTimeKind.Utc ||
                    observed.RecordedAtUtc < observed.ObservedAtUtc ||
                    observed.RecordedAtUtc - observed.ObservedAtUtc > TimeSpan.FromSeconds(60) ||
                    !observed.SourceOffAndExactOntapSnapshotPresent ||
                    !observed.ProxmoxVmRunning ||
                    !observed.GuestVerifiedRemoteJournal ||
                    !observed.ProxmoxDiskPathsAndConfigurationMatch ||
                    !observed.FurtherWorkerAndOwnerVerificationRequired ||
                    attempt is null ||
                    observed.BatchOwner != attempt.Owner)
                    blockers.Add("The saved live infrastructure observation is stale, inconsistent, incomplete or belongs to a different owner.");
            }
            catch (JsonException)
            {
                blockers.Add("The saved native live infrastructure observation cannot be decoded.");
            }
        }

        var routes = logs.Where(x =>
            x.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep)
            .ToArray();
        if (routes.Length != 1 ||
            routes[0].Level != "Info" ||
            string.IsNullOrWhiteSpace(routes[0].DataJson))
        {
            blockers.Add("A unique successful native route reservation receipt is missing.");
        }
        else
        {
            try
            {
                var route = JsonSerializer.Deserialize<
                    NativeQcow2ExclusiveQueueReservationService.Reservation>(
                        routes[0].DataJson!);
                if (route is null || route.QueueId != queueItemId ||
                    route.AttemptId != attemptToken ||
                    !(route.Route is
                        NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows or
                        NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux) ||
                    execution is not null &&
                    route.Route != (execution.Mode == "NativeWindows"
                        ? NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows
                        : NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux))
                    blockers.Add("The immutable native route receipt disagrees with the attempt or OS owner.");
            }
            catch (JsonException)
            {
                blockers.Add("The native route reservation receipt cannot be decoded.");
            }
        }

        // A guest-verification checkpoint is the prerequisite for a
        // QCOW2 cleanup journal, NOT proof that the final ONTAP snapshot has
        // been removed, source workers ended or all disk I/O is finished.
        if (queue is not null &&
            (queue.OutputDiskModeAtQueue is null or 2))
        {
            var pending = logs.Where(x =>
                x.Step == NativeOntapSnapshotCleanupWorker.PendingStep).ToArray();
            var ready = logs.Where(x =>
                x.Step == NativeOntapSnapshotCleanupWorker.Qcow2ReadyStep).ToArray();
            if (pending.Length != 1 || ready.Length != 1 ||
                pending[0].Level != "Info" || ready[0].Level != "Info" ||
                string.IsNullOrWhiteSpace(pending[0].DataJson) ||
                pending[0].DataJson != ready[0].DataJson)
                blockers.Add("The exact native QCOW2 guest verification and cleanup receipts are absent or inconsistent.");
        }

        // A stale or malformed stop request for this queue is evidence too,
        // regardless of whether its tag matches the current attempt.
        if (logs.Any(x =>
                x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep))
            blockers.Add("A durable native VM stop request is retained.");

        var batchStopTag = MigrationDistributedStopWatcher.LeaseTag(batchToken);
        if (await db.MigrationQueueLogs.AsNoTracking().AnyAsync(
                x => x.Step == MigrationDistributedStopWatcher.RequestStep &&
                     x.DataJson == batchStopTag, ct).ConfigureAwait(false))
            blockers.Add("A durable exact-batch stop request is retained.");

        if (logs.Any(x => x.Step is "NativeFailure" or
                "OperatorPendingCancel" or "OntapSnapshotCleanupBlocked"))
            blockers.Add("Native failure, cancellation or blocked cleanup evidence remains.");

        // Even a consistent database snapshot is NOT permission to retire:
        // a separate, verified terminal journal plus live source/target,
        // snapshot and worker checks must precede a future atomic DELETE.
        return new Evidence(
            queueItemId, blockers.Count == 0, true, blockers);
    }
}
