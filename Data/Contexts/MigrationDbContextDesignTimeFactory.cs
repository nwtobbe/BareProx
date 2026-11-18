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
using Microsoft.EntityFrameworkCore.Design;

namespace BareProx.Data
{
    /// <summary>
    /// Design-time only factory for scaffolding dedicated migration-store schema
    /// migrations. Never connects to the live application or backup database.
    /// Invoke tooling with --context MigrationDbContext --output-dir
    /// Data/Migrations/MigrationDB. Runtime cutover remains separately gated.
    /// </summary>
    public sealed class MigrationDbContextDesignTimeFactory : IDesignTimeDbContextFactory<MigrationDbContext>
    {
        public MigrationDbContext CreateDbContext(string[] args)
        {
            var options = new DbContextOptionsBuilder<MigrationDbContext>()
                .UseSqlite("Data Source=bareprox_migration_design.db")
                .Options;
            return new MigrationDbContext(options);
        }
    }
}
