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
public sealed class Disable2faModel(
    UserManager<IdentityUser> users, SignInManager<IdentityUser> signIn) : PageModel
{
    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null || await users.IsLockedOutAsync(user) ||
            await TwoFactorEnrollment.IsRequiredAsync(users, user)) return Forbid();

        return await users.GetTwoFactorEnabledAsync(user)
            ? Page()
            : RedirectToPage("./TwoFactorAuthentication");
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null || await users.IsLockedOutAsync(user) ||
            await TwoFactorEnrollment.IsRequiredAsync(users, user)) return Forbid();
        if (!await users.GetTwoFactorEnabledAsync(user)) return RedirectToPage("./TwoFactorAuthentication");

        var result = await users.SetTwoFactorEnabledAsync(user, false);
        if (!result.Succeeded)
        {
            ModelState.AddModelError(string.Empty, "Could not disable two-factor authentication. Try again.");
            return Page();
        }

        await signIn.ForgetTwoFactorClientAsync();
        await signIn.RefreshSignInAsync(user);
        TempData["StatusMessage"] = "Two-factor authentication is disabled.";
        return RedirectToPage("./TwoFactorAuthentication");
    }
}
