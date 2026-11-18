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
using BareProx.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace BareProx.Data.Migrations.MainDB;
[DbContext(typeof(ApplicationDbContext))]
[Migration("20261024144000_AddQueuedTemplateRevision")]
public class AddQueuedTemplateRevision : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>("TemplateIdAtQueue", "MigrationQueueItems", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<int>("TemplateVersionAtQueue", "MigrationQueueItems", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<string>("TemplatePlanJsonAtQueue", "MigrationQueueItems", type: "TEXT", maxLength: 65536, nullable: true);
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE \"MigrationQueueItems\" DROP COLUMN \"TemplatePlanJsonAtQueue\";");
        migrationBuilder.Sql("ALTER TABLE \"MigrationQueueItems\" DROP COLUMN \"TemplateVersionAtQueue\";");
        migrationBuilder.Sql("ALTER TABLE \"MigrationQueueItems\" DROP COLUMN \"TemplateIdAtQueue\";");
    }
}
