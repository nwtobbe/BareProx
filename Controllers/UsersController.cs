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
using BareProx.Models;
using BareProx.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Claims;

namespace BareProx.Controllers;

[Authorize]
public sealed class UsersController : Controller
{
    // Serialize operator-side administrator removal/demotion on one server.
    // Multi-instance deployments additionally need a DB-wide transaction/lease.
    private static readonly SemaphoreSlim AdminMutationGate = new(1, 1);
    private readonly UserManager<IdentityUser> _users;
    private readonly SignInManager<IdentityUser> _signIn;
    private readonly RoleManager<IdentityRole> _roles;
    private readonly ApplicationDbContext _db;
    private readonly ILogger<UsersController> _logger;
    private readonly IMemoryCache _layoutCache;

    public UsersController(UserManager<IdentityUser> users, SignInManager<IdentityUser> signIn,
        RoleManager<IdentityRole> roles, ApplicationDbContext db,
        ILogger<UsersController> logger, IMemoryCache layoutCache)
    {
        _users = users;
        _signIn = signIn;
        _roles = roles;
        _db = db;
        _logger = logger;
        _layoutCache = layoutCache;
    }

    private void InvalidateUserLayoutMenu(string userId)
    {
        _layoutCache.Remove("BareProx.Layout.Menu." + userId + ".ready");
        _layoutCache.Remove("BareProx.Layout.Menu." + userId + ".enrollment");
    }

    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var users = await _users.Users.AsNoTracking()
            .Select(u => new UserListItemVm
            {
                Id = u.Id,
                UserName = u.UserName ?? "",
                Email = u.Email ?? "",
                TwoFactorEnabled = u.TwoFactorEnabled,
                IsLocked = u.LockoutEnd.HasValue && u.LockoutEnd > now,
                LockoutEnd = u.LockoutEnd.HasValue
                    ? u.LockoutEnd.Value.UtcDateTime : (DateTime?)null
            })
            .ToListAsync(ct);
        var requiredUserIds = (await _db.UserClaims.AsNoTracking()
            .Where(claim => claim.ClaimType == TwoFactorEnrollment.ClaimType && claim.ClaimValue == TwoFactorEnrollment.ClaimValue)
            .Select(claim => claim.UserId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        foreach (var row in users)
        {
            row.TwoFactorRequired = requiredUserIds.Contains(row.Id);
            var identity = await _users.FindByIdAsync(row.Id);
            if (identity is not null)
                row.Roles = (await _users.GetRolesAsync(identity)).ToList();
        }

        ViewData["CurrentUserId"] = _users.GetUserId(User);
        return View(new UsersAdministrationVm
        {
            Users = users,
            PasswordRequiredLength = _users.Options.Password.RequiredLength,
            PasswordRequiredUniqueChars = _users.Options.Password.RequiredUniqueChars,
            PasswordRequireDigit = _users.Options.Password.RequireDigit,
            PasswordRequireLowercase = _users.Options.Password.RequireLowercase,
            PasswordRequireUppercase = _users.Options.Password.RequireUppercase,
            PasswordRequireNonAlphanumeric = _users.Options.Password.RequireNonAlphanumeric
        });
    }

    [HttpGet]
    public async Task<IActionResult> Roles()
    {
        var roles = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in BareProxRoles.Defaults.Keys)
        {
            var role = await _roles.FindByNameAsync(name);
            roles[name] = role is null ? Array.Empty<string>() :
                BareProxRoles.ConfiguredPermissions(name,
                    BareProxRoles.PermissionClaims(await _roles.GetClaimsAsync(role)))
                    .OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        return View(new RolePermissionsVm
        {
            RolePermissions = roles,
            AvailablePermissions = BareProxPermissions.All
                .Where(permission => !BareProxPermissions.IsLegacyMigrationSettingsPermission(permission)).ToList()
        });
    }

    private static List<string>? ValidateRoles(IEnumerable<string>? requested)
    {
        var roles = (requested ?? Array.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (roles.Count == 0 || roles.Any(r => !BareProxRoles.Defaults.ContainsKey(r)))
            return null;
        // Administrator and Viewer are individually exclusive. Operator
        // roles (including Backup + Restore) may be combined deliberately.
        if (roles.Count > 1 && roles.Any(r =>
            string.Equals(r, BareProxRoles.Administrator, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r, BareProxRoles.Viewer, StringComparison.OrdinalIgnoreCase)))
            return null;
        return roles;
    }

    private async Task<bool> HasAnotherAvailableAdministratorAsync(string excludedId)
    {
        var admins = await _users.GetUsersInRoleAsync(BareProxRoles.Administrator);
        return admins.Any(u => u.Id != excludedId &&
            (!u.LockoutEnd.HasValue || u.LockoutEnd <= DateTimeOffset.UtcNow));
    }

    private bool IsCurrentUser(string id) =>
        string.Equals(_users.GetUserId(User), id, StringComparison.Ordinal);

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateUserVm input, CancellationToken ct)
    {
        OperatorAuditTrail.SetOutcome(HttpContext, "Rejected");
        var requestedRoles = ValidateRoles(input.Roles);
        if (!ModelState.IsValid || requestedRoles is null)
        {
            TempData["Error"] = "Provide a username, valid optional email, acceptable password and roles. Administrator and Viewer must each be assigned alone.";
            return RedirectToAction(nameof(Index));
        }

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var user = new IdentityUser
        {
            UserName = input.UserName.Trim(),
            Email = string.IsNullOrWhiteSpace(input.Email) ? null : input.Email.Trim(),
            EmailConfirmed = !string.IsNullOrWhiteSpace(input.Email)
        };
        var created = await _users.CreateAsync(user, input.Password);
        if (!created.Succeeded)
        {
            TempData["Error"] = string.Join("; ", created.Errors.Select(x => x.Description));
            return RedirectToAction(nameof(Index));
        }

        var assigned = await _users.AddToRolesAsync(user, requestedRoles);
        if (!assigned.Succeeded)
        {
            TempData["Error"] = string.Join("; ", assigned.Errors.Select(x => x.Description));
            return RedirectToAction(nameof(Index)); // transaction rolls back user creation
        }
        if (input.RequireTwoFactor)
        {
            var required = await _users.AddClaimAsync(user,
                new Claim(TwoFactorEnrollment.ClaimType, TwoFactorEnrollment.ClaimValue));
            if (!required.Succeeded)
            {
                TempData["Error"] = "Could not require two-factor authentication for this user.";
                return RedirectToAction(nameof(Index));
            }
        }
        await tx.CommitAsync(ct);
        _logger.LogWarning("RBAC user created actor={ActorId} target={TargetUserId} roles={Roles} twoFactorRequired={TwoFactorRequired}",
            _users.GetUserId(User), user.Id, string.Join(",", requestedRoles), input.RequireTwoFactor);
        OperatorAuditTrail.SetTarget(HttpContext, $"User {user.UserName} ({user.Id})");
        OperatorAuditTrail.SetOutcome(HttpContext, "Completed");
        TempData["Msg"] = "User created.";
        return RedirectToAction(nameof(Index));
    }

    // Live validation uses the SAME Identity password validators as Create
    // and ResetPassword. No user is persisted, no password is logged or stored.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ValidatePassword(
        [FromForm] string? userName, [FromForm] string? password)
    {
        if (string.IsNullOrWhiteSpace(password))
            return Ok(new { valid = false, errors = new[] { "Enter a password." } });
        var candidate = new IdentityUser { UserName = (userName ?? string.Empty).Trim() };
        var errors = new List<string>();
        foreach (var validator in _users.PasswordValidators)
        {
            var result = await validator.ValidateAsync(_users, candidate, password);
            if (!result.Succeeded)
                errors.AddRange(result.Errors.Select(x => x.Description));
        }
        return Ok(new { valid = errors.Count == 0, errors });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(EditUserVm input, CancellationToken ct)
    {
        OperatorAuditTrail.SetOutcome(HttpContext, "Rejected");
        var desired = ValidateRoles(input.Roles);
        if (!ModelState.IsValid || desired is null)
        {
            TempData["Error"] = "Choose at least one valid role; Administrator and Viewer cannot be combined with other roles. Email is optional.";
            return RedirectToAction(nameof(Index));
        }

        await AdminMutationGate.WaitAsync(ct);
        try
        {
            var user = await _users.FindByIdAsync(input.Id);
            if (user is null) return NotFound();
            OperatorAuditTrail.SetTarget(HttpContext, $"User {user.UserName} ({user.Id})");
            var old = (await _users.GetRolesAsync(user)).ToList();
            var isSelf = IsCurrentUser(user.Id);
            var requirementClaims = (await _users.GetClaimsAsync(user))
                .Where(TwoFactorEnrollment.IsRequiredClaim).ToArray();
            var wasRequired = requirementClaims.Length > 0;
            var requireTwoFactor = input.RequireTwoFactor ?? wasRequired;
            var requirementChanged = requireTwoFactor != wasRequired;

            // User administration must not change the actor's own access or
            // enrollment policy. Personal 2FA setup remains in account settings.
            if (isSelf && (input.Lock || requirementChanged ||
                !new HashSet<string>(old, StringComparer.OrdinalIgnoreCase).SetEquals(desired)))
            {
                TempData["Error"] = "You cannot lock your own account, change your own roles or change your own two-factor requirement.";
                return RedirectToAction(nameof(Index));
            }

            var wasAdministrator = old.Any(BareProxRoles.IsAdministrator);
            var losingAdmin = wasAdministrator && !desired.Any(BareProxRoles.IsAdministrator);
            if ((losingAdmin || input.Lock) &&
                wasAdministrator &&
                !await HasAnotherAvailableAdministratorAsync(user.Id))
            {
                TempData["Error"] = "Cannot demote or lock the last available Administrator.";
                return RedirectToAction(nameof(Index));
            }
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            user.Email = string.IsNullOrWhiteSpace(input.Email) ? null : input.Email.Trim();
            var updated = await _users.UpdateAsync(user);
            if (!updated.Succeeded)
            {
                TempData["Error"] = string.Join("; ", updated.Errors.Select(x => x.Description));
                return RedirectToAction(nameof(Index));
            }

            var toAdd = desired.Except(old, StringComparer.OrdinalIgnoreCase).ToArray();
            var toRemove = old.Except(desired, StringComparer.OrdinalIgnoreCase).ToArray();
            if (toAdd.Length > 0)
            {
                var add = await _users.AddToRolesAsync(user, toAdd);
                if (!add.Succeeded)
                {
                    TempData["Error"] = string.Join("; ", add.Errors.Select(x => x.Description));
                    return RedirectToAction(nameof(Index));
                }
            }
            if (toRemove.Length > 0)
            {
                var remove = await _users.RemoveFromRolesAsync(user, toRemove);
                if (!remove.Succeeded)
                {
                    TempData["Error"] = string.Join("; ", remove.Errors.Select(x => x.Description));
                    return RedirectToAction(nameof(Index));
                }
            }
            if (losingAdmin && await _users.CountRecoveryCodesAsync(user) > 0 &&
                await _users.GenerateNewTwoFactorRecoveryCodesAsync(user, 0) is null)
            {
                TempData["Error"] = "Could not revoke Administrator recovery codes.";
                return RedirectToAction(nameof(Index));
            }

            if (!isSelf)
            {
                var lockout = await _users.SetLockoutEndDateAsync(user,
                    input.Lock ? DateTimeOffset.MaxValue : null);
                if (!lockout.Succeeded)
                {
                    TempData["Error"] = string.Join("; ", lockout.Errors.Select(x => x.Description));
                    return RedirectToAction(nameof(Index));
                }
            }


            if (requirementChanged)
            {
                var requirement = requireTwoFactor
                    ? await _users.AddClaimAsync(user, new Claim(TwoFactorEnrollment.ClaimType, TwoFactorEnrollment.ClaimValue))
                    : await _users.RemoveClaimsAsync(user, requirementClaims);
                if (!requirement.Succeeded || !(await _users.UpdateSecurityStampAsync(user)).Succeeded)
                {
                    TempData["Error"] = "Could not update the two-factor authentication requirement.";
                    return RedirectToAction(nameof(Index));
                }
            }

            await tx.CommitAsync(ct);
            // Role membership changes affect the layout's cached menu
            // permissions. Invalidate only after successful commit, never
            // during a failed or rolled-back user update.
            if (toAdd.Length > 0 || toRemove.Length > 0)
                InvalidateUserLayoutMenu(user.Id);
            _logger.LogWarning("RBAC user updated actor={ActorId} target={TargetUserId} roles={Roles} locked={Locked} twoFactorRequired={TwoFactorRequired}",
                _users.GetUserId(User), user.Id, string.Join(",", desired),
                user.LockoutEnd.HasValue && user.LockoutEnd > DateTimeOffset.UtcNow, requireTwoFactor);
            OperatorAuditTrail.SetOutcome(HttpContext, "Completed");
            TempData["Msg"] = "User updated.";
            return RedirectToAction(nameof(Index));
        }
        finally { AdminMutationGate.Release(); }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        OperatorAuditTrail.SetOutcome(HttpContext, "Rejected");
        if (IsCurrentUser(id))
        {
            TempData["Error"] = "You cannot delete your own account.";
            return RedirectToAction(nameof(Index));
        }

        await AdminMutationGate.WaitAsync(ct);
        try
        {
            var user = await _users.FindByIdAsync(id);
            if (user is null) return NotFound();
            OperatorAuditTrail.SetTarget(HttpContext, $"User {user.UserName} ({user.Id})");
            if (await _users.IsInRoleAsync(user, BareProxRoles.Administrator) &&
                !await HasAnotherAvailableAdministratorAsync(user.Id))
            {
                TempData["Error"] = "Cannot delete the last available Administrator.";
                return RedirectToAction(nameof(Index));
            }

            var result = await _users.DeleteAsync(user);
            if (!result.Succeeded)
            {
                TempData["Error"] = string.Join("; ", result.Errors.Select(x => x.Description));
                return RedirectToAction(nameof(Index));
            }
            _logger.LogWarning("RBAC user deleted actor={ActorId} target={TargetUserId}",
                _users.GetUserId(User), id);
            OperatorAuditTrail.SetOutcome(HttpContext, "Completed");
            TempData["Msg"] = "User deleted.";
            return RedirectToAction(nameof(Index));
        }
        finally { AdminMutationGate.Release(); }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(ChangePasswordVm input)
    {
        OperatorAuditTrail.SetOutcome(HttpContext, "Rejected");
        if (!ModelState.IsValid) return RedirectToAction(nameof(Index));
        var user = await _users.FindByIdAsync(input.Id);
        if (user is null) return NotFound();
        OperatorAuditTrail.SetTarget(HttpContext, $"User {user.UserName} ({user.Id})");
        var token = await _users.GeneratePasswordResetTokenAsync(user);
        var result = await _users.ResetPasswordAsync(user, token, input.NewPassword);
        if (result.Succeeded)
        {
            _logger.LogWarning("RBAC password reset actor={ActorId} target={TargetUserId}",
                _users.GetUserId(User), user.Id);
            OperatorAuditTrail.SetOutcome(HttpContext, "Completed");
            TempData["Msg"] = "Password changed.";
        }
        else
            TempData["Error"] = string.Join("; ", result.Errors.Select(x => x.Description));
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DisableTwoFactor(string id, CancellationToken ct)
    {
        OperatorAuditTrail.SetOutcome(HttpContext, "Rejected");
        if (string.IsNullOrWhiteSpace(id)) return BadRequest();

        await AdminMutationGate.WaitAsync(ct);
        try
        {
            var user = await _users.FindByIdAsync(id);
            if (user is null) return NotFound();

            OperatorAuditTrail.SetTarget(HttpContext, $"User {user.UserName} ({user.Id})");
            if (!await _users.GetTwoFactorEnabledAsync(user))
            {
                TempData["Msg"] = "Two-factor authentication is already off for this user.";
                OperatorAuditTrail.SetOutcome(HttpContext, "Already disabled");
                return RedirectToAction(nameof(Index));
            }

            var result = await _users.SetTwoFactorEnabledAsync(user, false);
            if (!result.Succeeded)
            {
                TempData["Error"] = "Could not disable two-factor authentication for this user. Try again.";
                return RedirectToAction(nameof(Index));
            }

            if (IsCurrentUser(user.Id))
            {
                await _signIn.ForgetTwoFactorClientAsync();
                await _signIn.RefreshSignInAsync(user);
            }

            OperatorAuditTrail.SetOutcome(HttpContext, "Completed");
            TempData["Msg"] = await TwoFactorEnrollment.IsRequiredAsync(_users, user)
                ? $"Two-factor authentication was reset for {user.UserName}. Setup is required at sign-in."
                : $"Two-factor authentication was disabled for {user.UserName}.";
            return RedirectToAction(nameof(Index));
        }
        finally { AdminMutationGate.Release(); }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateRolePermissions(EditRolePermissionsVm input,
        CancellationToken ct)
    {
        if (!ModelState.IsValid ||
            !BareProxRoles.Defaults.ContainsKey(input.RoleName) ||
            string.Equals(input.RoleName, BareProxRoles.Administrator,
                StringComparison.OrdinalIgnoreCase))
            return BadRequest("Administrator permissions are fixed and role must be valid.");
        var desired = (input.Permissions ?? new List<string>())
            .Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if (desired.Any(permission => !BareProxPermissions.All.Contains(permission, StringComparer.Ordinal) ||
                                      BareProxPermissions.IsLegacyMigrationSettingsPermission(permission) ||
                                      !BareProxRoles.CanGrant(input.RoleName, permission)))
            return BadRequest("The role cannot grant one or more requested permissions.");
        BareProxPermissions.IncludeViewPermissions(desired);

        await AdminMutationGate.WaitAsync(ct);
        try
        {
            var role = await _roles.FindByNameAsync(input.RoleName);
            if (role is null) return NotFound();
            OperatorAuditTrail.SetTarget(HttpContext, "Role " + role.Name);
            var roleClaims = await _roles.GetClaimsAsync(role);
            var existing = roleClaims.Where(x => x.Type == BareProxPermissions.ClaimType).ToList();
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            foreach (var old in existing.Where(c => !desired.Contains(c.Value)))
            {
                var removed = await _roles.RemoveClaimAsync(role, old);
                if (!removed.Succeeded)
                    throw new InvalidOperationException("Failed to remove role permission.");
            }
            var current = existing.Select(x => x.Value).ToHashSet(StringComparer.Ordinal);
            foreach (var permission in desired.Where(x => !current.Contains(x)))
            {
                var added = await _roles.AddClaimAsync(role,
                    new Claim(BareProxPermissions.ClaimType, permission));
                if (!added.Succeeded)
                    throw new InvalidOperationException("Failed to add role permission.");
            }
            if (!roleClaims.Any(x => x.Type == BareProxRoles.GranularRoleClaimType && x.Value == "1"))
            {
                var marked = await _roles.AddClaimAsync(role, new Claim(BareProxRoles.GranularRoleClaimType, "1"));
                if (!marked.Succeeded)
                    throw new InvalidOperationException("Failed to mark granular role permissions.");
            }
            await tx.CommitAsync(ct);
            _logger.LogWarning("RBAC role updated actor={ActorId} role={Role} permissions={Permissions}",
                _users.GetUserId(User), role.Name, string.Join(",", desired.OrderBy(x => x)));
            TempData["Msg"] = "Role permissions updated.";
            OperatorAuditTrail.SetOutcome(HttpContext, "Completed");
            return RedirectToAction(nameof(Roles));
        }
        finally { AdminMutationGate.Release(); }
    }
}
