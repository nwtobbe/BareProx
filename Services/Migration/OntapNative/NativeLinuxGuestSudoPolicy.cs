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
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Linux VMware Guest Operations must authenticate with the original guest
/// username/password. Non-root accounts first attempt passwordless sudo,
/// then existing password-required sudo through a short-lived guest-process
/// environment and sudo -S standard input. The password is never placed in
/// process arguments, filesystem paths or journalled command text.
/// </summary>
internal static class NativeLinuxGuestSudoPolicy
{
    // -k ignores cached sudo authentication; both permitted elevation modes
    // must work without any existing interactive terminal session.
    // Keep Linux account names unambiguous throughout verification, saved
    // templates, immutable queue credentials, preparation and shutdown.
    internal static bool IsValidUsername(string? username)
    {
        if (username is null || username.Length is < 1 or > 64 ||
            !(char.IsAsciiLetter(username[0]) || username[0] == '_'))
            return false;
        for (var i = 1; i < username.Length; i++)
        {
            var c = username[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
                return false;
        }
        return true;
    }

    internal enum ElevationMode { Root, PasswordlessSudo, PasswordSudo }

    internal sealed record GuestCommand(
        string Path, string Arguments,
        IReadOnlyDictionary<string, string>? EnvironmentVariables = null);

    // Only the authenticated guest process (not the command line) receives
    // the password. VMware Guest Operations' environment_variables map
    // replaces the default environment, so provide an explicit safe PATH.
    // Environment variables are still readable by privileged guest users;
    // this is a short-lived scoped credential, not secret-free transport.
    internal static IReadOnlyDictionary<string, string> PasswordEnvironment(string password)
    {
        if (string.IsNullOrEmpty(password) || password.IndexOf('\0') >= 0)
            throw new InvalidDataException("Linux sudo password is unavailable.");
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BAREPROX_SUDO_PASSWORD"] = password,
            ["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
            ["LANG"] = "C"
        };
    }

    private static string Quote(string value) =>
        "'" + value.Replace("'", "'\"'\"'") + "'";

    // Send the existing guest account password via stdin (sudo -S) without
    // writing it to disk, putting it in argv, or passing it to sudo's own
    // environment. The first subshell owns the transient environment; the
    // second explicitly removes the variable before invoking sudo.
    private static GuestCommand PasswordCommand(string command, string password)
    {
        const string pipe = "(printf '%s\\n' \"$BAREPROX_SUDO_PASSWORD\") | " +
            "(unset BAREPROX_SUDO_PASSWORD; exec /usr/bin/sudo -S -k -p '' -- ";
        return new GuestCommand("/bin/sh", "-c " + Quote(pipe + command + ")"),
            PasswordEnvironment(password));
    }

    internal static GuestCommand ShellCommand(
        string username, string checkedShellArguments, string password, ElevationMode mode)
    {
        if (!IsValidUsername(username) || string.IsNullOrWhiteSpace(checkedShellArguments))
            throw new InvalidDataException("Unsupported Linux guest account or command.");
        if (username == "root" && mode == ElevationMode.Root)
            return new GuestCommand("/bin/sh", checkedShellArguments);
        if (username == "root" || mode == ElevationMode.Root)
            throw new InvalidOperationException("Linux elevation mode does not match guest account.");
        return mode == ElevationMode.PasswordlessSudo
            ? new GuestCommand("/usr/bin/sudo", "-n -k -- /bin/sh " + checkedShellArguments)
            : PasswordCommand("/bin/sh " + checkedShellArguments, password);
    }

    internal static GuestCommand ShutdownCommand(
        string username, string password, ElevationMode mode)
    {
        if (!IsValidUsername(username))
            throw new InvalidDataException("Unsupported Linux guest account.");
        if (username == "root" && mode == ElevationMode.Root)
            return new GuestCommand("/bin/systemctl", "--no-block poweroff");
        if (username == "root" || mode == ElevationMode.Root)
            throw new InvalidOperationException("Linux elevation mode does not match guest account.");
        return mode == ElevationMode.PasswordlessSudo
            ? new GuestCommand("/usr/bin/sudo", "-n -k -- /bin/systemctl --no-block poweroff")
            : PasswordCommand("/bin/systemctl --no-block poweroff", password);
    }

    /// <summary>
    /// Establish the mode with READ-ONLY guest commands before a mutating
    /// one-shot Guest Operations attempt. Never retry a mutating script after
    /// an exit status; it may have partially modified the guest already.
    /// </summary>
    internal static async Task<ElevationMode> DiscoverAsync(
        HttpClient client, string vmPath, string username, string password,
        object credentials, CancellationToken ct, Action<bool>? onThrottleWait = null)
    {
        if (username == "root") return ElevationMode.Root;
        if (!IsValidUsername(username)) throw new InvalidDataException("Invalid Linux account.");
        var readOnlyProbe = new GuestCommand("/usr/bin/sudo",
            "-n -k -- /bin/sh -c 'test \"$(id -u)\" = 0'");
        if (await ExitCodeAsync(client, vmPath, credentials, readOnlyProbe, ct,
                "Checking whether Linux sudo can open a root shell", retryStatusOnTimeout: true, onThrottleWait: onThrottleWait) == 0)
            return ElevationMode.PasswordlessSudo;
        var withPassword = PasswordCommand("/bin/sh -c 'test \"$(id -u)\" = 0'", password);
        if (await ExitCodeAsync(client, vmPath, credentials, withPassword, ct,
                "Checking whether password-based Linux sudo can open a root shell", retryStatusOnTimeout: true, onThrottleWait: onThrottleWait) == 0)
            return ElevationMode.PasswordSudo;
        throw new NativeQcow2GuestOsAttestationService.GuestSudoUnavailableException("RootShell");
    }

    internal static async Task RequireShutdownPermissionAsync(
        HttpClient client, string vmPath, string username, string password,
        object credentials, ElevationMode mode, CancellationToken ct,
        Action<bool>? onThrottleWait = null)
    {
        if (mode == ElevationMode.Root) return;
        // -l queries sudoers for the exact command. Never execute poweroff
        // here. The subsequent worker retains its one-way durable intent.
        var probe = new GuestCommand("/usr/bin/sudo",
            "-n -k -l -- /bin/systemctl --no-block poweroff");
        // PasswordCommand runs sudo -S -k -p '' -- then the command. For
        // listing, -l must be an option BEFORE '--', so use a distinct
        // non-mutating argument in password mode.
        if (mode == ElevationMode.PasswordSudo)
        {
            const string pipeline = "(printf '%s\\n' \"$BAREPROX_SUDO_PASSWORD\") | " +
                "(unset BAREPROX_SUDO_PASSWORD; exec /usr/bin/sudo -S -k -p '' -l -- /bin/systemctl --no-block poweroff)";
            probe = new GuestCommand("/bin/sh", "-c " + Quote(pipeline),
                PasswordEnvironment(password));
        }
        if (await ExitCodeAsync(client, vmPath, credentials, probe, ct,
                "Checking whether Linux sudo permits the shutdown command", retryStatusOnTimeout: true, onThrottleWait: onThrottleWait) != 0)
            throw new NativeQcow2GuestOsAttestationService.GuestSudoUnavailableException("Shutdown");
    }

    // ListInhibitors has the same D-Bus signature across supported systemd
    // versions. Parse busctl's escaped strings rather than its display table.
    internal static GuestCommand ShutdownInhibitorProbe(
        string username, string password, ElevationMode mode)
    {
        const string probe = """
            entries=$(LC_ALL=C busctl --system --timeout=5s call org.freedesktop.login1 /org/freedesktop/login1 org.freedesktop.login1.Manager ListInhibitors) || exit 79
            printf '%s\n' "$entries" | LC_ALL=C awk '
                function stringField(   field) {
                    if (!match(rest, /^"([^"\\]|\\.)*"[[:space:]]*/)) exit 79
                    field = substr(rest, 1, RLENGTH)
                    rest = substr(rest, RLENGTH + 1)
                    sub(/[[:space:]]+$/, "", field)
                    return substr(field, 2, length(field) - 2)
                }
                {
                    if (NR != 1 || $1 != "a(ssssuu)" || $2 !~ /^[0-9]+$/ || $2 > 1024) exit 79
                    count = $2
                    rest = $0
                    sub(/^[^[:space:]]+[[:space:]]+[0-9]+[[:space:]]*/, "", rest)
                    for (i = 0; i < count; i++) {
                        what = stringField()
                        stringField()
                        stringField()
                        mode = stringField()
                        if (!sub(/^[0-9]+[[:space:]]+[0-9]+([[:space:]]+|$)/, "", rest)) exit 79
                        if (what ~ /(^|:)shutdown(:|$)/ && (mode == "block" || mode == "block-weak")) blocked = 1
                    }
                    if (rest != "") exit 79
                    if (blocked) exit 78
                }
                END { if (NR != 1) exit 79 }'
            """;
        return ShellCommand(username, "-c " + Quote(probe), password, mode);
    }

    internal static async Task<int> ExitCodeAsync(
        HttpClient client, string vmPath, object credentials, GuestCommand command,
        CancellationToken ct, string waitReason = "Waiting for the Linux guest inspection result from VMware",
        bool retryStatusOnTimeout = false, Action<bool>? onThrottleWait = null)
    {
        var budget = TimeSpan.FromSeconds(35);
        using var limit = new NativeGuestInspectionDeadline(ct, budget);
        using var wait = MigrationWaitProgress.Start(waitReason, budget, "Ends this guest inspection");
        var token = limit.Token;
        void Throttle(NativeGuestInspectionDeadline deadline, bool waiting, string reason, string effect)
        {
            if (waiting) onThrottleWait?.Invoke(true);
            deadline.SetThrottled(waiting);
            if (!waiting)
            {
                onThrottleWait?.Invoke(false);
                wait.Set(reason, deadline.Remaining, effect);
            }
        }
        var effect = "Ends this guest inspection";
        void InitialThrottle(bool waiting) => Throttle(limit, waiting, waitReason, effect);
        try
        {
            object spec = command.EnvironmentVariables is null
                ? new { path = command.Path, arguments = command.Arguments }
                : new { path = command.Path, arguments = command.Arguments,
                    environment_variables = command.EnvironmentVariables };
            using var content = new StringContent(JsonSerializer.Serialize(new { credentials, spec }),
                Encoding.UTF8, "application/json");
            using var response = await NativeVcenterGuestProcessHttp.PostCreateOnceAsync(
                client, vmPath + "/guest/processes?action=create", content, token, InitialThrottle)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new NativeQcow2GuestOsAttestationService.GuestProcessHttpException(
                    response.StatusCode, "sudo elevation inspection");
            using var started = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            if (started.RootElement.ValueKind != JsonValueKind.Number ||
                !started.RootElement.TryGetInt64(out var pid) || pid <= 0)
                throw new InvalidDataException("VMware sudo inspection returned no valid guest process ID.");

            var statusPath = vmPath + "/guest/processes/" + pid + "?action=get";
            if (retryStatusOnTimeout)
            {
                effect = "Retries status polling once";
                wait.SetTimeoutEffect(effect);
            }
            try
            {
                return await ReadExitCodeAsync(client, statusPath, credentials, token, InitialThrottle).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (retryStatusOnTimeout &&
                limit.Token.IsCancellationRequested && !limit.WallExpired && !ct.IsCancellationRequested)
            {
                // We have the original PID. Retry only its read-only observation
                // under the caller's deadline. The process-create call stays one-shot.
                ct.ThrowIfCancellationRequested();
                using var retry = new NativeGuestInspectionDeadline(ct, budget);
                var retryReason = "Retry 1 of 1 · " + waitReason;
                wait.Set(retryReason, budget, "Ends this guest inspection");
                void RetryThrottle(bool waiting) => Throttle(retry, waiting, retryReason, "Ends this guest inspection");
                var queueId = MigrationQueuePlayback.CurrentWorkerQueueId;
                var logger = Serilog.Log.ForContext(typeof(NativeLinuxGuestSudoPolicy));
                if (queueId > 0)
                    logger.Information("Migration queue {QueueId}: {Check} reached its initial deadline. Retrying the original VMware process status once for up to {Seconds} seconds.",
                        queueId, waitReason, budget.TotalSeconds);
                else
                    logger.Information("{Check} reached its initial deadline. Retrying the original VMware process status once for up to {Seconds} seconds.",
                        waitReason, budget.TotalSeconds);
                try
                {
                    return await ReadExitCodeAsync(client, statusPath, credentials, retry.Token, RetryThrottle).ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
                {
                    throw new NativeGuestInspectionTimeoutException(
                        waitReason + " timed out after the VMware guest process status retry.", error);
                }
            }
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            throw new NativeGuestInspectionTimeoutException(
                waitReason + (limit.WallExpired
                    ? " exceeded the bounded vCenter inspection and throttle-wait deadline."
                    : " timed out during VMware guest process creation or inspection. No process creation was retried."), error);
        }
    }

    private static async Task<int> ReadExitCodeAsync(
        HttpClient client, string statusPath, object credentials, CancellationToken ct,
        Action<bool>? onThrottleWait)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var status = await NativeVcenterGuestProcessHttp.PostStatusAsync(
                client, statusPath, credentials, ct, onThrottleWait).ConfigureAwait(false);
            if (!status.IsSuccessStatusCode)
                throw new NativeQcow2GuestOsAttestationService.GuestProcessHttpException(
                    status.StatusCode, "sudo elevation status");
            using var doc = JsonDocument.Parse(
                await status.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid sudo process status.");
            if (doc.RootElement.TryGetProperty("exit_code", out var code) &&
                code.ValueKind == JsonValueKind.Number)
            {
                if (!code.TryGetInt32(out var exit))
                    throw new InvalidDataException("Invalid sudo process exit status.");
                ct.ThrowIfCancellationRequested();
                return exit;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
    }

    internal static (string Path, string Arguments) Shell(
        string username, string checkedShellArguments)
    {
        if (!IsValidUsername(username) || string.IsNullOrWhiteSpace(checkedShellArguments))
            throw new InvalidDataException("Unsupported Linux Guest Operations account or command.");
        return username == "root"
            ? ("/bin/sh", checkedShellArguments)
            : ("/usr/bin/sudo", "-n -k -- /bin/sh " + checkedShellArguments);
    }

    internal static (string Path, string Arguments) PowerOff(string username)
    {
        if (!IsValidUsername(username))
            throw new InvalidDataException("Unsupported Linux Guest Operations account.");
        return username == "root"
            ? ("/bin/systemctl", "--no-block poweroff")
            : ("/usr/bin/sudo", "-n -k -- /bin/systemctl --no-block poweroff");
    }
}
