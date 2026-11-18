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

using System.ComponentModel.DataAnnotations;

namespace BareProx.Models
{
    // For listing users
    public class UserListItemVm
    {
        public string Id { get; set; } = "";
        public string UserName { get; set; } = "";
        public string Email { get; set; } = "";
        public bool IsLocked { get; set; }
        public bool TwoFactorEnabled { get; set; }
        public bool TwoFactorRequired { get; set; }
        public DateTime? LockoutEnd { get; set; }
        public List<string> Roles { get; set; } = new();
    }

    // For creating
    public class CreateUserVm
    {
        [Required] public string UserName { get; set; } = "";
        [EmailAddress] public string? Email { get; set; }
        [Required][DataType(DataType.Password)] public string Password { get; set; } = "";
        public bool RequireTwoFactor { get; set; }
        public List<string> Roles { get; set; } = new();
    }

    // For editing email & lock
    public class EditUserVm
    {
        [Required] public string Id { get; set; } = "";
        [EmailAddress] public string? Email { get; set; }
        public bool Lock { get; set; }
        public bool? RequireTwoFactor { get; set; }
        public List<string> Roles { get; set; } = new();
    }

    public sealed class UsersAdministrationVm
    {
        public List<UserListItemVm> Users { get; set; } = new();
        public int PasswordRequiredLength { get; set; }
        public int PasswordRequiredUniqueChars { get; set; }
        public bool PasswordRequireDigit { get; set; }
        public bool PasswordRequireLowercase { get; set; }
        public bool PasswordRequireUppercase { get; set; }
        public bool PasswordRequireNonAlphanumeric { get; set; }
    }

    public sealed class RolePermissionsVm
    {
        public Dictionary<string, string[]> RolePermissions { get; set; } = new();
        public List<string> AvailablePermissions { get; set; } = new();
    }

    public sealed class EditRolePermissionsVm
    {
        [Required] public string RoleName { get; set; } = "";
        public List<string> Permissions { get; set; } = new();
    }

    // For password change
    public class ChangePasswordVm
    {
        [Required] public string Id { get; set; } = "";
        [Required][DataType(DataType.Password)] public string NewPassword { get; set; } = "";
        [Required]
        [Compare("NewPassword")]
        [DataType(DataType.Password)]
        public string ConfirmPassword { get; set; } = "";
    }
}
