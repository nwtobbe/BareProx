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

using Microsoft.Extensions.Hosting;

namespace BareProx.Services.Migration;

/// <summary>Retires stopped execution locks without replaying old migrations.</summary>
public sealed class MigrationStoppedJobReconciler(IServiceScopeFactory scopes,
    IMigrationQueueRunner runner, ILogger<MigrationStoppedJobReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using (var scope = scopes.CreateScope())
            if (scope.ServiceProvider.GetRequiredService<MigrationStoreRoutingState>().IsUnavailable)
                return;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        string? lastError = null;
        do
        {
            try
            {
                if (!MigrationStoppedJobReleaseService.LocalBusy(runner))
                {
                    await MigrationQueueControlGate.Sync.WaitAsync(stoppingToken);
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                        var result = await MigrationStoppedJobReleaseService.ReconcileAsync(db, runner, stoppingToken);
                        if (result.Released) logger.LogInformation("{Message}", result.Reason);
                    }
                    finally { MigrationQueueControlGate.Sync.Release(); }
                }
                lastError = null;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (lastError != error.Message)
                    logger.LogWarning(error, "Automatic stopped migration ownership reconciliation could not complete; retained ownership will be checked again while idle.");
                lastError = error.Message;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
