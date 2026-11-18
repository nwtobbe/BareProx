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

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Non-destructive Windows first-boot verification through the Proxmox QEMU
/// guest agent. Uses the same status.json/task/service invariants as BareProx's
/// existing automated Windows migration, without altering that legacy path.
/// </summary>
public sealed class NativeQcow2WindowsFirstBootVerifier
{
    private readonly ILogger<NativeQcow2WindowsFirstBootVerifier> _logger;

    public NativeQcow2WindowsFirstBootVerifier(ILogger<NativeQcow2WindowsFirstBootVerifier> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // These values come from GuestPrep's per-stage verification, not from the
    // top-level Done status. Unknown/skipped/pending are never reported as OK.
    // Hashes describe guest-local bytes observed by the existing read-only
    // QGA probe. They are not independent guest or destination attestation.
    public sealed record FirstBootArtifact(string Name, long ByteLength, string Sha256);
    // Sanitized observations of fields already checked and written by
    // GuestPrep. These are NOT independent operation success receipts.
    public sealed record StagePostcondition(string Name, string State, int? Count);
    public sealed record Result(int VmId, TimeSpan Elapsed, string StatusMarker,
        string WindowsBuildNumber, string? Warning = null, string Storage = "unknown",
        string Network = "unknown", string VmwareCleanup = "unknown",
        FirstBootArtifact[]? DestinationArtifacts = null,
        FirstBootArtifact[]? SourceInputArtifacts = null,
        FirstBootArtifact[]? StageInputArtifacts = null,
        FirstBootArtifact[]? StageOutputArtifacts = null,
        StagePostcondition[]? ReportedStagePostconditions = null);

    private const string GuestScript = @"
$ErrorActionPreference='Stop'
$path=Join-Path $env:ProgramData 'BareProx\PostMigration\status.json'
if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { Write-Output 'BAREPROX_PENDING:status-file-not-created'; exit 10 }
try {
    $statusInfo = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($statusInfo.Length -le 0 -or $statusInfo.Length -gt 2097152) {
        throw 'First-boot status length outside supported bound'
    }
    $result = Get-Content -LiteralPath $path -Raw -ErrorAction Stop | ConvertFrom-Json
}
catch { Write-Output 'BAREPROX_PENDING:status-file-not-ready'; exit 10 }
$failed = $result.Stage -eq 'failed'
# Only GuestPrep's actual JSON Boolean Success is a valid terminal state.
# String values masquerading as booleans must not complete first boot.
if ($result.Success -isnot [bool] -or
    ($failed -and $result.Success -ne $false) -or
    (-not $failed -and ($result.Stage -ne 'complete' -or $result.Success -ne $true))) {
    if ($result.Stage -in @('storage','network','cleanup-vmware','cleanup-guestprep')) {
        if ($result.Stage -eq 'cleanup-vmware' -and $result.SelectionVersion -eq 2 -and
            $result.SelectedOperations -is [array]) {
            $hardware = 'RemoveUnwantedHardware' -cin $result.SelectedOperations
            $vmci = 'RemoveVmciAfterFirstBoot' -cin $result.SelectedOperations
            $scope = if ($hardware -and $vmci) { 'both' } elseif ($hardware) { 'hardware' } elseif ($vmci) { 'vmci' } else { 'none' }
            Write-Output ('BAREPROX_PENDING:firstboot-stage-cleanup-vmware-' + $scope)
        } else { Write-Output ('BAREPROX_PENDING:firstboot-stage-' + $result.Stage) }
    } else { Write-Output 'BAREPROX_PENDING:firstboot-in-progress' }
    exit 10
}
$os=Get-CimInstance Win32_OperatingSystem
if (-not $os.Caption -or $os.Caption -notmatch 'Windows') { Write-Output 'BAREPROX_FAILED:windows-os-check'; exit 21 }
$build=[string]$os.BuildNumber
if ($os.ProductType -eq 1 -or $build -notin @('14393','17763','20348','26100')) { Write-Output 'BAREPROX_FAILED:unsupported-windows-server-release'; exit 23 }
$agent=Get-Service -Name 'QEMU-GA' -ErrorAction SilentlyContinue
if (-not $agent -or $agent.Status -ne 'Running') { Write-Output 'BAREPROX_FAILED:qemu-ga-service'; exit 22 }
# Inspect the completed first-boot report AND the persisted stage results.
# A task can write a warning to its log even if an older status.json does
# not list it. Only read local data, never retry a guest operation here.
$diagnostics = [System.Collections.Generic.List[string]]::new()
foreach ($warning in @($result.Warnings)) {
    if (-not [string]::IsNullOrWhiteSpace([string]$warning)) {
        [void]$diagnostics.Add([string]$warning)
    }
}
$log = Join-Path $env:ProgramData 'BareProx\PostMigration\first-boot.log'
try {
    if (Test-Path -LiteralPath $log -PathType Leaf) {
        foreach ($line in @(Get-Content -LiteralPath $log -Tail 120 -ErrorAction Stop)) {
            if ($line -match '(?:^|\s)(?:WARNING:|FAILED:)') {
                $detailLine = [string]($line -replace '^\S+\s+', '')
                if ($detailLine) { [void]$diagnostics.Add($detailLine) }
            }
        }
    }
} catch { [void]$diagnostics.Add('first-boot.log could not be read') }
function Test-JsonTrue($value) { return ($value -is [bool] -and $value -eq $true) }
function Test-JsonInteger($value) { return ($value -is [int] -or $value -is [long]) }
$stageSuccess = @{}
$stagePostconditions = @{}
# Fingerprint exactly the JSON bytes parsed below. Later re-observation
# must match, or the result cannot be reported as an unchanged stage.
$stageReadFingerprints = @{}
foreach ($stage in @('storage','network','cleanup-vmware','cleanup-guestprep')) {
    $stagePostconditions[$stage] = 'unknown:na'
    if ($result.SelectionVersion -eq 2 -and $null -ne $result.Checks -and
        $result.Checks.PSObject.Properties[$stage].Value -ceq 'skipped') { continue }
    $stageFile = Join-Path $env:ProgramData ('BareProx\PostMigration\' + $stage + '.json')
    try {
        if (Test-Path -LiteralPath $stageFile -PathType Leaf) {
            $stageInfo = Get-Item -LiteralPath $stageFile -ErrorAction Stop
            if ($stageInfo.Length -le 0 -or $stageInfo.Length -gt 2097152) {
                throw 'Stage report length outside supported bound'
            }
            $stageBytes = [IO.File]::ReadAllBytes($stageFile)
            if ($stageBytes.Length -ne $stageInfo.Length -or
                $stageBytes.Length -le 0 -or $stageBytes.Length -gt 2097152) {
                throw 'Stage report changed size while being read'
            }
            $sha256 = [Security.Cryptography.SHA256]::Create()
            try {
                $digest = [BitConverter]::ToString($sha256.ComputeHash($stageBytes)).Replace('-', '')
            } finally { $sha256.Dispose() }
            $stageReadFingerprints[$stage] = ('{0}:{1}' -f $stageBytes.Length,$digest)
            $stageResult = [Text.Encoding]::UTF8.GetString($stageBytes) | ConvertFrom-Json -ErrorAction Stop
            $stageSuccess[$stage] = Test-JsonTrue $stageResult.Success
            # Only the existing GuestPrep result contract is inspected.
            # Do not connect to the network, change a disk, or repeat cleanup.
            # Unsupported/malformed positive JSON is NOT an explicit
            # GuestPrep failure. Reserve 'failed' for a stage whose own
            # recognized schema actually reports Success=false.
            $reported = 'invalid:na'
            $expectedSchema = if ($stage -in @('storage','network')) { 1 } else { 5 }
            $schemaValid = (Test-JsonInteger $stageResult.SchemaVersion) -and
                $stageResult.SchemaVersion -eq $expectedSchema
            if ($schemaValid -and $stageResult.Success -is [bool] -and
                $stageResult.Success -eq $false) {
                $reported = 'failed:0'
            }
            switch ($stage) {
                'storage' {
                    $countValid = Test-JsonInteger $stageResult.DisksVerified
                    $count = if ($countValid) { [long]$stageResult.DisksVerified } else { 0 }
                    if ($schemaValid -and $stageSuccess[$stage] -and
                        (Test-JsonTrue $stageResult.Applied) -and $countValid -and
                        $count -ge 1 -and $count -le 4096) {
                        $reported = 'passed:' + $count
                    }
                }
                'network' {
                    # Missing Mappings can appear as one item (@($null)).
                    # Require actual resolved GuestPrep NIC receipts; source
                    # and destination MACs are intentionally allowed to differ.
                    $count = 0
                    $mappingsValid = $stageResult.Mappings -is [array]
                    if ($mappingsValid) {
                        $count = @($stageResult.Mappings).Count
                        $mappingsValid = $count -ge 1 -and $count -le 256
                    }
                    $sources = @{}
                    $destinations = @{}
                    $indices = @{}
                    if ($mappingsValid) {
                        foreach ($mapping in $stageResult.Mappings) {
                            $sourceMac = [string]$mapping.SourceMac
                            $destinationMac = [string]$mapping.DestinationMac
                            $interfaceIndex = 0
                            if ($null -eq $mapping -or
                                $sourceMac -notmatch '^(?:[0-9A-F]{2}:){5}[0-9A-F]{2}$' -or
                                $destinationMac -notmatch '^(?:[0-9A-F]{2}:){5}[0-9A-F]{2}$' -or
                                -not (Test-JsonInteger $mapping.InterfaceIndex) -or
                                -not [int]::TryParse([string]$mapping.InterfaceIndex, [ref]$interfaceIndex) -or
                                $interfaceIndex -le 0 -or
                                $sources.ContainsKey($sourceMac) -or
                                $destinations.ContainsKey($destinationMac) -or
                                $indices.ContainsKey($interfaceIndex)) {
                                $mappingsValid = $false
                                break
                            }
                            $sources[$sourceMac] = $true
                            $destinations[$destinationMac] = $true
                            $indices[$interfaceIndex] = $true
                        }
                    }
                    if ($schemaValid -and $stageSuccess[$stage] -and
                        $stageResult.Mode -ceq 'Apply' -and
                        $stageResult.Errors -is [array] -and
                        @($stageResult.Errors).Count -eq 0 -and
                        $mappingsValid) {
                        $reported = 'passed:' + $count
                    }
                }
                'cleanup-vmware' {
                    $selectedCleanup = $result.SelectionVersion -eq 2 -and $result.SelectedOperations -is [array]
                    $needsVmci = -not $selectedCleanup -or 'RemoveVmciAfterFirstBoot' -cin $result.SelectedOperations
                    $scopeValid = -not $selectedCleanup -or
                        ($stageResult.RemoveDevicesRequested -is [bool] -and
                         $stageResult.RemoveDevicesRequested -eq ('RemoveUnwantedHardware' -cin $result.SelectedOperations) -and
                         $stageResult.VmciRemovalRequested -is [bool] -and
                         $stageResult.VmciRemovalRequested -eq $needsVmci)
                    # Match GuestPrep's first-boot verification: a discovered
                    # VMCI INF must actually have been removed.
                    if ($schemaValid -and $stageSuccess[$stage] -and $scopeValid -and
                        (Test-JsonTrue $stageResult.VerificationPassed) -and
                        $stageResult.RemainingDevices -is [array] -and
                        @($stageResult.RemainingDevices).Count -eq 0 -and
                        (-not $needsVmci -or ((Test-JsonTrue $stageResult.VmciServiceRemoved) -and
                        $null -ne $stageResult.PSObject.Properties['VmciPublishedInf'] -and
                        $null -ne $stageResult.PSObject.Properties['VmciDriverRemoved'] -and
                        $stageResult.VmciDriverRemoved -is [bool] -and
                        ($null -eq $stageResult.VmciPublishedInf -or
                         $stageResult.VmciPublishedInf -is [string]) -and
                        (-not $stageResult.VmciPublishedInf -or
                         (Test-JsonTrue $stageResult.VmciDriverRemoved))))) {
                        $reported = 'passed:0'
                    }
                }
                'cleanup-guestprep' {
                    $countValid = Test-JsonInteger $stageResult.HealthyVirtioScsiControllers
                    $count = if ($countValid) { [long]$stageResult.HealthyVirtioScsiControllers } else { 0 }
                    if ($schemaValid -and $stageSuccess[$stage] -and
                        (Test-JsonTrue $stageResult.VerificationPassed) -and
                        $stageResult.RemainingGuestPrepDevices -is [array] -and
                        @($stageResult.RemainingGuestPrepDevices).Count -eq 0 -and
                        $countValid -and $count -ge 1 -and $count -le 256) {
                        $reported = 'passed:' + $count
                    }
                }
            }
            $stagePostconditions[$stage] = $reported
            if ($schemaValid -and $stageResult.Success -is [bool] -and
                $stageResult.Success -eq $false) {
                $stageMessage = [string]$stageResult.Message
                if (-not $stageMessage) { $stageMessage = 'stage reported Success=false' }
                [void]$diagnostics.Add($stage + ': ' + $stageMessage)
            }
        }
    } catch {
        if (Test-Path -LiteralPath $stageFile -PathType Leaf) {
            $stagePostconditions[$stage] = 'invalid:na'
        }
        [void]$diagnostics.Add($stage + '.json could not be read')
    }
}
# Emit bounded, allowlisted stage values for the exact completed guest task.
# Older GuestPrep deployments lack Checks and must remain Unknown.
$checkStates = @{}
foreach ($key in @('storage','network','cleanup-vmware')) {
    $value = 'unknown'
    if ($null -ne $result.Checks) {
        $field = $result.Checks.PSObject.Properties[$key]
        if ($null -ne $field -and [string]$field.Value -in @('ok','warning','pending','skipped')) {
            $value = [string]$field.Value
        }
    }
    # A status.json 'ok' without its own positive GuestPrep stage result
    # must not be exposed as an observed success. Older no-Checks tasks
    # remain unknown, not downgraded or silently marked successful.
    if ($value -eq 'ok' -and
        ($stageSuccess[$key] -ne $true -or
         $stagePostconditions[$key] -notmatch '^passed:[0-9]+$')) {
        $value = 'warning'
        [void]$diagnostics.Add($key + ': positive GuestPrep postcondition not supported by stage JSON')
    }
    $checkStates[$key] = $value
}
# Observe byte-level SHA256 of fixed GuestPrep output files, never contents,
# paths, credentials, arbitrary guest JSON or invented migration identity.
# Each independently bounded read is part of this same QGA guest probe.
$artifactEntries = [System.Collections.Generic.List[string]]::new()
foreach ($name in @('status','storage','network','cleanup-vmware','cleanup-guestprep')) {
    $file = if ($name -eq 'status') { $path } else {
        Join-Path $env:ProgramData ('BareProx\PostMigration\' + $name + '.json')
    }
    $value = 'missing'
    try {
        if (Test-Path -LiteralPath $file -PathType Leaf) {
            $item = Get-Item -LiteralPath $file -ErrorAction Stop
            if ($item.Length -le 0 -or $item.Length -gt 2097152) {
                $value = 'invalid'
            } else {
                $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256 -ErrorAction Stop).Hash
                if ($hash -cmatch '^[0-9A-F]{64}$') {
                    $value = ('{0}:{1}' -f $item.Length,$hash)
                } else { $value = 'invalid' }
            }
        }
    } catch { $value = 'invalid' }
    # The current stage JSON must still be byte-for-byte the same file that
    # supplied the postcondition. A changed file is not a verified receipt.
    if ($stageReadFingerprints.ContainsKey($name) -and
        $value -cne $stageReadFingerprints[$name]) {
        $stagePostconditions[$name] = 'invalid:na'
        $stageSuccess[$name] = $false
        if ($checkStates.ContainsKey($name) -and $checkStates[$name] -eq 'ok') {
            $checkStates[$name] = 'warning'
        }
        $value = 'invalid'
        [void]$diagnostics.Add($name + ': stage JSON changed between parsing and fingerprinting')
    }
    # Preserve warning provenance when the corresponding positive stage JSON
    # cannot be fingerprinted, rather than presenting an untraceable 'ok'.
    if ($name -in @('storage','network','cleanup-vmware') -and
        $checkStates[$name] -eq 'ok' -and $value -in @('invalid','missing')) {
        $checkStates[$name] = 'warning'
        [void]$diagnostics.Add($name + ': stage report fingerprint unavailable')
    }
    [void]$artifactEntries.Add($name + '=' + $value)
}
# Modern firstboot always executes cleanup-guestprep, but older status
# reports did not have a Checks bag. Do not silently accept a missing or
# invalid phantom-device cleanup report as a clean modern first boot.
if ($result.Stage -eq 'complete' -and $null -ne $result.Checks -and
    $null -ne $result.Checks.PSObject.Properties['cleanup-vmware'] -and
    $stagePostconditions['cleanup-guestprep'] -notmatch '^passed:[1-9][0-9]*$') {
    [void]$diagnostics.Add('cleanup-guestprep: modern firstboot postcondition unavailable or invalid')
}
Write-Output ('BAREPROX_CHECKS:storage={0};network={1};vmware={2}' -f $checkStates['storage'],$checkStates['network'],$checkStates['cleanup-vmware'])
Write-Output ('BAREPROX_POSTCONDITIONS:storage={0};network={1};vmware={2};guestprep={3}' -f
    $stagePostconditions['storage'],$stagePostconditions['network'],
    $stagePostconditions['cleanup-vmware'],$stagePostconditions['cleanup-guestprep'])
Write-Output ('BAREPROX_ARTIFACTS:' + ($artifactEntries -join ';'))
# GuestPrep's generated first-boot status retains these source-input hashes
# across staging cleanup. These are guest-local claims, not independently
# signed evidence of input use or this migration attempt.
$inputEntries = [System.Collections.Generic.List[string]]::new()
foreach ($name in @('network','storage','mapping')) {
    $value = 'unavailable'
    if ($null -ne $result.InputDigests) {
        $property = $result.InputDigests.PSObject.Properties[$name]
        if ($null -ne $property -and $null -ne $property.Value) {
            $inputValue = $property.Value
            $digest = [string]$inputValue.Sha256
            $length = [string]$inputValue.ByteLength
            if ($digest -cmatch '^[0-9A-F]{64}$' -and
                $length -cmatch '^[1-9][0-9]{0,6}$' -and
                [long]$length -le 8388608) {
                $value = ($length + ':' + $digest)
            }
        }
    }
    [void]$inputEntries.Add($name + '=' + $value)
}
Write-Output ('BAREPROX_INPUTS:' + ($inputEntries -join ';'))
# Observe the GuestPrep-generated, post-verification per-stage hash journal,
# without reading credentials or executing additional restoration commands.
function Emit-StageDigests([string]$marker,[object]$bag,[string[]]$names,[long]$limit) {
    $entries = [System.Collections.Generic.List[string]]::new()
    foreach ($name in $names) {
        $value = 'unavailable'
        if ($null -ne $bag) {
            $property = $bag.PSObject.Properties[$name]
            if ($null -ne $property -and $null -ne $property.Value) {
                $digest = [string]$property.Value.Sha256
                $size = [string]$property.Value.ByteLength
                if ($digest -cmatch '^[0-9A-F]{64}$' -and
                    $size -cmatch '^[1-9][0-9]{0,6}$' -and
                    [long]$size -le $limit) {
                    $value = $size + ':' + $digest
                }
            }
        }
        [void]$entries.Add($name + '=' + $value)
    }
    Write-Output ($marker + ':' + ($entries -join ';'))
}
Emit-StageDigests 'BAREPROX_STAGE_INPUTS' $result.StageInputDigests @('network','storage','mapping') 8388608
Emit-StageDigests 'BAREPROX_STAGE_OUTPUTS' $result.StageOutputDigests @('storage','network','cleanup-vmware','cleanup-guestprep') 2097152
$warnings = @($diagnostics | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } |
    Select-Object -Unique)
$task=Get-ScheduledTask -TaskName 'BareProx-PostMigration' -ErrorAction SilentlyContinue
# CompletedWithWarnings must prove the original cleanup task has been
# removed. A failed post-boot script may still have the task, so report
# that failure separately after verifying Windows itself and QEMU-GA.
if (-not $failed -and $warnings.Count -gt 0 -and $task) {
    Write-Output 'BAREPROX_PENDING:firstboot-task-still-present'; exit 10
}
if ($failed -or $warnings.Count -gt 0) {
    # Guarded storage reconciliation errors become post-boot warnings,
    # never evidence that source disk state was restored successfully.
    # Show the actual failure stages, not just a generic Done/Failed
    # status. Keep QGA output bounded; full evidence remains in the guest.
    $detailParts = @()
    if ($failed -and $result.Message) { $detailParts += [string]$result.Message }
    $detailParts += @($warnings | Select-Object -Last 8)
    $detail = (($detailParts | Select-Object -Unique) -join '; ' -replace '[\r\n\t]', ' ').Trim()
    if (-not $detail) { $detail = 'PostMigration first-boot reported an incomplete task; inspect status.json and first-boot.log.' }
    if ($detail.Length -gt 1200) { $detail = $detail.Substring(0,1200) + '…' }
    $kind = if ($failed) { 'firstboot-reported-failure' } else { 'firstboot-completed-with-warnings' }
    Write-Output ('BAREPROX_WARNING:' + $kind + ';build=' + $build)
    Write-Output ('BAREPROX_DETAIL:' + $detail)
    exit 30
}
if ($task) { Write-Output 'BAREPROX_PENDING:firstboot-task-still-present'; exit 10 }
Write-Output ""BAREPROX_OK:firstboot-complete;windows-running;qemu-ga-running;task-removed;build=$build""
exit 0
";

    public async Task<Result> VerifyAsync(SshClient connectedProxmoxSsh,
        int vmid, TimeSpan timeout, CancellationToken ct,
        Func<string, CancellationToken, Task>? onStateChanged = null)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        if (!connectedProxmoxSsh.IsConnected || vmid <= 0 ||
            timeout < TimeSpan.FromMinutes(1) ||
            timeout > TimeSpan.FromHours(4))
            throw new ArgumentException("Valid Proxmox SSH, VMID and bounded timeout are required.");

        var commandText = BuildFirstBootProbeCommand(vmid);
        var timer = Stopwatch.StartNew();
        var deadline = DateTime.UtcNow.Add(timeout);
        using var wait = MigrationWaitProgress.Start("Waiting for Windows first-boot readiness and cleanup",
            timeout, "Ends the first-boot verification wait");
        string lastState = "guest probe not yet attempted";
        string lastLoggedState = "";
        var nextHeartbeat = TimeSpan.Zero;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var command = connectedProxmoxSsh.CreateCommand(commandText);
                command.CommandTimeout = TimeSpan.FromSeconds(40);
                var output = command.Execute();
                if (command.ExitStatus != 0)
                    throw new IOException("Proxmox guest execution command failed.");
                // Bound guest-controlled QGA CLI JSON before parsing it. The
                // stdout marker decoder has its own stricter size limit.
                if (output.Length is < 2 or > 512 * 1024)
                    throw new InvalidDataException(
                        "Windows firstboot QGA CLI response is empty or oversized.");
                using var document = JsonDocument.Parse(output,
                    new JsonDocumentOptions { MaxDepth = 32 });
                var status = UnwrapQgaResult(document.RootElement);
                if (!status.TryGetProperty("exitcode", out var exit) ||
                    exit.ValueKind != JsonValueKind.Number)
                {
                    if (!status.TryGetProperty("pid", out var pid) ||
                        !pid.TryGetInt64(out var guestPid) || guestPid <= 0)
                        throw new InvalidDataException("QEMU guest agent reported no executable process.");
                    status = await WaitExistingProcessAsync(
                        connectedProxmoxSsh, vmid, guestPid, ct).ConfigureAwait(false);
                }
                var code = status.GetProperty("exitcode").GetInt32();
                // QGA guest-exec-status specifies BASE64 stdout. Searching
                // the wire-format string directly for a plaintext marker
                // means a successful Windows GuestPrep can never be accepted.
                RequireUntruncatedOutput(status);
                var outText = DecodeCapturedOutput(status);
                // A single read-only probe has one terminal outcome. A
                // conflicting OK/WARNING/FAILED/PENDING family is not a
                // successful firstboot receipt even if one valid line matches.
                if (Regex.Matches(outText,
                        @"(?m)^BAREPROX_(?:OK|WARNING|FAILED|PENDING):",
                        RegexOptions.CultureInvariant).Count > 1)
                    throw new InvalidDataException(
                        "Windows QGA firstboot returned conflicting terminal markers.");
                var checks = ReadStageChecks(outText);
                var artifacts = ReadArtifactDigests(outText);
                var inputs = ReadInputDigests(outText);
                var stageInputs = ReadStageInputDigests(outText);
                var stageOutputs = ReadStageOutputDigests(outText);
                var postconditions = ReadReportedStagePostconditions(outText);
                if (outText.Contains("BAREPROX_FAILED:", StringComparison.Ordinal) ||
                    // The embedded, read-only PowerShell probe uses 20/21/22
                    // for explicit terminal failures. Even if QGA omits its
                    // captured stdout, those reserved exit codes must not be
                    // classified as harmless "pending" and retried.
                    code is 20 or 21 or 22 or 23)
                {
                    // Report the exact, allowlisted guest failure marker
                    // rather than hiding its cause behind a generic terminal
                    // message. Do not copy arbitrary guest output into logs.
                    var failedPayload = ReadSingleEvidenceLine(outText, "BAREPROX_FAILED", 96);
                    var failedMarker = Regex.Match(failedPayload ?? "",
                        @"\A(windows-os-check|unsupported-windows-server-release|qemu-ga-service)\z",
                        RegexOptions.CultureInvariant);
                    var failure = failedMarker.Success ? "BAREPROX_FAILED:" + failedMarker.Value :
                        "guest verification exit code " + code;
                    throw new NativeGuestFirstBootFailureException(
                        "Windows first-boot verification failed: " + failure +
                        ". Inspect the guest's PostMigration/status.json and first-boot.log.");
                }
                if (code == 30 && outText.Contains("BAREPROX_WARNING:", StringComparison.Ordinal))
                {
                    var warningPayload = ReadSingleEvidenceLine(outText, "BAREPROX_WARNING", 160);
                    var warningMarker = Regex.Match(warningPayload ?? "",
                        @"\A(firstboot-reported-failure|firstboot-completed-with-warnings);build=(14393|17763|20348|26100)\z",
                        RegexOptions.CultureInvariant);
                    if (warningMarker.Success)
                    {
                        var detail = Regex.Match(outText, @"(?m)^BAREPROX_DETAIL:([^\r\n]*)",
                            RegexOptions.CultureInvariant);
                        var description = detail.Success ? detail.Groups[1].Value.Trim() : "Guest reported an incomplete post-migration task.";
                        if (description.Length > 1300) description = description[..1300];
                        var complete = warningMarker.Groups[1].Value == "firstboot-completed-with-warnings";
                        var warning = (complete
                            ? "Windows first boot completed with warnings: "
                            : "Windows first-boot configuration incomplete: ") + description;
                        _logger.LogWarning("VMID {Vmid}: {Warning}", vmid, warning);
                        return new Result(vmid, timer.Elapsed,
                            "BAREPROX_WARNING:" + warningMarker.Groups[1].Value,
                            warningMarker.Groups[2].Value, warning,
                            checks.Storage, checks.Network, checks.VmwareCleanup,
                            artifacts, inputs, stageInputs, stageOutputs, postconditions);
                    }
                }
                if (code == 0)
                {
                    var okPayload = ReadSingleEvidenceLine(outText, "BAREPROX_OK", 160);
                    var marker = Regex.Match(okPayload ?? "",
                        @"\Afirstboot-complete;windows-running;qemu-ga-running;task-removed;build=(14393|17763|20348|26100)\z",
                        RegexOptions.CultureInvariant);
                    if (marker.Success)
                    {
                        _logger.LogInformation("VMID {Vmid}: Windows first-boot check succeeded after {Elapsed}.", vmid, timer.Elapsed);
                        return new Result(vmid, timer.Elapsed,
                            "BAREPROX_OK:firstboot-complete;windows-running;qemu-ga-running;task-removed",
                            marker.Groups[1].Value, null,
                            checks.Storage, checks.Network, checks.VmwareCleanup,
                            artifacts, inputs, stageInputs, stageOutputs, postconditions);
                    }
                }
                // Preserve the specific allowlisted guest state in queue
                // progress. The task can be working normally for minutes after
                // initial QGA/network readiness. Never treat a pending marker
                // as verified success or reveal arbitrary guest output.
                var pending = code == 10
                    ? ReadSingleEvidenceLine(outText, "BAREPROX_PENDING", 80)
                    : null;
                lastState = pending switch
                {
                    "status-file-not-created" =>
                        "Windows first-boot status has not been created yet",
                    "status-file-not-ready" =>
                        "Windows first-boot status is being written",
                    "firstboot-stage-storage" => "Running Windows storage restoration",
                    "firstboot-stage-network" => "Running Windows network restoration",
                    "firstboot-stage-cleanup-vmware" => "Running VMware hardware / VMCI cleanup",
                    "firstboot-stage-cleanup-vmware-both" => "Running VMware hardware / VMCI cleanup",
                    "firstboot-stage-cleanup-vmware-hardware" => "Running VMware hardware cleanup",
                    "firstboot-stage-cleanup-vmware-vmci" => "Running VMware VMCI cleanup",
                    "firstboot-stage-cleanup-vmware-none" => "Checking VMware cleanup",
                    "firstboot-stage-cleanup-guestprep" => "Running GuestPrep hardware cleanup",
                    "firstboot-in-progress" =>
                        "Windows first-boot configuration is still running",
                    "firstboot-task-still-present" =>
                        "Windows first-boot task remains registered; waiting for task removal",
                    _ => "Windows first-boot probe returned no recognized completion marker"
                };
            }
            catch (NativeGuestFirstBootFailureException)
            {
                throw; // Positive guest-reported failure is terminal.
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (e is IOException or JsonException or
                InvalidOperationException or TimeoutException or InvalidDataException)
            {
                // QGA and Windows Update can interrupt read-only probes
                // during first boot. Keep the operator-facing state actionable
                // without exposing raw guest output or exception messages.
                // Preserve the original retry cadence and verification deadline.
                lastState = e switch
                {
                    IOException =>
                        "Proxmox/QEMU Guest Agent could not complete the Windows status check; retrying",
                    TimeoutException =>
                        "Windows guest status check timed out; retrying",
                    JsonException =>
                        "Windows guest status response could not be read; retrying",
                    InvalidDataException =>
                        "Windows guest status response is incomplete or invalid; retrying",
                    InvalidOperationException =>
                        "Windows guest status check could not complete; retrying",
                    _ => "Windows guest status is not available yet; retrying"
                };
                _logger.LogDebug("VMID {Vmid}: Windows first-boot probe retry ({ProblemType}).",
                    vmid, e.GetType().Name);
            }
            // Report changes in guest state once. A still-pending read-only
            // probe is not a new milestone; keep periodic heartbeats at Debug
            // rather than repeating the full wait at Information level.
            if (!string.Equals(lastState, lastLoggedState, StringComparison.Ordinal))
            {
                _logger.LogInformation("VMID {Vmid}: waiting for Windows first boot; {State}.",
                    vmid, lastState);
                lastLoggedState = lastState;
                wait.Describe("Windows first boot · " + lastState);
                nextHeartbeat = timer.Elapsed + TimeSpan.FromMinutes(1);
                // Reflect changes in the VM migration log, not just server
                // logs. A diagnostic logging failure must never cause the
                // original, read-only QGA verification to fail.
                if (onStateChanged is not null)
                {
                    try
                    {
                        await onStateChanged(lastState, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception reportingError)
                    {
                        _logger.LogWarning(reportingError,
                            "VMID {Vmid}: first-boot progress could not be recorded; verification continues.",
                            vmid);
                    }
                }
            }
            else if (timer.Elapsed >= nextHeartbeat)
            {
                _logger.LogDebug("VMID {Vmid}: Windows first boot still pending; elapsed {Elapsed}, remaining {Remaining}.",
                    vmid, timer.Elapsed, deadline - DateTime.UtcNow);
                nextHeartbeat = timer.Elapsed + TimeSpan.FromMinutes(1);
            }
            if (DateTime.UtcNow < deadline)
                await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"Windows first boot was not verified for VMID {vmid}. Last state: {lastState}.");
    }

    /// <summary>
    /// D4 isolated, read-only destination static IPv4 observation through
    /// the original Proxmox VMID's QGA. The caller MUST separately prove the
    /// original migration attempt, immutable plan and registered D4 task.
    /// This method does not remove a task or mark PreserveIpAddresses Verified.
    /// It launches the GuestPrep observation only once; unknown QGA outcome
    /// is not evidence of success, and is never retried automatically here.
    /// </summary>
    public sealed record D4StaticIpv4Observation(
        int VmId, string Nonce, long GuestProcessId, DateTimeOffset ObservedUtc);

    public sealed record D4DhcpIpv4Observation(
        int VmId, string Nonce, long GuestProcessId, DateTimeOffset ObservedUtc);
    public sealed record D4DhcpPolicyObservation(
        int VmId, string Nonce, long GuestProcessId, DateTimeOffset ObservedUtc);
    public sealed record D4DhcpFinalPolicyObservation(
        int VmId, string Nonce, long GuestProcessId, DateTimeOffset ObservedUtc);
    public sealed record D4SiteTcpObservation(
        int VmId, string Nonce, long GuestProcessId, DateTimeOffset ObservedUtc);

    public async Task<D4StaticIpv4Observation> ObserveD4StaticIpv4Async(
        SshClient connectedProxmoxSsh, int vmid, string nonce,
        string expectedSourceSha256, string expectedMappingSha256,
        CancellationToken ct)
    {
        var receipt = await ObserveD4NetworkAsync(
            connectedProxmoxSsh, vmid, nonce, expectedSourceSha256,
            expectedMappingSha256, dhcpIpv4: false, dhcpPolicy: false,
            finalPolicy: false, ct).ConfigureAwait(false);
        return new D4StaticIpv4Observation(
            receipt.VmId, receipt.Nonce, receipt.GuestProcessId,
            receipt.ObservedUtc);
    }

    /// <summary>
    /// Independent read-only DHCPv4 observation (does not certify a fixed
    /// IP address or PreserveIpAddresses). Not used by active queue dispatch.
    /// Its distinct marker must not authorize static-only task retirement.
    /// </summary>
    public async Task<D4DhcpIpv4Observation> ObserveD4DhcpIpv4Async(
        SshClient connectedProxmoxSsh, int vmid, string nonce,
        string expectedSourceSha256, string expectedMappingSha256,
        CancellationToken ct)
    {
        var receipt = await ObserveD4NetworkAsync(
            connectedProxmoxSsh, vmid, nonce, expectedSourceSha256,
            expectedMappingSha256, dhcpIpv4: true, dhcpPolicy: false,
            finalPolicy: false, ct).ConfigureAwait(false);
        return new D4DhcpIpv4Observation(
            receipt.VmId, receipt.Nonce, receipt.GuestProcessId,
            receipt.ObservedUtc);
    }

    /// <summary>
    /// Dormant second independent QGA process, never an automatic replay of
    /// the original DHCP lease observation. Requires its own SQLite intent
    /// and validated original PID receipt at the coordinator boundary.
    /// DNS query traffic is bounded to the NIC's configured resolvers.
    /// </summary>
    public async Task<D4DhcpPolicyObservation> ObserveD4DhcpPolicyAsync(
        SshClient connectedProxmoxSsh, int vmid, string nonce,
        string expectedSourceSha256, string expectedMappingSha256,
        CancellationToken ct)
    {
        var receipt = await ObserveD4NetworkAsync(
            connectedProxmoxSsh, vmid, nonce, expectedSourceSha256,
            expectedMappingSha256, dhcpIpv4: true, dhcpPolicy: true,
            finalPolicy: false, ct).ConfigureAwait(false);
        return new D4DhcpPolicyObservation(
            receipt.VmId, receipt.Nonce, receipt.GuestProcessId,
            receipt.ObservedUtc);
    }

    /// <summary>
    /// A THIRD nonce/PID-bound D4 network observation. Requires a separate
    /// original-attempt SQLite intent and earlier verified DHCP policy
    /// observation from the coordinator. No task changes or completed result.
    /// </summary>
    public async Task<D4DhcpFinalPolicyObservation> ObserveD4DhcpFinalPolicyAsync(
        SshClient connectedProxmoxSsh, int vmid, string nonce,
        string expectedSourceSha256, string expectedMappingSha256,
        CancellationToken ct)
    {
        var receipt = await ObserveD4NetworkAsync(
            connectedProxmoxSsh, vmid, nonce, expectedSourceSha256,
            expectedMappingSha256, dhcpIpv4: true, dhcpPolicy: true,
            finalPolicy: true, ct).ConfigureAwait(false);
        return new D4DhcpFinalPolicyObservation(
            receipt.VmId, receipt.Nonce, receipt.GuestProcessId,
            receipt.ObservedUtc);
    }

    /// <summary>
    /// Dormant exact-VMID QGA TCP site diagnostic. Trust in the policy SHA
    /// must be established by original signed staging and the SQLite receipt.
    /// A TCP handshake does NOT certify application readiness or IP identity.
    /// </summary>
    public async Task<D4SiteTcpObservation> ObserveD4SiteTcpAsync(
        SshClient connectedProxmoxSsh, int vmid, string nonce,
        string expectedSourceSha256, string expectedMappingSha256,
        string approvedSitePolicySha256, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(approvedSitePolicySha256))
            throw new InvalidDataException(
                "D4 site diagnostic requires the original signed, SQLite-pinned policy SHA-256.");
        var receipt = await ObserveD4NetworkAsync(
            connectedProxmoxSsh, vmid, nonce, expectedSourceSha256,
            expectedMappingSha256, dhcpIpv4: true, dhcpPolicy: true,
            finalPolicy: true, ct, approvedSitePolicySha256)
            .ConfigureAwait(false);
        return new D4SiteTcpObservation(
            receipt.VmId, receipt.Nonce, receipt.GuestProcessId,
            receipt.ObservedUtc);
    }

    public sealed record D4NetworkConfigurationObservation(
        int VmId, string Nonce, long GuestProcessId, DateTimeOffset ObservedUtc);

    // Explicit local configuration mode: never invokes the DNS-response or
    // site TCP diagnostic commands. Supports static and mixed DHCPv4 NICs.
    public async Task<D4NetworkConfigurationObservation> ObserveD4NetworkConfigurationAsync(
        SshClient connectedProxmoxSsh, int vmid, string nonce,
        string expectedSourceSha256, string expectedMappingSha256, CancellationToken ct)
    {
        var receipt = await ObserveD4NetworkAsync(connectedProxmoxSsh, vmid, nonce,
            expectedSourceSha256, expectedMappingSha256, dhcpIpv4: true, dhcpPolicy: false,
            finalPolicy: true, ct, configurationOnly: true).ConfigureAwait(false);
        return new D4NetworkConfigurationObservation(receipt.VmId, receipt.Nonce,
            receipt.GuestProcessId, receipt.ObservedUtc);
    }

    private sealed record D4NetworkObservation(
        int VmId, string Nonce, long GuestProcessId, DateTimeOffset ObservedUtc);

    private async Task<D4NetworkObservation> ObserveD4NetworkAsync(
        SshClient connectedProxmoxSsh, int vmid, string nonce,
        string expectedSourceSha256, string expectedMappingSha256,
        bool dhcpIpv4, bool dhcpPolicy, bool finalPolicy, CancellationToken ct,
        string? approvedSitePolicySha256 = null, bool configurationOnly = false)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        if ((configurationOnly && (!dhcpIpv4 || dhcpPolicy || !finalPolicy || approvedSitePolicySha256 is not null)) ||
            !connectedProxmoxSsh.IsConnected || vmid <= 0 ||
            nonce is null || nonce.Length != 32 ||
            nonce.Any(ch => !Uri.IsHexDigit(ch) || char.IsUpper(ch)) ||
            expectedSourceSha256 is null || expectedSourceSha256.Length != 64 ||
            expectedSourceSha256.Any(ch => !Uri.IsHexDigit(ch) || char.IsLower(ch)) ||
            expectedMappingSha256 is null || expectedMappingSha256.Length != 64 ||
            expectedMappingSha256.Any(ch => !Uri.IsHexDigit(ch) || char.IsLower(ch)) ||
            (approvedSitePolicySha256 is not null &&
                (approvedSitePolicySha256.Length != 64 ||
                 approvedSitePolicySha256.Any(ch =>
                     !Uri.IsHexDigit(ch) || char.IsLower(ch)) ||
                 !finalPolicy || !dhcpIpv4 || !dhcpPolicy)))
            throw new InvalidDataException(
                "D4 Windows network observation needs pinned VMID, nonce, source and mapping SHA-256.");

        // EncodedCommand avoids passing any user-controlled shell expression.
        // Only the validated 128-bit nonce is included as a quoted literal.
        var guestCommand =
            "$ErrorActionPreference='Stop';" +
            "$exe='C:\\ProgramData\\BareProx\\Staging\\Invoke-BareProxGuestPrep.ps1';" +
            "if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { exit 11 };" +
            "& powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $exe " + (configurationOnly ? "verify-d4-network-configuration" : approvedSitePolicySha256 is not null
                ? "verify-d4-site-readiness" : finalPolicy
                    ? "verify-d4-dhcpv4-final-policy" : dhcpPolicy
                    ? "verify-d4-dhcpv4-policy" : dhcpIpv4
                        ? "verify-d4-dhcpv4-firstboot-result"
                        : "verify-d4-network-firstboot-result") +
            " --nonce '" + nonce +
            "' --expected-source-sha256 '" + expectedSourceSha256 +
            "' --expected-mapping-sha256 '" + expectedMappingSha256 + "'" +
            (approvedSitePolicySha256 is null ? "" :
                " --expected-site-policy-sha256 '" +
                    approvedSitePolicySha256 + "'") + ";" +
            "exit $LASTEXITCODE";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(guestCommand));
        var commandText = "qm guest exec " + vmid +
            " --timeout 180 -- powershell.exe -NoProfile -NonInteractive -EncodedCommand " +
            encoded;
        ct.ThrowIfCancellationRequested();

        using var command = connectedProxmoxSsh.CreateCommand(commandText);
        command.CommandTimeout = TimeSpan.FromSeconds(200);
        var output = command.Execute();
        if (command.ExitStatus != 0 || output.Length > 512 * 1024)
            throw new InvalidDataException("D4 read-only Proxmox QGA process could not be started.");
        using var response = JsonDocument.Parse(output);
        var status = UnwrapQgaResult(response.RootElement);
        if (!status.TryGetProperty("pid", out var pidValue) ||
            pidValue.ValueKind != JsonValueKind.Number ||
            !pidValue.TryGetInt64(out var pid) || pid <= 0)
            throw new InvalidDataException("D4 destination QGA process PID is missing.");

        // QGA can return a PID before it returns an exit code. Poll ONLY the
        // original PID, never start another guest command after an unknown
        // or interrupted reply.
        if (!status.TryGetProperty("exitcode", out var exitCode))
        {
            var until = DateTimeOffset.UtcNow.AddMinutes(3);
            bool completed = false;
            while (DateTimeOffset.UtcNow < until)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                using var probe = connectedProxmoxSsh.CreateCommand(
                    "qm guest exec-status " + vmid + " " + pid);
                probe.CommandTimeout = TimeSpan.FromSeconds(20);
                var raw = probe.Execute();
                if (probe.ExitStatus != 0 || raw.Length > 512 * 1024)
                    throw new InvalidDataException("D4 destination guest process status unavailable.");
                using var responseStatus = JsonDocument.Parse(raw);
                var observation = UnwrapQgaResult(responseStatus.RootElement);
                if (observation.TryGetProperty("exitcode", out var code))
                {
                    status = observation.Clone();
                    completed = true;
                    break;
                }
            }
            if (!completed)
                throw new TimeoutException(
                    "D4 guest observation did not finish; original process outcome remains unknown.");
        }
        if (!status.TryGetProperty("exitcode", out var finalExit) ||
            finalExit.ValueKind != JsonValueKind.Number ||
            !finalExit.TryGetInt32(out var exit) || exit != 0 ||
            status.TryGetProperty("out-truncated", out var truncated) &&
            truncated.ValueKind == JsonValueKind.True)
            throw new InvalidDataException(
                "D4 destination guest verification failed or returned truncated evidence.");

        var text = DecodeCapturedOutput(status);
        var matches = Regex.Matches(text,
            configurationOnly ? @"(?m)^BAREPROX_D4_NETWORK_CONFIGURATION_OBSERVED:([0-9a-f]{32})\r?$"
                : approvedSitePolicySha256 is not null
                ? @"(?m)^BAREPROX_D4_SITE_TCP_DIAGNOSTIC:([0-9a-f]{32})\r?$"
                : finalPolicy
                ? @"(?m)^BAREPROX_D4_DHCP_FINAL_POLICY_OBSERVED:([0-9a-f]{32})\r?$"
                : dhcpPolicy
                    ? @"(?m)^BAREPROX_D4_DHCP_POLICY_OBSERVED:([0-9a-f]{32})\r?$"
                    : dhcpIpv4
                        ? @"(?m)^BAREPROX_D4_DHCP_IPV4_OBSERVED:([0-9a-f]{32})\r?$"
                        : @"(?m)^BAREPROX_D4_STATIC_IPV4_OBSERVED:([0-9a-f]{32})\r?$",
            RegexOptions.CultureInvariant);
        if (matches.Count != 1 ||
            !string.Equals(matches[0].Groups[1].Value, nonce,
                StringComparison.Ordinal))
            throw new InvalidDataException(
                "D4 destination network observation proof is missing, duplicated or belongs to a different attempt.");

        return new D4NetworkObservation(
            vmid, nonce, pid, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// D4 destination-only one-way task retirement. The caller must persist
    /// its original-attempt deletion intent before invoking this method,
    /// after independent static IPv4 observation. A lost QGA response does
    /// not permit repeating the first command. This never touches the legacy
    /// BareProx-PostMigration task, storage or guest NIC configuration.
    /// </summary>
    public sealed record D4TaskRetirementReceipt(
        int VmId, string Nonce, long RemovalPid, long VerificationPid,
        DateTimeOffset StartedUtc, DateTimeOffset VerifiedUtc);

    public async Task<D4TaskRetirementReceipt> RetireD4NetworkTaskAsync(
        SshClient connectedProxmoxSsh, int vmid, string nonce,
        string expectedSourceSha256, string expectedMappingSha256,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        if (!connectedProxmoxSsh.IsConnected || vmid <= 0 ||
            nonce is null || nonce.Length != 32 ||
            nonce.Any(ch => !Uri.IsHexDigit(ch) || char.IsUpper(ch)) ||
            expectedSourceSha256 is null || expectedSourceSha256.Length != 64 ||
            expectedSourceSha256.Any(ch => !Uri.IsHexDigit(ch) || char.IsLower(ch)) ||
            expectedMappingSha256 is null || expectedMappingSha256.Length != 64 ||
            expectedMappingSha256.Any(ch => !Uri.IsHexDigit(ch) || char.IsLower(ch)))
            throw new InvalidDataException(
                "D4 task retirement needs pinned Proxmox VMID, nonce, source and mapping SHA-256.");

        async Task<(long Pid, DateTimeOffset AtUtc)> RunOnceAsync(
            string command, string marker)
        {
            ct.ThrowIfCancellationRequested();
            var payload = "$ErrorActionPreference='Stop';" +
                "$exe='C:\\ProgramData\\BareProx\\Staging\\Invoke-BareProxGuestPrep.ps1';" +
                "if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { exit 11 };" +
                "& powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $exe " + command + " --nonce '" + nonce +
                "' --expected-source-sha256 '" + expectedSourceSha256 +
                "' --expected-mapping-sha256 '" + expectedMappingSha256 + "'" +
                (command == "retire-d4-network-task" ? " --apply --yes;" : ";") +
                "exit $LASTEXITCODE";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(payload));
            using var ssh = connectedProxmoxSsh.CreateCommand(
                "qm guest exec " + vmid +
                " --timeout 180 -- powershell.exe -NoProfile -NonInteractive -EncodedCommand " +
                encoded);
            ssh.CommandTimeout = TimeSpan.FromSeconds(200);
            var raw = ssh.Execute();
            if (ssh.ExitStatus != 0 || raw.Length > 512 * 1024)
                throw new InvalidDataException(
                    "D4 task guest process start failed or its result is unavailable.");
            using var json = JsonDocument.Parse(raw);
            var status = UnwrapQgaResult(json.RootElement);
            if (!status.TryGetProperty("pid", out var pidJson) ||
                pidJson.ValueKind != JsonValueKind.Number ||
                !pidJson.TryGetInt64(out long pid) || pid <= 0)
                throw new InvalidDataException(
                    "D4 task retirement guest process returned no positive PID.");
            if (!status.TryGetProperty("exitcode", out _))
            {
                var deadline = DateTimeOffset.UtcNow.AddMinutes(3);
                bool finished = false;
                while (DateTimeOffset.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                    using var probe = connectedProxmoxSsh.CreateCommand(
                        "qm guest exec-status " + vmid + " " + pid);
                    probe.CommandTimeout = TimeSpan.FromSeconds(20);
                    var response = probe.Execute();
                    if (probe.ExitStatus != 0 || response.Length > 512 * 1024)
                        throw new InvalidDataException(
                            "D4 task retirement original guest PID cannot be audited.");
                    using var details = JsonDocument.Parse(response);
                    var current = UnwrapQgaResult(details.RootElement);
                    if (current.TryGetProperty("exitcode", out _))
                    {
                        status = current.Clone();
                        finished = true;
                        break;
                    }
                }
                if (!finished)
                    throw new TimeoutException(
                        "D4 task retirement guest process has unknown outcome; no replay.");
            }
            if (!status.TryGetProperty("exitcode", out var code) ||
                code.ValueKind != JsonValueKind.Number ||
                !code.TryGetInt32(out int exit) || exit != 0 ||
                status.TryGetProperty("out-truncated", out var truncated) &&
                truncated.ValueKind == JsonValueKind.True)
                throw new InvalidDataException(
                    "D4 task retirement or independent audit did not complete successfully.");
            var output = DecodeCapturedOutput(status);
            var markers = Regex.Matches(output,
                "(?m)^" + marker + ":([0-9a-f]{32})\\r?$",
                RegexOptions.CultureInvariant);
            if (markers.Count != 1 ||
                !string.Equals(markers[0].Groups[1].Value, nonce,
                    StringComparison.Ordinal))
                throw new InvalidDataException(
                    "D4 task retirement guest receipt does not match the original nonce.");
            return (pid, DateTimeOffset.UtcNow);
        }

        var started = DateTimeOffset.UtcNow;
        var removed = await RunOnceAsync(
            "retire-d4-network-task", "BAREPROX_D4_TASK_RETIREMENT_APPLIED")
            .ConfigureAwait(false);
        var checkedAbsent = await RunOnceAsync(
            "verify-d4-network-task-retired", "BAREPROX_D4_TASK_RETIREMENT_VERIFIED")
            .ConfigureAwait(false);
        if (removed.Pid == checkedAbsent.Pid ||
            checkedAbsent.AtUtc < removed.AtUtc)
            throw new InvalidDataException(
                "D4 task retirement needs two distinct chronological QGA process receipts.");
        return new D4TaskRetirementReceipt(
            vmid, nonce, removed.Pid, checkedAbsent.Pid,
            started, checkedAbsent.AtUtc);
    }

    // The complete UTF-16 encoded probe exceeds Windows CreateProcess's
    // 32,767-character limit. Compress the unchanged read-only script in
    // memory; a short PS 5.1 loader expands it without guest file staging.
    internal static string BuildFirstBootProbeCommand(int vmid)
    {
        if (vmid <= 0) throw new ArgumentOutOfRangeException(nameof(vmid));
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(GuestScript);
            gzip.Write(bytes, 0, bytes.Length);
        }
        var compressed = Convert.ToBase64String(buffer.ToArray());
        var loader = "$ErrorActionPreference='Stop';" +
            "$b=[Convert]::FromBase64String('" + compressed + "');" +
            "$m=[IO.MemoryStream]::new([byte[]]$b);" +
            "$g=[IO.Compression.GZipStream]::new($m,[IO.Compression.CompressionMode]::Decompress);" +
            "$r=[IO.StreamReader]::new($g,[Text.Encoding]::UTF8);" +
            "try{& ([ScriptBlock]::Create($r.ReadToEnd()))}" +
            "finally{$r.Dispose();$g.Dispose();$m.Dispose()}";
        var windowsCommand = "powershell.exe -NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(loader));
        if (windowsCommand.Length >= 30000)
            throw new InvalidDataException("Windows first-boot probe exceeds the safe command-line bound.");
        return "qm guest exec " + vmid + " --timeout 25 -- " + windowsCommand;
    }

    private static async Task<JsonElement> WaitExistingProcessAsync(
        SshClient ssh, int vmid, long pid, CancellationToken ct)
    {
        for (int i = 0; i < 12; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var command = ssh.CreateCommand(
                "qm guest exec-status " + vmid + " " + pid);
            command.CommandTimeout = TimeSpan.FromSeconds(20);
            var output = command.Execute();
            if (command.ExitStatus != 0)
                throw new IOException("QEMU guest process status unavailable.");
            if (output.Length is < 2 or > 512 * 1024)
                throw new InvalidDataException(
                    "Windows firstboot QGA process status is empty or oversized.");
            using var json = JsonDocument.Parse(output,
                new JsonDocumentOptions { MaxDepth = 32 });
            var root = json.RootElement;
            var result = UnwrapQgaResult(root);
            if (result.TryGetProperty("exitcode", out var code) &&
                code.ValueKind == JsonValueKind.Number)
                return result.Clone();
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        throw new TimeoutException("QEMU guest process did not exit before probe deadline.");
    }

    private static JsonElement UnwrapQgaResult(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("QGA guest process result is not an object.");
        if (result.TryGetProperty("result", out var wrapped))
        {
            if (wrapped.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("QGA guest process returned an invalid result wrapper.");
            return wrapped;
        }
        return result;
    }

    // Every evidence marker must occur exactly once as a complete output
    // line, even if a duplicate line is malformed or too long to parse.
    // Otherwise a valid marker plus an injected/truncated duplicate could
    // silently be accepted as positive guest-local evidence.
    private static string? ReadSingleEvidenceLine(string output, string marker, int maximumLength)
    {
        var starts = Regex.Matches(output, @"(?m)^" + Regex.Escape(marker) + ":",
            RegexOptions.CultureInvariant);
        if (starts.Count != 1) return null;
        int begin = starts[0].Index + starts[0].Length;
        int end = output.IndexOf('\n', begin);
        if (end < 0) end = output.Length;
        var line = output[begin..end];
        if (line.EndsWith('\r')) line = line[..^1];
        if (line.Length is < 1 || line.Length > maximumLength ||
            line.Any(c => c < ' ' || c > '~'))
            return null;
        return line;
    }

    private static (string Storage, string Network, string VmwareCleanup) ReadStageChecks(string output)
    {
        // Missing, malformed or duplicate checks remain unknown; no
        // success is derived from OS boot or an unrelated QGA marker.
        var payload = ReadSingleEvidenceLine(output, "BAREPROX_CHECKS", 200);
        if (payload is null) return ("unknown", "unknown", "unknown");
        var match = Regex.Match(payload,
            @"\Astorage=(ok|warning|pending|skipped|unknown);network=(ok|warning|pending|skipped|unknown);vmware=(ok|warning|pending|skipped|unknown)\z",
            RegexOptions.CultureInvariant);
        return match.Success
            ? (match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value)
            : ("unknown", "unknown", "unknown");
    }

    // Parse only the fixed, bounded SHA-256 inventory emitted by this probe.
    // Missing, malformed or duplicate markers yield NO byte fingerprint.
    // A hash of guest-local content does not prove origin or freshness.
    private static FirstBootArtifact[] ReadArtifactDigests(string output)
    {
        var payload = ReadSingleEvidenceLine(output, "BAREPROX_ARTIFACTS", 550);
        if (payload is null) return Array.Empty<FirstBootArtifact>();
        string[] names = ["status", "storage", "network", "cleanup-vmware", "cleanup-guestprep"];
        var parts = payload.Split(';');
        if (parts.Length != names.Length) return Array.Empty<FirstBootArtifact>();
        var artifacts = new System.Collections.Generic.List<FirstBootArtifact>(names.Length);
        for (int i = 0; i < names.Length; i++)
        {
            var prefix = names[i] + "=";
            if (!parts[i].StartsWith(prefix, StringComparison.Ordinal))
                return Array.Empty<FirstBootArtifact>();
            var value = parts[i][prefix.Length..];
            if (value is "missing" or "invalid") continue;
            var match = Regex.Match(value, @"\A([1-9][0-9]{0,6}):([0-9A-F]{64})\z",
                RegexOptions.CultureInvariant);
            if (!match.Success || !long.TryParse(match.Groups[1].Value, out var size) ||
                size > 2097152) return Array.Empty<FirstBootArtifact>();
            artifacts.Add(new FirstBootArtifact(names[i], size, match.Groups[2].Value));
        }
        return artifacts.ToArray();
    }

    private static FirstBootArtifact[] ReadInputDigests(string output)
    {
        var payload = ReadSingleEvidenceLine(output, "BAREPROX_INPUTS", 350);
        if (payload is null) return Array.Empty<FirstBootArtifact>();
        string[] names = ["network", "storage", "mapping"];
        var values = payload.Split(';');
        if (values.Length != names.Length) return Array.Empty<FirstBootArtifact>();
        var observed = new System.Collections.Generic.List<FirstBootArtifact>(names.Length);
        for (int i = 0; i < names.Length; i++)
        {
            if (!values[i].StartsWith(names[i] + "=", StringComparison.Ordinal))
                return Array.Empty<FirstBootArtifact>();
            string entry = values[i][(names[i].Length + 1)..];
            if (entry == "unavailable") continue;
            var match = Regex.Match(entry,
                @"\A([1-9][0-9]{0,6}):([0-9A-F]{64})\z",
                RegexOptions.CultureInvariant);
            if (!match.Success || !long.TryParse(match.Groups[1].Value, out var size) ||
                size > 8388608) return Array.Empty<FirstBootArtifact>();
            observed.Add(new FirstBootArtifact(names[i], size, match.Groups[2].Value));
        }
        return observed.ToArray();
    }

    private static FirstBootArtifact[] ReadStageInputDigests(string output) =>
        ReadFixedStageDigests(output, "BAREPROX_STAGE_INPUTS",
            ["network", "storage", "mapping"], 8388608);

    private static FirstBootArtifact[] ReadStageOutputDigests(string output) =>
        ReadFixedStageDigests(output, "BAREPROX_STAGE_OUTPUTS",
            ["storage", "network", "cleanup-vmware", "cleanup-guestprep"], 2097152);

    // Strict fixed-name protocol; a missing/duplicated/malformed marker is
    // unavailable, never positive evidence about the guest's source inputs.
    private static FirstBootArtifact[] ReadFixedStageDigests(string output,
        string marker, string[] expected, long maximumBytes)
    {
        var payload = ReadSingleEvidenceLine(output, marker, 550);
        if (payload is null) return Array.Empty<FirstBootArtifact>();
        var fields = payload.Split(';');
        if (fields.Length != expected.Length) return Array.Empty<FirstBootArtifact>();
        var items = new System.Collections.Generic.List<FirstBootArtifact>(expected.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            var prefix = expected[i] + "=";
            if (!fields[i].StartsWith(prefix, StringComparison.Ordinal))
                return Array.Empty<FirstBootArtifact>();
            var value = fields[i][prefix.Length..];
            if (value == "unavailable") continue;
            var digest = Regex.Match(value,
                @"\A([1-9][0-9]{0,6}):([0-9A-F]{64})\z",
                RegexOptions.CultureInvariant);
            if (!digest.Success ||
                !long.TryParse(digest.Groups[1].Value, out var length) ||
                length > maximumBytes)
                return Array.Empty<FirstBootArtifact>();
            items.Add(new FirstBootArtifact(expected[i], length, digest.Groups[2].Value));
        }
        return items.ToArray();
    }

    private static StagePostcondition[] ReadReportedStagePostconditions(string output)
    {
        var payload = ReadSingleEvidenceLine(output, "BAREPROX_POSTCONDITIONS", 240);
        if (payload is null) return Array.Empty<StagePostcondition>();
        string[] labels = ["storage", "network", "vmware", "guestprep"];
        var entries = payload.Split(';');
        if (entries.Length != labels.Length) return Array.Empty<StagePostcondition>();
        var result = new StagePostcondition[labels.Length];
        for (int i = 0; i < labels.Length; i++)
        {
            var match = Regex.Match(entries[i],
                @"\A" + labels[i] + @"=(passed|failed|unknown|invalid):(na|[0-9]{1,4})\z",
                RegexOptions.CultureInvariant);
            if (!match.Success) return Array.Empty<StagePostcondition>();
            string state = match.Groups[1].Value;
            string countToken = match.Groups[2].Value;
            if (((state == "unknown" || state == "invalid") != (countToken == "na")))
                return Array.Empty<StagePostcondition>();
            int? count = null;
            if (countToken != "na")
            {
                if (!int.TryParse(countToken, out int parsed) || parsed > 4096 ||
                    (state == "passed" && parsed == 0 && (i is 0 or 1 or 3)))
                    return Array.Empty<StagePostcondition>();
                count = parsed;
            }
            result[i] = new StagePostcondition(labels[i], state, count);
        }
        return result;
    }

    internal static void RequireUntruncatedOutput(JsonElement status)
    {
        // Raw QGA uses JSON booleans. Proxmox qemu_exec_status explicitly
        // converts those booleans to numeric 1/0 before qm prints JSON.
        // Accept only false or integer zero (or an omitted optional flag).
        // This applies to transport flags, never GuestPrep Success/evidence.
        foreach (var name in new[] { "out-truncated", "err-truncated" })
        {
            if (!status.TryGetProperty(name, out var flag)) continue;
            if (flag.ValueKind == JsonValueKind.False ||
                flag.ValueKind == JsonValueKind.Number &&
                flag.TryGetInt32(out int value) && value == 0)
                continue;
            throw new InvalidDataException(
                "Windows guest agent returned truncated or malformed first-boot output flags.");
        }
    }

    private static string DecodeCapturedOutput(JsonElement status)
    {
        if (!status.TryGetProperty("out-data", out var output) ||
            output.ValueKind != JsonValueKind.String)
            return "";
        var encoded = output.GetString() ?? "";
        // The scripted verification marker is tiny. Bound all potentially
        // guest-controlled text before allocation or Base64 decoding.
        if (encoded.Length > 256 * 1024)
            throw new InvalidDataException(
                "Guest verification output exceeds maximum allowed length.");
        // Proxmox qm guest exec emits decoded plaintext in out-data on
        // supported CLI versions. Raw QGA APIs can return base64 instead.
        // Recognize our bounded, exact protocol markers first, then decode
        // the raw QGA representation when no plaintext marker is present.
        if (encoded.Contains("BAREPROX_OK:", StringComparison.Ordinal) ||
            encoded.Contains("BAREPROX_WARNING:", StringComparison.Ordinal) ||
            encoded.Contains("BAREPROX_PENDING:", StringComparison.Ordinal) ||
            encoded.Contains("BAREPROX_FAILED:", StringComparison.Ordinal))
            return encoded;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            // The Proxmox CLI is also allowed to return ordinary text for
            // non-marker failures. It cannot generate a false success because
            // the caller still demands the exact marker and exit code.
            return encoded;
        }
        if (bytes.Length > 192 * 1024)
            throw new InvalidDataException(
                "Decoded guest verification output is too large.");
        bool utf16 = bytes.Length >= 4 &&
            bytes[1] == 0 && bytes[3] == 0;
        return utf16
            ? Encoding.Unicode.GetString(bytes)
            : Encoding.UTF8.GetString(bytes);
    }

    private sealed class NativeGuestFirstBootFailureException : InvalidOperationException
    {
        public NativeGuestFirstBootFailureException(string message) : base(message) { }
    }
}


