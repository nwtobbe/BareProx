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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Read-only Linux guest boot checks over QEMU Guest Agent. A responsive
/// agent alone is insufficient: require Linux OS identity and a nonempty
/// guest filesystem inventory. Does not run package managers or modify
/// Linux boot/network configuration.
/// </summary>
public sealed class NativeQcow2LinuxGuestVerifier
{
    public sealed record Result(int VmId, string OsId, string OsVersionId,
        string OsName, string KernelRelease, int GuestFileSystemCount);

    public async Task<Result> VerifyAsync(SshClient connectedProxmoxSsh,
        int vmid, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        if (!connectedProxmoxSsh.IsConnected || vmid <= 0 ||
            timeout < TimeSpan.FromMinutes(1) || timeout > TimeSpan.FromHours(4))
            throw new ArgumentException("Valid Linux guest and bounded timeout are required.");
        // A monotonic budget cannot be extended by host wall-clock changes.
        var elapsed = Stopwatch.StartNew();
        using var wait = MigrationWaitProgress.Start("Waiting for Linux guest OS and root filesystem readiness",
            timeout, "Ends the Linux first-boot verification wait");
        string lastIssue = "QEMU guest OS information pending";
        while (elapsed.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            string currentStage = "get-osinfo";
            try
            {
                using var os = await ReadAgentAsync(connectedProxmoxSsh, vmid, "get-osinfo", elapsed, timeout, ct)
                    .ConfigureAwait(false);
                var info = UnwrapAgentResult(os.RootElement);
                if (info.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Unexpected QGA guest OS response.");

                static string ReadString(JsonElement record, string key) =>
                    record.TryGetProperty(key, out var value) &&
                    value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
                var id = ReadString(info, "id");
                var versionId = ReadString(info, "version-id");
                var name = ReadString(info, "name");
                var kernel = ReadString(info, "kernel-release");
                // A responsive QGA agent can belong to an unrelated
                // Linux/Unix/Windows guest. Require the exact supported
                // Linux distro AND release from guest-get-osinfo.
                // QGA values originate inside the guest. Reject oversized
                // or control-character-bearing strings before recording
                // them in migration evidence or operator logs.
                if (kernel.Length is < 1 or > 256 ||
                    kernel.Any(char.IsControl) ||
                    name.Length > 256 || name.Any(char.IsControl) ||
                    !IsSupportedLinuxRelease(id, versionId))
                    throw new InvalidDataException(
                        "QGA did not report an approved Linux distribution/release.");

                currentStage = "get-fsinfo";
                using var fs = await ReadAgentAsync(connectedProxmoxSsh, vmid, "get-fsinfo", elapsed, timeout, ct)
                    .ConfigureAwait(false);
                var mounts = UnwrapAgentResult(fs.RootElement);
                if (mounts.ValueKind != JsonValueKind.Array ||
                    mounts.GetArrayLength() is < 1 or > 4096)
                    throw new InvalidDataException(
                        "Linux QGA filesystem inventory is empty or exceeds the supported entry count.");
                // The guest agent may respond while the OS has only a
                // minimal initramfs, temporary mount or partial boot state.
                // Require Linux's actual root mountpoint before considering
                // the OS started. No filesystem commands or writes are issued.
                bool rootMounted = false;
                int rootEntries = 0;
                foreach (var entry in mounts.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object ||
                        !entry.TryGetProperty("mountpoint", out var point) ||
                        point.ValueKind != JsonValueKind.String)
                        continue;
                    if (!string.Equals(point.GetString(), "/", StringComparison.Ordinal))
                        continue;
                    rootEntries++;
                    if (!entry.TryGetProperty("type", out var fsType) ||
                        fsType.ValueKind != JsonValueKind.String ||
                        string.IsNullOrWhiteSpace(fsType.GetString()) ||
                        fsType.GetString()!.Length > 64 ||
                        fsType.GetString()!.Any(char.IsControl))
                        continue;
                    // A temporary initramfs root is not a successfully
                    // mounted guest OS, even when the agent itself runs.
                    string type = fsType.GetString()!;
                    // A rescue/live image may run a functional QGA
                    // while its root is still an ephemeral overlay or
                    // compressed installation image, not the migrated OS.
                    if (type.Equals("rootfs", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("ramfs", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("tmpfs", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("devtmpfs", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("overlay", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("aufs", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("squashfs", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("iso9660", StringComparison.OrdinalIgnoreCase))
                        continue;
                    rootMounted = true;
                }
                // Two contradictory "/" entries are not an unambiguous
                // booted-root observation. A guest-local QGA inventory is
                // already non-attesting; do not promote ambiguous data.
                if (!rootMounted || rootEntries != 1)
                    throw new InvalidDataException(
                        "Linux guest agent has no unique non-temporary root filesystem.");

                // Parsing/validation also consumes the caller's budget.
                // Never return success after a late cancellation or expiry.
                ct.ThrowIfCancellationRequested();
                if (elapsed.Elapsed >= timeout)
                    throw new TimeoutException("Linux QGA readiness evidence arrived after the overall deadline.");
                return new Result(vmid, id, versionId, name, kernel, mounts.GetArrayLength());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (e is IOException or JsonException or
                InvalidDataException or InvalidOperationException or TimeoutException or SshException)
            {
                // Fixed command labels only; never log guest-controlled
                // stderr, filesystem names, IPs or raw JSON on failure.
                lastIssue = currentStage + ": " + e.GetType().Name;
            }
            var remaining = timeout - elapsed.Elapsed;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining < TimeSpan.FromSeconds(10)
                    ? remaining : TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        throw new TimeoutException(
            $"Linux guest VMID {vmid} OS/filesystem readiness was not verified: {lastIssue}.");
    }

    // Proxmox may return the raw QGA payload or a {result: ...}
    // envelope. A conflicting error must never be ignored because a
    // successful-looking result also exists in the same envelope.
    private static JsonElement UnwrapAgentResult(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("error", out _))
                throw new InvalidDataException(
                    "Linux QGA response contains an error alongside guest evidence.");
            if (value.TryGetProperty("result", out var result))
                return result;
        }
        return value;
    }

    // Guest-provided JSON must have one meaning. System.Text.Json's
    // TryGetProperty otherwise takes the last case-sensitive occurrence,
    // which can disagree with another consumer of the same guest payload.
    private static void RequireUniqueJsonProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray())
                RequireUniqueJsonProperties(entry);
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException(
                        "Linux QGA response contains duplicate or case-aliased JSON properties.");
                RequireUniqueJsonProperties(property.Value);
            }
        }
    }

    private static bool IsSupportedLinuxRelease(string id, string version)
    {
        if (string.IsNullOrWhiteSpace(id) ||
            string.IsNullOrWhiteSpace(version) ||
            id.Length > 32 || version.Length > 16 ||
            id.Any(char.IsControl) || version.Any(char.IsControl))
            return false;
        if (id == "ubuntu")
            return version is "22.04" or "24.04" or "26.04";
        if (id == "debian")
            return version is "12" or "13";
        if (id is not ("centos" or "rocky" or "almalinux" or "rhel"))
            return false;
        var parts = version.Split('.');
        var permittedMajor = id == "almalinux"
            ? parts[0] is "9" or "10"
            : parts[0] is "8" or "9" or "10";
        if (parts.Length is < 1 or > 2 || !permittedMajor ||
            (parts.Length == 2 &&
                (parts[1].Length == 0 || !parts[1].All(char.IsAsciiDigit))))
            return false;
        return true;
    }

    // Stream both SSH channels while the existing read-only qm command runs.
    // Never call SshCommand.Execute()/Result: those materialize all stdout
    // before our size check. Bound each collector independently, including
    // stderr, and cancel promptly if either exceeds its limit. SSH.NET's
    // internal PipeStream buffering is not itself a hard transport bound.
    private static async Task<byte[]> ReadBoundedAsync(
        Stream stream, int maximumBytes, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(), ct)
                .ConfigureAwait(false);
            if (count == 0)
                break;
            if (count > maximumBytes - output.Length)
                throw new InvalidDataException(
                    "Linux QGA SSH response exceeded its bounded output limit.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    private static async Task<JsonDocument> ReadAgentAsync(
        SshClient ssh, int vmid, string commandName,
        Stopwatch elapsed, TimeSpan timeout, CancellationToken ct)
    {
        if (commandName is not ("get-osinfo" or "get-fsinfo"))
            throw new ArgumentException("Unsupported read-only QEMU guest command.");
        // The public VerifyAsync timeout is the upper bound for BOTH QGA
        // queries and every retry. Do not start a fresh 27-second SSH read
        // when only a fraction of the caller's time budget remains.
        var remaining = timeout - elapsed.Elapsed;
        if (remaining <= TimeSpan.Zero)
            throw new TimeoutException("Linux QGA overall verification deadline elapsed.");
        using var cmd = ssh.CreateCommand("qm agent " + vmid + " " + commandName);
        cmd.CommandTimeout = remaining < TimeSpan.FromSeconds(25)
            ? remaining : TimeSpan.FromSeconds(25);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // A separate deadline covers SSH stream draining and command
        // completion, including an unresponsive remote process, but never
        // extends beyond the original verification timeout.
        deadline.CancelAfter(remaining < TimeSpan.FromSeconds(27)
            ? remaining : TimeSpan.FromSeconds(27));
        try
        {
            var execution = cmd.ExecuteAsync(deadline.Token);
            var stdout = ReadBoundedAsync(cmd.OutputStream, 2 * 1024 * 1024, deadline.Token);
            var stderr = ReadBoundedAsync(cmd.ExtendedOutputStream, 64 * 1024, deadline.Token);
            // Task.WhenAll would wait for a stuck remote command after an
            // oversized stream fault. Observe each completed task promptly
            // and cancel the command immediately on the first failure.
            var pending = new List<Task> { execution, stdout, stderr };
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).WaitAsync(deadline.Token)
                    .ConfigureAwait(false);
                await completed.ConfigureAwait(false);
                pending.Remove(completed);
            }
            // An SSH exit-signal or absent exit status is not successful
            // execution, even when a guest-controlled JSON body looks valid.
            if (cmd.ExitStatus != 0 || cmd.ExitSignal is not null)
                throw new IOException("Proxmox QEMU guest query failed: " + commandName);
            deadline.Token.ThrowIfCancellationRequested();
            var bytes = await stdout.ConfigureAwait(false);
            if (bytes.Length == 0)
                throw new InvalidDataException("Linux QGA OS/filesystem response is empty.");
            var document = JsonDocument.Parse(bytes,
                new JsonDocumentOptions { MaxDepth = 32 });
            try
            {
                RequireUniqueJsonProperties(document.RootElement);
                return document;
            }
            catch
            {
                document.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            deadline.Cancel();
            try { cmd.CancelAsync(); }
            catch (Exception cancelError) when (cancelError is InvalidOperationException or SshException) { }
            throw new TimeoutException("Linux QGA SSH query or bounded read timed out.");
        }
        catch (SshException e)
        {
            deadline.Cancel();
            try { cmd.CancelAsync(); }
            catch (Exception cancelError) when (cancelError is InvalidOperationException or SshException) { }
            throw new IOException("Linux QGA SSH command failed.", e);
        }
        catch
        {
            deadline.Cancel();
            try { cmd.CancelAsync(); }
            catch (Exception cancelError) when (cancelError is InvalidOperationException or SshException) { }
            throw;
        }
    }
}
