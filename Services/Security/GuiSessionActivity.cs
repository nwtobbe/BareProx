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

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using BareProx.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BareProx.Services.Security;

public sealed class GuiSessionActivity(IMemoryCache cache, TimeSpan idleTimeout)
{
    private const string SessionProperty = "BareProx.GuiSession";
    private static readonly object RequestSession = new();
    private readonly object gate = new();

    internal static int ReadConfiguredTimeoutMinutes(IConfiguration config)
    {
        return int.TryParse(config["IdentitySecurity:GuiIdleTimeoutMinutes"], out int minutes)
            ? Math.Clamp(minutes, IdentitySecuritySettingsViewModel.MinGuiIdleTimeoutMinutes,
                IdentitySecuritySettingsViewModel.MaxGuiIdleTimeoutMinutes)
            : IdentitySecuritySettingsViewModel.DefaultGuiIdleTimeoutMinutes;
    }

    internal static void ConfigureCookie(CookieAuthenticationOptions options)
    {
        var signingIn = options.Events.OnSigningIn;
        var validatePrincipal = options.Events.OnValidatePrincipal;
        var signingOut = options.Events.OnSigningOut;

        options.Events.OnSigningIn = async context =>
        {
            await signingIn(context);

            // Identity refreshes an existing sign-in with its original
            // authentication properties, which must keep the same deadline.
            if (context.Properties.Items.ContainsKey(SessionProperty)) return;
            var session = Guid.NewGuid().ToString("N");
            context.Properties.Items[SessionProperty] = session;
            var activity = context.HttpContext.RequestServices.GetRequiredService<GuiSessionActivity>();
            if (CurrentSession(context.HttpContext) is { } previous)
                activity.End(previous);
            activity.GetRemaining(session, start: true);
            if (context.Principal is { } principal)
                OperatorAuditTrail.MarkSignIn(context.HttpContext, principal);
        };

        options.Events.OnValidatePrincipal = async context =>
        {
            var http = context.HttpContext;
            var activity = http.RequestServices.GetRequiredService<GuiSessionActivity>();
            if (!context.Properties.Items.TryGetValue(SessionProperty, out var session) ||
                string.IsNullOrEmpty(session) || !activity.GetRemaining(session).HasValue)
            {
                context.RejectPrincipal();
                await http.SignOutAsync(IdentityConstants.ApplicationScheme);
                return;
            }

            http.Items[RequestSession] = session;
            // Keep Identity's existing security-stamp validation and its
            // account revocation flow. A cookie refresh is not GUI activity.
            await validatePrincipal(context);
        };

        options.Events.OnSigningOut = async context =>
        {
            var http = context.HttpContext;
            if (http.Items.Remove(RequestSession, out var value) && value is string session)
                http.RequestServices.GetRequiredService<GuiSessionActivity>().End(session);
            await signingOut(context);
        };
    }

    internal TimeSpan? Read(string session, bool recordActivity) =>
        GetRemaining(session, recordActivity: recordActivity);

    public static string? CurrentSession(HttpContext context) =>
        context.Items.TryGetValue(RequestSession, out var value) ? value as string : null;

    private TimeSpan? GetRemaining(string session, bool start = false, bool recordActivity = false)
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            var key = (typeof(GuiSessionActivity), session);
            if (start)
            {
                cache.Set(key, now + idleTimeout, now + idleTimeout);
                return idleTimeout;
            }

            if (!cache.TryGetValue<DateTimeOffset>(key, out var expires) || expires <= now)
                return null;
            if (!recordActivity) return expires - now;

            cache.Set(key, now + idleTimeout, now + idleTimeout);
            return idleTimeout;
        }
    }

    private void End(string session)
    {
        lock (gate)
            cache.Remove((typeof(GuiSessionActivity), session));
    }
}
