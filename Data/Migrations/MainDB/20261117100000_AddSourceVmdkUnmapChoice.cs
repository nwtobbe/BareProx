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

namespace BareProx.Data.Migrations.MainDB;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261117100000_AddSourceVmdkUnmapChoice")]
public class AddSourceVmdkUnmapChoice : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // SQLite migration queue ownership moved to the dedicated store.
        // MainDB may no longer contain this table after legacy retirement.
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            migrationBuilder.AddColumn<bool>(
                name: "UnmapSourceVmdksAtQueue", table: "MigrationQueueItems",
                type: "bit", nullable: false, defaultValue: false);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            migrationBuilder.DropColumn("UnmapSourceVmdksAtQueue", "MigrationQueueItems");
    }
}
