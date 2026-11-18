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

using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace BareProx.Services.Security;

public static class TwoFactorEnrollment
{
    internal const string ClaimType = "bareprox.twofactor.required";
    internal const string ClaimValue = "true";
    internal const string SetupPage = "/Account/Manage/EnableAuthenticator";
    internal const string PasswordVerifiedKey = "BareProx.RequiredTwoFactorPasswordStamp";
    private static readonly object PendingKey = new();

    public static bool IsPending(HttpContext context) => context.Items.ContainsKey(PendingKey);

    internal static bool IsRequiredClaim(Claim claim) => claim.Type == ClaimType && claim.Value == ClaimValue;

    internal static async Task<bool> IsRequiredAsync(UserManager<IdentityUser> users, IdentityUser user) =>
        (await users.GetClaimsAsync(user)).Any(IsRequiredClaim);

    internal static async Task<bool> IsConfiguredAsync(UserManager<IdentityUser> users, IdentityUser user) =>
        await users.GetTwoFactorEnabledAsync(user) &&
        !string.IsNullOrWhiteSpace(await users.GetAuthenticatorKeyAsync(user));

    internal static async Task EnforceAsync(HttpContext context, RequestDelegate next)
    {
        if (context.User.Identity?.IsAuthenticated != true)
        {
            await next(context);
            return;
        }

        var page = context.GetEndpoint()?.Metadata.GetMetadata<PageActionDescriptor>();
        var identityPage = page?.AreaName == "Identity" ? page.ViewEnginePath : null;
        var recoveryPage = identityPage is "/Account/Manage/GenerateRecoveryCodes" or "/Account/Manage/ShowRecoveryCodes";
        var requiresTwoFactor = context.User.HasClaim(ClaimType, ClaimValue);
        if (!recoveryPage && (!requiresTwoFactor || identityPage is "/Account/Logout" or "/Account/Lockout"))
        {
            await next(context);
            return;
        }

        var users = context.RequestServices.GetRequiredService<UserManager<IdentityUser>>();
        var user = await users.GetUserAsync(context.User);
        // A password-only enrollment session must not gain access when a
        // different session completes setup and rotates the security stamp.
        if (user is null || await users.IsLockedOutAsync(user) ||
            !string.Equals(context.User.FindFirstValue(users.Options.ClaimsIdentity.SecurityStampClaimType),
                await users.GetSecurityStampAsync(user), StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (recoveryPage && !await users.IsInRoleAsync(user, BareProxRoles.Administrator))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!requiresTwoFactor || await IsConfiguredAsync(users, user))
        {
            await next(context);
            return;
        }

        context.Items[PendingKey] = true;
        if (identityPage is SetupPage or "/Account/SessionActivity")
        {
            await next(context);
            return;
        }

        context.Response.Headers["Cache-Control"] = "no-store";
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            context.Response.Redirect(context.Request.PathBase.Add(new PathString("/Identity" + SetupPage)).ToString());
        else
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
    }
}
