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
using BareProx.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace BareProx.Areas.Identity.Pages.Account.Manage;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ResetAuthenticatorModel(
    UserManager<IdentityUser> users, SignInManager<IdentityUser> signIn,
    ApplicationDbContext db) : PageModel
{
    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null || await users.IsLockedOutAsync(user)) return Forbid();
        return await TwoFactorEnrollment.IsConfiguredAsync(users, user)
            ? Page()
            : RedirectToPage("./TwoFactorAuthentication");
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null || await users.IsLockedOutAsync(user)) return Forbid();
        if (!await TwoFactorEnrollment.IsConfiguredAsync(users, user))
            return RedirectToPage("./TwoFactorAuthentication");

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            var disabled = await users.SetTwoFactorEnabledAsync(user, false);
            if (!disabled.Succeeded || !(await users.ResetAuthenticatorKeyAsync(user)).Succeeded)
            {
                ModelState.AddModelError(string.Empty, "Could not reset the authenticator app. Try again.");
                return Page();
            }
            await transaction.CommitAsync(ct);
        }

        await signIn.ForgetTwoFactorClientAsync();
        await signIn.RefreshSignInAsync(user);
        TempData["StatusMessage"] = "Your authenticator app was reset. Scan a new QR code and verify it to finish setup.";
        return RedirectToPage("./EnableAuthenticator");
    }
}
