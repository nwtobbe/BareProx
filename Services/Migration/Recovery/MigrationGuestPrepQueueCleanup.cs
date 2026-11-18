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

using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

/// <summary>
/// Explicit Guest Prep retention boundary after an approved queue deletion.
/// Call inside the SAME transaction as removal, after its ownership/cleanup
/// checks and physical queue DELETE. Ordinary SaveChanges stays append-only.
/// </summary>
internal static class MigrationGuestPrepQueueCleanup
{
    internal static async Task DeleteOrphansAfterQueueRemovalAsync(
        DbContext db, IReadOnlyCollection<int> removedQueueIds, CancellationToken ct)
    {
        // Historical MainDB/SQL Server routes have no Guest Prep feature tables.
        if (db is not MigrationDbContext) return;
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "Guest Prep cleanup requires the queue removal transaction.");

        var removedIds = removedQueueIds.Distinct().ToArray();
        if (await db.Set<MigrationQueueItem>().AnyAsync(x => removedIds.Contains(x.Id), ct))
            throw new InvalidOperationException(
                "Guest Prep cleanup must follow physical queue removal.");

        // Include old leftovers as well as the just-deleted jobs. A queue row
        // (including archived history) OR any retained per-VM owner protects
        // its entire plan/result history. Never infer release from its status.
        var retainedIds = db.Set<MigrationQueueItem>().Select(x => x.Id)
            .Union(db.Set<MigrationNativeAttemptLease>().Select(x => x.QueueItemId))
            .Union(db.Set<MigrationNativeExecutionLease>().Select(x => x.QueueItemId))
            .Union(db.Set<MigrationNativeCutoverLease>().Select(x => x.QueueItemId));

        // A global owner may still be using an older missing queue record.
        // Sweep historical orphans only while no batch owner remains; exact
        // jobs approved for deletion can be cleaned beside unrelated workers.
        var orphanedPlanIds = db.Set<MigrationGuestPrepPlanRevision>()
            .Where(plan => !retainedIds.Contains(plan.QueueItemId) &&
                (removedIds.Contains(plan.QueueItemId) ||
                 !db.Set<MigrationRunLease>().Any()))
            .Select(plan => plan.QueueItemId);

        // Restrictive feature-to-feature foreign keys require children first.
        // These explicit deletes intentionally bypass the normal append-only
        // entity guard ONLY after the queue removal safety boundary.
        await db.Set<MigrationGuestPrepOperationResult>()
            .Where(x => orphanedPlanIds.Contains(x.QueueItemId)).ExecuteDeleteAsync(ct);
        await db.Set<MigrationGuestPrepPlanPrecondition>()
            .Where(x => orphanedPlanIds.Contains(x.QueueItemId)).ExecuteDeleteAsync(ct);
        await db.Set<MigrationGuestPrepPlanOperation>()
            .Where(x => orphanedPlanIds.Contains(x.QueueItemId)).ExecuteDeleteAsync(ct);
        await db.Set<MigrationGuestPrepPlanHead>()
            .Where(x => orphanedPlanIds.Contains(x.QueueItemId)).ExecuteDeleteAsync(ct);
        await db.Set<MigrationGuestPrepPlanRevision>()
            .Where(x => orphanedPlanIds.Contains(x.QueueItemId)).ExecuteDeleteAsync(ct);

        var now = DateTime.UtcNow;
        // Inventory/session records can be shared by historical revisions.
        // Keep every referenced run, valid unused proof and in-flight discovery.
        // Consumed proofs cannot be reused; expired/revoked proofs are invalid.
        var unusedRuns = db.Set<MigrationGuestDiscoveryRun>()
            .Where(run => run.Status != "Running" &&
                !db.Set<MigrationGuestPrepPlanRevision>()
                    .Any(plan => plan.DiscoveryRunId == run.Id) &&
                db.Set<MigrationGuestVerificationSession>().Any(session =>
                    session.ProofHash == run.SessionHash &&
                    (session.ConsumedUtc != null || session.RevokedUtc != null ||
                     session.ExpiresUtc <= now)))
            .Select(run => run.Id);
        await db.Set<MigrationGuestDiscoveryFact>()
            .Where(x => unusedRuns.Contains(x.RunId)).ExecuteDeleteAsync(ct);
        await db.Set<MigrationGuestDiscoverySection>()
            .Where(x => unusedRuns.Contains(x.RunId)).ExecuteDeleteAsync(ct);
        await db.Set<MigrationGuestDiscoveryRun>()
            .Where(x => unusedRuns.Contains(x.Id)).ExecuteDeleteAsync(ct);

        // Windows verification may have no discovery run at all. There is
        // deliberately no guessed VM/user-to-queue association: remove only
        // invalid or already-consumed proofs with no remaining run reference.
        await db.Set<MigrationGuestVerificationSession>()
            .Where(session =>
                (session.ConsumedUtc != null || session.RevokedUtc != null ||
                 session.ExpiresUtc <= now) &&
                !db.Set<MigrationGuestDiscoveryRun>()
                    .Any(run => run.SessionHash == session.ProofHash))
            .ExecuteDeleteAsync(ct);
        // MigrationGuestPrepFeatureVersions is database-wide schema metadata,
        // not job data. Migration logs remain available for reports/recovery.
    }
}
