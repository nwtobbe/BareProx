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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Read-only guest OS attestation through the authenticated vCenter VMware
/// Guest Operations process API. A VMX "guestOS" hint or browser supplied
/// OS label is never accepted as independent proof.
///
/// This service performs NO uploads, driver installation, guest modification
/// or VM shutdown. The future exclusive dispatcher must bind the returned
/// receipt to the queue route and still verify exact source hardware.
/// </summary>
public sealed class NativeQcow2GuestOsAttestationService
{
    /// <summary>
    /// Only failures on the authenticated guest process endpoints are marked
    /// as guest-operation errors. A vCenter VM/session 401 must not be
    /// misreported as an invalid guest password.
    /// </summary>
    public sealed class GuestProcessHttpException : Exception
    {
        public GuestProcessHttpException(HttpStatusCode statusCode, string operation)
            : base($"VMware Guest Operations {operation} returned HTTP {(int)statusCode}.")
        {
            StatusCode = statusCode;
            Operation = operation;
        }

        public HttpStatusCode StatusCode { get; }
        public string Operation { get; }
    }

    public sealed class GuestSudoUnavailableException : Exception
    {
        public GuestSudoUnavailableException(string requirement)
            : base("The Linux guest did not confirm a required non-interactive sudo privilege.")
        {
            Requirement = requirement;
        }

        // A fixed internal policy label, never guest-supplied sudoers output.
        public string Requirement { get; }
    }

    public sealed record LinuxPrivileges(
        string Mode,
        bool RootShellVerified,
        bool? ShutdownCommandAuthorized);

    public sealed record Request(
        string ExactVcenterVmId,
        string ExpectedSourceBiosUuid,
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily ExpectedFamily,
        string GuestUsername,
        string GuestPassword,
        TimeSpan Timeout);

    public sealed record Receipt(
        string ExactVcenterVmId,
        string SourceBiosUuid,
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily Family,
        string VerifiedRelease,
        long GuestProcessId,
        DateTimeOffset VerifiedAtUtc,
        LinuxPrivileges? Privileges, string? ToolsIdentity = null, bool Reused = false);

    /// <summary>
    /// Executes a fixed, generated read-only OS query inside the guest. The
    /// process exit code denotes a supported OS release, not merely
    /// successful process launch.
    /// </summary>
    public async Task<Receipt> VerifyAsync(
        HttpClient authenticatedVcenter, Request request, CancellationToken ct,
        Func<string, CancellationToken, Task>? reportProgress = null,
        bool captureToolsIdentity = false)
    {
        ArgumentNullException.ThrowIfNull(authenticatedVcenter);
        ArgumentNullException.ThrowIfNull(request);
        var uri = authenticatedVcenter.BaseAddress;
        if (uri is null || uri.Scheme != Uri.UriSchemeHttps ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || !string.IsNullOrEmpty(uri.UserInfo) ||
            !authenticatedVcenter.DefaultRequestHeaders.Contains("vmware-api-session-id"))
            throw new InvalidOperationException("Guest OS proof needs an authenticated HTTPS vCenter session.");
        if (request.ExpectedFamily is not (
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows or
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux) ||
            request.ExactVcenterVmId is null ||
            request.ExactVcenterVmId.Length is < 1 or > 128 ||
            request.ExactVcenterVmId.Any(c =>
                !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
            string.IsNullOrWhiteSpace(request.GuestUsername) ||
            string.IsNullOrWhiteSpace(request.GuestPassword) ||
            request.Timeout < TimeSpan.FromMinutes(1) ||
            request.Timeout > TimeSpan.FromMinutes(10))
            throw new InvalidDataException("Invalid OS attestation request.");
        if (request.ExpectedFamily ==
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux &&
            !NativeLinuxGuestSudoPolicy.IsValidUsername(request.GuestUsername))
            throw new InvalidDataException("Linux OS attestation requires a valid root or sudo-capable local account.");

        var uuid = NativeVmwarePowerGuard.NormalizeBiosUuid(
            request.ExpectedSourceBiosUuid);
        var vmPath = "/api/vcenter/vm/" +
            Uri.EscapeDataString(request.ExactVcenterVmId);
        using var deadline = new NativeGuestInspectionDeadline(ct, request.Timeout);
        var token = deadline.Token;
        try
        {
            await AssertPoweredOnAndMatchingAsync(authenticatedVcenter,
                vmPath, uuid, token).ConfigureAwait(false);

            var toolsBefore = captureToolsIdentity
                ? await ReadToolsIdentityAsync(authenticatedVcenter, request.ExactVcenterVmId, token).ConfigureAwait(false)
                : null;
            string binary, arguments;
            if (request.ExpectedFamily ==
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows)
            {
                binary = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";
                // Exact Server builds are established by Windows itself:
                // do not infer 2012R2/2016 from a VMware family nickname.
                const string powershell = @"$ErrorActionPreference='Stop'; $v=Get-CimInstance Win32_OperatingSystem; if ($v.ProductType -eq 1) {exit 90}; switch ($v.BuildNumber) {'9600' {if ($v.Version -eq '6.3.9600' -and [Environment]::Is64BitProcess) {exit 12}; exit 91} '14393' {exit 16} '17763' {exit 19} '20348' {exit 22} '26100' {exit 25} default {exit 91}}";
                arguments = "-NoProfile -NonInteractive -EncodedCommand " +
                    Convert.ToBase64String(Encoding.Unicode.GetBytes(powershell));
            }
            else
            {
                binary = "/bin/sh";
                // Supported Linux families: Ubuntu, Debian, Rocky, Alma 9/10, RHEL 8/9/10,
                // and CentOS Stream 9/10. CentOS Linux / Stream 8 and older are
                // manual-only, irrespective of available legacy offline bundles.
                // No Photon/SLES/Oracle Linux support or automatic distro
                // conversion is implied. Exact release eligibility is a
                // separate migration support policy decision.
                const string script = "#!/bin/sh\nset -eu\n[ -r /etc/os-release ] || exit 120\n. /etc/os-release\ncase \"${ID:-}:${VERSION_ID:-}\" in\n  ubuntu:22.04) exit 60 ;;\n  ubuntu:24.04) exit 61 ;;\n  ubuntu:26.04) exit 62 ;;\n  debian:12) exit 70 ;;\n  debian:13) exit 71 ;;\n  rocky:8|rocky:8.*) exit 80 ;;\n  rocky:9|rocky:9.*) exit 81 ;;\n  rocky:10|rocky:10.*) exit 82 ;;\n  almalinux:9|almalinux:9.*) exit 91 ;;\n  almalinux:10|almalinux:10.*) exit 92 ;;\n  rhel:8|rhel:8.*) [ \"$(uname -m)\" = x86_64 ] && [ \"${#VERSION_ID}\" -le 16 ] || exit 120; case \"$VERSION_ID\" in 8) ;; *) minor=${VERSION_ID#*.}; case \"$minor\" in ''|*[!0123456789]*) exit 120 ;; esac ;; esac; exit 101 ;;\n  rhel:9|rhel:9.*) [ \"$(uname -m)\" = x86_64 ] && [ \"${#VERSION_ID}\" -le 16 ] || exit 120; case \"$VERSION_ID\" in 9) ;; *) minor=${VERSION_ID#*.}; case \"$minor\" in ''|*[!0123456789]*) exit 120 ;; esac ;; esac; exit 102 ;;\n  rhel:10|rhel:10.*) [ \"$(uname -m)\" = x86_64 ] && [ \"${#VERSION_ID}\" -le 16 ] || exit 120; case \"$VERSION_ID\" in 10) ;; *) minor=${VERSION_ID#*.}; case \"$minor\" in ''|*[!0123456789]*) exit 120 ;; esac ;; esac; exit 103 ;;\n  centos:9) exit 96 ;;\n  centos:9.*) minor=${VERSION_ID#*.}; case \"$minor\" in ''|*[!0123456789]*) exit 120 ;; esac; exit 96 ;;\n  centos:10) exit 93 ;;\n  centos:10.*) minor=${VERSION_ID#*.}; case \"$minor\" in ''|*[!0123456789]*) exit 120 ;; esac; exit 93 ;;\n  *) exit 120 ;;\nesac\n";
                arguments = "-c 'printf %s " +
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(script)) +
                    " | base64 -d | /bin/sh'";
            }

            var credentials = new
            {
                type = "USERNAME_PASSWORD",
                user_name = request.GuestUsername,
                password = request.GuestPassword,
                interactive_session = false
            };
            // VMware only permits start_minimized for Windows guests. Do not
            // even include the option in a Linux Guest Operations create request.
            object spec = request.ExpectedFamily ==
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows
                ? (object)new { path = binary, arguments, start_minimized = true }
                : new { path = binary, arguments };
            using var payload = new StringContent(JsonSerializer.Serialize(new
            {
                credentials,
                spec
            }), Encoding.UTF8, "application/json");
            if (reportProgress is not null) await reportProgress("Starting the read-only guest OS probe through VMware Tools", token);
            using var response = await NativeVcenterGuestProcessHttp.PostCreateOnceAsync(
                authenticatedVcenter, vmPath + "/guest/processes?action=create",
                payload, token, deadline.SetThrottled).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new GuestProcessHttpException(response.StatusCode, "start");
            using var process = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            if (process.RootElement.ValueKind != JsonValueKind.Number ||
                !process.RootElement.TryGetInt64(out var pid) || pid <= 0)
                throw new InvalidDataException("Guest OS proof did not return an exact guest process PID.");

            int code;
            if (reportProgress is not null) await reportProgress("Waiting for the guest OS probe to finish", token);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var poll = await NativeVcenterGuestProcessHttp.PostStatusAsync(
                    authenticatedVcenter, vmPath + "/guest/processes/" + pid + "?action=get",
                    credentials, token, deadline.SetThrottled).ConfigureAwait(false);
                if (!poll.IsSuccessStatusCode)
                    throw new GuestProcessHttpException(poll.StatusCode, "status");
                using var status = JsonDocument.Parse(
                    await poll.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                if (status.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Malformed guest OS probe process status.");
                if (status.RootElement.TryGetProperty("exit_code", out var exit) &&
                    exit.ValueKind == JsonValueKind.Number)
                {
                    if (!exit.TryGetInt32(out code))
                        throw new InvalidDataException("Invalid guest OS probe exit status.");
                    break;
                }
                 await Task.Delay(TimeSpan.FromSeconds(2), token)
                    .ConfigureAwait(false);
            }

            string verified = request.ExpectedFamily switch
            {
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows =>
                    code switch
                    {
                        12 => "Windows Server 2012 R2",
                        16 => "Windows Server 2016",
                        19 => "Windows Server 2019",
                        22 => "Windows Server 2022",
                        25 => "Windows Server 2025",
                        _ => throw new NotSupportedException(
                            "The VMware guest did not independently attest a supported Windows Server release.")
                    },
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux =>
                    code switch
                    {
                        60 => "Ubuntu 22.04 LTS",
                        61 => "Ubuntu 24.04 LTS",
                        62 => "Ubuntu 26.04 LTS",
                        70 => "Debian 12",
                        71 => "Debian 13",
                        80 => "Rocky Linux 8",
                        81 => "Rocky Linux 9",
                        82 => "Rocky Linux 10",

                        91 => "AlmaLinux 9",
                        92 => "AlmaLinux 10",
                        93 => "CentOS Stream 10",
                        96 => "CentOS Stream 9",
                        101 => "Red Hat Enterprise Linux 8",
                        102 => "Red Hat Enterprise Linux 9",
                        103 => "Red Hat Enterprise Linux 10",
                        _ => throw new NotSupportedException(
                            "The VMware guest did not independently attest a supported Linux family.")
                    },
                _ => throw new NotSupportedException("Unexpected guest OS family")
            };

            LinuxPrivileges? privileges = null;
            if (request.ExpectedFamily == NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux)
            {
                if (request.GuestUsername == "root")
                {
                    privileges = new LinuxPrivileges("Root", true, null);
                }
                else
                {
                    // Check non-interactive sudo FIRST, then existing account
                    // password via sudo -S only if required. Both probes are
                    // read-only. Never prompt or require sudoers changes.
                    if (reportProgress is not null) await reportProgress("Checking Linux root-shell and sudo access", token);
                    var mode = await NativeLinuxGuestSudoPolicy.DiscoverAsync(
                        authenticatedVcenter, vmPath, request.GuestUsername,
                        request.GuestPassword, credentials, token, deadline.SetThrottled).ConfigureAwait(false);
                    if (reportProgress is not null) await reportProgress("Checking sudo permission for shutdown (no shutdown is executed)", token);
                    await NativeLinuxGuestSudoPolicy.RequireShutdownPermissionAsync(
                        authenticatedVcenter, vmPath, request.GuestUsername,
                        request.GuestPassword, credentials, mode, token, deadline.SetThrottled)
                        .ConfigureAwait(false);
                    privileges = new LinuxPrivileges(
                        mode == NativeLinuxGuestSudoPolicy.ElevationMode.PasswordSudo
                            ? "SudoPassword" : "Sudo", true, true);
                }
            }

            await AssertPoweredOnAndMatchingAsync(authenticatedVcenter,
                vmPath, uuid, token).ConfigureAwait(false);
            var toolsAfter = toolsBefore is not null
                ? await ReadToolsIdentityAsync(authenticatedVcenter, request.ExactVcenterVmId, token).ConfigureAwait(false)
                : null;
            return new Receipt(
                request.ExactVcenterVmId, uuid, request.ExpectedFamily,
                verified, pid, DateTimeOffset.UtcNow, privileges,
                toolsBefore == toolsAfter ? toolsAfter : null);
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            throw new NativeGuestInspectionTimeoutException(deadline.WallExpired
                ? "Guest OS and sudo verification exceeded the bounded vCenter throttle-wait and verification deadline."
                : "Guest OS and sudo verification timed out during active inspection or an API request.", error);
        }
    }

    // REST identity only: no guest process, no guest-supplied OS hint.
    // Missing or changed evidence disables reuse, not fresh verification.
    internal static async Task<string?> ReadToolsIdentityAsync(
        HttpClient client, string vmId, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await client.GetAsync(
                "/api/vcenter/vm/" + Uri.EscapeDataString(vmId) + "/guest/identity",
                deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false));
            var identity = doc.RootElement;
            static string? ReadString(JsonElement value, string name) =>
                value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) &&
                item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            var family = ReadString(identity, "family");
            var host = ReadString(identity, "host_name");
            var full = ReadString(identity, "full_name");
            if (full is null && identity.ValueKind == JsonValueKind.Object &&
                identity.TryGetProperty("full_name", out var localizable))
                full = ReadString(localizable, "default_message");
            if (string.IsNullOrWhiteSpace(family) || string.IsNullOrWhiteSpace(host) ||
                string.IsNullOrWhiteSpace(full)) return null;
            return JsonSerializer.Serialize(new { Family = family, FullName = full, HostName = host });
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
        {
            return null;
        }
    }

    private static async Task AssertPoweredOnAndMatchingAsync(
        HttpClient client, string path, string expectedUuid,
        CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var vm = doc.RootElement;
        if (vm.ValueKind != JsonValueKind.Object ||
            !vm.TryGetProperty("identity", out var identity) ||
            identity.ValueKind != JsonValueKind.Object ||
            !identity.TryGetProperty("bios_uuid", out var bios) ||
            bios.ValueKind != JsonValueKind.String ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(bios.GetString()) !=
                expectedUuid ||
            !vm.TryGetProperty("power_state", out var power) ||
            power.ValueKind != JsonValueKind.String ||
            power.GetString() != "POWERED_ON")
            throw new InvalidDataException(
                "VMware source changed power state or BIOS UUID during guest OS attestation.");
    }
}
