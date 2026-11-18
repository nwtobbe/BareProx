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

using BareProx.Services.Migration;
using Microsoft.Data.Sqlite;

if (args.Length != 3 || args[0] != "--offline-copy")
{
    Console.Error.WriteLine("Usage: dotnet run --project Tools/MigrationDbTransferTool -- --offline-copy <stopped-BareProx-source-db> <new-empty-destination-db>");
    return 2;
}
var source = Path.GetFullPath(args[1]);
var destination = Path.GetFullPath(args[2]);
if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("Source and destination must be different files.");
    return 2;
}
if (!File.Exists(source))
{
    Console.Error.WriteLine("Source database not found.");
    return 2;
}
if (File.Exists(destination))
{
    Console.Error.WriteLine("Destination already exists. Choose a NEW destination file; nothing was modified.");
    return 2;
}
Console.WriteLine("Offline test only. Stop BareProx, back up the source database and its WAL files first.");
Console.WriteLine("Source will be attached read-only. No application cutover or cleanup will occur.");

try
{
    // This tool creates a NEW destination file; it never overwrites a DB.
    var cs = new SqliteConnectionStringBuilder
    {
        DataSource = destination, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
    }.ToString();
    await using (var db = new SqliteConnection(cs))
        await db.OpenAsync();

    await MigrationStoreSchemaBootstrap.BootstrapAsync(source, destination);
    var report = await MigrationStoreDataTransfer.CopyAsync(source, destination);
    foreach (var table in report.CopiedRows)
        Console.WriteLine($"{table.Key}: {table.Value} records copied and compared");
    Console.WriteLine($"Offline copy completed: {destination}. DO NOT replace the live migration store with this test DB.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Offline copy failed (original database unchanged): " + ex.Message);
    Console.Error.WriteLine("Inspect or delete the new destination file before retrying with a different path.");
    return 1;
}
