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
    public partial class AddMoreVolumeOptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExportPolicyName",
                table: "SelectedNetappVolumes",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SnapshotLockingEnabled",
                table: "SelectedNetappVolumes",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SpaceAvailable",
                table: "SelectedNetappVolumes",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SpaceSize",
                table: "SelectedNetappVolumes",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SpaceUsed",
                table: "SelectedNetappVolumes",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExportPolicyName",
                table: "SelectedNetappVolumes");

            migrationBuilder.DropColumn(
                name: "SnapshotLockingEnabled",
                table: "SelectedNetappVolumes");

            migrationBuilder.DropColumn(
                name: "SpaceAvailable",
                table: "SelectedNetappVolumes");

            migrationBuilder.DropColumn(
                name: "SpaceSize",
                table: "SelectedNetappVolumes");

            migrationBuilder.DropColumn(
                name: "SpaceUsed",
                table: "SelectedNetappVolumes");
        }
    }
}
