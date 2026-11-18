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
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BareProx.Data.Migrations.MainDB
{
    /// <summary>
    /// The old VMware safety-snapshot controls were removed from migration.
    /// Preserve the historical queue flag as an explicitly NON-authoritative
    /// audit note before dropping its no-longer-used columns. An older schema
    /// migration seeded these flags to true even without snapshot creation.
    /// Never confuse the flag with proof of an actual VMware snapshot.
    /// </summary>
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261024103000_RetireVmwareSafetySnapshotColumns")]
    public partial class RetireVmwareSafetySnapshotColumns : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Logs survive ordinary queue-item deletion. Do not alter or
            // delete migration logs, protected attempts, ONTAP snapshots or
            // pre-existing schema migrations.
            migrationBuilder.Sql("""
                INSERT INTO "MigrationQueueLogs"
                    ("ItemId", "ServerName", "Utc", "Level", "Step", "Message")
                SELECT q."Id", q."Name",
                       STRFTIME('%Y-%m-%d %H:%M:%f', 'now'),
                       'Info', 'LegacySnapshotFlag',
                       'Archived legacy VmwareSafetySnapshotAtQueue=1. This was a seeded preference flag, NOT proof a VMware snapshot was created.'
                FROM "MigrationQueueItems" AS q
                WHERE q."VmwareSafetySnapshotAtQueue" = 1
                  AND NOT EXISTS (
                    SELECT 1
                    FROM "MigrationQueueLogs" AS l
                    WHERE l."ItemId" = q."Id" AND l."Step" = 'LegacySnapshotFlag'
                  );
                """);

            // SQLite's EF schema-rebuild path needs a generated target model.
            // This hand-authored forward migration has no Designer metadata;
            // use SQLite 3.35+ direct DROP COLUMN instead. The bundled
            // SQLitePCLRaw runtime exceeds that minimum.
            migrationBuilder.Sql(
                "ALTER TABLE \"MigrationQueueItems\" DROP COLUMN \"VmwareSafetySnapshotAtQueue\";");
            migrationBuilder.Sql(
                "ALTER TABLE \"MigrationSelections\" DROP COLUMN \"VmwareSafetySnapshotDefault\";");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Restored only for schema compatibility. Never re-enable VMware
            // snapshot creation. Retain the historical audit rows.
            migrationBuilder.AddColumn<bool>(
                name: "VmwareSafetySnapshotDefault",
                table: "MigrationSelections",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
            migrationBuilder.AddColumn<bool>(
                name: "VmwareSafetySnapshotAtQueue",
                table: "MigrationQueueItems",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }
    }
}
