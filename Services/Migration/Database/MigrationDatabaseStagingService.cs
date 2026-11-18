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
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

/// <summary>
/// Stages migration-owned data after the dedicated schema is provisioned.
/// Never changes the legacy application database or switches migration writers.
/// Production cutover remains disabled until every migration consumer uses
/// MigrationDbContext and a durable coordinated cutover is implemented.
/// </summary>
public sealed class MigrationDatabaseStagingService
{
    private readonly IDbContextFactory<MigrationDbContext> _factory;

    public MigrationDatabaseStagingService(IDbContextFactory<MigrationDbContext> factory)
        => _factory = factory;

    public async Task<MigrationDatabaseStagingOutcome> StageAsync(
        string legacyDatabasePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(legacyDatabasePath) || !File.Exists(legacyDatabasePath))
            return new MigrationDatabaseStagingOutcome(false, "Legacy database unavailable.");

        await using var migrationDb = await _factory.CreateDbContextAsync(cancellationToken);
        var destinationPath = new SqliteConnectionStringBuilder(
            migrationDb.Database.GetDbConnection().ConnectionString).DataSource;
        if (!File.Exists(destinationPath))
            return new MigrationDatabaseStagingOutcome(false, "Dedicated database schema missing.");

        // The independent completion witness must also prohibit staging if
        // SQLite ownership metadata has been lost or the database was replaced.
        if (MigrationStoreCutoverJournal.HasCompleted(destinationPath))
            return new MigrationDatabaseStagingOutcome(false,
                "Dedicated migration ownership witness exists; legacy refresh prohibited.");

        // Once the dedicated store owns migration writes, never replay older
        // legacy rows over newer history, settings or queue state on restart.
        if (await MigrationStoreOwnership.IsCutoverCompleteAsync(destinationPath, cancellationToken))
            return new MigrationDatabaseStagingOutcome(false,
                "Migration database already owns its records; legacy refresh skipped.");

        // Existing Processing statuses and leases may be interrupted state
        // left by the previous process. Transfer them unchanged; recovery
        // must reconcile them in the authoritative database before execution.
        // Startup initialization precedes the migration worker's first run.

        // This store has no live writers before cutover. Refresh the six
        // staging tables atomically so every restart captures the current
        // authoritative legacy records. Failed refreshes roll back.
        // Refuse stale snapshots of migration state. Staging is not a cutover:
        // all migration writers must be stopped for the entire copy.
        // The transfer itself verifies columns, all row contents, foreign keys,
        // and destination integrity inside its destination transaction.
        var report = await MigrationStoreDataTransfer.CopyAsync(
            legacyDatabasePath, destinationPath, cancellationToken, refreshUncommittedStaging: true);
        await MigrationStoreCutoverVerifier.VerifyAsync(
            legacyDatabasePath, destinationPath, cancellationToken);
        return new MigrationDatabaseStagingOutcome(true,
            "Migration-owned rows staged and verified. Migration execution still uses the legacy database.",
            report.CopiedRows);
    }
}

public sealed record MigrationDatabaseStagingOutcome(
    bool Copied, string Description, IReadOnlyDictionary<string, long>? Counts = null);
