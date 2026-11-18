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

using Microsoft.Data.Sqlite;

namespace BareProx.Services.Migration;

/// <summary>
/// Retires legacy migration tables (including populated ones) only after
/// durable, verified ownership has transferred to the dedicated SQLite store.
/// Never touches backup/restore tables, shared configuration, or EF history.
/// Called during single-instance startup before hosted services can write.
/// Do not delete the historical MainDB EF migration classes: published-master
/// installations still need them for schema upgrades before cutover.
/// </summary>
public static class MigrationLegacyTableRetirement
{
    // Ordered so dependent child tables are removed before their parents.
    private static readonly string[] Tables =
    [
        "MigrationQueueLogs",
        "MigrationRunLeases",
        "MigrationQueueItems",
        "MigrationTemplateRevisions",
        "MigrationVCenterSettings",
        "MigrationSelections"
    ];

    /// <returns>Number of legacy tables dropped (zero when already absent or incomplete).</returns>
    public static async Task<int> RetireTransferredTablesAsync(
        string applicationDatabasePath, string migrationDatabasePath,
        CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(applicationDatabasePath);
        var destination = Path.GetFullPath(migrationDatabasePath);
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Main and migration databases must be different files.");
        if (!File.Exists(source) || !File.Exists(destination) ||
            !MigrationStoreCutoverJournal.HasCompleted(destination) ||
            !await MigrationStoreOwnership.IsCutoverCompleteAsync(destination, cancellationToken))
            throw new InvalidOperationException(
                "Legacy table retirement requires existing databases and verified completed migration ownership.");

        // Do not rely on the ownership marker alone. Before dropping any
        // populated legacy records, verify that the authoritative destination
        // still contains the required tables and baseline history columns,
        // and that SQLite reports no structural or foreign-key corruption.
        // At initial cutover the coordinator already performed full source /
        // destination row parity checks before committing this marker.
        // On later restarts current data may have legitimately changed, so
        // comparing against the frozen legacy rows would be incorrect.
        var schema = await MigrationStoreSchemaInspector.InspectAsync(
            destination, cancellationToken);
        if (!schema.TablesPresent)
            throw new InvalidOperationException(
                "Migration destination schema is incomplete; refusing legacy retirement: " +
                schema.Details);

        await using (var ownedDb = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = destination,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString()))
        {
            await ownedDb.OpenAsync(cancellationToken);
            await using (var integrity = ownedDb.CreateCommand())
            {
                integrity.CommandText = "PRAGMA integrity_check;";
                var value = (string?)await integrity.ExecuteScalarAsync(cancellationToken);
                if (!string.Equals(value, "ok", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "Migration destination failed SQLite integrity verification.");
            }
            await using (var foreignKeys = ownedDb.CreateCommand())
            {
                foreignKeys.CommandText = "PRAGMA foreign_key_check;";
                await using var rows = await foreignKeys.ExecuteReaderAsync(cancellationToken);
                if (await rows.ReadAsync(cancellationToken))
                    throw new InvalidOperationException(
                        "Migration destination failed foreign-key verification.");
            }
        }

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = source,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, cancellationToken);
        try
        {
            var existing = new List<string>();
            foreach (var table in Tables)
            {
                await using var check = connection.CreateCommand();
                check.Transaction = tx;
                check.CommandText =
                    "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name LIMIT 1;";
                check.Parameters.AddWithValue("$name", table);
                if (await check.ExecuteScalarAsync(cancellationToken) is not null)
                    existing.Add(table);
            }

            // Already clean, e.g. second startup after a completed first install.
            if (existing.Count == 0)
            {
                await tx.CommitAsync(cancellationToken);
                return 0;
            }

            // Never partially retire a missing/incomplete historical schema.
            // Future migrations might still need the missing columns/tables.
            if (existing.Count != Tables.Length)
            {
                await tx.CommitAsync(cancellationToken);
                return 0;
            }

            // Populated source tables were transferred and compared before the
            // durable destination ownership marker was committed. Never test
            // for empty tables here: that would strand legacy records forever
            // after a verified cutover and defeat the requested isolation.

            var owned = new HashSet<string>(Tables, StringComparer.OrdinalIgnoreCase);
            // Refuse to drop a migration table if any unrelated main-database
            // table has a declared foreign key into the migration schema.
            await using (var names = connection.CreateCommand())
            {
                names.Transaction = tx;
                names.CommandText = """
                    SELECT name FROM sqlite_master
                    WHERE type='table' AND name NOT LIKE 'sqlite_%';
                    """;
                var others = new List<string>();
                await using (var reader = await names.ExecuteReaderAsync(cancellationToken))
                    while (await reader.ReadAsync(cancellationToken))
                        if (!owned.Contains(reader.GetString(0)))
                            others.Add(reader.GetString(0));

                foreach (var name in others)
                {
                    await using var foreignKeys = connection.CreateCommand();
                    foreignKeys.Transaction = tx;
                    foreignKeys.CommandText =
                        "PRAGMA foreign_key_list(\"" + name.Replace("\"", "\"\"") + "\");";
                    await using var rows = await foreignKeys.ExecuteReaderAsync(cancellationToken);
                    while (await rows.ReadAsync(cancellationToken))
                        if (owned.Contains(rows.GetString(2)))
                            throw new InvalidOperationException(
                                "A shared table references migration data; retirement is not safe.");
                }
            }

            // SQLite views/triggers can refer to removed tables without a
            // foreign key; conservatively refuse any external SQL dependency.
            await using (var objects = connection.CreateCommand())
            {
                objects.Transaction = tx;
                objects.CommandText = """
                    SELECT name, sql FROM sqlite_master
                    WHERE type IN ('view','trigger') AND sql IS NOT NULL;
                    """;
                await using var rows = await objects.ExecuteReaderAsync(cancellationToken);
                while (await rows.ReadAsync(cancellationToken))
                {
                    var name = rows.GetString(0);
                    var sql = rows.GetString(1);
                    if (existing.Any(table =>
                        sql.Contains(table, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException(
                            "View/trigger '" + name + "' references a migration table; retirement refused.");
                }
            }

            foreach (var table in existing)
            {
                await using var drop = connection.CreateCommand();
                drop.Transaction = tx;
                drop.CommandText = "DROP TABLE \"" + table + "\";";
                await drop.ExecuteNonQueryAsync(cancellationToken);
            }
            await tx.CommitAsync(cancellationToken);
            return existing.Count;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}
