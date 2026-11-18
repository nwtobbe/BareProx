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
using Microsoft.EntityFrameworkCore.Storage;

namespace BareProx.Services.Migration;

/// <summary>
/// Production migration-store provisioning. This never writes to ApplicationDbContext:
/// the source database stays the system of record until every migration consumer
/// has been switched to MigrationDbContext. No automatic cutover occurs here.
/// </summary>
public sealed class MigrationDatabaseProvisioner
{
    private readonly IDbContextFactory<MigrationDbContext> _factory;

    public MigrationDatabaseProvisioner(IDbContextFactory<MigrationDbContext> factory)
        => _factory = factory;

    /// <summary>
    /// Creates the dedicated database schema directly from the migration-only
    /// EF model, with no backup, identity or infrastructure entities.
    /// Called only by the guarded migration-database initialization phase.
    /// </summary>
    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        if (!db.Database.IsSqlite())
            throw new InvalidOperationException("Dedicated migration database requires SQLite.");
        await db.Database.EnsureCreatedAsync(cancellationToken);
        await EnsureQueueOptionsAsync(db, cancellationToken);
        await MigrationMacAddresses.EnsureSchemaAsync(db, cancellationToken);
        await MigrationGuestPrepSchema.UpgradeAsync(db, cancellationToken);
        await GuestVerificationStore.HousekeepAsync(db, cancellationToken);

        // Independent per-cluster VMID suggestion preference. This table
        // does not exist in legacy MainDB, is never part of legacy replay,
        // and never modifies existing MigrationSelections or queue records.
        // EnsureCreated covers first install; CREATE IF NOT EXISTS upgrades
        // existing owned migration SQLite databases without copying data.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "MigrationVmIdPreferences" (
                "ClusterId" INTEGER NOT NULL CONSTRAINT "PK_MigrationVmIdPreferences" PRIMARY KEY,
                "StartingVmId" INTEGER NOT NULL DEFAULT 300
            );
            """, cancellationToken);

        await EnsureDiskVerificationPreferencesAsync(db, cancellationToken);

        // EnsureCreated does not upgrade an existing dedicated database.
        // Introduce only this new migration-owned claim table using an
        // idempotent SQLite DDL upgrade; never touch the main database.
        // The table remains dormant until per-VM dispatch is implemented.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "MigrationNativeAttemptLeases" (
                "QueueItemId" INTEGER NOT NULL CONSTRAINT "PK_MigrationNativeAttemptLeases" PRIMARY KEY,
                "Token" TEXT NOT NULL,
                "Owner" TEXT NOT NULL,
                "SourceBiosUuid" TEXT NOT NULL,
                "SourceVmxPath" TEXT NOT NULL,
                "TargetVmId" INTEGER NOT NULL,
                "State" TEXT NOT NULL,
                "AcquiredUtc" TEXT NOT NULL
            );
            """, cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            """CREATE UNIQUE INDEX IF NOT EXISTS "IX_MigrationNativeAttemptLeases_SourceBiosUuid" ON "MigrationNativeAttemptLeases" ("SourceBiosUuid");""",
            cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            """CREATE UNIQUE INDEX IF NOT EXISTS "IX_MigrationNativeAttemptLeases_SourceVmxPath" ON "MigrationNativeAttemptLeases" ("SourceVmxPath");""",
            cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            """CREATE UNIQUE INDEX IF NOT EXISTS "IX_MigrationNativeAttemptLeases_TargetVmId" ON "MigrationNativeAttemptLeases" ("TargetVmId");""",
            cancellationToken);

        // Independent per-VM native OS execution owner; additive only.
        // Its separate row must survive crashes until the exact Done
        // attempt has been verified, never through a timed lease expiry.
        // No MainDB schema or backup/restore table is changed here.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "MigrationNativeExecutionLeases" (
                "QueueItemId" INTEGER NOT NULL CONSTRAINT "PK_MigrationNativeExecutionLeases" PRIMARY KEY,
                "AttemptToken" TEXT NOT NULL,
                "RunLeaseToken" TEXT NOT NULL,
                "WorkerOwner" TEXT NOT NULL,
                "Mode" TEXT NOT NULL,
                "AcquiredUtc" TEXT NOT NULL
            );
            """, cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            """CREATE UNIQUE INDEX IF NOT EXISTS "IX_MigrationNativeExecutionLeases_AttemptToken" ON "MigrationNativeExecutionLeases" ("AttemptToken");""",
            cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_MigrationNativeExecutionLeases_RunLeaseToken" ON "MigrationNativeExecutionLeases" ("RunLeaseToken");""",
            cancellationToken);

        // Dormant native VM cutover slot ownership lives only in the
        // dedicated migration SQLite file, never in MainDB.
        // No native worker consumes it until handoff/recovery is verified.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "MigrationNativeCutoverLeases" (
                "QueueItemId" INTEGER NOT NULL CONSTRAINT "PK_MigrationNativeCutoverLeases" PRIMARY KEY,
                "AttemptToken" TEXT NOT NULL,
                "BatchRunLeaseToken" TEXT NOT NULL,
                "Owner" TEXT NOT NULL,
                "ClusterId" INTEGER NOT NULL,
                "TargetVmId" INTEGER NOT NULL,
                "AcquiredUtc" TEXT NOT NULL
            );
            """, cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            """CREATE UNIQUE INDEX IF NOT EXISTS "IX_MigrationNativeCutoverLeases_AttemptToken" ON "MigrationNativeCutoverLeases" ("AttemptToken");""",
            cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_MigrationNativeCutoverLeases_ClusterId" ON "MigrationNativeCutoverLeases" ("ClusterId");""",
            cancellationToken);

        var source = db.Database.GetDbConnection();
        var path = new SqliteConnectionStringBuilder(source.ConnectionString).DataSource;
        // Migrate the dedicated SQLite schema on existing installations as
        // well as fresh installs. Do this before EF model-column verification,
        // before the migration store is routed to any active worker. Never
        // write to the main backup/restore database.
        await MigrationRetiredNativeSettings.DropFromDedicatedStoreAsync(
            path, cancellationToken);
        var status = await MigrationStoreSchemaInspector.InspectAsync(path, cancellationToken);
        if (!status.TablesPresent)
            throw new InvalidOperationException(
                "Dedicated migration database schema is incomplete: " + string.Join(", ", status.MissingTables));

        // Fail closed when the SQLite schema is missing a column required by
        // the current EF migration model; EnsureCreated never upgrades tables.
        await using (var check = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString()))
        {
            await check.OpenAsync(cancellationToken);
            foreach (var entity in db.Model.GetEntityTypes())
            {
                var table = entity.GetTableName();
                if (string.IsNullOrEmpty(table)) continue;
                var store = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(
                    table, entity.GetSchema());
                var expected = entity.GetProperties()
                    .Select(p => p.GetColumnName(store))
                    .Where(c => c != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await using var command = check.CreateCommand();
                command.CommandText = "PRAGMA table_info(\"" + table.Replace("\"", "\"\"") + "\");";
                await using var rows = await command.ExecuteReaderAsync(cancellationToken);
                while (await rows.ReadAsync(cancellationToken))
                    actual.Add(rows.GetString(1));
                if (actual.Count == 0 || !expected.All(actual.Contains))
                    throw new InvalidOperationException(
                        $"Dedicated migration store schema for {table} is missing EF columns; upgrade required.");
            }
        }

        // EnsureCreated does not apply schema upgrades to an existing store;
        // a distinct migration versioning strategy is required before future
        // MigrationDbContext entity changes can be shipped.
    }

    private static async Task EnsureQueueOptionsAsync(MigrationDbContext db, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = """
            SELECT COUNT(*) FROM pragma_table_info('MigrationQueueItems')
            WHERE name = 'UnmapSourceVmdksAtQueue';
            """;
        if (Convert.ToInt64(await command.ExecuteScalarAsync(ct)) == 0)
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "MigrationQueueItems"
                ADD COLUMN "UnmapSourceVmdksAtQueue" INTEGER NOT NULL DEFAULT 0;
                """, ct);

        command.CommandText = """
            SELECT COUNT(*) FROM pragma_table_info('MigrationQueueItems')
            WHERE name = 'ProxmoxTagsAtQueue';
            """;
        if (Convert.ToInt64(await command.ExecuteScalarAsync(ct)) == 0)
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "MigrationQueueItems"
                ADD COLUMN "ProxmoxTagsAtQueue" TEXT;
                """, ct);
        await transaction.CommitAsync(ct);
    }

    private static async Task EnsureDiskVerificationPreferencesAsync(MigrationDbContext db, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "MigrationDiskVerificationPreferences" (
                "ClusterId" INTEGER NOT NULL CONSTRAINT "PK_MigrationDiskVerificationPreferences" PRIMARY KEY,
                "Percent" INTEGER NOT NULL,
                "PercentHundredths" INTEGER,
                CONSTRAINT "CK_MigrationDiskVerificationPreferences_Percent" CHECK ("Percent" BETWEEN 0 AND 100),
                CONSTRAINT "CK_MigrationDiskVerificationPreferences_PercentHundredths" CHECK ("PercentHundredths" BETWEEN 0 AND 1000)
            );
            """, ct);

        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = """
            SELECT COUNT(*) FROM pragma_table_info('MigrationDiskVerificationPreferences')
            WHERE name = 'PercentHundredths';
            """;
        if (Convert.ToInt64(await command.ExecuteScalarAsync(ct)) == 0)
        {
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "MigrationDiskVerificationPreferences"
                ADD COLUMN "PercentHundredths" INTEGER
                    CONSTRAINT "CK_MigrationDiskVerificationPreferences_PercentHundredths"
                    CHECK ("PercentHundredths" BETWEEN 0 AND 1000);
                """, ct);
        }
        await transaction.CommitAsync(ct);
    }
}
