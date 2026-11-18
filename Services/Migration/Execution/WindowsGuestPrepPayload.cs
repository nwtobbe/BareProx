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

namespace BareProx.Services.Migration;

// One inventory for both staging paths and the pre-mutation hash guard.
public static class WindowsGuestPrepPayload
{
    public const string PowerShell = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";
    public const string EntryPoint = "Invoke-BareProxGuestPrep.ps1";
    // Helpers, native interop, templates and third-party notices are embedded.
    public static IReadOnlyList<string> ScriptNames { get; } = Array.AsReadOnly(new[] { EntryPoint });

    // Existing command builders already quote their controlled option values.
    // -File executes the script in the tracked PowerShell PID (including progress).
    public static string Arguments(string staging, string command)
    {
        if (staging.IndexOfAny(['"', '\r', '\n']) >= 0)
            throw new ArgumentException("Invalid Windows GuestPrep staging directory.");
        return "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" +
            staging + "\\" + EntryPoint + "\" " + command;
    }
}
