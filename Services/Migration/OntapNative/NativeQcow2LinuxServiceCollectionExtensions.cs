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
using Microsoft.Extensions.DependencyInjection;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Explicit, opt-in registration for future native queue integration.
/// It is not called by Program.cs or the active automated queue.
/// </summary>
public static class NativeQcow2LinuxServiceCollectionExtensions
{
    public static IServiceCollection AddNativeQcow2LinuxPreparationHandoff(
        this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<NativeQcow2ExclusiveQueueReservationService>();
        services.AddScoped<NativeQcow2LinuxGuestPreparationService>();
        services.AddScoped<NativeQcow2LinuxAutomationHandoffService>();
        services.AddScoped<NativeQcow2LinuxPreparationCoordinator>();
        return services;
    }
}
