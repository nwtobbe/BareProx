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
    /// Saves future ONTAP-native global defaults and per-VM override without
    /// activating native routing or altering existing migration workers.
    /// </summary>
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261022170000_AddDormantNativeQcow2Preferences")]
    public partial class AddDormantNativeQcow2Preferences : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "NativeQcow2FeatureEnabled",
                table: "MigrationSelections",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "NativeQcow2DefaultForAutomation",
                table: "MigrationSelections",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "NativeQcow2Override",
                table: "MigrationQueueItems",
                type: "INTEGER",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "NativeQcow2Override",
                table: "MigrationQueueItems");
            migrationBuilder.DropColumn(
                name: "NativeQcow2DefaultForAutomation",
                table: "MigrationSelections");
            migrationBuilder.DropColumn(
                name: "NativeQcow2FeatureEnabled",
                table: "MigrationSelections");
        }
    }
}
