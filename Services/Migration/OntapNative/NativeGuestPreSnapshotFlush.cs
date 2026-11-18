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
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Best-effort cache flush immediately before the first ONTAP safety
/// snapshot. Does NOT freeze writes, invoke VSS or create VMware snapshots.
/// On failure the original crash-consistent snapshot is still requested.
/// </summary>
internal static class NativeGuestPreSnapshotFlush
{
    internal sealed record Result(bool Confirmed, string Detail);
    private const string WindowsScript =
        "$ErrorActionPreference='Stop';" +
        "Import-Module Storage -ErrorAction Stop;" +
        "$v=@(Get-Volume | Where-Object { $_.FileSystem -in @('NTFS','ReFS') });" +
        "if($v.Count -eq 0){exit 2};" +
        "foreach($volume in $v){Write-VolumeCache -InputObject $volume -ErrorAction Stop|Out-Null};" +
        "exit 0";

    internal static async Task<Result> TryFlushAsync(
        HttpClient vcenter, string exactVmId, string username, string password,
        bool windows, CancellationToken cancellationToken)
    {
        if (vcenter is null || string.IsNullOrWhiteSpace(exactVmId) ||
            string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return new(false, "Guest credentials or VMware Guest Operations unavailable.");
        cancellationToken.ThrowIfCancellationRequested();
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(30));
        var token = bounded.Token;
        var vm = "/api/vcenter/vm/" + Uri.EscapeDataString(exactVmId);
        var credentials = new { type = "USERNAME_PASSWORD",
            user_name = username, password, interactive_session = false };
        var executable = windows
            ? @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe" : "/bin/sh";
        var args = windows
            ? "-NoProfile -NonInteractive -EncodedCommand " +
              Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsScript))
            : "-c sync";
        try
        {
            using var create = new StringContent(JsonSerializer.Serialize(new {
                credentials, spec = new { path = executable,
                    arguments = args, start_minimized = true }
            }), Encoding.UTF8, "application/json");
            using var reply = await vcenter.PostAsync(
                vm + "/guest/processes?action=create", create, token).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode)
                return new(false, "Guest process start refused (HTTP " + (int)reply.StatusCode + ").");
            using var pidJson = JsonDocument.Parse(
                await reply.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            if (pidJson.RootElement.ValueKind != JsonValueKind.Number ||
                !pidJson.RootElement.TryGetInt64(out long pid) || pid <= 0)
                return new(false, "Guest flush process identity unconfirmed.");
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var poll = new StringContent(
                    JsonSerializer.Serialize(new { credentials }),
                    Encoding.UTF8, "application/json");
                using var status = await vcenter.PostAsync(
                    vm + "/guest/processes/" + pid + "?action=get", poll, token)
                    .ConfigureAwait(false);
                if (!status.IsSuccessStatusCode)
                    return new(false, "Guest flush completion unavailable (HTTP " +
                        (int)status.StatusCode + ").");
                using var json = JsonDocument.Parse(
                    await status.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                if (json.RootElement.ValueKind != JsonValueKind.Object)
                    return new(false, "Guest flush completion response invalid.");
                if (json.RootElement.TryGetProperty("exit_code", out var code) &&
                    code.ValueKind == JsonValueKind.Number)
                    return code.TryGetInt32(out int exitCode) && exitCode == 0
                        ? new(true, windows ? "Windows volume cache flushed." : "Linux sync completed.")
                        : new(false, "Guest flush reported a nonzero exit code.");
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, "Guest flush unconfirmed after 30 seconds.");
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            // Never return credential/script strings or vCenter response content.
            return new(false, "Guest flush unavailable (" + error.GetType().Name + ").");
        }
    }
}
