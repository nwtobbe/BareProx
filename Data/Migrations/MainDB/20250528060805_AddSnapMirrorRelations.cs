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

namespace BareProx.Migrations
{
    /// <inheritdoc />
    public partial class AddSnapMirrorRelations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SnapMirrorRelations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SourceControllerId = table.Column<int>(type: "INTEGER", nullable: false),
                    SourceVolume = table.Column<string>(type: "TEXT", nullable: false),
                    DestinationControllerId = table.Column<int>(type: "INTEGER", nullable: false),
                    DestinationVolume = table.Column<string>(type: "TEXT", nullable: false),
                    RelationshipType = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SnapMirrorRelations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SnapMirrorRelations_NetappControllers_DestinationControllerId",
                        column: x => x.DestinationControllerId,
                        principalTable: "NetappControllers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SnapMirrorRelations_NetappControllers_SourceControllerId",
                        column: x => x.SourceControllerId,
                        principalTable: "NetappControllers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SnapMirrorRelations_DestinationControllerId",
                table: "SnapMirrorRelations",
                column: "DestinationControllerId");

            migrationBuilder.CreateIndex(
                name: "IX_SnapMirrorRelations_SourceControllerId",
                table: "SnapMirrorRelations",
                column: "SourceControllerId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SnapMirrorRelations");
        }
    }
}
