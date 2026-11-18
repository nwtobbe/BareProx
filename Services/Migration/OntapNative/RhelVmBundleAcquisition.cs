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
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.OntapNative;

// Independent operator-authorized package acquisition. No migration, VM
// power operation or subscription changes. Only authorized download prerequisites
// and locally supplied Red Hat release keys may be installed/imported.
internal static class RhelVmBundleAcquisition
{
    internal static readonly SemaphoreSlim Gate = new(1, 1);
    internal sealed class GuestDownloadException(int exitCode) : Exception
    {
        internal int ExitCode { get; } = exitCode;
        internal string Reason => ExitCode switch
        {
            41 => "Root execution was not available.",
            42 => "Guest OS or architecture changed.",
            44 => "Could not create the private guest workspace.",
            45 => "Could not decode the trusted acquisition script.",
            47 => "Guest ZIP is missing or exceeds the 512 MiB limit.",
            48 => "Could not resolve the guest account for transfer.",
            51 => "DNF could not install dnf-plugins-core or zip.",
            52 => "Required download utilities are unavailable after installation.",
            53 => "DNF could not download QEMU Guest Agent and its dependencies.",
            54 => "The downloaded RPM inventory is empty or exceeds the package limit.",
            55 => "RPM signature verification failed.",
            59 => "Could not import the trusted local Red Hat release signing keys.",
            56 => "Could not create the bundle checksum manifest.",
            57 => "Could not create the bundle ZIP.",
            58 => "Could not publish the guest ZIP.",
            124 or 137 => "The guest acquisition process timed out or was terminated.",
            _ => "The guest acquisition process returned an unexpected exit code."
        };
    }
    internal sealed record Identity(string Id, string Name, string BiosUuid);
    internal sealed record Verified(Identity Vm, string Release, NativeLinuxGuestSudoPolicy.ElevationMode Mode);

    internal static bool ValidVmId(string? id) => id is { Length: > 0 and <= 128 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    internal static bool ValidRepository(string? id) => string.IsNullOrEmpty(id) ||
        Regex.IsMatch(id, @"^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$", RegexOptions.CultureInvariant);
    internal static bool ValidCredentials(string? user, string? password) =>
        NativeLinuxGuestSudoPolicy.IsValidUsername(user) &&
        password is { Length: > 0 and <= 1024 } && !password.Contains('\0');
    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
    private static string VmPath(string id) => "/api/vcenter/vm/" + id;
    private static object Credentials(string user, string password) => new
    {
        type = "USERNAME_PASSWORD", user_name = user, password, interactive_session = false
    };

    private static async Task<Identity> ReadIdentityAsync(
        NativeQcow2AuthenticatedVcenterSessionFactory.Session session, string id, CancellationToken ct)
    {
        if (!ValidVmId(id)) throw new InvalidDataException("Invalid VMware VM ID.");
        using var response = await session.Client.GetAsync(VmPath(id), ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (root.GetProperty("power_state").GetString() != "POWERED_ON")
            throw new InvalidOperationException("Source VM is not powered on.");
        string uuid = NativeVmwarePowerGuard.NormalizeBiosUuid(
            root.GetProperty("identity").GetProperty("bios_uuid").GetString());
        string name = root.TryGetProperty("name", out var n) ? n.GetString() ?? id : id;
        await session.RequireRunningToolsAsync(id, ct);
        return new Identity(id, name, uuid);
    }

    internal static async Task<Verified> VerifyAsync(
        NativeQcow2AuthenticatedVcenterSessionFactory.Session session, string vmId,
        string user, string password, string? expectedUuid, CancellationToken ct)
    {
        var vm = await ReadIdentityAsync(session, vmId, ct);
        if (expectedUuid is not null && vm.BiosUuid != expectedUuid)
            throw new InvalidOperationException("The VMware VM identity changed.");
        var creds = Credentials(user, password);
        var mode = await NativeLinuxGuestSudoPolicy.DiscoverAsync(session.Client, VmPath(vmId), user, password, creds, ct);
        const string probe = """
            set -eu
            [ "$(id -u)" = 0 ] || exit 41
            [ -r /etc/os-release ] || exit 42
            . /etc/os-release
            [ "${ID:-}" = rhel ] && [ "$(uname -m)" = x86_64 ] || exit 42
            case "${VERSION_ID:-}" in
              8|9|10) ;;
              8.*|9.*|10.*) minor="${VERSION_ID#*.}"; case "$minor" in ''|*[!0-9]*) exit 42 ;; esac ;;
              *) exit 42 ;;
            esac
            for tool in dnf rpm rpmkeys sha256sum timeout base64 mktemp stat chown chmod awk tail; do
              command -v "$tool" >/dev/null 2>&1 || exit 43
            done
            [ -x /bin/bash ] || exit 43
            case "${VERSION_ID%%.*}" in 8) exit 80 ;; 9) exit 90 ;; 10) exit 100 ;; esac
            exit 42
            """;
        var command = NativeLinuxGuestSudoPolicy.ShellCommand(user, "-c " + Quote(probe), password, mode);
        int exit = await NativeLinuxGuestSudoPolicy.ExitCodeAsync(session.Client, VmPath(vmId), creds, command, ct);
        string? release = exit switch { 80 => "8", 90 => "9", 100 => "10", _ => null };
        if (release is null)
            throw new InvalidDataException(exit == 43 ? "Required base system utilities are missing."
                : "Source must be x86-64 RHEL 8, 9 or 10 with root or sudo access.");
        return new Verified(vm, release, mode);
    }

    internal static async Task<bool> AcquireAsync(
        NativeQcow2AuthenticatedVcenterSessionFactory.Session session, Verified verified,
        string user, string password, string? baseOs, string? appStream, string downloadScript,
        bool allowUntrusted, string nonce, Action<string> stage, Action<string, long?, long?> progress, CancellationToken ct)
    {
        if (!ValidCredentials(user, password) || !ValidRepository(baseOs) || !ValidRepository(appStream) ||
            nonce.Length != 32 || nonce.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("Invalid acquisition input.");
        stage("Rechecking VMware source identity");
        var vm = await ReadIdentityAsync(session, verified.Vm.Id, ct);
        if (vm.BiosUuid != verified.Vm.BiosUuid) throw new InvalidOperationException("VM identity changed.");
        var creds = Credentials(user, password);
        string release = verified.Release;
        string folder = "/var/tmp/bareprox-rhel-acquire-" + nonce;
        string archive = folder + "/bareprox-rhel-" + release + "-amd64.zip";
        string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(downloadScript.ReplaceLineEndings("\n")));
        if (payload.Length is < 1 or > 24000) throw new InvalidDataException("Invalid trusted acquisition script size.");
        string repo1 = string.IsNullOrEmpty(baseOs) ? "rhel-" + release + "-for-x86_64-baseos-rpms" : baseOs;
        string repo2 = string.IsNullOrEmpty(appStream) ? "rhel-" + release + "-for-x86_64-appstream-rpms" : appStream;
        // Create a root-owned private workspace exclusively. Run the shipped
        // script from captured trusted bytes, not a guest-writable script file.
        // Keep the root-only bounded diagnostic log on failure. The inner script
        // cleans its own download workspace. Never replay a launch.
        var script = "set -eu\numask 077\n[ \"$(id -u)\" = 0 ] || exit 41\n" +
            ". /etc/os-release\n[ \"$ID\" = rhel ] && [ \"$(uname -m)\" = x86_64 ] && [ \"${VERSION_ID%%.*}\" = " + Quote(release) + " ] || exit 42\n" +
            "folder=" + Quote(folder) + "\narchive=" + Quote(archive) + "\n" +
            "[ -d /var/tmp ] && [ ! -L /var/tmp ] || exit 44\nmkdir -- \"$folder\" || exit 44\n" +
            "cd \"$folder\"\n: > progress.txt\nchmod 644 progress.txt\nchmod 711 \"$folder\"\n" +
            "script=$(printf %s " + Quote(payload) + " | base64 -d) || exit 45\n" +
            "TMPDIR=\"$folder\" /bin/bash -o pipefail -c " +
            Quote("timeout -k 15s 15m /bin/bash -c \"$1\" bareprox \"$2\" \"$3\" 2>&1 | awk 'BEGIN { RS=\"[\\r\\n]+\" }\nfunction report(p,n,t) { print p \" \" n \" \" t > \"progress.txt\"; close(\"progress.txt\") }\n{\n  if ($0 == \"BP_STAGE prerequisites\") { phase=\"prerequisites\"; report(phase,0,0) }\n  else if ($0 == \"BP_STAGE download\") { phase=\"download\"; report(phase,0,0) }\n  else if ($0 == \"BP_STAGE zip\") { phase=\"zip\"; report(phase,0,0) }\n  else if ($0 ~ /^BP_VERIFY [0-9]+ [0-9]+$/) { phase=\"verify\"; report(phase,$2,$3) }\n  else if (phase == \"download\" && match($0,/^[[:space:]]*\\([0-9]+\\/[0-9]+\\)/)) {\n    x=substr($0,RSTART,RLENGTH); gsub(/[^0-9\\/]/,\"\",x); split(x,v,\"/\"); report(phase,v[1],v[2])\n  }\n  print; fflush()\n}' | tail -c 65536") +
            " bareprox \"$script\" " + Quote(repo1) + " " + Quote(repo2) +
            " > \"$folder/acquisition.log\" || exit $?\n" +
            "[ -f \"$archive\" ] && [ ! -L \"$archive\" ] || exit 47\n" +
            "size=$(stat -c %s \"$archive\") || exit 47\n[ \"$size\" -gt 0 ] && [ \"$size\" -le 536870912 ] || exit 47\n" +
            "uid=$(id -u " + Quote(user) + ") || exit 48\nchown \"$uid\" \"$archive\"\nchmod 400 \"$archive\"\nchmod 711 \"$folder\"\n";
        var command = NativeLinuxGuestSudoPolicy.ShellCommand(user, "-c " + Quote(script), password, verified.Mode);
        stage("Guest process launch and package acquisition");
        using var progressHandler = new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false, PreAuthenticate = false
        };
        if (allowUntrusted)
            progressHandler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        NativeWindowsSignedGuestTransferPolicy.Require(progressHandler, allowUntrusted);
        using var progressHttp = new HttpClient(progressHandler) { Timeout = TimeSpan.FromSeconds(3) };
        int exit = await RunOnceAsync(session.Client, VmPath(vm.Id), creds, command, ct,
            token => ObserveProgressAsync(session.Client, progressHttp, VmPath(vm.Id), creds,
                folder + "/progress.txt", progress, token));
        if (exit != 0)
            throw new GuestDownloadException(exit);

        stage("Rechecking VMware identity before ZIP transfer");

        var current = await ReadIdentityAsync(session, vm.Id, ct);
        if (current.BiosUuid != vm.BiosUuid) throw new InvalidOperationException("VM identity changed before transfer.");
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false,
            UseDefaultCredentials = false, PreAuthenticate = false
        };
        if (allowUntrusted)
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        NativeWindowsSignedGuestTransferPolicy.Require(handler, allowUntrusted);
        using var transfer = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        using var body = new StringContent(JsonSerializer.Serialize(new { credentials = creds, spec = new { path = archive } }),
            Encoding.UTF8, "application/json");
        stage("Requesting VMware signed ZIP download URL");
        using var response = await session.Client.PostAsync(VmPath(vm.Id) + "/guest/filesystem?action=create", body, ct);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(ct);
        if (json.Length > 8192) throw new InvalidDataException("Oversized signed URL response.");
        string? raw = JsonSerializer.Deserialize<string>(json);
        if (raw?.Contains("https://*/", StringComparison.Ordinal) == true)
            raw = raw.Replace("https://*/", "https://" + session.Client.BaseAddress!.Authority + "/", StringComparison.Ordinal);
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.UserInfo.Length != 0 || url.Fragment.Length != 0)
            throw new InvalidDataException("Unsafe signed transfer URL.");
        stage("Downloading ZIP from VMware signed URL");
        using (var result = await transfer.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            result.EnsureSuccessStatusCode();
            if (result.Content.Headers.ContentLength is long length &&
                (length <= 0 || length > RhelOfflineBundleStore.MaxArchiveBytes))
                throw new InvalidDataException("Bundle exceeds transfer limit.");
            await using var stream = await result.Content.ReadAsStreamAsync(ct);
            long? total = result.Content.Headers.ContentLength;
            await RhelOfflineBundleStore.SaveAsync(release, stream, ct,
                received => progress("Transferring ZIP", received, total),
                () => stage("Validating and saving ZIP in private storage"));
        }

        stage("Cleaning up temporary guest files");
        // Successful local publication is not undone if guest cleanup fails.
        // Cleanup is one-shot, only on the same VM and exact owned path.
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var token = deadline.Token;
            current = await ReadIdentityAsync(session, vm.Id, token);
            if (current.BiosUuid != vm.BiosUuid) return false;
            string cleanup = "set -eu; [ \"$(id -u)\" = 0 ] || exit 1; p=" + Quote(folder) +
                "; [ -d \"$p\" ] && [ ! -L \"$p\" ] && [ \"$(stat -c %u \"$p\")\" = 0 ] || exit 1; " +
                "rm -rf --one-file-system -- \"$p\"";
            var cmd = NativeLinuxGuestSudoPolicy.ShellCommand(user, "-c " + Quote(cleanup), password, verified.Mode);
            return await RunOnceAsync(session.Client, VmPath(vm.Id), creds, cmd, token) == 0;
        }
        catch (Exception) { return false; }
    }

    // This optional observation must never fail, retry or change the guest process.
    // The guest file contains only a fixed stage and bounded numeric counters.
    private static async Task ObserveProgressAsync(HttpClient api, HttpClient transfer, string vmPath,
        object credentials, string guestPath, Action<string, long?, long?> progress, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        var token = limit.Token;
        try
        {
            using var body = new StringContent(JsonSerializer.Serialize(new { credentials, spec = new { path = guestPath } }),
                Encoding.UTF8, "application/json");
            using var response = await api.PostAsync(vmPath + "/guest/filesystem?action=create", body, token);
            if (!response.IsSuccessStatusCode) return;
            string json = await response.Content.ReadAsStringAsync(token);
            if (json.Length > 8192) return;
            string? raw = JsonSerializer.Deserialize<string>(json);
            if (raw?.Contains("https://*/", StringComparison.Ordinal) == true)
                raw = raw.Replace("https://*/", "https://" + api.BaseAddress!.Authority + "/", StringComparison.Ordinal);
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
                url.UserInfo.Length != 0 || url.Fragment.Length != 0) return;
            using var result = await transfer.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if (!result.IsSuccessStatusCode || result.Content.Headers.ContentLength is > 128) return;
            await using var stream = await result.Content.ReadAsStreamAsync(token);
            var bytes = new byte[129];
            int count = 0;
            while (count < bytes.Length)
            {
                int read = await stream.ReadAsync(bytes.AsMemory(count), token);
                if (read == 0) break;
                count += read;
            }
            if (count > 128) return;
            var parts = Encoding.ASCII.GetString(bytes, 0, count).Trim().Split(' ');
            if (parts.Length != 3 || !int.TryParse(parts[1], out int done) ||
                !int.TryParse(parts[2], out int total) || done < 0 || total < done || total > 512) return;
            string? label = parts[0] switch
            {
                "prerequisites" => "Checking or installing download utilities",
                "download" => "Downloading RPMs",
                "verify" => "Verifying RPM signatures",
                "zip" => "Creating bundle ZIP",
                _ => null
            };
            if (label is not null) progress(label, total > 0 ? done : null, total > 0 ? total : null);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
    }

    private static async Task<int> RunOnceAsync(HttpClient client, string path, object credentials,
        NativeLinuxGuestSudoPolicy.GuestCommand command, CancellationToken ct,
        Func<CancellationToken, Task>? observe = null)
    {
        object spec = command.EnvironmentVariables is null
            ? new { path = command.Path, arguments = command.Arguments }
            : new { path = command.Path, arguments = command.Arguments, environment_variables = command.EnvironmentVariables };
        using var body = new StringContent(JsonSerializer.Serialize(new { credentials, spec }), Encoding.UTF8, "application/json");
        using var response = await NativeVcenterGuestProcessHttp.PostCreateOnceAsync(client, path + "/guest/processes?action=create", body, ct);
        response.EnsureSuccessStatusCode();
        using var started = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!started.RootElement.TryGetInt64(out long pid) || pid <= 0)
            throw new InvalidDataException("Guest process ID missing.");
        // Guest progress reads authenticate separately. Limit them independently
        // of the two-second process status polling interval, using monotonic time.
        long? lastObservation = null;
        while (true)
        {
            using var status = await NativeVcenterGuestProcessHttp.PostStatusAsync(client,
                path + "/guest/processes/" + pid + "?action=get", credentials, ct);
            status.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await status.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("exit_code", out var code) && code.ValueKind == JsonValueKind.Number)
                return code.GetInt32();
            if (observe is not null && (lastObservation is null ||
                Stopwatch.GetElapsedTime(lastObservation.Value) >= TimeSpan.FromSeconds(10)))
            {
                lastObservation = Stopwatch.GetTimestamp();
                await observe(ct);
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }
}
