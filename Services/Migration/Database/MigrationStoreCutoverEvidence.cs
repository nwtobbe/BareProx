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

// BareProx — consolidated migration configuration and recovery evidence.
// Original declarations and per-file namespaces remain independently scoped.


// ===== MigrationStoreCutoverJournal.cs (original declarations) =====
namespace BareProx.Services.Migration.Database
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */

/// <summary>
/// Filesystem witness for the migration SQLite ownership transition, kept
/// beside the dedicated database on the persistent /data mount.
/// A completed witness prevents silent recreation from stale main-DB rows if
/// the dedicated database file is lost. Intent is written BEFORE the SQLite
/// commit and renamed to Complete BEFORE any dedicated migration worker runs.
/// </summary>
public static class MigrationStoreCutoverJournal
{
    public static string IntentPath(string databasePath) =>
        Path.GetFullPath(databasePath) + ".cutover-intent";

    public static string CompletePath(string databasePath) =>
        Path.GetFullPath(databasePath) + ".cutover-complete";

    public static bool HasIntent(string databasePath) => File.Exists(IntentPath(databasePath));
    public static bool HasCompleted(string databasePath) => File.Exists(CompletePath(databasePath));

    public static void Begin(string databasePath)
    {
        if (HasCompleted(databasePath))
            throw new InvalidOperationException("A migration cutover completion witness already exists.");
        var path = IntentPath(databasePath);
        if (File.Exists(path)) return;

        // CreateNew and WriteThrough prohibit overwriting an existing witness.
        // Flush(true) requests that the file be durably written before the
        // transaction that makes the destination database authoritative.
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.WriteThrough
        });
        using var writer = new StreamWriter(stream, System.Text.Encoding.UTF8, bufferSize: 1024, leaveOpen: true);
        writer.WriteLine("BareProx migration SQLite cutover intent v1");
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    public static void Complete(string databasePath)
    {
        if (HasCompleted(databasePath))
            return;
        var source = IntentPath(databasePath);
        if (!File.Exists(source))
            throw new InvalidOperationException("Migration cutover intent witness is missing.");

        // The rename is on the same persistent filesystem. No worker is
        // permitted to execute between the DB marker and this rename.
        File.Move(source, CompletePath(databasePath), overwrite: false);
    }
}
}

// ===== MigrationStoreCutoverVerifier.cs (original declarations) =====
namespace BareProx.Services.Migration.Database
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using Microsoft.Data.Sqlite;


/// <summary>
/// Production cutover gate. Verifies two already-existing SQLite stores without
/// writing either one. Call with all migration writers stopped. A successful
/// result is necessary but not sufficient for enabling the new writer path.
/// </summary>
public static class MigrationStoreCutoverVerifier
{
    public static async Task VerifyAsync(
        string legacyDatabase, string migrationDatabase,
        CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(legacyDatabase);
        var destination = Path.GetFullPath(migrationDatabase);
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Migration source and destination cannot be identical.");
        if (!File.Exists(source) || !File.Exists(destination))
            throw new InvalidOperationException("Both migration databases must exist for cutover verification.");

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = destination, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(cs);
        await connection.OpenAsync(cancellationToken);
        await using (var attach = connection.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $legacy AS legacy;";
            attach.Parameters.AddWithValue("$legacy", source);
            await attach.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            foreach (var table in MigrationStoreSchemaBootstrap.MigrationTables)
            {
                var columns = await GetColumnsAsync(connection, "legacy", table, cancellationToken);
                var migratedColumns = await GetColumnsAsync(connection, "main", table, cancellationToken);
                // Historical main-database MigrationSelections may still
                // contain the two retired native cluster flags. Verify every
                // other field against the current dedicated migration schema.
                var comparable = MigrationRetiredNativeSettings.TransferColumns(table, columns);
                bool legacyUnmapChoice = table == "MigrationQueueItems" &&
                    !comparable.Contains("UnmapSourceVmdksAtQueue", StringComparer.OrdinalIgnoreCase) &&
                    migratedColumns.Contains("UnmapSourceVmdksAtQueue", StringComparer.OrdinalIgnoreCase);
                bool legacyTags = table == "MigrationQueueItems" &&
                    !comparable.Contains("ProxmoxTagsAtQueue", StringComparer.OrdinalIgnoreCase) &&
                    migratedColumns.Contains("ProxmoxTagsAtQueue", StringComparer.OrdinalIgnoreCase);
                var missingReceiptColumns = table == "MigrationQueueItems"
                    ? GuestQueueVerificationReceipt.QueueColumns.Where(c => !columns.Contains(c, StringComparer.OrdinalIgnoreCase)).ToArray()
                    : Array.Empty<string>();
                var expectedColumns = migratedColumns.Where(column =>
                    !missingReceiptColumns.Contains(column, StringComparer.OrdinalIgnoreCase) &&
                    !(legacyUnmapChoice && string.Equals(column,
                        "UnmapSourceVmdksAtQueue", StringComparison.OrdinalIgnoreCase)) &&
                    !(legacyTags && string.Equals(column,
                        "ProxmoxTagsAtQueue", StringComparison.OrdinalIgnoreCase))).ToList();
                if (comparable.Count == 0 || comparable.Count != expectedColumns.Count ||
                    !comparable.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expectedColumns))
                    throw new InvalidOperationException($"Cutover blocked: schema differs for {table}.");

                var fields = string.Join(", ", comparable.Select(c => "\"" + c.Replace("\"", "\"\"") + "\""));
                var name = "\"" + table.Replace("\"", "\"\"") + "\"";
                var legacyCount = await CountAsync(connection, $"SELECT COUNT(*) FROM legacy.{name};", cancellationToken);
                var migratedCount = await CountAsync(connection, $"SELECT COUNT(*) FROM main.{name};", cancellationToken);
                if (legacyCount != migratedCount)
                    throw new InvalidOperationException($"Cutover blocked: row count differs for {table}.");
                if (legacyUnmapChoice && await CountAsync(connection,
                        "SELECT COUNT(*) FROM main.\"MigrationQueueItems\" WHERE \"UnmapSourceVmdksAtQueue\" != 0;",
                        cancellationToken) != 0)
                    throw new InvalidOperationException("Cutover blocked: legacy VMDK unmap choices were not initialized to false.");
                if (legacyTags && await CountAsync(connection,
                        "SELECT COUNT(*) FROM main.\"MigrationQueueItems\" WHERE \"ProxmoxTagsAtQueue\" IS NOT NULL;",
                        cancellationToken) != 0)
                    throw new InvalidOperationException("Cutover blocked: legacy Proxmox tags were not initialized to null.");

                foreach (var column in missingReceiptColumns.Where(c => migratedColumns.Contains(c, StringComparer.OrdinalIgnoreCase)))
                    if (await CountAsync(connection, $"SELECT COUNT(*) FROM main.{name} WHERE \"{column}\" IS NOT NULL;", cancellationToken) != 0)
                        throw new InvalidOperationException("Cutover blocked: legacy guest verification receipts must be null.");

                // EXCEPT is set-based; COUNT also guards row multiplicity totals.
                foreach (var sql in new[]
                {
                    $"SELECT EXISTS(SELECT {fields} FROM legacy.{name} EXCEPT SELECT {fields} FROM main.{name});",
                    $"SELECT EXISTS(SELECT {fields} FROM main.{name} EXCEPT SELECT {fields} FROM legacy.{name});"
                })
                    if (await CountAsync(connection, sql, cancellationToken) != 0)
                        throw new InvalidOperationException($"Cutover blocked: row contents differ for {table}.");
            }
            await using var integrity = connection.CreateCommand();
            integrity.CommandText = "PRAGMA main.integrity_check;";
            var result = (string?)await integrity.ExecuteScalarAsync(cancellationToken);
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Cutover blocked: destination SQLite integrity failed.");
        }
        finally
        {
            await using var detach = connection.CreateCommand();
            detach.CommandText = "DETACH DATABASE legacy;";
            await detach.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private static async Task<List<string>> GetColumnsAsync(
        SqliteConnection db, string schema, string table, CancellationToken ct)
    {
        await using var command = db.CreateCommand();
        command.CommandText = $"PRAGMA {schema}.table_info(\"{table.Replace("\"", "\"\"")}\");";
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            columns.Add(reader.GetString(1));
        return columns;
    }

    private static async Task<long> CountAsync(
        SqliteConnection db, string commandText, CancellationToken ct)
    {
        await using var command = db.CreateCommand();
        command.CommandText = commandText;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }
}
}

// ===== MigrationStoreOwnership.cs (original declarations) =====
namespace BareProx.Services.Migration.Database
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using Microsoft.Data.Sqlite;


/// <summary>
/// Durable, migration-database-local writer ownership state.
/// Staging must never replay the legacy source after the migration store
/// becomes authoritative. This class does not perform or enable cutover.
/// Only a startup coordinator that has stopped all migration consumers,
/// copied and verified the rows and routed every migration writer may call
/// MarkCutoverCompleteAsync. No marker is stored in the application database.
/// </summary>
public static class MigrationStoreOwnership
{
    private const string MetadataTable = "MigrationStoreOwnership";
    private const string OwnershipKey = "migration-writer";

    public static async Task<bool> IsCutoverCompleteAsync(
        string databasePath, CancellationToken cancellationToken = default)
    {
        var path = Path.GetFullPath(databasePath);
        if (!File.Exists(path))
            return false;

        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await db.OpenAsync(cancellationToken);

        await using var check = db.CreateCommand();
        check.CommandText =
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name LIMIT 1;";
        check.Parameters.AddWithValue("$name", MetadataTable);
        if (await check.ExecuteScalarAsync(cancellationToken) is null)
            return false;

        await using var read = db.CreateCommand();
        read.CommandText =
            "SELECT State FROM MigrationStoreOwnership WHERE Name=$name LIMIT 1;";
        read.Parameters.AddWithValue("$name", OwnershipKey);
        var state = (string?)await read.ExecuteScalarAsync(cancellationToken);
        if (state is null)
            return false;
        if (state != "CutoverComplete")
            throw new InvalidOperationException(
                "Unknown migration database ownership state. Refusing legacy staging.");
        return true;
    }

    /// <summary>
    /// Must be called only by the final coordinated startup cutover, with
    /// migration workers stopped and after full source/destination parity
    /// verification. A marker must never be written as a staging side effect.
    /// </summary>
    public static async Task MarkCutoverCompleteAsync(
        string databasePath, CancellationToken cancellationToken = default)
    {
        var path = Path.GetFullPath(databasePath);
        if (!File.Exists(path))
            throw new InvalidOperationException("Migration database does not exist.");

        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        await db.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)
            await db.BeginTransactionAsync(cancellationToken);

        await using (var create = db.CreateCommand())
        {
            create.Transaction = transaction;
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS MigrationStoreOwnership (
                    Name TEXT NOT NULL PRIMARY KEY,
                    State TEXT NOT NULL
                );
                """;
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var existing = db.CreateCommand())
        {
            existing.Transaction = transaction;
            existing.CommandText =
                "SELECT State FROM MigrationStoreOwnership WHERE Name=$name;";
            existing.Parameters.AddWithValue("$name", OwnershipKey);
            var state = (string?)await existing.ExecuteScalarAsync(cancellationToken);
            if (state != null && state != "CutoverComplete")
                throw new InvalidOperationException(
                    "Unknown migration database ownership state.");
        }

        await using (var write = db.CreateCommand())
        {
            write.Transaction = transaction;
            write.CommandText = """
                INSERT INTO MigrationStoreOwnership (Name, State)
                VALUES ($name, 'CutoverComplete')
                ON CONFLICT(Name) DO UPDATE SET State='CutoverComplete';
                """;
            write.Parameters.AddWithValue("$name", OwnershipKey);
            await write.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
}
