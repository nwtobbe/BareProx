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
/// Dormant, append-only record of a read-only LIVE observation made AFTER an
/// exact native VM handback. This is NOT terminal completion certification.
/// Neither a clean report nor this record is permission to retire ownership,
/// delete an ONTAP snapshot, replay a worker or start another VM.
///
/// Caller must independently authenticate VMware/ONTAP/Proxmox and obtain an
/// Observation using NativeCutoverLiveInfrastructureInspector.InspectAsync.
/// This class never opens an infrastructure connection itself. Not registered
/// in the production worker/dispatcher or exposed as an HTTP endpoint.
/// </summary>
public sealed class NativeCutoverLiveObservationJournal
{
    public const string ReceiptStep = "NativeCutoverLiveObservation";
    private static readonly TimeSpan MaximumObservationAge = TimeSpan.FromSeconds(60);

    public sealed record Receipt(
        int QueueItemId,
        Guid AttemptToken,
        Guid BatchRunLeaseToken,
        string BatchOwner,
        string WorkerOwner,
        int TargetVmId,
        int ClusterId,
        DateTime ObservedAtUtc,
        DateTime RecordedAtUtc,
        bool SourceOffAndExactOntapSnapshotPresent,
        bool ProxmoxVmRunning,
        bool GuestVerifiedRemoteJournal,
        bool ProxmoxDiskPathsAndConfigurationMatch,
        bool FurtherWorkerAndOwnerVerificationRequired);

    private readonly IDbContextFactory<MigrationDbContext> _factory;

    public NativeCutoverLiveObservationJournal(
        IDbContextFactory<MigrationDbContext> factory)
        => _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>
    /// Record one exact and recent read-only external observation under a
    /// Serializable migration-only SQLite transaction. Any SQLite locking,
    /// concurrency or evidence mismatch fails closed; there is no retry.
    /// Never use this result as a TOCTOU-safe delete/release permit.
    /// </summary>
    public async Task<Receipt> RecordAsync(
        NativeCutoverLiveInfrastructureInspector.Observation observation,
        Guid batchToken,
        string batchOwner,
        string workerOwner,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var now = DateTime.UtcNow;
        if (observation.QueueItemId <= 0 ||
            observation.TargetVmId < 100 ||
            observation.AttemptToken == Guid.Empty ||
            batchToken == Guid.Empty ||
            string.IsNullOrWhiteSpace(batchOwner) ||
            string.IsNullOrWhiteSpace(workerOwner) ||
            batchOwner.Length > 128 || workerOwner.Length > 128 ||
            batchOwner.Any(char.IsControl) || workerOwner.Any(char.IsControl) ||
            !workerOwner.EndsWith(
                ":" + observation.AttemptToken.ToString("N"),
                StringComparison.Ordinal) ||
            observation.ObservedAtUtc.Kind != DateTimeKind.Utc ||
            observation.ObservedAtUtc > now ||
            now - observation.ObservedAtUtc > MaximumObservationAge)
            throw new InvalidDataException(
                "Native external observation is stale or lacks exact batch, worker and VM identity.");

        if (!observation.SourceOffAndExactOntapSnapshotPresent ||
            !observation.ProxmoxVmRunning ||
            !observation.GuestVerifiedRemoteJournal ||
            !observation.ProxmoxDiskPathsAndConfigurationMatch ||
            !observation.FurtherWorkerAndOwnerVerificationRequired ||
            observation.Problems is not { Count: 0 })
            throw new InvalidOperationException(
                "Only a fully consistent recent, non-authorizing native live observation may be journaled.");

        await using var db = await _factory.CreateDbContextAsync(ct)
            .ConfigureAwait(false);
        if (!db.Database.IsSqlite())
            throw new InvalidOperationException(
                "Native live observation journal requires dedicated migration SQLite.");

        await using var tx = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false);

        var slots = await db.MigrationNativeCutoverLeases.AsNoTracking()
            .OrderBy(x => x.QueueItemId).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (slots.Count != 1)
            throw new InvalidOperationException(
                "Live cutover observation requires exactly one retained cutover owner.");

        var slot = slots[0];
        if (slot.QueueItemId != observation.QueueItemId ||
            slot.AttemptToken != observation.AttemptToken ||
            slot.BatchRunLeaseToken != batchToken ||
            slot.Owner != workerOwner ||
            slot.TargetVmId != observation.TargetVmId ||
            slot.ClusterId <= 0)
            throw new InvalidOperationException(
                "Live observation and persistent cutover slot ownership disagree.");

        var queue = await db.MigrationQueueItems.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == slot.QueueItemId, ct)
            .ConfigureAwait(false);
        if (queue is null ||
            queue.Status != "Done" ||
            !queue.NativeQcow2SelectedAtQueue ||
            queue.NativeQcow2Override == false ||
            queue.OutputDiskModeAtQueue is not (null or 2) ||
            queue.VmId != slot.TargetVmId ||
            queue.ClusterIdAtQueue != slot.ClusterId ||
            queue.MigrationSelectionIdAtQueue is null ||
            string.IsNullOrWhiteSpace(queue.VmxPath) ||
            string.IsNullOrWhiteSpace(queue.Uuid))
            throw new InvalidOperationException(
                "Live observation does not match an exact completed native QCOW2 queue.");

        var claim = await db.MigrationNativeAttemptLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == slot.QueueItemId, ct)
            .ConfigureAwait(false);
        if (claim is null ||
            claim.Token != slot.AttemptToken ||
            claim.State != "Running" ||
            claim.Owner != batchOwner ||
            claim.TargetVmId != slot.TargetVmId ||
            claim.SourceVmxPath != queue.VmxPath ||
            claim.SourceBiosUuid !=
                NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid))
            throw new InvalidOperationException(
                "Live observation does not match the original VMware source and attempt claim.");

        var worker = await db.MigrationNativeExecutionLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == slot.QueueItemId, ct)
            .ConfigureAwait(false);
        if (worker is null ||
            worker.AttemptToken != slot.AttemptToken ||
            worker.RunLeaseToken != batchToken ||
            worker.WorkerOwner != workerOwner ||
            worker.Mode is not ("NativeWindows" or "NativeLinux"))
            throw new InvalidOperationException(
                "Live observation does not match the original OS execution owner.");

        if (!await db.MigrationRunLeases.AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.Token == batchToken &&
                x.Mode == "NativeBatch" && x.Owner == batchOwner, ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "Original global NativeBatch ownership was not restored.");

        // An observation MUST follow a unique exact-run database handback
        // witness. Do not permit a record created solely from queue Done.
        var saved = await db.MigrationQueueLogs.AsNoTracking()
            .Where(x => x.ItemId == slot.QueueItemId)
            .Select(x => new { x.Step, x.Level, x.Utc, x.DataJson })
            .ToListAsync(ct).ConfigureAwait(false);
        if (saved.Any(x => x.Step == ReceiptStep))
            throw new InvalidOperationException(
                "A live observation was already recorded for this queue; duplicate or replayed evidence is blocked.");

        var handbacks = saved.Where(x =>
            x.Step == NativeCutoverBatchHandbackJournal.ReceiptStep).ToArray();
        if (handbacks.Length != 1 ||
            handbacks[0].Level != "Info" ||
            string.IsNullOrWhiteSpace(handbacks[0].DataJson))
            throw new InvalidOperationException(
                "Original unique NativeBatch handback witness is absent.");

        NativeCutoverBatchHandbackJournal.Receipt? handback;
        try
        {
            handback = JsonSerializer.Deserialize<
                NativeCutoverBatchHandbackJournal.Receipt>(
                    handbacks[0].DataJson!);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                "NativeBatch handback witness JSON is invalid.", ex);
        }
        if (handback is null ||
            handback.QueueItemId != slot.QueueItemId ||
            handback.AttemptToken != slot.AttemptToken ||
            handback.BatchRunLeaseToken != batchToken ||
            handback.BatchOwner != batchOwner ||
            handback.WorkerOwner != workerOwner ||
            handback.TargetVmId != slot.TargetVmId ||
            handback.ClusterId != slot.ClusterId ||
            handback.RecordedUtc == default ||
            handback.RecordedUtc != handbacks[0].Utc ||
            handback.RecordedUtc > observation.ObservedAtUtc)
            throw new InvalidOperationException(
                "Read-only external observation was not made after the exact saved handback.");

        if (saved.Any(x => x.Step is
                MigrationDistributedStopWatcher.NativeAttemptRequestStep or
                "NativeFailure" or "OperatorPendingCancel" or
                NativeOntapSnapshotCleanupWorker.BlockedStep))
            throw new InvalidOperationException(
                "Durable VM cancellation, failure or cleanup-block evidence requires recovery.");

        var exactBatchStop = MigrationDistributedStopWatcher.LeaseTag(batchToken);
        if (await db.MigrationQueueLogs.AsNoTracking().AnyAsync(x =>
                x.Step == MigrationDistributedStopWatcher.RequestStep &&
                x.DataJson == exactBatchStop, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "Original batch has an outstanding durable stop request.");

        var receipt = new Receipt(
            slot.QueueItemId, slot.AttemptToken, batchToken,
            batchOwner, workerOwner, slot.TargetVmId, slot.ClusterId,
            observation.ObservedAtUtc, DateTime.UtcNow,
            observation.SourceOffAndExactOntapSnapshotPresent,
            observation.ProxmoxVmRunning,
            observation.GuestVerifiedRemoteJournal,
            observation.ProxmoxDiskPathsAndConfigurationMatch,
            true);

        db.MigrationQueueLogs.Add(new MigrationQueueLog
        {
            ItemId = slot.QueueItemId,
            ServerName = queue.Name,
            Utc = receipt.RecordedAtUtc,
            Level = "Info",
            Step = ReceiptStep,
            Message = "Non-authorizing read-only native infrastructure observation recorded; worker liveness, external terminal proof and exact cutover ownership retirement remain unverified.",
            DataJson = JsonSerializer.Serialize(receipt)
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return receipt;
    }
}
