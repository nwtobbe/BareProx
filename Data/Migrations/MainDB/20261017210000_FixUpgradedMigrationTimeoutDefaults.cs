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
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261017210000_FixUpgradedMigrationTimeoutDefaults")]
    public partial class FixUpgradedMigrationTimeoutDefaults : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The original AddMigrationTimeoutSettings migration populated existing
            // MigrationSelections rows with 0. Correct only invalid zero values;
            // preserve all valid user-configured values.
            migrationBuilder.Sql(@"
UPDATE MigrationSelections
SET GuestPrepTimeoutMinutes = 35
WHERE GuestPrepTimeoutMinutes = 0;

UPDATE MigrationSelections
SET VmwareShutdownTimeoutMinutes = 15
WHERE VmwareShutdownTimeoutMinutes = 0;

UPDATE MigrationSelections
SET GuestAgentStartupTimeoutMinutes = 20
WHERE GuestAgentStartupTimeoutMinutes = 0;

UPDATE MigrationSelections
SET GuestVerificationTimeoutMinutes = 20
WHERE GuestVerificationTimeoutMinutes = 0;
");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Deliberately no-op. Restoring zeroes would corrupt valid timeout settings.
        }
    }
}
