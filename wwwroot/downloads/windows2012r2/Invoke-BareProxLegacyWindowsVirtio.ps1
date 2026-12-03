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


[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Preflight', 'Install', 'VerifySata', 'VerifyScsi')]
    [string]$Phase
)

$ErrorActionPreference = 'Stop'
# Called by migration after staging the approved files under the guest's protected work directory.
# VerifySata and VerifyScsi are read-only probes for the two separate boot phases.
$staging = 'C:\ProgramData\BareProx\Staging'
$publisher = 'F01DAC89598C52D94FE8CA91187E1853947D115A'
$assets = @{
    'virtio-win-guest-tools.exe' = '2EC00B00E266C27A8948C6A09857A0D2A2A61BD250C48F5931F3D49E259A4F47'
    'vioscsi\vioscsi.cat'  = 'C0E85C6BAD8AA2D514005DFA43DEDE6ABCD673007D498530A85FD9EFB66AAB1E'
    'vioscsi\vioscsi.inf'  = '2D1D83A69E39E42E4B3C72E728900A2C42BE8A28B7D739AF21F40E6E97013961'
    'vioscsi\vioscsi.sys'  = '06305063C3796EBED7687D2396F231B14FDF86AA665C4A572C588A188F18E398'
}

function Get-VirtioScsiController {
    Get-CimInstance Win32_PnPEntity | Where-Object {
        $_.PNPDeviceID -match '^PCI\\VEN_1AF4&DEV_(1004|1048)(?:&|\\)'
    }
}

function Confirm-DriverAndAgent {
    $service = Get-CimInstance Win32_SystemDriver -Filter "Name='vioscsi'"
    if (-not $service -or $service.State -ne 'Running' -or $service.StartMode -ne 'Boot') {
        throw 'VirtIO SCSI is not running as a boot-start driver.'
    }

    $liveDriver = Join-Path $env:WINDIR 'System32\drivers\vioscsi.sys'
    if ((Get-FileHash -LiteralPath $liveDriver).Hash -cne $assets['vioscsi\vioscsi.sys']) {
        throw 'The live SCSI driver differs from the approved Server 2012 R2 payload.'
    }

    $controllers = @(Get-VirtioScsiController | Where-Object {
        $_.Service -eq 'vioscsi' -and $_.ConfigManagerErrorCode -eq 0 -and $_.Status -eq 'OK'
    })
    $systemPartitions = @(Get-Partition -DriveLetter ($os.SystemDrive.TrimEnd(':')))
    if ($systemPartitions.Count -ne 1) { throw 'The Windows system disk could not be identified uniquely.' }
    $systemDiskNumber = $systemPartitions[0].DiskNumber
    $disks = @(Get-CimInstance Win32_DiskDrive)
    $adapters = @(Get-CimInstance Win32_SCSIController)
    $visibleDisk = $false
    $systemDiskOnScsi = $false
    foreach ($controller in $controllers) {
        $adapter = @($adapters | Where-Object PNPDeviceID -EQ $controller.PNPDeviceID)
        if ($adapter.Count -ne 1) { continue }
        $devices = @(Get-CimAssociatedInstance -InputObject $adapter[0] -Association Win32_SCSIControllerDevice)
        foreach ($disk in $disks) {
            if ($disk.PNPDeviceID -and $disk.PNPDeviceID -in $devices.PNPDeviceID) {
                $visibleDisk = $true
                if ($disk.Index -eq $systemDiskNumber) { $systemDiskOnScsi = $true }
            }
        }
    }
    if (-not $visibleDisk) { throw 'Windows did not enumerate a disk on the VirtIO SCSI controller.' }
    if ($systemDiskOnScsi -ne ($Phase -eq 'VerifyScsi')) {
        throw 'The Windows system disk is on the wrong controller for this migration phase.'
    }
    if ((Get-Service -Name QEMU-GA).Status -ne 'Running') { throw 'QEMU Guest Agent is not running.' }
    [ordered]@{
        Success = $true
        Build = 9600
        BootedAtUtc = $os.LastBootUpTime.ToUniversalTime().ToString('o')
        VirtioScsiBootDriver = $true
        VirtioScsiDiskVisible = $true
        GuestAgentRunning = $true
        SystemDiskOnVirtioScsi = $systemDiskOnScsi
    }
}

# The approved signed SCSI package must still be verified, even if a
# previous guest-tools installation can be reused.
function Test-ApprovedStagedDriver {
    $approved = @(Get-WindowsDriver -Online | Where-Object {
        $_.OriginalFileName -and [IO.Path]::GetFileName($_.OriginalFileName) -ieq 'vioscsi.inf' -and
        (Get-FileHash -LiteralPath $_.OriginalFileName).Hash -ceq $assets['vioscsi\vioscsi.inf']
    })
    foreach ($driver in $approved) {
        $folder = Split-Path -Parent $driver.OriginalFileName
        $sys = Join-Path $folder 'vioscsi.sys'
        $cat = Join-Path $folder 'vioscsi.cat'
        if ((Test-Path -LiteralPath $sys -PathType Leaf) -and
            (Test-Path -LiteralPath $cat -PathType Leaf) -and
            (Get-FileHash -LiteralPath $sys).Hash -ceq $assets['vioscsi\vioscsi.sys'] -and
            (Get-FileHash -LiteralPath $cat).Hash -ceq $assets['vioscsi\vioscsi.cat']) {
            return $true
        }
    }
    return $false
}

function Test-ExistingGuestAgent {
    $agent = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\QEMU-GA' -ErrorAction SilentlyContinue
    $service = Get-Service -Name 'QEMU-GA' -ErrorAction SilentlyContinue
    if (-not $agent -or -not $service -or -not $agent.ImagePath) { return $false }
    $image = [Environment]::ExpandEnvironmentVariables([string]$agent.ImagePath)
    if ($image -notmatch '^\s*(?:"([^"]+)"|(.+?\.exe))(?=\s|$)') { return $false }
    $binary = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
    return ([IO.Path]::IsPathRooted($binary) -and
        [IO.Path]::GetFileName($binary) -ieq 'qemu-ga.exe' -and
        (Test-Path -LiteralPath $binary -PathType Leaf))
}

function Test-ExistingDriverPackage {
    foreach ($root in @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall','HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall')) {
        foreach ($key in @(Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue)) {
            $name = [string]$key.GetValue('DisplayName')
            $key.Dispose()
            if ($name -match 'VirtIO' -and $name -match 'Driver|Guest Tools') { return $true }
        }
    }
    return $false
}

function Install-GuestTools {
    $exe = Join-Path $staging 'virtio-win-guest-tools.exe'
    $log = Join-Path $staging 'legacy-guest-tools.log'
    $process = Start-Process -FilePath $exe -ArgumentList ('/quiet /norestart /log "' + $log + '"') -PassThru
    try {
        if (-not $process.WaitForExit(900000)) {
            throw "Guest tools installation outcome is unknown. Inspect $log."
        }
        if ($process.ExitCode -notin @(0, 3010)) {
            throw "Guest tools installation failed with exit $($process.ExitCode). Inspect $log."
        }
    } finally {
        $process.Dispose()
    }
}

try {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not [Environment]::Is64BitProcess -or -not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run as Administrator or SYSTEM in 64-bit Windows PowerShell.'
    }
    $os = Get-CimInstance Win32_OperatingSystem
    if ($os.ProductType -notin @(2, 3) -or $os.Version -ne '6.3.9600') {
        throw 'This step requires Windows Server 2012 R2.'
    }
    $computer = Get-CimInstance Win32_ComputerSystem
    $identity = "$($computer.Manufacturer) $($computer.Model)"
    if ($Phase -in @('Preflight', 'Install')) {
        if ($identity -notmatch 'VMware' -or $identity -match 'QEMU|KVM') {
            throw 'Preflight and installation require the VMware source.'
        }
    } elseif ($identity -match 'VMware' -or $identity -notmatch 'QEMU|KVM|Red Hat|Standard PC.*Q35') {
        throw 'This step requires the Proxmox destination.'
    }

    if ($Phase -in @('VerifySata', 'VerifyScsi')) {
        # Read-only probes. Exit 44 means "not ready yet" so the caller may poll
        # again; the controller and boot-start driver can still be enumerating.
        try {
            $proof = Confirm-DriverAndAgent
        } catch {
            [Console]::Error.WriteLine($_.Exception.Message)
            exit 44
        }
        $proof | ConvertTo-Json -Compress
        exit 0
    }

    foreach ($name in $assets.Keys) {
        $file = Join-Path $staging $name
        if ((Get-FileHash -LiteralPath $file).Hash -cne $assets[$name]) {
            throw "Unexpected Server 2012 R2 payload: $name"
        }
    }
    $catalog = Join-Path $staging 'vioscsi\vioscsi.cat'
    $signature = Get-AuthenticodeSignature -LiteralPath $catalog
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -cne $publisher) {
        throw 'Windows rejected the approved Red Hat catalog. Resolve signing prerequisites or use a valid signed package before shutdown.'
    }
    if ($Phase -eq 'Preflight') {
        [ordered]@{ Success = $true; Build = 9600; PayloadVerified = $true } | ConvertTo-Json -Compress
        exit 0
    }

    # Preserve the original install intent even if Windows or the caller loses the result.
    $intentPath = Join-Path $staging 'legacy-virtio-install.intent'
    $intent = [IO.File]::Open($intentPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $stamp = [Text.Encoding]::ASCII.GetBytes([DateTime]::UtcNow.ToString('o'))
        $intent.Write($stamp, 0, $stamp.Length)
        $intent.Flush($true)
    } finally {
        $intent.Dispose()
    }

    $store = New-Object Security.Cryptography.X509Certificates.X509Store('TrustedPublisher', 'LocalMachine')
    try {
        $store.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
        $store.Add($signature.SignerCertificate)
    } finally {
        $store.Close()
    }
    # The legacy helper uses a pinned bundled installer, not the separate
    # modern MSIs. Reuse an existing complete installation only if the
    # exact approved SCSI package and valid agent are both present.
    $alreadyInstalled = (Test-ExistingGuestAgent) -and (Test-ExistingDriverPackage) -and (Test-ApprovedStagedDriver)
    if (-not $alreadyInstalled) { Install-GuestTools }
    if (-not (Test-ApprovedStagedDriver)) {
        throw 'The driver store lacks the approved SCSI INF, binary or catalog. Inspect the guest tools and SetupAPI logs before shutdown.'
    }
    if (-not (Test-ExistingGuestAgent)) { throw 'QEMU Guest Agent service or executable is missing after preparation.' }
    $agent = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\QEMU-GA'
    if ([int]$agent.Start -ne 2) {
        Set-Service -Name 'QEMU-GA' -StartupType Automatic -ErrorAction Stop
    }
    $agent = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\QEMU-GA'
    if ([int]$agent.Start -ne 2) { throw 'QEMU Guest Agent startup type was not verified.' }
    [ordered]@{ Success = $true; Build = 9600; DriverStaged = $true; GuestAgentInstalled = $true;
        ExistingInstallationReused = $alreadyInstalled } | ConvertTo-Json -Compress
    exit 0
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
