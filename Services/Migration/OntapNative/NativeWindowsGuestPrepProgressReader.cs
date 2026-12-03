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
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.GuestPrep.Contracts;

namespace BareProx.Services.Migration.OntapNative;

// Display-only telemetry from the exact vCenter VM and original GuestPrep
// PID. Authoritative source verification happens at the GuestPrep boundaries.
internal static class NativeWindowsGuestPrepProgressReader
{
    internal sealed record Observation(string Stage, string Label, DateTimeOffset UpdatedUtc);

    internal static async Task<Observation?> TryReadAsync(HttpClient vcenter,
        HttpClientHandler handler, NativeQcow2WindowsGuestPrepProcessService.Request request,
        long pid, DateTimeOffset started, bool allowUntrusted, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        var token = deadline.Token;
        try
        {
            NativeWindowsSignedGuestTransferPolicy.Require(handler, allowUntrusted);
            if (pid <= 0 || vcenter.BaseAddress is not { Scheme: "https", UserInfo.Length: 0 } ||
                !vcenter.DefaultRequestHeaders.Contains("vmware-api-session-id")) return null;
            var vmPath = "/api/vcenter/vm/" + Uri.EscapeDataString(request.ExactVcenterVmId);
            using var spec = new StringContent(JsonSerializer.Serialize(new
            {
                credentials = new { type = "USERNAME_PASSWORD", user_name = request.GuestUsername,
                    password = request.GuestPassword, interactive_session = false },
                spec = new { path = @"C:\ProgramData\BareProx\Staging\autoprep-progress.json" }
            }), Encoding.UTF8, "application/json");
            using var response = await vcenter.PostAsync(vmPath + "/guest/filesystem?action=create", spec, token);
            response.EnsureSuccessStatusCode();
            var raw = JsonSerializer.Deserialize<string>(await ReadAsync(response, 8192, token));
            raw = raw?.Replace("https://*/", "https://" + vcenter.BaseAddress.Authority + "/", StringComparison.Ordinal);
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
                url.UserInfo.Length != 0 || url.Fragment.Length != 0 || url.AbsolutePath.Length is < 2 or > 1024)
                return null;
            // Preserve the authenticated vCenter/signed file client separation.
            // No guest credentials or vCenter session headers go to this URL.
            using var transfer = new HttpClient(handler, disposeHandler: false);
            using var downloaded = await transfer.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            downloaded.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await ReadAsync(downloaded, 8192, token),
                new JsonDocumentOptions { MaxDepth = 5 });
            var progress = json.RootElement;
            if (progress.ValueKind != JsonValueKind.Object ||
                progress.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != progress.EnumerateObject().Count() ||
                progress.GetProperty("SchemaVersion").GetInt32() != 1 ||
                progress.GetProperty("ProcessId").GetInt64() != pid ||
                progress.GetProperty("Phase").GetString() != "Prepare") return null;
            var updated = progress.GetProperty("UpdatedUtc").GetDateTimeOffset();
            if (updated < started.AddMinutes(-2) || updated > DateTimeOffset.UtcNow.AddMinutes(1)) return null;
            var operations = progress.GetProperty("SelectedOperations");
            if ((request.SelectedOperations is null) != (operations.ValueKind == JsonValueKind.Null)) return null;
            if (request.SelectedOperations is not null && (operations.ValueKind != JsonValueKind.Array ||
                WindowsGuestPrepSelection.Canonical(operations.EnumerateArray().Select(x => x.GetString()!).ToArray()) !=
                WindowsGuestPrepSelection.Canonical(request.SelectedOperations))) return null;
            var stage = progress.GetProperty("Stage").GetString();
            if (!(request.SelectedOperations is null ? new[] { "scsi", "verify-scsi", "guest-software", "network-capture", "storage-capture", "firstboot" }
                    : WindowsGuestPrepSelection.InitialStages(request.SelectedOperations, request.DeferVirtio)).Contains(stage, StringComparer.Ordinal)) return null;
            var label = stage switch
            {
                "scsi" => "Injecting VirtIO SCSI driver",
                "verify-scsi" => "Verifying VirtIO SCSI driver",
                "guest-software" => "Installing or verifying QEMU Guest Agent and VirtIO drivers",
                "legacy-guest-software" => "Preparing Windows Server 2012 R2 guest software",
                "network-capture" => "Capturing source network settings",
                "storage-capture" => "Capturing source storage settings",
                "firstboot" => "Configuring Windows first boot",
                _ => null
            };
            return label is null ? null : new(stage!, label, updated);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or
            InvalidOperationException or ArgumentException or FormatException or System.Collections.Generic.KeyNotFoundException)
        { return null; } // Missing/old/malformed telemetry cannot fail preparation.
    }

    private static async Task<byte[]> ReadAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is long size && (size <= 0 || size > limit))
            throw new InvalidDataException("Progress response exceeds limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var bytes = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) != 0)
        {
            if (bytes.Length + read > limit) throw new InvalidDataException("Progress response exceeds limit.");
            bytes.Write(buffer, 0, read);
        }
        return bytes.ToArray();
    }
}
