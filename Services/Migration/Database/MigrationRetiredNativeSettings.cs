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
/// Legacy main SQLite databases may contain two retired cluster-level native
/// switches. Only the migration-owned MigrationSelections table is upgraded.
/// New and already-upgraded dedicated stores are unchanged; all VM-wide queued
/// disk choices, storage pins, history and ownership records are preserved.
/// </summary>
internal static class MigrationRetiredNativeSettings
{
    private const string SelectionTable = "MigrationSelections";
    private static readonly string[] OldColumns =
    [
        "NativeQcow2FeatureEnabled",
        "NativeQcow2DefaultForAutomation"
    ];

    internal static List<string> TransferColumns(string table, IEnumerable<string> columns)
        => string.Equals(table, SelectionTable, StringComparison.OrdinalIgnoreCase)
            ? columns.Where(column => !OldColumns.Contains(
                column, StringComparer.OrdinalIgnoreCase)).ToList()
            : columns.ToList();

    /// <summary>
    /// Upgrade ONLY the dedicated migration SQLite database at startup,
    /// before its writers begin. ALTER TABLE DROP COLUMN is supported by the
    /// SQLite bundled with Microsoft.Data.Sqlite. Both drops share a single
    /// transaction; failures keep the original table and prevent startup.
    /// Never drop or rebuild MigrationSelections and never touch MainDB.
    /// </summary>
    internal static async Task DropFromDedicatedStoreAsync(
        string dedicatedPath, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = dedicatedPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        var currentColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info(\"MigrationSelections\");";
            await using var rows = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await rows.ReadAsync(ct).ConfigureAwait(false))
                currentColumns.Add(rows.GetString(1));
        }
        if (currentColumns.Count == 0)
            throw new InvalidOperationException(
                "The dedicated MigrationSelections table is missing; native settings upgrade refused.");
        if (!OldColumns.Any(currentColumns.Contains))
            return;

        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct).ConfigureAwait(false);
        foreach (var column in OldColumns)
        {
            if (!currentColumns.Contains(column)) continue;
            await using var drop = connection.CreateCommand();
            drop.Transaction = tx;
            // Constant, code-defined SQLite identifiers only.
            drop.CommandText = $"ALTER TABLE \"MigrationSelections\" DROP COLUMN \"{column}\";";
            await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        // SQLite validates dependent schema during DROP COLUMN. Also refuse
        // an upgrade that leaves inconsistent foreign keys.
        await using (var check = connection.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "PRAGMA foreign_key_check;";
            await using var violations = await check.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await violations.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "Migration store foreign-key check failed after removing native settings columns.");
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }
}
