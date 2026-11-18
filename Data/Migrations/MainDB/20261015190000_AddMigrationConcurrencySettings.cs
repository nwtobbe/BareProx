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

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
namespace BareProx.Migrations
{
    /// <summary>Per-cluster migration concurrency limits; defaults protect existing installs.</summary>
    [DbContext(typeof(BareProx.Data.ApplicationDbContext))]
    [Migration("20261015190000_AddMigrationConcurrencySettings")]
    public partial class AddMigrationConcurrencySettings : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(name: "MaxParallelMigrations", table: "MigrationSelections",
                nullable: false, defaultValue: 4);
            migrationBuilder.AddColumn<int>(name: "MaxParallelCutovers", table: "MigrationSelections",
                nullable: false, defaultValue: 1);
        }
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "MaxParallelMigrations", table: "MigrationSelections");
            migrationBuilder.DropColumn(name: "MaxParallelCutovers", table: "MigrationSelections");
        }
    }
}
