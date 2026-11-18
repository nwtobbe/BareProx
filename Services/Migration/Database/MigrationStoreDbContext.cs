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
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

/// <summary>
/// One routing decision shared by all request and worker scopes. During the
/// transition, legacy ApplicationDbContext remains authoritative. The startup
/// coordinator may activate the dedicated store only after verifying complete
/// source/destination parity and confirming every migration writer is routed.
/// This flag is intentionally not an operator setting.
/// </summary>
public sealed class MigrationStoreRoutingState
{
    private int _dedicated;
    private string? _failureStage;
    public string? FailureStage =>
        System.Threading.Volatile.Read(ref _failureStage);
    public bool UsesDedicatedDatabase =>
        System.Threading.Volatile.Read(ref _dedicated) != 0;

    // -1 means migration storage failed initialization. Never fall back to the
    // legacy file after a partially committed SQLite ownership transition.
    public bool IsUnavailable =>
        System.Threading.Volatile.Read(ref _dedicated) < 0;

    // Preserve a non-secret startup phase for later request scopes. The
    // original exception and SQLite details remain in the startup log;
    // never expose database file contents or connection credentials here.
    internal void FailClosed(string phase = "migration database startup")
    {
        System.Threading.Volatile.Write(ref _failureStage, phase);
        System.Threading.Interlocked.Exchange(ref _dedicated, -1);
    }

    internal void ActivateAfterVerifiedCutover()
    {
        if (IsUnavailable)
            throw new InvalidOperationException("Migration storage was blocked during startup.");
        System.Threading.Interlocked.Exchange(ref _dedicated, 1);
    }
}

/// <summary>
/// Scoped resolver for migration-only persistence. Infrastructure settings
/// (Proxmox, NetApp, SMTP, feature toggles, backup/restore) must continue to
/// use ApplicationDbContext directly. The dedicated context is resolved lazily
/// so an unconfigured/SQL Server installation keeps its existing route.
/// </summary>
public sealed class MigrationStoreDbContext
{
    private readonly IServiceProvider _services;
    private readonly MigrationStoreRoutingState _routing;

    public MigrationStoreDbContext(
        IServiceProvider services, MigrationStoreRoutingState routing)
    {
        _services = services;
        _routing = routing;
    }

    public DbContext Db
    {
        get
        {
            if (_routing.IsUnavailable)
                throw new InvalidOperationException(
                    "Migration database is unavailable after " +
                    (_routing.FailureStage ?? "migration database startup") +
                    ". Check the earlier startup log entry for the original failure. " +
                    "Migration remains blocked; backup/restore databases are independent.");
            return _routing.UsesDedicatedDatabase
                ? _services.GetRequiredService<MigrationDbContext>()
                : _services.GetRequiredService<ApplicationDbContext>();
        }
    }
}
