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
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.Planning;
using BareProx.Services.Migration.Recovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace BareProx.Services.Migration;

internal sealed class MigrationResetBlockedException(string message) : InvalidOperationException(message);

internal static class MigrationStoreReset
{
    // Call with the queue gate and the store write transaction held.
    internal static async Task RequireIdleAsync(
        DbContext db, IMigrationQueueRunner runner, CancellationToken ct)
    {
        if (MigrationStoppedJobReleaseService.LocalBusy(runner) ||
            await db.Set<MigrationRunLease>().AnyAsync(ct) ||
            (db is MigrationDbContext &&
                (await db.Set<MigrationNativeAttemptLease>().AnyAsync(ct) ||
                 await db.Set<MigrationNativeExecutionLease>().AnyAsync(ct) ||
                 await db.Set<MigrationNativeCutoverLease>().AnyAsync(ct) ||
                 await db.Set<MigrationGuestDiscoveryRun>().AnyAsync(x => x.Status == "Running", ct))))
            throw new MigrationResetBlockedException(
                "Migration has active work or retained ownership. Stop or reconcile it before turning Migration off.");

        var logs = db.Set<MigrationQueueLog>().AsNoTracking();
        if (await HasOutstandingDeleteAsync(logs, NativeOntapSnapshotCleanupWorker.DeleteIntentStep,
                NativeOntapSnapshotCleanupWorker.DeletedStep, NativeOntapSnapshotCleanupWorker.ExplicitRejectedStep, ct) ||
            await HasOutstandingDeleteAsync(logs, NativeSharedWaveSnapshotCleanupWorker.DeleteIntentStep,
                NativeSharedWaveSnapshotCleanupWorker.DeletedStep, NativeSharedWaveSnapshotCleanupWorker.ExplicitlyRejectedStep, ct) ||
            await HasOutstandingDeleteAsync(logs, MigrationSafetySnapshotRemoval.IntentStep,
                MigrationSafetySnapshotRemoval.ResolvedStep, MigrationSafetySnapshotRemoval.RejectedStep, ct))
            throw new MigrationResetBlockedException(
                "An ONTAP snapshot deletion still has an unverified outcome. Resolve it before turning Migration off.");
    }

    private static Task<bool> HasOutstandingDeleteAsync(IQueryable<MigrationQueueLog> logs,
        string intent, string completed, string rejected, CancellationToken ct) =>
        logs.AnyAsync(entry => entry.Step == intent && !logs.Any(later =>
            later.Id > entry.Id && later.ItemId == entry.ItemId && later.DataJson == entry.DataJson &&
            (later.Step == completed || later.Step == rejected)), ct);

    internal static async Task ClearAsync(DbContext db, CancellationToken ct)
    {
        if (db is not MigrationDbContext)
        {
            // Only these six migration-owned tables live in a shared MainDB.
            await db.Set<MigrationQueueLog>().ExecuteDeleteAsync(ct);
            await db.Set<MigrationQueueItem>().ExecuteDeleteAsync(ct);
            await db.Set<MigrationRunLease>().ExecuteDeleteAsync(ct);
            await db.Set<MigrationTemplateRevision>().ExecuteDeleteAsync(ct);
            await db.Set<MigrationSelection>().ExecuteDeleteAsync(ct);
            await db.Set<MigrationVCenterSettings>().ExecuteDeleteAsync(ct);
            return;
        }

        // Enumerate physical data tables so future migration tables are
        // included. Retain the ownership and schema markers used at startup.
        var tables = await db.Database.SqlQueryRaw<string>("""
            SELECT name AS Value FROM main.sqlite_schema
            WHERE type = 'table' AND substr(name, 1, 7) <> 'sqlite_'
                AND name NOT IN ('MigrationStoreOwnership', 'MigrationGuestPrepFeatureVersions',
                                 '__EFMigrationsHistory', '__EFMigrationsLock')
            ORDER BY name
            """).ToArrayAsync(ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = "PRAGMA defer_foreign_keys = ON";
        await command.ExecuteNonQueryAsync(ct);
        var sql = db.GetService<ISqlGenerationHelper>();
        foreach (var table in tables)
        {
            command.CommandText = "DELETE FROM " + sql.DelimitIdentifier(table);
            await command.ExecuteNonQueryAsync(ct);
        }
        command.CommandText = "PRAGMA foreign_key_check";
        await using var violations = await command.ExecuteReaderAsync(ct);
        if (await violations.ReadAsync(ct))
            throw new InvalidOperationException("Migration database reset did not pass foreign-key validation.");
    }
}
