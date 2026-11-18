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
using BareProx.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace BareProx.Services.Migration;

// Additive feature upgrade only in the existing dedicated migration SQLite store.
internal static class MigrationGuestPrepSchema
{
    internal const int Version = 3;
    internal const string Feature = "GuestPrepD3";
    internal static async Task UpgradeAsync(MigrationDbContext db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        await db.Database.ExecuteSqlRawAsync(Ddl, ct);
        var applied = await db.Set<MigrationGuestPrepFeatureVersion>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Name == Feature, ct);
        if (applied is not null && applied.Version is not (1 or 2 or Version))
            throw new InvalidOperationException("Unsupported GuestPrep feature schema version.");
        await UpgradeVerificationReceiptsAsync(db, ct);
        // Verify actual structure even when the version row already exists.
        await VerifyAsync(db, ct);
        if (applied is null)
        {
            db.Add(new MigrationGuestPrepFeatureVersion { Name = Feature, Version = Version });
            await db.SaveChangesAsync(ct);
        }
        else if (applied.Version != Version)
            await db.Set<MigrationGuestPrepFeatureVersion>().Where(x => x.Name == Feature)
                .ExecuteUpdateAsync(up => up.SetProperty(x => x.Version, Version), ct);
        await tx.CommitAsync(ct);
    }

    private static async Task UpgradeVerificationReceiptsAsync(MigrationDbContext db, CancellationToken ct)
    {
        async Task EnsureNullableColumn(string table, string column, string type)
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
            cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}';";
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) == 0)
                await db.Database.ExecuteSqlRawAsync(
                    $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {type};", ct);
        }
        foreach (var column in GuestQueueVerificationReceipt.QueueColumns)
            await EnsureNullableColumn("MigrationQueueItems", column,
                column is nameof(MigrationQueueItem.GuestVerifiedProcessId) or nameof(MigrationQueueItem.GuestResolvedLegacySata) ? "INTEGER" : "TEXT");
        await EnsureNullableColumn("MigrationGuestVerificationSessions", "AttestationJson", "TEXT");
        await EnsureNullableColumn("MigrationGuestVerificationSessions", "CredentialFingerprint", "TEXT");

        // Cover ExecuteUpdate, tracked writes, credential scrubbing and explicit
        // requeue transitions. A new consumed proof is installed in a separate
        // statement inside the same queue transaction, after credentials change.
        var clear = string.Join(", ", GuestQueueVerificationReceipt.QueueColumns.Select(c => $"\"{c}\" = NULL"));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS \"TR_MigrationQueueItems_ClearGuestVerification\";", ct);
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TRIGGER "TR_MigrationQueueItems_ClearGuestVerification"
            AFTER UPDATE OF "GuestUsername", "EncryptedGuestPassword", "Uuid", "VmxPath",
                "OsType", "TemplateIdAtQueue", "TemplateVersionAtQueue", "TemplatePlanJsonAtQueue", "Status"
            ON "MigrationQueueItems"
            WHEN OLD."GuestUsername" IS NOT NEW."GuestUsername"
                OR OLD."EncryptedGuestPassword" IS NOT NEW."EncryptedGuestPassword"
                OR OLD."Uuid" IS NOT NEW."Uuid" OR OLD."VmxPath" IS NOT NEW."VmxPath"
                OR OLD."OsType" IS NOT NEW."OsType"
                OR OLD."TemplateIdAtQueue" IS NOT NEW."TemplateIdAtQueue"
                OR OLD."TemplateVersionAtQueue" IS NOT NEW."TemplateVersionAtQueue"
                OR OLD."TemplatePlanJsonAtQueue" IS NOT NEW."TemplatePlanJsonAtQueue"
                OR (NEW."Status" IN ('Queued', 'AutomationPending') AND OLD."Status" NOT IN ('Queued', 'AutomationPending'))
            BEGIN
                UPDATE "MigrationQueueItems" SET {clear} WHERE "Id" = NEW."Id";
            END;
            """, ct);
    }

    private static async Task VerifyAsync(MigrationDbContext db, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        async Task<List<object[]>> Read(string sql)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<object[]>();
            while (await reader.ReadAsync(ct))
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add(values);
            }
            return rows;
        }
        static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        foreach (var entity in db.Model.GetEntityTypes().Where(e =>
            e.ClrType.Name.StartsWith("MigrationGuest", StringComparison.Ordinal)))
        {
            var table = entity.GetTableName()!;
            var store = StoreObjectIdentifier.Table(table, entity.GetSchema());
            var columns = await Read("PRAGMA table_info(" + Quote(table) + ");");
            var key = entity.FindPrimaryKey()!.Properties;
            foreach (var p in entity.GetProperties())
            {
                var column = p.GetColumnName(store)!;
                var row = columns.SingleOrDefault(c => (string)c[1] == column);
                var ordinal = key.Contains(p) ? key.ToList().IndexOf(p) + 1 : 0;
                if (row is null || !string.Equals((string)row[2], p.GetColumnType(), StringComparison.OrdinalIgnoreCase) ||
                    Convert.ToInt32(row[3]) != (p.IsNullable ? 0 : 1) || Convert.ToInt32(row[5]) != ordinal)
                    throw new InvalidOperationException("GuestPrep schema column/key mismatch: " + table + "." + column);
            }
            if (columns.Count(c => Convert.ToInt32(c[5]) > 0) != key.Count)
                throw new InvalidOperationException("GuestPrep schema primary key mismatch: " + table);
            var indexes = await Read("PRAGMA index_list(" + Quote(table) + ");");
            foreach (var index in entity.GetIndexes())
            {
                var name = index.GetDatabaseName()!;
                var row = indexes.SingleOrDefault(i => (string)i[1] == name);
                if (row is null || (Convert.ToInt32(row[2]) != 0) != index.IsUnique || Convert.ToInt32(row[4]) != 0)
                    throw new InvalidOperationException("GuestPrep schema index mismatch: " + name);
                var indexed = await Read("PRAGMA index_info(" + Quote(name) + ");");
                if (!indexed.OrderBy(i => Convert.ToInt32(i[0])).Select(i => (string)i[2])
                    .SequenceEqual(index.Properties.Select(p => p.GetColumnName(store)!)))
                    throw new InvalidOperationException("GuestPrep schema index columns mismatch: " + name);
            }
            var foreignKeys = await Read("PRAGMA foreign_key_list(" + Quote(table) + ");");
            var expectedForeignKeys = entity.GetForeignKeys().ToArray();
            if (foreignKeys.GroupBy(f => Convert.ToInt32(f[0])).Count() != expectedForeignKeys.Length)
                throw new InvalidOperationException("GuestPrep schema foreign key count mismatch: " + table);
            foreach (var fk in expectedForeignKeys)
            {
                var principal = fk.PrincipalEntityType.GetTableName()!;
                var principalStore = StoreObjectIdentifier.Table(principal, fk.PrincipalEntityType.GetSchema());
                var found = foreignKeys.GroupBy(f => Convert.ToInt32(f[0])).Any(group =>
                    group.Count() == fk.Properties.Count && group.OrderBy(f => Convert.ToInt32(f[1])).Select((f, i) =>
                        (string)f[2] == principal && (string)f[3] == fk.Properties[i].GetColumnName(store) &&
                        (string)f[4] == fk.PrincipalKey.Properties[i].GetColumnName(principalStore) &&
                        (string)f[6] == "RESTRICT").All(ok => ok));
                if (!found) throw new InvalidOperationException("GuestPrep schema foreign key mismatch: " + table);
            }
        }
    }

    private const string Ddl = """
CREATE TABLE IF NOT EXISTS "MigrationGuestPrepFeatureVersions" (
    "Name" TEXT NOT NULL,
    "Version" INTEGER NOT NULL,
    PRIMARY KEY ("Name")
);
CREATE TABLE IF NOT EXISTS "MigrationGuestVerificationSessions" (
    "ProofHash" TEXT NOT NULL,
    "Actor" TEXT NOT NULL,
    "BiosUuid" TEXT NOT NULL,
    "Username" TEXT NOT NULL,
    "EncryptedPassword" TEXT NOT NULL,
    "VcenterAuthority" TEXT NOT NULL,
    "VcenterVmId" TEXT NOT NULL,
    "SettingsFingerprint" TEXT NOT NULL,
    "Provider" TEXT NOT NULL,
    "VerifiedUtc" TEXT NOT NULL,
    "ExpiresUtc" TEXT NOT NULL,
    "ConsumedUtc" TEXT,
    "RevokedUtc" TEXT,
    "AttestationJson" TEXT,
    "CredentialFingerprint" TEXT,
    PRIMARY KEY ("ProofHash")
);
CREATE INDEX IF NOT EXISTS "IX_MigrationGuestVerificationSessions_ExpiresUtc" ON "MigrationGuestVerificationSessions" ("ExpiresUtc");
CREATE TABLE IF NOT EXISTS "MigrationGuestDiscoveryRuns" (
    "Id" TEXT NOT NULL,
    "SessionHash" TEXT NOT NULL,
    "Provider" TEXT NOT NULL,
    "SchemaVersion" INTEGER NOT NULL,
    "ProviderVersion" TEXT NOT NULL,
    "Nonce" TEXT NOT NULL,
    "StartedUtc" TEXT NOT NULL,
    "DeadlineUtc" TEXT NOT NULL,
    "FinishedUtc" TEXT,
    "ProcessId" INTEGER,
    "Status" TEXT NOT NULL,
    "OutcomeCode" TEXT NOT NULL,
    "FailedStage" TEXT,
    "CleanupCode" TEXT,
    "TemporaryDirectory" TEXT,
    "ObservedUtc" TEXT,
    "SourceFingerprint" TEXT,
    PRIMARY KEY ("Id"),
    FOREIGN KEY ("SessionHash") REFERENCES "MigrationGuestVerificationSessions" ("ProofHash") ON DELETE RESTRICT
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_MigrationGuestDiscoveryRuns_SessionHash" ON "MigrationGuestDiscoveryRuns" ("SessionHash");
CREATE TABLE IF NOT EXISTS "MigrationGuestDiscoverySections" (
    "RunId" TEXT NOT NULL,
    "SectionId" TEXT NOT NULL,
    "Complete" INTEGER NOT NULL,
    "ReasonCode" TEXT NOT NULL,
    PRIMARY KEY ("RunId", "SectionId"),
    FOREIGN KEY ("RunId") REFERENCES "MigrationGuestDiscoveryRuns" ("Id") ON DELETE RESTRICT
);
CREATE TABLE IF NOT EXISTS "MigrationGuestDiscoveryFacts" (
    "RunId" TEXT NOT NULL,
    "SectionId" TEXT NOT NULL,
    "Ordinal" INTEGER NOT NULL,
    "Name" TEXT NOT NULL,
    "Value" TEXT NOT NULL,
    PRIMARY KEY ("RunId", "SectionId", "Ordinal"),
    FOREIGN KEY ("RunId", "SectionId") REFERENCES "MigrationGuestDiscoverySections" ("RunId", "SectionId") ON DELETE RESTRICT
);
CREATE TABLE IF NOT EXISTS "MigrationGuestPrepPlanRevisions" (
    "QueueItemId" INTEGER NOT NULL,
    "Revision" INTEGER NOT NULL,
    "SchemaVersion" INTEGER NOT NULL,
    "Mode" TEXT NOT NULL,
    "Provider" TEXT NOT NULL,
    "ProviderVersion" TEXT NOT NULL,
    "DiscoveryRunId" TEXT,
    "BiosUuid" TEXT NOT NULL,
    "CanonicalVmxPath" TEXT NOT NULL,
    "VcenterAuthority" TEXT,
    "VcenterVmId" TEXT,
    "SettingsFingerprint" TEXT,
    "Actor" TEXT NOT NULL,
    "CreatedUtc" TEXT NOT NULL,
    "SourceShutdownAuthorized" INTEGER NOT NULL,
    "SourceFingerprint" TEXT,
    "TargetFingerprint" TEXT NOT NULL,
    "PlanDigest" TEXT NOT NULL,
    "QueueFingerprint" TEXT NOT NULL,
    "MigrationSelectionId" INTEGER NOT NULL,
    "ClusterId" INTEGER NOT NULL,
    "ProxmoxHostId" INTEGER NOT NULL,
    "StorageIdentifier" TEXT NOT NULL,
    "SelectedNetappVolumeId" INTEGER,
    "TargetVmId" INTEGER NOT NULL,
    "TargetName" TEXT NOT NULL,
    "CpuType" TEXT,
    "OsType" TEXT,
    "Uefi" INTEGER NOT NULL,
    "MemoryMiB" INTEGER,
    "Sockets" INTEGER,
    "Cores" INTEGER,
    "ScsiController" TEXT,
    "OutputDiskMode" INTEGER,
    "PrepareVirtio" INTEGER NOT NULL,
    "MountVirtioIso" INTEGER NOT NULL,
    "VirtioIsoName" TEXT,
    "DisksJson" TEXT NOT NULL,
    "NicsJson" TEXT NOT NULL,
    PRIMARY KEY ("QueueItemId", "Revision"),
    FOREIGN KEY ("DiscoveryRunId") REFERENCES "MigrationGuestDiscoveryRuns" ("Id") ON DELETE RESTRICT
);
CREATE INDEX IF NOT EXISTS "IX_MigrationGuestPrepPlanRevisions_DiscoveryRunId" ON "MigrationGuestPrepPlanRevisions" ("DiscoveryRunId");
CREATE TABLE IF NOT EXISTS "MigrationGuestPrepPlanOperations" (
    "QueueItemId" INTEGER NOT NULL,
    "Revision" INTEGER NOT NULL,
    "Operation" TEXT NOT NULL,
    "Selected" INTEGER NOT NULL,
    "Phase" TEXT NOT NULL,
    "Assessment" TEXT NOT NULL,
    "ReasonCode" TEXT NOT NULL,
    PRIMARY KEY ("QueueItemId", "Revision", "Operation"),
    FOREIGN KEY ("QueueItemId", "Revision") REFERENCES "MigrationGuestPrepPlanRevisions" ("QueueItemId", "Revision") ON DELETE RESTRICT
);
CREATE TABLE IF NOT EXISTS "MigrationGuestPrepPlanPreconditions" (
    "QueueItemId" INTEGER NOT NULL,
    "Revision" INTEGER NOT NULL,
    "Operation" TEXT NOT NULL,
    "Ordinal" INTEGER NOT NULL,
    "Kind" TEXT NOT NULL,
    "ExpectedValue" TEXT NOT NULL,
    PRIMARY KEY ("QueueItemId", "Revision", "Operation", "Ordinal"),
    FOREIGN KEY ("QueueItemId", "Revision", "Operation") REFERENCES "MigrationGuestPrepPlanOperations" ("QueueItemId", "Revision", "Operation") ON DELETE RESTRICT
);
CREATE TABLE IF NOT EXISTS "MigrationGuestPrepPlanHeads" (
    "QueueItemId" INTEGER NOT NULL,
    "Revision" INTEGER NOT NULL,
    PRIMARY KEY ("QueueItemId"),
    FOREIGN KEY ("QueueItemId", "Revision") REFERENCES "MigrationGuestPrepPlanRevisions" ("QueueItemId", "Revision") ON DELETE RESTRICT
);
CREATE INDEX IF NOT EXISTS "IX_MigrationGuestPrepPlanHeads_QueueItemId_Revision" ON "MigrationGuestPrepPlanHeads" ("QueueItemId", "Revision");
CREATE TABLE IF NOT EXISTS "MigrationGuestPrepOperationResults" (
    "QueueItemId" INTEGER NOT NULL,
    "Revision" INTEGER NOT NULL,
    "Operation" TEXT NOT NULL,
    "AttemptToken" TEXT NOT NULL,
    "Sequence" INTEGER NOT NULL,
    "State" TEXT NOT NULL,
    "ReasonCode" TEXT NOT NULL,
    "ObservedUtc" TEXT NOT NULL,
    PRIMARY KEY ("QueueItemId", "Revision", "Operation", "AttemptToken", "Sequence"),
    FOREIGN KEY ("QueueItemId", "Revision", "Operation") REFERENCES "MigrationGuestPrepPlanOperations" ("QueueItemId", "Revision", "Operation") ON DELETE RESTRICT
);
""";
}
