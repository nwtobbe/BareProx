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
using BareProx.Models;
using BareProx.Services.Proxmox.Migration;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

/// <summary>Refreshes configured destination capabilities independently of VMware discovery.</summary>
internal sealed class MigrationCapabilityRefreshWorker(IServiceScopeFactory scopes,
    MigrationCapabilityInventory inventory, ILogger<MigrationCapabilityRefreshWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(MigrationCapabilityInventory.RefreshInterval);
        try
        {
            do
            {
                try
                {
                    await RefreshAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    logger.LogWarning("Migration capability refresh could not read its configured targets ({ErrorType}).",
                        error.GetType().Name);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (services.GetRequiredService<MigrationStoreRoutingState>().IsUnavailable) return;

        var migration = services.GetRequiredService<MigrationStoreDbContext>().Db;
        var targets = await migration.Set<MigrationSelection>().AsNoTracking()
            .Select(x => new { x.ClusterId, x.ProxmoxHostId, x.SelectedNetappVolumeId })
            .Distinct().ToArrayAsync(ct);
        if (targets.Length == 0) return;

        var infrastructure = services.GetRequiredService<ApplicationDbContext>();
        var proxmox = services.GetRequiredService<IProxmoxMigration>();
        foreach (var (clusterId, hostId) in targets.Select(x => (x.ClusterId, x.ProxmoxHostId)).Distinct())
        {
            var host = await infrastructure.ProxmoxHosts.AsNoTracking()
                .Where(x => x.ClusterId == clusterId && x.Id == hostId)
                .Select(x => new { x.Hostname, x.HostAddress }).SingleOrDefaultAsync(ct);
            if (host is null) continue;

            try
            {
                string node = string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname;
                var capabilities = await proxmox.GetMigrationCapabilitiesAsync(
                    node, clusterId, isosOnly: false, refresh: true, ct: ct);
                if (capabilities.RefreshIncomplete)
                    logger.LogWarning("Some migration capabilities could not be refreshed for Proxmox cluster {ClusterId}, host {HostId}.",
                        clusterId, hostId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogWarning("Migration capabilities could not be refreshed for Proxmox cluster {ClusterId}, host {HostId} ({ErrorType}).",
                    clusterId, hostId, error.GetType().Name);
            }
        }

        var volumeIds = targets.Where(x => x.SelectedNetappVolumeId is > 0)
            .Select(x => x.SelectedNetappVolumeId!.Value).Distinct().ToArray();
        if (volumeIds.Length == 0) return;
        var volumes = await infrastructure.SelectedNetappVolumes.AsNoTracking()
            .Where(x => volumeIds.Contains(x.Id) && x.Disabled != true)
            .Select(x => new { x.NetappControllerId, x.Uuid }).Distinct().ToArrayAsync(ct);
        foreach (var volume in volumes)
        {
            if (!Guid.TryParse(volume.Uuid, out var uuid) || uuid == Guid.Empty) continue;

            try
            {
                await inventory.GetOntapCloneSupportAsync(volume.NetappControllerId, uuid, ct, refresh: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogWarning("Migration capabilities could not be refreshed for ONTAP controller {ControllerId}, volume {VolumeUuid} ({ErrorType}).",
                    volume.NetappControllerId, uuid, error.GetType().Name);
            }
        }
    }
}
