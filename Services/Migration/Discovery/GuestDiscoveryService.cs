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

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BareProx.Services.Migration.Planning;
using BareProx.Services.Migration.OntapNative;

namespace BareProx.Services.Migration;

// A separate observation owner. Database callbacks journal its own intent/PID;
// no queue owner, installs, guest power calls or preparation services are used.
internal static class GuestDiscoveryService
{
    internal static async Task<GuestDiscoveryOutcome> RunAsync(
        HttpClient vcenter, HttpClient transfer, VerifiedGuestProof.DiscoveryAccess access,
        string password, Func<CancellationToken, Task<bool>> proofIsCurrent,
        Func<string, long?, string?, CancellationToken, Task> progress, CancellationToken cancellationToken)
    {
        // Page inventory is supported only for Linux. Authentication and
        // Windows preparation use separate owners.
        if (access.Context.Provider != GuestPrepProvider.Linux)
            return new(false, "GuestInventoryNotSupported");
        var nonce = access.Nonce;
        var vm = "/api/vcenter/vm/" + Uri.EscapeDataString(access.Context.VcenterVmId);
        object credentials = new { type = "USERNAME_PASSWORD", user_name = access.Username,
            password, interactive_session = false };
        string? directory = null;
        string? reportPath = null;
        bool processMayRun = false;
        bool reportOwned = false;
        bool directoryRequestSent = false;
        var stage = "SourceValidation";
        GuestDiscoveryOutcome outcome;
        var remaining = access.ExpiresAtUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return new(false, "VerificationExpired");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(remaining < TimeSpan.FromSeconds(120) ? remaining : TimeSpan.FromSeconds(120));
        var ct = deadline.Token;
        try
        {
            await RequireProofAsync(proofIsCurrent, ct);
            if (!Regex.IsMatch(access.Context.VcenterVmId, @"\A[A-Za-z0-9_-]{1,128}\z"))
                throw new InvalidDataException("InvalidVmIdentity");
            await RequireSourceAsync(vcenter, vm, access.VmUuid, ct);
            var directoryRequest = new Dictionary<string, object?>
            {
                ["credentials"] = credentials, ["prefix"] = "bareprox-discovery-" + nonce + "-", ["suffix"] = "",
                ["parent_path"] = "/tmp"
            };
            stage = "TemporaryDirectory";
            await progress("TemporaryDirectoryIntent", null, null, ct);
            directoryRequestSent = true;
            using (var created = await PostAsync(vcenter, vm + "/guest/filesystem/directories?action=createTemporary", directoryRequest, ct))
            {
                directory = JsonSerializer.Deserialize<string>(await ReadBoundedAsync(created, 8192, ct));
                ValidateDirectory(directory, nonce);
            }
            await progress("TemporaryDirectoryCreated", null, directory, ct);
            reportPath = directory + "/inventory.json";
            var path = "/bin/sh";
            var arguments = "-c 'printf %s " + Convert.ToBase64String(
                Encoding.UTF8.GetBytes(LinuxGuestDiscoveryScript.Build(directory!, nonce).ReplaceLineEndings("\n"))) + " | base64 -d | /bin/sh'";
            await RequireProofAsync(proofIsCurrent, ct);
            // Set before submission: network failure does not prove no process
            // was started. Never retry or clean a possibly running process.
            await progress("ProcessStartIntent", null, directory, ct);
            processMayRun = true;
            stage = "GuestCollection";
            // The inventory script prefers sudo -n, then sudo -S if the
            // account already has password-required sudo permissions.
            // Never embed the password in the generated script, argv,
            // uploaded guest files, receipt or migration logs.
            var environment = access.Username == "root" ? null :
                NativeLinuxGuestSudoPolicy.PasswordEnvironment(password);
            object spec = environment is null
                ? new { path, arguments }
                : new { path, arguments, environment_variables = environment };
            long pid;
            using (var started = await PostAsync(vcenter, vm + "/guest/processes?action=create",
                new { credentials, spec }, ct))
            {
                using var json = JsonDocument.Parse(await ReadBoundedAsync(started, 4096, ct));
                if (!json.RootElement.TryGetInt64(out pid) || pid <= 0)
                    throw new InvalidDataException("InvalidProcessIdentity");
            }
            await progress("ProcessStarted", pid, directory, ct);
            int exit;
            while (true)
            {
                // Observe the already-authorized PID to its bounded terminal
                // result even if QueueAdd consumes the proof meanwhile. This
                // permits narrow cleanup; it cannot start another process or
                // accept an observation after that proof is gone.
                using var polled = await PostAsync(vcenter, vm + "/guest/processes/" + pid + "?action=get", new { credentials }, ct);
                using var status = JsonDocument.Parse(await ReadBoundedAsync(polled, 32768, ct));
                if (status.RootElement.TryGetProperty("exit_code", out var code) && code.ValueKind == JsonValueKind.Number)
                {
                    exit = code.GetInt32();
                    processMayRun = false;
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            await progress("ProcessExited", pid, directory, ct);
            if (exit != 0)
            {
                stage = $"GuestCollectionExit{exit}";
                throw new InvalidDataException("GuestProbeFailed");
            }
            reportOwned = true; // Fixed script exits 0 only after CreateNew + close.
            await RequireProofAsync(proofIsCurrent, ct);
            await RequireSourceAsync(vcenter, vm, access.VmUuid, ct);
            stage = "ResultTransfer";
            string? raw;
            using (var initiated = await PostAsync(vcenter, vm + "/guest/filesystem?action=create",
                new { credentials, spec = new { path = reportPath } }, ct))
                raw = JsonSerializer.Deserialize<string>(await ReadBoundedAsync(initiated, 8192, ct));
            var url = await ValidateTransferUrlAsync(vcenter, raw, ct);
            // No vCenter session headers or guest credentials on this client.
            using var downloaded = await transfer.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            var data = await ReadBoundedAsync(downloaded, GuestDiscoveryReportReader.MaximumBytes, ct);
            await RequireSourceAsync(vcenter, vm, access.VmUuid, ct);
            await RequireProofAsync(proofIsCurrent, ct);
            stage = "ReportValidation";
            var receipt = GuestDiscoveryReportReader.Read(data, nonce, access);
            outcome = new(true, receipt.Sections.All(s => s.Complete) ? "Observed" : "PartiallyObserved", receipt);
        }
        catch (OperationCanceledException)
        {
            outcome = new(false, processMayRun ? "ProcessOutcomeUnknown" : "DiscoveryCancelledOrTimedOut", FailedStage: stage);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException or DecoderFallbackException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Never expose HTTP bodies, signed URLs, credentials or raw errors.
            outcome = new(false, processMayRun ? "ProcessOutcomeUnknown" : "DiscoveryUnavailableOrIncomplete", FailedStage: stage);
        }
        if (directory is null)
            return directoryRequestSent ? outcome with { CleanupWarning = "TemporaryDirectoryCreationUnconfirmed" } : outcome;
        // A malformed/unvalidated API path must never be used for cleanup.
        try { ValidateDirectory(directory, nonce); }
        catch (InvalidDataException) { return outcome with { CleanupWarning = "TemporaryDirectoryNotValidated" }; }
        if (processMayRun)
            return outcome with { CleanupWarning = "ProcessMayStillBeRunningNoCleanupAttempted", TemporaryDirectory = directory };
        try
        {
            // Narrow cleanup only, with its own small deadline after a confirmed
            // terminal process result. Never recursively delete unknown contents.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await RequireSourceAsync(vcenter, vm, access.VmUuid, cleanup.Token);
            if (reportOwned)
            {
                using var removed = await PostAsync(vcenter, vm + "/guest/filesystem/files/" +
                    Uri.EscapeDataString(reportPath!) + "?action=delete", new { credentials }, cleanup.Token);
            }
            using var emptyDirectory = await PostAsync(vcenter, vm + "/guest/filesystem/directories?action=delete",
                new { credentials, path = directory, recursive = false }, cleanup.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or
            InvalidOperationException or IOException or InvalidDataException or KeyNotFoundException or FormatException)
        {
            outcome = outcome with { CleanupWarning = "TemporaryFilesMayRemain", TemporaryDirectory = directory };
        }
        return outcome;
    }

    private static async Task RequireProofAsync(Func<CancellationToken, Task<bool>> current, CancellationToken ct)
    {
        if (!await current(ct)) throw new InvalidOperationException("DiscoveryProofNoLongerCurrent");
    }

    private static async Task RequireSourceAsync(HttpClient client, string vm, string uuid, CancellationToken ct)
    {
        using var response = await client.GetAsync(vm, HttpCompletionOption.ResponseHeadersRead, ct);
        using var doc = JsonDocument.Parse(await ReadBoundedAsync(response, 512 * 1024, ct));
        var root = doc.RootElement;
        var actual = root.GetProperty("identity").GetProperty("bios_uuid").GetString() ?? "";
        actual = new string(actual.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
        if (actual != uuid || root.GetProperty("power_state").GetString() != "POWERED_ON")
            throw new InvalidOperationException("DiscoverySourceChanged");
        using var ready = await client.GetAsync(vm + "/guest/operations", HttpCompletionOption.ResponseHeadersRead, ct);
        using var operations = JsonDocument.Parse(await ReadBoundedAsync(ready, 8192, ct));
        if (!operations.RootElement.GetProperty("guest_operations_ready").GetBoolean())
            throw new InvalidOperationException("DiscoveryGuestOperationsUnavailable");
    }

    private static void ValidateDirectory(string? path, string nonce)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 1024 || path.Any(char.IsControl))
            throw new InvalidDataException("InvalidDiscoveryDirectory");
        var prefix = "bareprox-discovery-" + nonce + "-";
        if (!Regex.IsMatch(path, @"\A/tmp/" + prefix + @"[A-Za-z0-9_.-]+\z"))
            throw new InvalidDataException("InvalidDiscoveryDirectory");
    }

    private static async Task<Uri> ValidateTransferUrlAsync(HttpClient vcenter, string? raw, CancellationToken ct)
    {
        var server = vcenter.BaseAddress ?? throw new InvalidOperationException("MissingVcenter");
        raw = raw?.Replace("https://*/", "https://" + server.Authority + "/", StringComparison.Ordinal);
        if (raw is null || raw.Length > 8192 || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath is not ("/guestFile" or "/guestFile/"))
            throw new InvalidDataException("UnsafeDiscoveryTransfer");
        if (uri.Host.Equals(server.Host, StringComparison.OrdinalIgnoreCase) && uri.Port == server.Port) return uri;
        if (uri.Port != 443) throw new InvalidDataException("UnexpectedDiscoveryTransferPort");
        // Only names independently returned by this authenticated vCenter are
        // permitted as ESXi destinations. No arbitrary signed URL host is used.
        using var response = await vcenter.GetAsync("/api/vcenter/host", HttpCompletionOption.ResponseHeadersRead, ct);
        using var hosts = JsonDocument.Parse(await ReadBoundedAsync(response, 256 * 1024, ct));
        foreach (var host in hosts.RootElement.EnumerateArray())
            if (host.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                string.Equals(name.GetString(), uri.Host, StringComparison.OrdinalIgnoreCase) &&
                host.TryGetProperty("connection_state", out var state) && state.GetString() == "CONNECTED")
                return uri;
        throw new InvalidDataException("DiscoveryTransferHostNotInVcenterInventory");
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object payload, CancellationToken ct)
    {
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            throw new HttpRequestException("DiscoveryGuestApiRequestRejected");
        }
        return response;
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int maximum, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long size && size > maximum)
            throw new InvalidDataException("DiscoveryResponseTooLarge");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximum + 1 - (int)bytes.Length)), ct)) != 0)
        {
            bytes.Write(buffer, 0, read);
            if (bytes.Length > maximum) throw new InvalidDataException("DiscoveryResponseTooLarge");
        }
        return bytes.ToArray();
    }
}
