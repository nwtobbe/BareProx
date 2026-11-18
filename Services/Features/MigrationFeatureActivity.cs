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

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace BareProx.Services.Features;

// Ordinary migration requests and snapshot sweeps can overlap. A settings
// reset needs exclusive access until the flag and database changes finish.
internal static class MigrationFeatureActivity
{
    private static readonly object Gate = new();
    private static int activeCount;
    private static bool resetting;

    internal static IDisposable? TryBeginReset()
    {
        lock (Gate)
        {
            if (resetting || activeCount != 0) return null;
            resetting = true;
            return new Lease(reset: true);
        }
    }

    internal static async Task<IDisposable?> TryEnterEnabledAsync(
        IFeatureService features, CancellationToken ct)
    {
        Lease lease;
        lock (Gate)
        {
            if (resetting) return null;
            activeCount++;
            lease = new Lease(reset: false);
        }
        try
        {
            if (await features.IsEnabledAsync(FeatureService.MigrationFeatureKey, ct))
                return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
        lease.Dispose();
        return null;
    }

    private sealed class Lease(bool reset) : IDisposable
    {
        public void Dispose()
        {
            lock (Gate)
            {
                if (reset) resetting = false;
                else activeCount--;
            }
        }
    }
}

internal sealed class MigrationFeatureRequestFilter(IFeatureService features) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context,
        ResourceExecutionDelegate next)
    {
        if (context.ActionDescriptor is ControllerActionDescriptor action &&
            (action.ControllerName.StartsWith("Migration", StringComparison.Ordinal) ||
             action.ControllerName == "VCenterVerification"))
        {
            var requestAborted = context.HttpContext.RequestAborted;
            if (requestAborted.IsCancellationRequested)
            {
                context.Result = new StatusCodeResult(499);
                return;
            }

            // A short feature-toggle database read must not inherit browser
            // cancellation. Otherwise rapid page changes raise first-chance
            // TaskCanceledException during EF Core connection opening.
            // Keep normal request cancellation for the actual page work.
            IDisposable? activity;
            try
            {
                activity = await MigrationFeatureActivity.TryEnterEnabledAsync(
                    features, CancellationToken.None);
            }
            catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
            {
                context.Result = new StatusCodeResult(499);
                return;
            }

            using (activity)
            {
                if (requestAborted.IsCancellationRequested)
                {
                    context.Result = new StatusCodeResult(499);
                    return;
                }
                if (activity is null)
                {
                    context.Result = new NotFoundResult();
                    return;
                }
                await next();
            }
            return;
        }
        await next();
    }
}
