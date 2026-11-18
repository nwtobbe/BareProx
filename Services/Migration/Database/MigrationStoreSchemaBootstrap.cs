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
/// Offline schema-bootstrap helper for the legacy SQLite migration tables.
/// The source database is queried without modifying it. Only migration-specific
/// CREATE TABLE/INDEX SQL is replayed on an EXISTING, EMPTY destination
/// database. No runtime registration or automatic cutover is performed.
/// </summary>
public static class MigrationStoreSchemaBootstrap
{
    public static readonly IReadOnlyList<string> MigrationTables =
    [
        "MigrationSelections", "MigrationQueueItems", "MigrationRunLeases",
        "MigrationQueueLogs", "MigrationVCenterSettings", "MigrationTemplateRevisions"
    ];

    // Shared with the standalone transfer tool: no runtime model dependency.
    internal static readonly string[] GuestVerificationColumns =
    [
        "GuestVerifiedUtc",
        "GuestVerifiedFamily",
        "GuestVerifiedRelease",
        "GuestVerifiedPrivilegesJson",
        "GuestVerifiedCredentialFingerprint",
        "GuestVerifiedVcenterVmId",
        "GuestVerifiedBiosUuid",
        "GuestVerifiedToolsIdentity",
        "GuestVerifiedProcessId",
        "GuestVerifiedVcenterAuthority",
        "GuestVerifiedSettingsFingerprint",
        "GuestResolvedDriverSet",
        "GuestResolvedLinuxBundle",
        "GuestResolvedLegacySata",
    ];

    public static async Task BootstrapAsync(
        string sourceDatabase, string destinationDatabase, CancellationToken ct = default)
    {
        var source = Path.GetFullPath(sourceDatabase);
        var destination = Path.GetFullPath(destinationDatabase);
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Source and destination must differ.");
        if (!File.Exists(source) || !File.Exists(destination))
            throw new InvalidOperationException("Both databases must already exist.");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = destination, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString();

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        await using (var attach = connection.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $source AS legacy;";
            attach.Parameters.AddWithValue("$source", source);
            await attach.ExecuteNonQueryAsync(ct);
        }
        try
        {
            // Refuse existing user tables: this is initialization, never upgrade.
            await using (var check = connection.CreateCommand())
            {
                check.CommandText = "SELECT COUNT(*) FROM main.sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';";
                if (Convert.ToInt32(await check.ExecuteScalarAsync(ct)) != 0)
                    throw new InvalidOperationException("Destination already contains tables; refusing schema bootstrap.");
            }

            // Read all SQL definitions before beginning the write transaction.
            var tableSql = new List<string>();
            var indexSql = new List<string>();
            foreach (var table in MigrationTables)
            {
                await using var query = connection.CreateCommand();
                query.CommandText = @"SELECT type, sql FROM legacy.sqlite_master
                    WHERE tbl_name=$name AND type IN ('table','index') AND sql IS NOT NULL
                    ORDER BY CASE WHEN type='table' THEN 0 ELSE 1 END, name;";
                query.Parameters.AddWithValue("$name", table);
                await using var reader = await query.ExecuteReaderAsync(ct);
                var foundTable = false;
                while (await reader.ReadAsync(ct))
                {
                    var type = reader.GetString(0);
                    var sql = reader.GetString(1);
                    if (type == "table") { tableSql.Add(sql); foundTable = true; }
                    else indexSql.Add(sql);
                }
                if (!foundTable)
                    throw new InvalidOperationException($"Legacy migration table {table} is missing; schema upgrade is required first.");
            }

            // Reject foreign keys that point to non-migration tables. Those
            // shared backup/infrastructure tables must never be copied into
            // this isolated database merely to satisfy a dependency.
            var migrated = new HashSet<string>(MigrationTables, StringComparer.OrdinalIgnoreCase);
            foreach (var table in MigrationTables)
            {
                await using var foreignKeyQuery = connection.CreateCommand();
                foreignKeyQuery.CommandText = "PRAGMA legacy.foreign_key_list(\"" + table + "\");";
                await using var reader = await foreignKeyQuery.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var referencedTable = reader.GetString(2);
                    if (!migrated.Contains(referencedTable))
                        throw new InvalidOperationException(
                            $"Migration table {table} references shared table {referencedTable}; refusing unsafe schema split.");
                }
            }

            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            try
            {
                foreach (var sql in tableSql.Concat(indexSql))
                {
                    await using var create = connection.CreateCommand();
                    create.Transaction = transaction;
                    create.CommandText = sql;
                    await create.ExecuteNonQueryAsync(ct);
                }
                await transaction.CommitAsync(ct);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
        finally
        {
            await using var detach = connection.CreateCommand();
            detach.CommandText = "DETACH DATABASE legacy;";
            await detach.ExecuteNonQueryAsync(CancellationToken.None);
        }

        // The source MainDB schema must remain pristine. Remove historical
        // native feature toggles only in the newly-created migration store,
        // so subsequent column-exact staging and cutover verification work.
        await MigrationRetiredNativeSettings.DropFromDedicatedStoreAsync(
            destination, ct);
    }
}
