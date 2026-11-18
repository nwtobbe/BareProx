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

using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using BareProx.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Security;

// Local interactive recovery; this type is not exposed through controllers or pages.
internal static class LocalAccountRecovery
{
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    internal static bool IsRequested(string[] arguments) =>
        arguments.Length > 0 &&
        string.Equals(arguments[0], "recover-user", StringComparison.Ordinal);

    private static bool IsElevated()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return false;

        // The published container runs as uid 1001, which owns /data and /config.
        // Docker console access to this identity already requires host-level
        // privileges and avoids root-owned audit or key-ring files.
        var uid = GetEffectiveUserId();
        return uid == 0 || (uid == 1001 &&
            string.Equals(Environment.UserName, "bareprox", StringComparison.Ordinal));
    }

    private static string ReadSecret()
    {
        var password = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return password.ToString();
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (password.Length > 0) password.Length--;
            }
            else if (!char.IsControl(key.KeyChar) && password.Length < 128)
            {
                password.Append(key.KeyChar);
            }
        }
    }

    private static void RequireSucceeded(IdentityResult result, string action)
    {
        if (!result.Succeeded)
            throw new RecoveryValidationException(action + ": " +
                string.Join("; ", result.Errors.Select(x => x.Description)));
    }

    private sealed class RecoveryValidationException : Exception
    {
        internal RecoveryValidationException(string message) : base(message) { }
    }

    internal static async Task<int> RunAsync(
        IServiceProvider services, bool databaseConfigured, string[] arguments)
    {
        if (arguments.Length != 1 || !IsElevated() ||
            Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("Requires an authorized interactive local console.");
            return 1;
        }
        if (!databaseConfigured)
        {
            Console.Error.WriteLine("The application database is not configured.");
            return 1;
        }

        try
        {
            using var scope = services.CreateScope();
            var sp = scope.ServiceProvider;
            var users = sp.GetRequiredService<UserManager<IdentityUser>>();
            var db = sp.GetRequiredService<ApplicationDbContext>();
            var audit = sp.GetRequiredService<OperatorAuditTrail>();

            // Do not create a new database or run migrations in recovery mode.
            if (!await db.Database.CanConnectAsync())
            {
                Console.Error.WriteLine("Cannot connect to the configured user database.");
                return 1;
            }

            Console.WriteLine("BareProx local account recovery");
            Console.WriteLine("1 - Reset password");
            Console.WriteLine("2 - Disable/reset two-factor authentication");
            Console.Write("Action [1/2]: ");
            var action = Console.ReadLine()?.Trim();
            if (action is not ("1" or "2")) return 1;

            Console.Write("Exact username: ");
            var name = Console.ReadLine()?.Trim();
            if (string.IsNullOrWhiteSpace(name)) return 1;
            var user = await users.FindByNameAsync(name);
            if (user is null)
            {
                Console.Error.WriteLine("User not found.");
                return 1;
            }

            Console.Write($"Type '{user.UserName}' to confirm: ");
            if (!string.Equals(Console.ReadLine(), user.UserName, StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Cancelled.");
                return 1;
            }

            var operation = action == "1" ? "Local password recovery" : "Local two-factor recovery";
            if (action == "1")
            {
                Console.Write("New password (hidden): ");
                var password = ReadSecret();
                Console.Write("Confirm new password (hidden): ");
                var confirmation = ReadSecret();
                if (password.Length == 0 || password != confirmation)
                {
                    Console.Error.WriteLine("Passwords do not match.");
                    return 1;
                }

                await audit.RecordLocalRecoveryAsync(operation, user, "Requested", 202);
                try
                {
                    var token = await users.GeneratePasswordResetTokenAsync(user);
                    RequireSucceeded(await users.ResetPasswordAsync(user, token, password),
                        "Password reset refused");
                }
                catch
                {
                    await audit.RecordLocalRecoveryAsync(operation, user, "Failed", 500);
                    throw;
                }

                await audit.RecordLocalRecoveryAsync(operation, user, "Completed", 200);
                Console.WriteLine("Password reset completed. Existing sessions will be invalidated.");
                return 0;
            }

            // Preserve policy: mandatory-2FA users must enroll again at next sign-in.
            var required = await TwoFactorEnrollment.IsRequiredAsync(users, user);
            await audit.RecordLocalRecoveryAsync(operation, user, "Requested", 202);
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                RequireSucceeded(await users.SetTwoFactorEnabledAsync(user, false),
                    "Disabling two-factor authentication failed");
                RequireSucceeded(await users.ResetAuthenticatorKeyAsync(user),
                    "Resetting authenticator key failed");
                if (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 0) is null)
                    throw new RecoveryValidationException("Could not revoke recovery codes.");
                RequireSucceeded(await users.UpdateSecurityStampAsync(user),
                    "Invalidating existing sessions failed");
                await transaction.CommitAsync();
            }
            catch
            {
                await audit.RecordLocalRecoveryAsync(operation, user, "Failed", 500);
                throw;
            }

            await audit.RecordLocalRecoveryAsync(operation, user, "Completed", 200);
            Console.WriteLine(required
                ? "Authenticator reset. Mandatory 2FA remains enabled; enrollment is required at next sign-in."
                : "Two-factor authentication disabled. Existing sessions will be invalidated.");
            return 0;
        }
        catch (RecoveryValidationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            // Do not echo database connection strings or secrets.
            Console.Error.WriteLine($"Recovery failed ({ex.GetType().Name}). Check the server audit log.");
            return 1;
        }
    }
}
