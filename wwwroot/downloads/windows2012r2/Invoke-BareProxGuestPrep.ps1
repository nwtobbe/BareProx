#requires -version 4.0
<#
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
#>

<#
BareProx Windows GuestPrep - Windows Server 2012 R2 edition.
Staged only for the Server 2012 R2 two-boot route, under the same guest name
as the main script. It runs on the in-box PowerShell 4.0 and refuses every
other Windows version; Server 2016 and newer use ../Invoke-BareProxGuestPrep.ps1.
BareProx Windows GuestPrep - single-file distribution.
All commands, helpers and first-boot templates are embedded below.
Only driver INF/SYS/CAT, MSI payloads and per-VM data are supplied separately.
Source only: operator build/lab validation remains pending.

Third-party notices (preserved from BareProx.GuestPrep):
MIT License

Copyright(c) 2025 derhanns

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
#>
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$script:GuestPrepEntryPath = $PSCommandPath

#region Common.ps1 (embedded implementation)
# Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-or-later.
function Assert-Administrator {
    if (-not [Environment]::Is64BitProcess -or -not [Environment]::Is64BitOperatingSystem) { throw '64-bit Windows PowerShell is required.' }
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Administrator or SYSTEM rights required.' }
}
function Write-Result($Result, [string]$Path) {
    $json = $Result | ConvertTo-Json -Depth 64
    if ($Path) {
        $Path = [IO.Path]::GetFullPath($Path)
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
        $temporary = $Path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
        try {
            [IO.File]::WriteAllText($temporary, $json, (New-Object Text.UTF8Encoding($false)))
            if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temporary, $Path, [System.Management.Automation.Language.NullString]::Value) }
            else { [IO.File]::Move($temporary, $Path) }
        } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
    }
    $json
}
function Require-File([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'A required file path was not supplied.' }
    $full = [IO.Path]::GetFullPath($Path)
    if (-not [IO.File]::Exists($full)) { throw "Required file missing: $full" }
    return $full
}
function Quote-Literal([string]$Value) { return "'" + $Value.Replace("'", "''") + "'" }
function Join-WindowsArguments([string[]]$Values) {
    # Windows CommandLineToArgvW quoting, including quotes inside /TR actions.
    $quoted=@()
    foreach ($value in $Values) {
        $escaped=[regex]::Replace($value,'(\\*)"','$1$1\"')
        $escaped=[regex]::Replace($escaped,'(\\+)$','$1$1')
        $quoted+='"'+$escaped+'"'
    }
    return $quoted -join ' '
}
function Invoke-Native([string]$Executable, [string]$Arguments, [int]$TimeoutMilliseconds = 120000) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $Executable; $info.Arguments = $Arguments
    $info.UseShellExecute = $false; $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
    $process = New-Object Diagnostics.Process
    $process.StartInfo = $info
    try {
        if (-not $process.Start()) { throw "Could not start $Executable" }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutMilliseconds)) {
            $process.Kill()
            throw "Command timed out: $Executable. Inspect the guest before retrying."
        }
        return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $stdout.GetAwaiter().GetResult(); Error = $stderr.GetAwaiter().GetResult() }
    } finally { $process.Dispose() }
}
function Invoke-Companion([string]$Name, [hashtable]$Parameters, [int]$TimeoutMilliseconds = 1200000) {
    # Run a fixed embedded script in a child instance of THIS file. No extracted
    # helper files, code downloads, command-line script bodies or EXE fallback.
    $payload=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($Parameters | ConvertTo-Json -Compress -Depth 8)))
    $arguments=Join-WindowsArguments @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$script:GuestPrepEntryPath,'__embedded-companion',$Name,$payload)
    Invoke-Native (Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe') $arguments $TimeoutMilliseconds
}

#endregion

#region PnP compatibility (Windows Server 2012 R2)
# Get-PnpDevice and Get-PnpDeviceProperty first shipped with Windows 10 and
# Server 2016. Server 2012 R2 (PowerShell 4.0) has neither, so provide the
# small read-only subset this script uses through SetupAPI. Newer Windows
# keeps using the built-in cmdlets; nothing here is defined there.
if (-not (Get-Command -Name 'Get-PnpDevice' -CommandType Cmdlet,Function -ErrorAction SilentlyContinue)) {
function Initialize-PnpCompat {
    if ('BareProx.Compat.PnpEnumerator' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
namespace BareProx.Compat {
public sealed class PnpEntry
{
    public string InstanceId;
    public string Class;
    public string FriendlyName;
    public string Status;
    public bool Present;
}
public static class PnpEnumerator
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DevInfoData { public int Size; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
    private const uint DIGCF_PRESENT = 0x2;
    private const uint DIGCF_ALLCLASSES = 0x4;
    private const uint SPDRP_DEVICEDESC = 0x0;
    private const uint SPDRP_CLASS = 0x7;
    private const uint SPDRP_FRIENDLYNAME = 0xC;
    private const uint DN_HAS_PROBLEM = 0x400;
    private const int ERROR_NO_MORE_ITEMS = 259;
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref DevInfoData data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref DevInfoData data, StringBuilder id, int size, out int required);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref DevInfoData data, uint property, out uint type, byte[] buffer, int size, out int required);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);

    // presentOnly: like Get-PnpDevice -PresentOnly. Otherwise every registered
    // device instance, with non-present ones reported as Status "Unknown".
    public static PnpEntry[] List(bool presentOnly)
    {
        List<PnpEntry> present = Enumerate(DIGCF_ALLCLASSES | DIGCF_PRESENT, true);
        if (presentOnly) return present.ToArray();
        Dictionary<string, PnpEntry> live = new Dictionary<string, PnpEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (PnpEntry entry in present) live[entry.InstanceId] = entry;
        List<PnpEntry> all = new List<PnpEntry>();
        foreach (PnpEntry entry in Enumerate(DIGCF_ALLCLASSES, false))
        {
            PnpEntry match;
            all.Add(live.TryGetValue(entry.InstanceId, out match) ? match : entry);
        }
        return all.ToArray();
    }

    private static List<PnpEntry> Enumerate(uint flags, bool present)
    {
        IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, flags);
        if (set == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        List<PnpEntry> list = new List<PnpEntry>();
        try
        {
            for (uint index = 0; ; index++)
            {
                DevInfoData data = new DevInfoData();
                data.Size = Marshal.SizeOf(typeof(DevInfoData));
                if (!SetupDiEnumDeviceInfo(set, index, ref data))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == ERROR_NO_MORE_ITEMS) break;
                    throw new Win32Exception(error);
                }
                StringBuilder id = new StringBuilder(1024);
                int required;
                if (!SetupDiGetDeviceInstanceIdW(set, ref data, id, id.Capacity, out required))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                PnpEntry entry = new PnpEntry();
                entry.InstanceId = id.ToString();
                entry.Class = Property(set, ref data, SPDRP_CLASS);
                entry.FriendlyName = Property(set, ref data, SPDRP_FRIENDLYNAME) ?? Property(set, ref data, SPDRP_DEVICEDESC);
                entry.Present = present;
                entry.Status = present ? Status(data.DevInst) : "Unknown";
                list.Add(entry);
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
    }

    private static string Property(IntPtr set, ref DevInfoData data, uint property)
    {
        uint type;
        int required = 0;
        SetupDiGetDeviceRegistryPropertyW(set, ref data, property, out type, null, 0, out required);
        if (required <= 2) return null;
        byte[] buffer = new byte[required];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref data, property, out type, buffer, buffer.Length, out required)) return null;
        string text = Encoding.Unicode.GetString(buffer, 0, Math.Min(required, buffer.Length)).TrimEnd('\0');
        return text.Length == 0 ? null : text;
    }

    private static string Status(uint devInst)
    {
        uint status, problem;
        if (CM_Get_DevNode_Status(out status, out problem, devInst, 0) != 0) return "Unknown";
        return (status & DN_HAS_PROBLEM) != 0 ? "Error" : "OK";
    }
}
}
'@
}
function Get-PnpDevice {
    [CmdletBinding()]
    param([string[]]$InstanceId, [string[]]$Class, [switch]$PresentOnly)
    Initialize-PnpCompat
    foreach ($entry in [BareProx.Compat.PnpEnumerator]::List([bool]$PresentOnly)) {
        if ($InstanceId -and @($InstanceId | Where-Object { $_ -ieq $entry.InstanceId }).Count -eq 0) { continue }
        if ($Class -and @($Class | Where-Object { $_ -ieq $entry.Class }).Count -eq 0) { continue }
        [pscustomobject]@{ InstanceId=$entry.InstanceId; Class=$entry.Class; FriendlyName=$entry.FriendlyName; Status=$entry.Status; Present=$entry.Present }
    }
}
function Get-PnpDeviceProperty {
    [CmdletBinding()]
    param([Parameter(Mandatory=$true)][string]$InstanceId, [Parameter(Mandatory=$true)][string]$KeyName)
    # Only the presence property is used by this script.
    if ($KeyName -cne 'DEVPKEY_Device_IsPresent') { throw "Unsupported PnP property on this Windows version: $KeyName" }
    $match = @(Get-PnpDevice -InstanceId $InstanceId)
    if ($match.Count -ne 1) { Write-Error "PnP device not found: $InstanceId"; return }
    [pscustomobject]@{ InstanceId=$match[0].InstanceId; KeyName=$KeyName; Type='Boolean'; Data=[bool]$match[0].Present }
}
}
#endregion

#region Scsi.ps1 (embedded implementation)
# Copyright (C) 2025-2026 Tobias Modig. See the embedded third-party notices above.
# Staged Driver Store packages and synthetic Enum/Class registry values alone do
# NOT prove Windows can load its new SCSI boot controller.
$script:ScsiHardwareId = 'PCI\VEN_1AF4&DEV_1004&SUBSYS_00081AF4&REV_00'
$script:ScsiShortId = 'PCI\VEN_1AF4&DEV_1004'
$script:ScsiModernHardwareId = 'PCI\VEN_1AF4&DEV_1048&SUBSYS_11001AF4&REV_01'
$script:ScsiModernShortId = 'PCI\VEN_1AF4&DEV_1048'
$script:ScsiControllerIds = @($script:ScsiShortId,$script:ScsiHardwareId,
    $script:ScsiModernShortId,$script:ScsiModernHardwareId)
$script:ScsiClass = '{4d36e97b-e325-11ce-bfc1-08002be10318}'
function Get-PhantomInstance {
    $root = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Enum\ROOT\VIOSCSI')
    if (-not $root) { return $null }
    try {
        foreach ($name in ($root.GetSubKeyNames() | Sort-Object)) {
            $key = $root.OpenSubKey($name)
            try { if ($key -and @($key.GetValue('HardwareID')) -contains $script:ScsiHardwareId) { return 'ROOT\VIOSCSI\' + $name } }
            finally { if ($key) { $key.Dispose() } }
        }
    } finally { $root.Dispose() }
    return $null
}
function Get-PublishedScsiInf {
    $db = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\DriverDatabase\DriverPackages')
    if (-not $db) { return $null }
    try {
        foreach ($name in $db.GetSubKeyNames()) {
            if ($name -notlike 'vioscsi.inf*') { continue }
            $key = $db.OpenSubKey($name)
            try { if ($key) { $inf = [string]$key.GetValue(''); if ($inf -match '^oem[0-9]+\.inf$') { return $inf } } }
            finally { if ($key) { $key.Dispose() } }
        }
    } finally { $db.Dispose() }
    return $null
}
function Get-ScsiDriverImageState([string]$ImagePath) {
    # The shipped Server 2016/2019/2022 INF uses DIRID 12:
    # %SystemRoot%\System32\drivers\vioscsi.sys.
    # Server 2025 uses DIRID 13: run vioscsi.sys directly from the signed
    # Windows Driver Store package. Do not assume System32\drivers on 2025.
    $image = ([string]$ImagePath).Trim().Trim('"')
    if ($image.StartsWith('\??\',[StringComparison]::OrdinalIgnoreCase)) {
        $image = $image.Substring(4)
    }
    $windows = [IO.Path]::GetFullPath($env:WINDIR).TrimEnd('\')
    $relative = $null
    $pathForm = 'Unrecognized'
    foreach ($prefix in @('\SystemRoot\','%SystemRoot%\','%windir%\',($windows+'\'))) {
        if ($image.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) {
            $relative = $image.Substring($prefix.Length)
            $pathForm = 'WindowsRooted'
            break
        }
    }
    # Windows kernel-driver ImagePath may also be relative to %SystemRoot%
    # (e.g. "system32\drivers\vioscsi.sys"). This is standard service state,
    # not an arbitrary relative path. The exact allowlist below still gates it.
    if ($null -eq $relative -and $image -match '^System32\\') {
        $relative = $image
        $pathForm = 'WindowsRelative'
    }
    # Accept only the actual service's Windows-owned binary location. Never
    # accept a source-staged payload, arbitrary service path or traversal.
    $legacy = $relative -match '^System32\\drivers\\vioscsi\.sys$'
    $driverStore = $relative -match '^System32\\DriverStore\\FileRepository\\vioscsi\.inf_amd64_[0-9a-f]{8,64}\\vioscsi\.sys$'
    $valid = $legacy -or $driverStore
    $present = $false
    if ($valid) { $present = [IO.File]::Exists((Join-Path $windows $relative)) }
    [pscustomobject]@{
        ImagePathValid = $valid
        BinaryPresent = $present
        BinaryLocation = $(if ($legacy) { 'System32Drivers' } elseif ($driverStore) { 'DriverStore' } else { 'Invalid' })
        ImagePathForm = $pathForm
    }
}
function Get-ScsiBootServiceState {
    $servicePath = 'SYSTEM\CurrentControlSet\Services\vioscsi'
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($servicePath)
    $servicePresent = $null -ne $key
    $serviceTypeValid = $false
    $bootStart = $false
    $startValue = $null
    $imageState = Get-ScsiDriverImageState ''
    if ($key) {
        try {
            $startValue = $key.GetValue('Start')
            $bootStart = $startValue -is [int] -and $startValue -eq 0
            $serviceTypeValid = $key.GetValue('Type') -is [int] -and $key.GetValue('Type') -eq 1
            $imageState = Get-ScsiDriverImageState ([string]$key.GetValue('ImagePath'))
        } finally { $key.Dispose() }
    }
    $overrideValid = $true
    $overrides = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($servicePath + '\StartOverride')
    if ($overrides) {
        try {
            foreach ($name in $overrides.GetValueNames()) {
                if ($name -ne '0' -or
                    $overrides.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                    $overrides.GetValue($name) -ne 0) { $overrideValid = $false }
            }
        } finally { $overrides.Dispose() }
    }
    [pscustomobject]@{
        ServicePresent = $servicePresent
        KernelDriverService = $serviceTypeValid
        ImagePathValid = $imageState.ImagePathValid
        BootStart = $bootStart
        Start = $startValue
        StartOverrideClear = $overrideValid
        BinaryPresent = $imageState.BinaryPresent
        BinaryLocation = $imageState.BinaryLocation
        ImagePathForm = $imageState.ImagePathForm
    }
}
function Assert-SupportedScsiWindows {
    $version = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction Stop
    $product = Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ProductOptions' -ErrorAction Stop
    if ($product.ProductType -notin @('ServerNT','LanmanNT') -or
        [int]$version.CurrentBuildNumber -notin @(14393,17763,20348,26100)) {
        throw 'Unsupported Windows release. BareProx GuestPrep supports Windows Server 2016, 2019, 2022 and 2025 only.'
    }
}
function Get-ScsiState {
    Assert-SupportedScsiWindows
    $boot = Get-ScsiBootServiceState
    $driver = $boot.ServicePresent -and $boot.KernelDriverService -and $boot.ImagePathValid -and $boot.BinaryPresent
    $critical = $true
    foreach ($id in $script:ScsiControllerIds) {
        $key = Get-ItemProperty -LiteralPath ('HKLM:\SYSTEM\CurrentControlSet\Control\CriticalDeviceDatabase\' + $id.Replace('\','#')) -ErrorAction SilentlyContinue
        if (-not $key -or $key.Service -ine 'vioscsi' -or $key.ClassGUID -ine $script:ScsiClass) { $critical = $false }
    }
    $binding = $false
    $instance = Get-PhantomInstance
    if ($instance) {
        $device = Get-ItemProperty -LiteralPath ('HKLM:\SYSTEM\CurrentControlSet\Enum\' + $instance) -ErrorAction SilentlyContinue
        if ($device -and $device.Service -ieq 'vioscsi' -and $device.ClassGUID -ieq $script:ScsiClass -and
            ([string]$device.Driver).StartsWith($script:ScsiClass + '\', [StringComparison]::OrdinalIgnoreCase)) {
            $class = Get-ItemProperty -LiteralPath ('HKLM:\SYSTEM\CurrentControlSet\Control\Class\' + $device.Driver) -ErrorAction SilentlyContinue
            $binding = $null -ne $class -and $class.MatchingDeviceId -ieq $script:ScsiHardwareId -and
                $class.InfPath -match '^oem[0-9]+\.inf$'
        }
    }
    $published = [bool](Get-PublishedScsiInf)
    $prepared = $driver -and $boot.BootStart -and $boot.StartOverrideClear -and $critical -and $binding -and $published
    [pscustomobject]@{
        DriverServicePresent = $boot.ServicePresent
        DriverBinaryPresent = $boot.BinaryPresent
        DriverBinaryLocation = $boot.BinaryLocation
        KernelDriverService = $boot.KernelDriverService
        DriverImagePathValid = $boot.ImagePathValid
        DriverImagePathForm = $boot.ImagePathForm
        DriverBootStart = $boot.BootStart
        DriverServiceStart = $boot.Start
        DriverStartOverrideClear = $boot.StartOverrideClear
        DriverStorePublished = $published
        CriticalDatabaseConfigured = $critical
        PhantomBindingVerified = $binding
        PhantomInstance = $instance
        Prepared = $prepared
        Actions = @()
        Message = "servicePresent=$($boot.ServicePresent); driverBinary=$($boot.BinaryPresent); binaryLocation=$($boot.BinaryLocation); imagePathForm=$($boot.ImagePathForm); kernelDriver=$($boot.KernelDriverService); imagePath=$($boot.ImagePathValid); bootStart=$($boot.BootStart); startOverrideClear=$($boot.StartOverrideClear); driverStore=$published; criticalDatabase=$critical; phantomBinding=$binding; phantomInstancePresent=$([bool]$instance). Actual target boot not proven."
    }
}
function Set-ScsiBootStart {
    # A signed INF must already have been staged via PnPUtil and the phantom
    # bound through SetupAPI. Never manufacture a service or driver binary.
    $before = Get-ScsiState
    # Report WHICH of the existing fail-closed prerequisites failed. A staged
    # INF or ROOT phantom alone is not proof of a bootable vioscsi driver.
    # Keep every original prerequisite; this is diagnostics only.
    $missing = New-Object 'System.Collections.Generic.List[string]'
    if (-not $before.DriverServicePresent) { $missing.Add('service missing') }
    if (-not $before.DriverBinaryPresent) { $missing.Add('installed driver binary missing') }
    if (-not $before.KernelDriverService) { $missing.Add('kernel driver service invalid') }
    if (-not $before.DriverImagePathValid) { $missing.Add('service ImagePath invalid') }
    if (-not $before.DriverStorePublished) { $missing.Add('signed INF not published') }
    if (-not $before.PhantomBindingVerified) { $missing.Add('Windows PnP phantom binding unverified') }
    if ($missing.Count -gt 0) {
        throw ('vioscsi boot-start refused; unverified: ' + ($missing -join ', ') + '. ' +
            $before.Message + ' Inspect read-only Windows SetupAPI and service evidence; no registry boot-start changes made.')
    }
    $path = 'SYSTEM\CurrentControlSet\Services\vioscsi'
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($path,$true)
    if (-not $key) { throw 'Cannot open verified vioscsi service for boot-start configuration.' }
    try {
        if ($key.GetValue('Start') -ne 0) {
            $key.SetValue('Start',0,[Microsoft.Win32.RegistryValueKind]::DWord)
        }
        $key.Flush()
    } finally { $key.Dispose() }
    $override = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($path + '\StartOverride',$true)
    if ($override) {
        try {
            $values = @($override.GetValueNames())
            if (@($values | Where-Object { $_ -ne '0' }).Count -gt 0) {
                throw 'Unrecognized vioscsi StartOverride layout; do not override unrelated registry values.'
            }
            if ($values -contains '0') {
                if ($override.GetValueKind('0') -ne [Microsoft.Win32.RegistryValueKind]::DWord) {
                    throw 'vioscsi StartOverride is not a REG_DWORD.'
                }
                if ($override.GetValue('0') -ne 0) {
                    $override.SetValue('0',0,[Microsoft.Win32.RegistryValueKind]::DWord)
                }
                $override.Flush()
            }
        } finally { $override.Dispose() }
    }
}
function Prepare-Scsi([string]$Inf) {
    Assert-Administrator
    Assert-SupportedScsiWindows
    $Inf = Require-File $Inf
    [void](Require-File (Join-Path ([IO.Path]::GetDirectoryName($Inf)) 'vioscsi.sys'))
    [void](Require-File (Join-Path ([IO.Path]::GetDirectoryName($Inf)) 'vioscsi.cat'))
    $previous = Get-ScsiState
    if ($previous.Prepared) { return $previous }
    $arguments = '/add-driver "' + $Inf + '" /install'
    $result = Invoke-Native (Join-Path $env:WINDIR 'System32\pnputil.exe') $arguments
    $published = Get-PublishedScsiInf
    # Microsoft documents exit 259 (ERROR_NO_MORE_ITEMS) when no
    # matching device exists yet on supported Windows Server releases. VMware has no
    # physical VirtIO PCI controller until after cutover. Allow 259 ONLY
    # when a published OEM INF was independently observed, then require
    # the separate SetupAPI phantom installation and strict boot checks.
    # Never treat 3010 (reboot required) as proof of boot readiness.
    if ($result.ExitCode -ne 0 -and -not ($result.ExitCode -eq 259 -and $published)) {
        throw "Driver Store staging failed (pnputil exit $($result.ExitCode))."
    }
    if (-not $published) { throw 'vioscsi INF not published in Windows Driver Store.' }
    Ensure-NativeDevice
    $instance = Get-PhantomInstance
    if (-not $instance) {
        $native = [BareProx.PowerShell.NativeDevice]::Create('vioscsi', $script:ScsiHardwareId)
        try { $instance = $native.InstanceId } finally { $native.Dispose() }
    }
    # Do not fake Enum/Class registry entries: on Windows 2019+ that could
    # satisfy old result.json even if PnP never installed a bootable driver.
    # Require Windows SetupAPI's actual compatible-driver installation on
    # all releases, including Server 2016 and existing phantom instances.
    [BareProx.PowerShell.NativeDevice]::InstallExisting($instance)
    foreach ($id in $script:ScsiControllerIds) {
        $key = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey(('SYSTEM\CurrentControlSet\Control\CriticalDeviceDatabase\' + $id.Replace('\','#')))
        try {
            $key.SetValue('Service','vioscsi')
            $key.SetValue('ClassGUID',$script:ScsiClass)
            $key.Flush()
        } finally { $key.Dispose() }
    }
    Set-ScsiBootStart
    $verified = Get-ScsiState
    if (-not $verified.Prepared) {
        throw ('Windows VirtIO SCSI boot readiness could not be verified: ' + $verified.Message)
    }
    $verified.Actions = @('Signed vioscsi INF staged in Windows Driver Store',
        'ROOT\VIOSCSI bound through Windows SetupAPI',
        'vioscsi service binary verified at its INF-defined Windows location, boot-start and StartOverride verified',
        'Both legacy (1004) and modern (1048) VirtIO SCSI critical hardware IDs registered')
    return $verified
}

#endregion

#region Software.ps1 (embedded implementation)
# Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-or-later.
function Get-GuestSoftware {
    $drivers = $false
    foreach ($root in @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall','HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall')) {
        foreach ($key in @(Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue)) {
            $name = [string]$key.GetValue('DisplayName')
            if ($name -match 'VirtIO' -and $name -match 'Driver|Guest Tools') { $drivers = $true }
            $key.Dispose()
        }
    }
    $agent = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\QEMU-GA' -ErrorAction SilentlyContinue
    $service = Get-Service -Name 'QEMU-GA' -ErrorAction SilentlyContinue
    $installed = $false
    if ($null -ne $agent -and $null -ne $service -and [bool]$agent.ImagePath) {
        $image = [Environment]::ExpandEnvironmentVariables([string]$agent.ImagePath)
        if ($image -match '^\s*(?:"([^"]+)"|(.+?\.exe))(?=\s|$)') {
            $binary = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
            $installed = [IO.Path]::IsPathRooted($binary) -and
                [IO.Path]::GetFileName($binary) -ieq 'qemu-ga.exe' -and
                (Test-Path -LiteralPath $binary -PathType Leaf)
        }
    }
    $status = 'NotInstalledOrInvalid'
    if ($installed) { $status = [string]$service.Status }
    [pscustomobject]@{ DriverPackageInstalled=$drivers; AgentServiceInstalled=$installed; AgentServiceStatus=$status;
        AgentAutomaticStart=($installed -and [int]$agent.Start -eq 2) }
}
function Install-GuestSoftware([string]$Drivers, [string]$Agent, [string]$Logs, [bool]$Independent) {
    Assert-Administrator
    $Drivers = Require-File $Drivers; $Agent = Require-File $Agent
    if (-not (Get-ScsiState).Prepared) { throw 'Verified boot-critical SCSI binding is required before MSI installation.' }
    $before = Get-GuestSoftware
    $already = $before.DriverPackageInstalled -and $before.AgentServiceInstalled -and $before.AgentAutomaticStart
    $actions = New-Object 'System.Collections.Generic.List[string]'
    $Logs = [IO.Path]::GetFullPath($Logs)
    # Check each component independently. Do not reinstall an existing
    # working agent just because the driver package is absent (or vice versa).
    foreach ($item in @(@($Drivers,'virtio-drivers-msi.log','DriverPackageInstalled'),@($Agent,'qemu-guest-agent-msi.log','AgentServiceInstalled'))) {
        $current = Get-GuestSoftware
        if ($current.($item[2])) {
            $actions.Add("$($item[2]): already installed; MSI skipped.")
            continue
        }
        [void][IO.Directory]::CreateDirectory($Logs)
        $log = Join-Path $Logs $item[1]
        $result = Invoke-Native (Join-Path $env:WINDIR 'System32\msiexec.exe') ('/i "' + $item[0] + '" /qn /norestart /L*v "' + $log + '"') 600000
        if ($result.ExitCode -notin @(0,3010)) { throw "MSI failed (exit $($result.ExitCode)); inspect $log" }
        $actions.Add("$($item[1]): exit $($result.ExitCode)")
        if ($result.ExitCode -eq 3010) { $actions.Add('Reboot requested by MSI; deferred to migration orchestrator.') }
    }
    $after = Get-GuestSoftware
    if ($after.AgentServiceInstalled -and -not $after.AgentAutomaticStart) {
        Set-Service -Name 'QEMU-GA' -StartupType Automatic -ErrorAction Stop
        $actions.Add('QEMU Guest Agent startup set to Automatic for destination boot.')
        $after = Get-GuestSoftware
    }
    $scsi = Get-ScsiState
    # An MSI can update vioscsi and change its service start/override.
    # Re-confirm boot-start *after* both installers, not just before them.
    # Never manufacture a missing driver, alter unrelated services or
    # treat installation of QEMU-GA as proof of a storage boot driver.
    if ((-not $scsi.DriverBootStart -or -not $scsi.DriverStartOverrideClear) -and
        $scsi.DriverBinaryPresent -and $scsi.KernelDriverService -and
        $scsi.DriverImagePathValid -and $scsi.DriverStorePublished -and
        $scsi.PhantomBindingVerified) {
        Set-ScsiBootStart
        $actions.Add('Rechecked and restored vioscsi boot-start settings after guest software MSI')
        $scsi = Get-ScsiState
    }
    $ok = $scsi.Prepared -and $after.DriverPackageInstalled -and $after.AgentServiceInstalled -and $after.AgentAutomaticStart
    $state = 'Verified'; if ($already) { $state = 'AlreadySatisfied' }; if (-not $ok) { $state = 'Failed' }
    [pscustomobject]@{ Success=$ok; Operation='InstallGuestAgentAndDrivers'; State=$state; DriverPackageInstalled=$after.DriverPackageInstalled; AgentServiceInstalled=$after.AgentServiceInstalled; AgentServiceStatus=$after.AgentServiceStatus; SourceScsiBindingVerified=$scsi.Prepared; GuestAgentRuntimeReady=$false; RebootNotRequested=$true; ObservedUtc=[datetime]::UtcNow.ToString('o'); Actions=$actions.ToArray() }
}

#endregion

#region Selection.ps1 (embedded implementation)
# Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-or-later.
# Keep in step with Shared/WindowsGuestPrepSelection.cs. Canonical order is evidence.
$script:Operations=@('InjectVirtioScsi','OnlineDisks','InstallGuestAgentAndDrivers','UninstallVmwareTools','PreserveIpAddresses','RemoveUnwantedHardware','RemoveVmci','RemoveVmciAfterFirstBoot','EnableHa')
function Read-Selection([string]$Value) {
    $selected=$Value.Split(',')
    $seen=@{}
    foreach ($item in $selected) {
        if ($script:Operations -cnotcontains $item -or $seen.ContainsKey($item)) { throw 'Unknown or duplicate selected operation.' }
        $seen[$item]=$true
    }
    $canonical=@($script:Operations | Where-Object { $selected -ccontains $_ }) -join ','
    if ($canonical -cne $Value -or $selected -cnotcontains 'InjectVirtioScsi') { throw 'Selection is not canonical or lacks required SCSI preparation.' }
    # The combined mandatory UI operation must be present in every selected
    # automatic Windows run; the SCSI operation remains internal and first.
    if ($selected -cnotcontains 'InstallGuestAgentAndDrivers') { throw 'Automatic Windows migration requires QEMU Guest Agent and drivers installation.' }
    if (@($selected | Where-Object { $_ -cin @('OnlineDisks','PreserveIpAddresses','RemoveUnwantedHardware','RemoveVmciAfterFirstBoot','EnableHa') }).Count -and $selected -cnotcontains 'InstallGuestAgentAndDrivers') { throw 'First-boot operations require guest agent and drivers.' }
    if (@($selected | Where-Object { $_ -cin @('RemoveVmci','RemoveVmciAfterFirstBoot','RemoveUnwantedHardware') }).Count -and $selected -cnotcontains 'UninstallVmwareTools') { throw 'VMCI and hardware cleanup require VMware Tools uninstall.' }
    return ,$selected
}
function Get-InitialStages($Selection, [bool]$Deferred=$false) {
    $stages=@(if ($Deferred) { 'legacy-guest-software' } else { 'scsi'; 'verify-scsi' })
    if (-not $Deferred -and $Selection -ccontains 'InstallGuestAgentAndDrivers') { $stages+='guest-software' }
    if ($Selection -ccontains 'PreserveIpAddresses') { $stages+='network-capture' }
    if ($Selection -ccontains 'OnlineDisks') { $stages+='storage-capture' }
    return ,@($stages + @('firstboot'))
}

#endregion

#region FirstBoot.ps1 (embedded implementation)
# Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-or-later.
function New-FirstBoot([hashtable]$Options, [bool]$VerifyOnly=$false) {
    $register=$Options.ContainsKey('--register')
    if ($register -and (-not $Options['--apply'] -or -not $Options['--yes'])) { throw 'Task registration requires --register --apply --yes.' }
    if (-not $register -and ($Options['--apply'] -or $Options['--yes'])) { throw '--apply/--yes require --register.' }
    if ($register) { Assert-Administrator }
    if (-not $Options['--script']) { throw '--script required.' }
    $scriptPath=[IO.Path]::GetFullPath($Options['--script'])
    if (-not $scriptPath.EndsWith('.ps1',[StringComparison]::OrdinalIgnoreCase)) { throw 'First-boot script must end in .ps1.' }
    $entry=Require-File $script:GuestPrepEntryPath
    # Never overwrite a companion, input file or source template with the generated runner.
    foreach ($existing in @(Get-ChildItem -LiteralPath $PSScriptRoot -File)) {
        if (-not $VerifyOnly -and $existing.Name -ine 'BareProx-FirstBoot.ps1' -and $existing.FullName -ieq $scriptPath) { throw 'First-boot script must use a new filename outside the package files.' }
    }
    $network=$null; $storage=$null; $mapping=$null; $cleanup=$null; $selection=$null
    if ($Options['--network-json']) { $network=Require-File $Options['--network-json'] }
    if ($Options['--storage-json']) { $storage=Require-File $Options['--storage-json'] }
    if ($Options['--mapping-json']) { if (-not $network) { throw 'Mapping requires network capture.' }; $mapping=Require-File $Options['--mapping-json'] }
    if ($scriptPath -iin @($network,$storage,$mapping)) { throw 'Generated script cannot overwrite its input.' }
    if ($Options['--selected-operations']) { $selection=Read-Selection $Options['--selected-operations'] }
    if ($Options['--cleanup-workdir']) {
        $cleanup=[IO.Path]::GetFullPath($Options['--cleanup-workdir']).TrimEnd('\','/')
        if (-not $register -or -not [IO.Directory]::Exists($cleanup)) { throw 'Cleanup requires task registration and an existing directory.' }
        $protected=@($env:WINDIR,$env:ProgramData,$env:ProgramFiles,$env:USERPROFILE)
        if ($cleanup.Length -le [IO.Path]::GetPathRoot($cleanup).Length -or $cleanup -iin $protected -or ([IO.File]::GetAttributes($cleanup) -band [IO.FileAttributes]::ReparsePoint) -or [IO.Directory]::Exists((Join-Path $cleanup '.git'))) { throw 'Unsafe cleanup directory.' }
        if ([IO.Path]::GetDirectoryName($scriptPath) -ine $cleanup -or [IO.Path]::GetDirectoryName($entry) -ine $cleanup) { throw 'Cleanup must identify the directory containing the entry point and generated runner.' }
    }
    $replace=@{ '__EXE__'=(Quote-Literal $entry); '__NETWORK__'='$null'; '__STORAGE__'='$null'; '__MAPPING__'='$null'; '__WORKDIR__'='$null'; '__SELECTION__'='$null'; '__REMOVE_HARDWARE__'='$true'; '__REMOVE_VMCI__'='$true'; '__TOOLS_REMOVED__'='$true'; '__RUN_ID__'='$null'; '__DEFER_VIRTIO__'='$false' }
    if ($Options['--defer-virtio']) { $replace['__DEFER_VIRTIO__']='$true' }
    if ($null -eq $selection -or $selection -ccontains 'PreserveIpAddresses') {
        if ($network) { $replace['__NETWORK__']=Quote-Literal $network }
        if ($mapping) { $replace['__MAPPING__']=Quote-Literal $mapping }
    }
    if ($storage -and ($null -eq $selection -or $selection -ccontains 'OnlineDisks')) { $replace['__STORAGE__']=Quote-Literal $storage }
    if ($cleanup) { $replace['__WORKDIR__']=Quote-Literal $cleanup }
    if ($null -ne $selection) {
        $replace['__SELECTION__']='@(' + (@($selection | ForEach-Object { Quote-Literal $_ }) -join ',') + ')'
        $replace['__RUN_ID__']=Quote-Literal ([guid]::NewGuid().ToString('N'))
        foreach ($pair in @(@('__REMOVE_HARDWARE__','RemoveUnwantedHardware'),@('__REMOVE_VMCI__','RemoveVmciAfterFirstBoot'),@('__TOOLS_REMOVED__','UninstallVmwareTools'))) {
            if ($selection -cnotcontains $pair[1]) { $replace[$pair[0]]='$false' }
        }
    }
    $contents=Get-EmbeddedTemplate 'FirstBoot'
    foreach ($key in $replace.Keys) { $contents=$contents.Replace($key,$replace[$key]) }
    # The original template runs EXE commands. Use a separate PowerShell process
    # so child exit codes cannot terminate the first-boot coordinator itself.
    $contents=$contents.Replace('& $guestPrep @argv --output $file', '& "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $guestPrep @argv --output $file')
    $contents=$contents.Replace('GuestPrep EXE not found','GuestPrep script not found')
    if ($VerifyOnly) {
        $info=Get-Item -LiteralPath (Require-File $scriptPath)
        if ($info.Length -lt 128 -or $info.Length -gt 524288 -or [IO.File]::ReadAllText($scriptPath) -cne $contents) { throw 'First-boot plan differs from the exact approved template.' }
        return [ordered]@{ Success=$true; Registered=$false; FirstBootVerified=$false; Message='Exact unregistered network plan verified; target network restoration not proven.' }
    }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($scriptPath))
    $temp=$scriptPath+'.'+[guid]::NewGuid().ToString('N')+'.new'
    try {
        [IO.File]::WriteAllText($temp,$contents,(New-Object Text.UTF8Encoding($false)))
        if ([IO.File]::Exists($scriptPath)) { [IO.File]::Replace($temp,$scriptPath,[System.Management.Automation.Language.NullString]::Value) } else { [IO.File]::Move($temp,$scriptPath) }
    } finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
    if ($register) {
        $powerShell=Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $action='"'+$powerShell+'" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "'+$scriptPath+'"'
        $arguments=Join-WindowsArguments @('/Create','/TN','BareProx-PostMigration','/SC','ONSTART','/RU','SYSTEM','/RL','HIGHEST','/TR',$action,'/F')
        $process=Invoke-Native (Join-Path $env:WINDIR 'System32\schtasks.exe') $arguments 30000
        if ($process.ExitCode -ne 0) { throw 'First-boot task registration failed or is unknown.' }
    }
    return [ordered]@{ Success=$true; Script=$scriptPath; GuestPrepExecutable=$entry; NetworkJson=$network; StorageJson=$storage; ExplicitMappingJson=$mapping; AutoDetectMapping=($null -eq $mapping -and $null -ne $network); Registered=$register; CleanupWorkDirectory=$cleanup; TaskName=$(if ($register) { 'BareProx-PostMigration' } else { $null }); Note='QEMU/KVM-only first-boot runner. No automatic reboot; failed task remains for review.' }
}

#endregion

#region AutoPrep.ps1 (embedded implementation)
# Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-or-later.
function Invoke-GuestPrepCommand([string[]]$Command, [int]$TimeoutMilliseconds=600000) {
    $expression='$global:LASTEXITCODE=0; & ' + (Quote-Literal $script:GuestPrepEntryPath)
    foreach ($argument in $Command) { $expression+=' ' + (Quote-Literal $argument) }
    $expression+='; exit $global:LASTEXITCODE'
    Invoke-Native (Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe') ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand '+[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($expression))) $TimeoutMilliseconds
}
# Release the original aliases through Windows while the mapped VMware NICs
# are still present. The original network capture is immutable: it supplies
# the destination names and IP settings after cutover.
function Rename-SourceNicsForRetention([string]$NetworkPath,[string]$MappingPath) {
    $capture = [IO.File]::ReadAllText((Require-File $NetworkPath)) | ConvertFrom-Json -ErrorAction Stop
    # Windows PowerShell 4/5 can emit a top-level JSON array as a single
    # pipeline object. Preserve the actual array via a wrapper, just as
    # Verify-NetworkCapture does, rather than wrapping pipeline output in @().
    $mappingText = [IO.File]::ReadAllText((Require-File $MappingPath))
    if (-not $mappingText.TrimStart().StartsWith('[')) { throw 'Original NIC mapping must be a JSON array.' }
    Assert-GuestPrepJson $mappingText
    $wrapper = ('{"Items":' + $mappingText + '}') | ConvertFrom-Json -ErrorAction Stop
    $pairs = $wrapper.Items
    if ($pairs -isnot [array] -or $pairs.Count -lt 1 -or $pairs.Count -gt 32 -or $null -eq $capture.NetworkAdaptersByMac) {
        throw 'Missing original NIC capture or staged MAC mappings.'
    }
    $adapters = @(Get-NetAdapter -ErrorAction Stop)
    $occupied = @{}
    foreach ($adapter in @(Get-NetAdapter -IncludeHidden -ErrorAction Stop)) {
        $occupied[[string]$adapter.Name] = $true
    }
    # Account for non-present connections that are not exposed by NetAdapter.
    $root = 'HKLM:\SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}'
    foreach ($entry in @(Get-ChildItem -LiteralPath $root -ErrorAction Stop)) {
        $key = Join-Path $entry.PSPath 'Connection'
        if (Test-Path -LiteralPath $key -PathType Container) {
            $connection = Get-ItemProperty -LiteralPath $key -ErrorAction Stop
            if ($connection.PSObject.Properties['Name'] -and $connection.Name) {
                $occupied[[string]$connection.Name] = $true
            }
        }
    }
    $plan = @()
    $seen = @{}
    # Validate all mappings before making any change. Never select by alias alone.
    foreach ($pair in $pairs) {
        if ($pair -isnot [pscustomobject] -or $pair.SourceMac -isnot [string] -or
            $pair.SourceMac -notmatch '^[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){5}$') {
            throw 'Original NIC mapping contains an invalid SourceMac value.'
        }
        $mac = $pair.SourceMac.ToUpperInvariant() -replace ':',''
        if ($seen.ContainsKey($mac)) {
            throw "Duplicate original NIC MAC: $($pair.SourceMac)."
        }
        $seen[$mac] = $true
        $sourceProperty = @($capture.NetworkAdaptersByMac.PSObject.Properties | Where-Object {
            ($_.Name.ToUpperInvariant() -replace '[^0-9A-F]','') -ceq $mac
        })
        if ($sourceProperty.Count -ne 1 -or $sourceProperty[0].Value -isnot [array]) {
            throw "Original NIC capture does not uniquely match MAC $($pair.SourceMac)."
        }
        $captured = $sourceProperty[0].Value
        $guid = [guid]::Empty
        if ($captured.Count -ne 1 -or -not [guid]::TryParse([string]$captured[0].InterfaceGuid,[ref]$guid) -or $guid -eq [guid]::Empty) {
            throw 'Original NIC capture does not identify a unique interface GUID.'
        }
        $original = [string]$captured[0].Name
        $live = @($adapters | Where-Object {
            [string]$_.InterfaceGuid -ieq $guid.ToString('B') -or
            [string]$_.InterfaceGuid -ieq $guid.ToString('D')
        })
        if ($live.Count -ne 1 -or
            (([string]$live[0].MacAddress).ToUpperInvariant() -replace '[^0-9A-F]','') -cne $mac -or
            [string]$live[0].Name -cne $original -or [string]::IsNullOrWhiteSpace($original)) {
            throw 'Original VMware NIC identity or alias changed after capture.'
        }
        $newName = $original + '.old'
        for ($suffix = 2; $occupied.ContainsKey($newName); $suffix++) {
            if ($suffix -gt 1000) { throw 'No available retained NIC name.' }
            $newName = $original + '.old' + $suffix
        }
        $occupied[$newName] = $true
        $plan += [pscustomobject]@{ Guid=$guid; Mac=$mac; OriginalName=$original; RetainedName=$newName }
    }
    foreach ($change in $plan) {
        $live = @(Get-NetAdapter -ErrorAction Stop | Where-Object {
            ([string]$_.InterfaceGuid -ieq $change.Guid.ToString('B') -or
             [string]$_.InterfaceGuid -ieq $change.Guid.ToString('D')) -and
            (([string]$_.MacAddress).ToUpperInvariant() -replace '[^0-9A-F]','') -ceq $change.Mac -and
            [string]$_.Name -ceq $change.OriginalName
        })
        if ($live.Count -ne 1) { throw 'Mapped source NIC changed before alias rename.' }
        Rename-NetAdapter -InputObject $live[0] -NewName $change.RetainedName -Confirm:$false -ErrorAction Stop | Out-Null
        $verified = @(Get-NetAdapter -ErrorAction Stop | Where-Object {
            ([string]$_.InterfaceGuid -ieq $change.Guid.ToString('B') -or
             [string]$_.InterfaceGuid -ieq $change.Guid.ToString('D')) -and
            (([string]$_.MacAddress).ToUpperInvariant() -replace '[^0-9A-F]','') -ceq $change.Mac -and
            [string]$_.Name -ceq $change.RetainedName
        })
        if ($verified.Count -ne 1) { throw 'Windows did not verify the retained source NIC alias.' }
    }
    return $plan
}

function Invoke-AutoPrep([hashtable]$Options) {
    $selection=$null; $final=$Options.ContainsKey('--selected-finalize')
    $deferred=$Options.ContainsKey('--defer-virtio')
    if ($Options['--selected-operations']) { $selection=Read-Selection $Options['--selected-operations'] }
    if ($deferred) {
        $os=Get-CimInstance Win32_OperatingSystem
        if ($os.Version -ne '6.3.9600' -or $os.ProductType -notin @(2,3) -or $selection -cnotcontains 'InstallGuestAgentAndDrivers' -or $Options['--cleanup-workdir']) { throw 'Deferred VirtIO requires Server 2012 R2, guest software and retained staging.' }
    }
    if ($final -and $null -eq $selection) { throw 'Selected finalization requires a saved operation selection.' }
    $stages=@('--virtio-scsi','--virtio-drivers','--qemu-agent','--network','--firstboot','--uninstall-vmware-tools','--disable-vmci','--shutdown')
    if ($null -ne $selection) {
        if ($final) {
            if (-not $Options['--shutdown'] -or @($stages | Where-Object { $_ -ne '--shutdown' -and $Options.ContainsKey($_) }).Count) { throw 'Selected finalization cannot repeat preparation.' }
            if ($selection -ccontains 'UninstallVmwareTools') { $Options['--uninstall-vmware-tools']=$true }
            if ($selection -ccontains 'RemoveVmci') { $Options['--disable-vmci']=$true }
        } else {
            $software=-not $deferred -and $selection -ccontains 'InstallGuestAgentAndDrivers'
            $captureNetwork=$selection -ccontains 'PreserveIpAddresses'
            if ($Options.ContainsKey('--virtio-scsi') -eq $deferred -or $Options.ContainsKey('--network') -ne $captureNetwork -or $Options.ContainsKey('--mapping-json') -ne $captureNetwork -or -not $Options['--firstboot'] -or $Options.ContainsKey('--qemu-agent') -ne $software -or $Options.ContainsKey('--virtio-drivers') -ne $software -or $Options['--uninstall-vmware-tools'] -or $Options['--disable-vmci'] -or $Options['--shutdown']) { throw 'Preparation command does not match the saved operation selection.' }
        }
    }
    if (-not @($stages | Where-Object { $Options.ContainsKey($_) }).Count) { throw 'Select at least one preparation stage.' }
    if ($Options['--disable-vmci'] -and -not $Options['--uninstall-vmware-tools']) { throw 'VMCI disable requires VMware Tools uninstall.' }
    if (-not $final -and $Options['--shutdown'] -and (-not $Options['--virtio-scsi'] -or -not $Options['--firstboot'] -or -not $Options['--uninstall-vmware-tools'] -or -not $Options['--disable-vmci'])) { throw 'Shutdown requires SCSI preparation, firstboot, Tools uninstall and VMCI disable.' }
    if ($null -eq $selection -and $Options['--firstboot'] -and -not $Options['--network']) { throw 'Bundled firstboot requires fresh network capture.' }
    $captureStorage=[bool]$Options['--firstboot'] -and ($null -eq $selection -or $selection -ccontains 'OnlineDisks')
    if ($Options.ContainsKey('--virtio-drivers') -ne $Options.ContainsKey('--qemu-agent') -or ($Options['--virtio-drivers'] -and -not $Options['--virtio-scsi'])) { throw 'MSI installation requires SCSI, drivers and guest agent together.' }
    if ($Options['--cleanup-workdir'] -and -not $Options['--firstboot']) { throw 'Cleanup workdir requires firstboot.' }
    if ($Options['--mapping-json'] -and -not $Options['--network']) { throw 'NIC mapping requires network capture.' }
    $platform=Get-CimInstance Win32_ComputerSystem
    $identity=[string]$platform.Manufacturer+' '+[string]$platform.Model
    if ($identity -notmatch 'VMware' -or $identity -match 'QEMU|KVM') { throw 'Source preparation requires a positively identified VMware guest.' }
    $workdir=$PSScriptRoot; if ($Options['--workdir']) { $workdir=[IO.Path]::GetFullPath($Options['--workdir']) }
    foreach ($pair in @(@('--virtio-scsi','--inf'),@('--virtio-drivers','--drivers-msi'),@('--qemu-agent','--agent-msi'))) {
        if ($Options[$pair[0]]) { $Options[$pair[1]]=Require-File $Options[$pair[1]] }
    }
    if ($Options['--mapping-json']) { $Options['--mapping-json']=Require-File $Options['--mapping-json'] }
    $network=Join-Path $workdir 'network.json'; $storage=Join-Path $workdir 'storage.json'; $runner=Join-Path $workdir 'BareProx-FirstBoot.ps1'
    $manifest=Join-Path $workdir 'autoprep-result.json'
    if (-not $Options['--apply']) {
        return [ordered]@{ Success=$true; Mode='Plan'; Stages=@($stages | Where-Object { $Options.ContainsKey($_) }); Workdir=$workdir; NetworkJson=$network; StorageJson=$(if ($captureStorage) { $storage } else { $null }); FirstBootScript=$runner; ShutdownRequested=[bool]$Options['--shutdown']; Message='Plan only; repeat with --apply --yes after review.' }
    }
    Assert-Administrator
    [void][IO.Directory]::CreateDirectory($workdir)
    if ($final) {
        $info=Get-Item -LiteralPath (Require-File $manifest)
        if ($info.Length -lt 1 -or $info.Length -gt 131072) { throw 'Original preparation report size invalid.' }
        $original=[IO.File]::ReadAllText($manifest) | ConvertFrom-Json
        $expected=Get-InitialStages $selection $deferred
        if ([bool]$original.DeferredVirtio -ne $deferred) { throw 'Original preparation used a different VirtIO installation phase.' }
        if ($original.Success -ne $true -or $original.SelectionVersion -ne 2 -or $original.Phase -cne 'Prepare' -or (@($original.SelectedOperations) -join ',') -cne ($selection -join ',') -or @($original.Stages).Count -ne $expected.Count) { throw 'Finalization lacks matching successful original preparation report.' }
        for ($i=0; $i -lt $expected.Count; $i++) {
            if ($original.Stages[$i].Name -cne $expected[$i] -or $original.Stages[$i].Success -ne $true -or $original.Stages[$i].ExitCode -ne 0) { throw 'Original stage evidence does not authorize finalization.' }
        }
    }
    $completed=New-Object 'System.Collections.Generic.List[object]'
    $warnings=New-Object 'System.Collections.Generic.List[string]'
    $shutdownInitiated=$false
    $phase='Prepare'; if ($final) { $phase='FinalCutover' }
    $version=1; if ($null -ne $selection) { $version=2 }
    function Save-Manifest([bool]$Success,[string]$Message) {
        Write-Result ([ordered]@{ Success=$Success; SelectionVersion=$version; DeferredVirtio=$deferred; SelectedOperations=$selection; Phase=$phase; Message=$Message; Stages=$completed.ToArray(); Warnings=$warnings.ToArray(); ShutdownRequested=[bool]$Options['--shutdown']; ShutdownInitiated=$shutdownInitiated; UpdatedUtc=[datetime]::UtcNow.ToString('o') }) $manifest | Out-Null
    }
    function Run-Stage([string]$Name,[string[]]$Command,[scriptblock]$Verify) {
        $resultFile=Join-Path $workdir ('autoprep-'+$Name+'.json')
        if ($Name -eq 'network-capture') { $resultFile=$network }; if ($Name -eq 'storage-capture') { $resultFile=$storage }
        if ([IO.File]::Exists($resultFile)) { [IO.File]::Delete($resultFile) }
        try { Write-Result ([ordered]@{ SchemaVersion=1; ProcessId=$PID; Phase=$phase; Stage=$Name; SelectedOperations=$selection; UpdatedUtc=[datetime]::UtcNow.ToString('o') }) (Join-Path $workdir 'autoprep-progress.json') | Out-Null } catch { }
        $process=$null; $passed=$false; $message='No valid fresh result.'
        try {
            $stageTimeout=if ($Name -eq 'legacy-guest-software') { 990000 } else { 600000 }
            $process=Invoke-GuestPrepCommand ($Command+@('--output',$resultFile)) $stageTimeout
            if ([IO.File]::Exists($resultFile)) {
                try {
                    $result=[IO.File]::ReadAllText($resultFile) | ConvertFrom-Json -ErrorAction Stop
                    $passed=$process.ExitCode -eq 0 -and [bool](& $Verify $result)
                    $message=[string]$result.Message
                    if (-not $passed -and [string]::IsNullOrWhiteSpace($message)) { $message='Stage result did not verify.' }
                } catch { $message='Malformed or invalid stage result: '+$_.Exception.Message; $passed=$false }
            } elseif (-not [string]::IsNullOrWhiteSpace([string]$process.Error)) {
                # A child PowerShell parse/startup failure may happen before its
                # --output handler runs. Report bounded stderr, never success.
                $detail=([string]$process.Error -replace '[\r\n\t]+',' ').Trim()
                if ($detail.Length -gt 1200) { $detail=$detail.Substring(0,1200)+' [truncated]' }
                $message='No stage result file. Child PowerShell error: '+$detail
            } elseif (-not [string]::IsNullOrWhiteSpace([string]$process.Output)) {
                # Older shipped PowerShell versions wrote failure JSON only to
                # stdout. Recover its error text, but never accept it as proof.
                try {
                    $inline=([string]$process.Output | ConvertFrom-Json -ErrorAction Stop)
                    if ($inline.Success -eq $false -and -not [string]::IsNullOrWhiteSpace([string]$inline.Message)) {
                        $message=[string]$inline.Message
                        if ($message.Length -gt 1200) { $message=$message.Substring(0,1200)+' [truncated]' }
                    }
                } catch { }
            }
        } catch {
            # Launch failures are stage failures too. Preserve their exact
            # stage identity and fail before any shutdown or cutover.
            $message='Child GuestPrep could not run: '+$_.Exception.Message
            if ($message.Length -gt 1200) { $message=$message.Substring(0,1200)+' [truncated]' }
        }
        $exitCode=-1; if ($null -ne $process) { $exitCode=[int]$process.ExitCode }
        $completed.Add([ordered]@{ Name=$Name; Success=$passed; ExitCode=$exitCode; ResultFile=$resultFile; Message=$message })
        # Stage completion is progress, never whole-preparation success.
        Save-Manifest $false "$Name completed; verified=$passed. $message"
        if (-not $passed) { throw "$Name failed (exit $exitCode): $message" }
    }
    try {
        if ($deferred -and -not $final) {
            Run-Stage 'legacy-guest-software' @('install-legacy-guest-tools','--apply','--yes') {
                param($r) $r.Success -eq $true -and $r.DriverStaged -eq $true -and $r.GuestAgentInstalled -eq $true
            }
        }
        if ($Options['--virtio-scsi']) {
            Run-Stage 'scsi' @('prepare-scsi','--inf',$Options['--inf']) { param($r) $r.Prepared -eq $true }
            Run-Stage 'verify-scsi' @('verify-scsi') { param($r) $r.Prepared -eq $true }
        }
        if ($Options['--virtio-drivers']) {
            Run-Stage 'guest-software' @('prepare-all','--inf',$Options['--inf'],'--drivers-msi',$Options['--drivers-msi'],'--agent-msi',$Options['--agent-msi']) { param($r) $r.Prepared -eq $true }
        }
        if ($Options['--network']) { Run-Stage 'network-capture' @('capture-network') { param($r) $null -ne $r.NetworkAdaptersByMac } }
        if ($captureStorage) {
            Run-Stage 'storage-capture' @('capture-storage') { param($r) $r.Success -eq $true -and @($r.Disks).Count -gt 0 -and $r.CdDvdDrives -is [array] }
        }
        if ($Options['--firstboot']) {
            $command=@('generate-postmigration','--script',$runner,'--register','--apply','--yes')
            if ($Options['--network']) { $command+=@('--network-json',$network) }
            if ($captureStorage) { $command+=@('--storage-json',$storage) }
            foreach ($key in @('--mapping-json','--cleanup-workdir','--selected-operations')) { if ($Options[$key]) { $command+=@($key,$Options[$key]) } }
            if ($deferred) { $command+='--defer-virtio' }
            Run-Stage 'firstboot' $command { param($r) $r.Success -eq $true -and $r.Registered -eq $true -and [IO.File]::Exists($runner) }
        }
        # Finalization is already guarded by the original preparation receipt
        # and safety snapshot. Do not rename during the earlier preparation
        # phase, nor when hardware will be removed. Tools uninstall may make
        # the source NIC unavailable, so release its alias first.
        if ($final -and $Options['--shutdown'] -and
            $selection -ccontains 'PreserveIpAddresses' -and
            $selection -cnotcontains 'RemoveUnwantedHardware') {
            $renamed = @(Rename-SourceNicsForRetention $network (Join-Path $workdir 'mac-table.json'))
            Write-Result ([ordered]@{ Success=$true; Renamed=$renamed; Message='Original mapped VMware NIC aliases released before shutdown.' }) (Join-Path $workdir 'autoprep-retained-nic-names.json') | Out-Null
        }
        if ($Options['--uninstall-vmware-tools']) {
            $command=@('uninstall-vmware-tools','--apply','--yes','--allow-reboot-required')
            if ($Options['--disable-vmci']) { $command+='--disable-vmci' }
            try { Run-Stage 'vmware-tools' $command { param($r) $r.Success -eq $true -and $r.VerificationPassed -eq $true -and -not $r.StillInstalled -and (-not $Options['--disable-vmci'] -or $r.VmciStartupDisabled -eq $true) } }
            catch {
                if (-not @($completed | Where-Object { $_.Name -eq 'vmware-tools' }).Count) { $completed.Add([ordered]@{ Name='vmware-tools'; Success=$false; ExitCode=-1; ResultFile=(Join-Path $workdir 'autoprep-vmware-tools.json'); Message=$_.Exception.Message }) }
                $warnings.Add('VMware Tools uninstall/VMCI disable not verified: '+$_.Exception.Message)
            }
        }
        # Require the complete requested boot-critical sequence before claiming success.
        $required=@()
        if ($deferred -and -not $final) { $required+='legacy-guest-software' }
        if ($Options['--virtio-scsi']) { $required+=@('scsi','verify-scsi') }
        if ($Options['--virtio-drivers']) { $required+='guest-software' }
        if ($Options['--network']) { $required+='network-capture' }
        if ($captureStorage) { $required+='storage-capture' }
        if ($Options['--firstboot']) { $required+='firstboot' }
        $bootStages=@($completed | Where-Object { $_.Name -ne 'vmware-tools' })
        if ($bootStages.Count -ne $required.Count) { throw 'Required preparation stages are incomplete.' }
        for ($i=0; $i -lt $required.Count; $i++) {
            if ($bootStages[$i].Name -cne $required[$i] -or $bootStages[$i].Success -ne $true -or $bootStages[$i].ExitCode -ne 0) { throw 'Required preparation stage did not verify.' }
        }
        Save-Manifest $true 'Boot-critical preparation verified. See stage results and optional cleanup warnings. Shutdown not yet requested.'
        if ($Options['--shutdown']) {
            $process=Invoke-Native (Join-Path $env:WINDIR 'System32\shutdown.exe') '/s /t 15 /c "BareProx GuestPrep completed and verified"' 15000
            if ($process.ExitCode -ne 0) { throw 'Shutdown command failed; power-off is not proven.' }
            $shutdownInitiated=$true
            Save-Manifest $true 'Boot-critical preparation verified; shutdown scheduled in 15 seconds. Independent server power-off verification still required.'
        }
        return ([IO.File]::ReadAllText($manifest) | ConvertFrom-Json)
    } catch { Save-Manifest $false $_.Exception.Message; throw }
}

#endregion

#region NetworkEvidence.ps1 (embedded implementation)
# Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-or-later.
function Verify-NetworkCapture([string]$InputPath,[string]$MappingPath) {
    $InputPath=Require-File $InputPath; $MappingPath=Require-File $MappingPath
    if ($InputPath -ieq $MappingPath) { throw 'Network capture cannot be its own NIC mapping.' }
    $captureInfo=Get-Item -LiteralPath $InputPath; $mappingInfo=Get-Item -LiteralPath $MappingPath
    if ($captureInfo.Length -lt 64 -or $captureInfo.Length -gt 8388608 -or $mappingInfo.Length -lt 2 -or $mappingInfo.Length -gt 65536) { throw 'Network capture or mapping outside size limits.' }
    $captureText=[IO.File]::ReadAllText($InputPath)
    Assert-GuestPrepJson $captureText
    $capture=$captureText | ConvertFrom-Json
    $mappingText=[IO.File]::ReadAllText($MappingPath)
    if (-not $mappingText.TrimStart().StartsWith('[')) { throw 'NIC mapping must be a JSON array.' }
    Assert-GuestPrepJson $mappingText
    $wrapper=('{"Items":'+$mappingText+'}') | ConvertFrom-Json
    $mapping=$wrapper.Items
    $time=[datetimeoffset]::MinValue
    if ($capture.SchemaVersion -ne 1 -or -not [datetimeoffset]::TryParse([string]$capture.CapturedAtUtc,[ref]$time) -or $time.Offset -ne [timespan]::Zero -or $time -gt [datetimeoffset]::UtcNow.AddMinutes(2) -or ([datetimeoffset]::UtcNow-$time).TotalMinutes -gt 15 -or [string]::IsNullOrWhiteSpace([string]$capture.ComputerName) -or $capture.NetworkAdaptersByMac -isnot [pscustomobject] -or $capture.Warnings -isnot [array] -or $capture.Warnings.Count -ne 0) { throw 'Source NIC capture is stale, incomplete or has discovery warnings.' }
    if ($mapping -isnot [array] -or $mapping.Count -lt 1 -or $mapping.Count -gt 32) { throw 'NIC mapping must be an array with 1 to 32 entries.' }
    $usedSource=@{}; $usedTarget=@{}
    foreach ($pair in $mapping) {
        $src=$pair.SourceMac; $dst=$pair.DestinationMac
        if ($src -isnot [string] -or $dst -isnot [string] -or $src -notmatch '^[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){5}$' -or $dst -notmatch '^[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){5}$' -or $usedSource.ContainsKey($src) -or $usedTarget.ContainsKey($dst)) { throw 'Invalid or duplicate source/destination MAC.' }
        $usedSource[$src]=$true; $usedTarget[$dst]=$true
        $property=@($capture.NetworkAdaptersByMac.PSObject.Properties | Where-Object { $_.Name -ceq $src })
        if ($property.Count -ne 1 -or $property[0].Value -isnot [array] -or $property[0].Value.Count -lt 1) { throw 'Captured NICs do not match the original staged mapping.' }
        foreach ($nic in $property[0].Value) {
            if ($nic -isnot [pscustomobject] -or $nic.IPAddresses -isnot [array] -or $nic.DnsServers -isnot [array] -or $nic.Routes -isnot [array]) { throw 'Source NIC lacks required IP, DNS or route structure.' }
        }
    }
}

#endregion

#region JsonGuard.ps1 (embedded implementation)
# Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-only.
# Windows PowerShell's JSON converter otherwise accepts duplicate object keys.
function Assert-GuestPrepJson([string]$Text) {
    if (-not ('BareProx.PowerShell.JsonGuard' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Text;
namespace BareProx.PowerShell {
 public sealed class JsonGuard {
  private readonly string text; private int offset;
  private JsonGuard(string value) { text=value; }
  public static void Validate(string value) { var p=new JsonGuard(value); p.Value(0); p.Space(); if(p.offset!=value.Length) throw new FormatException("Trailing JSON content"); }
  private void Space() { while(offset<text.Length && (text[offset]==' ' || text[offset]=='\r' || text[offset]=='\n' || text[offset]=='\t')) offset++; }
  private char Take() { if(offset>=text.Length) throw new FormatException("Incomplete JSON"); return text[offset++]; }
  private void Need(char expected) { Space(); if(Take()!=expected) throw new FormatException("Unexpected JSON token"); }
  private string String() {
   Need('"'); var result=new StringBuilder();
   while(true) { char c=Take(); if(c=='"') return result.ToString(); if(c<32) throw new FormatException("JSON control character");
    if(c!='\\') { result.Append(c); continue; } c=Take();
    if(c=='u') { int n=0; for(int i=0;i<4;i++) { char h=Take(); int v=h>='0'&&h<='9'?h-'0':h>='a'&&h<='f'?h-'a'+10:h>='A'&&h<='F'?h-'A'+10:-1; if(v<0) throw new FormatException("Invalid Unicode escape"); n=n*16+v; } result.Append((char)n); }
    else { const string source="\"\\/bfnrt"; const string target="\"\\/\b\f\n\r\t"; int index=source.IndexOf(c); if(index<0) throw new FormatException("Invalid JSON escape"); result.Append(target[index]); }
   }
  }
  private void Value(int depth) {
   if(depth>48) throw new FormatException("JSON depth exceeded"); Space(); if(offset>=text.Length) throw new FormatException("Missing JSON value"); char c=text[offset];
   if(c=='{') { offset++; Space(); var keys=new HashSet<string>(StringComparer.OrdinalIgnoreCase); if(offset<text.Length&&text[offset]=='}'){offset++;return;}
    while(true){string key=String(); if(!keys.Add(key)) throw new FormatException("Duplicate JSON field"); Need(':'); Value(depth+1); Space(); c=Take(); if(c=='}') return; if(c!=',') throw new FormatException("Invalid JSON object");}
   }
   if(c=='[') { offset++; Space(); if(offset<text.Length&&text[offset]==']'){offset++;return;} while(true){Value(depth+1);Space();c=Take();if(c==']')return;if(c!=',')throw new FormatException("Invalid JSON array");} }
   if(c=='"'){String();return;}
   foreach(string token in new[]{"true","false","null"}) { if(offset+token.Length<=text.Length&&string.CompareOrdinal(text,offset,token,0,token.Length)==0){offset+=token.Length;return;} }
   int start=offset; if(c=='-')offset++; if(offset>=text.Length)throw new FormatException("Invalid JSON number");
   if(text[offset]=='0')offset++;else { if(text[offset]<'1'||text[offset]>'9')throw new FormatException("Invalid JSON value"); while(offset<text.Length&&text[offset]>='0'&&text[offset]<='9')offset++; }
   if(offset<text.Length&&text[offset]=='.'){offset++;int digits=offset;while(offset<text.Length&&text[offset]>='0'&&text[offset]<='9')offset++;if(digits==offset)throw new FormatException("Invalid fraction");}
   if(offset<text.Length&&(text[offset]=='e'||text[offset]=='E')){offset++;if(offset<text.Length&&(text[offset]=='+'||text[offset]=='-'))offset++;int digits=offset;while(offset<text.Length&&text[offset]>='0'&&text[offset]<='9')offset++;if(digits==offset)throw new FormatException("Invalid exponent");}
   if(start==offset)throw new FormatException("Invalid JSON value");
  }
 }
}
'@
    }
    [BareProx.PowerShell.JsonGuard]::Validate($Text)
}

#endregion

#region D4Evidence.ps1 (embedded implementation)
# Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-only.
# Read-only observations. None of these markers alone authorizes queue completion.
function D4-Field($Object,[string]$Name) {
    if ($Object -isnot [pscustomobject]) { throw 'JSON object required.' }
    $fields=@($Object.PSObject.Properties | Where-Object { $_.Name -ceq $Name })
    if ($fields.Count -ne 1) { throw "Missing exact JSON field: $Name" }
    return ,$fields[0].Value
}
function D4-Array($Object,[string]$Name) {
    $value=D4-Field $Object $Name
    if ($value -isnot [array]) { throw "JSON array required: $Name" }
    return ,$value
}
function D4-String($Object,[string]$Name) {
    $value=D4-Field $Object $Name
    if ($value -isnot [string]) { throw "JSON string required: $Name" }; return $value
}
function D4-Boolean($Object,[string]$Name) {
    $value=D4-Field $Object $Name
    if ($value -isnot [bool]) { throw "JSON boolean required: $Name" }; return $value
}
function D4-Integer($Object,[string]$Name,[int]$Min,[int]$Max) {
    $value=D4-Field $Object $Name
    if (($value -isnot [int] -and $value -isnot [long]) -or $value -lt $Min -or $value -gt $Max) { throw "JSON integer outside supported range: $Name" }; return [int]$value
}
function D4-Utc($Object,[string]$Name) {
    $value=D4-String $Object $Name; $time=[datetimeoffset]::MinValue
    if (-not [datetimeoffset]::TryParse($value,[ref]$time) -or $time.Offset -ne [timespan]::Zero) { throw "UTC timestamp required: $Name" }; return $time
}
function D4-Read([string]$Path,[int]$Maximum,[int]$Minimum=2) {
    $info=Get-Item -LiteralPath (Require-File $Path)
    if ($info.Length -lt $Minimum -or $info.Length -gt $Maximum) { throw 'Evidence file size outside supported bounds.' }
    $bytes=[IO.File]::ReadAllBytes($info.FullName)
    if ($bytes.Length -lt $Minimum -or $bytes.Length -gt $Maximum) { throw 'Evidence size changed while reading.' }
    return ,$bytes
}
function D4-Json([byte[]]$Bytes) {
    $text=(New-Object Text.UTF8Encoding($false,$true)).GetString($Bytes).TrimStart([char]0xFEFF)
    # Validate JSON depth/duplicate keys before PowerShell's object conversion.
    Assert-GuestPrepJson $text
    if ($text.TrimStart().StartsWith('[')) { $wrapper=('{"Items":'+$text+'}') | ConvertFrom-Json; return ,$wrapper.Items }
    return ,($text | ConvertFrom-Json)
}
function D4-Hash([byte[]]$Bytes,[string]$Expected) {
    if ($Expected -cnotmatch '^[0-9A-F]{64}$') { throw 'Original uppercase SHA256 required.' }
    $sha=[Security.Cryptography.SHA256]::Create()
    try { $actual=[BitConverter]::ToString($sha.ComputeHash($Bytes)).Replace('-','') } finally { $sha.Dispose() }
    # Fixed iteration comparison, no early exit on a differing byte.
    $different=0; for ($i=0;$i -lt 64;$i++) { $different=$different -bor ([int][char]$actual[$i] -bxor [int][char]$Expected[$i]) }
    if ($different -ne 0) { throw 'Original evidence bytes differ from the recorded SHA256.' }
}
function Require-D4Identity([hashtable]$Options) {
    $nonce=$Options['--nonce']
    if ($nonce -isnot [string] -or $nonce -cnotmatch '^[0-9a-f]{32}$') { throw 'Original lowercase attempt nonce required.' }
    foreach ($key in @('--expected-source-sha256','--expected-mapping-sha256')) { if ($Options[$key] -cnotmatch '^[0-9A-F]{64}$') { throw 'Original source and mapping digests required.' } }
    return $nonce
}
function D4-IP([string]$Value,[int]$Version) {
    $ip=$null
    if (-not [Net.IPAddress]::TryParse($Value,[ref]$ip) -or $Value.Contains('%') -or ($Version -eq 4 -and $ip.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork) -or ($Version -eq 6 -and ($ip.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetworkV6 -or $ip.IsIPv4MappedToIPv6))) { throw 'Invalid IP address evidence.' }
    return $ip
}
function D4-Usable4($Ip) {
    $b=$Ip.GetAddressBytes()
    return $Ip.AddressFamily -eq [Net.Sockets.AddressFamily]::InterNetwork -and $b[0] -ne 0 -and $b[0] -ne 127 -and $b[0] -lt 224 -and -not ($b[0] -eq 169 -and $b[1] -eq 254)
}
function D4-Equal($First,$Second) {
    $a=@($First); $b=@($Second)
    if (@($a | Sort-Object -Unique).Count -ne $a.Count -or @($b | Sort-Object -Unique).Count -ne $b.Count -or $a.Count -ne $b.Count) { throw 'Missing or duplicate configuration evidence.' }
    foreach ($value in $a) { if ($b -inotcontains $value) { throw 'Source and observed network configuration differ.' } }
}
function D4-OneNic($Capture,[string]$Mac) {
    $byMac=D4-Field $Capture 'NetworkAdaptersByMac'; $list=D4-Array $byMac $Mac
    if ($list.Count -ne 1 -or $list[0] -isnot [pscustomobject]) { throw 'NIC missing or ambiguous.' }; return $list[0]
}
function D4-Mode4($Nic) {
    $rows=@((D4-Array $Nic 'IPInterfaces') | Where-Object { $_.AddressFamily -ceq 'IPv4' })
    if ($rows.Count -ne 1) { throw 'IPv4 interface mode ambiguous.' }
    $mode=D4-String $rows[0] 'Dhcp'; if ($mode -cnotin @('Enabled','Disabled')) { throw 'Unsupported IPv4 assignment mode.' }; return $mode
}
function D4-Addresses4($Nic,[bool]$Dhcp=$false) {
    $addresses=@()
    foreach ($row in (D4-Array $Nic 'IPAddresses')) {
        if ($row.AddressFamily -cne 'IPv4') { continue }
        $ip=D4-IP (D4-String $row 'IPAddress') 4; $prefix=D4-Integer $row 'PrefixLength' 1 32
        if (-not (D4-Usable4 $ip)) { throw 'Unusable IPv4 address.' }
        if ($Dhcp -and ((D4-String $row 'PrefixOrigin') -cne 'Dhcp' -or (D4-String $row 'AddressState') -cne 'Preferred')) { throw 'DHCP address not preferred or DHCP-origin.' }
        $addresses+=($ip.ToString()+'/'+$prefix)
    }
    if ($addresses.Count -eq 0 -or ($Dhcp -and $addresses.Count -ne 1) -or @($addresses | Sort-Object -Unique).Count -ne $addresses.Count) { throw 'Missing, competing or duplicate IPv4 addresses.' }
    return ,$addresses
}
function D4-Dns($Nic,[int]$Version) {
    $values=@(); $family='IPv'+$Version
    foreach ($row in (D4-Array $Nic 'DnsServers')) {
        if ($row.AddressFamily -cne $family -and -not ($Version -eq 4 -and $row.AddressFamily -ceq '2')) { continue }
        foreach ($server in (D4-Array $row 'ServerAddresses')) {
            if ($server -isnot [string]) { throw 'DNS address must be a string.' }; $values+=(D4-IP $server $Version).ToString()
        }
    }
    return ,$values
}
function D4-Gateways($Nic,[int]$Version) {
    $values=@(); $prefix='0.0.0.0/0'; if ($Version -eq 6) { $prefix='::/0' }
    foreach ($row in (D4-Array $Nic 'Routes')) {
        if ($row.DestinationPrefix -cne $prefix -or ($Version -eq 6 -and $row.AddressFamily -cne 'IPv6')) { continue }
        $ip=D4-IP (D4-String $row 'NextHop') $Version
        if ($Version -eq 6 -and $ip.Equals([Net.IPAddress]::IPv6Any)) { throw 'Unspecified IPv6 gateway.' }
        $values+=$ip.ToString()
    }; return ,$values
}
function D4-Routes($Capture) {
    foreach ($row in (D4-Array $Capture 'PersistentRoutes')) {
        if ((D4-String $row 'DestinationPrefix') -cnotin @('0.0.0.0/0','::/0')) { throw 'Custom persistent routes are unsupported.' }
    }
}
function D4-NicRoutes($Nic) {
    foreach ($row in (D4-Array $Nic 'Routes')) {
        $family=D4-String $row 'AddressFamily'; $prefix=D4-String $row 'DestinationPrefix'; $hop=D4-String $row 'NextHop'
        if ($family -cnotin @('IPv4','IPv6')) { throw 'Unexpected route address family.' }
        if ($prefix -cin @('0.0.0.0/0','::/0')) { continue }
        if ($row.PolicyStore -ceq 'PersistentStore') { throw 'Custom persistent route cannot be certified.' }
        $onLink='0.0.0.0'; if ($family -ceq 'IPv6') { $onLink='::' }
        if ($hop -cne $onLink) { throw 'Custom non-default next-hop routes are unsupported.' }
    }
}
function D4-Ipv6($Nic) {
    $rows=@((D4-Array $Nic 'IPInterfaces') | Where-Object { $_.AddressFamily -ceq 'IPv6' })
    if ($rows.Count -gt 1) { throw 'Ambiguous IPv6 interface.' }
    $mode='Absent'
    if ($rows.Count -eq 1) {
        $dhcp=D4-String $rows[0] 'Dhcp'; $router=D4-String $rows[0] 'RouterDiscovery'
        if ($dhcp -cnotin @('Enabled','Disabled') -or $router -cnotin @('Enabled','Disabled')) { throw 'IPv6 mode unknown.' }; $mode=$dhcp+'|'+$router
    }
    $manual=@()
    foreach ($row in (D4-Array $Nic 'IPAddresses')) {
        if ($row.AddressFamily -cne 'IPv6') { continue }
        $ip=D4-IP (D4-String $row 'IPAddress') 6; $origin=D4-String $row 'PrefixOrigin'
        if ($ip.IsIPv6Multicast -or $ip.Equals([Net.IPAddress]::IPv6Loopback)) { throw 'Unsupported IPv6 address.' }
        if ($ip.IsIPv6LinkLocal -and $origin -cne 'Manual') { continue }
        if ($origin -cne 'Manual' -or (D4-String $row 'AddressState') -cne 'Preferred') { throw 'Automatic global or non-preferred IPv6 cannot be certified.' }
        $manual+=($ip.ToString()+'/'+(D4-Integer $row 'PrefixLength' 1 128))
    }
    [pscustomobject]@{ Mode=$mode; Manual=$manual; Dns=(D4-Dns $Nic 6); Gateways=(D4-Gateways $Nic 6) }
}
function D4-CompareIpv6($Source,$Target) {
    $a=D4-Ipv6 $Source; $b=D4-Ipv6 $Target
    if ($a.Mode -cne $b.Mode) { throw 'IPv6 interface modes differ.' }
    D4-Equal $a.Manual $b.Manual; D4-Equal $a.Dns $b.Dns; D4-Equal $a.Gateways $b.Gateways
}
function D4-ComparePortableBindings($Source,$Target) {
    # Check the actual Windows adapter binding state, not just the
    # existence of IPv6 interface/address records after guest restoration.
    $ids=@('ms_tcpip','ms_tcpip6','ms_msclient','ms_server','ms_pacer','ms_lldp','ms_lltdio','ms_rspndr')
    $sourceBindings=D4-Array $Source 'AdapterBindings'
    $targetBindings=D4-Array $Target 'AdapterBindings'
    foreach ($id in $ids) {
        $a=@($sourceBindings | Where-Object { $_.ComponentId -ieq $id })
        $b=@($targetBindings | Where-Object { $_.ComponentId -ieq $id })
        if ($a.Count -eq 0 -and $b.Count -eq 0) { continue }
        if ($a.Count -ne 1 -or $b.Count -ne 1) { throw "Portable adapter binding $id missing or ambiguous." }
        if ((D4-Boolean $a[0] 'Enabled') -ne (D4-Boolean $b[0] 'Enabled')) {
            throw "Portable adapter binding $id differs from source."
        }
    }
}
function D4-Lease($Nic,[datetimeoffset]$Captured,[bool]$Destination) {
    if ((D4-Mode4 $Nic) -cne 'Enabled') { throw 'DHCP mode differs from source.' }
    $address=(D4-Addresses4 $Nic $true)[0].Split('/')[0]
    $wins=D4-Field $Nic 'Wins'
    if (-not (D4-Boolean $wins 'DHCPEnabled') -or -not (D4-Usable4 (D4-IP (D4-String $wins 'DHCPServer') 4))) { throw 'DHCP WMI server facts unavailable.' }
    $obtained=D4-Utc $wins 'DHCPLeaseObtainedUtc'; $expires=D4-Utc $wins 'DHCPLeaseExpiresUtc'
    if ($obtained -ge $expires -or $obtained -gt $Captured.AddMinutes(2) -or $expires -le $Captured.AddSeconds(30)) { throw 'DHCP lease is expired or inconsistent with capture time.' }
    $count=0
    foreach ($value in (D4-Array $wins 'IPAddress')) {
        if ($value -isnot [string]) { throw 'WMI assigned addresses malformed.' }
        $parsed=$null
        if ([Net.IPAddress]::TryParse($value,[ref]$parsed) -and $parsed.AddressFamily -eq [Net.Sockets.AddressFamily]::InterNetwork -and $parsed.ToString() -ceq $address) { $count++ }
    }
    if ($count -ne 1) { throw 'WMI and live IP interface lease disagree.' }
    if ($Destination -and ($Captured -lt [datetimeoffset]::UtcNow.AddMinutes(-2) -or $obtained -gt [datetimeoffset]::UtcNow.AddMinutes(2) -or $expires -le [datetimeoffset]::UtcNow.AddSeconds(30))) { throw 'Destination DHCP lease stale or near expiry.' }
}
function D4-CompareLease($Source,$Target,[datetimeoffset]$SourceTime,[datetimeoffset]$TargetTime) {
    D4-Lease $Source $SourceTime $false; D4-Lease $Target $TargetTime $true
    if ((D4-Dns $Source 4).Count -gt 0 -and (D4-Dns $Target 4).Count -eq 0) { throw 'Original DHCP DNS service absent.' }
    $gates=D4-Gateways $Target 4
    if ((D4-Gateways $Source 4).Count -gt 0 -and $gates.Count -eq 0) { throw 'Original DHCP default route service absent.' }
    foreach ($gateway in $gates) { if (-not (D4-Usable4 (D4-IP $gateway 4))) { throw 'Unusable destination DHCP gateway.' } }
}
function D4-Suffix([string]$Value) {
    $suffix=$Value.Trim().TrimEnd('.')
    if ($suffix.Length -eq 0 -or $suffix.Length -gt 253) { throw 'Invalid DNS suffix.' }
    foreach ($part in $suffix.Split('.')) { if ($part.Length -lt 1 -or $part.Length -gt 63 -or $part -cnotmatch '^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$') { throw 'Invalid DNS suffix label.' } }
    return $suffix.ToUpperInvariant()
}
function D4-GlobalDns($Capture) {
    $rows=D4-Array $Capture 'GlobalDns'; if ($rows.Count -ne 1) { throw 'Global DNS policy missing or ambiguous.' }
    $suffixes=D4-Array $rows[0] 'SuffixSearchList'; if ($suffixes.Count -gt 32) { throw 'DNS suffix list oversized.' }
    $list=@(); foreach ($item in $suffixes) { if ($item -isnot [string]) { throw 'Invalid suffix type.' }; $list+=D4-Suffix $item }
    if (@($list | Sort-Object -Unique).Count -ne $list.Count) { throw 'Duplicate DNS suffix.' }
    return ((D4-Boolean $rows[0] 'UseDevolution').ToString()+'|'+(D4-Integer $rows[0] 'DevolutionLevel' 0 32)+'|'+($list -join ','))
}
function D4-FinalNic($Nic) {
    $dns=D4-Array $Nic 'DnsClient'; if ($dns.Count -ne 1) { throw 'NIC DNS policy missing or ambiguous.' }
    $suffix=D4-String $dns[0] 'ConnectionSpecificSuffix'; if ($suffix.Length -gt 0) { $suffix=D4-Suffix $suffix }
    $wins=D4-Field $Nic 'Wins'; $servers=@()
    foreach ($key in @('WINSPrimaryServer','WINSSecondaryServer')) {
        $value=D4-Field $wins $key
        if ($null -ne $value -and $value -isnot [string]) { throw 'Invalid WINS server type.' }
        if ([string]::IsNullOrWhiteSpace($value)) { $servers+=''; continue }; $servers+=(D4-IP $value 4).ToString()
    }
    $rows=@((D4-Array $Nic 'IPInterfaces') | Where-Object { $_.AddressFamily -ceq 'IPv4' }); if ($rows.Count -ne 1) { throw 'IPv4 MTU interface missing.' }
    return ((D4-Boolean $dns[0] 'RegisterThisConnectionsAddress').ToString()+'|'+$suffix+'|'+(D4-Integer $wins 'TcpipNetbiosOptions' 0 2)+'|'+(D4-Boolean $wins 'WINSEnableLMHostsLookup')+'|'+($servers -join '|')+'|'+(D4-Integer $rows[0] 'NlMtu' 576 9000))
}
function D4-FreshCapture {
    $process=Invoke-Companion 'Capture-Network.ps1' @{} 120000
    if ($process.ExitCode -ne 0) { throw 'Fresh read-only NIC discovery failed.' }
    $capture=D4-Json ([Text.Encoding]::UTF8.GetBytes($process.Output))
    [void](D4-Integer $capture 'SchemaVersion' 1 1)
    if ((D4-Array $capture 'Warnings').Count -ne 0) { throw 'Fresh NIC discovery has warnings.' }
    $time=D4-Utc $capture 'CapturedAtUtc'
    if ($time -lt [datetimeoffset]::UtcNow.AddMinutes(-2) -or $time -gt [datetimeoffset]::UtcNow.AddMinutes(2)) { throw 'Fresh capture time outside bounds.' }
    return $capture
}
function Verify-D4Evidence([hashtable]$Options,[string]$Mode) {
    $nonce=Require-D4Identity $Options; $sourceMode=$Mode -ceq 'verify-d4-source-network-configuration'
    if (-not $sourceMode) {
        $machine=Get-CimInstance Win32_ComputerSystem -ErrorAction Stop
        $identity=[string]$machine.Manufacturer+'|'+[string]$machine.Model
        if ($identity.Length -gt 1024 -or $identity -match 'VMware' -or $identity -notmatch 'QEMU|KVM|Red Hat|Standard PC') { throw 'Read-only target verification requires an identified QEMU guest.' }
    }
    $sourcePath=Join-Path $PSScriptRoot ('d4-source-network-'+$nonce+'.json'); $mappingPath=Join-Path $PSScriptRoot 'mac-table.json'
    $sourceBytes=D4-Read $sourcePath 8388608 64; $mappingBytes=D4-Read $mappingPath 65536 2
    D4-Hash $sourceBytes $Options['--expected-source-sha256']; D4-Hash $mappingBytes $Options['--expected-mapping-sha256']
    $source=D4-Json $sourceBytes; $mapping=D4-Json $mappingBytes
    if ($mapping -isnot [array] -or $mapping.Count -lt 1 -or $mapping.Count -gt 32) { throw 'Original mapping invalid.' }
    [void](D4-Integer $source 'SchemaVersion' 1 1); $sourceTime=D4-Utc $source 'CapturedAtUtc'
    if ((D4-Array $source 'Warnings').Count -ne 0) { throw 'Original capture has discovery warnings.' }
    $appliedPairs=@{}
    if (-not $sourceMode) {
        $stateDir=Join-Path $env:ProgramData 'BareProx\PostMigration'
        $state=D4-Json (D4-Read (Join-Path $stateDir ('d4-network-'+$nonce+'.json')) 65536)
        $restore=D4-Json (D4-Read (Join-Path $stateDir ('d4-network-'+$nonce+'-result.json')) 1048576)
        [void](D4-Integer $state 'SchemaVersion' 1 1); $completed=D4-Utc $state 'UpdatedUtc'
        if ((D4-String $state 'AttemptNonce') -cne $nonce -or (D4-String $state 'Stage') -cne 'restored-unverified' -or (D4-Boolean $state 'Success') -ne $false -or $completed -gt [datetimeoffset]::UtcNow.AddMinutes(2) -or $completed -lt [datetimeoffset]::UtcNow.AddDays(-7) -or $sourceTime -gt $completed) { throw 'Original one-way restoration state mismatched.' }
        [void](D4-Integer $restore 'SchemaVersion' 1 1)
        if ((D4-String $restore 'Mode') -cne 'Apply' -or -not (D4-Boolean $restore 'Success') -or (D4-Array $restore 'Errors').Count -ne 0 -or (D4-Array $restore 'Warnings').Count -ne 0 -or [IO.Path]::GetFullPath((D4-String $restore 'NetworkJson')) -ine $sourcePath -or [IO.Path]::GetFullPath((D4-String $restore 'MappingJson')) -ine $mappingPath) { throw 'Restoration receipt not clean or original-path bound.' }
        $restored=D4-Array $restore 'Mappings'; if ($restored.Count -ne $mapping.Count) { throw 'Not all original mappings were restored.' }
        foreach ($row in $restored) {
            $key=(D4-String $row 'SourceMac')+'|'+(D4-String $row 'DestinationMac')
            if ($appliedPairs.ContainsKey($key)) { throw 'Duplicate restored mapping.' }; $appliedPairs[$key]=$true
        }
    }
    $actual=D4-FreshCapture; $observed=D4-Utc $actual 'CapturedAtUtc'
    if ($sourceTime -gt $observed) { throw 'Original capture is newer than the current observation.' }
    D4-Routes $source; D4-Routes $actual
    $final=$sourceMode -or $Mode -cin @('verify-d4-dhcpv4-final-policy','verify-d4-network-configuration','verify-d4-site-readiness')
    $dhcp=$sourceMode -or $Mode -cne 'verify-d4-network-firstboot-result'
    $policy=$Mode -cin @('verify-d4-dhcpv4-policy','verify-d4-dhcpv4-final-policy','verify-d4-site-readiness')
    if ($final -and (D4-GlobalDns $source) -cne (D4-GlobalDns $actual)) { throw 'Global DNS suffix/devolution policy differs.' }
    $sourceMacs=@{}; $targetMacs=@{}; $dhcpCount=0; $siteNics=@{}
    if ($Mode -ceq 'verify-d4-site-readiness') { D4-ProbeSite $Options $mapping @{} $true }
    foreach ($pair in $mapping) {
        $src=D4-String $pair 'SourceMac'; $dst=D4-String $pair 'DestinationMac'
        if ($src -cnotmatch '^[0-9a-fA-F]{2}(:[0-9a-fA-F]{2}){5}$' -or $dst -cnotmatch '^[0-9a-fA-F]{2}(:[0-9a-fA-F]{2}){5}$' -or $sourceMacs.ContainsKey($src) -or $targetMacs.ContainsKey($dst)) { throw 'Mapping missing, duplicate or malformed.' }
        $sourceMacs[$src]=$true; $targetMacs[$dst]=$true
        if (-not $sourceMode -and -not $appliedPairs.ContainsKey($src+'|'+$dst)) { throw 'Applied mapping not found.' }
        $a=D4-OneNic $source $src; $actualMac=$dst; if ($sourceMode) { $actualMac=$src }; $b=D4-OneNic $actual $actualMac
        if ($sourceMode) {
            $guidA=[guid]::Parse((D4-String $a 'InterfaceGuid')); $guidB=[guid]::Parse((D4-String $b 'InterfaceGuid'))
            if ($guidA -eq [guid]::Empty -or $guidA -ne $guidB) { throw 'Original source NIC hardware identity changed.' }
        }
        if ($dhcp -and (D4-Mode4 $a) -ceq 'Enabled') {
            D4-CompareLease $a $b $sourceTime $observed
            if ($policy) { if ($dhcpCount -ge 4) { throw 'At most four DHCP NICs may be DNS-probed.' }; D4-ProbeDnsPolicy $b }
            $dhcpCount++; $siteNics[$dst]=$b
        } else {
            if ((D4-Mode4 $a) -cne 'Disabled' -or (D4-Mode4 $b) -cne 'Disabled') { throw 'Static IPv4 assignment mode differs.' }
            D4-Equal (D4-Addresses4 $a) (D4-Addresses4 $b); D4-Equal (D4-Dns $a 4) (D4-Dns $b 4); D4-Equal (D4-Gateways $a 4) (D4-Gateways $b 4)
        }
        D4-CompareIpv6 $a $b
        D4-ComparePortableBindings $a $b
        if ($final -and (D4-FinalNic $a) -cne (D4-FinalNic $b)) { throw 'NIC DNS registration, suffix, WINS, NetBIOS or MTU differs.' }
        D4-NicRoutes $a; D4-NicRoutes $b
    }
    if ($Mode -ceq 'verify-d4-site-readiness') { D4-ProbeSite $Options $mapping $siteNics }
    if (-not $sourceMode -and $dhcp -and $Mode -cne 'verify-d4-network-configuration' -and $dhcpCount -eq 0) { throw 'DHCP observation requires an original DHCP NIC.' }
    $markers=@{ 'verify-d4-source-network-configuration'='BAREPROX_D4_SOURCE_NETWORK_CONFIGURATION_UNCHANGED:'; 'verify-d4-network-firstboot-result'='BAREPROX_D4_STATIC_IPV4_OBSERVED:'; 'verify-d4-dhcpv4-firstboot-result'='BAREPROX_D4_DHCP_IPV4_OBSERVED:'; 'verify-d4-dhcpv4-policy'='BAREPROX_D4_DHCP_POLICY_OBSERVED:'; 'verify-d4-dhcpv4-final-policy'='BAREPROX_D4_DHCP_FINAL_POLICY_OBSERVED:'; 'verify-d4-network-configuration'='BAREPROX_D4_NETWORK_CONFIGURATION_OBSERVED:'; 'verify-d4-site-readiness'='BAREPROX_D4_SITE_TCP_DIAGNOSTIC:' }
    $markers[$Mode]+$nonce
}

#endregion

#region D4Probes.ps1 (embedded implementation)
# Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-only.
# Traffic is emitted ONLY by explicitly selected policy/site diagnostic modes.
function D4-ProbeDnsPolicy($Nic) {
    $lease=(D4-Addresses4 $Nic $true)[0].Split('/'); $ip=D4-IP $lease[0] 4; $bits=[int]$lease[1]
    $gateways=D4-Gateways $Nic 4; $dns=D4-Dns $Nic 4
    if ($gateways.Count -ne 1 -or $dns.Count -lt 1 -or $dns.Count -gt 4 -or @($dns | Sort-Object -Unique).Count -ne $dns.Count) { throw 'DHCP default route or DNS ambiguous.' }
    $gateway=D4-IP $gateways[0] 4
    if (-not (D4-Usable4 $gateway) -or $ip.Equals($gateway)) { throw 'Invalid DHCP gateway.' }
    $a=$ip.GetAddressBytes(); $b=$gateway.GetAddressBytes()
    for ($i=0;$i -lt 4;$i++) {
        $n=[Math]::Max(0,[Math]::Min(8,$bits-$i*8)); $mask=0; if ($n -gt 0) { $mask=255 -shl (8-$n) }
        if (($a[$i] -band $mask) -ne ($b[$i] -band $mask)) { throw 'DHCP gateway outside observed lease subnet.' }
    }
    [byte[]]$question=@(9,108,111,99,97,108,104,111,115,116,0,0,1,0,1) # localhost. A/IN
    foreach ($server in $dns) {
        $resolver=D4-IP $server 4; if (-not (D4-Usable4 $resolver)) { throw 'Invalid DHCP DNS resolver.' }
        $id=New-Object byte[] 2; $rng=[Security.Cryptography.RandomNumberGenerator]::Create(); try { $rng.GetBytes($id) } finally { $rng.Dispose() }
        $request=New-Object byte[] (12+$question.Length); $request[0]=$id[0]; $request[1]=$id[1]; $request[2]=1; $request[5]=1; [Array]::Copy($question,0,$request,12,$question.Length)
        $socket=New-Object Net.Sockets.Socket([Net.Sockets.AddressFamily]::InterNetwork,[Net.Sockets.SocketType]::Dgram,[Net.Sockets.ProtocolType]::Udp)
        try {
            $socket.SendTimeout=1500; $socket.ReceiveTimeout=1500
            $socket.Bind((New-Object Net.IPEndPoint($ip,0))); [void]$socket.SendTo($request,(New-Object Net.IPEndPoint($resolver,53)))
            [Net.EndPoint]$sender=New-Object Net.IPEndPoint([Net.IPAddress]::Any,0); $reply=New-Object byte[] 512
            $length=$socket.ReceiveFrom($reply,[ref]$sender)
            if ($sender -isnot [Net.IPEndPoint] -or -not $sender.Address.Equals($resolver) -or $sender.Port -ne 53 -or $length -lt $request.Length -or $reply[0] -ne $id[0] -or $reply[1] -ne $id[1] -or ($reply[2] -band 128) -eq 0 -or ($reply[2] -band 2) -ne 0 -or ($reply[2] -band 120) -ne 0 -or ($reply[3] -band 15) -notin @(0,3) -or $reply[4] -ne 0 -or $reply[5] -ne 1) { throw 'DNS reply does not match the bounded query.' }
            for ($i=0;$i -lt $question.Length;$i++) { if ($question[$i] -ne $reply[12+$i]) { throw 'DNS question differs from request.' } }
        } finally { $socket.Dispose() }
    }
}
function D4-SiteAllowed($Ip) {
    if (-not (D4-Usable4 $Ip)) { return $false }; $b=$Ip.GetAddressBytes()
    return -not (($b[0] -eq 100 -and $b[1] -ge 64 -and $b[1] -le 127) -or ($b[0] -eq 192 -and $b[1] -eq 0 -and $b[2] -eq 2) -or ($b[0] -eq 198 -and $b[1] -in @(18,19)) -or ($b[0] -eq 198 -and $b[1] -eq 51 -and $b[2] -eq 100) -or ($b[0] -eq 203 -and $b[1] -eq 0 -and $b[2] -eq 113))
}
function D4-Keys($Object,[string[]]$Expected) {
    if ($Object -isnot [pscustomobject]) { throw 'Site policy object required.' }
    $keys=@($Object.PSObject.Properties.Name)
    if ($keys.Count -ne $Expected.Count) { throw 'Unknown or missing site policy fields.' }
    foreach ($key in $Expected) { if ($keys -cnotcontains $key) { throw 'Site policy field identity differs.' } }
}
function D4-ProbeSite([hashtable]$Options,$Mapping,[hashtable]$Nics,[bool]$ValidateOnly=$false) {
    $nonce=Require-D4Identity $Options; $bytes=D4-Read (Join-Path $PSScriptRoot ('d4-site-targets-'+$nonce+'.json')) 8192 64
    D4-Hash $bytes $Options['--expected-site-policy-sha256']; $policy=D4-Json $bytes
    D4-Keys $policy @('SchemaVersion','AttemptNonce','Targets'); [void](D4-Integer $policy 'SchemaVersion' 1 1)
    if ((D4-String $policy 'AttemptNonce') -cne $nonce) { throw 'Site policy nonce differs.' }
    $targets=D4-Array $policy 'Targets'; if ($targets.Count -lt 1 -or $targets.Count -gt 8) { throw 'Require 1 to 8 approved TCP targets.' }
    $seen=@{}; $approved=@()
    foreach ($target in $targets) {
        D4-Keys $target @('DestinationMac','Host','Port'); $mac=D4-String $target 'DestinationMac'; $hostName=D4-String $target 'Host'; $port=D4-Integer $target 'Port' 1 65535
        $key=$mac+'|'+$hostName+'|'+$port
        if ($mac -cnotmatch '^[0-9a-fA-F]{2}(:[0-9a-fA-F]{2}){5}$' -or $seen.ContainsKey($key) -or @($Mapping | Where-Object { $_.DestinationMac -ieq $mac }).Count -ne 1 -or (-not $ValidateOnly -and -not $Nics.ContainsKey($mac))) { throw 'Site target not unique or bound to a mapped DHCP NIC.' }
        $literal=$null
        if ([Net.IPAddress]::TryParse($hostName,[ref]$literal)) { if (-not (D4-SiteAllowed $literal)) { throw 'Unsupported site destination.' } }
        else {
            if ($hostName.Length -lt 4 -or $hostName.Length -gt 253 -or $hostName.Contains('..') -or $hostName.StartsWith('.') -or $hostName.EndsWith('.') -or $hostName.Split('.').Count -lt 2) { throw 'Invalid site FQDN.' }
            foreach ($label in $hostName.Split('.')) { if ($label.Length -gt 63 -or $label -cnotmatch '^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$') { throw 'Invalid site DNS label.' } }
        }
        $seen[$key]=$true; $approved+=@{ Mac=$mac; HostName=$hostName; Port=$port; Literal=$literal }
    }
    if ($ValidateOnly) { return }
    # Validate every selected target and NIC before any outbound site traffic.
    foreach ($target in $approved) {
        $sourceIp=D4-IP ((D4-Addresses4 $Nics[$target.Mac] $true)[0].Split('/')[0]) 4; $destination=$target.Literal
        if (-not $destination) {
            $task=[Net.Dns]::GetHostAddressesAsync($target.HostName)
            if (-not $task.Wait(3000)) { throw 'Approved site DNS lookup exceeded its deadline.' }
            $answers=@($task.GetAwaiter().GetResult() | Where-Object { $_.AddressFamily -eq [Net.Sockets.AddressFamily]::InterNetwork } | Sort-Object -Property IPAddressToString -Unique)
            if ($answers.Count -ne 1 -or -not (D4-SiteAllowed $answers[0])) { throw 'Site FQDN requires exactly one usable IPv4 answer.' }; $destination=$answers[0]
        }
        $socket=New-Object Net.Sockets.Socket([Net.Sockets.AddressFamily]::InterNetwork,[Net.Sockets.SocketType]::Stream,[Net.Sockets.ProtocolType]::Tcp)
        try {
            $socket.Bind((New-Object Net.IPEndPoint($sourceIp,0)))
            $pending=$socket.BeginConnect((New-Object Net.IPEndPoint($destination,$target.Port)),$null,$null)
            try { if (-not $pending.AsyncWaitHandle.WaitOne(3000)) { throw 'Approved site TCP connection exceeded its deadline.' }; $socket.EndConnect($pending) } finally { $pending.AsyncWaitHandle.Close() }
            if (-not $socket.Connected) { throw 'Approved site TCP endpoint did not accept the connection.' }
        } finally { $socket.Dispose() }
    }
}

#endregion

#region D4Tasks.ps1 (embedded implementation)
# Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-only.
function Get-D4Plan([hashtable]$Options) {
    if (-not $Options['--script'] -or -not $Options['--network-json'] -or -not $Options['--mapping-json']) { throw 'Exact script, network capture and mapping paths required.' }
    $scriptPath=[IO.Path]::GetFullPath($Options['--script']); $network=[IO.Path]::GetFullPath($Options['--network-json']); $mapping=[IO.Path]::GetFullPath($Options['--mapping-json'])
    foreach ($path in @($scriptPath,$network,$mapping)) { if ([IO.Path]::GetDirectoryName($path) -ine $PSScriptRoot) { throw 'D4 artifacts must be in the exact staging directory.' } }
    if ([IO.Path]::GetFileName($scriptPath) -cnotmatch '^d4-firstboot-network-([0-9a-f]{32})\.ps1$') { throw 'Invalid nonce-bound first-boot script name.' }
    $nonce=$Matches[1]
    if ([IO.Path]::GetFileName($network) -cne ('d4-source-network-'+$nonce+'.json') -or $mapping -ine (Join-Path $PSScriptRoot 'mac-table.json')) { throw 'Network capture, script and original mapping identity differ.' }
    Verify-NetworkCapture $network $mapping
    $contents=Get-EmbeddedTemplate 'D4Network'
    $contents=$contents.Replace('__EXE__',(Quote-Literal $script:GuestPrepEntryPath)).Replace('__NETWORK__',(Quote-Literal $network)).Replace('__MAPPING__',(Quote-Literal $mapping)).Replace('__NONCE__',(Quote-Literal $nonce))
    [pscustomobject]@{ Script=$scriptPath; Network=$network; Mapping=$mapping; Nonce=$nonce; Contents=$contents; TaskName=('BareProx-D4-Network-'+$nonce) }
}
function Verify-D4Plan($Plan) {
    $info=Get-Item -LiteralPath (Require-File $Plan.Script)
    if ($info.Length -lt 128 -or $info.Length -gt 262144 -or [IO.File]::ReadAllText($Plan.Script) -cne $Plan.Contents) { throw 'D4 first-boot plan differs from the approved isolated template.' }
}
function Invoke-D4Plan([hashtable]$Options,[bool]$VerifyOnly) {
    $plan=Get-D4Plan $Options
    if ($VerifyOnly) { Verify-D4Plan $plan; return }
    Assert-Administrator
    if ([IO.File]::Exists($plan.Script) -or [IO.File]::Exists($plan.Script+'.new')) { throw 'D4 plan already exists; refuse overwrite or replay.' }
    $stream=[IO.File]::Open($plan.Script+'.new',[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $bytes=(New-Object Text.UTF8Encoding($false)).GetBytes($plan.Contents); $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    [IO.File]::Move($plan.Script+'.new',$plan.Script)
}
function Verify-D4RegisteredTask([string]$Script,[string]$Name) {
    $result=Invoke-Native (Join-Path $env:WINDIR 'System32\schtasks.exe') ('/Query /TN "\'+$Name+'" /XML') 30000
    if ($result.ExitCode -ne 0 -or $result.Output.Length -lt 128 -or $result.Output.Length -gt 524288) { throw 'Cannot read back exact D4 task.' }
    $settings=New-Object Xml.XmlReaderSettings; $settings.DtdProcessing=[Xml.DtdProcessing]::Prohibit; $settings.XmlResolver=$null
    $reader=[Xml.XmlReader]::Create((New-Object IO.StringReader($result.Output)),$settings)
    try { $document=New-Object Xml.XmlDocument; $document.XmlResolver=$null; $document.Load($reader) } finally { $reader.Dispose() }
    $ns=New-Object Xml.XmlNamespaceManager($document.NameTable); $ns.AddNamespace('t','http://schemas.microsoft.com/windows/2004/02/mit/task')
    $principals=@($document.SelectNodes('/t:Task/t:Principals/t:Principal',$ns)); $triggers=@($document.SelectNodes('/t:Task/t:Triggers/*',$ns)); $actions=@($document.SelectNodes('/t:Task/t:Actions/*',$ns))
    if ($document.DocumentElement.LocalName -cne 'Task' -or $principals.Count -ne 1 -or $triggers.Count -ne 1 -or $actions.Count -ne 1 -or $triggers[0].LocalName -cne 'BootTrigger' -or $actions[0].LocalName -cne 'Exec') { throw 'Task must have exactly one principal, boot trigger and Exec action.' }
    foreach ($xpath in @('/t:Task/t:Triggers/t:BootTrigger/t:Enabled','/t:Task/t:Settings/t:Enabled')) { $node=$document.SelectSingleNode($xpath,$ns); if ($node -and $node.InnerText -ceq 'false') { throw 'D4 task is disabled.' } }
    $user=$principals[0].SelectSingleNode('t:UserId',$ns); $level=$principals[0].SelectSingleNode('t:RunLevel',$ns); $logon=$principals[0].SelectSingleNode('t:LogonType',$ns)
    if (-not $user -or $user.InnerText -notin @('S-1-5-18','SYSTEM','NT AUTHORITY\SYSTEM') -or -not $level -or $level.InnerText -cne 'HighestAvailable' -or ($logon -and $logon.InnerText -cne 'ServiceAccount')) { throw 'D4 task does not run as elevated LocalSystem.' }
    $command=$actions[0].SelectSingleNode('t:Command',$ns); $arguments=$actions[0].SelectSingleNode('t:Arguments',$ns)
    if (-not $command -or $command.InnerText.Trim('"') -ine (Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe') -or -not $arguments -or $arguments.InnerText -cne ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "'+$Script+'"') -or $actions[0].SelectSingleNode('t:WorkingDirectory',$ns)) { throw 'Task action differs from the approved script.' }
}
function Invoke-D4Task([hashtable]$Options,[bool]$Register) {
    $plan=Get-D4Plan $Options; Verify-D4Plan $plan
    if ($Register) {
        Assert-Administrator
        # No force/overwrite. A collision is an original-attempt recovery event.
        $action='"'+(Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe')+'" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "'+$plan.Script+'"'
        $arguments=Join-WindowsArguments @('/Create','/TN',('\'+$plan.TaskName),'/SC','ONSTART','/RU','SYSTEM','/RL','HIGHEST','/TR',$action)
        $process=Invoke-Native (Join-Path $env:WINDIR 'System32\schtasks.exe') $arguments 30000
        if ($process.ExitCode -ne 0) { throw 'D4 task registration failed, collided or is unknown; do not retry automatically.' }
    }
    Verify-D4RegisteredTask $plan.Script $plan.TaskName
}
function Require-D4TaskAbsent([string]$Nonce) {
    # COM missing-task HRESULTs distinguish absence from access denied/RPC errors.
    $expression='$ErrorActionPreference="Stop";$s=New-Object -ComObject Schedule.Service;$s.Connect();$f=$s.GetFolder("\");try{$null=$f.GetTask("BareProx-D4-Network-'+$Nonce+'");exit 42}catch [Runtime.InteropServices.COMException]{$c=[int]$_.Exception.ErrorCode;if($c -ne -2147024894 -and $c -ne -2147216625){throw};Write-Output "BAREPROX_D4_TASK_ABSENT:'+$Nonce+'";exit 0}'
    $result=Invoke-Native (Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe') ('-NoProfile -NonInteractive -EncodedCommand '+[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($expression))) 30000
    if ($result.ExitCode -ne 0 -or $result.Output.Trim() -cne ('BAREPROX_D4_TASK_ABSENT:'+$Nonce) -or $result.Error.Length -gt 0) { throw 'Exact D4 task absence is not proven.' }
}
function Invoke-D4Retirement([hashtable]$Options,[bool]$VerifyOnly) {
    $nonce=Require-D4Identity $Options
    Verify-D4Evidence $Options 'verify-d4-network-firstboot-result' | Out-Null
    if (-not $VerifyOnly) {
        Assert-Administrator
        Verify-D4RegisteredTask (Join-Path $PSScriptRoot ('d4-firstboot-network-'+$nonce+'.ps1')) ('BareProx-D4-Network-'+$nonce)
        $result=Invoke-Native (Join-Path $env:WINDIR 'System32\schtasks.exe') ('/Delete /TN "\BareProx-D4-Network-'+$nonce+'" /F') 30000
        if ($result.ExitCode -ne 0) { throw 'Task deletion rejected or unknown; do not retry automatically.' }
    }
    Require-D4TaskAbsent $nonce
    $marker='BAREPROX_D4_TASK_RETIREMENT_APPLIED:'; if ($VerifyOnly) { $marker='BAREPROX_D4_TASK_RETIREMENT_VERIFIED:' }
    $marker+$nonce
}

#endregion

#region Native SetupAPI bridge
function Ensure-NativeDevice {
# Copyright (C) 2025-2026 Tobias Modig. AGPL-3.0-or-later. See the embedded third-party notices above.
if (-not ('BareProx.PowerShell.NativeDevice' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
namespace BareProx.PowerShell {
public sealed class NativeDevice : IDisposable
{
    private const uint SPDRP_HARDWAREID = 1;
    private const uint DICD_GENERATE_ID = 1;
    private const uint DIF_REGISTERDEVICE = 0x19;
    private const uint DIF_SELECTBESTCOMPATDRV = 0x17;
    private const uint SPDIT_COMPATDRIVER = 2;
    private const uint DIF_INSTALLDEVICE = 2;
    private readonly IntPtr _handle;
    public string InstanceId { get; private set; }
    private NativeDevice(IntPtr handle) { _handle = handle; }
    public static NativeDevice Create(string deviceName, string hardwareId)
    {
        Guid classId = new Guid("4d36e97b-e325-11ce-bfc1-08002be10318");
        var h = SetupDiCreateDeviceInfoList(ref classId, IntPtr.Zero);
        if (h == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var result = new NativeDevice(h);
        try
        {
            var info = new DeviceInfo { Size = (uint)Marshal.SizeOf(typeof(DeviceInfo)) };
            Check(SetupDiCreateDeviceInfoW(h, deviceName, ref classId, "VirtIO SCSI Controller", IntPtr.Zero, DICD_GENERATE_ID, ref info), "CreateDeviceInfo");
            byte[] id = Encoding.Unicode.GetBytes(hardwareId + "\0\0");
            Check(SetupDiSetDeviceRegistryPropertyW(h, ref info, SPDRP_HARDWAREID, id, (uint)id.Length), "SetHardwareId");
            Check(SetupDiRegisterDeviceInfo(h, ref info, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero), "RegisterDeviceInfo");
            // Windows may return ERROR_NO_COMPAT_DRIVERS here; registry binding is applied by caller.
            if (SetupDiBuildDriverInfoList(h, ref info, SPDIT_COMPATDRIVER) &&
                SetupDiCallClassInstaller(DIF_SELECTBESTCOMPATDRV, h, ref info))
                SetupDiCallClassInstaller(DIF_INSTALLDEVICE, h, ref info);
            var buffer = new StringBuilder(512);
            int required;
            Check(SetupDiGetDeviceInstanceIdW(h, ref info, buffer, buffer.Capacity, out required), "GetDeviceInstanceId");
            result.InstanceId = buffer.ToString();
            return result;
        }
        catch { result.Dispose(); throw; }
    }
    /// <summary>
    /// Bind a previously registered ROOT\VIOSCSI phantom device using Windows PnP.
    /// Unlike direct Enum/Class registry editing, SetupAPI owns the device installation.
    /// Fail closed if no compatible staged driver is found or installation is rejected.
    /// </summary>
    public static void InstallExisting(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId) ||
            !System.Text.RegularExpressions.Regex.IsMatch(instanceId,
                @"^ROOT\\VIOSCSI\\[0-9]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new ArgumentException("Unexpected VirtIO phantom device ID", "instanceId");

        Guid classId = new Guid("4d36e97b-e325-11ce-bfc1-08002be10318");
        var h = SetupDiCreateDeviceInfoList(ref classId, IntPtr.Zero);
        if (h == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateDeviceInfoList");
        try
        {
            var info = new DeviceInfo { Size = (uint)Marshal.SizeOf(typeof(DeviceInfo)) };
            Check(SetupDiOpenDeviceInfoW(h, instanceId, IntPtr.Zero, 0, ref info), "OpenDeviceInfo");
            Check(SetupDiBuildDriverInfoList(h, ref info, SPDIT_COMPATDRIVER), "BuildDriverInfoList");
            Check(SetupDiCallClassInstaller(DIF_SELECTBESTCOMPATDRV, h, ref info), "SelectBestCompatibleDriver");
            Check(SetupDiCallClassInstaller(DIF_INSTALLDEVICE, h, ref info), "InstallDevice");
        }
        finally { SetupDiDestroyDeviceInfoList(h); }
    }

    private static void Check(bool ok, string operation)
    {
        if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), operation);
    }
    public void Dispose() { SetupDiDestroyDeviceInfoList(_handle); }
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }
    [DllImport("setupapi.dll", SetLastError = true)] private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classId, IntPtr parent);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid classId, string description, IntPtr parent, uint flags, ref DeviceInfo info);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref DeviceInfo info, uint property, byte[] value, uint length);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiRegisterDeviceInfo(IntPtr set, ref DeviceInfo info, uint flags, IntPtr compare, IntPtr context, IntPtr dup);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiOpenDeviceInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string instanceId, IntPtr hwndParent, uint openFlags, ref DeviceInfo info);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiBuildDriverInfoList(IntPtr set, ref DeviceInfo info, uint type);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref DeviceInfo info);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref DeviceInfo info, StringBuilder output, int length, out int needed);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
}
}
'@
}

}
#endregion

function Get-EmbeddedCompanion([string]$Name) {
    switch -CaseSensitive ($Name) {
        'Capture-Network.ps1' { return {
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$warnings = New-Object 'System.Collections.Generic.List[string]'
function Optional([scriptblock] $block, [string] $name) {
    try { @(& $block) }
    catch {
        [void]$warnings.Add("$name : $($_.Exception.Message)")
        @()
    }
}
function MacKey($mac) {
    if ([string]::IsNullOrWhiteSpace($mac)) { return $null }
    $hex = ([string]$mac).ToUpperInvariant() -replace '[^0-9A-F]', ''
    if ($hex.Length -ne 12) { return $null }
    return ($hex -replace '(..)(?!$)', '$1:')
}
function ArrayOf($data) { return @($data | Where-Object { $null -ne $_ }) }
function LeaseUtc($value) {
    # CIM typically exposes DHCP lease times as DateTime. Do not
    # parse localized display strings or guess their time zone.
    if ($value -is [DateTime]) {
        return $value.ToUniversalTime().ToString('o', [Globalization.CultureInfo]::InvariantCulture)
    }
    return $null
}

$byMac = @{}
$withoutMac = @()
$adapters = Optional { Get-NetAdapter -IncludeHidden } 'Get-NetAdapter'
if (-not $adapters.Count) { throw 'No network adapters returned by Get-NetAdapter.' }
$wmiConfigs = Optional { Get-CimInstance Win32_NetworkAdapterConfiguration } 'Win32_NetworkAdapterConfiguration'
foreach ($nic in $adapters) {
    $idx = [int]$nic.ifIndex
    $key = MacKey $nic.MacAddress
    $ips = Optional { Get-NetIPAddress -InterfaceIndex $idx } "Get-NetIPAddress $idx"
    $ipIf = Optional { Get-NetIPInterface -InterfaceIndex $idx } "Get-NetIPInterface $idx"
    $routes = Optional { Get-NetRoute -InterfaceIndex $idx } "Get-NetRoute $idx"
    $dnsServers = Optional { Get-DnsClientServerAddress -InterfaceIndex $idx } "Get-DnsClientServerAddress $idx"
    $dnsClient = Optional { Get-DnsClient -InterfaceIndex $idx } "Get-DnsClient $idx"
    $bindings = Optional { Get-NetAdapterBinding -Name $nic.Name -ErrorAction Stop } "Get-NetAdapterBinding $($nic.Name)"
    $advanced = Optional { Get-NetAdapterAdvancedProperty -Name $nic.Name -ErrorAction Stop } "Get-NetAdapterAdvancedProperty $($nic.Name)"
    $wmi = $wmiConfigs | Where-Object { $_.InterfaceIndex -eq $idx } | Select-Object -First 1
    $entry = [ordered]@{
        InterfaceIndex = $idx
        InterfaceGuid = [string]$nic.InterfaceGuid
        Name = [string]$nic.Name
        InterfaceDescription = [string]$nic.InterfaceDescription
        MacAddress = $key
        RawMacAddress = [string]$nic.MacAddress
        Status = [string]$nic.Status
        LinkSpeed = [string]$nic.LinkSpeed
        HardwareInterface = $nic.HardwareInterface
        PhysicalMediaType = [string]$nic.PhysicalMediaType
        VlanId = $nic.VlanID
        IPInterfaces = @(foreach ($ip in $ipIf) { [ordered]@{
            AddressFamily = [string]$ip.AddressFamily
            Dhcp = [string]$ip.Dhcp
            ConnectionState = [string]$ip.ConnectionState
            InterfaceMetric = $ip.InterfaceMetric
            AutomaticMetric = [string]$ip.AutomaticMetric
            NlMtu = $ip.NlMtu
            RouterDiscovery = [string]$ip.RouterDiscovery
            Forwarding = [string]$ip.Forwarding
            Advertising = [string]$ip.Advertising
            WeakHostSend = [string]$ip.WeakHostSend
            WeakHostReceive = [string]$ip.WeakHostReceive
        }})
        IPAddresses = @(foreach ($ip in $ips) { [ordered]@{
            AddressFamily = [string]$ip.AddressFamily
            IPAddress = [string]$ip.IPAddress
            PrefixLength = $ip.PrefixLength
            PrefixOrigin = [string]$ip.PrefixOrigin
            SuffixOrigin = [string]$ip.SuffixOrigin
            AddressState = [string]$ip.AddressState
            Type = [string]$ip.Type
            SkipAsSource = $ip.SkipAsSource
            ValidLifetime = [string]$ip.ValidLifetime
            PreferredLifetime = [string]$ip.PreferredLifetime
            PolicyStore = [string]$ip.PolicyStore
        }})
        Routes = @(foreach ($r in $routes) { [ordered]@{
            AddressFamily = [string]$r.AddressFamily
            DestinationPrefix = [string]$r.DestinationPrefix
            NextHop = [string]$r.NextHop
            RouteMetric = $r.RouteMetric
            Protocol = [string]$r.Protocol
            PolicyStore = [string]$r.PolicyStore
            Publish = [string]$r.Publish
            ValidLifetime = [string]$r.ValidLifetime
        }})
        DnsServers = @(foreach ($d in $dnsServers) { [ordered]@{
            AddressFamily = [string]$d.AddressFamily
            ServerAddresses = @($d.ServerAddresses)
        }})
        DnsClient = @(foreach ($d in $dnsClient) { [ordered]@{
            ConnectionSpecificSuffix = [string]$d.ConnectionSpecificSuffix
            RegisterThisConnectionsAddress = $d.RegisterThisConnectionsAddress
            UseSuffixWhenRegistering = $d.UseSuffixWhenRegistering
        }})
        AdvancedProperties = @(foreach ($a in $advanced) { [ordered]@{
            DisplayName = [string]$a.DisplayName
            DisplayValue = [string]$a.DisplayValue
            RegistryKeyword = [string]$a.RegistryKeyword
            RegistryValue = @($a.RegistryValue)
        }})
        AdapterBindings = @(foreach ($b in $bindings) { [ordered]@{
            ComponentId = [string]$b.ComponentID
            DisplayName = [string]$b.DisplayName
            Enabled = [bool]$b.Enabled
        }})
        Wins = if ($wmi) { [ordered]@{
            WINSEnableLMHostsLookup = $wmi.WINSEnableLMHostsLookup
            WINSPrimaryServer = $wmi.WINSPrimaryServer
            WINSSecondaryServer = $wmi.WINSSecondaryServer
            TcpipNetbiosOptions = $wmi.TcpipNetbiosOptions
            DHCPEnabled = $wmi.DHCPEnabled
            DHCPServer = $wmi.DHCPServer
            DHCPLeaseObtained = [string]$wmi.DHCPLeaseObtained
            DHCPLeaseExpires = [string]$wmi.DHCPLeaseExpires
            DHCPLeaseObtainedUtc = LeaseUtc $wmi.DHCPLeaseObtained
            DHCPLeaseExpiresUtc = LeaseUtc $wmi.DHCPLeaseExpires
            IPAddress = @($wmi.IPAddress | Where-Object { $null -ne $_ })
        }} else { $null }
    }
    if ($key) {
        if (-not $byMac.ContainsKey($key)) { $byMac[$key] = @() }
        $byMac[$key] = @($byMac[$key]) + @($entry)
    } else { $withoutMac += ,$entry }
}
$globalDns = Optional { Get-DnsClientGlobalSetting } 'Get-DnsClientGlobalSetting'
$globalRoutes = Optional { Get-NetRoute -PolicyStore PersistentStore } 'Persistent routes'
$result = [ordered]@{
    SchemaVersion = 1
    CapturedAtUtc = [DateTime]::UtcNow.ToString('o')
    ComputerName = $env:COMPUTERNAME
    OsVersion = [Environment]::OSVersion.Version.ToString()
    NetworkAdaptersByMac = $byMac
    NetworkAdaptersWithoutMac = @($withoutMac)
    GlobalDns = @(foreach ($g in $globalDns) { [ordered]@{
        SuffixSearchList = @($g.SuffixSearchList)
        UseDevolution = $g.UseDevolution
        DevolutionLevel = $g.DevolutionLevel
    }})
    PersistentRoutes = @(foreach ($r in $globalRoutes) { [ordered]@{
        InterfaceIndex = $r.InterfaceIndex
        DestinationPrefix = [string]$r.DestinationPrefix
        NextHop = [string]$r.NextHop
        RouteMetric = $r.RouteMetric
        PolicyStore = [string]$r.PolicyStore
    }})
    Warnings = @($warnings.ToArray())
}
$result | ConvertTo-Json -Depth 14 -Compress

        } }
        'Capture-Storage.ps1' { return {
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
function DiskKey($disk) {
    $style = [string]$disk.PartitionStyle
    if ($style -eq 'GPT' -and -not [string]::IsNullOrWhiteSpace([string]$disk.Guid)) {
        return 'GPT:' + ([string]$disk.Guid).Trim('{}').ToUpperInvariant()
    }
    if ($style -eq 'MBR' -and [uint32]$disk.Signature -ne 0) {
        return 'MBR:' + ([uint32]$disk.Signature).ToString('X8')
    }
    return $null
}
function MountPaths($partition) {
    @($partition.AccessPaths | Where-Object {
        $_ -and $_ -match '^[A-Za-z]:\\.+\\$' -and $_ -notmatch '^[A-Za-z]:\\$'
    } | Sort-Object -Unique)
}
try {
    $disks = @(Get-Disk -ErrorAction Stop)
    if ($disks.Count -eq 0) { throw 'No Windows disks found.' }
    $seenIdentities = @{}
    $uninitialized = New-Object 'System.Collections.Generic.List[object]'
    $entries = @(
        foreach ($disk in $disks) {
            # RAW disks have no durable GPT/MBR identity or partitions to
            # reconcile. Preserve them in the capture as diagnostics only.
            # Never match by disk number or size, initialize, or online them.
            if ([string]$disk.PartitionStyle -eq 'RAW' -and -not $disk.IsBoot -and -not $disk.IsSystem) {
                $uninitialized.Add([pscustomobject][ordered]@{
                    SourceNumber=[int]$disk.Number; PartitionStyle='RAW'; Size=[string]$disk.Size
                    WasOffline=[bool]$disk.IsOffline; WasReadOnly=[bool]$disk.IsReadOnly
                })
                continue
            }
            $key = DiskKey $disk
            if (-not $key) { throw "Disk $($disk.Number) has no stable GPT GUID or MBR signature. Storage capture cannot safely match it after migration." }
            # Compare actual disk identity STRINGS while enumerating Get-Disk.
            # Group-Object Identity on an [ordered] dictionary may group by
            # an absent object property, falsely declaring every disk equal.
            # A hash lookup explicitly keyed by the GPT GUID/MBR signature
            # avoids both that false positive and any collision ambiguity.
            if ($seenIdentities.ContainsKey($key)) {
                throw "Duplicate GPT/MBR disk identity $key on source disks $($seenIdentities[$key]) and $($disk.Number). Cannot reconcile safely."
            }
            $seenIdentities[$key] = [int]$disk.Number
            [pscustomobject][ordered]@{
                Identity = $key
                SourceNumber = [int]$disk.Number
                PartitionStyle = [string]$disk.PartitionStyle
                UniqueIdForDiagnostics = [string]$disk.UniqueId
                BusType = [string]$disk.BusType
                Size = [string]$disk.Size
                WasOffline = [bool]$disk.IsOffline
                WasReadOnly = [bool]$disk.IsReadOnly
                WasBoot = [bool]$disk.IsBoot
                WasSystem = [bool]$disk.IsSystem
                Partitions = @(
                    foreach ($p in @(Get-Partition -DiskNumber $disk.Number -ErrorAction Stop)) {
                        [ordered]@{
                            Offset = [string]$p.Offset
                            Size = [string]$p.Size
                            Guid = [string]$p.Guid
                            Type = [string]$p.Type
                            DriveLetter = if ($p.DriveLetter) { ([string]$p.DriveLetter).ToUpperInvariant() } else { $null }
                            MountPaths = @(MountPaths $p)
                        }
                    }
                )
            }
        }
    )
    if ($entries.Count -eq 0) { throw 'No initialized Windows disk with a stable identity found.' }
    $letters = @($entries | ForEach-Object { $_.Partitions } | Where-Object { $_.DriveLetter } | ForEach-Object { $_.DriveLetter })
    if (@($letters | Group-Object | Where-Object Count -gt 1).Count -gt 0) {
        throw 'Duplicate source partition drive letters detected.'
    }
    $optical = @(Get-CimInstance Win32_CDROMDrive -ErrorAction Stop | ForEach-Object {
        [ordered]@{ DeviceId = [string]$_.DeviceID; DriveLetter = if ($_.Drive -match '^([A-Za-z]):') { $Matches[1].ToUpperInvariant() } else { $null } }
    })
    [ordered]@{
        Success = $true
        SchemaVersion = 1
        CapturedAtUtc = [DateTime]::UtcNow.ToString('o')
        ComputerName = $env:COMPUTERNAME
        Disks = $entries
        UninitializedDisks = @($uninitialized.ToArray())
        CdDvdDrives = $optical
        Message = "Captured $($entries.Count) identifiable disk(s) and $($optical.Count) optical drive(s); $($uninitialized.Count) uninitialized disk(s) recorded but excluded from reconciliation."
    } | ConvertTo-Json -Depth 14 -Compress
} catch {
    [ordered]@{ Success = $false; SchemaVersion = 1; Message = [string]$_.Exception.Message } | ConvertTo-Json -Compress
    exit 1
}

        } }
        'Restore-Network.ps1' { return {
#requires -version 4.0
<#
.SYNOPSIS
  Restore portable Windows network settings captured by BareProx.GuestPrep.
.DESCRIPTION
  Reads schema v1 network.json. Matches source adapters to destination adapters
  by MAC address, or using explicit SourceMac -> DestinationMac mapping JSON.
  Default mode is read-only. -Apply makes changes; -ReplaceExistingIPv4 is
  needed if a destination adapter already has a different non-APIPA IPv4 address.
  Restores portable IPv4 settings, IPv6 protocol binding state and per-adapter
  DNS suffix/registration policy. Hardware-specific VMware driver properties
  are recorded but never applied to the destination VirtIO NIC.
  Protocol binding changes can restart adapters and interrupt connectivity.
  Designed for Windows Server 2016/2019/2022/2025 with NetTCPIP/NetAdapter modules.
  WARNING: Applying settings can disconnect RDP/guest-agent network access.
.EXAMPLE
  .\Restore-BareProxNetwork.ps1 -NetworkJson C:\test\network.json
.EXAMPLE
  .\Restore-BareProxNetwork.ps1 -NetworkJson C:\test\network.json -MappingJson C:\test\mac-mapping.json
.EXAMPLE
  .\Restore-BareProxNetwork.ps1 -NetworkJson C:\test\network.json -MappingJson C:\test\mac-mapping.json -Apply -Confirm:$false -OutputJson C:\test\network-restore-result.json
.NOTES
  Copyright (C) 2025-2026 Tobias Modig.
  SPDX-License-Identifier: AGPL-3.0-or-later
  Licensed under GNU Affero General Public License v3 or later.
  Distributed without warranty. See https://www.gnu.org/licenses/agpl-3.0.html
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory = $true)][string]$NetworkJson,
    [string]$MappingJson,
    [switch]$Apply,
    [switch]$ReplaceExistingIPv4,
    [string]$OutputJson
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Get-Prop($Object, [string]$Name, $Default = $null) {
    if ($null -eq $Object) { return $Default }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $Default }
    return $property.Value
}
function Normalize-Mac([string]$Mac) {
    if ([string]::IsNullOrWhiteSpace($Mac)) { return $null }
    $hex = $Mac -replace '[^0-9A-Fa-f]', ''
    if ($hex.Length -ne 12 -or $hex -notmatch '^[0-9a-fA-F]{12}$' -or $hex -eq '000000000000') { return $null }
    return ((0,2,4,6,8,10 | ForEach-Object { $hex.Substring($_, 2).ToUpperInvariant() }) -join ':')
}
function Write-JsonResult($Data) {
    $json = ConvertTo-Json -InputObject $Data -Depth 20
    Write-Output $json
    if ($OutputJson) {
        $path = [IO.Path]::GetFullPath($OutputJson)
        $dir = [IO.Path]::GetDirectoryName($path)
        if (-not [IO.Directory]::Exists($dir)) { [IO.Directory]::CreateDirectory($dir) | Out-Null }
        [IO.File]::WriteAllText($path, $json, (New-Object Text.UTF8Encoding($false)))
    }
}
function Get-IPv4Addresses($InterfaceIndex) {
    @(Get-NetIPAddress -InterfaceIndex $InterfaceIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
      Where-Object { $_.IPAddress -and $_.IPAddress -notlike '169.254.*' } |
      ForEach-Object { '{0}/{1}' -f $_.IPAddress,$_.PrefixLength })
}
# Do not treat a genuine Windows DHCP lease as an unrelated manual
# destination address. Inspect live PrefixOrigin rather than inferring
# assignment mode from an address or the source NIC's DHCP setting.
# Unknown/non-DHCP origins remain subject to the existing safety gate.
function Get-NonDhcpIPv4Addresses($InterfaceIndex) {
    @(Get-NetIPAddress -InterfaceIndex $InterfaceIndex -AddressFamily IPv4 -ErrorAction Stop |
      Where-Object {
          $_.IPAddress -and $_.IPAddress -notlike '169.254.*' -and
          [string]$_.PrefixOrigin -ne 'Dhcp'
      } |
      ForEach-Object { '{0}/{1}' -f $_.IPAddress,$_.PrefixLength })
}
function Get-TargetRoutes($InterfaceIndex) {
    @(Get-NetRoute -InterfaceIndex $InterfaceIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
      Where-Object { $_.DestinationPrefix -eq '0.0.0.0/0' -and $_.NextHop -and $_.NextHop -ne '0.0.0.0' })
}
function Get-TargetDns($InterfaceIndex) {
    $r = Get-DnsClientServerAddress -InterfaceIndex $InterfaceIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue
    return @($r | ForEach-Object { @($_.ServerAddresses) } | Where-Object { $_ })
}
function Test-IPv4Address([string]$Value) {
    $address = $null
    return ([Net.IPAddress]::TryParse($Value, [ref]$address) -and $address.AddressFamily -eq [Net.Sockets.AddressFamily]::InterNetwork)
}
function Get-CapturedBinding($Adapter, [string]$ComponentId, [string]$SourceMac) {
    $items = @((Get-Prop $Adapter 'AdapterBindings' @()) |
        Where-Object { [string](Get-Prop $_ 'ComponentId') -ieq $ComponentId })
    if ($items.Count -ne 1 -or (Get-Prop $items[0] 'Enabled') -isnot [bool]) {
        throw "Source $SourceMac has no unambiguous $ComponentId binding state; recapture network settings."
    }
    return [bool](Get-Prop $items[0] 'Enabled')
}
function Get-TargetBinding([string]$AdapterName, [string]$ComponentId) {
    $items = @(Get-NetAdapterBinding -Name $AdapterName -ComponentID $ComponentId -ErrorAction Stop)
    if ($items.Count -ne 1) {
        throw "Destination $AdapterName has no unambiguous $ComponentId binding."
    }
    return [bool]$items[0].Enabled
}
function Get-PortableBindings($Source, [string]$SourceMac, [string]$DestinationName) {
    # Keep protocol/driver-specific filters (including VMware and Hyper-V)
    # untouched. Only Windows inbox adapter checkboxes transfer by MAC.
    $portableIds = @('ms_msclient','ms_server','ms_pacer','ms_lldp','ms_lltdio','ms_rspndr')
    $captured = @(Get-Prop $Source 'AdapterBindings' @())
    $result = @()
    foreach ($id in $portableIds) {
        $source = @($captured | Where-Object { [string](Get-Prop $_ 'ComponentId') -ieq $id })
        if ($source.Count -eq 0) { continue }
        if ($source.Count -ne 1 -or (Get-Prop $source[0] 'Enabled') -isnot [bool]) {
            throw "Source $SourceMac has ambiguous $id adapter binding evidence."
        }
        $target = @(Get-NetAdapterBinding -Name $DestinationName -ComponentID $id -ErrorAction SilentlyContinue)
        if ($target.Count -ne 1) {
            # A missing Windows component is not installed merely to satisfy
            # migration. Leave it explicit in the restore result for review.
            $result += [pscustomobject]@{ ComponentId=$id; Enabled=[bool]$source[0].Enabled; Available=$false; CurrentEnabled=$null }
            continue
        }
        $result += [pscustomobject]@{ ComponentId=$id; Enabled=[bool]$source[0].Enabled; Available=$true; CurrentEnabled=[bool]$target[0].Enabled }
    }
    return $result
}
function Get-CapturedIpPolicy($Adapter, [string]$Family, [string]$SourceMac) {
    $items = @((Get-Prop $Adapter 'IPInterfaces' @()) |
        Where-Object { [string](Get-Prop $_ 'AddressFamily') -eq $Family })
    if ($items.Count -ne 1) { throw "Source $SourceMac has no unambiguous $Family IP interface." }
    $ip = $items[0]
    $dhcp = [string](Get-Prop $ip 'Dhcp')
    if ($dhcp -notin @('Enabled','Disabled')) { throw "Source $SourceMac has unknown $Family DHCP mode." }
    $mtu = Get-Prop $ip 'NlMtu'
    $minimum = if ($Family -eq 'IPv6') { 1280 } else { 576 }
    if ($null -eq $mtu -or [int]$mtu -lt $minimum -or [int]$mtu -gt 9000) {
        throw "Source $SourceMac has invalid $Family MTU."
    }
    $router = [string](Get-Prop $ip 'RouterDiscovery')
    if ($Family -eq 'IPv6' -and $router -notin @('Enabled','Disabled','ControlledByDHCP')) {
        throw "Source $SourceMac has unknown IPv6 router discovery mode."
    }
    $autoMetric = [string](Get-Prop $ip 'AutomaticMetric')
    if ($autoMetric -and $autoMetric -notin @('Enabled','Disabled')) { throw "Source $SourceMac has unknown $Family automatic metric mode." }
    $metric = Get-Prop $ip 'InterfaceMetric'
    if ($autoMetric -eq 'Disabled' -and ($null -eq $metric -or [int]$metric -lt 1 -or [int]$metric -gt 9999)) {
        throw "Source $SourceMac has invalid $Family interface metric."
    }
    return [pscustomobject]@{ Dhcp=$dhcp; RouterDiscovery=$router; Mtu=[int]$mtu; AutoMetric=$autoMetric; Metric=$metric }
}
function Test-IPv6Address([string]$Value, [bool]$AllowLinkLocal = $false, [bool]$AllowLoopback = $false) {
    $ip = $null
    if ($Value.Contains('%') -or -not [Net.IPAddress]::TryParse($Value, [ref]$ip) -or
        $ip.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetworkV6 -or
        $ip.Equals([Net.IPAddress]::IPv6Any) -or
        ($ip.Equals([Net.IPAddress]::IPv6Loopback) -and -not $AllowLoopback) -or
        $ip.IsIPv6Multicast -or ($ip.IsIPv6LinkLocal -and -not $AllowLinkLocal)) { return $false }
    return $true
}
function Get-CapturedIPv6Addresses($Adapter, [string]$SourceMac) {
    $addresses = @()
    foreach ($row in @(Get-Prop $Adapter 'IPAddresses' @())) {
        if ([string](Get-Prop $row 'AddressFamily') -ne 'IPv6' -or
            [string](Get-Prop $row 'PrefixOrigin') -ne 'Manual') { continue }
        $address = [string](Get-Prop $row 'IPAddress')
        $prefix = Get-Prop $row 'PrefixLength'
        if (-not (Test-IPv6Address $address) -or $null -eq $prefix -or
            [int]$prefix -lt 1 -or [int]$prefix -gt 128) {
            throw "Source $SourceMac has a nonportable manual IPv6 address."
        }
        $addresses += ('{0}/{1}' -f $address, [int]$prefix)
    }
    if (@($addresses | Select-Object -Unique).Count -ne $addresses.Count) {
        throw "Source $SourceMac has duplicate manual IPv6 addresses."
    }
    return $addresses
}
function Get-TargetManualIPv6([int]$Index) {
    $addresses = @(Get-NetIPAddress -InterfaceIndex $Index -AddressFamily IPv6 -ErrorAction SilentlyContinue |
        Where-Object { $_.PrefixOrigin -eq 'Manual' -and (Test-IPv6Address ([string]$_.IPAddress)) } |
        ForEach-Object { '{0}/{1}' -f $_.IPAddress, $_.PrefixLength })
    return $addresses
}
function Get-CapturedIPv6Gateways($Adapter, [string]$SourceMac, [string]$RouterDiscovery) {
    # Router advertisements are not portable static routes. Only restore the
    # explicitly controlled gateway if source router discovery is disabled.
    if ($RouterDiscovery -ne 'Disabled') { return @() }
    $gateways = @()
    foreach ($route in @(Get-Prop $Adapter 'Routes' @())) {
        if ([string](Get-Prop $route 'AddressFamily') -ne 'IPv6' -or
            [string](Get-Prop $route 'DestinationPrefix') -ne '::/0') { continue }
        $gateway = [string](Get-Prop $route 'NextHop')
        if (-not (Test-IPv6Address $gateway $true)) { throw "Source $SourceMac has invalid IPv6 default gateway." }
        $gateways += $gateway
    }
    if (@($gateways | Select-Object -Unique).Count -gt 1) {
        throw "Source $SourceMac has multiple IPv6 default gateways; manual migration required."
    }
    return @($gateways | Select-Object -Unique)
}
function Get-CapturedIPv6Dns($Adapter, [string]$SourceMac) {
    $servers = @()
    foreach ($row in @(Get-Prop $Adapter 'DnsServers' @())) {
        if ([string](Get-Prop $row 'AddressFamily') -notin @('IPv6','23')) { continue }
        foreach ($address in @(Get-Prop $row 'ServerAddresses' @())) {
            if ($address -isnot [string] -or -not (Test-IPv6Address $address $true $true)) {
                throw "Source $SourceMac has a nonportable IPv6 DNS server."
            }
            $servers += $address
        }
    }
    if (@($servers | Select-Object -Unique).Count -ne $servers.Count) {
        throw "Source $SourceMac has repeated IPv6 DNS servers."
    }
    return $servers
}
function Get-CapturedDnsPolicy($Adapter, [string]$SourceMac) {
    $items = @(Get-Prop $Adapter 'DnsClient' @())
    if ($items.Count -ne 1) { throw "Source $SourceMac DNS client settings are missing or ambiguous." }
    $dns = $items[0]
    $register = Get-Prop $dns 'RegisterThisConnectionsAddress'
    $useSuffix = Get-Prop $dns 'UseSuffixWhenRegistering'
    $suffix = Get-Prop $dns 'ConnectionSpecificSuffix'
    if ($register -isnot [bool] -or $useSuffix -isnot [bool] -or
        $suffix -isnot [string] -or $suffix.Length -gt 253) {
        throw "Source $SourceMac DNS suffix/registration settings are incomplete."
    }
    if ($suffix.Length -gt 0) {
        foreach ($label in $suffix.TrimEnd('.').Split('.')) {
            if ($label.Length -lt 1 -or $label.Length -gt 63 -or
                $label -cnotmatch '^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$') {
                throw "Source $SourceMac has an invalid connection-specific DNS suffix."
            }
        }
    }
    return [pscustomobject]@{ Suffix=$suffix; Register=$register; UseSuffix=$useSuffix }
}

$result = [ordered]@{
    SchemaVersion = 1
    ComputerName = $env:COMPUTERNAME
    CapturedAtUtc = [DateTime]::UtcNow.ToString('o')
    Mode = $(if ($Apply) { 'Apply' } else { 'Preview' })
    NetworkJson = $NetworkJson
    MappingJson = $MappingJson
    Mappings = @()
    Actions = @()
    Warnings = @()
    Errors = @()
    Success = $false
    ChangesMade = $false
    Message = ''
}
try {
    if (-not (Test-Path -LiteralPath $NetworkJson -PathType Leaf)) { throw "Network JSON not found: $NetworkJson" }
    $capture = Get-Content -LiteralPath $NetworkJson -Raw -Encoding UTF8 | ConvertFrom-Json
    if ((Get-Prop $capture 'SchemaVersion') -ne 1) { throw 'Unsupported network.json schema version (expected 1).' }
    $sourceByMac = Get-Prop $capture 'NetworkAdaptersByMac'
    if ($null -eq $sourceByMac) { throw 'NetworkAdaptersByMac was not found in network.json.' }
    $sourceKeys = @($sourceByMac.PSObject.Properties.Name)
    if ($sourceKeys.Count -eq 0) { throw 'No source adapters with MAC addresses were captured.' }

    $mappings = @()
    if ($MappingJson) {
        if (-not (Test-Path -LiteralPath $MappingJson -PathType Leaf)) { throw "Mapping JSON not found: $MappingJson" }
        $rawMapping = Get-Content -LiteralPath $MappingJson -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($rawMapping -is [array]) { $mappings = @($rawMapping) }
        else {
            $property = Get-Prop $rawMapping 'NetworkMappings'
            if ($null -eq $property) { throw 'Mapping file must be an array or contain NetworkMappings array.' }
            $mappings = @($property)
        }
    } else {
        foreach ($mac in $sourceKeys) { $mappings += [pscustomobject]@{ SourceMac = $mac; DestinationMac = $mac } }
    }
    if ($mappings.Count -eq 0) { throw 'No MAC mappings found.' }
    $destinationAdapters = @(Get-NetAdapter -IncludeHidden -ErrorAction Stop)
    $resolved = @()
    $sourceSeen = @{}
    $destSeen = @{}

    foreach ($map in $mappings) {
        $sourceMac = Normalize-Mac ([string](Get-Prop $map 'SourceMac'))
        $destMac = Normalize-Mac ([string](Get-Prop $map 'DestinationMac'))
        if (-not $sourceMac -or -not $destMac) { throw 'Mapping has invalid SourceMac or DestinationMac.' }
        if ($sourceSeen.ContainsKey($sourceMac) -or $destSeen.ContainsKey($destMac)) { throw "Duplicate source/destination mapping involving $sourceMac -> $destMac." }
        $sourceSeen[$sourceMac] = $true; $destSeen[$destMac] = $true
        $sourceEntry = @($sourceKeys | Where-Object { (Normalize-Mac $_) -eq $sourceMac })
        if ($sourceEntry.Count -ne 1) { throw "Source MAC $sourceMac does not uniquely match the capture." }
        $source = @(Get-Prop $sourceByMac $sourceEntry[0])
        if ($source.Count -ne 1) { throw "Source MAC $sourceMac has $($source.Count) adapters; cannot select safely." }
        $target = @($destinationAdapters | Where-Object { (Normalize-Mac ([string]$_.MacAddress)) -eq $destMac })
        if ($target.Count -ne 1) { throw "Destination MAC $destMac matches $($target.Count) adapters; refusing to guess." }
        $nic = $target[0]
        $index = [int]$nic.ifIndex
        # An exact source/destination MAC pair, never adapter name or index,
        # determines the destination where these settings can be restored.
        if (-not (Get-CapturedBinding $source[0] 'ms_tcpip' $sourceMac)) {
            throw "Source $sourceMac has IPv4 disabled; this IPv4 restore workflow will not disable destination IPv4."
        }
        $ipv6Enabled = Get-CapturedBinding $source[0] 'ms_tcpip6' $sourceMac
        $currentIpv6Enabled = Get-TargetBinding ([string]$nic.Name) 'ms_tcpip6'
        $dnsPolicy = Get-CapturedDnsPolicy $source[0] $sourceMac
        $portableBindings = @(Get-PortableBindings $source[0] $sourceMac ([string]$nic.Name))
        $ipv4Policy = Get-CapturedIpPolicy $source[0] 'IPv4' $sourceMac
        $ipv6Policy = $null
        $ipv6Addresses = @()
        $ipv6Gateways = @()
        $ipv6DnsServers = @()
        $currentIpv6Addresses = @()
        if ($ipv6Enabled) {
            $ipv6Policy = Get-CapturedIpPolicy $source[0] 'IPv6' $sourceMac
            $ipv6Addresses = @(Get-CapturedIPv6Addresses $source[0] $sourceMac)
            $ipv6Gateways = @(Get-CapturedIPv6Gateways $source[0] $sourceMac $ipv6Policy.RouterDiscovery)
            $ipv6DnsServers = @(Get-CapturedIPv6Dns $source[0] $sourceMac)
            $currentIpv6Addresses = @(Get-TargetManualIPv6 $index)
        }
        $unwantedIpv6 = @($currentIpv6Addresses | Where-Object { $_ -notin $ipv6Addresses })
        if ($Apply -and $unwantedIpv6.Count -gt 0) {
            throw "Destination $($nic.Name) has unrelated manual IPv6 addresses: $($unwantedIpv6 -join ', '); restore will not delete them automatically."
        }
        $sourceIPv4 = @((Get-Prop $source[0] 'IPAddresses' @()) | Where-Object { (Get-Prop $_ 'AddressFamily') -eq 'IPv4' -and (Get-Prop $_ 'PrefixOrigin') -eq 'Manual' -and (Test-IPv4Address ([string](Get-Prop $_ 'IPAddress'))) } | ForEach-Object { '{0}/{1}' -f $_.IPAddress,$_.PrefixLength })
        if ($sourceIPv4.Count -ne (@($sourceIPv4 | Select-Object -Unique)).Count) { throw "Repeated IPv4 address for $sourceMac." }
        $ipInterface = @((Get-Prop $source[0] 'IPInterfaces' @()) | Where-Object { (Get-Prop $_ 'AddressFamily') -eq 'IPv4' })
        if ($ipInterface.Count -gt 1) { throw "Multiple source IPv4 interface records for $sourceMac." }
        $dhcp = $ipv4Policy.Dhcp
        $gatewayRecords = @((Get-Prop $source[0] 'Routes' @()) | Where-Object { (Get-Prop $_ 'AddressFamily') -eq 'IPv4' -and (Get-Prop $_ 'DestinationPrefix') -eq '0.0.0.0/0' -and (Test-IPv4Address ([string](Get-Prop $_ 'NextHop'))) })
        $gateways = @($gatewayRecords | ForEach-Object { [string]$_.NextHop } | Select-Object -Unique)
        if ($gateways.Count -gt 1) { throw "Multiple distinct default gateways for $sourceMac; manual handling required." }
        $dns = @((Get-Prop $source[0] 'DnsServers' @()) | Where-Object { [string](Get-Prop $_ 'AddressFamily') -in @('2','IPv4') } | ForEach-Object { @(Get-Prop $_ 'ServerAddresses' @()) } | Where-Object { Test-IPv4Address ([string]$_) } | Select-Object -Unique)
        $mtu = $null
        if ($ipInterface.Count -eq 1) { $mtu = Get-Prop $ipInterface[0] 'NlMtu' }
        if ($null -ne $mtu -and ([int]$mtu -lt 576 -or [int]$mtu -gt 9000)) { throw "Unreasonable IPv4 MTU for ${sourceMac}: $mtu" }
        $currentIPs = @(Get-IPv4Addresses $index)
        $targetDhcp = (Get-NetIPInterface -InterfaceIndex $index -AddressFamily IPv4 -ErrorAction Stop).Dhcp.ToString()
        # The source capture records only manually configured IPv4 addresses.
        # Ignore live destination DHCP leases for conflict detection; those
        # leases are managed by Windows when switching DHCP on/off.
        # Still protect every unrelated manual or unknown-origin address.
        $unwanted = @(Get-NonDhcpIPv4Addresses $index | Where-Object { $_ -notin $sourceIPv4 })
        if ($Apply -and $unwanted.Count -gt 0) {
            if ($dhcp -eq 'Enabled') {
                # The DHCP branch never removes static addresses. Do not let
                # -ReplaceExistingIPv4 bypass a conflict it cannot resolve.
                throw "Destination $($nic.Name) has unrelated non-DHCP IPv4 addresses: $($unwanted -join ', '); remove them manually with console access before restoring DHCP."
            }
            if (-not $ReplaceExistingIPv4) {
                throw "Destination $($nic.Name) has unrelated non-DHCP IPv4 addresses: $($unwanted -join ', '); use -ReplaceExistingIPv4 only with console access."
            }
        }
        $resolved += [pscustomobject]@{ SourceMac=$sourceMac; DestinationMac=$destMac; SourceName=[string](Get-Prop $source[0] 'Name'); DestinationName=$nic.Name; InterfaceIndex=$index; DHCP=$dhcp; CurrentDhcp=$targetDhcp; IPv4=$sourceIPv4; CurrentIPv4=$currentIPs; UnwantedIPv4=$unwanted; DefaultGateways=$gateways; DnsServers=$dns; Mtu=$mtu; IPv6Enabled=$ipv6Enabled; CurrentIPv6Enabled=$currentIpv6Enabled; IPv4AutoMetric=$ipv4Policy.AutoMetric; IPv4Metric=$ipv4Policy.Metric; IPv6Policy=$ipv6Policy; IPv6Addresses=$ipv6Addresses; IPv6Gateways=$ipv6Gateways; IPv6DnsServers=$ipv6DnsServers; PortableBindings=$portableBindings; DnsSuffix=$dnsPolicy.Suffix; DnsRegister=$dnsPolicy.Register; DnsUseSuffix=$dnsPolicy.UseSuffix }
    }
    $result.Mappings = @($resolved)
    if (-not $Apply) {
        $result.Success = $true
        $result.Message = 'Read-only preview completed. Use -Apply to make changes.'
        Write-JsonResult $result
        return
    }
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run PowerShell as Administrator to apply settings.' }
    foreach ($r in $resolved) {
        if (-not $PSCmdlet.ShouldProcess("$($r.DestinationName) [$($r.DestinationMac)]", 'Apply captured network configuration')) {
            $result.Warnings += "Skipped $($r.DestinationName) (confirmation declined/WhatIf)."
            continue
        }
        $idx = $r.InterfaceIndex
        $result.ChangesMade = $true
        if ($r.DHCP -eq 'Enabled') {
            if ($r.CurrentDhcp -ne 'Enabled') { Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv4 -Dhcp Enabled -ErrorAction Stop; $result.Actions += "Enabled IPv4 DHCP on $($r.DestinationName)" }
            Set-DnsClientServerAddress -InterfaceIndex $idx -ResetServerAddresses -ErrorAction Stop
            $result.Actions += "Restored automatic DNS on $($r.DestinationName)"
        } else {
            if ($r.CurrentDhcp -ne 'Disabled') { Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv4 -Dhcp Disabled -ErrorAction Stop; $result.Actions += "Disabled IPv4 DHCP on $($r.DestinationName)" }
            if ($ReplaceExistingIPv4) {
                foreach ($old in $r.UnwantedIPv4) {
                    $addr = $old.Split('/')[0]
                    Remove-NetIPAddress -InterfaceIndex $idx -IPAddress $addr -Confirm:$false -ErrorAction Stop
                    $result.Actions += "Removed previous IPv4 $old from $($r.DestinationName)"
                }
            }
            foreach ($addr in $r.IPv4) {
                if ($addr -notin @(Get-IPv4Addresses $idx)) {
                    $parts = $addr.Split('/')
                    New-NetIPAddress -InterfaceIndex $idx -IPAddress $parts[0] -PrefixLength ([int]$parts[1]) -ErrorAction Stop | Out-Null
                    $result.Actions += "Added IPv4 $addr on $($r.DestinationName)"
                }
            }
            $routes = @(Get-TargetRoutes $idx)
            foreach ($route in $routes) {
                if ($route.NextHop -notin $r.DefaultGateways) { Remove-NetRoute -InterfaceIndex $idx -DestinationPrefix '0.0.0.0/0' -NextHop $route.NextHop -Confirm:$false -ErrorAction Stop; $result.Actions += "Removed old default gateway $($route.NextHop)" }
            }
            foreach ($gateway in $r.DefaultGateways) {
                if (@(Get-TargetRoutes $idx | Where-Object { $_.NextHop -eq $gateway }).Count -eq 0) { New-NetRoute -InterfaceIndex $idx -DestinationPrefix '0.0.0.0/0' -NextHop $gateway -ErrorAction Stop | Out-Null; $result.Actions += "Added default gateway $gateway on $($r.DestinationName)" }
            }
            if ($r.DnsServers.Count -gt 0) { Set-DnsClientServerAddress -InterfaceIndex $idx -ServerAddresses $r.DnsServers -ErrorAction Stop; $result.Actions += "Set IPv4 DNS on $($r.DestinationName): $($r.DnsServers -join ', ')" }
            else { $result.Warnings += "No explicit IPv4 DNS captured for $($r.DestinationName); existing DNS settings left unchanged." }
        }
        if ($null -ne $r.Mtu) {
            $actualMtu = [int](Get-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv4 -ErrorAction Stop).NlMtu
            if ($actualMtu -ne [int]$r.Mtu) { Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv4 -NlMtuBytes ([int]$r.Mtu) -ErrorAction Stop; $result.Actions += "Set IPv4 MTU $($r.Mtu) on $($r.DestinationName)" }
        }
        if ($r.DnsSuffix) {
            Set-DnsClient -InterfaceIndex $idx -ConnectionSpecificSuffix $r.DnsSuffix -RegisterThisConnectionsAddress ([bool]$r.DnsRegister) -UseSuffixWhenRegistering ([bool]$r.DnsUseSuffix) -ErrorAction Stop
        } else {
            Set-DnsClient -InterfaceIndex $idx -ResetConnectionSpecificSuffix -RegisterThisConnectionsAddress ([bool]$r.DnsRegister) -UseSuffixWhenRegistering ([bool]$r.DnsUseSuffix) -ErrorAction Stop
        }
        $result.Actions += "Restored DNS suffix and registration policy on $($r.DestinationName)"
        if ((Get-TargetBinding ([string]$r.DestinationName) 'ms_tcpip6') -ne [bool]$r.IPv6Enabled) {
            # Microsoft documents that binding changes can restart this NIC;
            # run inside the target guest only, after core IPv4 configuration.
            Set-NetAdapterBinding -Name $r.DestinationName -ComponentID ms_tcpip6 -Enabled ([bool]$r.IPv6Enabled) -Confirm:$false -ErrorAction Stop
            $result.Actions += "Set IPv6 binding to $($r.IPv6Enabled) on $($r.DestinationName)"
        }
        if ((Get-TargetBinding ([string]$r.DestinationName) 'ms_tcpip6') -ne [bool]$r.IPv6Enabled) {
            throw "IPv6 binding state did not match the source on $($r.DestinationName)."
        }
        if ($r.IPv4AutoMetric -in @('Enabled','Disabled')) {
            $metricArgs = @{ InterfaceIndex=$idx; AddressFamily='IPv4'; AutomaticMetric=$r.IPv4AutoMetric; ErrorAction='Stop' }
            if ($r.IPv4AutoMetric -eq 'Disabled') { $metricArgs.InterfaceMetric = [uint32]$r.IPv4Metric }
            Set-NetIPInterface @metricArgs
            $result.Actions += "Restored IPv4 automatic/manual metric on $($r.DestinationName)"
        }
        if ($r.IPv6Enabled) {
            $v6 = $r.IPv6Policy
            # Binding changes can restart a NIC; require its IPv6 interface to
            # become available before configuring its saved TCP/IP behavior.
            $liveV6 = $null
            for ($attempt = 0; $attempt -lt 6; $attempt++) {
                $liveV6 = Get-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv6 -ErrorAction SilentlyContinue
                if ($null -ne $liveV6) { break }
                Start-Sleep -Milliseconds 500
            }
            if ($null -eq $liveV6) { throw "IPv6 interface did not become available after binding on $($r.DestinationName)." }
            if ([string]$liveV6.Dhcp -ne $v6.Dhcp) {
                Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv6 -Dhcp $v6.Dhcp -ErrorAction Stop
                $result.Actions += "Restored IPv6 DHCP mode on $($r.DestinationName)"
            }
            if ([string]$liveV6.RouterDiscovery -ne $v6.RouterDiscovery) {
                Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv6 -RouterDiscovery $v6.RouterDiscovery -ErrorAction Stop
                $result.Actions += "Restored IPv6 router discovery on $($r.DestinationName)"
            }
            $liveV6 = Get-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv6 -ErrorAction Stop
            if ([int]$liveV6.NlMtu -ne [int]$v6.Mtu) {
                Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv6 -NlMtuBytes ([uint32]$v6.Mtu) -ErrorAction Stop
                $result.Actions += "Restored IPv6 MTU $($v6.Mtu) on $($r.DestinationName)"
            }
            if ($v6.AutoMetric -in @('Enabled','Disabled')) {
                $metricArgs = @{ InterfaceIndex=$idx; AddressFamily='IPv6'; AutomaticMetric=$v6.AutoMetric; ErrorAction='Stop' }
                if ($v6.AutoMetric -eq 'Disabled') { $metricArgs.InterfaceMetric = [uint32]$v6.Metric }
                Set-NetIPInterface @metricArgs
                $result.Actions += "Restored IPv6 automatic/manual metric on $($r.DestinationName)"
            }
            foreach ($address in @($r.IPv6Addresses)) {
                if ($address -notin @(Get-TargetManualIPv6 $idx)) {
                    $parts = $address.Split('/')
                    New-NetIPAddress -InterfaceIndex $idx -IPAddress $parts[0] -PrefixLength ([int]$parts[1]) -ErrorAction Stop | Out-Null
                    $result.Actions += "Restored manual IPv6 $address on $($r.DestinationName)"
                }
            }
            foreach ($gateway in @($r.IPv6Gateways)) {
                $currentGateways = @(Get-NetRoute -InterfaceIndex $idx -AddressFamily IPv6 -ErrorAction Stop |
                    Where-Object { $_.DestinationPrefix -eq '::/0' } | ForEach-Object { $_.NextHop })
                if ($gateway -notin $currentGateways) {
                    if ($currentGateways.Count -gt 0) {
                        throw "Destination $($r.DestinationName) has a competing IPv6 default gateway; manual review required."
                    }
                    New-NetRoute -InterfaceIndex $idx -DestinationPrefix '::/0' -NextHop $gateway -ErrorAction Stop | Out-Null
                    $result.Actions += "Restored IPv6 default gateway $gateway on $($r.DestinationName)"
                }
            }
            # Setting DNS servers by interface can override DHCP-provided
            # settings. Only combine both static address families where IPv4
            # is already static; do not silently replace DHCPv4 DNS.
            if (@($r.IPv6DnsServers).Count -gt 0) {
                if ($r.DHCP -eq 'Disabled') {
                    $servers = @($r.DnsServers) + @($r.IPv6DnsServers)
                    Set-DnsClientServerAddress -InterfaceIndex $idx -ServerAddresses $servers -ErrorAction Stop
                    $result.Actions += "Restored IPv4/IPv6 DNS servers on $($r.DestinationName)"
                } else {
                    $actualV6Dns = @(Get-DnsClientServerAddress -InterfaceIndex $idx -AddressFamily IPv6 -ErrorAction Stop |
                        ForEach-Object { @($_.ServerAddresses) })
                    if ((@($actualV6Dns) -join '|') -ine (@($r.IPv6DnsServers) -join '|')) {
                        $result.Warnings += "IPv6 DNS on $($r.DestinationName) differs from the capture; DHCPv4 DNS was preserved rather than forcibly overridden."
                    }
                }
            }
        }
        # The source capture also records every adapter checkbox. Only
        # provider-neutral inbox Windows bindings are transferred, never
        # VMware-specific filters, physical NIC advanced settings or VLAN IDs.
        $enableIds = @($r.PortableBindings | Where-Object { $_.Available -and $_.Enabled -and -not $_.CurrentEnabled } | ForEach-Object { $_.ComponentId })
        $disableIds = @($r.PortableBindings | Where-Object { $_.Available -and -not $_.Enabled -and $_.CurrentEnabled } | ForEach-Object { $_.ComponentId })
        if ($enableIds.Count -gt 0) {
            Set-NetAdapterBinding -Name $r.DestinationName -ComponentID $enableIds -Enabled $true -Confirm:$false -ErrorAction Stop
            $result.Actions += "Enabled Windows adapter bindings $($enableIds -join ', ') on $($r.DestinationName)"
        }
        if ($disableIds.Count -gt 0) {
            Set-NetAdapterBinding -Name $r.DestinationName -ComponentID $disableIds -Enabled $false -Confirm:$false -ErrorAction Stop
            $result.Actions += "Disabled Windows adapter bindings $($disableIds -join ', ') on $($r.DestinationName)"
        }
        foreach ($binding in @($r.PortableBindings)) {
            if (-not $binding.Available) {
                $result.Warnings += "Windows binding $($binding.ComponentId) was present on source $($r.SourceName) but is absent from destination $($r.DestinationName); manual review required."
                continue
            }
            if ((Get-TargetBinding ([string]$r.DestinationName) ([string]$binding.ComponentId)) -ne [bool]$binding.Enabled) {
                throw "Portable Windows adapter binding $($binding.ComponentId) did not match the source on $($r.DestinationName)."
            }
        }
        # Changing other Windows bindings can toggle or restart dependent
        # protocols: recheck the IPv6 state after all checkbox mutations.
        if ((Get-TargetBinding ([string]$r.DestinationName) 'ms_tcpip6') -ne [bool]$r.IPv6Enabled) {
            throw "IPv6 binding changed during portable Windows binding restoration on $($r.DestinationName)."
        }
        $actualDns = @(Get-DnsClient -InterfaceIndex $idx -ErrorAction Stop)
        if ($actualDns.Count -ne 1 -or
            [string]$actualDns[0].ConnectionSpecificSuffix -ine [string]$r.DnsSuffix -or
            [bool]$actualDns[0].RegisterThisConnectionsAddress -ne [bool]$r.DnsRegister -or
            [bool]$actualDns[0].UseSuffixWhenRegistering -ne [bool]$r.DnsUseSuffix) {
            throw "DNS suffix or registration settings did not match the source on $($r.DestinationName)."
        }
    }
    $result.Success = $true
    $result.Message = 'Network apply operations completed. Validate connectivity, DNS and routes before cutover.'
    Write-JsonResult $result
} catch {
    $result.Errors += $_.Exception.Message
    $result.Message = 'Network restore failed. Some changes may already have been applied; inspect Actions and Errors.'
    Write-JsonResult $result
    exit 1
}

        } }
        'Restore-Storage.ps1' { return {
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
function DiskKey($disk) {
    $style = [string]$disk.PartitionStyle
    if ($style -eq 'GPT' -and -not [string]::IsNullOrWhiteSpace([string]$disk.Guid)) {
        return 'GPT:' + ([string]$disk.Guid).Trim('{}').ToUpperInvariant()
    }
    if ($style -eq 'MBR' -and [uint32]$disk.Signature -ne 0) {
        return 'MBR:' + ([uint32]$disk.Signature).ToString('X8')
    }
    return $null
}
function Partitions([int]$diskNumber) {
    @(Get-Partition -DiskNumber $diskNumber -ErrorAction Stop)
}
function MatchPartition($disk, $expected) {
    $found = @(Partitions $disk.Number | Where-Object {
        ([string]$_.Offset -eq [string]$expected.Offset) -and
        ([string]$_.Size -eq [string]$expected.Size) -and
        (-not $expected.Guid -or ([string]$_.Guid).Trim('{}') -ieq ([string]$expected.Guid).Trim('{}'))
    })
    if ($found.Count -ne 1) {
        throw "Disk $($disk.Number): cannot uniquely match source partition offset=$($expected.Offset) size=$($expected.Size)."
    }
    return $found[0]
}
function OpticalDrives { @(Get-CimInstance Win32_CDROMDrive -ErrorAction Stop) }
function CurrentOpticalLetter([string]$letter) {
    @(OpticalDrives | Where-Object { [string]$_.Drive -match ('^' + $letter + ':') })
}
function CurrentLetterOwner([string]$letter) {
    @((Get-Partition -ErrorAction Stop) | Where-Object { [string]$_.DriveLetter -ieq $letter })
}
function CurrentMountPaths($partition) {
    @($partition.AccessPaths | Where-Object { $_ } | ForEach-Object { ([string]$_).TrimEnd('\') })
}
function EnsureSafeMountPath([string]$path) {
    if ($path -notmatch '^[A-Za-z]:\\.+\\$' -or $path.StartsWith('\\')) {
        throw "Unsafe recorded mount point: $path"
    }
}
try {
    $sourceFile = $env:BAREPROX_STORAGE_CAPTURE_PATH
    if (-not $sourceFile -or -not (Test-Path -LiteralPath $sourceFile -PathType Leaf)) {
        throw 'Storage capture file is missing.'
    }
    $snapshot = Get-Content -LiteralPath $sourceFile -Raw -Encoding UTF8 | ConvertFrom-Json -ErrorAction Stop
    if ($snapshot.SchemaVersion -ne 1 -or $snapshot.Success -ne $true -or @($snapshot.Disks).Count -eq 0) {
        throw 'Storage capture is missing, incomplete or from an unsupported schema.'
    }
    if ($snapshot.ComputerName -ine $env:COMPUTERNAME) {
        throw "Storage capture belongs to $($snapshot.ComputerName), not $env:COMPUTERNAME."
    }
    $targetDisks = @(Get-Disk -ErrorAction Stop)
    $plannedDisks = @()
    $plannedPartitions = @()
    $expectedLetters = @{}
    $expectedMounts = @{}
    # Refuse repeated source disk identities BEFORE optical or disk writes.
    # Otherwise DisksVerified could count the same target disk twice.
    $seenSourceDiskIdentities = @{}
    foreach ($record in @($snapshot.Disks)) {
        if (-not $record.Identity -or [string]$record.Identity -notmatch '^(GPT:[0-9A-F-]+|MBR:[0-9A-F]{8})$') {
            throw 'Storage capture contains an unsafe disk identity.'
        }
        $sourceIdentity = ([string]$record.Identity).ToUpperInvariant()
        if ($seenSourceDiskIdentities.ContainsKey($sourceIdentity)) {
            throw "Storage capture repeats source disk identity $sourceIdentity; refusing duplicate reconciliation."
        }
        $seenSourceDiskIdentities[$sourceIdentity] = $true
        $matched = @($targetDisks | Where-Object { (DiskKey $_) -ieq [string]$record.Identity })
        if ($matched.Count -ne 1) { throw "Missing or ambiguous target disk: $($record.Identity)." }
        $disk = $matched[0]
        if ([string]$disk.PartitionStyle -ine [string]$record.PartitionStyle -or [string]$disk.Size -ne [string]$record.Size) {
            throw "Target disk layout changed: $($record.Identity)."
        }
        if ($record.WasOffline) {
            # Never bring an originally offline disk online. Do not force offline
            # an unexpectedly online disk either; that requires operator review.
            if (-not $disk.IsOffline) { throw "Previously offline disk $($record.Identity) is unexpectedly online; manual review required." }
        } elseif ($disk.IsReadOnly -and -not $record.WasReadOnly) {
            # Windows Server's OfflineShared SAN policy initially marks new
            # virtual SCSI disks BOTH offline and read-only. A disk that was
            # ONLINE and WRITABLE in the source capture may be brought online
            # by its unique GPT/MBR identity. Never clear IsReadOnly directly,
            # change the machine-wide SAN policy, or touch clustered disks.
            $policy = ''
            if ($disk.IsOffline) {
                $storageSetting = Get-StorageSetting -ErrorAction Stop
                $policy = [string]$storageSetting.NewDiskPolicy
            }
            if (-not $disk.IsOffline -or $policy -ne 'OfflineShared' -or
                [bool]$disk.IsClustered -or [bool]$disk.IsHighlyAvailable) {
                throw "Disk $($record.Identity) is unexpectedly read-only (destination offline=$([bool]$disk.IsOffline), SAN policy=$policy); not clearing a read-only guard."
            }
            # Other preflight checks still run before Set-Disk. This allows
            # only the SAN-offline state to proceed to an identity-checked
            # online operation, not a general read-only override.
        }
        $plannedDisks += [pscustomobject]@{ Record = $record; Disk = $disk }
        foreach ($saved in @($record.Partitions)) {
            $part = MatchPartition $disk $saved
            $entry = [pscustomobject]@{ Disk = $disk; Partition = $part; Record = $saved; WasOffline = [bool]$record.WasOffline }
            $plannedPartitions += $entry
            if ($saved.DriveLetter) {
                $letter = ([string]$saved.DriveLetter).ToUpperInvariant()
                if ($letter -notmatch '^[A-Z]$' -or $expectedLetters.ContainsKey($letter)) {
                    throw "Invalid or duplicated source disk drive letter: $letter."
                }
                $expectedLetters[$letter] = $entry
            }
            foreach ($path in @($saved.MountPaths)) {
                EnsureSafeMountPath ([string]$path)
                $normalized = ([string]$path).TrimEnd('\').ToUpperInvariant()
                if ($expectedMounts.ContainsKey($normalized)) { throw "Duplicate recorded mount path: $path." }
                $expectedMounts[$normalized] = $entry
            }
        }
    }
    if (@($targetDisks | Group-Object { DiskKey $_ } | Where-Object { $_.Name -and $_.Count -gt 1 }).Count -gt 0) {
        throw 'Destination contains duplicate disk identities; refusing to reconcile.'
    }
    # Preflight ALL disk-letter and mount collisions before making a change.
    $opticalToMove = @()
    foreach ($letter in @($expectedLetters.Keys)) {
        $intended = $expectedLetters[$letter]
        if ($intended.WasOffline) { continue }
        $owners = @(CurrentLetterOwner $letter)
        if ($owners.Count -gt 1) { throw "Multiple partitions already claim drive $letter." }
        if ($owners.Count -eq 1) {
            $owner = $owners[0]
            if ($owner.DiskNumber -ne $intended.Disk.Number -or
                [string]$owner.Offset -ne [string]$intended.Partition.Offset) {
                throw "Drive $letter is owned by another disk partition; will not steal it."
            }
            continue
        }
        $optical = @(CurrentOpticalLetter $letter)
        if ($optical.Count -gt 1) { throw "Multiple optical devices claim drive $letter." }
        if ($optical.Count -eq 1) {
            # Preserve the original data drive letter. Relocate any conflicting
            # CD/DVD to the first free drive letter before restoring the disk.
            $opticalToMove += $letter
            continue
        }
        if (@(Get-CimInstance Win32_Volume -Filter ("DriveLetter='" + $letter + ":'") -ErrorAction Stop).Count -gt 0 -or
            (Test-Path -LiteralPath ($letter + ':\'))) {
            throw "Drive $letter is occupied by an unrecognized volume or path."
        }
    }
    foreach ($path in @($expectedMounts.Keys)) {
        $intended = $expectedMounts[$path]
        if ($intended.WasOffline) { continue }
        $owners = @((Get-Partition -ErrorAction Stop) | Where-Object {
            @((CurrentMountPaths $_) | Where-Object { $_ -ieq $path }).Count -gt 0
        })
        if ($owners.Count -gt 1 -or ($owners.Count -eq 1 -and
            ($owners[0].DiskNumber -ne $intended.Disk.Number -or [string]$owners[0].Offset -ne [string]$intended.Partition.Offset))) {
            throw "Mount point $path belongs to another disk; refusing to steal it."
        }
        if ($owners.Count -eq 0 -and (Test-Path -LiteralPath $path)) {
            if (-not (Test-Path -LiteralPath $path -PathType Container)) { throw "Mount path $path is not a directory." }
            if (@(Get-ChildItem -LiteralPath $path -Force -ErrorAction Stop).Count -gt 0) {
                throw "Mount path $path is not empty; refusing to mount over data."
            }
        }
    }
    # Build an occupied-letter set including letters reserved by the source
    # data volume layout (even currently offline disks). Never choose C:
    # or the legacy floppy drive letters A:/B: for a relocated CD/DVD.
    $occupied = New-Object 'System.Collections.Generic.HashSet[string]' -ArgumentList ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($letter in @($expectedLetters.Keys)) { [void]$occupied.Add([string]$letter) }
    foreach ($mount in @($expectedMounts.Keys)) {
        if ($mount -match '^([A-Z]):\\') { [void]$occupied.Add($Matches[1]) }
    }
    foreach ($partition in @(Get-Partition -ErrorAction Stop)) {
        if ($partition.DriveLetter) { [void]$occupied.Add([string]$partition.DriveLetter) }
    }
    foreach ($volume in @(Get-CimInstance Win32_Volume -ErrorAction Stop)) {
        if ([string]$volume.DriveLetter -match '^([A-Z]):') { [void]$occupied.Add($Matches[1]) }
    }
    foreach ($logical in @(Get-CimInstance Win32_LogicalDisk -ErrorAction Stop)) {
        if ([string]$logical.DeviceID -match '^([A-Z]):') { [void]$occupied.Add($Matches[1]) }
    }
    foreach ($optical in @(OpticalDrives)) {
        if ([string]$optical.Drive -match '^([A-Z]):') { [void]$occupied.Add($Matches[1]) }
    }
    foreach ($drive in @([IO.DriveInfo]::GetDrives())) {
        if ([string]$drive.Name -match '^([A-Z]):') { [void]$occupied.Add($Matches[1]) }
    }
    foreach ($drive in @(Get-PSDrive -PSProvider FileSystem -ErrorAction Stop)) {
        if ([string]$drive.Name -match '^[A-Z]$') { [void]$occupied.Add([string]$drive.Name) }
    }
    # Resolve the complete set before any mutation. Multiple optical drives
    # receive distinct free letters, in original-letter order.
    $opticalMoves = @(
        foreach ($letter in @($opticalToMove | Sort-Object -Unique)) {
            $optical = @(CurrentOpticalLetter $letter)
            $volumes = @(Get-CimInstance Win32_Volume -Filter ("DriveLetter='" + $letter + ":'") -ErrorAction Stop)
            if ($optical.Count -ne 1 -or $volumes.Count -ne 1 -or [int]$volumes[0].DriveType -ne 5) {
                throw "Cannot uniquely identify optical drive $letter for relocation."
            }
            $free = $null
            foreach ($number in 68..90) {
                $candidate = [string][char]$number
                if (-not $occupied.Contains($candidate) -and
                    -not (Test-Path -LiteralPath ($candidate + ':\'))) {
                    $free = $candidate
                    break
                }
            }
            if (-not $free) { throw "No free letter D: to Z: for CD/DVD currently at $letter. Data letter cannot be restored safely." }
            [void]$occupied.Add($free)
            [pscustomobject]@{
                From = $letter
                To = $free
                VolumeDeviceId = [string]$volumes[0].DeviceID
                OpticalDeviceId = [string]$optical[0].DeviceID
            }
        }
    )
    $result = [ordered]@{ Success = $true; SchemaVersion = 1; Applied = $env:BAREPROX_STORAGE_APPLY -eq '1';
        DisksVerified = 0; DisksOnlined = 0; SanPolicyDisksOnlined = 0; SanPolicyReadOnlyCleared = 0;
        UninitializedDisksExcluded = @($snapshot.UninitializedDisks | Where-Object { $null -ne $_ }).Count;
        LettersRestored = 0; MountPathsRestored = 0;
        OpticalConflictsCleared = 0; OpticalDriveMoves = @(); OpticalMovePlan = @(
            foreach ($move in $opticalMoves) { [ordered]@{ From = $move.From; To = $move.To } }
        ); OpticalDrivesBefore = @($snapshot.CdDvdDrives).Count;
        OpticalDrivesAfter = @(OpticalDrives).Count; Message = '' }
    if ($result.Applied) {
        foreach ($move in $opticalMoves) {
            $volumes = @(Get-CimInstance Win32_Volume -Filter ("DriveLetter='" + $move.From + ":'") -ErrorAction Stop)
            $optical = @(CurrentOpticalLetter $move.From)
            if ($volumes.Count -ne 1 -or [int]$volumes[0].DriveType -ne 5 -or
                [string]$volumes[0].DeviceID -ine $move.VolumeDeviceId -or
                $optical.Count -ne 1 -or [string]$optical[0].DeviceID -ine $move.OpticalDeviceId) {
                throw "Optical drive $($move.From) identity changed after preflight."
            }
            # Recheck destination immediately before changing an optical letter.
            # Only the identified optical volume may be changed.
            if (@(CurrentLetterOwner $move.To).Count -gt 0 -or
                @(CurrentOpticalLetter $move.To).Count -gt 0 -or
                @(Get-CimInstance Win32_Volume -Filter ("DriveLetter='" + $move.To + ":'") -ErrorAction Stop).Count -gt 0 -or
                @(Get-CimInstance Win32_LogicalDisk -Filter ("DeviceID='" + $move.To + ":'") -ErrorAction Stop).Count -gt 0 -or
                @([IO.DriveInfo]::GetDrives() | Where-Object { $_.Name -match ('^' + $move.To + ':') }).Count -gt 0 -or
                (Test-Path -LiteralPath ($move.To + ':\'))) {
                throw "Optical replacement letter $($move.To) became occupied."
            }
            # Win32_Volume.DriveLetter is writable. Change directly to the first
            # free letter, leaving the CD/DVD device accessible afterward.
            $volumes[0] | Set-CimInstance -Property @{ DriveLetter = ($move.To + ':') } -ErrorAction Stop
            $confirmed = $false
            for ($attempt = 0; $attempt -lt 6; $attempt++) {
                $oldOptical = @(CurrentOpticalLetter $move.From)
                $newOptical = @(CurrentOpticalLetter $move.To)
                $newVolume = @(Get-CimInstance Win32_Volume -Filter ("DriveLetter='" + $move.To + ":'") -ErrorAction Stop)
                if ($oldOptical.Count -eq 0 -and $newOptical.Count -eq 1 -and
                    [string]$newOptical[0].DeviceID -ieq $move.OpticalDeviceId -and
                    $newVolume.Count -eq 1 -and [int]$newVolume[0].DriveType -eq 5 -and
                    [string]$newVolume[0].DeviceID -ieq $move.VolumeDeviceId) {
                    $confirmed = $true
                    break
                }
                Start-Sleep -Milliseconds 500
            }
            if (-not $confirmed) {
                throw "CD/DVD drive $($move.From): -> $($move.To): was changed but not verified; manual review required."
            }
            $result.OpticalConflictsCleared++
            $result.OpticalDriveMoves += [ordered]@{ From = $move.From; To = $move.To }
        }
        # Each independent disk gets its own online attempt. A protected
        # disk must not prevent a different, fully validated data disk from
        # coming online. Any unresolved issue still makes storage verification
        # fail, and drive letters are NOT reassigned after a partial failure.
        $diskOnlineErrors = (New-Object 'System.Collections.Generic.List[string]')
        foreach ($entry in $plannedDisks) {
            if (-not $entry.Record.WasOffline -and $entry.Disk.IsOffline) {
                try {
                    # Disk numbers can change: verify the frozen GUID/signature,
                    # layout, and size immediately before EACH operation.
                    $current = Get-Disk -Number $entry.Disk.Number -ErrorAction Stop
                    if ((DiskKey $current) -ine [string]$entry.Record.Identity -or
                        [string]$current.PartitionStyle -ine [string]$entry.Record.PartitionStyle -or
                        [string]$current.Size -ne [string]$entry.Record.Size) {
                        throw "Source disk identity/layout changed before online."
                    }
                    if ([bool]$current.IsClustered -or [bool]$current.IsHighlyAvailable) {
                        throw 'Clustered or highly available disk; refusing automatic online.'
                    }
                    $sanPolicyDisk = $current.IsOffline -and $current.IsReadOnly
                    if ($sanPolicyDisk) {
                        if ([bool]$entry.Record.WasOffline -or [bool]$entry.Record.WasReadOnly -or
                            [bool]$entry.Record.WasBoot -or [bool]$entry.Record.WasSystem -or
                            [bool]$current.IsBoot -or [bool]$current.IsSystem) {
                            throw 'Source/system disk was offline, read-only, boot or system; refusing SAN-policy repair.'
                        }
                        if ([string]$current.BusType -notin @('SCSI','SAS')) {
                            throw 'OfflineShared read-only correction requires a virtual SCSI/SAS disk; manual review required.'
                        }
                        if ([string](Get-StorageSetting -ErrorAction Stop).NewDiskPolicy -ne 'OfflineShared') {
                            throw 'Disk is offline and read-only outside OfflineShared policy; manual review required.'
                        }
                    }
                    if ($current.IsOffline) {
                        Set-Disk -Number $current.Number -IsOffline $false -ErrorAction Stop
                        $afterOnline = Get-Disk -Number $current.Number -ErrorAction Stop
                        if ((DiskKey $afterOnline) -ine [string]$entry.Record.Identity -or
                            [string]$afterOnline.PartitionStyle -ine [string]$entry.Record.PartitionStyle -or
                            [string]$afterOnline.Size -ne [string]$entry.Record.Size -or
                            $afterOnline.IsOffline -or
                            [bool]$afterOnline.IsClustered -or [bool]$afterOnline.IsHighlyAvailable) {
                            throw 'Disk did not come online with its original non-clustered identity.'
                        }
                        if ($afterOnline.IsReadOnly -and -not $entry.Record.WasReadOnly) {
                            # Windows OfflineShared can keep the readonly
                            # attribute even AFTER the online transition.
                            # Explicitly clear it ONLY for a disk that was
                            # captured online/writable, matched uniquely in
                            # the full preflight, and was initially offline
                            # AND read-only under that exact SAN policy.
                            # Never clear a disk that was already online
                            # readonly, originally readonly, clustered, or
                            # whose identity/size changed.
                            if (-not $sanPolicyDisk -or
                                [string](Get-StorageSetting -ErrorAction Stop).NewDiskPolicy -ne 'OfflineShared') {
                                throw 'Unexpected read-only disk; no safe SAN-policy proof to clear it.'
                            }
                            Set-Disk -Number $afterOnline.Number -IsReadOnly $false -ErrorAction Stop
                            $afterOnline = Get-Disk -Number $current.Number -ErrorAction Stop
                            if ((DiskKey $afterOnline) -ine [string]$entry.Record.Identity -or
                                [string]$afterOnline.PartitionStyle -ine [string]$entry.Record.PartitionStyle -or
                                [string]$afterOnline.Size -ne [string]$entry.Record.Size -or
                                $afterOnline.IsOffline -or $afterOnline.IsReadOnly -or
                                [bool]$afterOnline.IsClustered -or [bool]$afterOnline.IsHighlyAvailable) {
                                throw 'Disk remained protected or changed identity after guarded SAN-policy read-only clear.'
                            }
                            $result.SanPolicyReadOnlyCleared++
                        }
                        $result.DisksOnlined++
                        if ($sanPolicyDisk) { $result.SanPolicyDisksOnlined++ }
                    }
                } catch {
                    [void]$diskOnlineErrors.Add(
                        ('Disk ' + [string]$entry.Record.Identity + ': ' + [string]$_.Exception.Message))
                }
            }
        }
        if ($diskOnlineErrors.Count -gt 0) {
            # Finish independent disk online attempts, but do not claim
            # successful storage reconciliation or restore any drive letter
            # while a destination disk remains unresolved.
            throw ('Storage online incomplete (' + $diskOnlineErrors.Count +
                ' disk(s) require review): ' + ($diskOnlineErrors -join '; '))
        }
        foreach ($letter in @($expectedLetters.Keys | Sort-Object)) {
            $entry = $expectedLetters[$letter]
            if ($entry.WasOffline) { continue }
            $part = MatchPartition (Get-Disk -Number $entry.Disk.Number -ErrorAction Stop) $entry.Record
            if ([string]$part.DriveLetter -ieq $letter) { continue }
            if ($part.IsBoot -or $part.IsSystem) {
                throw "System/boot partition drive letter differs from source ($letter); manual review required."
            }
            if (@(CurrentLetterOwner $letter).Count -ne 0 -or @(CurrentOpticalLetter $letter).Count -ne 0) {
                throw "Drive $letter remains occupied; refusing reassignment."
            }
            if ($part.DriveLetter) {
                Set-Partition -DiskNumber $part.DiskNumber -PartitionNumber $part.PartitionNumber -NewDriveLetter $letter -ErrorAction Stop
            } else {
                Add-PartitionAccessPath -DiskNumber $part.DiskNumber -PartitionNumber $part.PartitionNumber -AccessPath ($letter + ':') -ErrorAction Stop
            }
            $result.LettersRestored++
        }
        foreach ($path in @($expectedMounts.Keys | Sort-Object)) {
            $entry = $expectedMounts[$path]
            if ($entry.WasOffline) { continue }
            $part = MatchPartition (Get-Disk -Number $entry.Disk.Number -ErrorAction Stop) $entry.Record
            if (@(CurrentMountPaths $part | Where-Object { $_ -ieq $path }).Count -gt 0) { continue }
            if (-not (Test-Path -LiteralPath $path -PathType Container)) {
                $null = New-Item -Path $path -ItemType Directory -Force -ErrorAction Stop
            }
            if (@(Get-ChildItem -LiteralPath $path -Force -ErrorAction Stop).Count -gt 0) {
                throw "Mount path $path is nonempty."
            }
            Add-PartitionAccessPath -DiskNumber $part.DiskNumber -PartitionNumber $part.PartitionNumber -AccessPath $path -ErrorAction Stop
            $result.MountPathsRestored++
        }
    }
    # Final readback is mandatory, also for no-op/repeated first boot runs.
    foreach ($entry in $plannedDisks) {
        $disk = Get-Disk -Number $entry.Disk.Number -ErrorAction Stop
        if ((DiskKey $disk) -ine [string]$entry.Record.Identity) { throw 'Disk identity changed during reconciliation.' }
        if ($result.Applied -and $entry.Record.WasOffline -ne [bool]$disk.IsOffline) { throw "Disk online state differs from source: $($entry.Record.Identity)." }
        if ($result.Applied) { $result.DisksVerified++ }
    }
    if ($result.Applied) {
        foreach ($entry in $plannedPartitions) {
            if ($entry.WasOffline) { continue }
            $part = MatchPartition (Get-Disk -Number $entry.Disk.Number -ErrorAction Stop) $entry.Record
            if ($entry.Record.DriveLetter -and [string]$part.DriveLetter -ine [string]$entry.Record.DriveLetter) {
                throw "Drive letter verification failed for $($entry.Record.DriveLetter)."
            }
            foreach ($path in @($entry.Record.MountPaths)) {
                if (@(CurrentMountPaths $part | Where-Object { $_ -ieq ([string]$path).TrimEnd('\') }).Count -eq 0) {
                    throw "Mount point verification failed: $path."
                }
            }
        }
    }
    # Optical devices do not retain stable device IDs between VMware and
    # Proxmox. Compare their recorded letters without guessing which target
    # device should be renamed or blocking a deliberate ISO-drive removal.
    $result.OpticalLetterWarnings = @(
        foreach ($sourceOptical in @($snapshot.CdDvdDrives)) {
            if ($sourceOptical.DriveLetter -and
                @(CurrentOpticalLetter ([string]$sourceOptical.DriveLetter)).Count -eq 0) {
                "Source CD/DVD letter $($sourceOptical.DriveLetter): is not assigned to an optical drive on target."
            }
        }
    )
    $result.Message = if ($result.Applied) {
        "Verified $($result.DisksVerified) disk(s); onlined $($result.DisksOnlined) ($($result.SanPolicyDisksOnlined) under OfflineShared policy; $($result.SanPolicyReadOnlyCleared) policy read-only flags cleared); restored $($result.LettersRestored) letter(s), $($result.MountPathsRestored) folder mount(s); relocated $($result.OpticalConflictsCleared) optical drive(s)."
    } else { "Storage reconciliation preview succeeded. No disks or mount points were changed." }
    if ($result.UninitializedDisksExcluded -gt 0) {
        $result.Message += " $($result.UninitializedDisksExcluded) uninitialized source disk(s) excluded from online/partition reconciliation."
    }
    $result | ConvertTo-Json -Depth 8 -Compress
} catch {
    # A different disk can have been successfully onlined before one later
    # disk fails. Report those verified steps without claiming total success.
    $partialOnline = 0
    $partialSanOnline = 0
    $partialReadOnlyCleared = 0
    if ($null -ne $result) {
        $partialOnline = [int]$result.DisksOnlined
        $partialSanOnline = [int]$result.SanPolicyDisksOnlined
        $partialReadOnlyCleared = [int]$result.SanPolicyReadOnlyCleared
    }
    [ordered]@{ Success = $false; SchemaVersion = 1; Applied = $env:BAREPROX_STORAGE_APPLY -eq '1';
        DisksOnlined = $partialOnline; SanPolicyDisksOnlined = $partialSanOnline;
        SanPolicyReadOnlyCleared = $partialReadOnlyCleared;
        Message = [string]$_.Exception.Message } | ConvertTo-Json -Compress
    exit 1
}

        } }
        'Manage-VMware.ps1' { return {
#requires -version 4.0
# BareProx - VMware Tools uninstall and post-migration VMware device cleanup helper
# Copyright (C) 2025-2026 Tobias Modig
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# This program is free software: you can redistribute it and/or modify it
# under the terms of the GNU Affero General Public License as published by
# the Free Software Foundation, either version 3 of the License, or (at your
# option) any later version. This program comes WITHOUT ANY WARRANTY.
# See https://www.gnu.org/licenses/ for the complete license.
<#
.SYNOPSIS
  Detect/uninstall VMware Tools; separately clean up remaining VMware VMCI driver on Proxmox.
.DESCRIPTION
  Default mode is read-only. -Uninstall removes MSI-registered VMware Tools, with reboot
  suppressed. -DisableVmci is a separate post-migration action: it requires Windows to
  report QEMU/KVM as the current platform, disables the VMCI driver and requests an
  operator-managed reboot. -RemoveVmciPackage is a second, post-reboot operation and
  requires an explicitly specified verified oemN.inf; it never uses /force.
  -RemoveObsoleteDevices removes verified non-present VMware hardware instances through
  Windows SetupAPI (no DevCon required). Add -CleanupVmciDriver to also discover and
  remove the unused VMware VMCI driver package using pnputil, without /force.
  -RemoveGuestPrepDevices removes only ROOT\VIOSCSI phantom controllers once a working real
  VirtIO SCSI PCI controller is confirmed on QEMU/KVM. The boot driver is retained.
  Do not perform driver cleanup while still on VMware. No mode reboots the machine.
.EXAMPLE
  .\Uninstall-VMwareTools.ps1 -OutputJson C:\test\detect.json
.EXAMPLE
  .\Uninstall-VMwareTools.ps1 -Uninstall -Confirm:$false -OutputJson C:\test\uninstall.json
.EXAMPLE
  .\Uninstall-VMwareTools.ps1 -DisableVmci -Confirm:$false -OutputJson C:\test\disable.json
.EXAMPLE
  .\Uninstall-VMwareTools.ps1 -RemoveVmciPackage -VmciPublishedInf oem2.inf -Confirm:$false
.EXAMPLE
  .\Uninstall-VMwareTools.ps1 -RemoveObsoleteDevices -WhatIf
.EXAMPLE
  .\Uninstall-VMwareTools.ps1 -RemoveObsoleteDevices -CleanupVmciDriver -Confirm:$false -OutputJson C:\test\device-cleanup.json
.EXAMPLE
  .\Uninstall-VMwareTools.ps1 -RemoveGuestPrepDevices -WhatIf -OutputJson C:\test\phantom-preview.json
.EXAMPLE
  .\Uninstall-VMwareTools.ps1 -RemoveGuestPrepDevices -Confirm:$false -OutputJson C:\test\phantom-cleanup.json
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High', DefaultParameterSetName = 'Detect')]
param(
    [Parameter(ParameterSetName = 'Uninstall')][switch]$Uninstall,
    [Parameter(ParameterSetName = 'Uninstall')][switch]$DisableVmciAfterUninstall,
    [Parameter(ParameterSetName = 'DisableVmci')][switch]$DisableVmci,
    [Parameter(ParameterSetName = 'RemoveVmciPackage')][switch]$RemoveVmciPackage,
    [Parameter(ParameterSetName = 'RemoveObsoleteDevices')][switch]$RemoveObsoleteDevices,
    [Parameter(ParameterSetName = 'RemoveGuestPrepDevices')][switch]$RemoveGuestPrepDevices,
    [Parameter(ParameterSetName = 'RemoveObsoleteDevices')][switch]$CleanupVmciDriver,
    [Parameter(ParameterSetName = 'RemoveObsoleteDevices')][switch]$VmciOnly,
    [Parameter(ParameterSetName = 'RemoveObsoleteDevices')][switch]$KeepVmci,
    [Parameter(ParameterSetName = 'RemoveGuestPrepDevices')][switch]$AllowVmwareTools,
    [Parameter(ParameterSetName = 'RemoveVmciPackage', Mandatory = $true)][ValidatePattern('^oem[0-9]+\.inf$')][string]$VmciPublishedInf,
    [switch]$AllowRebootRequired,
    [string]$LogDirectory = "$env:ProgramData\BareProx\Logs",
    [string]$OutputJson
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Get-ValueSafe([object]$Item, [string]$Name) {
    if ($null -eq $Item) { return $null }
    $p = $Item.PSObject.Properties[$Name]
    if ($null -eq $p) { return $null }
    return $p.Value
}
function Get-ToolsEntries {
    foreach ($path in @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*')) {
        foreach ($item in @(Get-ItemProperty -Path $path -ErrorAction SilentlyContinue)) {
            $name = [string](Get-ValueSafe $item 'DisplayName')
            if ($name -notmatch '^VMware Tools(?:\s|$)') { continue }
            $pub = [string](Get-ValueSafe $item 'Publisher')
            if ($pub -and $pub -notmatch 'VMware|Broadcom') { continue }
            $keyName = [string](Get-ValueSafe $item 'PSChildName')
            $cmd = [string](Get-ValueSafe $item 'UninstallString')
            $guid = $null
            if ($keyName -match '^\{[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\}$') { $guid = $keyName.ToUpperInvariant() }
            elseif ($cmd -match '\{[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\}') { $guid = $Matches[0].ToUpperInvariant() }
            [pscustomobject]@{ DisplayName=$name; DisplayVersion=[string](Get-ValueSafe $item 'DisplayVersion'); Publisher=$pub; ProductCode=$guid; WindowsInstaller=(Get-ValueSafe $item 'WindowsInstaller'); RegistryPath=[string](Get-ValueSafe $item 'PSPath') }
        }
    }
}
function Get-VMCIService {
    $key = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\vmci' -ErrorAction SilentlyContinue
    if ($null -eq $key) { return $null }
    # Win32_SystemDriver can temporarily report no instance / Unknown after a driver
    # package has been removed, even if SCM confirms the driver is STOPPED.
    # Use the Windows Service Control Manager directly. Fail closed on errors.
    $sc = Join-Path $env:WINDIR 'System32\sc.exe'
    $lines = @(& $sc query vmci 2>&1)
    $code = $LASTEXITCODE
    $state = 'Unknown'
    if ($code -eq 0) {
        foreach ($line in $lines) {
            if ([string]$line -match '^\s*STATE\s*:\s*(\d+)\s+([A-Za-z_]+)\b') {
                $number = [int]$Matches[1]
                $label = $Matches[2].ToUpperInvariant()
                if ($number -eq 1 -and $label -eq 'STOPPED') { $state = 'Stopped' }
                elseif ($number -eq 4 -and $label -eq 'RUNNING') { $state = 'Running' }
                else { $state = $label }
                break
            }
        }
    }
    [pscustomobject]@{ Name='vmci'; Start=[int](Get-ValueSafe $key 'Start'); State=$state; PathName=[string](Get-ValueSafe $key 'ImagePath') }
}
function Get-Platform {
    $sys = Get-CimInstance Win32_ComputerSystem
    $mfg = [string]$sys.Manufacturer; $model = [string]$sys.Model
    $isQemu = ($mfg -match 'QEMU|Red Hat|KVM' -or $model -match 'QEMU|KVM|Standard PC.*Q35')
    $isVmware = ($mfg -match 'VMware' -or $model -match 'VMware')
    [pscustomobject]@{ Manufacturer=$mfg; Model=$model; IsQemu=$isQemu; IsVmware=$isVmware }
}
function Assert-SafeProxmox {
    param($Platform)
    if ($Platform.IsVmware -or -not $Platform.IsQemu) { throw "VMCI cleanup refused: cannot positively identify QEMU/KVM guest (Manufacturer='$($Platform.Manufacturer)', Model='$($Platform.Model)')." }
    # Win32_PnPEntity.Present does not exist before Windows 10 / Server 2016 and
    # is not populated consistently; read it without a StrictMode failure.
    $present = @(Get-CimInstance Win32_PnPEntity | Where-Object { $_.DeviceID -match '^PCI\\VEN_15AD' -and $_.PSObject.Properties['Present'] -and $_.Present -eq $true })
    $present2 = @(Get-PnpDevice -PresentOnly -ErrorAction Stop | Where-Object { $_.InstanceId -match '^PCI\\VEN_15AD' })
    if ($present.Count -gt 0 -or $present2.Count -gt 0) { throw 'VMware PCI hardware is currently present; refusing to change VMCI.' }
}
function Assert-Admin {
    $p = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Administrator rights are required.' }
}
function Emit-Result($value) {
    $json = ConvertTo-Json -InputObject ([pscustomobject]$value) -Depth 10
    if (-not [string]::IsNullOrWhiteSpace($OutputJson)) {
        $path = [IO.Path]::GetFullPath($OutputJson); $dir = [IO.Path]::GetDirectoryName($path)
        if (-not [IO.Directory]::Exists($dir)) { [IO.Directory]::CreateDirectory($dir) | Out-Null }
        [IO.File]::WriteAllText($path,$json,(New-Object System.Text.UTF8Encoding($false)))
    }
    Write-Output $json
}
function Get-ObsoleteVmwareDevices {
    # The allow-list intentionally avoids display-name-based matching, which can
    # accidentally include active Microsoft, Red Hat, or unrelated OEM devices.
    $presentIds = @{}
    foreach ($active in @(Get-PnpDevice -PresentOnly -ErrorAction Stop)) {
        $presentIds[[string]$active.InstanceId] = $true
    }
    foreach ($dev in @(Get-PnpDevice -PresentOnly:$false -ErrorAction Stop)) {
        $id = [string]$dev.InstanceId
        $kind = $null
        if ($id -match '^PCI\\VEN_15AD&') { $kind = 'VMware PCI device' }
        elseif ($id -match '^PCI\\VEN_1000&DEV_0054&SUBSYS_[0-9A-Fa-f]{4}15AD') { $kind = 'VMware LSI SAS controller' }
        elseif ($id -match '^PCI\\VEN_8086&DEV_10D3&SUBSYS_07D015AD(?:&|\\)') { $kind = 'VMware Intel E1000E network adapter' }
        elseif ($id -match '^SCSI\\DISK&VEN_VMWARE&') { $kind = 'VMware virtual disk' }
        elseif ($id -match '^SCSI\\CDROM&VEN_NECVMWAR&') { $kind = 'VMware virtual CD-ROM' }
        if (-not $kind) { continue }

        # Safety: require the explicit PnP presence property to be false.
        # Unknown means NOT approved for removal.
        $presence = 'Unknown'
        $prop = Get-PnpDeviceProperty -InstanceId $id -KeyName 'DEVPKEY_Device_IsPresent' -ErrorAction SilentlyContinue
        if ($null -ne $prop -and $null -ne $prop.Data) {
            if ($prop.Data -eq $true) { $presence='Present' }
            elseif ($prop.Data -eq $false) { $presence='Absent' }
        }
        if ($presentIds.ContainsKey($id)) { $presence = 'Present' }
        [pscustomobject]@{
            Name=[string]$dev.FriendlyName; InstanceId=$id; Class=[string]$dev.Class
            Status=[string]$dev.Status; Presence=$presence; Kind=$kind
            Eligible=($presence -eq 'Absent')
        }
    }
}
function Get-GuestPrepPhantomDevices {
    # Exact ROOT-enumerated family only. NEVER match all VirtIO SCSI devices by FriendlyName.
    foreach ($dev in @(Get-PnpDevice -ErrorAction Stop)) {
        $id = [string]$dev.InstanceId
        if ($id -notmatch '^ROOT\\VIOSCSI\\[0-9]+$') { continue }
        [pscustomobject]@{ Name=[string]$dev.FriendlyName; InstanceId=$id; Class=[string]$dev.Class; Status=[string]$dev.Status }
    }
}
function Assert-HealthyRealVirtioScsi {
    # virtio-scsi-single presents real PCI controllers. We require a present and healthy
    # PCI controller before deleting the artificial ROOT device created by GuestPrep.
    $active = @(Get-PnpDevice -PresentOnly -ErrorAction Stop | Where-Object {
        ($_.InstanceId.StartsWith('PCI\VEN_1AF4&DEV_1004&', [StringComparison]::OrdinalIgnoreCase) -or
         $_.InstanceId.StartsWith('PCI\VEN_1AF4&DEV_1048&', [StringComparison]::OrdinalIgnoreCase)) -and
        $_.Class -eq 'SCSIAdapter' -and $_.Status -eq 'OK'
    })
    if ($active.Count -lt 1) {
        throw 'No healthy real VirtIO SCSI PCI controller found. Refusing phantom-device cleanup.'
    }
    return $active.Count
}
function Initialize-SetupApi {
    if ('BareProx.NativeDeviceRemoval' -as [type]) { return }
    $native = @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
namespace BareProx {
    public static class NativeDeviceRemoval {
        private const uint DIGCF_ALLCLASSES = 0x00000004;
        private const uint DIF_REMOVE = 0x00000005;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetClassDevsW", SetLastError = true)]
        private static extern IntPtr GetClassDevs(IntPtr classGuid, string enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiOpenDeviceInfoW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenDeviceInfo(IntPtr set, string instanceId, IntPtr hwnd, uint flags, ref DeviceInfoData data);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiCallClassInstaller", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CallClassInstaller(uint operation, IntPtr set, ref DeviceInfoData data);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiDestroyDeviceInfoList", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyDeviceInfoList(IntPtr set);

        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceInfoData {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }
        public static void Remove(string instanceId) {
            if (String.IsNullOrWhiteSpace(instanceId)) throw new ArgumentException("Empty device ID");
            IntPtr set = GetClassDevs(IntPtr.Zero, null, IntPtr.Zero, DIGCF_ALLCLASSES);
            if (set == InvalidHandle) throw new Win32Exception(Marshal.GetLastWin32Error(), "SetupDiGetClassDevs failed");
            try {
                DeviceInfoData data = new DeviceInfoData();
                data.cbSize = (uint)Marshal.SizeOf(typeof(DeviceInfoData));
                if (!OpenDeviceInfo(set, instanceId, IntPtr.Zero, 0, ref data))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetupDiOpenDeviceInfo failed for " + instanceId);
                if (!CallClassInstaller(DIF_REMOVE, set, ref data))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "DIF_REMOVE failed for " + instanceId);
            } finally { DestroyDeviceInfoList(set); }
        }
    }
}
'@
    Add-Type -TypeDefinition $native -ErrorAction Stop
}

function Disable-VmciForMigration {
    param($Platform)
    # Only as part of final source-side VMware Tools uninstall, never generic cleanup.
    if (-not $Platform.IsVmware -or $Platform.IsQemu) {
        throw 'Source-side VMCI disable requires positively identified VMware hardware.'
    }
    $current = Get-VMCIService
    if ($null -eq $current) { return 'Absent' }
    if ($current.Start -eq 4) { return 'Disabled' }
    $sc = Join-Path $env:WINDIR 'System32\sc.exe'
    $proc = Start-Process -FilePath $sc -ArgumentList @('config','vmci','start=','disabled') -Wait -PassThru -NoNewWindow
    if ($proc.ExitCode -ne 0) { throw "sc.exe config vmci failed (exit $($proc.ExitCode))." }
    $check = Get-VMCIService
    if ($null -eq $check -or $check.Start -ne 4) { throw 'VMCI startup could not be verified as Disabled.' }
    return 'Disabled'
}

function Get-VmciPackage([string]$inf) {
    # Query the servicing inventory and match the published INF exactly.
    $drivers = @(Get-WindowsDriver -Online -All -ErrorAction Stop)
    $driverMatches = @($drivers | Where-Object { [string](Get-ValueSafe $_ 'Driver') -ieq $inf })
    if ($driverMatches.Count -ne 1) { return $null }
    return $driverMatches[0]
}
function Find-VmciPublishedInf {
    # Prefer servicing metadata, which is structured and not localized console text.
    # Never infer a package from provider alone: Broadcom signs unrelated drivers.
    $foundPackages = @()
    foreach ($driver in @(Get-WindowsDriver -Online -All -ErrorAction Stop)) {
        $name = [string](Get-ValueSafe $driver 'Driver')
        $original = [string](Get-ValueSafe $driver 'OriginalFileName')
        $provider = [string](Get-ValueSafe $driver 'ProviderName')
        if ($name -match '^oem[0-9]+\.inf$' -and [IO.Path]::GetFileName($original) -ieq 'vmci.inf' -and $provider -match 'VMware|Broadcom') {
            $foundPackages += $name
        }
    }
    $foundPackages = @($foundPackages | Sort-Object -Unique)
    if ($foundPackages.Count -gt 1) { throw "Multiple VMCI driver packages found ($($foundPackages -join ', ')); manual selection required." }
    if ($foundPackages.Count -eq 1) { return $foundPackages[0] }
    return $null
}
function Get-VmciPnPDeleteArguments([string]$Inf) {
    # Windows Server 2016 (build 14393) and older PnPUtil releases do not
    # support /uninstall for /delete-driver. Query the OS build from the
    # registry rather than parsing localized pnputil help output.
    $key = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction Stop
    $buildText = [string](Get-ValueSafe $key 'CurrentBuildNumber')
    if (-not $buildText) { $buildText = [string](Get-ValueSafe $key 'CurrentBuild') }
    $build = 0
    if (-not [int]::TryParse($buildText, [ref]$build) -or $build -le 0) {
        throw "Cannot determine Windows build ('$buildText'); refusing VMCI package deletion."
    }
    $args = @('/delete-driver', $Inf)
    if ($build -ge 17763) { $args += '/uninstall' }
    return $args
}
function Remove-VmciDriverVerified {
    param([string]$Inf)
    if ([string]::IsNullOrWhiteSpace($Inf) -or $Inf -notmatch '^oem[0-9]+\.inf$') { throw 'Refusing invalid published INF name.' }
    Assert-VmciInf $Inf
    # Do not remove a package while its VMware device is present.
    if (@(Get-PnpDevice -PresentOnly -ErrorAction Stop | Where-Object {
        $_.InstanceId -match '^PCI\\VEN_15AD&DEV_0740&'
    }).Count -gt 0) { throw 'VMCI device is still present; refusing driver package deletion.' }
    $arguments = @(Get-VmciPnPDeleteArguments $Inf)
    $pnp = Join-Path $env:WINDIR 'System32\pnputil.exe'
    # Capture native diagnostics even when pnputil rejects the command.
    $outFile = Join-Path $env:TEMP ('BareProx-pnputil-' + [guid]::NewGuid().ToString('N') + '.out')
    $errFile = $outFile + '.err'
    try {
        $proc = Start-Process -FilePath $pnp -ArgumentList $arguments -Wait -PassThru -NoNewWindow -RedirectStandardOutput $outFile -RedirectStandardError $errFile
        $exit = [int]$proc.ExitCode
        $stdout = if (Test-Path -LiteralPath $outFile) { [IO.File]::ReadAllText($outFile).Trim() } else { '' }
        $stderr = if (Test-Path -LiteralPath $errFile) { [IO.File]::ReadAllText($errFile).Trim() } else { '' }
        if ($exit -ne 0) {
            throw "pnputil $($arguments -join ' ') failed with exit code $exit; no /force was used. stdout: $stdout stderr: $stderr"
        }
    } finally {
        Remove-Item -LiteralPath $outFile,$errFile -Force -ErrorAction SilentlyContinue
    }
    if ($null -ne (Get-VmciPackage $Inf)) { throw "pnputil returned 0, but $Inf is still present in servicing inventory." }
    return 0
}
function Remove-OrphanedVmciService {
    param($Platform)
    Assert-SafeProxmox $Platform
    if (@(Get-ToolsEntries).Count -gt 0) { throw 'VMware Tools remains installed.' }
    $svc = Get-VMCIService
    if ($null -eq $svc) { return 'Absent' }
    if ($svc.Start -ne 4 -or $svc.State -ne 'Stopped') {
        throw "Refusing to delete VMCI service: Start=$($svc.Start), State=$($svc.State); must be disabled and stopped."
    }
    if (@(Get-ObsoleteVmwareDevices).Count -ne 0) {
        throw 'Obsolete VMware devices remain; refusing VMCI service deletion.'
    }
    if (@(Get-PnpDevice -PresentOnly -ErrorAction Stop | Where-Object { $_.InstanceId -match '^PCI\\VEN_15AD&DEV_0740&' }).Count -ne 0) {
        throw 'A VMCI device is still present.'
    }
    if ($null -ne (Find-VmciPublishedInf)) {
        throw 'VMCI INF package is still installed; refusing service deletion.'
    }
    if (-not $PSCmdlet.ShouldProcess('vmci (disabled, stopped, orphaned)', 'Delete Windows driver service registration via sc.exe delete')) {
        return 'Skipped (WhatIf or confirmation declined)'
    }
    $result.VmciServiceRemovalAttempted = $true
    $result.Attempted = $true
    $sc = Join-Path $env:WINDIR 'System32\sc.exe'
    $proc = Start-Process -FilePath $sc -ArgumentList @('delete','vmci') -Wait -PassThru -NoNewWindow
    if ($proc.ExitCode -ne 0 -and $proc.ExitCode -ne 1060) {
        throw "sc.exe delete vmci failed with exit code $($proc.ExitCode)."
    }
    # Registry/service deletion can be pending until all SCM handles close / next boot.
    $remaining = Get-VMCIService
    if ($null -eq $remaining) { return 'Removed' }
    if ($remaining.Start -eq 4 -and $remaining.State -eq 'Stopped') { return 'PendingReboot' }
    throw 'VMCI service still registered in an unexpected state after deletion.'
}

function Assert-VmciInf([string]$inf) {
    $driver = Get-VmciPackage $inf
    if ($null -eq $driver) { throw "Driver package $inf is not present in Windows servicing inventory." }
    $original = [string](Get-ValueSafe $driver 'OriginalFileName')
    if ([IO.Path]::GetFileName($original) -ine 'vmci.inf') { throw "Refusing to remove ${inf}: servicing API reports original INF '$original', not vmci.inf." }
}

$result = [ordered]@{
    SchemaVersion=5; ComputerName=$env:COMPUTERNAME; CapturedAtUtc=[DateTime]::UtcNow.ToString('o'); Mode=$PSCmdlet.ParameterSetName
    Found=$false; Products=@(); Attempted=$false; ExitCode=$null; RebootRequired=$false
    StillInstalled=$null; VerificationPassed=$false; Success=$false; Message=''; LogFile=$null
    Platform=$null; VMCIService=$null; VmciPublishedInf=$null; Actions=@(); Warnings=@()
    ObsoleteDevices=@(); RemovedDevices=@(); SkippedDevices=@(); RemainingDevices=@()
    VmciDriverRemovalAttempted=$false; VmciDriverRemoved=$false; VmciDriverRemovalMessage=''
    VmciServiceRemovalAttempted=$false; VmciServiceRemoved=$false; VmciServiceRemovalMessage=''
    VmciStartupDisabled=$false; ShutdownRequired=$false; NextBootMustBeProxmox=$false
    GuestPrepDevices=@(); RemovedGuestPrepDevices=@(); RemainingGuestPrepDevices=@(); HealthyVirtioScsiControllers=0
    RemoveDevicesRequested=(-not $VmciOnly); VmciRemovalRequested=[bool]$CleanupVmciDriver
}
$exitCode = 0
try {
    $entries = @(Get-ToolsEntries | Sort-Object -Property RegistryPath -Unique)
    $result.Found = ($entries.Count -gt 0)
    $result.Products = @($entries | Select-Object DisplayName,DisplayVersion,Publisher,ProductCode,WindowsInstaller)
    $result.StillInstalled = $result.Found
    $result.Platform = Get-Platform
    $result.VMCIService = Get-VMCIService

    switch ($PSCmdlet.ParameterSetName) {
        'Detect' {
            $result.Success=$true; $result.VerificationPassed=$true
            $result.Message='Read-only inventory completed. VerificationPassed means detection succeeded, not that VMware components were removed.'
            break
        }
        'Uninstall' {
            Assert-Admin
            if ($DisableVmciAfterUninstall -and (-not $result.Platform.IsVmware -or $result.Platform.IsQemu)) {
                throw '--disable-vmci is a source-VMware-only final migration step.'
            }
            if ($entries.Count -gt 1) { throw "Found $($entries.Count) VMware Tools uninstall entries; refusing ambiguous uninstall." }
            if ($entries.Count -eq 1) {
                $entry=$entries[0]
                if (-not $entry.ProductCode -or [int]$entry.WindowsInstaller -ne 1) { throw 'No verified MSI product registration; refusing uninstall.' }
                if (-not $PSCmdlet.ShouldProcess("VMware Tools $($entry.DisplayVersion) [$($entry.ProductCode)]",'Silent MSI uninstall')) {
                    $result.Success=$true; $result.Message='No action (WhatIf or confirmation declined).'; break
                }
                if (-not (Test-Path -LiteralPath $LogDirectory -PathType Container)) { New-Item -ItemType Directory -Path $LogDirectory -Force | Out-Null }
                $result.LogFile = Join-Path $LogDirectory ("VMwareTools-Uninstall-{0:yyyyMMdd-HHmmss}-{1}.log" -f (Get-Date),$PID)
                $exe = Join-Path $env:WINDIR 'System32\msiexec.exe'
                $arguments = "/x $($entry.ProductCode) /qn /norestart REBOOT=ReallySuppress /L*v `"$($result.LogFile)`""
                $result.Attempted=$true
                $proc=Start-Process -FilePath $exe -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
                $result.ExitCode=[int]$proc.ExitCode
                $result.RebootRequired = ($result.ExitCode -in @(3010,1641))
                $result.StillInstalled = (@(Get-ToolsEntries).Count -gt 0)
                $accepted = ($result.ExitCode -in @(0,1605,1614,3010,1641))
                if (-not $accepted) { throw "VMware Tools MSI failed with exit code $($result.ExitCode)." }
                if ($result.StillInstalled) { throw 'VMware Tools remains registered after MSI uninstall.' }
                $result.Actions += 'VMware Tools MSI unregistered.'
            } else {
                $result.Actions += 'VMware Tools already absent from uninstall registry.'
            }
            # VMCI startup is changed only when explicitly requested and AFTER verified uninstall.
            # Rebooting back into VMware with VMCI disabled is not part of the supported workflow.
            if ($DisableVmciAfterUninstall) {
                if ($PSCmdlet.ShouldProcess('VMware VMCI kernel driver', 'Disable VMCI startup for next boot on Proxmox')) {
                    $result.Attempted=$true
                    $state = Disable-VmciForMigration $result.Platform
                    $result.VMCIService = Get-VMCIService
                    $result.VmciStartupDisabled = ($state -in @('Absent','Disabled'))
                    $result.Actions += "VMCI startup: $state"
                    $result.ShutdownRequired=$true
                    $result.NextBootMustBeProxmox=$true
                } else {
                    if ($WhatIfPreference) { $result.Success=$true; $result.Message='Preview only: VMCI startup would be disabled after VMware Tools removal.'; break }
                    throw 'VMCI disable was declined; source migration finalization incomplete.'
                }
            }
            $result.Success=$true
            $result.VerificationPassed=$true
            $result.Message=if ($DisableVmciAfterUninstall) {
                'VMware Tools absent; VMCI startup disabled or absent. Shut down source VM and boot next on Proxmox. Do not reboot into VMware.'
            } else { 'VMware Tools absent. VMware-specific drivers may remain until post-migration cleanup.' }
            if ($result.RebootRequired) {
                $result.Message += ' MSI requested a reboot; defer to destination boot on Proxmox.'
                if (-not $AllowRebootRequired) { $exitCode=2 }
            }
            break
        }
        'DisableVmci' {
            Assert-Admin; Assert-SafeProxmox $result.Platform
            if ($null -eq $result.VMCIService) { $result.Success=$true; $result.VerificationPassed=$true; $result.Message='VMCI driver service not installed.'; break }
            if (-not $PSCmdlet.ShouldProcess('vmci (VMware VMCI Bus Driver)','Disable service startup, without deleting driver')) { $result.Success=$true; $result.Message='No action (WhatIf or confirmation declined).'; break }
            $result.Attempted=$true
            $sc=Join-Path $env:WINDIR 'System32\sc.exe'
            $p=Start-Process -FilePath $sc -ArgumentList @('config','vmci','start=','disabled') -Wait -PassThru -NoNewWindow
            $result.ExitCode=[int]$p.ExitCode
            if ($result.ExitCode -ne 0) { throw "sc.exe config vmci failed: $($result.ExitCode)" }
            $result.VMCIService = Get-VMCIService
            $result.VerificationPassed=($null -ne $result.VMCIService -and $result.VMCIService.Start -eq 4)
            $result.Success=$result.VerificationPassed
            $result.RebootRequired=$true
            $result.Message='VMCI startup disabled. Reboot and verify Windows, network, storage and QEMU Guest Agent BEFORE considering driver-package removal. This script has not rebooted.'
            if (-not $result.Success) { $exitCode=3 }
            elseif (-not $AllowRebootRequired) { $exitCode=2 }
            break
        }
        'RemoveObsoleteDevices' {
            Assert-Admin; Assert-SafeProxmox $result.Platform
            if ($result.Found) { throw 'Uninstall VMware Tools before removing obsolete device instances.' }
            $candidates = @(Get-ObsoleteVmwareDevices)
            if ($VmciOnly) { $candidates = @($candidates | Where-Object { $_.InstanceId -match '^PCI\\VEN_15AD&DEV_0740&' }) }
            if ($KeepVmci) { $candidates = @($candidates | Where-Object { $_.InstanceId -notmatch '^PCI\\VEN_15AD&DEV_0740&' }) }
            $result.ObsoleteDevices = $candidates
            $eligible = @($candidates | Where-Object { $_.Eligible })
            $ineligible = @($candidates | Where-Object { -not $_.Eligible })
            $result.SkippedDevices = @($ineligible)
            # An already cleaned guest has no candidates; still allow optional VMCI INF cleanup.
            $vmciDevice = @($eligible | Where-Object { $_.InstanceId -match '^PCI\\VEN_15AD&DEV_0740&' })
            if ($vmciDevice.Count -gt 0 -and $null -ne $result.VMCIService -and ($result.VMCIService.Start -ne 4 -or $result.VMCIService.State -eq 'Running')) {
                $result.RebootRequired=$true
                throw 'VMCI device found: disable VMCI and reboot on Proxmox before device cleanup.'
            }
            # Initialize/compile the native interop before the first destructive action.
            Initialize-SetupApi
            $failed = @()
            foreach ($dev in $eligible) {
                $id = [string]$dev.InstanceId
                if (-not $PSCmdlet.ShouldProcess($id, "Remove non-present $($dev.Kind) via SetupAPI DIF_REMOVE")) {
                    $result.SkippedDevices += $dev
                    continue
                }
                try {
                    # Recheck immediately before deletion to avoid stale snapshot errors.
                    $current = @(Get-PnpDevice -InstanceId $id -ErrorAction SilentlyContinue)
                    if ($current.Count -ne 1) { throw 'Device instance no longer uniquely found; skipped.' }
                    $presence = Get-PnpDeviceProperty -InstanceId $id -KeyName 'DEVPKEY_Device_IsPresent' -ErrorAction SilentlyContinue
                    if ($null -eq $presence -or $presence.Data -ne $false) { throw 'Device is present or its presence is unknown; skipped.' }
                    if (@(Get-PnpDevice -PresentOnly -InstanceId $id -ErrorAction SilentlyContinue).Count -gt 0) { throw 'Device became present; skipped.' }
                    $result.Attempted = $true
                    [BareProx.NativeDeviceRemoval]::Remove($id)
                    $result.Actions += "DIF_REMOVE succeeded: $id"
                    $result.RemovedDevices += $dev
                } catch {
                    $failed += $id
                    $result.Warnings += ("Could not remove ${id}: " + $_.Exception.Message)
                }
            }
            $result.RemainingDevices = @(Get-ObsoleteVmwareDevices)
            if ($VmciOnly) { $result.RemainingDevices = @($result.RemainingDevices | Where-Object { $_.InstanceId -match '^PCI\\VEN_15AD&DEV_0740&' }) }
            if ($KeepVmci) { $result.RemainingDevices = @($result.RemainingDevices | Where-Object { $_.InstanceId -notmatch '^PCI\\VEN_15AD&DEV_0740&' }) }
            $remainingIds = @($result.RemainingDevices | ForEach-Object { $_.InstanceId })
            $notRemoved = @($result.RemovedDevices | Where-Object { $remainingIds -contains $_.InstanceId })
            if ($notRemoved.Count -gt 0) { $result.Warnings += 'Some removed devices are still enumerated; reboot may be needed.'; $result.RebootRequired = $true }
            $result.VerificationPassed = ($failed.Count -eq 0 -and $notRemoved.Count -eq 0 -and $ineligible.Count -eq 0)
            $result.Success = ($failed.Count -eq 0)
            $result.Message = "Removed $($result.RemovedDevices.Count) VMware device instance(s); skipped $($result.SkippedDevices.Count); failures $($failed.Count)."
            if ($CleanupVmciDriver) {
                # Driver-package deletion is deliberately gated on a complete device cleanup.
                # A failed or skipped removal must not cascade into an INF deletion.
                if ($failed.Count -gt 0 -or $result.RemainingDevices.Count -gt 0 -or $ineligible.Count -gt 0) {
                    $result.VmciDriverRemovalMessage = 'Skipped: VMware device cleanup is incomplete.'
                    $result.Warnings += $result.VmciDriverRemovalMessage
                    $result.Success = $false; $result.VerificationPassed = $false; $exitCode = 3
                } elseif ($null -ne $result.VMCIService -and ($result.VMCIService.Start -ne 4 -or $result.VMCIService.State -eq 'Running')) {
                    $result.VmciDriverRemovalMessage = 'Skipped: disable VMCI, reboot and verify the driver is stopped before removing its package.'
                    $result.Warnings += $result.VmciDriverRemovalMessage
                    $result.RebootRequired = $true
                    $result.Success = $false; $result.VerificationPassed = $false; $exitCode = 2
                } else {
                    try {
                        $vmciInf = Find-VmciPublishedInf
                        $result.VmciPublishedInf = $vmciInf
                        if ($null -eq $vmciInf) {
                            $result.VmciDriverRemovalMessage = 'No VMCI driver package found in servicing inventory.'
                        } elseif ($PSCmdlet.ShouldProcess($vmciInf, 'Remove verified VMware VMCI INF with OS-compatible pnputil /delete-driver (no force)')) {
                            $result.VmciDriverRemovalAttempted = $true
                            $result.Attempted = $true
                            $result.ExitCode = Remove-VmciDriverVerified $vmciInf
                            $result.VmciDriverRemoved = $true
                            $result.VmciDriverRemovalMessage = "Verified removal of $vmciInf (vmci.inf)."
                            $result.Actions += $result.VmciDriverRemovalMessage
                        } else {
                            $result.VmciDriverRemovalMessage = 'VMCI driver removal skipped (WhatIf or confirmation declined).'
                        }
                    } catch {
                        $result.VmciDriverRemovalMessage = "VMCI package cleanup failed: $($_.Exception.Message)"
                        $result.Warnings += $result.VmciDriverRemovalMessage
                        $result.Success = $false
                        $result.VerificationPassed = $false
                        $exitCode = 3
                    }
                }
                $result.Message += " $($result.VmciDriverRemovalMessage)"
                # Only after full INF/device cleanup (including already-cleaned, repeated runs).
                # Failed INF operations and any skipped/remaining devices block service deletion.
                if ($result.Success -and $result.VerificationPassed -and $exitCode -eq 0 -and
                    $result.RemainingDevices.Count -eq 0 -and $ineligible.Count -eq 0 -and
                    $result.VmciDriverRemovalMessage -notmatch '^Skipped|^VMCI package cleanup failed') {
                    try {
                        $state = Remove-OrphanedVmciService $result.Platform
                        $result.VmciServiceRemoved = ($state -in @('Removed','Absent'))
                        $result.VmciServiceRemovalMessage = "VMCI service registration: $state."
                        if ($state -eq 'PendingReboot') {
                            $result.RebootRequired = $true
                            $result.Warnings += 'VMCI service deletion is pending; verify after reboot.'
                            $result.VerificationPassed = $false
                            $result.Success = $false
                            $exitCode = 2
                        }
                        if ($state -eq 'Removed') { $result.Actions += 'Deleted orphaned VMCI driver service via sc.exe delete vmci.' }
                        $result.VMCIService = Get-VMCIService
                    } catch {
                        $result.VmciServiceRemovalMessage = "VMCI service cleanup failed: $($_.Exception.Message)"
                        $result.Warnings += $result.VmciServiceRemovalMessage
                        $result.Success = $false
                        $result.VerificationPassed = $false
                        $exitCode = 3
                    }
                } else {
                    $result.VmciServiceRemovalMessage = 'Skipped: prerequisite VMware device/VMCI package cleanup incomplete.'
                }
                $result.Message += " $($result.VmciServiceRemovalMessage)"

            } else {
                $result.Message += ' Driver packages were not deleted; use -CleanupVmciDriver to request VMCI removal.'
            }
            if ($failed.Count -gt 0) { $exitCode = 3 }
            if ($result.RebootRequired -and $exitCode -eq 0 -and -not $AllowRebootRequired) { $exitCode = 2 }
            break
        }
        'RemoveGuestPrepDevices' {
            Assert-Admin; Assert-SafeProxmox $result.Platform
            if ($result.Found -and -not $AllowVmwareTools) { throw 'VMware Tools must be uninstalled before GuestPrep phantom cleanup.' }
            $result.HealthyVirtioScsiControllers = Assert-HealthyRealVirtioScsi
            $candidates = @(Get-GuestPrepPhantomDevices)
            $result.GuestPrepDevices = $candidates
            $failed = @()
            # SetupAPI must be available before performing any destructive operation.
            if ($candidates.Count -gt 0 -and -not $WhatIfPreference) { Initialize-SetupApi }
            foreach ($dev in $candidates) {
                $id = [string]$dev.InstanceId
                if (-not $PSCmdlet.ShouldProcess($id, 'Remove BareProx ROOT\VIOSCSI phantom instance via SetupAPI DIF_REMOVE (retain vioscsi driver)')) { continue }
                try {
                    # Revalidate all safety conditions immediately before removing each instance.
                    Assert-SafeProxmox $result.Platform
                    $null = Assert-HealthyRealVirtioScsi
                    $existing = @(Get-GuestPrepPhantomDevices | Where-Object { $_.InstanceId -eq $id })
                    if ($existing.Count -ne 1 -or $id -notmatch '^ROOT\\VIOSCSI\\[0-9]+$') { throw 'Phantom device is no longer uniquely identified.' }
                    Initialize-SetupApi
                    $result.Attempted = $true
                    [BareProx.NativeDeviceRemoval]::Remove($id)
                    $result.Actions += "DIF_REMOVE succeeded for phantom: $id"
                    $result.RemovedGuestPrepDevices += $dev
                } catch {
                    $failed += $id
                    $result.Warnings += ("Could not remove phantom ${id}: " + $_.Exception.Message)
                }
            }
            $result.RemainingGuestPrepDevices = @(Get-GuestPrepPhantomDevices)
            $result.VerificationPassed = ($failed.Count -eq 0 -and $result.RemainingGuestPrepDevices.Count -eq 0)
            $result.Success = ($failed.Count -eq 0)
            $result.Message = "Removed $($result.RemovedGuestPrepDevices.Count) GuestPrep phantom device(s); $($result.RemainingGuestPrepDevices.Count) remain; failures $($failed.Count). Real VirtIO SCSI PCI controllers and vioscsi driver were not modified."
            if ($failed.Count -gt 0 -or (-not $WhatIfPreference -and -not $result.VerificationPassed)) { $exitCode = 3 }
            break
        }
        'RemoveVmciPackage' {
            Assert-Admin; Assert-SafeProxmox $result.Platform
            $result.VmciPublishedInf=$VmciPublishedInf
            if ($null -ne $result.VMCIService -and $result.VMCIService.Start -ne 4) { throw 'VMCI service must be disabled before package removal.' }
            if ($null -ne $result.VMCIService -and $result.VMCIService.State -eq 'Running') { throw 'VMCI service still running. Reboot on Proxmox before package removal.' }
            $null=Assert-VmciInf $VmciPublishedInf
            if (-not $PSCmdlet.ShouldProcess($VmciPublishedInf,'Remove verified vmci.inf package using OS-compatible pnputil /delete-driver (no force)')) { $result.Success=$true; $result.Message='No action (WhatIf or confirmation declined).'; break }
            $result.Attempted=$true
            $result.VmciDriverRemovalAttempted=$true
            $result.ExitCode=Remove-VmciDriverVerified $VmciPublishedInf
            $result.VmciDriverRemoved=$true
            $result.VerificationPassed=($null -eq (Get-VmciPackage $VmciPublishedInf))
            $result.Success=$result.VerificationPassed
            $result.Message=if($result.Success){'Verified VMCI driver package removed.'}else{'Driver package may remain; verify manually.'}
            if (-not $result.Success) { $exitCode=3 }
            break
        }
    }
} catch {
    $result.Success=$false; $result.Message=$_.Exception.Message; $exitCode=1
}
try { Emit-Result $result } catch { [Console]::Error.WriteLine("Cannot write JSON: $($_.Exception.Message)"); exit 1 }
exit $exitCode

        } }
        default { throw 'Unknown embedded companion.' }
    }
}

function Get-EmbeddedTemplate([string]$Name) {
    switch -CaseSensitive ($Name) {
        'FirstBoot' { return (@'
# BareProx post-migration first-boot runner. Auto-generated by BareProx.GuestPrep.
# Requires Windows PowerShell 5.1. No internet access or external .ps1 helpers required.
# Copyright (C) 2025-2026 Tobias Modig; AGPL-3.0-or-later.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$guestPrep = __EXE__
$networkJson = __NETWORK__
$storageJson = __STORAGE__
$explicitMapping = __MAPPING__
$cleanupWorkDir = __WORKDIR__
$selectedOperations = __SELECTION__
$removeHardware = __REMOVE_HARDWARE__
$removeVmci = __REMOVE_VMCI__
$toolsRemoved = __TOOLS_REMOVED__
$uninstallSelected = $toolsRemoved
$runId = __RUN_ID__
$deferVirtio = __DEFER_VIRTIO__
$taskName = 'BareProx-PostMigration'
$stateDir = Join-Path $env:ProgramData 'BareProx\PostMigration'
New-Item -Path $stateDir -ItemType Directory -Force | Out-Null
$log = Join-Path $stateDir 'first-boot.log'
$statusFile = Join-Path $stateDir 'status.json'
if ($runId) {
    $oldRunId = $null
    if (Test-Path -LiteralPath $statusFile -PathType Leaf) {
        try { $oldRunId = (Get-Content -LiteralPath $statusFile -Raw | ConvertFrom-Json).RunId } catch { }
    }
    if ($oldRunId -cne $runId -and (Test-Path -LiteralPath $log -PathType Leaf)) {
        Move-Item -LiteralPath $log -Destination ($log + '.' + [guid]::NewGuid().ToString('N') + '.previous') -ErrorAction Stop
    }
}
# Nonfatal post-boot repair problems remain visible in both status.json and
# first-boot.log. Do not reinterpret them as verified storage reconciliation.
$warnings = (New-Object 'System.Collections.Generic.List[string]')
# Persist checked guest-stage outcomes in status.json, not merely in log text.
$checks = [ordered]@{ storage = 'pending'; network = 'pending'; 'cleanup-vmware' = 'pending' }
# Guest-local hashes of preparation bytes observed when the Proxmox task starts.
# status.json retains them after the staging directory is archived/removed.
$inputDigests = [ordered]@{}
# Per-stage input hashes are captured immediately before the exact GuestPrep
# operation; output hashes are captured only AFTER GuestPrep's own checks pass.
# Both remain guest-local reports, not trusted server-side attestation.
$stageInputDigests = [ordered]@{}
$stageOutputDigests = [ordered]@{}
function Record-InputDigest([string]$name,[string]$file) {
    if (-not $file) { return }
    try {
        $info = Get-Item -LiteralPath $file -ErrorAction Stop
        if ($info.PSIsContainer -or $info.Length -le 0 -or $info.Length -gt 8388608) {
            throw 'Input file missing or outside supported size'
        }
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256 -ErrorAction Stop).Hash
        if ($hash -cnotmatch '^[0-9A-F]{64}$') { throw 'Invalid SHA256 digest' }
        $inputDigests[$name] = [ordered]@{ ByteLength = [long]$info.Length; Sha256 = $hash }
    } catch {
        # Fingerprinting is observational; preserve GuestPrep stage behavior.
        $inputDigests[$name] = [ordered]@{ State = 'unavailable' }
    }
}
function Record-StageInput([string]$name,[string]$file) {
    Record-InputDigest $name $file
    if ($inputDigests.Contains($name)) { $stageInputDigests[$name] = $inputDigests[$name] }
}
function Record-StageOutput([string]$name,[string]$file) {
    try {
        $info = Get-Item -LiteralPath $file -ErrorAction Stop
        if ($info.PSIsContainer -or $info.Length -le 0 -or $info.Length -gt 2097152) {
            throw 'Stage result outside supported hash bound'
        }
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256 -ErrorAction Stop).Hash
        if ($hash -cnotmatch '^[0-9A-F]{64}$') { throw 'Invalid stage result digest' }
        $stageOutputDigests[$name] = [ordered]@{ ByteLength = [long]$info.Length; Sha256 = $hash }
    } catch {
        $stageOutputDigests[$name] = [ordered]@{ State = 'unavailable' }
    }
}
function Log([string]$msg) { Add-Content -LiteralPath $log -Value ('{0} {1}' -f (Get-Date -Format o),$msg) -Encoding UTF8 }
function SaveStatus([string]$stage,[bool]$success,[string]$message) {
    $json = @{ UpdatedUtc=[datetime]::UtcNow.ToString('o'); Stage=$stage; Success=$success; Message=$message;
        Warnings=@($warnings.ToArray()); Checks=$checks; InputDigests=$inputDigests;
        StageInputDigests=$stageInputDigests; StageOutputDigests=$stageOutputDigests;
        SelectionVersion=$(if ($null -eq $selectedOperations) { 1 } else { 2 }); SelectedOperations=$selectedOperations; RunId=$runId } | ConvertTo-Json -Depth 6
    [IO.File]::WriteAllText($statusFile,$json,(New-Object Text.UTF8Encoding($false)))
}
function Record-Warning([string]$stage,[string]$message) {
    $detail = ('{0}: {1}' -f $stage,$message).Trim()
    if ($detail.Length -gt 1600) { $detail = $detail.Substring(0,1600) }
    [void]$warnings.Add($detail)
    if ($checks.Contains($stage)) { $checks[$stage] = 'warning' }
    Log "WARNING: $detail"
    SaveStatus 'running-with-warnings' $false $detail
}
function Observe-SourceToolsUninstall {
    if (-not $uninstallSelected) { return }
    # Best-effort source report is carried on the same staged disk. It is NOT
    # proof of uninstallation; missing/incomplete evidence is a warning.
    $sourceReport = Join-Path (Split-Path -Parent $guestPrep) 'autoprep-result.json'
    if (-not (Test-Path -LiteralPath $sourceReport -PathType Leaf)) {
        Record-Warning 'vmware-tools' 'Source uninstall result was not available; inspect VMware Tools on the migrated guest.'
        return
    }
    try {
        $info = Get-Item -LiteralPath $sourceReport -ErrorAction Stop
        if ($info.Length -le 0 -or $info.Length -gt 131072) { throw 'Source report exceeds allowed size.' }
        $cutover = Get-Content -LiteralPath $sourceReport -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
        if ($cutover.Phase -cne 'FinalCutover') { throw 'No matching final-cutover phase.' }
        $stages = @($cutover.Stages | Where-Object { $_.Name -ceq 'vmware-tools' })
        if ($stages.Count -ne 1) { throw 'VMware Tools stage outcome is missing or ambiguous.' }
        if ($stages[0].Success -isnot [bool] -or -not $stages[0].Success) {
            $message = [string]$stages[0].Message
            if (-not $message) { $message = 'Uninstall not verified.' }
            Record-Warning 'vmware-tools' $message
        }
        foreach ($message in @($cutover.Warnings)) {
            if (-not [string]::IsNullOrWhiteSpace([string]$message)) {
                Record-Warning 'vmware-tools' ([string]$message)
            }
        }
    } catch {
        Record-Warning 'vmware-tools' ('Cannot verify source uninstall receipt: ' + $_.Exception.Message)
    }
}
function Archive-And-CleanupWorkingDirectory {
    if (-not $cleanupWorkDir) { Log 'No working-directory deletion requested.'; return }
    $folder = [IO.Path]::GetFullPath($cleanupWorkDir).TrimEnd([char]92, '/')
    if (-not (Test-Path -LiteralPath $folder -PathType Container)) { Log "Working directory already absent: $folder"; return }
    $root = [IO.Path]::GetPathRoot($folder)
    if ($folder.Length -le $root.Length) { throw 'Refusing deletion of volume root.' }
    if ($folder -ine ([IO.Path]::GetFullPath((Split-Path -Parent $PSCommandPath)).TrimEnd([char]92, '/')) -or
        $folder -ine ([IO.Path]::GetFullPath((Split-Path -Parent $guestPrep)).TrimEnd([char]92, '/'))) {
        throw 'Workdir differs from the script or executable directory.'
    }
    foreach ($protected in @($env:WINDIR,$env:ProgramData,$env:ProgramFiles,$env:USERPROFILE)) {
        if ($protected -and $folder -ieq $protected.TrimEnd([char]92, '/')) { throw "Protected working directory: $folder" }
    }
    if (Test-Path -LiteralPath (Join-Path $folder '.git')) { throw 'Git checkout detected; refusing deletion.' }
    $files = @(Get-ChildItem -LiteralPath $folder -Recurse -Force -ErrorAction Stop)
    if (@($files | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) {
        throw 'Working directory contains junctions or symlinks; refusing deletion.'
    }
    $archive = Join-Path $stateDir ('Archive\' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffffff'))
    [IO.Directory]::CreateDirectory($archive) | Out-Null
    $relevant = @($files | Where-Object { -not $_.PSIsContainer -and $_.Extension -in @('.json','.log','.ps1') })
    foreach ($file in $relevant) {
        $relative = $file.FullName.Substring($folder.Length).TrimStart([char]92, '/')
        $target = Join-Path $archive $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target -ErrorAction Stop
        if ((Get-Item -LiteralPath $target -ErrorAction Stop).Length -ne $file.Length) {
            throw "Archive verification failed: $relative"
        }
    }
    $manifest = [ordered]@{ ArchivedUtc = [DateTime]::UtcNow.ToString('o'); Source = $folder;
        Destination = $archive; Files = @($relevant | ForEach-Object { $_.FullName.Substring($folder.Length).TrimStart([char]92, '/') }) }
    [IO.File]::WriteAllText((Join-Path $archive 'manifest.json'), ($manifest | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))
    Log "Archived $($relevant.Count) JSON/log/script files to $archive"
    # User explicitly authorized deletion of the ENTIRE directory, including installers and other files.
    Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction Stop
    if (Test-Path -LiteralPath $folder) { throw "Working directory still exists: $folder" }
    Log "Deleted working directory $folder"
}
function Assert-Qemu {
    $vm = Get-CimInstance Win32_ComputerSystem
    $mfg=[string]$vm.Manufacturer; $model=[string]$vm.Model
    if ($mfg -match 'VMware' -or $model -match 'VMware') { SaveStatus 'waiting-for-proxmox' $false 'Source still running under VMware.'; Log 'Source still on VMware; waiting for Proxmox first boot.'; exit 0 }
    if (-not ($mfg -match 'QEMU|Red Hat|KVM' -or $model -match 'QEMU|KVM|Standard PC.*Q35')) { SaveStatus 'waiting-for-proxmox' $false "Unknown platform $mfg / $model"; Log "Unexpected platform $mfg / $model; waiting."; exit 0 }
}
function Get-HealthyVirtioScsiCount {
    if (Get-Command -Name 'Get-PnpDevice' -ErrorAction SilentlyContinue) {
        return @(Get-PnpDevice -PresentOnly -Class SCSIAdapter -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -match '^PCI\\VEN_1AF4&DEV_(1004|1048)&' -and $_.Status -eq 'OK' }).Count
    }
    # Windows Server 2012 R2 has no PnpDevice module: use present PnP entities
    # of the SCSI adapter class with no Configuration Manager problem.
    return @(Get-CimInstance Win32_PnPEntity -ErrorAction SilentlyContinue | Where-Object { [string]$_.PNPDeviceID -match '^PCI\\VEN_1AF4&DEV_(1004|1048)&' -and [string]$_.ClassGuid -ieq '{4d36e97b-e325-11ce-bfc1-08002be10318}' -and $_.ConfigManagerErrorCode -eq 0 }).Count
}
function Test-GuestPrepPhantomController {
    if (Get-Command -Name 'Get-PnpDevice' -ErrorAction SilentlyContinue) {
        return @(Get-PnpDevice | Where-Object { $_.InstanceId -match '^ROOT\\VIOSCSI\\' }).Count -gt 0
    }
    # Present and non-present device instances are both registered under Enum.
    $key = 'HKLM:\SYSTEM\CurrentControlSet\Enum\ROOT\VIOSCSI'
    if (-not (Test-Path -LiteralPath $key)) { return $false }
    return @(Get-ChildItem -LiteralPath $key -ErrorAction Stop).Count -gt 0
}
# Free the captured source NIC alias without deleting retained hardware.
# Ghost connections may not be exposed by Get-NetAdapter. Match the exact
# source interface GUID and require a registered, non-present network device.
function Rename-RetainedSourceNic($mapping, $destination, $capture, $allMappings) {
    $sourceMac = ([string]$mapping.SourceMac).ToUpperInvariant() -replace '[^0-9A-F]',''
    if ($sourceMac -cnotmatch '^[0-9A-F]{12}$') { throw 'Invalid source MAC for retained NIC naming.' }
    $source = @($capture.NetworkAdaptersByMac.PSObject.Properties | Where-Object {
        ($_.Name.ToUpperInvariant() -replace '[^0-9A-F]','') -ceq $sourceMac
    } | ForEach-Object { $_.Value })
    if ($source.Count -ne 1 -or [string]$source[0].Name -cne [string]$mapping.SourceName) {
        throw 'Retained NIC does not uniquely match the source capture.'
    }
    $sourceGuid = [guid]::Empty
    $destGuid = [guid]::Empty
    if (-not [guid]::TryParse([string]$source[0].InterfaceGuid,[ref]$sourceGuid) -or $sourceGuid -eq [guid]::Empty -or
        -not [guid]::TryParse([string]$destination.InterfaceGuid,[ref]$destGuid) -or $destGuid -eq [guid]::Empty) {
        throw 'Missing source or destination interface GUID.'
    }
    if ($sourceGuid -eq $destGuid) { return }
    $root = 'HKLM:\SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}'
    $key = Join-Path (Join-Path $root $sourceGuid.ToString('B')) 'Connection'
    if (-not (Test-Path -LiteralPath $key -PathType Container)) { return }
    $connection = Get-ItemProperty -LiteralPath $key -ErrorAction Stop
    $wanted = [string]$mapping.SourceName
    # Already renamed, or no longer owns the original alias.
    if ([string]$connection.Name -ine $wanted) { return }
    $id = [string]$connection.PnpInstanceID
    if ($id -notmatch '^PCI\\(?:VEN_15AD&|VEN_8086&DEV_(?:100E|10D3)&)[A-Z0-9_&]+\\[A-Z0-9_&]+$') {
        throw 'Captured retained connection does not identify a supported VMware NIC.'
    }
    # Configuration Manager lookup works on Server 2012 R2 as well as newer
    # Windows. Never infer absence from a disconnected NIC or a failed query.
    if (-not ('BareProx.RetainedNicPresence' -as [type])) {
        Add-Type -TypeDefinition @"
using System.Runtime.InteropServices;
namespace BareProx {
    public static class RetainedNicPresence {
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
        public static bool IsAbsent(string id) {
            uint node;
            // CR_NO_SUCH_DEVNODE, then CM_LOCATE_DEVNODE_PHANTOM.
            return CM_Locate_DevNodeW(out node, id, 0) == 0x0D &&
                   CM_Locate_DevNodeW(out node, id, 1) == 0;
        }
    }
}
"@
    }
    $deviceKey = Join-Path 'HKLM:\SYSTEM\CurrentControlSet\Enum' $id
    if ((Get-ItemProperty -LiteralPath $deviceKey -ErrorAction Stop).ClassGUID -ine '{4d36e972-e325-11ce-bfc1-08002be10318}' -or
        -not [BareProx.RetainedNicPresence]::IsAbsent($id)) {
        throw 'Retained source NIC is present or its absence could not be verified.'
    }
    $occupied = @{}
    foreach ($entry in @(Get-ChildItem -LiteralPath $root -ErrorAction Stop)) {
        $otherKey = Join-Path $entry.PSPath 'Connection'
        if (Test-Path -LiteralPath $otherKey -PathType Container) {
            $other = Get-ItemProperty -LiteralPath $otherKey -ErrorAction Stop
            if ($other.PSObject.Properties['Name'] -and $other.Name) { $occupied[[string]$other.Name] = $true }
        }
    }
    foreach ($adapter in @(Get-NetAdapter -IncludeHidden -ErrorAction Stop)) { $occupied[[string]$adapter.Name] = $true }
    foreach ($otherMapping in @($allMappings)) { $occupied[[string]$otherMapping.SourceName] = $true }
    $newName = $wanted + '.old'
    for ($suffix = 2; $occupied.ContainsKey($newName); $suffix++) {
        if ($suffix -gt 1000) { throw 'No available retained NIC name.' }
        $newName = $wanted + '.old' + $suffix
    }
    # Change only the existing Name value of the exact ghost connection.
    $current = Get-ItemProperty -LiteralPath $key -ErrorAction Stop
    if ([string]$current.PnpInstanceID -ine $id -or [string]$current.Name -ine $wanted -or
        -not [BareProx.RetainedNicPresence]::IsAbsent($id)) {
        throw 'Retained connection identity or presence changed before rename.'
    }
    Set-ItemProperty -LiteralPath $key -Name Name -Value $newName -ErrorAction Stop
    if ([string](Get-ItemProperty -LiteralPath $key -ErrorAction Stop).Name -cne $newName) {
        throw 'Windows did not retain the old NIC name.'
    }
    Log ("Retained VMware NIC '{0}' renamed to '{1}'." -f $wanted,$newName)
}
function Invoke-Stage([string]$name,[string[]]$argv,[scriptblock]$verify) {
    $file = Join-Path $stateDir ($name + '.json')
    # Stage inputs are observed after their final argument selection and
    # immediately before the original mutating GuestPrep command runs.
    if ($name -eq 'storage') {
        Record-StageInput 'storage' $storageJson
    } elseif ($name -eq 'network') {
        Record-StageInput 'network' $networkJson
        if ($mapping) { Record-StageInput 'mapping' $mapping }
    }
    SaveStatus $name $false "Running $name"
    Log "START $name"
    if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force }
    # Avoid treating redirected native stderr as a terminating PowerShell error.
    $previousEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $output = & $guestPrep @argv --output $file 2>&1 | Out-String
        $exitCode = $LASTEXITCODE
    } finally { $ErrorActionPreference = $previousEap }
    Log "$name exit=$exitCode output=$($output.Trim())"
    if (-not (Test-Path -LiteralPath $file)) { throw "$name did not produce JSON (exit $exitCode). Output: $($output.Trim())" }
    $result = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    if ($exitCode -ne 0 -or -not $result.Success) { throw "$name failed (exit $exitCode): $($result.Message); details: $file" }
    if (-not (& $verify $result)) { throw "$name verification failed: $($result.Message); details: $file" }
    Record-StageOutput $name $file
    Log "VERIFIED $name"
    if ($checks.Contains($name)) { $checks[$name] = 'ok' }
    SaveStatus $name $true "Verified $name"
}
try {
    Assert-Qemu
    Record-InputDigest 'network' $networkJson
    Record-InputDigest 'storage' $storageJson
    Record-InputDigest 'mapping' $explicitMapping
    if (-not (Test-Path -LiteralPath $guestPrep -PathType Leaf)) { throw "GuestPrep EXE not found: $guestPrep" }
    # Allow Plug-and-Play and storage services to settle after boot.
    $ready=$false
    for($i=0; $i -lt 16; $i++) {
        if((Get-HealthyVirtioScsiCount) -gt 0) { $ready=$true; break }
        Start-Sleep -Seconds 15
    }
    if (-not $ready) { throw 'No healthy real VirtIO SCSI PCI controller became available within four minutes.' }
    Log 'Real VirtIO SCSI controller verified.'
    Observe-SourceToolsUninstall
    $vmwareToolsService = Get-Service VMTools -ErrorAction SilentlyContinue
    if ($uninstallSelected -and $vmwareToolsService) {
        Record-Warning 'vmware-tools' 'VMTools service remains installed. Migration continues; remove VMware Tools manually after boot.'
        # This is NOT an observed uninstall success. Allow only the independent,
        # protected GuestPrep phantom-device cleanup below.
        $toolsRemoved = $false
    }

    # Storage reconciliation is best-effort AFTER the original disk-safety
    # checks. A read-only/missing/ambiguous disk must NEVER be unlocked,
    # remapped, reformatted or assumed correct. But it must not prevent
    # independent network/device cleanup and first-boot task completion.
    if ($storageJson) {
        try {
            if (-not (Test-Path -LiteralPath $storageJson -PathType Leaf)) { throw "Storage capture missing: $storageJson" }
            Invoke-Stage 'storage' @('restore-storage','--capture-json',$storageJson,'--apply','--yes') {
                param($r)
                return $r.Success -eq $true -and $r.Applied -eq $true -and
                    $r.DisksVerified -ge 1
            }
        } catch {
            Record-Warning 'storage' $_.Exception.Message
            # Keep storage.json and the original disk guard evidence intact.
            # Continue ONLY independent post-boot stages, never retry an
            # ambiguous disk operation on the same boot.
        }
    } else { $checks['storage'] = 'skipped'; Log 'No --storage-json supplied; storage reconciliation skipped (legacy task).' }

    if ($networkJson) {
        if (-not (Test-Path -LiteralPath $networkJson -PathType Leaf)) { throw "Network capture missing: $networkJson" }
        $mapping = $explicitMapping
        if (-not $mapping) {
            $dir = Split-Path -Parent $networkJson
            foreach($candidate in @((Join-Path $dir 'mac-table.json'),(Join-Path $dir 'mac-mapping.json'),(Join-Path (Split-Path -Parent $PSCommandPath) 'mac-table.json'),(Join-Path (Split-Path -Parent $PSCommandPath) 'mac-mapping.json'))) {
                if (Test-Path -LiteralPath $candidate -PathType Leaf) { $mapping=$candidate; break }
            }
        }
        $netArgs = @('restore-network','--network-json',$networkJson,'--apply','--yes')
        if ($mapping) {
            if (-not $inputDigests.Contains('mapping')) { Record-InputDigest 'mapping' $mapping }
            if (-not (Test-Path -LiteralPath $mapping -PathType Leaf)) { throw "Explicit MAC mapping missing: $mapping" }
            $netArgs += @('--mapping-json',$mapping)
            $rawMap = Get-Content -LiteralPath $mapping -Raw -Encoding UTF8 | ConvertFrom-Json
            $mapList = if ($rawMap -is [array]) { @($rawMap) } else { @($rawMap.NetworkMappings) }
            if ($mapList.Count -eq 0 -or @($mapList | Where-Object { -not $_.SourceMac -or -not $_.DestinationMac }).Count -gt 0) { throw "Invalid MAC mapping file (expected SourceMac/DestinationMac entries): $mapping" }
            Log "Using MAC mapping: $mapping"
        } else { Log 'No MAC mapping file; restore will match source and destination MAC exactly.' }
        Invoke-Stage 'network' $netArgs {
            param($r)
            if (-not $r.Success -or @($r.Errors).Count -ne 0) { return $false }
            foreach ($adapter in @($r.Mappings)) {
                $idx = [int]$adapter.InterfaceIndex
                if ($adapter.DHCP -eq 'Enabled') {
                    # A lease and its gateway/DNS options may be absent or different after migration.
                    $ipv4 = Get-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv4 -ErrorAction Stop
                    if ([string]$ipv4.Dhcp -ne 'Enabled') { return $false }
                } else {
                    $actual = @(Get-NetIPAddress -InterfaceIndex $idx -AddressFamily IPv4 -ErrorAction Stop |
                        ForEach-Object { '{0}/{1}' -f $_.IPAddress,$_.PrefixLength })
                    foreach ($ip in @($adapter.IPv4)) { if ($ip -notin $actual) { return $false } }
                    $routes = @(Get-NetRoute -InterfaceIndex $idx -AddressFamily IPv4 -ErrorAction Stop |
                        Where-Object { $_.DestinationPrefix -eq '0.0.0.0/0' } |
                        ForEach-Object { $_.NextHop })
                    foreach ($gw in @($adapter.DefaultGateways)) { if ($gw -notin $routes) { return $false } }
                    if (@($adapter.DnsServers).Count -gt 0) {
                        $dns = @(Get-DnsClientServerAddress -InterfaceIndex $idx -AddressFamily IPv4 -ErrorAction Stop |
                            ForEach-Object { $_.ServerAddresses })
                        foreach ($server in @($adapter.DnsServers)) { if ($server -notin $dns) { return $false } }
                    }
                }
                $bindings = @(Get-NetAdapterBinding -Name $adapter.DestinationName -ComponentID ms_tcpip6 -ErrorAction Stop)
                if ($bindings.Count -ne 1 -or [bool]$bindings[0].Enabled -ne [bool]$adapter.IPv6Enabled) { return $false }
                foreach ($binding in @($adapter.PortableBindings)) {
                    if (-not $binding.Available) { return $false }
                    $observed = @(Get-NetAdapterBinding -Name $adapter.DestinationName -ComponentID $binding.ComponentId -ErrorAction Stop)
                    if ($observed.Count -ne 1 -or [bool]$observed[0].Enabled -ne [bool]$binding.Enabled) { return $false }
                }
                $client = @(Get-DnsClient -InterfaceIndex $idx -ErrorAction Stop)
                if ($client.Count -ne 1 -or
                    [string]$client[0].ConnectionSpecificSuffix -ine [string]$adapter.DnsSuffix -or
                    [bool]$client[0].RegisterThisConnectionsAddress -ne [bool]$adapter.DnsRegister -or
                    [bool]$client[0].UseSuffixWhenRegistering -ne [bool]$adapter.DnsUseSuffix) { return $false }
                if ($adapter.IPv6Enabled) {
                    $actualV6 = @(Get-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv6 -ErrorAction Stop)
                    if ($actualV6.Count -ne 1 -or [string]$actualV6[0].Dhcp -ne [string]$adapter.IPv6Policy.Dhcp -or
                        [string]$actualV6[0].RouterDiscovery -ne [string]$adapter.IPv6Policy.RouterDiscovery -or
                        [int]$actualV6[0].NlMtu -ne [int]$adapter.IPv6Policy.Mtu) { return $false }
                    if ($adapter.IPv6Policy.AutoMetric -eq 'Disabled' -and
                        [uint32]$actualV6[0].InterfaceMetric -ne [uint32]$adapter.IPv6Policy.Metric) { return $false }
                    $manualV6 = @(Get-NetIPAddress -InterfaceIndex $idx -AddressFamily IPv6 -ErrorAction Stop |
                        Where-Object { $_.PrefixOrigin -eq 'Manual' -and -not $_.IPAddress.StartsWith('fe80:', [StringComparison]::OrdinalIgnoreCase) } |
                        ForEach-Object { '{0}/{1}' -f $_.IPAddress, $_.PrefixLength })
                    foreach ($address in @($adapter.IPv6Addresses)) {
                        if ($address -notin $manualV6) { return $false }
                    }
                    $gatewaysV6 = @(Get-NetRoute -InterfaceIndex $idx -AddressFamily IPv6 -ErrorAction Stop |
                        Where-Object { $_.DestinationPrefix -eq '::/0' } | ForEach-Object { $_.NextHop })
                    foreach ($gateway in @($adapter.IPv6Gateways)) {
                        if ($gateway -notin $gatewaysV6) { return $false }
                    }
                    if (@($adapter.IPv6DnsServers).Count -gt 0 -and $adapter.DHCP -eq 'Disabled') {
                        $dnsV6 = @(Get-DnsClientServerAddress -InterfaceIndex $idx -AddressFamily IPv6 -ErrorAction Stop |
                            ForEach-Object { @($_.ServerAddresses) })
                        foreach ($server in @($adapter.IPv6DnsServers)) {
                            if ($server -notin $dnsV6) { return $false }
                        }
                    }
                }
            }
            return $true
        }
    } else { $checks['network'] = 'skipped'; Log 'No --network-json supplied; network restoration skipped.' }

    if ($removeHardware -or $removeVmci) {
        if ($vmwareToolsService) {
            # VMware Tools may own live devices. Never force-remove them from
            # a guest where uninstall is incomplete.
            Record-Warning 'cleanup-vmware' 'Skipped VMware device/VMCI cleanup because VMware Tools is still installed.'
        } else {
            $cleanupArgs = @('cleanup-vmware','--apply','--yes')
            if ($removeVmci) { $cleanupArgs += '--cleanup-vmci-driver' }
            if ($null -ne $selectedOperations) {
                if (-not $removeHardware) { $cleanupArgs += '--vmci-only' }
                if (-not $removeVmci) { $cleanupArgs += '--keep-vmci' }
            }
            Log ('VMware cleanup request: remove hardware={0}; remove VMCI={1}; command flags={2}' -f
                $removeHardware,$removeVmci,($cleanupArgs -join ' '))
            try {
                Invoke-Stage 'cleanup-vmware' $cleanupArgs {
                    param($r) $r.VerificationPassed -eq $true -and
                        ($null -eq $selectedOperations -or
                            ($r.VmciRemovalRequested -is [bool] -and $r.VmciRemovalRequested -eq $removeVmci -and
                             $r.RemoveDevicesRequested -is [bool] -and $r.RemoveDevicesRequested -eq $removeHardware)) -and
                        ((-not $removeHardware) -or @($r.RemainingDevices).Count -eq 0) -and
                        ((-not $removeVmci) -or ((-not $r.VmciPublishedInf -or $r.VmciDriverRemoved -eq $true) -and
                            $r.VmciServiceRemoved -eq $true -and $null -eq (Get-Service vmci -ErrorAction SilentlyContinue)))
                }
            } catch {
                Record-Warning 'cleanup-vmware' $_.Exception.Message
            }
        }
    } else {
        $checks['cleanup-vmware'] = 'skipped'
        Log 'VMware hardware and VMCI removal not selected; skipped.'
    }
    $phantomArgs = @('cleanup-guestprep','--apply','--yes')
    if ($null -ne $selectedOperations -and -not $toolsRemoved) { $phantomArgs += '--allow-vmware-tools' }
    Invoke-Stage 'cleanup-guestprep' $phantomArgs {
        param($r) $r.VerificationPassed -eq $true -and @($r.RemainingGuestPrepDevices).Count -eq 0 -and $r.HealthyVirtioScsiControllers -ge 1
    }
    # Apply source NIC names after verified network restoration and cleanup.
    # When VMware hardware is retained, release the captured old NIC aliases first.
    if ($checks['network'] -eq 'ok') {
        $networkReceiptPath = Join-Path $stateDir 'network.json'
        if (-not (Test-Path -LiteralPath $networkReceiptPath -PathType Leaf)) {
            Record-Warning 'network-names' 'Verified network restore report is missing; NIC names were not changed.'
        } else {
            try {
                $networkReceipt = Get-Content -LiteralPath $networkReceiptPath -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($networkReceipt.Success -ne $true -or @($networkReceipt.Mappings).Count -lt 1) {
                    throw 'Network report has no verified NIC mappings.'
                }
                $sourceCapture = $null
                if (-not $removeHardware) {
                    $sourceCapture = Get-Content -LiteralPath $networkJson -Raw -Encoding UTF8 | ConvertFrom-Json
                }
                foreach ($nameMapping in @($networkReceipt.Mappings)) {
                    $wanted = [string]$nameMapping.SourceName
                    $mac = ([string]$nameMapping.DestinationMac).ToUpperInvariant() -replace '[^0-9A-F]',''
                    $idx = [int]$nameMapping.InterfaceIndex
                    try {
                        if ([string]::IsNullOrWhiteSpace($wanted)) {
                            throw 'Source adapter name was not captured.'
                        }
                        # Keep exact destination identity matching; never rename
                        # unrelated adapters to resolve a name collision.
                        $target = @(Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object {
                            $_.ifIndex -eq $idx -and
                            (([string]$_.MacAddress).ToUpperInvariant() -replace '[^0-9A-F]','') -ceq $mac
                        })
                        if ($target.Count -ne 1) {
                            throw 'Destination adapter index/MAC no longer matches the network mapping.'
                        }
                        if (-not $removeHardware) {
                            Rename-RetainedSourceNic $nameMapping $target[0] $sourceCapture $networkReceipt.Mappings
                        }
                        if ([string]$target[0].Name -ceq $wanted) {
                            Log ("Windows NIC already named '{0}' on {1}." -f $wanted,$nameMapping.DestinationMac)
                            continue
                        }
                        Rename-NetAdapter -InputObject $target[0] -NewName $wanted -Confirm:$false -ErrorAction Stop | Out-Null
                        $verified = @(Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object {
                            $_.ifIndex -eq $idx -and
                            (([string]$_.MacAddress).ToUpperInvariant() -replace '[^0-9A-F]','') -ceq $mac -and
                            $_.Name -ceq $wanted
                        })
                        if ($verified.Count -ne 1) {
                            throw 'Windows did not retain the requested NIC name.'
                        }
                        Log ("Restored Windows NIC name '{0}' on {1}." -f $wanted,$nameMapping.DestinationMac)
                    } catch {
                        Record-Warning 'network-names' ("NIC {0} could not restore name '{1}': {2}" -f
                            $nameMapping.DestinationMac,$wanted,$_.Exception.Message)
                    }
                }
            } catch {
                Record-Warning 'network-names' ("NIC naming failed: {0}" -f $_.Exception.Message)
            }
        }
    }
    # Independent final verification, before removing the scheduled task.
    if ((Get-HealthyVirtioScsiCount) -lt 1) { throw 'Final verification: no healthy VirtIO SCSI controllers.' }
    if (Test-GuestPrepPhantomController) { throw 'Final verification: GuestPrep phantom controller remains.' }
    $tools = Get-Service VMTools -ErrorAction SilentlyContinue
    if ($uninstallSelected -and $tools -and -not $vmwareToolsService) {
        Record-Warning 'vmware-tools' 'VMTools service remains after cutover; uninstall verification failed.'
    }
    $vmci = Get-Service vmci -ErrorAction SilentlyContinue
    if ($removeVmci -and $vmci) {
        Record-Warning 'cleanup-vmware' 'VMCI service still registered; cleanup requires manual review.'
    }
    $agent = Get-Service QEMU-GA -ErrorAction SilentlyContinue
    if (-not $agent -or $agent.Status -ne 'Running') { throw 'Final verification: QEMU Guest Agent is not running.' }
    Log 'All stages verified; removing startup task.'
    & (Join-Path $env:WINDIR 'System32\schtasks.exe') /Delete /TN $taskName /F | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Scheduled task deletion failed with exit code $LASTEXITCODE" }
    if ($warnings.Count -gt 0 -or $deferVirtio) {
        # Preserve original capture, uninstall evidence and helper for operator
        # review. Independent boot-critical checks succeeded, but optional
        # operations were not certified successful.
        Log 'WARNING: Staging directory preserved for post-migration warning review.'
        SaveStatus 'complete' $true ("Independent boot-critical stages verified; {0} warning(s) remain. Staging preserved for manual review." -f $warnings.Count)
        Log ("COMPLETE WITH WARNINGS: {0} warning(s); task removed; review status.json and first-boot.log." -f $warnings.Count)
    } else {
        Archive-And-CleanupWorkingDirectory
        SaveStatus 'complete' $true 'Post-migration stages verified; task removed; working directory cleanup completed.'
        Log 'SUCCESS: all stages verified and task removed.'
    }
} catch {
    $message = $_.Exception.Message
    Log "FAILED: $message"
    SaveStatus 'failed' $false $message
    # Keep startup task registered for a possible next-boot retry. Never reboot automatically.
    exit 1
}
'@ + "`n") }
        'D4Network' { return (@'
# BareProx D4 isolated network first-boot runner; AGPL-3.0-only.
$ErrorActionPreference = 'Stop'
$guestPrep = __EXE__
$networkJson = __NETWORK__
$mappingJson = __MAPPING__
$attemptNonce = __NONCE__
$stateDir = Join-Path $env:ProgramData 'BareProx\PostMigration'
[IO.Directory]::CreateDirectory($stateDir) | Out-Null
$status = Join-Path $stateDir ('d4-network-' + $attemptNonce + '.json')
$result = Join-Path $stateDir ('d4-network-' + $attemptNonce + '-result.json')
function Save-D4NetworkState([string]$stage,[bool]$success,[string]$message) {
    $record = [ordered]@{
        SchemaVersion = 1
        AttemptNonce = $attemptNonce
        UpdatedUtc = [datetime]::UtcNow.ToString('o')
        Stage = $stage
        Success = $success
        Message = $message
    }
    $json = $record | ConvertTo-Json -Depth 4
    if ($stage -eq 'running') {
        # FileMode.CreateNew is an atomic, exclusive one-way claim. Two
        # simultaneous boot-task invocations cannot both begin network
        # restoration or silently replace an earlier attempt receipt.
        $bytes = (New-Object Text.UTF8Encoding($false)).GetBytes($json)
        $handle = [IO.File]::Open($status,[IO.FileMode]::CreateNew,
            [IO.FileAccess]::Write,[IO.FileShare]::None)
        try {
            $handle.Write($bytes,0,$bytes.Length)
            $handle.Flush($true)
        } finally { $handle.Dispose() }
        return
    }
    $temp = $status + '.new'
    [IO.File]::WriteAllText($temp,$json,(New-Object Text.UTF8Encoding($false)))
    Move-Item -LiteralPath $temp -Destination $status -Force
}
try {
    $machine = Get-CimInstance Win32_ComputerSystem -ErrorAction Stop
    $manufacturer = [string]$machine.Manufacturer
    $model = [string]$machine.Model
    if ($manufacturer -match 'VMware' -or $model -match 'VMware') { exit 0 }
    if (-not ($manufacturer -match 'QEMU|Red Hat|KVM' -or $model -match 'QEMU|KVM|Standard PC.*Q35')) {
        throw 'Unknown first-boot hypervisor; no network mutation performed.'
    }
    if (Test-Path -LiteralPath $status -PathType Leaf) {
        throw 'Original D4 network action already started; refuse automatic replay.'
    }
    if (-not (Test-Path -LiteralPath $guestPrep -PathType Leaf) -or
        -not (Test-Path -LiteralPath $networkJson -PathType Leaf) -or
        -not (Test-Path -LiteralPath $mappingJson -PathType Leaf)) {
        throw 'Network first-boot input is missing.'
    }
    # Durable local guest marker before the potentially mutating operation.
    # Migration SQLite remains the authoritative control-plane journal.
    Save-D4NetworkState 'running' $false 'Network restoration attempt started.'
    & "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $guestPrep restore-network --network-json $networkJson --mapping-json $mappingJson --apply --yes --output $result | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw ('GuestPrep network restoration exited ' + $LASTEXITCODE)
    }
    if (-not (Test-Path -LiteralPath $result -PathType Leaf)) {
        throw 'GuestPrep network restoration did not produce a result.'
    }
    $outcome = Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
    if ($outcome.Success -ne $true -or @($outcome.Errors).Count -gt 0) {
        throw 'GuestPrep reported incomplete source network restoration.'
    }
    Save-D4NetworkState 'restored-unverified' $false 'GuestPrep completed; destination NIC/IP/DNS verification still required.'
} catch {
    if (Test-Path -LiteralPath $status -PathType Leaf) {
        Save-D4NetworkState 'review-required' $false ([string]$_.Exception.Message)
    }
    exit 1
}
'@ + "`n") }
        default { throw 'Unknown embedded first-boot template.' }
    }
}

#region Command dispatcher
$output = $null
try {
    if (-not [Environment]::Is64BitProcess) { throw 'Run 64-bit Windows PowerShell.' }
    $editionOs = Get-CimInstance Win32_OperatingSystem
    if ([string]$editionOs.Version -ne '6.3.9600' -or $editionOs.ProductType -notin @(2,3)) { throw 'This GuestPrep edition is for Windows Server 2012 R2 only.' }
    if ($args.Count -eq 3 -and $args[0] -ceq '__embedded-companion') {
        $asset=Get-EmbeddedCompanion ([string]$args[1])
        if (([string]$args[2]).Length -gt 65536) { throw 'Embedded parameter payload oversized.' }
        $json=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([string]$args[2]))
        Assert-GuestPrepJson $json
        $values=$json | ConvertFrom-Json
        if ($values -isnot [pscustomobject]) { throw 'Embedded parameters must be an object.' }
        $parameters=@{}
        foreach ($property in $values.PSObject.Properties) {
            if ($property.Name -cnotmatch '^[A-Za-z][A-Za-z0-9]*$' -or ($property.Value -isnot [bool] -and $property.Value -isnot [string])) { throw 'Invalid embedded parameter.' }
            $parameters.Add($property.Name,$property.Value)
        }
        $global:LASTEXITCODE=0
        & $asset @parameters
        exit $global:LASTEXITCODE
    }
    if ($args.Count -eq 0 -or $args[0] -eq '--help') {
        'BareProx PowerShell GuestPrep'
        'Commands: prepare-scsi, verify-scsi, prepare-all, install-guest-software, verify-guest-software'
        'capture-network, capture-storage, restore-storage, restore-network'
        'detect-vmware-tools, uninstall-vmware-tools, disable-vmci, cleanup-vmware, cleanup-guestprep, remove-vmci-package'
        'autoprep, autoprep-selected, generate-postmigration; D4 network plan/task/evidence commands'
        'Example: .\Invoke-BareProxGuestPrep.ps1 verify-scsi --output C:\test\scsi.json'
        exit 0
    }
    $mode = ([string]$args[0]).ToLowerInvariant()
    $options = @{}
    $flags = @('--apply','--yes','--replace-existing-ipv4','--cleanup-vmci-driver','--vmci-only','--keep-vmci','--allow-vmware-tools','--disable-vmci','--allow-reboot-required','--register','--virtio-scsi','--virtio-drivers','--qemu-agent','--network','--firstboot','--uninstall-vmware-tools','--shutdown','--selected-finalize','--defer-virtio')
    $values = @('--output','--inf','--drivers-msi','--agent-msi','--log-dir','--network-json','--mapping-json','--capture-json','--vmci-inf','--script','--storage-json','--cleanup-workdir','--selected-operations','--workdir','--input','--nonce','--expected-source-sha256','--expected-mapping-sha256','--expected-site-policy-sha256')
    for ($i=1; $i -lt $args.Count; $i++) {
        $key = ([string]$args[$i]).ToLowerInvariant()
        if ($options.ContainsKey($key)) { throw "Duplicate option: $key" }
        if ($flags -contains $key) { $options[$key] = $true }
        elseif ($values -contains $key) {
            if ($i+1 -ge $args.Count -or ([string]$args[$i+1]).StartsWith('--')) { throw "Missing value for $key" }
            $i++; $options[$key] = [string]$args[$i]
        } else { throw "Unknown option: $key" }
    }
    $output = $options['--output']
    $apply = $options.ContainsKey('--apply'); $yes = $options.ContainsKey('--yes')
    if ($apply -ne $yes) { throw 'Use --apply and --yes together.' }
    $allowed = @('--output')
    switch ($mode) {
        { $_ -in @('autoprep','autoprep-selected') } {
            $allowed += @('--virtio-scsi','--inf','--virtio-drivers','--drivers-msi','--qemu-agent','--agent-msi','--network','--firstboot','--uninstall-vmware-tools','--disable-vmci','--shutdown','--selected-finalize','--defer-virtio','--selected-operations','--workdir','--mapping-json','--cleanup-workdir','--apply','--yes')
        }
        'generate-postmigration' { $allowed += @('--defer-virtio','--script','--network-json','--storage-json','--mapping-json','--cleanup-workdir','--selected-operations','--register','--apply','--yes') }
        'verify-network-capture' { $allowed += @('--input','--mapping-json') }
        'verify-postmigration-network-plan' { $allowed += @('--script','--network-json','--mapping-json') }
        { $_ -in @('generate-d4-network-firstboot','verify-d4-network-firstboot','register-d4-network-task','verify-d4-network-task') } {
            $allowed += @('--script','--network-json','--mapping-json')
            if ($mode -eq 'register-d4-network-task') { $allowed += @('--apply','--yes') }
        }
        { $_ -in @('verify-d4-network-firstboot-result','verify-d4-dhcpv4-firstboot-result','verify-d4-dhcpv4-policy','verify-d4-dhcpv4-final-policy','verify-d4-source-network-configuration','verify-d4-network-configuration','verify-d4-site-readiness','retire-d4-network-task','verify-d4-network-task-retired') } {
            $allowed += @('--nonce','--expected-source-sha256','--expected-mapping-sha256')
            if ($mode -eq 'verify-d4-site-readiness') { $allowed += '--expected-site-policy-sha256' }
            if ($mode -eq 'retire-d4-network-task') { $allowed += @('--apply','--yes') }
        }
        'verify-scsi' { }
        'prepare-scsi' { $allowed += '--inf' }
        'prepare-all' { $allowed += @('--inf','--drivers-msi','--agent-msi','--log-dir') }
        'verify-guest-software' { }
        'install-legacy-guest-tools' { $allowed += @('--apply','--yes') }
        'install-guest-software' { $allowed += @('--drivers-msi','--agent-msi','--log-dir','--apply','--yes') }
        'capture-network' { }
        'capture-storage' { }
        'restore-storage' { $allowed += @('--capture-json','--apply','--yes') }
        'restore-network' { $allowed += @('--network-json','--mapping-json','--replace-existing-ipv4','--apply','--yes') }
        'detect-vmware-tools' { }
        'uninstall-vmware-tools' { $allowed += @('--disable-vmci','--allow-reboot-required','--log-dir','--apply','--yes') }
        'disable-vmci' { $allowed += @('--allow-reboot-required','--log-dir','--apply','--yes') }
        'cleanup-vmware' { $allowed += @('--cleanup-vmci-driver','--vmci-only','--keep-vmci','--allow-reboot-required','--log-dir','--apply','--yes') }
        'cleanup-guestprep' { $allowed += @('--allow-vmware-tools','--allow-reboot-required','--log-dir','--apply','--yes') }
        'remove-vmci-package' { $allowed += @('--vmci-inf','--allow-reboot-required','--log-dir','--apply','--yes') }
        default { throw "Unsupported GuestPrep command: $mode." }
    }
    foreach ($key in $options.Keys) { if ($allowed -notcontains $key) { throw "$key is invalid for $mode" } }
    if ($mode -in @('install-guest-software','verify-guest-software')) {
        if (-not $output) { throw 'Independent guest software operations require a unique --output path.' }
        if ([IO.File]::Exists([IO.Path]::GetFullPath($output))) { throw 'Result already exists; refusing to reuse previous operation evidence.' }
    }
    switch ($mode) {
        { $_ -in @('autoprep','autoprep-selected') } {
            if ($mode -eq 'autoprep-selected' -and -not $options['--selected-operations']) { throw 'autoprep-selected requires a saved operation selection.' }
            $result=Invoke-AutoPrep $options
            Write-Result $result $output
            if ($result.Success) { exit 0 }; exit 3
        }
        'verify-network-capture' { Verify-NetworkCapture $options['--input'] $options['--mapping-json']; Write-Result @{ Success=$true; FirstBootVerified=$false } $output; exit 0 }
        'verify-postmigration-network-plan' { Verify-NetworkCapture $options['--network-json'] $options['--mapping-json']; Write-Result (New-FirstBoot $options $true) $output; exit 0 }
        { $_ -in @('generate-d4-network-firstboot','verify-d4-network-firstboot') } {
            Invoke-D4Plan $options ($mode -eq 'verify-d4-network-firstboot')
            Write-Result @{ Success=$true; Mode='D4NetworkFirstBootUnregistered'; Script=$options['--script']; Registered=$false; FirstBootVerified=$false } $output; exit 0
        }
        { $_ -in @('register-d4-network-task','verify-d4-network-task') } {
            if ($mode -eq 'register-d4-network-task' -and -not $apply) { throw 'Task registration requires --apply --yes.' }
            Invoke-D4Task $options ($mode -eq 'register-d4-network-task'); exit 0
        }
        { $_ -in @('retire-d4-network-task','verify-d4-network-task-retired') } {
            if ($mode -eq 'retire-d4-network-task' -and -not $apply) { throw 'Task retirement requires --apply --yes.' }
            Invoke-D4Retirement $options ($mode -eq 'verify-d4-network-task-retired'); exit 0
        }
        { $_ -in @('verify-d4-network-firstboot-result','verify-d4-dhcpv4-firstboot-result','verify-d4-dhcpv4-policy','verify-d4-dhcpv4-final-policy','verify-d4-source-network-configuration','verify-d4-network-configuration','verify-d4-site-readiness') } { Verify-D4Evidence $options $mode; exit 0 }
        'install-legacy-guest-tools' {
            if (-not $apply) { throw 'Legacy guest tools installation requires --apply --yes.' }
            $helper=Require-File (Join-Path $PSScriptRoot 'Invoke-BareProxLegacyWindowsVirtio.ps1')
            $ps=Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
            $run=Invoke-Native $ps (Join-WindowsArguments @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$helper,'-Phase','Install')) 960000
            if ($run.ExitCode -ne 0) { throw "Legacy guest tools installation failed: $($run.Error)" }
            Write-Result ($run.Output | ConvertFrom-Json) $output
            exit 0
        }
        'generate-postmigration' { Write-Result (New-FirstBoot $options) $output; exit 0 }
        { $_ -in @('prepare-scsi','verify-scsi','prepare-all') } {
            if ($mode -eq 'prepare-all') {
                [void](Require-File $options['--drivers-msi']); [void](Require-File $options['--agent-msi'])
            }
            if ($mode -eq 'verify-scsi') { $state = Get-ScsiState } else { $state = Prepare-Scsi $options['--inf'] }
            if ($mode -eq 'prepare-all') {
                if (-not $state.Prepared) { throw 'SCSI preparation did not verify; installers not started.' }
                $logs = $options['--log-dir']; if (-not $logs) { $logs=Join-Path $env:TEMP 'BareProx.GuestPrep' }
                $software = Install-GuestSoftware $options['--drivers-msi'] $options['--agent-msi'] $logs $false
                $state.Prepared = $state.Prepared -and $software.Success
                $state.Actions = $software.Actions
                if ($software.Success) {
                    $state.Message = if ($software.State -eq 'AlreadySatisfied') { 'QEMU Guest Agent and VirtIO drivers already installed and verified; no MSI reinstall.' } else { 'Required guest software verified; installed only missing components and ensured automatic agent startup.' }
                }
            }
            Write-Result $state $output
            if ($state.Prepared) { exit 0 }; exit 3
        }
        'verify-guest-software' {
            $software = Get-GuestSoftware; $scsi = (Get-ScsiState).Prepared
            $ok = $scsi -and $software.DriverPackageInstalled -and $software.AgentServiceInstalled -and $software.AgentAutomaticStart
            $state='Failed'; if ($ok) { $state='Verified' }
            Write-Result ([ordered]@{ Success=$ok; Operation='InstallGuestAgentAndDrivers'; State=$state; SourceScsiBindingVerified=$scsi; DriverPackageInstalled=$software.DriverPackageInstalled; AgentServiceInstalled=$software.AgentServiceInstalled; AgentServiceStatus=$software.AgentServiceStatus; GuestAgentRuntimeReady=$false; ObservedUtc=[datetime]::UtcNow.ToString('o') }) $output
            if ($ok) { exit 0 }; exit 3
        }
        'install-guest-software' {
            if (-not $apply) { throw 'Independent installation requires --apply --yes.' }
            $logs=$options['--log-dir']; if (-not $logs) { $logs=Join-Path ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($output))) 'GuestSoftwareLogs' }
            $result = Install-GuestSoftware $options['--drivers-msi'] $options['--agent-msi'] $logs $true
            Write-Result $result $output
            if ($result.Success) { exit 0 }; exit 3
        }
        { $_ -in @('capture-network','capture-storage','restore-storage') } {
            if (-not $output) { throw '--output is required for captures and storage reconciliation.' }
            if ($mode -ne 'capture-network') { Assert-Administrator }
            $file = 'Capture-Network.ps1'; $oldCapture=$env:BAREPROX_STORAGE_CAPTURE_PATH; $oldApply=$env:BAREPROX_STORAGE_APPLY
            try {
                if ($mode -eq 'capture-storage') { $file='Capture-Storage.ps1' }
                if ($mode -eq 'restore-storage') {
                    $file='Restore-Storage.ps1'
                    $env:BAREPROX_STORAGE_CAPTURE_PATH=Require-File $options['--capture-json']
                    $env:BAREPROX_STORAGE_APPLY='0'; if ($apply) { $env:BAREPROX_STORAGE_APPLY='1' }
                }
                $process=Invoke-Companion $file @{} 300000
                $result=$process.Output | ConvertFrom-Json
                if ($mode -eq 'capture-network') {
                    if ($process.ExitCode -ne 0 -or -not $result.NetworkAdaptersByMac) { throw 'Network capture failed; prior output retained.' }
                } elseif ($result.SchemaVersion -ne 1 -or $null -eq $result.Success) { throw 'Invalid storage result schema.' }
                Write-Result $result $output
                if ($process.ExitCode -ne 0) { exit $process.ExitCode }
                if ($mode -ne 'capture-network' -and -not $result.Success) { exit 3 }
                exit 0
            } finally { $env:BAREPROX_STORAGE_CAPTURE_PATH=$oldCapture; $env:BAREPROX_STORAGE_APPLY=$oldApply }
        }
        default {
            $parameters=@{}; $file='Manage-VMware.ps1'
            if ($mode -eq 'restore-network') {
                $file='Restore-Network.ps1'; $parameters.NetworkJson=Require-File $options['--network-json']
                if ($options['--mapping-json']) { $parameters.MappingJson=Require-File $options['--mapping-json'] }
                if ($apply) { $parameters.Apply=$true }
                if ($options['--replace-existing-ipv4']) {
                    if (-not $apply) { throw '--replace-existing-ipv4 requires --apply --yes.' }
                    $parameters.ReplaceExistingIPv4=$true
                }
            } else {
                $modes=@{ 'uninstall-vmware-tools'='Uninstall'; 'disable-vmci'='DisableVmci'; 'cleanup-vmware'='RemoveObsoleteDevices'; 'cleanup-guestprep'='RemoveGuestPrepDevices'; 'remove-vmci-package'='RemoveVmciPackage' }
                if ($modes.ContainsKey($mode)) { $parameters[$modes[$mode]]=$true }
                $map=@{ '--disable-vmci'='DisableVmciAfterUninstall'; '--cleanup-vmci-driver'='CleanupVmciDriver'; '--vmci-only'='VmciOnly'; '--keep-vmci'='KeepVmci'; '--allow-vmware-tools'='AllowVmwareTools'; '--allow-reboot-required'='AllowRebootRequired'; '--vmci-inf'='VmciPublishedInf'; '--log-dir'='LogDirectory' }
                foreach ($key in $map.Keys) { if ($options.ContainsKey($key)) { $parameters[$map[$key]]=$options[$key] } }
                if ($mode -eq 'remove-vmci-package' -and -not $options['--vmci-inf']) { throw '--vmci-inf required.' }
                if ($options['--vmci-only'] -and (-not $options['--cleanup-vmci-driver'] -or $options['--keep-vmci'])) { throw 'VMCI-only cleanup requires VMCI removal and cannot keep VMCI.' }
                if (-not $apply -and $mode -ne 'detect-vmware-tools') { $parameters.WhatIf=$true }
            }
            if ($yes) { $parameters.Confirm=$false }
            $temporary=-not $output
            $resultFile=$output; if ($temporary) { $resultFile=Join-Path $env:TEMP ('BareProx-result-'+[guid]::NewGuid().ToString('N')+'.json') }
            $parameters.OutputJson=[IO.Path]::GetFullPath($resultFile)
            # Refuse stale result evidence even when the child exits before writing JSON.
            if ([IO.File]::Exists($parameters.OutputJson)) { [IO.File]::Delete($parameters.OutputJson) }
            try {
                $process=Invoke-Companion $file $parameters
                if ($process.Output) { $process.Output }
                if ($process.ExitCode -ne 0) { exit $process.ExitCode }
                $result=[IO.File]::ReadAllText((Require-File $parameters.OutputJson)) | ConvertFrom-Json
                if (-not $result.Success) { exit 3 }
                exit 0
            } finally { if ($temporary -and [IO.File]::Exists($parameters.OutputJson)) { [IO.File]::Delete($parameters.OutputJson) } }
        }
    }
} catch {
    # Preserve the concrete command failure as a stage file, like the former
    # GuestPrep.exe. Previous PowerShell releases printed this JSON only to
    # stdout, so the parent autoprep worker saw "No valid fresh result" and
    # lost the real SCSI/SetupAPI/PnPUtil diagnostic.
    # Only a failure record is written; no exit-0/Prepared receipt is created.
    $failure=[ordered]@{ Success=$false; Prepared=$false; Message=[string]$_.Exception.Message }
    try {
        Write-Result $failure $output | Out-Null
    } catch {
        # A bad/unwritable --output must not hide the original operation
        # failure; leave a diagnostic on stdout as a last resort.
        Write-Result $failure $null
    }
    exit 1
}

#endregion
