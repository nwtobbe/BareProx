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

namespace BareProx.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261123130000_AddBackupNotificationSeverity")]
public partial class AddBackupNotificationSeverity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Null retains the existing boolean preferences for older rows.
        // Provider-specific column types are left to EF Core.
        migrationBuilder.AddColumn<string>(
            name: "NotificationSeverity",
            table: "BackupSchedules",
            maxLength: 16,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "BackupNotificationSeverity",
            table: "EmailSettings",
            maxLength: 16,
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "NotificationSeverity", table: "BackupSchedules");
        migrationBuilder.DropColumn(name: "BackupNotificationSeverity", table: "EmailSettings");
    }
}
