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

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BareProx.Data.Migrations.QueryDb
{
    /// <inheritdoc />
    public partial class AddsnapTable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NetappSnapshots",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    JobId = table.Column<int>(type: "INTEGER", nullable: false),
                    SnapshotName = table.Column<string>(type: "TEXT", nullable: false),
                    PrimaryVolume = table.Column<string>(type: "TEXT", nullable: false),
                    SecondaryVolume = table.Column<string>(type: "TEXT", nullable: true),
                    PrimaryControllerId = table.Column<int>(type: "INTEGER", nullable: false),
                    SecondaryControllerId = table.Column<int>(type: "INTEGER", nullable: true),
                    ExistsOnPrimary = table.Column<bool>(type: "INTEGER", nullable: false),
                    ExistsOnSecondary = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    SnapmirrorLabel = table.Column<string>(type: "TEXT", nullable: false),
                    IsReplicated = table.Column<bool>(type: "INTEGER", nullable: false),
                    LastChecked = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NetappSnapshots", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NetappSnapshots_JobId_SnapshotName",
                table: "NetappSnapshots",
                columns: new[] { "JobId", "SnapshotName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_NetappSnapshots_PrimaryControllerId",
                table: "NetappSnapshots",
                column: "PrimaryControllerId");

            migrationBuilder.CreateIndex(
                name: "IX_NetappSnapshots_SecondaryControllerId",
                table: "NetappSnapshots",
                column: "SecondaryControllerId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NetappSnapshots");
        }
    }
}
