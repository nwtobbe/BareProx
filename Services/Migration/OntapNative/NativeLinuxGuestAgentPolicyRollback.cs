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
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// After the exact Linux changed-MAC first-boot proof, restore the original
/// RHEL-family QGA RPC policy from the nonce-owned GuestPrep backup.
/// The guest agent is restarted by a delayed systemd timer: never restart it
/// inside the QGA request that is still using guest-exec.
/// </summary>
internal static class NativeLinuxGuestAgentPolicyRollback
{
    internal static async Task<bool> RestoreAfterProofAsync(
        SshClient proxmox, int vmid, string nonce, CancellationToken ct)
    {
        if (proxmox is null || !proxmox.IsConnected || vmid < 100 ||
            nonce is null || nonce.Length != 32 ||
            nonce.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException(
                "Linux QGA rollback requires a connected host and the exact original GuestPrep nonce.");

        // Only constant shell code and a verified lowercase hexadecimal nonce
        // are passed to the guest. No operator values or original file text are
        // interpolated into the Proxmox host shell.
        var guestScript = BuildRestoreScript(nonce);
        // Do not pass multiline AWK and shell quoting through both Proxmox
        // host SSH and the qm guest-exec argument parser. The old form could
        // return an unclassified shell exit code 2. Encode only constant,
        // server-authored rollback source (nonce is already canonical), then
        // decode and parse-check inside the same ONE-SHOT guest execution.
        // All original policy backup/byte/restart guards remain unchanged.
        var encoded = Convert.ToBase64String(
            Encoding.UTF8.GetBytes(guestScript.ReplaceLineEndings("\n")));
        var guestRunner = "bp_script=$(printf %s " + encoded +
            " | base64 -d) || exit 57; [ -n \"$bp_script\" ] || exit 57; " +
            "/bin/sh -n -c \"$bp_script\" >/dev/null 2>&1 || exit 56; " +
            "exec /bin/sh -c \"$bp_script\"";
        var command = "qm guest exec " + vmid +
            " --timeout 20 -- /bin/sh -c '" + guestRunner + "'";
        var response = await ExecuteAsync(proxmox, command,
            TimeSpan.FromSeconds(26), ct).ConfigureAwait(false);
        var code = ReadGuestExitCode(response);
        if (code is < 20 or > 43 || code is >= 24 and < 40)
        {
            // A valid guest shell exit code is safe to report. In particular,
            // 89 is the rollback script's fail-closed policy/backup/ownership/
            // staging/service-scheduling guard, not an indication that the
            // agent permissions were successfully restored. Never log guest
            // stdout, stderr, policy contents or the original nonce here.
            var detail = code is >= 0 and <= 255
                ? "guest exit code " + code + " (" + DescribeRollbackFailure(code) + ")"
                : "invalid guest exit-code evidence";
            throw new InvalidDataException(
                "Linux QGA policy restoration was not independently completed (" +
                detail + "); the original attempt requires manual security review.");
        }

        var restarted = code < 40;
        var flags = restarted ? code - 20 : code - 40;
        if (flags is < 0 or > 3)
            throw new InvalidDataException("Linux QGA rollback returned an invalid original policy.");

        // If the original policy explicitly permitted both RPCs, there is
        // nothing to revoke. Otherwise GuestPrep's temporary permission must
        // disappear after the delayed service restart.
        if (restarted)
            await Task.Delay(TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);

        for (var attempt = 0; attempt < (restarted ? 12 : 1); attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = await ExecuteAsync(proxmox,
                    "qm agent " + vmid + " info", TimeSpan.FromSeconds(12), ct)
                    .ConfigureAwait(false);
                var (execEnabled, statusEnabled) = ReadCapabilities(info);
                if (execEnabled == ((flags & 2) != 0) &&
                    statusEnabled == ((flags & 1) != 0))
                    return restarted;
            }
            catch (InvalidDataException) when (restarted && attempt < 11)
            {
                // QGA can be briefly unavailable during its delayed restart.
                // Never accept an unavailable agent as proof of a rollback.
            }
            if (attempt < 11 && restarted)
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            "Linux QGA policy was restored or restart scheduled, but the live " +
            "guest-exec and guest-exec-status capabilities did not return to the " +
            "original policy. Check the agent and the retained attempt before retrying.");
    }

    // Fixed diagnostic labels for each guest-side guard. They do not grant
    // success or reveal policy contents, the guest nonce, or command output.
    // Historic exit 89 remains a generic fail-closed guard.
    private static string DescribeRollbackFailure(int code) => code switch
    {
        56 => "guest shell rejected the original rollback script syntax",
        57 => "guest could not decode the original rollback script",
        58 => "root execution or trusted /etc/sysconfig directory guard",
        59 => "current or original QGA policy file is absent or unsafe",
        60 => "original-attempt staging artifact already exists",
        61 => "required rollback tool is unavailable",
        62 => "policy or backup ownership or backup mode does not match",
        63 => "original QGA RPC policy cannot be parsed unambiguously",
        64 => "exact temporary policy cannot be reconstructed",
        65 => "live QGA policy differs from the exact authorized temporary policy",
        66 => "nonce-bound original policy staging or byte verification failed",
        67 => "original policy publish or post-publish verification failed",
        68 => "temporary expected-policy cleanup failed",
        69 => "systemctl executable resolution is not trusted",
        70 => "deferred qemu-guest-agent restart could not be scheduled",
        89 => "rollback safety guard rejected the current guest state",
        _ => "unexpected guest-script failure"
    };

    private static int ReadGuestExitCode(string value)
    {
        try
        {
            using var doc = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .Any(g => g.Count() != 1) ||
                !root.TryGetProperty("exited", out var exited) ||
                exited.ValueKind != JsonValueKind.Number ||
                !exited.TryGetInt32(out var hasExited) || hasExited != 1 ||
                !root.TryGetProperty("exitcode", out var code) ||
                code.ValueKind != JsonValueKind.Number ||
                !code.TryGetInt32(out var guestCode))
                throw new InvalidDataException(
                    "Linux QGA rollback returned ambiguous guest execution evidence.");
            return guestCode;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(
                "Linux QGA rollback returned malformed guest execution evidence.", error);
        }
    }

    private static (bool Exec, bool Status) ReadCapabilities(string response)
    {
        try
        {
            using var doc = JsonDocument.Parse(response, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .Any(g => g.Count() != 1))
                throw new InvalidDataException("Linux QGA capability response is ambiguous.");
            if (root.TryGetProperty("result", out var wrapped) ||
                root.TryGetProperty("return", out wrapped))
                root = wrapped;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("supported_commands", out var commands) ||
                commands.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Linux QGA capability inventory is absent.");
            int execCount = 0, statusCount = 0;
            bool exec = false, status = false;
            foreach (var entry in commands.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("name", out var name) ||
                    name.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Linux QGA capability entry is invalid.");
                switch (name.GetString())
                {
                    case "guest-exec":
                        execCount++;
                        if (!entry.TryGetProperty("enabled", out var a) ||
                            a.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new InvalidDataException("Linux QGA guest-exec permission is ambiguous.");
                        exec = a.ValueKind == JsonValueKind.True;
                        break;
                    case "guest-exec-status":
                        statusCount++;
                        if (!entry.TryGetProperty("enabled", out var b) ||
                            b.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new InvalidDataException("Linux QGA guest-exec-status permission is ambiguous.");
                        status = b.ValueKind == JsonValueKind.True;
                        break;
                }
            }
            if (execCount != 1 || statusCount != 1)
                throw new InvalidDataException("Linux QGA capability entries are missing or duplicated.");
            return (exec, status);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Linux QGA returned malformed capability inventory.", error);
        }
    }

    private static async Task<string> ExecuteAsync(
        SshClient ssh, string commandText, TimeSpan timeout, CancellationToken ct)
    {
        using var command = ssh.CreateCommand(commandText);
        command.CommandTimeout = timeout;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            var run = command.ExecuteAsync(deadline.Token);
            var stdout = ReadBoundedAsync(command.OutputStream, 32768, deadline.Token);
            var stderr = ReadBoundedAsync(command.ExtendedOutputStream, 8192, deadline.Token);
            await Task.WhenAll(run, stdout, stderr).WaitAsync(deadline.Token)
                .ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            if (command.ExitStatus != 0 || command.ExitSignal is not null)
                throw new InvalidDataException(
                    "Linux QGA policy operation failed on Proxmox; live agent privileges " +
                    "must be inspected before considering the migration complete.");
            return Encoding.UTF8.GetString(await stdout.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            deadline.Cancel();
            try { command.CancelAsync(); }
            catch (Exception error) when (error is InvalidOperationException or SshException) { }
            throw new TimeoutException(
                "Linux QGA policy restoration/inspection timed out; check the original attempt.");
        }
        catch
        {
            deadline.Cancel();
            try { command.CancelAsync(); }
            catch (Exception error) when (error is InvalidOperationException or SshException) { }
            throw;
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, CancellationToken ct)
    {
        using var data = new MemoryStream();
        var buffer = new byte[1024];
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (count == 0) return data.ToArray();
            if (count > maximum - data.Length)
                throw new InvalidDataException("Linux QGA policy response exceeded its fixed size limit.");
            data.Write(buffer, 0, count);
        }
    }

    private static string BuildRestoreScript(string nonce) => $$"""
        set -eu
        umask 077
        [ "$(id -u)" -eq 0 ] || exit 58
        [ -d /etc/sysconfig ] && [ ! -L /etc/sysconfig ] || exit 58
        bp_policy=/etc/sysconfig/qemu-ga
        bp_backup=/etc/sysconfig/.qemu-ga.bareprox-{{nonce}}.original
        bp_expected=/etc/sysconfig/.qemu-ga.bareprox-{{nonce}}.expected
        bp_staging=/etc/sysconfig/.qemu-ga.bareprox-{{nonce}}.restore
        [ -f "$bp_policy" ] && [ ! -L "$bp_policy" ] && [ -r "$bp_policy" ] || exit 59
        [ -f "$bp_backup" ] && [ ! -L "$bp_backup" ] && [ -r "$bp_backup" ] || exit 59
        [ ! -e "$bp_expected" ] && [ ! -L "$bp_expected" ] || exit 60
        [ ! -e "$bp_staging" ] && [ ! -L "$bp_staging" ] || exit 60
        for bp_tool in awk cmp cp mv rm stat systemd-run systemctl; do
          command -v "$bp_tool" >/dev/null 2>&1 || exit 61
        done
        [ "$(stat -c %u "$bp_policy")" = 0 ] || exit 62
        [ "$(stat -c %u "$bp_backup")" = 0 ] || exit 62
        [ "$(stat -c %a "$bp_backup")" = 600 ] || exit 62
        bp_flags=$(awk '
          /^FILTER_RPC_ARGS=/ {
            count++; mode="allow"
            if ($0 !~ /^FILTER_RPC_ARGS="--allow-rpcs=[a-z0-9,-]+"$/) bad=1
            line=$0
            sub(/^FILTER_RPC_ARGS="--allow-rpcs=/, "", line)
            sub(/"$/, "", line)
            n=split(line,parts,",")
            for(i=1;i<=n;i++) {
              if(parts[i]=="guest-exec") ex++
              if(parts[i]=="guest-exec-status") st++
            }
          }
          /^BLACKLIST_RPC=/ {
            count++; mode="block"
            if ($0 !~ /^BLACKLIST_RPC=([a-z0-9,-]*|"[a-z0-9,-]*")$/) bad=1
            line=$0
            sub(/^BLACKLIST_RPC=/,"",line)
            gsub(/"/,"",line)
            n=split(line,parts,",")
            for(i=1;i<=n;i++) {
              if(parts[i]=="guest-exec") ex++
              if(parts[i]=="guest-exec-status") st++
            }
          }
          END {
            if(count!=1 || bad || ex>1 || st>1) exit 89
            print (mode=="allow" ? ex*2+st : 3-(ex*2+st))
          }
        ' "$bp_backup") || exit 63
        case "$bp_flags" in 0|1|2|3) ;; *) exit 63 ;; esac
        # Build the exact GuestPrep-transformed expected policy from the
        # untouched nonce-bound backup, for either supported RPM policy style.
        awk '
          /^FILTER_RPC_ARGS=/ {
            count++
            if($0 !~ /^FILTER_RPC_ARGS="--allow-rpcs=[a-z0-9,-]+"$/) { bad=1; next }
            line=$0
            sub(/^FILTER_RPC_ARGS="--allow-rpcs=/,"",line)
            sub(/"$/,"",line)
            n=split(line,parts,",")
            for(i=1;i<=n;i++) {
              if(parts[i]=="guest-exec") ex++
              if(parts[i]=="guest-exec-status") st++
            }
            if(ex>1 || st>1) { bad=1; next }
            if(!ex) line=line ",guest-exec"
            if(!st) line=line ",guest-exec-status"
            print "FILTER_RPC_ARGS=\"--allow-rpcs=" line "\""
            next
          }
          /^BLACKLIST_RPC=/ {
            count++
            if($0 !~ /^BLACKLIST_RPC=([a-z0-9,-]*|"[a-z0-9,-]*")$/) { bad=1; next }
            line=$0
            sub(/^BLACKLIST_RPC=/,"",line)
            quoted=(substr(line,1,1)=="\"")
            if(quoted) line=substr(line,2,length(line)-2)
            n=split(line,parts,",")
            kept=""; ex=0; st=0
            for(i=1;i<=n;i++) {
              if(parts[i]=="guest-exec") { ex++; continue }
              if(parts[i]=="guest-exec-status") { st++; continue }
              if(parts[i]=="") continue
              if(kept!="") kept=kept ","
              kept=kept parts[i]
            }
            if(ex>1 || st>1) { bad=1; next }
            print "BLACKLIST_RPC=" (quoted ? "\"" : "") kept (quoted ? "\"" : "")
            next
          }
          { print }
          END { if(count!=1 || bad) exit 89 }
        ' "$bp_backup" > "$bp_expected" || exit 64
        if cmp -s "$bp_policy" "$bp_backup"; then
          rm "$bp_expected" || exit 68
          if [ "$bp_flags" -eq 3 ]; then exit 43; fi
        else
          cmp -s "$bp_policy" "$bp_expected" || exit 65
          cp -a "$bp_backup" "$bp_staging" || exit 66
          [ -f "$bp_staging" ] && [ ! -L "$bp_staging" ] || exit 66
          cmp -s "$bp_backup" "$bp_staging" || exit 66
          cmp -s "$bp_policy" "$bp_expected" || exit 65
          mv "$bp_staging" "$bp_policy" || exit 67
          cmp -s "$bp_policy" "$bp_backup" || exit 67
          rm "$bp_expected" || exit 68
        fi
        bp_systemctl=$(command -v systemctl) || exit 69
        case "$bp_systemctl" in /bin/systemctl|/usr/bin/systemctl) ;; *) exit 69 ;; esac
        systemd-run --collect --unit=bareprox-qga-rollback-{{nonce}} --on-active=5s --timer-property=AccuracySec=1s "$bp_systemctl" restart qemu-guest-agent.service >/dev/null 2>&1 || exit 70
        exit $((20+bp_flags))
        """;
}
