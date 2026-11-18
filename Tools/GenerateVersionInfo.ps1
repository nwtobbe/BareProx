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

# Tools/GenerateVersionInfo.ps1
# BareProx assembly version generator for deliberate Debug/Release MSBuild.
[CmdletBinding()]
param(
    [string]$ProjectDirectory = (Split-Path -Parent $PSScriptRoot)
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $ProjectDirectory -PathType Container)) {
    throw "BareProx project directory is not accessible: $ProjectDirectory"
}

$now = Get-Date
$version = '2.0.{0}.{1}' -f $now.ToString('yyMM'), $now.ToString('dd')
$targetDirectory = Join-Path $ProjectDirectory 'Generated'
$targetFile = Join-Path $targetDirectory 'VersionInfo.cs'
$assemblyCode = @"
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

using System.Reflection;

[assembly: AssemblyVersion("$version")]
[assembly: AssemblyFileVersion("$version")]
"@
# VersionInfo.cs is tracked source. A time-of-day comment or unconditional
# rewrite dirties Git and can trigger extra Visual Studio compilation.
# Generate deterministic content; only update when the version actually
# changes (or when cleaning up the former timestamped file).
$expected = $assemblyCode + [Environment]::NewLine
if (Test-Path -LiteralPath $targetFile -PathType Leaf) {
    $existing = [System.IO.File]::ReadAllText($targetFile)
    $normalizedExisting = $existing.TrimStart([char]0xFEFF).Replace("`r`n", "`n")
    $normalizedExpected = $expected.Replace("`r`n", "`n")
    if ($normalizedExisting -eq $normalizedExpected) {
        Write-Host "BareProx version unchanged: $version"
        return
    }
}
New-Item -ItemType Directory -Path $targetDirectory -Force | Out-Null
[System.IO.File]::WriteAllText(
    $targetFile, $expected, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "BareProx version updated: $version => $targetFile"
