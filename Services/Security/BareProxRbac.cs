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

// BareProx — centralized, fail-closed role and permission authorization.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Security;

public static class BareProxPermissions
{
    public const string DashboardView = "dashboard.view";
    public const string InfrastructureView = "infrastructure.view";
    public const string InfrastructureManage = "infrastructure.manage";
    public const string BackupView = "backup.view";
    public const string BackupManage = "backup.manage";
    public const string BackupRun = "backup.run";
    public const string BackupRestore = "backup.restore";
    public const string MigrationView = "migration.view";
    public const string MigrationManage = "migration.manage";
    public const string MigrationSettingsView = "migration.settings.view";
    public const string MigrationSettingsManage = "migration.settings.manage"; // legacy/derived aggregate, never editable
    public const string MigrationDatastoresView = "migration.settings.datastores.view";
    public const string MigrationDatastoresManage = "migration.settings.datastores.manage";
    public const string MigrationVmidView = "migration.settings.vmid.view";
    public const string MigrationVmidManage = "migration.settings.vmid.manage";
    public const string MigrationVCenterView = "migration.settings.vcenter.view";
    public const string MigrationVCenterManage = "migration.settings.vcenter.manage";
    public const string MigrationConcurrencyView = "migration.settings.concurrency.view";
    public const string MigrationConcurrencyManage = "migration.settings.concurrency.manage";
    public const string MigrationVerificationView = "migration.settings.verification.view";
    public const string MigrationVerificationManage = "migration.settings.verification.manage";
    public const string MigrationTimeoutsView = "migration.settings.timeouts.view";
    public const string MigrationTimeoutsManage = "migration.settings.timeouts.manage";
    public const string MigrationLinuxPackagesView = "migration.settings.linuxpackages.view";
    public const string MigrationLinuxPackagesManage = "migration.settings.linuxpackages.manage";

    public static readonly IReadOnlyList<string> MigrationSettingsPanes =
        Array.AsReadOnly(new[] { "datastores", "vmid", "vcenter", "concurrency", "verification", "timeouts", "linuxpackages" });

    public static string? MigrationPanePermission(string? pane, bool manage) => pane switch
    {
        "datastores" => manage ? MigrationDatastoresManage : MigrationDatastoresView,
        "vmid" => manage ? MigrationVmidManage : MigrationVmidView,
        "vcenter" => manage ? MigrationVCenterManage : MigrationVCenterView,
        "concurrency" => manage ? MigrationConcurrencyManage : MigrationConcurrencyView,
        "verification" => manage ? MigrationVerificationManage : MigrationVerificationView,
        "timeouts" => manage ? MigrationTimeoutsManage : MigrationTimeoutsView,
        "linuxpackages" => manage ? MigrationLinuxPackagesManage : MigrationLinuxPackagesView,
        _ => null
    };

    public static bool IsLegacyMigrationSettingsPermission(string permission) =>
        permission is MigrationSettingsView or MigrationSettingsManage or MigrationConfigure;

    public static bool IsMigrationPanePermission(string permission) =>
        MigrationSettingsPanes.Any(p => MigrationPanePermission(p, false) == permission ||
            MigrationPanePermission(p, true) == permission);

    public static string PermissionLabel(string permission) => permission switch
    {
        MigrationDatastoresView => "Migration datastores — View",
        MigrationDatastoresManage => "Migration datastores — Manage",
        MigrationVmidView => "Destination VMID — View",
        MigrationVmidManage => "Destination VMID — Manage",
        MigrationVCenterView => "vCenter credentials — View",
        MigrationVCenterManage => "vCenter credentials — Manage",
        MigrationConcurrencyView => "Migration concurrency — View",
        MigrationConcurrencyManage => "Migration concurrency — Manage",
        MigrationVerificationView => "Disk verification — View",
        MigrationVerificationManage => "Disk verification — Manage",
        MigrationTimeoutsView => "Migration timeouts — View",
        MigrationTimeoutsManage => "Migration timeouts — Manage",
        MigrationLinuxPackagesView => "Linux offline packages — View",
        MigrationLinuxPackagesManage => "Linux offline packages — Manage",
        _ => permission
    };
    public const string MigrationQueue = "migration.queue";
    public const string MigrationExecute = "migration.execute";
    public const string MigrationConfigure = "migration.configure";
    public const string MigrationRefresh = "migration.refresh";
    public const string MigrationRevert = "migration.revert";
    public const string MigrationRecover = "migration.recover";
    public const string ReportsView = "reports.view";
    public const string ReportsSend = "reports.send";
    public const string SettingsView = "settings.view";
    public const string SettingsManage = "settings.manage";
    public const string UsersView = "users.view";
    public const string UsersManage = "users.manage";
    public const string ClaimType = "bareprox.permission";

    public static bool RequiresAdministrator(string permission) =>
        permission is SettingsView or SettingsManage or UsersView or UsersManage;

    public static string? ViewForManage(string permission) => permission switch
    {
        InfrastructureManage => InfrastructureView,
        BackupManage => BackupView,
        MigrationManage => MigrationView,
        MigrationSettingsManage => MigrationSettingsView,
        MigrationDatastoresManage => MigrationDatastoresView,
        MigrationVmidManage => MigrationVmidView,
        MigrationVCenterManage => MigrationVCenterView,
        MigrationConcurrencyManage => MigrationConcurrencyView,
        MigrationVerificationManage => MigrationVerificationView,
        MigrationTimeoutsManage => MigrationTimeoutsView,
        MigrationLinuxPackagesManage => MigrationLinuxPackagesView,
        SettingsManage => SettingsView,
        UsersManage => UsersView,
        _ => null
    };

    public static void IncludeViewPermissions(HashSet<string> permissions)
    {
        foreach (var permission in All)
        {
            if (ViewForManage(permission) is { } view && permissions.Contains(permission))
                permissions.Add(view);
        }
    }

    public static readonly IReadOnlyList<string> MigrationManagedActions =
        Array.AsReadOnly(new[] { MigrationQueue, MigrationExecute, MigrationRefresh });

    public static readonly string[] All =
    {
        DashboardView, InfrastructureView, InfrastructureManage,
        BackupView, BackupManage, BackupRun, BackupRestore,
        MigrationView, MigrationManage, MigrationSettingsView, MigrationSettingsManage,
        MigrationDatastoresView, MigrationDatastoresManage, MigrationVmidView, MigrationVmidManage, MigrationVCenterView, MigrationVCenterManage, MigrationConcurrencyView, MigrationConcurrencyManage, MigrationVerificationView, MigrationVerificationManage, MigrationTimeoutsView, MigrationTimeoutsManage, MigrationLinuxPackagesView, MigrationLinuxPackagesManage,
        MigrationQueue, MigrationExecute, MigrationConfigure, MigrationRefresh, MigrationRevert,
        MigrationRecover, ReportsView, ReportsSend, SettingsView, SettingsManage, UsersView, UsersManage
    };
}

public static class BareProxRoles
{
    public const string Administrator = "Administrator";
    public const string InfrastructureAdmin = "Infrastructure Admin";
    public const string BackupOperator = "Backup Operator";
    public const string RestoreOperator = "Restore Operator";
    public const string MigrationOperator = "Migration Operator";
    public const string RecoveryAdmin = "Recovery Administrator";
    public const string Viewer = "Viewer";

    public static bool IsAdministrator(string role) =>
        string.Equals(role, Administrator, StringComparison.OrdinalIgnoreCase);

    public static bool CanAccessSettings(IEnumerable<string> roles) =>
        roles.Any(role => !string.Equals(role, Viewer, StringComparison.OrdinalIgnoreCase));

    // A role edited after the granular-permission upgrade must not be
    // mistaken for an old untouched stock role, even if its grants match.
    internal const string GranularRoleClaimType = "bareprox.role.granular-settings";
    private const string GranularRoleMarker = "__granular-settings-role";
    private static readonly string[] PreviousMigrationOperatorDefaults =
    {
        BareProxPermissions.DashboardView, BareProxPermissions.InfrastructureView,
        BareProxPermissions.MigrationView, BareProxPermissions.MigrationQueue,
        BareProxPermissions.MigrationExecute, BareProxPermissions.MigrationRefresh,
        BareProxPermissions.ReportsView
    };

    public static bool CanGrant(string role, string permission)
    {
        if (BareProxPermissions.RequiresAdministrator(permission))
            return IsAdministrator(role);
        if (!string.Equals(role, MigrationOperator, StringComparison.OrdinalIgnoreCase))
            return true;

        return BareProxPermissions.IsMigrationPanePermission(permission) ||
            permission is BareProxPermissions.DashboardView or BareProxPermissions.MigrationView or
            BareProxPermissions.MigrationManage or BareProxPermissions.MigrationSettingsView or
            BareProxPermissions.MigrationSettingsManage or BareProxPermissions.MigrationConfigure or
            BareProxPermissions.MigrationQueue or BareProxPermissions.MigrationExecute or
            BareProxPermissions.MigrationRefresh or BareProxPermissions.MigrationRevert or
            BareProxPermissions.MigrationRecover or BareProxPermissions.ReportsView or
            BareProxPermissions.ReportsSend;
    }

    public static HashSet<string> ConfiguredPermissions(string role, IEnumerable<string> permissions)
    {
        var configured = permissions.ToHashSet(StringComparer.Ordinal);
        // Ignore retired experimental conversion grants on existing roles.
        configured.Remove("migration.settings.conversion.view");
        configured.Remove("migration.settings.conversion.manage");
        var granular = configured.Remove(GranularRoleMarker);
        // Preserve the pre-existing stock-role upgrade behavior exactly once
        // until an administrator explicitly saves the role with granular grants.
        if (!granular && string.Equals(role, MigrationOperator, StringComparison.OrdinalIgnoreCase) &&
            configured.SetEquals(PreviousMigrationOperatorDefaults))
            configured = Defaults[MigrationOperator].ToHashSet(StringComparer.Ordinal);

        if (IsAdministrator(role))
            return BareProxPermissions.All.Where(p => !BareProxPermissions.IsLegacyMigrationSettingsPermission(p))
                .ToHashSet(StringComparer.Ordinal);

        // Project old grants onto the formerly accessible panes only. Linux
        // packages was administrator-only and must never be granted by upgrade.
        var legacyManage = configured.Remove(BareProxPermissions.MigrationSettingsManage);
        legacyManage |= configured.Remove(BareProxPermissions.MigrationConfigure);
        var legacyView = configured.Remove(BareProxPermissions.MigrationSettingsView);
        foreach (var pane in BareProxPermissions.MigrationSettingsPanes.Where(p => p != "linuxpackages"))
        {
            if (legacyManage) configured.Add(BareProxPermissions.MigrationPanePermission(pane, true)!);
            if (legacyView) configured.Add(BareProxPermissions.MigrationPanePermission(pane, false)!);
        }
        configured.RemoveWhere(permission => !CanGrant(role, permission));
        BareProxPermissions.IncludeViewPermissions(configured);
        return configured;
    }

    public static HashSet<string> EffectivePermissions(string role, IEnumerable<string> permissions)
    {
        var effective = ConfiguredPermissions(role, permissions);
        if (effective.Contains(BareProxPermissions.MigrationManage))
            effective.UnionWith(BareProxPermissions.MigrationManagedActions);
        // Aggregate policies serve only the shared settings route and parent
        // navigation. Each actual pane/action must enforce its own permission.
        if (BareProxPermissions.MigrationSettingsPanes.Any(p =>
            effective.Contains(BareProxPermissions.MigrationPanePermission(p, false)!)))
            effective.Add(BareProxPermissions.MigrationSettingsView);
        if (BareProxPermissions.MigrationSettingsPanes.Any(p =>
            effective.Contains(BareProxPermissions.MigrationPanePermission(p, true)!)))
        {
            effective.Add(BareProxPermissions.MigrationSettingsManage);
            effective.Add(BareProxPermissions.MigrationConfigure);
        }
        return effective;
    }

    public static IEnumerable<string> PermissionClaims(IEnumerable<Claim> claims)
    {
        foreach (var claim in claims)
        {
            if (claim.Type == BareProxPermissions.ClaimType && claim.Value != GranularRoleMarker)
                yield return claim.Value;
            else if (claim.Type == GranularRoleClaimType && claim.Value == "1")
                yield return GranularRoleMarker;
        }
    }

    public static readonly IReadOnlyDictionary<string, string[]> Defaults =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            [Administrator] = BareProxPermissions.All,
            [InfrastructureAdmin] = new[]
            {
                BareProxPermissions.DashboardView, BareProxPermissions.InfrastructureView,
                BareProxPermissions.InfrastructureManage, BareProxPermissions.BackupView,
                BareProxPermissions.MigrationView,
                BareProxPermissions.MigrationDatastoresManage,
                BareProxPermissions.MigrationVmidManage,
                BareProxPermissions.MigrationVCenterManage,
                BareProxPermissions.MigrationConcurrencyManage,
                BareProxPermissions.MigrationVerificationManage,
                BareProxPermissions.MigrationTimeoutsManage, BareProxPermissions.MigrationRefresh,
                BareProxPermissions.ReportsView
            },
            [BackupOperator] = new[]
            {
                BareProxPermissions.DashboardView, BareProxPermissions.InfrastructureView,
                BareProxPermissions.BackupView, BareProxPermissions.BackupManage,
                BareProxPermissions.BackupRun, BareProxPermissions.BackupRestore,
                BareProxPermissions.ReportsView, BareProxPermissions.ReportsSend,
                BareProxPermissions.MigrationView
            },
            [RestoreOperator] = new[]
            {
                BareProxPermissions.DashboardView, BareProxPermissions.InfrastructureView,
                BareProxPermissions.BackupView, BareProxPermissions.BackupRestore,
                BareProxPermissions.ReportsView
            },
            [MigrationOperator] = new[]
            {
                BareProxPermissions.DashboardView, BareProxPermissions.MigrationView,
                BareProxPermissions.MigrationManage,
                BareProxPermissions.MigrationDatastoresManage,
                BareProxPermissions.MigrationVmidManage,
                BareProxPermissions.MigrationVCenterManage,
                BareProxPermissions.MigrationConcurrencyManage,
                BareProxPermissions.MigrationVerificationManage,
                BareProxPermissions.MigrationTimeoutsManage, BareProxPermissions.MigrationRevert,
                BareProxPermissions.MigrationRecover, BareProxPermissions.ReportsView,
                BareProxPermissions.ReportsSend
            },
            [RecoveryAdmin] = new[]
            {
                BareProxPermissions.DashboardView, BareProxPermissions.InfrastructureView,
                BareProxPermissions.MigrationView, BareProxPermissions.MigrationRevert,
                BareProxPermissions.MigrationRecover, BareProxPermissions.ReportsView
            },
            [Viewer] = new[]
            {
                BareProxPermissions.DashboardView, BareProxPermissions.InfrastructureView,
                BareProxPermissions.BackupView, BareProxPermissions.MigrationView,
                BareProxPermissions.ReportsView
            }
        };
}

public sealed class BareProxPermissionRequirement : IAuthorizationRequirement
{
    public BareProxPermissionRequirement(string permission, bool requiresSettingsAccess = false)
    {
        Permission = permission;
        RequiresSettingsAccess = requiresSettingsAccess;
    }

    public string Permission { get; }
    public bool RequiresSettingsAccess { get; }
}

/// <summary>
/// Read the CURRENT role membership and role permission claims from Identity.
/// Changes, lockouts and deletions take effect without waiting for an old
/// cookie's role claims or a browser refresh. No success when DB is unreachable.
/// </summary>
public sealed class BareProxPermissionHandler : AuthorizationHandler<BareProxPermissionRequirement>
{
    private readonly UserManager<IdentityUser> _users;
    private readonly RoleManager<IdentityRole> _roles;

    public BareProxPermissionHandler(UserManager<IdentityUser> users, RoleManager<IdentityRole> roles)
    {
        _users = users;
        _roles = roles;
    }

    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context, BareProxPermissionRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true) return;
        var user = await _users.GetUserAsync(context.User);
        if (user is null || user.LockoutEnd > DateTimeOffset.UtcNow) return;

        var roleNames = await _users.GetRolesAsync(user);
        if (requirement.RequiresSettingsAccess && !BareProxRoles.CanAccessSettings(roleNames)) return;

        foreach (var name in roleNames)
        {
            if (!BareProxRoles.CanGrant(name, requirement.Permission)) continue;

            var role = await _roles.FindByNameAsync(name);
            if (role is null) continue;
            var claims = await _roles.GetClaimsAsync(role);
            if (BareProxRoles.EffectivePermissions(name, BareProxRoles.PermissionClaims(claims))
                .Contains(requirement.Permission))
            {
                context.Succeed(requirement);
                return;
            }
        }
    }
}

/// <summary>
/// Explicit action map with a fail-closed fallback. A new MVC controller or
/// action has NO write access by default. This also protects controllers
/// currently using only [Authorize] and controllers with no such attribute.
/// Setup has its separate first-run/configuration lock and is excluded.
/// </summary>
public sealed class BareProxPermissionConvention : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        foreach (var controller in application.Controllers)
        {
            if (controller.ControllerName == "Setup") continue;
            foreach (var action in controller.Actions)
            {
                if (controller.ControllerName == "Home" && action.ActionName == "Privacy")
                    continue; // existing [AllowAnonymous] policy

                var permission = ForAction(controller.ControllerName, action);
                if (controller.ControllerName == "Cleanup" && permission != BareProxPermissions.BackupView)
                    action.Filters.Add(new AuthorizeFilter(BareProxPermissions.BackupView));

                if (IsSettingsAction(controller.ControllerName, action.ActionMethod.Name))
                {
                    var policy = new AuthorizationPolicyBuilder()
                        .RequireAuthenticatedUser()
                        .AddRequirements(new BareProxPermissionRequirement(permission, requiresSettingsAccess: true))
                        .Build();
                    action.Filters.Add(new AuthorizeFilter(policy));
                }
                else
                {
                    action.Filters.Add(new AuthorizeFilter(permission));
                }
            }
        }
    }

    private static bool IsSettingsAction(string controller, string action) => controller switch
    {
        "Settings" => action != "SaveAppearance",
        "StorageMaintenance" or "Cleanup" => true,
        _ => false
    };

    private static string ForAction(string controller, ActionModel action)
    {
        var name = action.ActionMethod.Name;
        var write = action.Attributes
            .OfType<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>()
            .SelectMany(attribute => attribute.HttpMethods)
            .Any(method => method is "POST" or "PUT" or "PATCH" or "DELETE");

        return controller switch
        {
            "Home" or "HomeDatastores" => BareProxPermissions.DashboardView,
            "Proxmox" => BareProxPermissions.InfrastructureView,
            "Updates" => BareProxPermissions.SettingsView,
            "Users" => name is "Index" or "Roles" ? BareProxPermissions.UsersView :
                BareProxPermissions.UsersManage,
            "SystemLogs" => write ? BareProxPermissions.SettingsManage :
                BareProxPermissions.SettingsView,
            "Jobs" => name == "Cancel" ? BareProxPermissions.BackupRun :
                BareProxPermissions.BackupView,
            "Backup" => name switch
            {
                "StartBackupNow" or "RunScheduleNow" => BareProxPermissions.BackupRun,
                "CreateSchedule" or "EditSchedule" when write => BareProxPermissions.BackupManage,
                "DeleteSchedule" or "ToggleScheduleState" => BareProxPermissions.BackupManage,
                _ => BareProxPermissions.BackupView
            },
            "Restore" => name == "PerformRestore" ? BareProxPermissions.BackupRestore :
                BareProxPermissions.BackupView,
            "Cleanup" => write ? BareProxPermissions.MigrationRecover :
                BareProxPermissions.BackupView,
            "Wafl" => name switch
            {
                "UpdateSnapMirror" => BareProxPermissions.InfrastructureManage,
                "MountSnapshot" or "PrepareAttachDisk" or "MountDiskFromSnapshot" =>
                    BareProxPermissions.BackupRestore,
                _ => write ? BareProxPermissions.InfrastructureManage :
                    BareProxPermissions.InfrastructureView
            },
            "StorageMaintenance" => write ? BareProxPermissions.InfrastructureManage :
                BareProxPermissions.InfrastructureView,
            "Settings" => name switch
            {
                "SaveAppearance" => BareProxPermissions.DashboardView,
                "ProxmoxHub" or "NetappHub" or "GetVolumesTree" or
                "GetSelectedNetappVolumes" or "GetInUseSelectedVolumeUuids" or
                "GetProxmoxDiscoveryStatus" or "ApiTokenPolicy" => BareProxPermissions.InfrastructureView,
                "Config" when !write => BareProxPermissions.SettingsView,
                "AddCluster" or "EditCluster" or "EditClusterAuth" or "DeleteCluster" or
                "AuthenticateCluster" or "AddHost" or "DeleteHost" or "ConfigureClusterSsh" or "RecheckSshHostKey" or "ConfirmSshHostKey" or "RevokePreviousSshKeys" or
                "StartProxmoxDiscovery" or "CreateClusterFromDiscovery" or
                "Create" or "Edit" or "DeleteConfirmed" or "SaveSelectedStorage" or
                "SaveNetappSelectedVolumes" => BareProxPermissions.InfrastructureManage,
                _ => write ? BareProxPermissions.SettingsManage : BareProxPermissions.SettingsView
            },
            "Migration" => name switch
            {
                "LinuxPackages" or "DownloadRhelBundleScript" => BareProxPermissions.MigrationLinuxPackagesView,
                "UploadRhelBundle" or "RhelDownloadSources" or "VerifyRhelDownloadSource" or "AcquireRhelBundle" or
                    "RhelAcquisitionProgress" or "RemoveRhelBundle" => BareProxPermissions.MigrationLinuxPackagesManage,
                "Settings" => write ? BareProxPermissions.MigrationSettingsManage :
                    BareProxPermissions.MigrationSettingsView,
                "ScanRefresh" => BareProxPermissions.MigrationRefresh,
                "QueueAdd" or "QueueEdit" or "QueueRemove" or "QueueRemoveOptions" or "CancelPending" or
                    "BulkTemplates" or "BulkTemplateQueueAdd" or "BulkTemplateQueueBatch" or
                    "BulkTemplateQueuedSources" => BareProxPermissions.MigrationQueue,
                "QueueClear" => BareProxPermissions.MigrationRecover,
                "RunQueue" or "PauseQueue" or "PauseVm" or "ResumeVm" => BareProxPermissions.MigrationExecute,
                "QueueRevert" or "QueueRevertReview" or "QueueRevertProgress" =>
                    BareProxPermissions.MigrationRevert,
                _ => write ? BareProxPermissions.MigrationRecover : BareProxPermissions.MigrationView
            },
            "MigrationQueueControl" => name switch
            {
                "RecoveryState" or "QueueRecovery" or "NativeRecovery" or "ReconcileStoppedLocalLease" =>
                    BareProxPermissions.MigrationRecover,
                _ => write ? BareProxPermissions.MigrationExecute : BareProxPermissions.MigrationView
            },
            "MigrationAutomationStage" or "MigrationAutomationQueueStage" =>
                BareProxPermissions.MigrationExecute,
            "MigrationConcurrency" => BareProxPermissions.MigrationConcurrencyManage,
            "MigrationGuest" when name == "SourceNetworks" => BareProxPermissions.MigrationView,
            "MigrationGuest" or "MigrationGuestDiscovery" =>
                BareProxPermissions.MigrationQueue,
            "VCenterVerification" => BareProxPermissions.MigrationVCenterManage,
            "MigrationD4SiteTargets" => write ? BareProxPermissions.MigrationExecute :
                BareProxPermissions.MigrationView,
            "MigrationQueueProgress" => BareProxPermissions.MigrationView,
            "MigrationTemplates" => write ? BareProxPermissions.MigrationQueue :
                BareProxPermissions.MigrationView,
            "MigrationReports" => BareProxPermissions.ReportsView,
            "MigrationReportEmail" => write ? BareProxPermissions.ReportsSend :
                BareProxPermissions.ReportsView,
            _ => BareProxPermissions.UsersManage // unknown controllers: admin only
        };
    }
}

/// <summary>
/// Idempotent role bootstrap against existing Identity tables. Never grants
/// an arbitrary multi-user account Administrator, and never wipes role claims.
/// </summary>
public static class BareProxRoleSeeder
{
    public static async Task SeedAsync(
        UserManager<IdentityUser> users, RoleManager<IdentityRole> roles,
        ILogger logger)
    {
        foreach (var definition in BareProxRoles.Defaults)
        {
            var role = await roles.FindByNameAsync(definition.Key);
            if (role is null)
            {
                role = new IdentityRole(definition.Key);
                var created = await roles.CreateAsync(role);
                if (!created.Succeeded)
                    throw new InvalidOperationException("Could not create RBAC role " + definition.Key +
                        ": " + string.Join("; ", created.Errors.Select(e => e.Code)));
            }

            // Seed defaults once, then preserve deliberate administrator edits
            // including removal of every permission from a non-admin role.
            const string initializedType = "bareprox.role.initialized";
            var claims = await roles.GetClaimsAsync(role);
            if (!claims.Any(c => c.Type == initializedType && c.Value == "1"))
            {
                var existing = claims.Where(c => c.Type == BareProxPermissions.ClaimType)
                    .Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
                foreach (var permission in definition.Value)
                {
                    if (existing.Contains(permission)) continue;
                    var result = await roles.AddClaimAsync(role,
                        new Claim(BareProxPermissions.ClaimType, permission));
                    if (!result.Succeeded)
                        throw new InvalidOperationException("Could not seed RBAC permission " + permission);
                }
                var marked = await roles.AddClaimAsync(role,
                    new Claim(initializedType, "1"));
                if (!marked.Succeeded)
                    throw new InvalidOperationException("Could not mark RBAC role initialized: " + role.Name);
            }
        }

        var admins = await users.GetUsersInRoleAsync(BareProxRoles.Administrator);
        if (admins.Count == 0)
        {
            // The pre-existing BareProx bootstrap identity was "Overseer".
            // Never automatically promote a random account in a multi-user system.
            var overseer = await users.FindByNameAsync("Overseer");
            var candidate = overseer;
            if (candidate is null)
            {
                var existingUsers = await users.Users.OrderBy(u => u.Id).Take(2).ToListAsync();
                if (existingUsers.Count == 1) candidate = existingUsers[0];
            }
            if (candidate is not null)
            {
                var result = await users.AddToRoleAsync(candidate, BareProxRoles.Administrator);
                if (!result.Succeeded)
                    throw new InvalidOperationException("Could not grant bootstrap Administrator role.");
                logger.LogWarning("RBAC bootstrap: existing user {UserId} granted Administrator; change any default seed password immediately.", candidate.Id);
            }
            else
            {
                logger.LogCritical("RBAC has no Administrator and cannot safely select one. Restore the existing administrator through a controlled database recovery.");
            }
        }

        foreach (var user in await users.Users.ToListAsync())
        {
            var userRoles = await users.GetRolesAsync(user);
            if (!userRoles.Any(BareProxRoles.IsAdministrator) &&
                await users.CountRecoveryCodesAsync(user) > 0 &&
                await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 0) is null)
            {
                logger.LogWarning("Could not revoke legacy recovery codes for non-Administrator {UserId}.",
                    user.Id);
            }

            if (userRoles.Count != 0) continue;
            var result = await users.AddToRoleAsync(user, BareProxRoles.Viewer);
            if (!result.Succeeded)
                throw new InvalidOperationException("Could not assign Viewer role to existing user " + user.Id);
        }
    }
}
