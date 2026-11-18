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
/// Single-instance startup handover of the six migration-owned tables.
/// The application has not started any hosted migration workers at this point.
/// Shared infrastructure and backup/restore always stay in ApplicationDbContext.
/// There is deliberately no operator-controlled staging/cutover switch.
/// </summary>
public sealed class MigrationDatabaseCutoverCoordinator
{
    private readonly MigrationDatabaseProvisioner _provisioner;
    private readonly MigrationDatabaseStagingService _staging;
    private readonly IDbContextFactory<MigrationDbContext> _factory;
    private readonly MigrationStoreRoutingState _routing;

    public MigrationDatabaseCutoverCoordinator(
        MigrationDatabaseProvisioner provisioner,
        MigrationDatabaseStagingService staging,
        IDbContextFactory<MigrationDbContext> factory,
        MigrationStoreRoutingState routing)
    {
        _provisioner = provisioner;
        _staging = staging;
        _factory = factory;
        _routing = routing;
    }

    /// <summary>
    /// Runs after the application's existing MainDB EF migrations, before
    /// the first hosted service starts. A committed marker wins over the old
    /// database on every subsequent restart, even when legacy tables remain.
    /// Throw on any unknown state; never replay old data into an owned store.
    /// </summary>
    public async Task<MigrationDatabaseCutoverResult> InitializeAsync(
        string legacyDatabasePath, ILogger logger, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(logger);
        if (_routing.UsesDedicatedDatabase)
            throw new InvalidOperationException("Migration store startup already completed.");

        await using var migrationDb = await _factory.CreateDbContextAsync(ct);
        if (!migrationDb.Database.IsSqlite())
            throw new InvalidOperationException("Dedicated migration store requires SQLite.");

        var destination = Path.GetFullPath(new SqliteConnectionStringBuilder(
            migrationDb.Database.GetDbConnection().ConnectionString).DataSource);
        var source = Path.GetFullPath(legacyDatabasePath);
        if (string.Equals(destination, source, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Migration and application databases must remain separate.");

        // Never recreate a missing owned database from a stale legacy source.
        // The witness survives independently of the SQLite file in /data.
        if (MigrationStoreCutoverJournal.HasCompleted(destination) &&
            !File.Exists(destination))
            throw new InvalidOperationException(
                "The owned migration database is missing; restore it from backup. Legacy replay is prohibited.");

        // A previously committed cutover must never depend on the legacy
        // data's content or attempt staging again. EnsureSchema validates
        // model columns; it cannot silently replace or upgrade existing rows.
        try
        {
            await _provisioner.EnsureSchemaAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                "Dedicated migration SQLite startup failed during schema provisioning or schema parity verification. " +
                "Existing databases and ownership markers have not been reset.", ex);
        }
        bool committed;
        try
        {
            committed = await MigrationStoreOwnership.IsCutoverCompleteAsync(destination, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                "Dedicated migration SQLite startup failed while inspecting its persistent ownership marker.", ex);
        }
        if (MigrationStoreCutoverJournal.HasCompleted(destination) && !committed)
            throw new InvalidOperationException(
                "Cutover completion witness exists but the migration database is not marked owned.");

        if (committed)
        {
            await VerifyStoreIntegrityAsync(destination, ct);
            // The process may have crashed after committing ownership but before
            // renaming the durable witness. Finish that idempotent step now.
            if (!MigrationStoreCutoverJournal.HasCompleted(destination))
            {
                MigrationStoreCutoverJournal.Begin(destination);
                MigrationStoreCutoverJournal.Complete(destination);
            }
            try
            {
                await RecoverAsync(migrationDb, logger, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    "Dedicated migration SQLite startup failed during interrupted-run recovery. " +
                    "Existing lease and recovery evidence must be inspected; no legacy replay is allowed.", ex);
            }
            _routing.ActivateAfterVerifiedCutover();
            return new MigrationDatabaseCutoverResult(true, false,
                "Dedicated migration database ownership restored; no legacy replay.");
        }

        // No worker can write either store during this single-instance startup.
        // The main database was upgraded first, including direct published-master
        // upgrades. Staging refresh replaces only the six migration-owned tables
        // in the *uncommitted* destination, never the main database.
        MigrationDatabaseStagingOutcome staged;
        try
        {
            staged = await _staging.StageAsync(source, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                "Dedicated migration SQLite startup failed while staging and verifying legacy migration rows. " +
                "Do not delete either SQLite database or its cutover witness.", ex);
        }
        if (!staged.Copied)
            throw new InvalidOperationException(
                "Migration database cutover could not stage the legacy records: " + staged.Description);

        // StageAsync completed a transactional transfer, bidirectional contents
        // comparison and SQLite checks against the original authoritative DB.
        // Reconcile interrupted runs only in the destination, before publishing
        // writer ownership. If reconciliation fails, there is no marker and
        // the next startup can safely re-stage from the untouched legacy store.
        try
        {
            await RecoverAsync(migrationDb, logger, ct);
            await VerifyStoreIntegrityAsync(destination, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                "Dedicated migration SQLite startup failed while verifying staged records or reconciling interrupted jobs. " +
                "The original MainDB remains untouched by this catch.", ex);
        }

        // Crash ordering:
        // - before this commit: only legacy owns live records; replay is safe.
        // - after this commit: destination owns live records on every restart;
        //   startup MUST route there and MUST NOT stage from legacy again.
        MigrationStoreCutoverJournal.Begin(destination);
        await MigrationStoreOwnership.MarkCutoverCompleteAsync(destination, ct);
        MigrationStoreCutoverJournal.Complete(destination);
        _routing.ActivateAfterVerifiedCutover();
        return new MigrationDatabaseCutoverResult(true, true,
            "All migration-owned rows transferred, checked and recovered; dedicated writer ownership activated.");
    }

    private static async Task RecoverAsync(
        MigrationDbContext db, ILogger logger, CancellationToken ct)
    {
        int interrupted = await MigrationStartupRecoveryService
            .MarkInterruptedAsync(db, logger, ct);
        await MigrationStartupRecoveryService
            .ReleaseCompletedLegacyLeaseAsync(db, logger, interrupted, ct);
        // Reconcile a stale LOCAL native/legacy-manual global owner after an
        // actual process restart. External storage claims are never replayed.
        await MigrationStartupRecoveryService
            .ReleaseExitedLocalBatchAfterRestartAsync(db, logger, ct);
    }

    private static async Task VerifyStoreIntegrityAsync(string file, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await connection.OpenAsync(ct);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA integrity_check;";
            var answer = (string?)await command.ExecuteScalarAsync(ct);
            if (!string.Equals(answer, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Migration database failed SQLite integrity verification.");
        }
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA foreign_key_check;";
            await using var rows = await command.ExecuteReaderAsync(ct);
            if (await rows.ReadAsync(ct))
                throw new InvalidOperationException("Migration database contains invalid foreign keys.");
        }
    }
}

public sealed record MigrationDatabaseCutoverResult(
    bool DedicatedStoreActive, bool NewCutover, string Description);
