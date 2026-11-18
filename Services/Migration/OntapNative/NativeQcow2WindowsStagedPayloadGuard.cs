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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Read-only guest-side manifest verification of the exact Windows payload
/// staged by a FUTURE exclusive native staging owner. No transfers, installs,
/// powers, guest configuration writes or legacy queue changes occur here.
///
/// Requires hashes from the bytes the trusted BareProx staging owner actually
/// uploaded (including the per-VM MAC map), not operator-entered guesses.
/// It checks the guest files before starting either GuestPrep command.
/// </summary>
public static class NativeQcow2WindowsStagedPayloadGuard
{
    private const string Root = @"C:\ProgramData\BareProx\Staging";
    private const string PowerShell =
        @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";

    internal const string LegacyScript = "Invoke-BareProxLegacyWindowsVirtio.ps1";

    private static readonly string[] ExpectedNames = WindowsGuestPrepPayload.ScriptNames.Concat(new[]
    {
        "virtio-win-gt-x64.msi", "qemu-ga-x86_64.msi",
        @"vioscsi\vioscsi.inf", @"vioscsi\vioscsi.sys", @"vioscsi\vioscsi.cat", "mac-table.json"
    }).ToArray();
    private static readonly string[] LegacyNames = [
        .. ExpectedNames.Where(name => name is not ("virtio-win-gt-x64.msi" or "qemu-ga-x86_64.msi")),
        LegacyScript, "virtio-win-guest-tools.exe"
    ];

    /// <summary>
    /// The staged source guest must contain the complete script/driver/map inventory.
    /// Digests must be uppercase/lowercase 64-digit hexadecimal SHA-256,
    /// and the owner must retain them with the unique queue attempt.
    /// </summary>
    public static IReadOnlyList<string> ValidateManifest(
        IReadOnlyDictionary<string, string> manifest, bool legacy = false)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var names = legacy ? LegacyNames : ExpectedNames;
        if (manifest.Count != names.Length)
            throw new InvalidDataException("Native Windows staging manifest must cover all required files.");
        var hashes = new string[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            if (!manifest.TryGetValue(names[i], out var value) ||
                value is null || value.Length != 64 ||
                !value.All(Uri.IsHexDigit))
                throw new InvalidDataException(
                    "Missing or malformed SHA-256 for required Windows staging file.");
            hashes[i] = value.ToUpperInvariant();
        }
        // Count and required keys above enforce an exact manifest, including
        // rejecting extra names when using a case-insensitive dictionary.
        return hashes;
    }

    public static async Task VerifyAsync(
        HttpClient authenticatedVcenter,
        string exactVmId,
        object guestCredentials,
        IReadOnlyDictionary<string, string> hashesByName,
        CancellationToken ct, bool legacy = false)
    {
        ArgumentNullException.ThrowIfNull(authenticatedVcenter);
        ArgumentNullException.ThrowIfNull(guestCredentials);
        var hashes = ValidateManifest(hashesByName, legacy);
        if (string.IsNullOrWhiteSpace(exactVmId) ||
            exactVmId.Length > 128 ||
            exactVmId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new InvalidDataException("Invalid Windows staging VM identifier.");
        if (authenticatedVcenter.BaseAddress?.Scheme != Uri.UriSchemeHttps ||
            !authenticatedVcenter.DefaultRequestHeaders.Contains("vmware-api-session-id"))
            throw new InvalidOperationException("Native Windows staging requires an authenticated vCenter session.");

        // Windows staging calls this directly as well as from bounded
        // GuestPrep requests. Never let an unbounded caller wait forever
        // for a VMware Guest Operations process which may be stuck.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        var operation = deadline.Token;

        var script = BuildVerificationScript(hashes, legacy);
        // PowerShell's -EncodedCommand uses UTF-16 little-endian, not UTF-8.
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var vmPath = "/api/vcenter/vm/" + Uri.EscapeDataString(exactVmId);
        using var payload = new StringContent(JsonSerializer.Serialize(new
        {
            credentials = guestCredentials,
            spec = new
            {
                path = PowerShell,
                arguments = "-NoProfile -NonInteractive -EncodedCommand " + encoded,
                start_minimized = true
            }
        }), Encoding.UTF8, "application/json");
        using var start = await authenticatedVcenter.PostAsync(
            vmPath + "/guest/processes?action=create", payload, operation)
            .ConfigureAwait(false);
        start.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(
            await start.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (result.RootElement.ValueKind != JsonValueKind.Number ||
            !result.RootElement.TryGetInt64(out var pid) || pid <= 0)
            throw new InvalidDataException("vCenter returned no SHA-256 guest probe process PID.");

        while (true)
        {
            operation.ThrowIfCancellationRequested();
            using var body = new StringContent(
                JsonSerializer.Serialize(new { credentials = guestCredentials }),
                Encoding.UTF8, "application/json");
            using var response = await authenticatedVcenter.PostAsync(
                vmPath + "/guest/processes/" + pid + "?action=get", body, operation)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var status = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (status.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Windows staged-payload check returned malformed process status.");
            if (status.RootElement.TryGetProperty("exit_code", out var exit) &&
                exit.ValueKind == JsonValueKind.Number)
            {
                if (!exit.TryGetInt32(out var code) || code != 0)
                    throw new InvalidDataException(
                        "Guest-staged Windows migration payload is missing or differs from the trusted SHA-256 manifest.");
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(3), operation).ConfigureAwait(false);
        }
    }

    private static string BuildVerificationScript(IReadOnlyList<string> expectedHashes, bool legacy)
    {
        var builder = new StringBuilder();
        builder.AppendLine("$ErrorActionPreference = 'Stop'");
        // Server 2012 R2 ships PowerShell 4.0; its GuestPrep files support it.
        builder.AppendLine("if ($PSVersionTable.PSVersion -lt [version]'" + (legacy ? "4.0" : "5.1") +
            "' -or -not [Environment]::Is64BitProcess) { exit 34 }");
        builder.AppendLine("$root = '" + Root + "'");
        builder.AppendLine("$names = @(" +
            string.Join(",", (legacy ? LegacyNames : ExpectedNames).Select(x => "'" + x + "'")) + ")");
        builder.AppendLine("$expected = @(" +
            string.Join(",", expectedHashes.Select(x => "'" + x + "'")) + ")");
        builder.AppendLine("if ($names.Count -ne $expected.Count) { exit 30 }");
        builder.AppendLine("for ($i = 0; $i -lt $names.Count; $i++) {");
        builder.AppendLine("  $path = Join-Path -Path $root -ChildPath $names[$i]");
        builder.AppendLine("  if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { exit 31 }");
        builder.AppendLine("  try { $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }");
        builder.AppendLine("  catch { exit 32 }");
        builder.AppendLine("  if ($actual -cne $expected[$i]) { exit 33 }");
        builder.AppendLine("}");
        if (legacy)
        {
            builder.AppendLine("try {");
            builder.AppendLine("  & (Join-Path $root '" + LegacyScript + "') -Phase Preflight | Out-Null");
            builder.AppendLine("  if ($LASTEXITCODE -ne 0) { exit 35 }");
            builder.AppendLine("} catch { exit 35 }");
        }
        builder.AppendLine("exit 0");
        return builder.ToString();
    }
}
