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

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
#nullable disable

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using BareProx.Services.Notifications;
using BareProx.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Areas.Identity.Pages.Account
{
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class LoginModel : PageModel
    {
        private const int RecoveryCodeFailureThreshold = 2;
        private const string AuthenticatorFailureUserKey = "BareProx.SignIn.AuthenticatorFailureUser";
        private const string AuthenticatorFailureCountKey = "BareProx.SignIn.AuthenticatorFailureCount";

        private readonly SignInManager<IdentityUser> _signInManager;
        private readonly UserManager<IdentityUser> _users;
        private readonly ILogger<LoginModel> _logger;
        private readonly SystemAlertService _alerts;
        private bool _recoveryCodesAllowed;

        public LoginModel(SignInManager<IdentityUser> signInManager,
            UserManager<IdentityUser> users, ILogger<LoginModel> logger, SystemAlertService alerts)
        {
            _signInManager = signInManager;
            _users = users;
            _logger = logger;
            _alerts = alerts;
        }

        /// <summary>
        ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        [BindProperty]
        public InputModel Input { get; set; }

        /// <summary>
        ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        public IList<AuthenticationScheme> ExternalLogins { get; set; }

        /// <summary>
        ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        public string ReturnUrl { get; set; }

        public bool AwaitingTwoFactor { get; private set; }
        public bool UseRecoveryCode { get; private set; }
        public bool CanUseRecoveryCode { get; private set; }
        public bool RememberMe { get; private set; }
        public bool CanRememberBrowser { get; private set; }

        /// <summary>
        ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        [TempData]
        public string ErrorMessage { get; set; }

        /// <summary>
        ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        public class InputModel
        {
            /// <summary>
            ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
            ///     directly from your code. This API may change or be removed in future releases.
            /// </summary>
            [Required]
            public string Email { get; set; }

            /// <summary>
            ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
            ///     directly from your code. This API may change or be removed in future releases.
            /// </summary>
            [Required]
            [DataType(DataType.Password)]
            public string Password { get; set; }

            /// <summary>
            ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
            ///     directly from your code. This API may change or be removed in future releases.
            /// </summary>
            [Display(Name = "Remember me?")]
            public bool RememberMe { get; set; }
        }

        public async Task<IActionResult> OnGetAsync(
            string returnUrl = null, bool rememberMe = false, bool recovery = false)
        {
            if (!await _users.Users.AnyAsync()) return RedirectToAction("Admin", "Setup");
            if (!string.IsNullOrEmpty(ErrorMessage))
            {
                ModelState.AddModelError(string.Empty, ErrorMessage);
            }

            ReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : Url.Content("~/");

            // Clear the existing external cookie to ensure a clean login process
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);

            ExternalLogins = (await _signInManager.GetExternalAuthenticationSchemesAsync()).ToList();

            if (await _signInManager.GetTwoFactorAuthenticationUserAsync() is { } user)
                await ShowTwoFactorAsync(user, rememberMe, recovery);
            else
                ClearAuthenticatorFailures();
            return Page();
        }

        public async Task<IActionResult> OnPostAsync(string returnUrl = null)
        {
            if (!await _users.Users.AnyAsync()) return RedirectToAction("Admin", "Setup");
            ReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : Url.Content("~/");
            var clientIp = OperatorAuditTrail.ClientIpAddress(HttpContext);

            ExternalLogins = (await _signInManager.GetExternalAuthenticationSchemesAsync()).ToList();

            if (ModelState.IsValid)
            {
                var user = await _users.FindByNameAsync(Input.Email);
                var wasLockedOut = user != null && _users.SupportsUserLockout && await _users.IsLockedOutAsync(user);
                var result = user == null
                    ? Microsoft.AspNetCore.Identity.SignInResult.Failed
                    : await _signInManager.PasswordSignInAsync(user, Input.Password, Input.RememberMe, lockoutOnFailure: true);
                if (result.Succeeded)
                {
                    ClearAuthenticatorFailures();
                    _logger.LogInformation("User logged in.");
                    if (await TwoFactorEnrollment.IsRequiredAsync(_users, user) &&
                        !await TwoFactorEnrollment.IsConfiguredAsync(_users, user))
                    {
                        TempData[TwoFactorEnrollment.PasswordVerifiedKey] = await _users.GetSecurityStampAsync(user);
                        return RedirectToPage(TwoFactorEnrollment.SetupPage);
                    }
                    return LocalRedirect(ReturnUrl);
                }
                if (result.RequiresTwoFactor)
                {
                    ClearAuthenticatorFailures();
                    return RedirectToPage("./Login", new { returnUrl = ReturnUrl, rememberMe = Input.RememberMe });
                }
                if (result.IsLockedOut)
                {
                    var username = UsernameForDiagnostics(user?.UserName ?? Input.Email);
                    OperatorAuditTrail.MarkFailedSignIn(HttpContext, username, user?.Id,
                        "Account locked out");
                    _logger.LogWarning("BareProx sign-in blocked by account lockout for username {Username} from {ClientIp}.",
                        username, clientIp);
                    if (!wasLockedOut && user?.LockoutEnd is DateTimeOffset lockoutEnd)
                        _alerts.AccountLockedOut(user.Id, username, lockoutEnd, clientIp);
                    return RedirectToPage("./Lockout");
                }
                else
                {
                    var username = UsernameForDiagnostics(Input.Email);
                    OperatorAuditTrail.MarkFailedSignIn(HttpContext, username, user?.Id,
                        result.IsNotAllowed ? "Sign-in not allowed" : "Invalid credentials");
                    _logger.LogWarning("BareProx sign-in rejected for username {Username} from {ClientIp}.",
                        username, clientIp);
                    _alerts.SignInFailed(username, clientIp, "password");
                    ModelState.AddModelError(string.Empty, "Invalid login attempt.");
                    return Page();
                }
            }

            // Invalid form submission is also an unauthenticated sign-in attempt.
            var attemptedUser = UsernameForDiagnostics(Input?.Email ?? string.Empty);
            OperatorAuditTrail.MarkFailedSignIn(HttpContext,
                attemptedUser, null, "Invalid sign-in request");
            _alerts.SignInFailed(attemptedUser, clientIp, "invalid password form");
            return Page();
        }

        public async Task<IActionResult> OnPostTwoFactorAsync(
            string code, bool rememberMe, bool recovery, bool rememberBrowser, string returnUrl = null)
        {
            ReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : Url.Content("~/");
            var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();
            var clientIp = OperatorAuditTrail.ClientIpAddress(HttpContext);
            if (user is null)
            {
                OperatorAuditTrail.MarkFailedSignIn(HttpContext, "(unknown two-factor session)", null,
                    "Two-factor session unavailable");
                _alerts.SignInFailed("(unknown two-factor session)", clientIp, "two-factor session");
                return RedirectToPage("./Login", new { returnUrl = ReturnUrl });
            }
            var username = UsernameForDiagnostics(user.UserName ?? user.Id);

            ModelState.Clear();
            await ShowTwoFactorAsync(user, rememberMe, recovery);
            if (recovery && !CanUseRecoveryCode)
            {
                OperatorAuditTrail.MarkFailedSignIn(HttpContext, username, user.Id,
                    "Recovery-code sign-in not permitted");
                _alerts.SignInFailed(username, clientIp, "unauthorized recovery code");
                return Page();
            }

            code = (code ?? string.Empty).Replace(" ", string.Empty);
            if (!recovery) code = code.Replace("-", string.Empty);
            if (recovery ? code.Length is < 1 or > 32 : code.Length != 6 || !code.All(char.IsAsciiDigit))
            {
                OperatorAuditTrail.MarkFailedSignIn(HttpContext, username, user.Id,
                    "Invalid two-factor code format");
                _alerts.SignInFailed(username, clientIp, recovery ? "recovery code" : "authenticator");
                ModelState.AddModelError(string.Empty, recovery
                    ? "Enter a recovery code."
                    : "Enter the six-digit code from your authenticator app.");
                return Page();
            }

            var result = recovery
                ? await _signInManager.TwoFactorRecoveryCodeSignInAsync(code)
                : await _signInManager.TwoFactorAuthenticatorSignInAsync(
                    code, rememberMe, CanRememberBrowser && rememberBrowser);
            if (result.Succeeded)
            {
                ClearAuthenticatorFailures();
                _logger.LogInformation("User logged in with two-factor authentication.");
                return LocalRedirect(ReturnUrl);
            }
            if (result.IsLockedOut)
            {
                ClearAuthenticatorFailures();
                OperatorAuditTrail.MarkFailedSignIn(HttpContext, username, user.Id,
                    "Account locked out during two-factor sign-in");
                var lockoutEnd = await _users.GetLockoutEndDateAsync(user);
                if (lockoutEnd is DateTimeOffset until)
                    _alerts.AccountLockedOut(user.Id, username, until, clientIp);
                return RedirectToPage("./Lockout");
            }

            if (_recoveryCodesAllowed && !recovery && !result.IsNotAllowed && !CanUseRecoveryCode)
            {
                var failures = AuthenticatorFailuresFor(user) + 1;
                TempData[AuthenticatorFailureUserKey] = user.Id;
                TempData[AuthenticatorFailureCountKey] = failures;
                CanUseRecoveryCode = failures >= RecoveryCodeFailureThreshold;
            }

            OperatorAuditTrail.MarkFailedSignIn(HttpContext, username, user.Id,
                recovery ? "Invalid recovery code" : "Invalid authenticator code");
            _alerts.SignInFailed(username, clientIp, recovery ? "recovery code" : "authenticator");
            ModelState.AddModelError(string.Empty, recovery
                ? "That recovery code was invalid or already used."
                : "That code was invalid or expired. Try the current code.");
            return Page();
        }

        public async Task<IActionResult> OnPostRestartAsync(string returnUrl = null)
        {
            ClearAuthenticatorFailures();
            await HttpContext.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
            return RedirectToPage("./Login", new { returnUrl });
        }

        private async Task ShowTwoFactorAsync(IdentityUser user, bool rememberMe, bool recovery)
        {
            AwaitingTwoFactor = true;
            RememberMe = rememberMe;
            _recoveryCodesAllowed = await _users.IsInRoleAsync(user, BareProxRoles.Administrator);
            CanUseRecoveryCode = _recoveryCodesAllowed &&
                AuthenticatorFailuresFor(user) >= RecoveryCodeFailureThreshold;
            UseRecoveryCode = recovery && CanUseRecoveryCode;
            CanRememberBrowser = !await TwoFactorEnrollment.IsRequiredAsync(_users, user);
        }

        private int AuthenticatorFailuresFor(IdentityUser user) =>
            TempData.Peek(AuthenticatorFailureUserKey) is string userId &&
            string.Equals(userId, user.Id, StringComparison.Ordinal) &&
            TempData.Peek(AuthenticatorFailureCountKey) is int failures
                ? failures
                : 0;

        private void ClearAuthenticatorFailures()
        {
            TempData.Remove(AuthenticatorFailureUserKey);
            TempData.Remove(AuthenticatorFailureCountKey);
        }

        private static string UsernameForDiagnostics(string username)
        {
            const int limit = 256;
            var length = Math.Min(username.Length, limit);
            if (length < username.Length && char.IsHighSurrogate(username[length - 1]))
                length--;

            // User input stays on one line in the rolling log and alert body.
            var value = new string(username.Take(length).Select(c =>
                char.IsControl(c) || c is '\u2028' or '\u2029' ||
                char.GetUnicodeCategory(c) == UnicodeCategory.Format ? '\uFFFD' : c).ToArray());
            return length < username.Length ? value + "…" : value;
        }
    }
}
