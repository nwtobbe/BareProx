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
using BareProx.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Background
{
    /// <summary>
    /// DB-only housekeeping: orphan purges and old/stuck job pruning.
    /// NetApp snapshot retention & presence checks are enforced by CollectionService.
    /// Snapshot tracking is stored in the Query DB.
    /// </summary>
    public sealed class JanitorService : BackgroundService
    {
        private readonly IDbFactory _dbf;
        private readonly IQueryDbFactory _qdbf;
        private readonly ILogger<JanitorService> _logger;
        private readonly IServiceScopeFactory _scopeFactory;

        private static readonly TimeSpan Cadence = TimeSpan.FromMinutes(5);

        public JanitorService(
            IDbFactory dbf,
            IQueryDbFactory qdbf,
            ILogger<JanitorService> logger,
            IServiceScopeFactory scopeFactory)
        {
            _dbf = dbf;
            _qdbf = qdbf;
            _logger = logger;
            _scopeFactory = scopeFactory;
        }

        private static readonly TimeSpan WarmupMaxWait = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan WarmupPoll = TimeSpan.FromSeconds(10);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // --- Warm-up: avoid pruning before CollectionService seeds tracker after fresh boot/DB move ---
            var warmupMaxWait = TimeSpan.FromMinutes(3);
            var warmupPoll = TimeSpan.FromSeconds(10);

            try
            {
                await using var main = await _dbf.CreateAsync(stoppingToken);
                await using var qdb = await _qdbf.CreateAsync(stoppingToken);

                bool trackerEmpty = !await qdb.NetappSnapshots.AnyAsync(stoppingToken);

                // Only bother warming up if there's anything historical that we might prune
                bool hasAnythingToPrune =
                    await main.BackupRecords.AnyAsync(stoppingToken) ||
                    await main.Jobs.AnyAsync(stoppingToken);

                if (trackerEmpty && hasAnythingToPrune)
                {
                    _logger.LogInformation("Janitor: snapshot tracker empty; delaying cleanup until tracker is warm.");

                    var deadline = DateTime.UtcNow + warmupMaxWait;
                    while (DateTime.UtcNow < deadline && !stoppingToken.IsCancellationRequested)
                    {
                        // Re-check tracker or a readiness flag set by CollectionService
                        bool trackerHasRows = await qdb.NetappSnapshots.AnyAsync(stoppingToken);
                        var meta = await qdb.InventoryMetadata.FindAsync(new object[] { "SnapshotTrackerReady" }, stoppingToken);
                        bool flaggedReady = string.Equals(meta?.Value, "true", StringComparison.OrdinalIgnoreCase);

                        if (trackerHasRows || flaggedReady)
                        {
                            _logger.LogInformation("Janitor: tracker is warm; starting regular maintenance.");
                            break;
                        }

                        _logger.LogDebug("Janitor warm-up: tracker not ready; re-checking in {s}s.", warmupPoll.TotalSeconds);
                        await Task.Delay(warmupPoll, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) { /* shutting down */ }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Janitor: warm-up check failed; continuing with regular loop.");
            }

            // --- Regular periodic maintenance loop ---
            var timer = new PeriodicTimer(Cadence);
            try
            {
                do
                {
                    try
                    {
                        await CleanupOrphanedSelectedStorages(stoppingToken);
                        await CleanupExpiredDbOnly(stoppingToken); // Verified missing snapshots, independent of retention
                        await PruneOldOrStuckJobs(stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Janitor pass failed.");
                    }
                }
                while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException) { /* timer canceled */ }
        }


        private async Task CleanupOrphanedSelectedStorages(CancellationToken ct)
        {
            await using var db = await _dbf.CreateAsync(ct);

            var orphaned = await db.SelectedStorages
                .Where(ss => !db.ProxmoxClusters.Any(pc => pc.Id == ss.ClusterId))
                .ToListAsync(ct);

            if (orphaned.Count == 0)
            {
                _logger.LogDebug("SelectedStorages cleanup: no orphaned rows.");
                return;
            }

            var removedRows = 0;
            await WithSqliteBusyRetryAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                db.SelectedStorages.RemoveRange(orphaned);
                var affected = await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                removedRows = affected;
            }, ct);

            // Report removals only after the transaction commits. No storage
            // on Proxmox or ONTAP is removed by this operation.
            foreach (var row in orphaned)
                _logger.LogInformation(
                    "Janitor removed selected-storage mapping {RowId}: storage {StorageId}, cluster {ClusterId}. Reason: referenced Proxmox cluster no longer exists; database row only.",
                    row.Id, row.StorageIdentifier, row.ClusterId);
            _logger.LogInformation(
                "Janitor: removed {Count} orphaned selected-storage database row(s).", removedRows);
        }

        /// <summary>
        /// DB-only cleanup for snapshots confirmed absent from all relevant ONTAP
        /// locations by a fresh complete reconciliation pass. Does not delete
        /// storage snapshots, depend on expiration, or treat missing tracker rows
        /// and stale observations as proof of absence.
        /// </summary>
        private async Task CleanupExpiredDbOnly(CancellationToken ct)
        {
            await using var main = await _dbf.CreateAsync(ct);
            await using var qdb = await _qdbf.CreateAsync(ct);

            var now = DateTime.UtcNow;

            var records = await main.BackupRecords
                .Include(r => r.Job)
                .AsNoTracking()
                .Select(r => new
                {
                    r.Id,
                    r.JobId,
                    r.ControllerId,
                    r.StorageName,
                    r.SnapshotName,
                    r.TimeStamp,
                    JobStatus = r.Job!.Status
                })
                .ToListAsync(ct);

            // A recent successful full scan is mandatory. No tracking row,
            // failed/incomplete ONTAP query or stale flags must ever authorize a
            // database deletion. Allow new backups time to finish and become visible.
            var minimumAge = now.AddMinutes(-10);
            var freshSince = now.AddMinutes(-8);
            var jobIds = records.Select(r => r.JobId).Distinct().ToList();
            var verifiedGone = (await qdb.NetappSnapshots.AsNoTracking()
                .Where(s => jobIds.Contains(s.JobId) && s.LastChecked >= freshSince &&
                    !s.ExistsOnPrimary && !s.ExistsOnSecondary)
                .Select(s => new { s.JobId, s.SnapshotName })
                .ToListAsync(ct))
                .Select(s => (s.JobId, s.SnapshotName))
                .ToHashSet();

            var candidates = records
                .Where(r => r.TimeStamp <= minimumAge &&
                    !string.IsNullOrWhiteSpace(r.SnapshotName) &&
                    r.JobStatus is not null &&
                    new[] { "Completed", "Completed with warnings", "Success", "Warning", "Done", "Finished", "Failed",
                        "Error", "Aborted", "Cancelled", "Canceled" }
                        .Contains(r.JobStatus, StringComparer.OrdinalIgnoreCase))
                .GroupBy(r => new { r.JobId, r.SnapshotName })
                .Where(g => verifiedGone.Contains((g.Key.JobId, g.Key.SnapshotName)) &&
                    g.All(x => x.TimeStamp <= minimumAge))
                .Select(g => new { g.Key.JobId, g.Key.SnapshotName,
                    RecordIds = g.Select(x => x.Id).ToList() })
                .ToList();

            if (candidates.Count == 0) return;

            // Fresh verification is essential: a previously confirmed absence
            // must NOT authorize deletion if today's ONTAP listing is unavailable.
            // Re-query every candidate's historical and current ONTAP locations
            // immediately before changing the MAIN DB. This is read-only.
            using var scope = _scopeFactory.CreateScope();
            var netapp = scope.ServiceProvider.GetRequiredService<INetappSnapshotService>();
            var relations = await main.SnapMirrorRelations.AsNoTracking().ToListAsync(ct);
            var tracked = await qdb.NetappSnapshots.AsNoTracking()
                .Where(x => jobIds.Contains(x.JobId))
                .ToListAsync(ct);
            var trackedBySnapshot = tracked.ToDictionary(x => (x.JobId, x.SnapshotName));
            var freshLists = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            static string LocationKey(int id, string volume) =>
                id.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
                volume.Trim().ToUpperInvariant();

            // Retain the exact controller/volume evidence for each deletion log.
            // This describes successful live ONTAP reads, not snapshot deletions.
            var confirmed = new List<(int JobId, string SnapshotName,
                List<int> RecordIds, string VerifiedAbsentLocations)>();
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (!trackedBySnapshot.TryGetValue((candidate.JobId, candidate.SnapshotName), out var trackedRow))
                {
                    _logger.LogDebug(
                        "Janitor skipped backup snapshot {SnapshotName}, job {JobId}: no snapshot tracking row; database records preserved.",
                        candidate.SnapshotName, candidate.JobId);
                    continue;
                }
                var sites = new Dictionary<string, (int Controller, string Volume)>(StringComparer.Ordinal);
                bool valid = true;
                void Include(int controller, string? volume)
                {
                    if (controller <= 0 || string.IsNullOrWhiteSpace(volume))
                    {
                        valid = false;
                        return;
                    }
                    sites[LocationKey(controller, volume)] = (controller, volume);
                }

                foreach (var backup in records.Where(x => x.JobId == candidate.JobId &&
                    x.SnapshotName == candidate.SnapshotName))
                {
                    Include(backup.ControllerId, backup.StorageName);
                    var matching = relations.Where(x => x.SourceControllerId == backup.ControllerId &&
                        string.Equals(x.SourceVolume, backup.StorageName, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (matching.Length > 1) valid = false;
                    foreach (var rel in matching)
                        Include(rel.DestinationControllerId, rel.DestinationVolume);
                }
                Include(trackedRow.PrimaryControllerId, trackedRow.PrimaryVolume);
                if (trackedRow.SecondaryControllerId.HasValue)
                    Include(trackedRow.SecondaryControllerId.Value, trackedRow.SecondaryVolume);

                if (!valid || sites.Count == 0)
                {
                    _logger.LogDebug(
                        "Janitor skipped backup snapshot {SnapshotName}, job {JobId}: missing or ambiguous ONTAP controller/volume mapping; database records preserved.",
                        candidate.SnapshotName, candidate.JobId);
                    continue;
                }
                try
                {
                    bool exists = false;
                    var checkedLocations = new List<string>(sites.Count);
                    foreach (var site in sites.Values)
                    {
                        var key = LocationKey(site.Controller, site.Volume);
                        if (!freshLists.TryGetValue(key, out var names))
                        {
                            var found = await netapp.GetSnapshotsAsync(site.Controller, site.Volume, ct,
                                requireExactVolume: true);
                            names = new HashSet<string>(found, StringComparer.OrdinalIgnoreCase);
                            freshLists.Add(key, names);
                        }
                        bool present = names.Contains(candidate.SnapshotName);
                        checkedLocations.Add($"{site.Controller}:{site.Volume}={(present ? "present" : "absent")}");
                        if (present) exists = true;
                    }
                    if (!exists)
                        confirmed.Add((candidate.JobId, candidate.SnapshotName, candidate.RecordIds,
                            string.Join(", ", checkedLocations)));
                    else
                        _logger.LogWarning(
                            "Janitor kept backup metadata for snapshot {SnapshotName}, job {JobId}: reconciliation reported missing, but live ONTAP recheck found it present at [{CheckedLocations}]. No database records removed; investigate snapshot tracking/mapping.",
                            candidate.SnapshotName, candidate.JobId,
                            string.Join(", ", checkedLocations));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Janitor kept backup metadata for snapshot {SnapshotName}, job {JobId}: live ONTAP verification failed for [{Locations}] ({ErrorType}); no database records removed.",
                        candidate.SnapshotName, candidate.JobId,
                        string.Join(", ", sites.Values.Select(site => $"{site.Controller}:{site.Volume}")),
                        ex.GetType().Name);
                }
            }

            if (confirmed.Count == 0) return;
            var jobIdsToPurge = confirmed.Select(c => c.JobId).Distinct().ToList();
            var snapshotRecordIds = confirmed.SelectMany(c => c.RecordIds).Distinct().ToList();

            var removedBackupRecords = new Dictionary<(int JobId, string SnapshotName), int>();
            var removedOrphanJobs = new List<int>();
            int removedLinkedVmLogs = 0, removedLinkedVmResults = 0;
            int removedOrphanVmLogs = 0, removedOrphanVmResults = 0;
            int removedDiskInventory = 0, removedJobs = 0;

            await WithSqliteBusyRetryAsync(async () =>
            {
                await using var tx = await main.Database.BeginTransactionAsync(ct);
                var committedBackupCounts = new Dictionary<(int JobId, string SnapshotName), int>();
                int linkedLogs = 0, linkedResults = 0;
                int orphanLogs = 0, orphanResults = 0, diskInventory = 0, jobs = 0;

                // Remove only results belonging to the missing snapshot records.
                // Preserve results and logs for other snapshots in the same job.
                var resultIds = await main.JobVmResults
                    .Where(r => r.BackupRecordId.HasValue &&
                        snapshotRecordIds.Contains(r.BackupRecordId.Value))
                    .Select(r => r.Id).ToListAsync(ct);
                if (resultIds.Count > 0)
                {
                    linkedLogs = await main.JobVmLogs.Where(x => resultIds.Contains(x.JobVmResultId))
                        .ExecuteDeleteAsync(ct);
                    linkedResults = await main.JobVmResults.Where(x => resultIds.Contains(x.Id))
                        .ExecuteDeleteAsync(ct);
                }

                foreach (var candidate in confirmed)
                {
                    var count = await main.BackupRecords
                        .Where(r => r.JobId == candidate.JobId &&
                            r.SnapshotName == candidate.SnapshotName)
                        .ExecuteDeleteAsync(ct);
                    committedBackupCounts.Add((candidate.JobId, candidate.SnapshotName), count);
                }

                var remainingJobs = await main.BackupRecords
                    .Where(r => jobIdsToPurge.Contains(r.JobId))
                    .Select(r => r.JobId).Distinct().ToListAsync(ct);
                var orphanJobs = jobIdsToPurge.Except(remainingJobs).ToList();
                if (orphanJobs.Count > 0)
                {
                    orphanLogs = await main.JobVmLogs
                        .Where(x => main.JobVmResults.Any(r =>
                            orphanJobs.Contains(r.JobId) && r.Id == x.JobVmResultId))
                        .ExecuteDeleteAsync(ct);
                    orphanResults = await main.JobVmResults.Where(r => orphanJobs.Contains(r.JobId))
                        .ExecuteDeleteAsync(ct);
                    diskInventory = await main.ProxmoxStorageDiskSnapshots
                        .Where(x => orphanJobs.Contains(x.JobId))
                        .ExecuteDeleteAsync(ct);
                    jobs = await main.Jobs.Where(j => orphanJobs.Contains(j.Id))
                        .ExecuteDeleteAsync(ct);
                }
                await tx.CommitAsync(ct);

                // Publish counts only for a successful transaction, not an
                // uncommitted attempt that was retried due to SQLITE_BUSY.
                removedBackupRecords = committedBackupCounts;
                removedOrphanJobs = orphanJobs;
                removedLinkedVmLogs = linkedLogs;
                removedLinkedVmResults = linkedResults;
                removedOrphanVmLogs = orphanLogs;
                removedOrphanVmResults = orphanResults;
                removedDiskInventory = diskInventory;
                removedJobs = jobs;
            }, ct);

            // The main and query databases cannot commit atomically together.
            // Log the committed main-DB changes BEFORE touching the query DB:
            // a later query-DB failure must not hide what was already deleted.
            foreach (var c in confirmed)
                _logger.LogInformation(
                    "Janitor removed MAIN DB backup metadata: snapshot {SnapshotName}, job {JobId}, BackupRecords={BackupRecords}, OrphanJobPruned={OrphanJobPruned}. Reason: fresh reconciliation and live ONTAP listing both confirmed absence at [{VerifiedLocations}]. ONTAP snapshot itself was NOT deleted.",
                    c.SnapshotName, c.JobId,
                    removedBackupRecords.GetValueOrDefault((c.JobId, c.SnapshotName)),
                    removedOrphanJobs.Contains(c.JobId), c.VerifiedAbsentLocations);

            _logger.LogInformation(
                "Janitor MAIN DB cleanup totals: linked JobVmLogs={LinkedVmLogs}, linked JobVmResults={LinkedVmResults}, orphan JobVmLogs={OrphanVmLogs}, orphan JobVmResults={OrphanVmResults}, ProxmoxStorageDiskSnapshots={DiskInventory}, Jobs={Jobs}. Reason: associated snapshot records absent; jobs removed only when no BackupRecords remained.",
                removedLinkedVmLogs, removedLinkedVmResults, removedOrphanVmLogs,
                removedOrphanVmResults, removedDiskInventory, removedJobs);

            // Also prune the associated snapshot tracker rows from QUERY DB.
            foreach (var c in confirmed)
            {
                int removed = await qdb.NetappSnapshots
                    .Where(s => s.JobId == c.JobId && s.SnapshotName == c.SnapshotName)
                    .ExecuteDeleteAsync(ct);
                _logger.LogInformation(
                    "Janitor removed QUERY DB snapshot tracker: snapshot {SnapshotName}, job {JobId}, NetappSnapshots={Removed}. Reason: snapshot confirmed absent on [{VerifiedLocations}] and corresponding MAIN DB backup metadata already removed.",
                    c.SnapshotName, c.JobId, removed, c.VerifiedAbsentLocations);
            }

            _logger.LogInformation("Janitor: removed {Count} freshly verified absent backup snapshot group(s) from the databases.", confirmed.Count);
        }

        private async Task PruneOldOrStuckJobs(CancellationToken ct)
        {
            await using var db = await _dbf.CreateAsync(ct);
            await using var qdb = await _qdbf.CreateAsync(ct);

            var cutoff = DateTime.UtcNow.AddDays(-30);

            string[] failed = { "Failed", "Error", "Aborted", "Cancelled", "Interrupted (BareProx restarted)" };
            string[] active =
            {
                "Pending","Queued","Running","InProgress","Started",
                "Creating Proxmox snapshots","Waiting for Proxmox snapshots",
                "Proxmox snapshots completed","Paused VMs","NetApp snapshot created",
                "Triggering SnapMirror update"
            };

            var jobsToPrune = await db.Jobs
                .AsNoTracking()
                .Where(j => (j.CompletedAt ?? j.StartedAt) < cutoff &&
                            !db.BackupRecords.Any(r => r.JobId == j.Id) &&
                            // Keep completed restore evidence until its exact retained staging
                            // directory has been explicitly removed. Never prune the only receipt.
                            !db.JobVmLogs.Any(l => l.JobVmResult.JobId == j.Id &&
                                (l.Message.StartsWith("RetainedRestoreCleanupReceipt: ") ||
                                 l.Message.StartsWith("Retained original configuration and descriptors at '")) &&
                                !db.JobVmLogs.Any(done => done.JobVmResultId == l.JobVmResultId &&
                                    done.Message.StartsWith("Retained restore leftovers removed: "))) &&
                            (j.Type == "Restore" ||
                             (j.Type == "Backup" && j.Status != null && failed.Contains(j.Status)) ||
                             (j.Status == null || active.Contains(j.Status))))
                .Select(j => new { j.Id, j.Type, j.Status, j.StartedAt, j.CompletedAt })
                .ToListAsync(ct);
            var toDeleteIds = jobsToPrune.Select(j => j.Id).ToList();

            if (toDeleteIds.Count == 0)
            {
                _logger.LogDebug("PruneJobs: nothing to delete (cutoff {Cutoff}).", cutoff);
                return;
            }

            int removedVmLogs = 0, removedVmResults = 0, removedDiskRows = 0;
            int removedBackupRows = 0, removedJobRows = 0;

            await WithSqliteBusyRetryAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);

                var vmLogs = await db.JobVmLogs.Where(l => db.JobVmResults
                        .Where(r => toDeleteIds.Contains(r.JobId))
                        .Select(r => r.Id)
                        .Contains(l.JobVmResultId))
                    .ExecuteDeleteAsync(ct);

                var vmResults = await db.JobVmResults
                    .Where(r => toDeleteIds.Contains(r.JobId)).ExecuteDeleteAsync(ct);

                var diskRows = await db.ProxmoxStorageDiskSnapshots
                    .Where(x => toDeleteIds.Contains(x.JobId)).ExecuteDeleteAsync(ct);

                var backupRows = await db.BackupRecords
                    .Where(r => toDeleteIds.Contains(r.JobId)).ExecuteDeleteAsync(ct);
                var jobRows = await db.Jobs
                    .Where(j => toDeleteIds.Contains(j.Id)).ExecuteDeleteAsync(ct);

                await tx.CommitAsync(ct);
                removedVmLogs = vmLogs;
                removedVmResults = vmResults;
                removedDiskRows = diskRows;
                removedBackupRows = backupRows;
                removedJobRows = jobRows;
            }, ct);

            // The MAIN DB transaction is committed. Detail which jobs qualified
            // and why, even if a later QUERY DB tracker purge fails.
            foreach (var job in jobsToPrune)
            {
                var reason = job.Type == "Restore"
                    ? "restore job older than 30 days without backup records"
                    : job.Type == "Backup" && job.Status is not null && failed.Contains(job.Status)
                        ? "failed/cancelled backup job older than 30 days without backup records"
                        : job.Status is null
                            ? "old job with no status and no backup records"
                            : "old stalled/in-progress-status job without backup records";
                _logger.LogInformation(
                    "Janitor pruned MAIN DB job {JobId}: type {JobType}, status {Status}, last activity {LastActivityUtc:O}. Reason: {Reason} (cutoff {CutoffUtc:O}); job and associated DB rows removed, no ONTAP snapshot deleted.",
                    job.Id, job.Type, job.Status ?? "(null)", job.CompletedAt ?? job.StartedAt,
                    reason, cutoff);
            }
            _logger.LogInformation(
                "Janitor old/stale job cleanup totals: Jobs={Jobs}, JobVmResults={VmResults}, JobVmLogs={VmLogs}, ProxmoxStorageDiskSnapshots={DiskRows}, BackupRecords={BackupRows}. Reason: jobs older than {CutoffUtc:O} without backup records.",
                removedJobRows, removedVmResults, removedVmLogs, removedDiskRows,
                removedBackupRows, cutoff);

            // Prune any remaining QUERY DB snapshot tracker rows for these jobs,
            // and identify every named snapshot whose metadata is affected.
            var orphanTrackers = await qdb.NetappSnapshots
                .AsNoTracking()
                .Where(s => toDeleteIds.Contains(s.JobId))
                .Select(s => new { s.JobId, s.SnapshotName, s.PrimaryVolume, s.SecondaryVolume })
                .ToListAsync(ct);
            int trackerRows = await qdb.NetappSnapshots
                .Where(s => toDeleteIds.Contains(s.JobId))
                .ExecuteDeleteAsync(ct);

            foreach (var tracker in orphanTrackers)
                _logger.LogInformation(
                    "Janitor removed QUERY DB snapshot tracker {SnapshotName}, job {JobId}, primary volume {PrimaryVolume}, secondary volume {SecondaryVolume}. Reason: parent job pruned as old/stale and no BackupRecords remain; no ONTAP snapshot deleted.",
                    tracker.SnapshotName, tracker.JobId, tracker.PrimaryVolume,
                    tracker.SecondaryVolume ?? "(none)");

            _logger.LogInformation(
                "Janitor: pruned {Count} old/stale job candidate(s), removed {Jobs} MAIN DB job row(s) and {TrackerRows} QUERY DB snapshot tracking row(s).",
                toDeleteIds.Count, removedJobRows, trackerRows);
        }

        private static async Task WithSqliteBusyRetryAsync(Func<Task> action, CancellationToken ct, int attempts = 3, int delayMs = 500)
        {
            for (var i = 0; i < attempts; i++)
            {
                try { await action(); return; }
                catch (DbUpdateException ey) when (ey.InnerException is SqliteException se && se.SqliteErrorCode == 5)
                {
                    if (i == attempts - 1) throw;
                    await Task.Delay(delayMs, ct);
                }
            }
        }
    }
}
