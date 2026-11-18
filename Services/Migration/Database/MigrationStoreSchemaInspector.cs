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

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace BareProx.Services.Migration;

/// <summary>
/// Read-only migration store schema inspection. Does not create tables, open
/// the application database, copy records, or permit an execution cutover.
/// Call only after a dedicated migration schema has been installed.
/// </summary>
public static class MigrationStoreSchemaInspector
{
    private static readonly string[] RequiredTables =
    {
        "MigrationSelections",
        "MigrationVmIdPreferences",
        "MigrationQueueItems",
        "MigrationRunLeases",
        "MigrationNativeAttemptLeases",
        "MigrationNativeCutoverLeases",
        "MigrationNativeExecutionLeases",
        "MigrationQueueLogs",
        "MigrationVCenterSettings",
        "MigrationTemplateRevisions"
    };

    public static async Task<MigrationStoreSchemaStatus> InspectAsync(
        string databasePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !System.IO.File.Exists(databasePath))
            return new MigrationStoreSchemaStatus(false, RequiredTables, "Migration database does not exist.");

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);

        var present = new HashSet<string>(System.StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            present.Add(reader.GetString(0));

        var missing = RequiredTables.Where(table => !present.Contains(table)).ToArray();
        if (missing.Length != 0)
            return new MigrationStoreSchemaStatus(false, missing, "Required migration tables are missing.");

        // A table-name-only check can incorrectly report an old/partial schema as
        // ready. Require the columns essential to preserving migration history.
        var requiredColumns = new Dictionary<string, string[]>(System.StringComparer.Ordinal)
        {
            ["MigrationQueueItems"] = new[] { "Id", "Name", "OutputDiskModeAtQueue" },
            ["MigrationQueueLogs"] = new[] { "Id", "ItemId", "ServerName", "Utc" },
            ["MigrationRunLeases"] = new[] { "Id", "Token", "Mode", "Owner" },
            ["MigrationNativeAttemptLeases"] = new[] { "QueueItemId", "Token", "Owner",
                "SourceBiosUuid", "SourceVmxPath", "TargetVmId", "State", "AcquiredUtc" },
            ["MigrationNativeExecutionLeases"] = new[] { "QueueItemId",
                "AttemptToken", "RunLeaseToken", "WorkerOwner", "Mode", "AcquiredUtc" },
            ["MigrationNativeCutoverLeases"] = new[] { "QueueItemId",
                "AttemptToken", "BatchRunLeaseToken", "Owner", "ClusterId", "TargetVmId", "AcquiredUtc" },
            ["MigrationSelections"] = new[] { "Id", "ClusterId", "ProxmoxHostId" },
            ["MigrationVmIdPreferences"] = new[] { "ClusterId", "StartingVmId" },
            ["MigrationVCenterSettings"] = new[] { "Id", "Server", "EncryptedPassword" },
            ["MigrationTemplateRevisions"] = new[] { "TemplateId", "Version", "PlanJson" }
        };
        var missingColumns = new List<string>();
        foreach (var table in requiredColumns)
        {
            await using var columnCommand = connection.CreateCommand();
            // Names above are constant, application-defined identifiers.
            columnCommand.CommandText = "PRAGMA table_info(\"" + table.Key + "\");";
            await using var columns = await columnCommand.ExecuteReaderAsync(ct);
            var presentColumns = new HashSet<string>(System.StringComparer.Ordinal);
            while (await columns.ReadAsync(ct))
                presentColumns.Add(columns.GetString(1));
            foreach (var required in table.Value)
                if (!presentColumns.Contains(required))
                    missingColumns.Add(table.Key + "." + required);
        }

        return new MigrationStoreSchemaStatus(
            missingColumns.Count == 0,
            missingColumns,
            missingColumns.Count == 0
                ? "Required tables and baseline columns exist; records and full schema parity not verified."
                : "Required migration schema columns are missing.");
    }
}

public sealed record MigrationStoreSchemaStatus(
    bool TablesPresent,
    IReadOnlyList<string> MissingTables,
    string Details);
