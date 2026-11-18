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

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BareProx.Data.Migrations.MainDB
{
    /// <summary>
    /// Persist the source VM name independently of MigrationQueueItems so reports
    /// survive a queue clear. Backfill names for historical rows where an item
    /// still exists. Do not create, drop or modify unrelated tables.
    /// </summary>
    public partial class AddMigrationLogServerName : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ServerName",
                table: "MigrationQueueLogs",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "MigrationQueueLogs"
                SET "ServerName" = (
                    SELECT q."Name"
                    FROM "MigrationQueueItems" AS q
                    WHERE q."Id" = "MigrationQueueLogs"."ItemId"
                )
                WHERE EXISTS (
                    SELECT 1
                    FROM "MigrationQueueItems" AS q
                    WHERE q."Id" = "MigrationQueueLogs"."ItemId"
                      AND q."Name" IS NOT NULL
                      AND TRIM(q."Name") <> ''
                );
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ServerName",
                table: "MigrationQueueLogs");
        }
    }
}
