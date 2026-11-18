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
using QRCoder;

namespace BareProx.Areas.Identity.Pages.Account.Manage;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class EnableAuthenticatorModel(
    UserManager<IdentityUser> users, SignInManager<IdentityUser> signIn,
    ApplicationDbContext db) : PageModel
{
    private const string EnrollmentStampKey = "BareProx.AuthenticatorEnrollmentStamp";

    [BindProperty]
    public string? Password { get; set; }

    [BindProperty]
    public string? Code { get; set; }

    public bool Confirming { get; private set; }
    public bool PasswordAlreadyVerified { get; private set; }
    public string? SharedKey { get; private set; }
    public string? QrCodeImage { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null || await users.IsLockedOutAsync(user)) return Forbid();
        if (await TwoFactorEnrollment.IsConfiguredAsync(users, user))
        {
            TempData["StatusMessage"] = "Two-factor authentication is already enabled. Reset the authenticator to set up a different app.";
            return RedirectToPage("./TwoFactorAuthentication");
        }
        PasswordAlreadyVerified = await HasVerifiedLoginPasswordAsync(user);
        return Page();
    }

    public async Task<IActionResult> OnPostStartAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null || await users.IsLockedOutAsync(user)) return Forbid();
        if (await TwoFactorEnrollment.IsConfiguredAsync(users, user)) return RedirectToPage("./TwoFactorAuthentication");

        PasswordAlreadyVerified = await HasVerifiedLoginPasswordAsync(user);
        if (!PasswordAlreadyVerified)
        {
            var passwordCheck = string.IsNullOrEmpty(Password) ? null :
                await signIn.CheckPasswordSignInAsync(user, Password, lockoutOnFailure: true);
            if (passwordCheck?.IsLockedOut == true) return RedirectToPage("/Account/Lockout");
            if (passwordCheck?.Succeeded != true)
            {
                ModelState.AddModelError(nameof(Password), "Enter your current password.");
                return Page();
            }
        }

        // Repair an enabled flag without an authenticator key before issuing
        // a new key. Only the confirmation handler can activate that key.
        if (await users.GetTwoFactorEnabledAsync(user) &&
            !(await users.SetTwoFactorEnabledAsync(user, false)).Succeeded)
        {
            ModelState.AddModelError(string.Empty, "Could not start authenticator setup. Try again.");
            return Page();
        }

        var reset = await users.ResetAuthenticatorKeyAsync(user);
        if (!reset.Succeeded)
        {
            ModelState.AddModelError(string.Empty, "Could not start authenticator setup. Try again.");
            return Page();
        }

        await signIn.RefreshSignInAsync(user);
        TempData.Remove(TwoFactorEnrollment.PasswordVerifiedKey);
        var sharedKey = await users.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrEmpty(sharedKey))
        {
            ModelState.AddModelError(string.Empty, "Could not load the setup key. Try again.");
            return Page();
        }

        var account = Uri.EscapeDataString(user.UserName ?? user.Id);
        var secret = Uri.EscapeDataString(sharedKey);
        var provisioningUri = $"otpauth://totp/BareProx:{account}?secret={secret}&issuer=BareProx&digits=6";
        var png = PngByteQRCodeHelper.GetQRCode(provisioningUri, QRCodeGenerator.ECCLevel.M, 6);

        TempData[EnrollmentStampKey] = await users.GetSecurityStampAsync(user);
        SharedKey = sharedKey;
        QrCodeImage = $"data:image/png;base64,{Convert.ToBase64String(png)}";
        Confirming = true;
        return Page();
    }

    private async Task<bool> HasVerifiedLoginPasswordAsync(IdentityUser user) =>
        TwoFactorEnrollment.IsPending(HttpContext) &&
        TempData.Peek(TwoFactorEnrollment.PasswordVerifiedKey) is string stamp &&
        string.Equals(stamp, await users.GetSecurityStampAsync(user), StringComparison.Ordinal);

    public async Task<IActionResult> OnPostConfirmAsync(CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null || await users.IsLockedOutAsync(user)) return Forbid();
        if (await TwoFactorEnrollment.IsConfiguredAsync(users, user)) return RedirectToPage("./TwoFactorAuthentication");

        // A new setup rotates the security stamp with the authenticator key.
        if (TempData.Peek(EnrollmentStampKey) is not string enrollmentStamp ||
            !string.Equals(enrollmentStamp, await users.GetSecurityStampAsync(user), StringComparison.Ordinal))
        {
            TempData.Remove(EnrollmentStampKey);
            ModelState.AddModelError(string.Empty, "Start authenticator setup again to get the current QR code.");
            return Page();
        }

        Confirming = true;
        var code = Code?.Replace(" ", string.Empty).Replace("-", string.Empty);
        if (code is null || code.Length != 6 || !code.All(char.IsAsciiDigit))
        {
            ModelState.AddModelError(nameof(Code), "Enter a six-digit code from your authenticator app.");
            return Page();
        }

        if (!await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, code))
        {
            await users.AccessFailedAsync(user);
            if (await users.IsLockedOutAsync(user)) return RedirectToPage("/Account/Lockout");
            ModelState.AddModelError(nameof(Code), "That code was invalid or expired. Try the current code.");
            return Page();
        }

        // Enable 2FA and issue any Administrator recovery codes together.
        string[] recoveryCodes = [];
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            var resetFailures = await users.ResetAccessFailedCountAsync(user);
            if (!resetFailures.Succeeded || !(await users.SetTwoFactorEnabledAsync(user, true)).Succeeded)
            {
                ModelState.AddModelError(string.Empty, "Could not enable two-factor authentication. Try again.");
                return Page();
            }

            if (await users.IsInRoleAsync(user, BareProxRoles.Administrator))
            {
                var issued = await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10);
                if (issued is null)
                {
                    ModelState.AddModelError(string.Empty, "Could not issue recovery codes. Try again.");
                    return Page();
                }
                recoveryCodes = issued.ToArray();
            }

            await transaction.CommitAsync(ct);
        }

        await signIn.RefreshSignInAsync(user);
        TempData.Remove(EnrollmentStampKey);
        TempData["StatusMessage"] = "Two-factor authentication is enabled.";
        if (recoveryCodes.Length == 0)
        {
            TempData.Remove("RecoveryCodes");
            return RedirectToPage("./TwoFactorAuthentication");
        }

        TempData["RecoveryCodes"] = recoveryCodes;
        return RedirectToPage("./ShowRecoveryCodes");
    }
}
