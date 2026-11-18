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

# BareProx: acquire missing verified Linux QEMU Guest Agent packages.
# Windows PowerShell 5.1 / PowerShell 7: invokes installed "wsl.exe -d Ubuntu".
# Docker Desktop is NOT needed; source VMs are never contacted by this tool.
# Files go to wwwroot/downloads/linux/<distro>/<release>/amd64.
# Existing complete checksum-valid bundles are preserved.
[CmdletBinding()]
param(
    [ValidateSet('ubuntu','debian','rocky','almalinux','centos')]
    [string[]]$Distribution = @('ubuntu','debian','rocky','almalinux','centos'),
    [string]$Release = 'all',
    [ValidatePattern('^[A-Za-z0-9._-]+$')]
    [string]$WslDistribution = 'Ubuntu',
    [switch]$Refresh,
    [switch]$KeepFailedStaging
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$destinationRoot = Join-Path $root 'linux'
if (-not (Get-Command wsl.exe -ErrorAction SilentlyContinue)) {
    throw 'WSL is unavailable. Install/enable WSL and register the Ubuntu distribution first.'
}
$profiles = @(
    @{ Distro='ubuntu'; Release='22.04'; Manager='apt' },
    @{ Distro='ubuntu'; Release='24.04'; Manager='apt' },
    @{ Distro='ubuntu'; Release='26.04'; Manager='apt' },
    @{ Distro='debian'; Release='12'; Manager='apt' },
    @{ Distro='debian'; Release='13'; Manager='apt' },
    @{ Distro='rocky'; Release='8'; Manager='dnf' },
    @{ Distro='rocky'; Release='9'; Manager='dnf' },
    @{ Distro='rocky'; Release='10'; Manager='dnf' },
    @{ Distro='almalinux'; Release='9'; Manager='dnf' },
    @{ Distro='almalinux'; Release='10'; Manager='dnf' },
    @{ Distro='centos'; Release='9'; Manager='dnf' },
    @{ Distro='centos'; Release='10'; Manager='dnf' }
)
function Convert-ToWslPath([string]$WindowsPath) {
    $converted = & wsl.exe -d $WslDistribution --exec wslpath -u $WindowsPath
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($converted)) {
        throw "WSL $WslDistribution could not translate staging path: $WindowsPath"
    }
    return ([string]($converted | Select-Object -First 1)).Trim()
}
function Invoke-WslBundleDownload([hashtable]$Profile, [string]$StagingDirectory) {
    $helperName = if ($Profile.Manager -eq 'apt') {
        'download-qga-wsl-apt.sh'
    } else {
        'download-qga-wsl.sh'
    }
    $helper = Join-Path $PSScriptRoot $helperName
    if (-not (Test-Path -LiteralPath $helper -PathType Leaf)) {
        throw "Trusted WSL downloader helper missing: $helper"
    }
    # Git-for-Windows core.autocrlf can otherwise break Bash pipefail.
    # Base64-encode LF-normalized source and decode on Bash stdin.
    $code = [System.IO.File]::ReadAllText($helper)
    $code = $code.Replace(([string][char]13 + [string][char]10), [string][char]10)
    $code = $code.Replace([string][char]13, [string][char]10)
    $payload = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($code))
    $wslStage = Convert-ToWslPath -WindowsPath $StagingDirectory
    $bootstrap = 'set -o pipefail; printf %s "$1" | base64 -d | bash -s -- "$2" "$3" "$4"'
    $arguments = @('-d', $WslDistribution, '-u', 'root', '--exec', 'bash',
        '-c', $bootstrap, 'bareprox-wsl', $payload,
        $Profile.Distro, $Profile.Release, $wslStage)
    & wsl.exe @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "WSL $WslDistribution $($Profile.Distro) $($Profile.Release) acquisition failed (exit $LASTEXITCODE). Existing bundle unchanged."
    }
}

function Test-Bundle {
    param(
        [string]$Directory,
        [hashtable]$Profile,
        [switch]$ExplainFailure
    )
    # Return $false when deciding whether to skip an existing bundle.
    # Throw the exact rejection reason only after a freshly staged download,
    # so a missing/corrupt package isn't masked by the generic summary.
    $reject = {
        param([string]$Reason)
        if ($ExplainFailure) {
            throw ("Invalid offline bundle ({0} {1}): {2}" -f
                $Profile.Distro, $Profile.Release, $Reason)
        }
        return $false
    }
    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) {
        return (& $reject 'directory missing')
    }
    $manifest = Join-Path $Directory 'bundle.properties'
    $checksums = Join-Path $Directory 'SHA256SUMS'
    if (-not (Test-Path -LiteralPath $manifest -PathType Leaf) -or
        -not (Test-Path -LiteralPath $checksums -PathType Leaf)) {
        return (& $reject 'bundle.properties or SHA256SUMS missing')
    }

    $props = @{}
    foreach ($line in (Get-Content -LiteralPath $manifest)) {
        if ($line -notmatch '^([a-z_]+)=([^\r\n]*)$') {
            return (& $reject "malformed bundle property: $line")
        }
        $key = $Matches[1]
        if ($props.ContainsKey($key)) {
            return (& $reject "duplicate bundle property: $key")
        }
        $props[$key] = $Matches[2]
    }
    foreach ($entry in @(
        @{ Key='format'; Expected='bareprox-linux-offline-v1' },
        @{ Key='distro'; Expected=$Profile.Distro },
        @{ Key='release'; Expected=$Profile.Release },
        @{ Key='architecture'; Expected='x86_64' },
        @{ Key='manager'; Expected=$Profile.Manager }
    )) {
        $actual = $props[$entry.Key]
        if ($actual -cne $entry.Expected) {
            return (& $reject ("bundle property {0}: expected '{1}', got '{2}'" -f
                $entry.Key, $entry.Expected, $actual))
        }
    }

    $lines = @(Get-Content -LiteralPath $checksums |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($lines.Count -eq 0 -or $lines.Count -gt 512) {
        return (& $reject "SHA256SUMS entry count invalid: $($lines.Count)")
    }
    $seen = @{}
    $hasAgent = $false
    $extension = if ($Profile.Manager -eq 'apt') { '.deb' } else { '.rpm' }
    foreach ($line in $lines) {
        if ($line -cnotmatch '^([a-fA-F0-9]{64})[ ]{2}(.+)$') {
            return (& $reject "malformed SHA256SUMS line: $line")
        }
        $hash = $Matches[1]
        $name = $Matches[2]
        # Debian package versions legitimately include '~' for pre-release
        # and stable-update ordering (e.g., 3~deb13u5).
        # Require one flat safe filename, never paths or glob characters.
        if ($name -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._+%:~\-]*\.(deb|rpm)$') {
            return (& $reject "unsafe or unsupported package filename: $name")
        }
        if (-not $name.EndsWith($extension, [StringComparison]::Ordinal)) {
            return (& $reject "incorrect package extension: $name")
        }
        if ($seen.ContainsKey($name)) {
            return (& $reject "duplicate package name: $name")
        }
        $seen[$name] = $true
        if ($name -cmatch '^qemu-guest-agent[_-]') { $hasAgent = $true }
        $file = Join-Path $Directory $name
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
            return (& $reject "package listed in checksum manifest is missing: $name")
        }
        if ((Get-Item -LiteralPath $file).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            return (& $reject "symlinked package asset refused: $name")
        }
        $actual = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
        if ($actual -cne $hash.ToUpperInvariant()) {
            return (& $reject "package SHA256 mismatch: $name")
        }
    }
    if (-not $hasAgent) {
        return (& $reject 'QEMU Guest Agent package missing from manifest')
    }
    $files = @(Get-ChildItem -LiteralPath $Directory -File |
        Where-Object { $_.Extension -eq $extension })
    if ($files.Count -ne $seen.Count) {
        return (& $reject ("unlisted or extra {0} files (files={1}, checksums={2})" -f
            $extension, $files.Count, $seen.Count))
    }
    return $true
}

$selected = 0
$failures = New-Object 'System.Collections.Generic.List[string]'
foreach ($profile in $profiles) {
    if ($Distribution -notcontains $profile.Distro) { continue }
    if ($Release -ne 'all' -and $Release -ne $profile.Release) { continue }
    $selected++
    $destination = Join-Path $destinationRoot (
        Join-Path $profile.Distro (Join-Path $profile.Release 'amd64'))
    if (-not $Refresh -and (Test-Bundle -Directory $destination -Profile $profile)) {
        Write-Host "Verified, unchanged: $($profile.Distro) $($profile.Release)"
        continue
    }
    # Stage under Windows temp accessible through WSL /mnt/<drive>.
    # Never change the published bundle if acquisition fails.
    $stage = Join-Path ([System.IO.Path]::GetTempPath()) (
        'bareprox-offline-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stage | Out-Null
    $published = $false
    $failedAcquisition = $false
    try {
        Write-Host "WSL -d $WslDistribution : fetching $($profile.Distro) $($profile.Release)"
        Invoke-WslBundleDownload -Profile $profile -StagingDirectory $stage
        # Fresh acquisition must provide an actionable, exact validation
        # error. Existing bundles remain a silent skip/redownload decision.
        $null = Test-Bundle -Directory $stage -Profile $profile -ExplainFailure
        $parent = Split-Path -Parent $destination
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
        if (Test-Path -LiteralPath $destination) {
            $backup = "$destination.bareprox-backup-$([guid]::NewGuid().ToString('N'))"
            Move-Item -LiteralPath $destination -Destination $backup
            Write-Host "Existing bundle saved: $backup"
        }
        Move-Item -LiteralPath $stage -Destination $destination
        $published = $true
        Write-Host "New verified offline bundle: $destination"
    }
    catch {
        # A single missing signing key or inaccessible repository should not
        # stop acquisition for other unrelated Linux distributions.
        # Never publish a partially acquired bundle as valid.
        $problem = "$($profile.Distro) $($profile.Release): $($_.Exception.Message)"
        $failures.Add($problem)
        $failedAcquisition = $true
        Write-Warning $problem
        if ($KeepFailedStaging -and (Test-Path -LiteralPath $stage -PathType Container)) {
            Write-Warning "Untrusted partial RPMs preserved for inspection only: $stage"
            Write-Warning "Do not copy them into wwwroot/downloads or install them on guest VMs."
        }
    }
    finally {
        # Failed artifacts may be deliberately retained under Windows temp
        # for manual signature analysis. They are never marked as a bundle or
        # published into the webroot. Successful runs always remove staging.
        if ((-not $KeepFailedStaging -or -not $failedAcquisition) -and
            (Test-Path -LiteralPath $stage -PathType Container)) {
            Remove-Item -LiteralPath $stage -Recurse -Force
        }
    }
}
if ($selected -eq 0) {
    throw "No package profiles matched -Distribution and -Release."
}
Write-Host "WSL acquisition finished. Vendor signatures, licenses and target-guest dependency compatibility still require operator review."
if ($failures.Count -gt 0) {
    throw ("WSL acquisition incomplete for {0} profile(s):`n{1}" -f
        $failures.Count, ($failures -join "`n"))
}
