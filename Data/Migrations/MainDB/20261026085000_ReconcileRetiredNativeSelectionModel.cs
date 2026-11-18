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

/// <summary>
/// Records the intentional main-context model snapshot alignment after the
/// native cluster feature/default flags were retired from MigrationSelection.
/// The physical historical MainDB columns must NOT be dropped here:
/// - Existing installations may have completed the separate migration-store
///   cutover and retired the entire six-table legacy migration schema.
/// - Upgrades from published master must retain their historical migration
///   sequence and safely copy the six legacy tables before retirement.
/// - The dedicated store performs its own additive/retired-column handling.
/// No backup, restore, MainDB migration history or user records are changed
/// except EF's normal __EFMigrationsHistory entry for this empty migration.
/// </summary>
[DbContext(typeof(ApplicationDbContext))]
[Migration("20261026085000_ReconcileRetiredNativeSelectionModel")]
public sealed class ReconcileRetiredNativeSelectionModel : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Intentionally no DDL. The two retired flags are absent from the
        // current ApplicationDbContext model. The updated ModelSnapshot is
        // authoritative for EF pending-model validation and future migrations.
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Intentionally no DDL. Historical migrations own their original
        // schema evolution; never recreate stale per-cluster native switches.
    }
}
