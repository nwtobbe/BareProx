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

namespace BareProx.Data.Migrations.QueryDb
{
    public partial class AddDatastoreHistoryAndHostMetrics : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DatastoreUsageSamples",
                columns: table => new
                {
                    ClusterId = table.Column<int>(type: "INTEGER", nullable: false),
                    StorageId = table.Column<string>(type: "TEXT", nullable: false),
                    Resolution = table.Column<int>(type: "INTEGER", nullable: false),
                    BucketStart = table.Column<long>(type: "INTEGER", nullable: false),
                    MeasuredAt = table.Column<long>(type: "INTEGER", nullable: false),
                    UsedBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    TotalBytes = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table => table.PrimaryKey("PK_DatastoreUsageSamples",
                    x => new { x.ClusterId, x.StorageId, x.Resolution, x.BucketStart }));

            migrationBuilder.CreateIndex(
                name: "IX_DatastoreUsageSamples_Resolution_BucketStart",
                table: "DatastoreUsageSamples",
                columns: new[] { "Resolution", "BucketStart" });

            migrationBuilder.AddColumn<double>("CpuPercent", "InventoryHostStatuses", type: "REAL", nullable: true);
            migrationBuilder.AddColumn<double>("MemoryPercent", "InventoryHostStatuses", type: "REAL", nullable: true);
            migrationBuilder.AddColumn<long>("UptimeSeconds", "InventoryHostStatuses", type: "INTEGER", nullable: true);
            migrationBuilder.AddColumn<int>("ActiveStorageCount", "InventoryHostStatuses", type: "INTEGER", nullable: true);
            migrationBuilder.AddColumn<int>("EnabledStorageCount", "InventoryHostStatuses", type: "INTEGER", nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable("DatastoreUsageSamples");
            migrationBuilder.DropColumn("CpuPercent", "InventoryHostStatuses");
            migrationBuilder.DropColumn("MemoryPercent", "InventoryHostStatuses");
            migrationBuilder.DropColumn("UptimeSeconds", "InventoryHostStatuses");
            migrationBuilder.DropColumn("ActiveStorageCount", "InventoryHostStatuses");
            migrationBuilder.DropColumn("EnabledStorageCount", "InventoryHostStatuses");
        }
    }
}
