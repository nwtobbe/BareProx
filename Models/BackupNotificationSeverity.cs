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

namespace BareProx.Models;

/// <summary>
/// Threshold for backup email notifications. Warnings includes failures.
/// Existing records without a stored severity keep their legacy behavior.
/// </summary>
public static class BackupNotificationSeverity
{
    public const string None = "None";
    public const string Failure = "Failure";
    public const string Warnings = "Warnings";

    public static string Resolve(string? stored, bool legacyEnabled) =>
        stored is None or Failure or Warnings ? stored :
        legacyEnabled ? Warnings : None;

    public static bool Allows(string? stored, bool legacyEnabled, string outcome)
    {
        var severity = Resolve(stored, legacyEnabled);
        return outcome switch
        {
            "Error" or "Failure" or "Failed" => severity is Failure or Warnings,
            "Warning" => severity == Warnings,
            _ => false
        };
    }
}
