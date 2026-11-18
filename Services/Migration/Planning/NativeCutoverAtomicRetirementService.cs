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
/// Dormant, exact-owner SQLite transaction for native cutover retirement.
/// This service is NOT registered with the active dispatcher.
///
/// The required TerminalProof has NO issuance path yet: its private
/// constructor prevents a caller from treating database receipts, queue Done,
/// a live observation or an operator boolean as external terminal proof.
/// A future independent verifier must be implemented, reviewed, compiled and
/// tested BEFORE its factory can issue a proof for this release method.
///
/// This service does not delete ONTAP snapshots, mutate Proxmox/VMware, remove
/// the global batch owner or touch backup/restore records.
/// </summary>
public sealed class NativeCutoverAtomicRetirementService
{
    public const string ReceiptStep = "NativeCutoverOwnershipRetired";

    /// <summary>
    /// Intentionally unissuable. No fake/empty terminal proof may be built
    /// from queue Done, DB handback or previously stored observations.
    /// Add a tightly scoped verified issuer only with independently proven
    /// source/target, clone completion, worker unwind and stop fencing.
    /// </summary>
    public sealed class TerminalProof
    {
        private TerminalProof() { }

        public int QueueItemId { get; private init; }
        public Guid AttemptToken { get; private init; }
        public Guid BatchToken { get; private init; }
        public string BatchOwner { get; private init; } = string.Empty;
        public string WorkerOwner { get; private init; } = string.Empty;
        public int TargetVmId { get; private init; }
        public int ClusterId { get; private init; }
        public DateTime VerifiedAtUtc { get; private init; }
    }

    public sealed record RetirementReceipt(
        int QueueItemId, Guid AttemptToken, Guid BatchToken,
        string BatchOwner, string WorkerOwner, int TargetVmId,
        int ClusterId, DateTime RetiredAtUtc);

    private readonly IDbContextFactory<MigrationDbContext> _factory;

    public NativeCutoverAtomicRetirementService(
        IDbContextFactory<MigrationDbContext> factory)
        => _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>
    /// Complete only the exact per-VM cutover/OS/attempt owner retirement.
    /// Everything, including the durable retirement receipt, is one SQLite
    /// Serializable transaction. Every DELETE is restricted by immutable
    /// queue, attempt, batch and owner identifiers, and exactly one row must
    /// be affected; otherwise disposal rolls back ALL changes.
    ///
    /// Deliberately inaccessible to running BareProx until an independently
    /// audited terminal proof issuer exists. A future issuer must verify all
    /// external state after the worker actually exits; it must never be
    /// synthesized from an old database observation.
    /// </summary>
    public async Task<RetirementReceipt> RetireAsync(
        TerminalProof proof, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(proof);
        var now = DateTime.UtcNow;
        if (proof.QueueItemId <= 0 ||
            proof.AttemptToken == Guid.Empty ||
            proof.BatchToken == Guid.Empty ||
            proof.TargetVmId < 100 || proof.ClusterId <= 0 ||
            string.IsNullOrWhiteSpace(proof.WorkerOwner) ||
            string.IsNullOrWhiteSpace(proof.BatchOwner) ||
            proof.WorkerOwner.Length > 128 ||
            proof.BatchOwner.Length > 128 ||
            proof.WorkerOwner.Any(char.IsControl) ||
            proof.BatchOwner.Any(char.IsControl) ||
            !proof.WorkerOwner.EndsWith(
                ":" + proof.AttemptToken.ToString("N"), StringComparison.Ordinal) ||
            proof.VerifiedAtUtc.Kind != DateTimeKind.Utc ||
            proof.VerifiedAtUtc > now ||
            now - proof.VerifiedAtUtc > TimeSpan.FromSeconds(60))
            throw new InvalidDataException(
                "Atomic retirement requires fresh independent exact-owner terminal certification.");

        await using var db = await _factory.CreateDbContextAsync(ct)
            .ConfigureAwait(false);
        if (!db.Database.IsSqlite())
            throw new InvalidOperationException(
                "Native retirement is restricted to dedicated migration SQLite.");

        await using var tx = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false);

        var slot = await db.MigrationNativeCutoverLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == proof.QueueItemId, ct)
            .ConfigureAwait(false);
        if (slot is null ||
            slot.AttemptToken != proof.AttemptToken ||
            slot.BatchRunLeaseToken != proof.BatchToken ||
            slot.Owner != proof.WorkerOwner ||
            slot.TargetVmId != proof.TargetVmId ||
            slot.ClusterId != proof.ClusterId)
            throw new InvalidOperationException(
                "Exact durable cutover slot was lost or changed before retirement.");

        var queue = await db.MigrationQueueItems.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == proof.QueueItemId, ct)
            .ConfigureAwait(false);
        if (queue is null || queue.Status != "Done" ||
            !queue.NativeQcow2SelectedAtQueue ||
            queue.NativeQcow2Override == false ||
            queue.OutputDiskModeAtQueue is not (null or 2) ||
            queue.ClusterIdAtQueue != proof.ClusterId ||
            queue.VmId != proof.TargetVmId ||
            queue.MigrationSelectionIdAtQueue is null ||
            string.IsNullOrWhiteSpace(queue.Uuid) ||
            string.IsNullOrWhiteSpace(queue.VmxPath))
            throw new InvalidOperationException(
                "Native queue is not an unchanged completed QCOW2 migration.");

        var attempt = await db.MigrationNativeAttemptLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == proof.QueueItemId, ct)
            .ConfigureAwait(false);
        if (attempt is null || attempt.Token != proof.AttemptToken ||
            attempt.Owner != proof.BatchOwner ||
            attempt.State != "Running" ||
            attempt.TargetVmId != proof.TargetVmId ||
            attempt.SourceVmxPath != queue.VmxPath ||
            attempt.SourceBiosUuid !=
                NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid))
            throw new InvalidOperationException(
                "Exact VMware source/target attempt ownership changed before retirement.");

        var execution = await db.MigrationNativeExecutionLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == proof.QueueItemId, ct)
            .ConfigureAwait(false);
        if (execution is null ||
            execution.AttemptToken != proof.AttemptToken ||
            execution.RunLeaseToken != proof.BatchToken ||
            execution.WorkerOwner != proof.WorkerOwner ||
            execution.Mode is not ("NativeWindows" or "NativeLinux"))
            throw new InvalidOperationException(
                "Exact OS worker execution ownership changed before retirement.");

        if (!await db.MigrationRunLeases.AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.Token == proof.BatchToken &&
                x.Mode == "NativeBatch" && x.Owner == proof.BatchOwner, ct)
            .ConfigureAwait(false))
            throw new InvalidOperationException(
                "Original NativeBatch singleton ownership has not been restored.");

        // Never release this VM when any other retained cutover slot has a
        // colliding VMware source or destination VMID. Do not infer safety
        // from a terminal label on the other queued job.
        if (await db.MigrationNativeAttemptLeases.AsNoTracking()
                .AnyAsync(x => x.QueueItemId != proof.QueueItemId &&
                    (x.SourceBiosUuid == attempt.SourceBiosUuid ||
                     x.SourceVmxPath == attempt.SourceVmxPath ||
                     x.TargetVmId == proof.TargetVmId), ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "A different retained attempt conflicts with the VMware source or target.");

        // Other reservations can be valid in a future parallel batch only
        // when each has an exact retained source/target attempt and queued
        // target identity. Never retire this VM while an orphan, wrong-batch
        // or colliding durable slot might own its source or destination.
        if (await db.MigrationNativeCutoverLeases.AsNoTracking()
                .AnyAsync(x => x.QueueItemId != proof.QueueItemId &&
                    (x.TargetVmId == proof.TargetVmId ||
                     x.BatchRunLeaseToken != proof.BatchToken ||
                     !db.MigrationNativeAttemptLeases.Any(a =>
                         a.QueueItemId == x.QueueItemId &&
                         a.Token == x.AttemptToken &&
                         a.TargetVmId == x.TargetVmId) ||
                     !db.MigrationQueueItems.Any(q =>
                         q.Id == x.QueueItemId &&
                         q.ClusterIdAtQueue == x.ClusterId &&
                         q.VmId == x.TargetVmId)), ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "Unresolved or conflicting independent native cutover ownership prevents retirement.");

        var localLogs = await db.MigrationQueueLogs.AsNoTracking()
            .Where(x => x.ItemId == proof.QueueItemId)
            .Select(x => new { x.Step, x.Level, x.Utc, x.DataJson })
            .ToListAsync(ct).ConfigureAwait(false);

        if (localLogs.Any(x =>
                x.Step is MigrationDistributedStopWatcher.NativeAttemptRequestStep or
                    "NativeFailure" or "OperatorPendingCancel" or
                    NativeOntapSnapshotCleanupWorker.BlockedStep or
                    ReceiptStep))
            throw new InvalidOperationException(
                "Stop/failure/cleanup/retirement evidence prevents release.");

        var batchStopTag = MigrationDistributedStopWatcher.LeaseTag(
            proof.BatchToken);
        if (await db.MigrationQueueLogs.AsNoTracking()
                .AnyAsync(x =>
                    x.Step == MigrationDistributedStopWatcher.RequestStep &&
                    x.DataJson == batchStopTag, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "The original batch has a durable stop request.");

        // Historical logs are kept. A future live issuer MUST have checked
        // the same original immutable route and all-disk/clone evidence.
        // Revalidate proof freshness after obtaining the SQLite write owner:
        // waiting for a busy database must never turn a stale certification
        // into an authorized retirement.
        var transactionNow = DateTime.UtcNow;
        if (proof.VerifiedAtUtc > transactionNow ||
            transactionNow - proof.VerifiedAtUtc > TimeSpan.FromSeconds(60))
            throw new InvalidOperationException(
                "Independent terminal certification expired while waiting for SQLite ownership.");

        // The atomic DELETE transaction must not rely on a previous read-only
        // inspector: the original immutable route and QCOW2 cleanup receipts
        // can have changed or been duplicated since that inspection.
        var routes = localLogs.Where(x =>
            x.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep).ToArray();
        if (routes.Length != 1 || routes[0].Level != "Info" ||
            string.IsNullOrWhiteSpace(routes[0].DataJson))
            throw new InvalidOperationException(
                "Unique successful immutable native route evidence is required.");

        NativeQcow2ExclusiveQueueReservationService.Reservation? route;
        try
        {
            route = JsonSerializer.Deserialize<
                NativeQcow2ExclusiveQueueReservationService.Reservation>(routes[0].DataJson!);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Immutable native route evidence is malformed.", ex);
        }
        if (route is null || route.QueueId != proof.QueueItemId ||
            route.AttemptId != proof.AttemptToken ||
            route.Route != (execution.Mode == "NativeWindows"
                ? NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows
                : NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux))
            throw new InvalidOperationException(
                "Immutable native route disagrees with the exact OS worker.");

        var cleanupPending = localLogs.Where(x =>
            x.Step == NativeOntapSnapshotCleanupWorker.PendingStep).ToArray();
        var cleanupReady = localLogs.Where(x =>
            x.Step == NativeOntapSnapshotCleanupWorker.Qcow2ReadyStep).ToArray();
        if (cleanupPending.Length != 1 || cleanupReady.Length != 1 ||
            cleanupPending[0].Level != "Info" || cleanupReady[0].Level != "Info" ||
            string.IsNullOrWhiteSpace(cleanupPending[0].DataJson) ||
            cleanupPending[0].DataJson != cleanupReady[0].DataJson ||
            cleanupPending[0].Utc > cleanupReady[0].Utc ||
            cleanupReady[0].Utc > proof.VerifiedAtUtc)
            throw new InvalidOperationException(
                "Exact QCOW2 cleanup evidence is missing, duplicated, unordered or changed.");

        var handbacks = localLogs.Where(x =>
            x.Step == NativeCutoverBatchHandbackJournal.ReceiptStep).ToArray();
        var observations = localLogs.Where(x =>
            x.Step == NativeCutoverLiveObservationJournal.ReceiptStep).ToArray();
        if (handbacks.Length != 1 || observations.Length != 1 ||
            handbacks[0].Level != "Info" || observations[0].Level != "Info" ||
            string.IsNullOrWhiteSpace(handbacks[0].DataJson) ||
            string.IsNullOrWhiteSpace(observations[0].DataJson))
            throw new InvalidOperationException(
                "Unique positive handback and live observation receipts are required.");

        NativeCutoverBatchHandbackJournal.Receipt? handback;
        NativeCutoverLiveObservationJournal.Receipt? observed;
        try
        {
            handback = JsonSerializer.Deserialize<
                NativeCutoverBatchHandbackJournal.Receipt>(handbacks[0].DataJson!);
            observed = JsonSerializer.Deserialize<
                NativeCutoverLiveObservationJournal.Receipt>(observations[0].DataJson!);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                "A retained native completion evidence receipt is malformed.", ex);
        }

        if (handback is null ||
            handback.QueueItemId != proof.QueueItemId ||
            handback.AttemptToken != proof.AttemptToken ||
            handback.BatchRunLeaseToken != proof.BatchToken ||
            handback.BatchOwner != proof.BatchOwner ||
            handback.WorkerOwner != proof.WorkerOwner ||
            handback.TargetVmId != proof.TargetVmId ||
            handback.ClusterId != proof.ClusterId ||
            handback.RecordedUtc != handbacks[0].Utc ||
            observed is null ||
            observed.QueueItemId != proof.QueueItemId ||
            observed.AttemptToken != proof.AttemptToken ||
            observed.BatchRunLeaseToken != proof.BatchToken ||
            observed.BatchOwner != proof.BatchOwner ||
            observed.WorkerOwner != proof.WorkerOwner ||
            observed.TargetVmId != proof.TargetVmId ||
            observed.ClusterId != proof.ClusterId ||
            observed.RecordedAtUtc != observations[0].Utc ||
            observed.ObservedAtUtc.Kind != DateTimeKind.Utc ||
            observed.RecordedAtUtc.Kind != DateTimeKind.Utc ||
            handback.RecordedUtc.Kind != DateTimeKind.Utc ||
            observed.ObservedAtUtc < handback.RecordedUtc ||
            observed.RecordedAtUtc < observed.ObservedAtUtc ||
            observed.ObservedAtUtc > proof.VerifiedAtUtc ||
            observed.RecordedAtUtc > proof.VerifiedAtUtc ||
            proof.VerifiedAtUtc - observed.ObservedAtUtc > TimeSpan.FromSeconds(60) ||
            !observed.SourceOffAndExactOntapSnapshotPresent ||
            !observed.ProxmoxVmRunning ||
            !observed.GuestVerifiedRemoteJournal ||
            !observed.ProxmoxDiskPathsAndConfigurationMatch ||
            !observed.FurtherWorkerAndOwnerVerificationRequired)
            throw new InvalidOperationException(
                "Saved database/live observation chain does not match the certified original VM ownership.");

        var receipt = new RetirementReceipt(
            proof.QueueItemId, proof.AttemptToken, proof.BatchToken,
            proof.BatchOwner, proof.WorkerOwner,
            proof.TargetVmId, proof.ClusterId, DateTime.UtcNow);

        // A crash anywhere before CommitAsync retains all exact owners:
        // receipt + three guarded DELETEs live in the same SQLite tx.
        db.MigrationQueueLogs.Add(new MigrationQueueLog
        {
            ItemId = proof.QueueItemId,
            ServerName = queue.Name,
            Utc = receipt.RetiredAtUtc,
            Step = ReceiptStep,
            Level = "Info",
            Message = "Independently certified native cutover ownership retired atomically; batch singleton and recovery journals retained.",
            DataJson = JsonSerializer.Serialize(receipt)
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var releasedExecution = await db.MigrationNativeExecutionLeases
            .Where(x => x.QueueItemId == proof.QueueItemId &&
                x.AttemptToken == proof.AttemptToken &&
                x.RunLeaseToken == proof.BatchToken &&
                x.WorkerOwner == proof.WorkerOwner &&
                (x.Mode == "NativeWindows" || x.Mode == "NativeLinux"))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        if (releasedExecution != 1)
            throw new InvalidOperationException(
                "OS execution ownership changed during atomic retirement.");

        var retiredSlot = await db.MigrationNativeCutoverLeases
            .Where(x => x.QueueItemId == proof.QueueItemId &&
                x.AttemptToken == proof.AttemptToken &&
                x.BatchRunLeaseToken == proof.BatchToken &&
                x.Owner == proof.WorkerOwner &&
                x.ClusterId == proof.ClusterId &&
                x.TargetVmId == proof.TargetVmId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        if (retiredSlot != 1)
            throw new InvalidOperationException(
                "Exact cutover slot changed during atomic retirement.");

        var retiredAttempt = await db.MigrationNativeAttemptLeases
            .Where(x => x.QueueItemId == proof.QueueItemId &&
                x.Token == proof.AttemptToken &&
                x.Owner == proof.BatchOwner &&
                x.State == "Running" &&
                x.SourceBiosUuid == attempt.SourceBiosUuid &&
                x.SourceVmxPath == attempt.SourceVmxPath &&
                x.TargetVmId == proof.TargetVmId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        if (retiredAttempt != 1)
            throw new InvalidOperationException(
                "VMware source/target attempt changed during atomic retirement.");

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return receipt;
    }
}
