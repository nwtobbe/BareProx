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
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Dormant migration-only cutover-slot reservation. Not registered with the
/// dispatcher: reserving a slot neither starts nor authorizes an operation.
/// Future activation requires exact OS-owner handoff, terminal receipts,
/// distributed stop and supervised recovery across every migration route.
/// </summary>
public sealed class NativeMigrationCutoverReservationService
{
    private readonly IDbContextFactory<MigrationDbContext> _factory;

    public NativeMigrationCutoverReservationService(
        IDbContextFactory<MigrationDbContext> factory)
        => _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>
    /// Reserve one per-VM cutover slot under the ORIGINAL native batch.
    /// Retained claims consume capacity after a crash. Repeat requests fail
    /// closed, including those with the same attempt token (no automatic replay).
    /// The ownership reads, capacity count and insert share a SQLite transaction.
    /// </summary>
    public async Task<MigrationNativeCutoverLease> ReserveAsync(
        int queueItemId, Guid attemptToken, Guid batchRunLeaseToken,
        string batchOwner, string cutoverOwner, CancellationToken ct)
    {
        if (queueItemId <= 0 || attemptToken == Guid.Empty ||
            batchRunLeaseToken == Guid.Empty ||
            string.IsNullOrWhiteSpace(batchOwner) || batchOwner.Length > 128 ||
            string.IsNullOrWhiteSpace(cutoverOwner) || cutoverOwner.Length > 128 ||
            batchOwner.Any(char.IsControl) || cutoverOwner.Any(char.IsControl))
            throw new InvalidDataException(
                "Native cutover reservation requires exact queue, attempt, batch and owner identities.");

        await using var db = await _factory.CreateDbContextAsync(ct)
            .ConfigureAwait(false);
        if (!db.Database.IsSqlite())
            throw new InvalidOperationException(
                "Cutover reservations require the dedicated migration SQLite database.");

        await using var tx = await db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct)
            .ConfigureAwait(false);

        // The batch singleton excludes unrelated manual/legacy/native routes.
        // An OS handoff is not itself a fresh admission token.
        if (!await db.MigrationRunLeases.AsNoTracking().AnyAsync(
                x => x.Id == 1 && x.Token == batchRunLeaseToken &&
                     x.Mode == "NativeBatch" && x.Owner == batchOwner, ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "Native cutover slot requires the exact active batch owner.");

        var item = await db.MigrationQueueItems.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueItemId, ct)
            .ConfigureAwait(false);
        if (item is null || item.ClusterIdAtQueue is not int clusterId ||
            clusterId <= 0 || item.MigrationSelectionIdAtQueue is null ||
            item.VmId is not >= 100 || !item.NativeQcow2SelectedAtQueue ||
            item.NativeQcow2Override == false ||
            // The existing batch-to-OS handoff admits only the exact
            // untouched pending state. Do not broaden slot admission.
            item.Status != "AutomationPending" ||
            string.IsNullOrWhiteSpace(item.VmxPath) ||
            string.IsNullOrWhiteSpace(item.Uuid))
            throw new InvalidOperationException(
                "Cutover slot requires an unfinished native VM with pinned source and target.");

        // The original native claim pins the canonical BIOS UUID as well as
        // the exact VMX path and target VMID. A changed UUID is not the same
        // VMware VM, even when the path and destination are unchanged.
        var bios = NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid);
        if (bios.Length != 32 || bios.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidOperationException(
                "Cutover slot requires the original complete VMware BIOS UUID.");

        var attempt = await db.MigrationNativeAttemptLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueItemId, ct)
            .ConfigureAwait(false);
        if (attempt is null || attempt.Token != attemptToken ||
            attempt.Owner != batchOwner || attempt.State != "Reserved" ||
            attempt.TargetVmId != item.VmId ||
            attempt.SourceBiosUuid != bios ||
            !string.Equals(attempt.SourceVmxPath, item.VmxPath,
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Exact reserved VM attempt, VMware source or target has changed.");

        // A status reset must not erase an earlier failed readiness, operator
        // cancellation or irreversible route/clone/cleanup receipt. Keep the
        // exact queued identity for supervised recovery instead of reserving
        // a fresh cutover slot under a new apparent Pending label.
        if (await BareProx.Services.Migration.Recovery.MigrationRecoveryEvidence
                .QueueIdsRequiringRetention(db)
                .AnyAsync(id => id == queueItemId, ct).ConfigureAwait(false) ||
            await db.MigrationQueueLogs.AsNoTracking().AnyAsync(log =>
                log.ItemId == queueItemId &&
                (log.Step == "OperatorPendingCancel" ||
                 log.Step == "NativeFailure" ||
                 log.Step == "NativeReadiness"), ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "Native queue retains prior cancellation, failure or irreversible recovery evidence; cutover reservation refused.");

        // Until independently supervised native workers exist, an existing OS
        // execution lease is an uncertain handoff and blocks new reservation.
        if (await db.MigrationNativeExecutionLeases.AsNoTracking()
                .AnyAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "An OS execution owner is retained; cutover admission is blocked.");

        // Do not silently discard an orphaned source/target claim from counts.
        if (await db.MigrationNativeAttemptLeases.AsNoTracking().AnyAsync(
                lease => !db.MigrationQueueItems.Any(q =>
                    q.Id == lease.QueueItemId && q.ClusterIdAtQueue != null), ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "A native attempt has no valid queue cluster; supervised recovery is required.");

        // A retained cutover slot must still belong to the original batch
        // and exact pinned VM attempt. Do not silently omit orphaned or
        // mismatched cutover rows from the capacity count after a crash.
        if (await db.MigrationNativeCutoverLeases.AsNoTracking().AnyAsync(
                lease => lease.BatchRunLeaseToken != batchRunLeaseToken ||
                    !db.MigrationNativeAttemptLeases.Any(attemptOwner =>
                        attemptOwner.QueueItemId == lease.QueueItemId &&
                        attemptOwner.Token == lease.AttemptToken &&
                        attemptOwner.TargetVmId == lease.TargetVmId) ||
                    !db.MigrationQueueItems.Any(queued =>
                        queued.Id == lease.QueueItemId &&
                        queued.ClusterIdAtQueue == lease.ClusterId &&
                        queued.VmId == lease.TargetVmId), ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "A cutover slot has stale batch or VM ownership; supervised recovery is required.");

        var selection = await db.MigrationSelections.AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.Id == item.MigrationSelectionIdAtQueue &&
                     x.ClusterId == clusterId, ct)
            .ConfigureAwait(false);
        if (selection is null ||
            selection.MaxParallelMigrations is < 1 or > 8 ||
            selection.MaxParallelCutovers is < 1 or > 8)
            throw new InvalidOperationException(
                "Valid persisted per-cluster migration/cutover limits are required.");

        var stopTag = BareProx.Services.Migration.MigrationDistributedStopWatcher
            .LeaseTag(batchRunLeaseToken);
        var attemptTag = BareProx.Services.Migration.MigrationDistributedStopWatcher
            .NativeAttemptTag(attemptToken);
        if (await db.MigrationQueueLogs.AsNoTracking().AnyAsync(
                log => log.Step == BareProx.Services.Migration
                    .MigrationDistributedStopWatcher.RequestStep &&
                    log.DataJson == stopTag, ct).ConfigureAwait(false) ||
            await db.MigrationQueueLogs.AsNoTracking().AnyAsync(
                log => log.ItemId == queueItemId &&
                    log.Step == BareProx.Services.Migration
                        .MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
                    log.DataJson == attemptTag, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "Durable stop evidence prevents native cutover reservation.");

        // Count retained stage and cutover claims rather than active threads
        // or UI statuses. Capacity is scoped to the frozen target cluster.
        var reservedMigrations = await db.MigrationNativeAttemptLeases
            .AsNoTracking().CountAsync(lease =>
                db.MigrationQueueItems.Any(q =>
                    q.Id == lease.QueueItemId &&
                    q.ClusterIdAtQueue == clusterId), ct)
            .ConfigureAwait(false);
        var reservedCutovers = await db.MigrationNativeCutoverLeases
            .AsNoTracking().CountAsync(x => x.ClusterId == clusterId, ct)
            .ConfigureAwait(false);

        var capacity = NativeMigrationSlotCapacity.Calculate(
            selection.MaxParallelMigrations, selection.MaxParallelCutovers,
            reservedMigrations, reservedCutovers);
        if (!NativeMigrationSlotCapacity.CanReserveCutover(capacity) ||
            reservedCutovers >= reservedMigrations)
            throw new InvalidOperationException(
                "No available cutover slot or reserved native VM migration stage.");

        // Serialized count + insert and unique attempt/queue keys reject
        // racing writers. SQLite busy/conflict errors are NOT bypassed.
        if (await db.MigrationNativeCutoverLeases.AsNoTracking()
                .AnyAsync(x => x.QueueItemId == queueItemId ||
                               x.AttemptToken == attemptToken, ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "Cutover attempt is already reserved; automatic replay is forbidden.");

        var claim = new MigrationNativeCutoverLease
        {
            QueueItemId = queueItemId,
            AttemptToken = attemptToken,
            BatchRunLeaseToken = batchRunLeaseToken,
            Owner = cutoverOwner,
            ClusterId = clusterId,
            TargetVmId = item.VmId.Value,
            AcquiredUtc = DateTime.UtcNow
        };
        db.MigrationNativeCutoverLeases.Add(claim);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return claim;
    }
}
