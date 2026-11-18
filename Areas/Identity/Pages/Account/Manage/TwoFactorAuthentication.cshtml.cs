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

using BareProx.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace BareProx.Areas.Identity.Pages.Account.Manage;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class TwoFactorAuthenticationModel(
    UserManager<IdentityUser> users, SignInManager<IdentityUser> signIn) : PageModel
{
    public bool Configured { get; private set; }
    public bool Required { get; private set; }
    public bool IsBrowserRemembered { get; private set; }
    public bool RecoveryCodesAllowed { get; private set; }
    public int RecoveryCodesLeft { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null || await users.IsLockedOutAsync(user)) return Forbid();

        Required = await TwoFactorEnrollment.IsRequiredAsync(users, user);
        Configured = await TwoFactorEnrollment.IsConfiguredAsync(users, user);
        if (Configured)
        {
            IsBrowserRemembered = await signIn.IsTwoFactorClientRememberedAsync(user);
            RecoveryCodesAllowed = await users.IsInRoleAsync(user, BareProxRoles.Administrator);
            if (RecoveryCodesAllowed)
                RecoveryCodesLeft = await users.CountRecoveryCodesAsync(user);
        }
        return Page();
    }

    public async Task<IActionResult> OnPostForgetBrowserAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null || await users.IsLockedOutAsync(user)) return Forbid();

        await signIn.ForgetTwoFactorClientAsync();
        TempData["StatusMessage"] = "This browser is no longer remembered.";
        return RedirectToPage();
    }
}
