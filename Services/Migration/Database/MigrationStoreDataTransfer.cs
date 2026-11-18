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
/// Offline-only transfer of migration-owned rows into an already-created
/// migration SQLite schema. Never writes to the source database, never drops
/// tables, and is not invoked from startup or any migration runner.
/// A caller must first quiesce all migration writers and supply a verified
/// backup of the source database. Cutover is deliberately separate.
/// </summary>
public static class MigrationStoreDataTransfer
{
    private static readonly string[] Tables =
    {
        "MigrationSelections",
        "MigrationQueueItems",
        "MigrationRunLeases",
        "MigrationQueueLogs",
        "MigrationVCenterSettings",
        "MigrationTemplateRevisions"
    };

    public static async Task<MigrationStoreTransferResult> CopyAsync(
        string sourceFile, string destinationFile, CancellationToken ct = default,
        bool refreshUncommittedStaging = false)
    {
        var src = Path.GetFullPath(sourceFile);
        var dst = Path.GetFullPath(destinationFile);
        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Migration source and destination must differ.");
        if (!File.Exists(src) || !File.Exists(dst))
            throw new InvalidOperationException("Both existing SQLite databases are required; no database is created.");

        var cs = new SqliteConnectionStringBuilder { DataSource = dst, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
        await using var connection = new SqliteConnection(cs);
        await connection.OpenAsync(ct);
        // ATTACH is outside the transaction. Pass the native absolute path:
// SQLite on Windows does not consistently resolve file:///C:/... URIs
// supplied as ATTACH parameters (SQLITE_CANTOPEN 14).
// This code issues SELECT/PRAGMA reads only against legacy; all writes
// explicitly target main within the destination transaction.
        await using (var attach = connection.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $path AS legacy;";
            attach.Parameters.AddWithValue("$path", src);
            await attach.ExecuteNonQueryAsync(ct);
        }

        var results = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            // A single destination transaction copies all six tables or rolls
            // back on any mismatch, cancellation or error. The operator must
            // quiesce all source migration writers before invoking this helper.
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            try
            {
                if (refreshUncommittedStaging)
                {
                    // This is only a disposable, pre-cutover staging store.
                    // Delete and repopulate inside the SAME transaction so a
                    // failed transfer leaves all earlier rows intact.
                    foreach (var name in Tables.Reverse())
                    {
                        await using var delete = connection.CreateCommand();
                        delete.Transaction = transaction;
                        delete.CommandText = "DELETE FROM main.[" + name + "];";
                        await delete.ExecuteNonQueryAsync(ct);
                    }
                }

                foreach (var table in Tables)
                {
                    var sourceColumns = await ColumnsAsync(connection, transaction, "legacy", table, ct);
                    var targetColumns = await ColumnsAsync(connection, transaction, "main", table, ct);
                    // Legacy MainDB MigrationSelections contains two retired
                    // native flags. Project only columns owned by the current
                    // dedicated model; still refuse any other schema mismatch.
                    var columnsToTransfer = MigrationRetiredNativeSettings.TransferColumns(
                        table, sourceColumns);
                    // A legacy MainDB has no per-job unmap choice. Dedicated
                    // migration rows default to false until explicitly queued.
                    bool legacyUnmapChoice = table == "MigrationQueueItems" &&
                        !columnsToTransfer.Contains("UnmapSourceVmdksAtQueue", StringComparer.OrdinalIgnoreCase) &&
                        targetColumns.Contains("UnmapSourceVmdksAtQueue", StringComparer.OrdinalIgnoreCase);
                    bool legacyTags = table == "MigrationQueueItems" &&
                        !columnsToTransfer.Contains("ProxmoxTagsAtQueue", StringComparer.OrdinalIgnoreCase) &&
                        targetColumns.Contains("ProxmoxTagsAtQueue", StringComparer.OrdinalIgnoreCase);
                    var missingReceiptColumns = table == "MigrationQueueItems"
                        ? MigrationStoreSchemaBootstrap.GuestVerificationColumns.Where(c => !sourceColumns.Contains(c, StringComparer.OrdinalIgnoreCase)).ToArray()
                        : Array.Empty<string>();
                    var expectedTargetColumns = targetColumns.Where(column =>
                        !missingReceiptColumns.Contains(column, StringComparer.OrdinalIgnoreCase) &&
                        !(legacyUnmapChoice && string.Equals(column,
                            "UnmapSourceVmdksAtQueue", StringComparison.OrdinalIgnoreCase)) &&
                        !(legacyTags && string.Equals(column,
                            "ProxmoxTagsAtQueue", StringComparison.OrdinalIgnoreCase))).ToList();
                    if (columnsToTransfer.Count == 0 ||
                        columnsToTransfer.Count != expectedTargetColumns.Count ||
                        !columnsToTransfer.ToHashSet(StringComparer.OrdinalIgnoreCase)
                            .SetEquals(expectedTargetColumns))
                        throw new InvalidOperationException(
                            $"Schema mismatch for {table}. Transfer stopped before cutover.");

                    var quoted = "\"" + table + "\"";
                    if (table == "MigrationQueueItems")
                    {
                        // Reject incompatible historical values before copying
                        // any queue rows; do not coerce source-owned choices.
                        if (!legacyUnmapChoice &&
                            columnsToTransfer.Contains("UnmapSourceVmdksAtQueue",
                                StringComparer.OrdinalIgnoreCase) &&
                            await ScalarAsync(connection, transaction,
                                "SELECT COUNT(*) FROM legacy.\"MigrationQueueItems\" " +
                                "WHERE \"UnmapSourceVmdksAtQueue\" IS NULL;", ct) != 0)
                            throw new InvalidOperationException(
                                "Legacy MigrationQueueItems contains NULL VMDK unmap choices; " +
                                "cutover requires operator review.");

                        // The legacy ProxmoxTagsAtQueue column may be absent.
                        // It can only be omitted if the destination permits NULL.
                        if (legacyTags)
                        {
                            await using var metadata = connection.CreateCommand();
                            metadata.Transaction = transaction;
                            metadata.CommandText =
                                "PRAGMA main.table_info(\"MigrationQueueItems\");";
                            await using var fields = await metadata.ExecuteReaderAsync(ct);
                            while (await fields.ReadAsync(ct))
                            {
                                if (string.Equals(fields.GetString(1), "ProxmoxTagsAtQueue",
                                        StringComparison.OrdinalIgnoreCase) &&
                                    fields.GetInt64(3) != 0)
                                    throw new InvalidOperationException(
                                        "Dedicated MigrationQueueItems.ProxmoxTagsAtQueue is NOT NULL " +
                                        "but legacy rows have no tags; cutover stopped before copying.");
                            }
                        }
                    }
                    var sourceCount = await ScalarAsync(connection, transaction, $"SELECT COUNT(*) FROM legacy.{quoted};", ct);
                    var destinationCount = await ScalarAsync(connection, transaction, $"SELECT COUNT(*) FROM main.{quoted};", ct);
                    // Outside an explicitly requested staging refresh, refuse
                    // existing rows rather than merging or overwriting them.
                    if (destinationCount != 0)
                        throw new InvalidOperationException($"Destination {table} is not empty; refusing unsafe replay.");

                    var columnList = string.Join(", ", columnsToTransfer.Select(c => "\"" + c + "\""));
                    // Legacy MainDB can lack this opt-in flag. New dedicated
                    // EF-created tables make it NOT NULL without a SQL DEFAULT,
                    // so an omitted column fails with SQLITE_CONSTRAINT_NOTNULL.
                    // Supply false explicitly only for legacy rows without it.
                    var insertColumns = legacyUnmapChoice
                        ? columnList + ", \"UnmapSourceVmdksAtQueue\""
                        : columnList;
                    var selectColumns = legacyUnmapChoice
                        ? columnList + ", 0"
                        : columnList;
                    await using var copy = connection.CreateCommand();
                    copy.Transaction = transaction;
                    copy.CommandText = $"INSERT INTO main.{quoted} ({insertColumns}) SELECT {selectColumns} FROM legacy.{quoted};";
                    await copy.ExecuteNonQueryAsync(ct);
                    foreach (var column in missingReceiptColumns.Where(c => targetColumns.Contains(c, StringComparer.OrdinalIgnoreCase)))
                        if (await ScalarAsync(connection, transaction, $"SELECT COUNT(*) FROM main.{quoted} WHERE \"{column}\" IS NOT NULL;", ct) != 0)
                            throw new InvalidOperationException("Legacy queue receipts must be initialized to null.");
                    var copiedCount = await ScalarAsync(connection, transaction, $"SELECT COUNT(*) FROM main.{quoted};", ct);
                    if (copiedCount != sourceCount)
                        throw new InvalidOperationException($"Count mismatch after copying {table}.");

                    // Counts alone cannot detect altered row content. Compare
                    // all columns in both directions before committing. EXCEPT
                    // uses SQLite value comparison and handles NULL values.
                    var escapedColumns = string.Join(", ", columnsToTransfer.Select(c => "\"" + c + "\""));
                    var difference = await ScalarAsync(connection, transaction,
                        $"SELECT EXISTS(SELECT {escapedColumns} FROM legacy.{quoted} EXCEPT SELECT {escapedColumns} FROM main.{quoted});", ct);
                    var reverseDifference = await ScalarAsync(connection, transaction,
                        $"SELECT EXISTS(SELECT {escapedColumns} FROM main.{quoted} EXCEPT SELECT {escapedColumns} FROM legacy.{quoted});", ct);
                    if (difference != 0 || reverseDifference != 0)
                        throw new InvalidOperationException($"Content mismatch after copying {table}.");
                    if (legacyUnmapChoice && await ScalarAsync(connection, transaction,
                            "SELECT COUNT(*) FROM main.\"MigrationQueueItems\" WHERE \"UnmapSourceVmdksAtQueue\" != 0;", ct) != 0)
                        throw new InvalidOperationException("Legacy VMDK unmap choices were not initialized to false.");
                    if (legacyTags && await ScalarAsync(connection, transaction,
                            "SELECT COUNT(*) FROM main.\"MigrationQueueItems\" WHERE \"ProxmoxTagsAtQueue\" IS NOT NULL;", ct) != 0)
                        throw new InvalidOperationException("Legacy migration tags were not initialized to null.");
                    results.Add(table, copiedCount);
                }
                // This checks the destination's SQLite structural integrity.
                // Content parity alone would miss broken foreign-key constraints.
                await using (var foreignKeys = connection.CreateCommand())
                {
                    foreignKeys.Transaction = transaction;
                    foreignKeys.CommandText = "PRAGMA main.foreign_key_check;";
                    await using var violations = await foreignKeys.ExecuteReaderAsync(ct);
                    if (await violations.ReadAsync(ct))
                        throw new InvalidOperationException("Migration database foreign-key check failed.");
                }
                // Check complete SQLite b-tree/index consistency before
                // accepting the copied data. This is in addition to FK and
                // bidirectional row-value verification.
                await using (var integrity = connection.CreateCommand())
                {
                    integrity.Transaction = transaction;
                    integrity.CommandText = "PRAGMA main.integrity_check;";
                    await using var report = await integrity.ExecuteReaderAsync(ct);
                    if (!await report.ReadAsync(ct) ||
                        !string.Equals(report.GetString(0), "ok", StringComparison.OrdinalIgnoreCase) ||
                        await report.ReadAsync(ct))
                        throw new InvalidOperationException("Migration database integrity check failed.");
                }
                await transaction.CommitAsync(ct);
                return new MigrationStoreTransferResult(results);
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
    }

    private static async Task<List<string>> ColumnsAsync(SqliteConnection db, SqliteTransaction tx,
        string schema, string table, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA {schema}.table_info(\"{table}\");";
        var columns = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            columns.Add(reader.GetString(1));
        return columns;
    }

    private static async Task<long> ScalarAsync(SqliteConnection db, SqliteTransaction tx,
        string sql, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }
}

public sealed record MigrationStoreTransferResult(IReadOnlyDictionary<string, long> CopiedRows);
