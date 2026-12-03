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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// The exact layout change made by a verified Server 2012 R2 handoff: the boot
/// volume moved from sata0 to scsi0. A single-disk attempt's dummy volume is
/// deleted when detached; DummyVolume is set only if that delete failed and it
/// is still listed as unused. Final completion checks use this instead of the
/// original sata0 receipt.
/// </summary>
public sealed record NativeLegacyWindowsBootSwitch(string BootVolume, string? DummyVolume);

/// <summary>Finishes an owned Server 2012 R2 migration after its first SATA boot.</summary>
internal static class NativeLegacyWindowsBootHandoff
{
    private static readonly Regex VolumeId = new(
        @"\A[A-Za-z0-9_.-]+:[0-9]+/[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex DriveKey = new(
        @"\A(?:sata|scsi|virtio|ide|unused)[0-9]+\z", RegexOptions.CultureInvariant);

    internal static async Task<string?> PrepareAsync(
        SshClient ssh, int vmid, string node,
        IReadOnlyList<NativeQcow2ProxmoxVmCreator.ConvertedDisk> disks,
        Func<CancellationToken, Task> requireAttemptAndSourceOff,
        Func<string, string, CancellationToken, Task> record, CancellationToken ct)
    {
        if (vmid < 100 || !Regex.IsMatch(node, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,79}\z") ||
            disks.Count is < 1 or > 31)
            throw new InvalidDataException("Invalid Server 2012 R2 destination context.");
        var id = vmid.ToString(CultureInfo.InvariantCulture);
        var expected = ExpectedDisks(id, disks);
        await requireAttemptAndSourceOff(ct).ConfigureAwait(false);
        ProxmoxHaOwnershipGuard.RequireUnmanagedBeforeStart(ssh, vmid, ct);
        RequireStopped(ssh, id, ct);
        RequireLayout(ReadConfig(ssh, node, id, ct), expected, "sata0");
        if (disks.Count > 1)
            return null;

        await record("LegacyWindowsDummyAllocateIntent", "Allocate a temporary SCSI disk at scsi1.", ct)
            .ConfigureAwait(false);
        await requireAttemptAndSourceOff(ct).ConfigureAwait(false);
        ProxmoxHaOwnershipGuard.RequireUnmanagedBeforeStart(ssh, vmid, ct);
        RequireStopped(ssh, id, ct);
        var before = ReadConfig(ssh, node, id, ct);
        RequireLayout(before, expected, "sata0");
        if (before.EnumerateObject().Any(p => p.Name.StartsWith("unused", StringComparison.Ordinal)))
            throw new InvalidDataException("Unexpected unused disks before dummy allocation.");
        var storage = disks[0].Storage;
        Run(ssh, $"qm set {id} --scsi1 {storage}:1,format=qcow2,backup=0 --digest {Digest(before)}",
            TimeSpan.FromSeconds(120), ct);
        var after = ReadConfig(ssh, node, id, ct);
        var dummy = Volume(after.GetProperty("scsi1"));
        if (dummy is null || !VolumeId.IsMatch(dummy) ||
            !dummy.StartsWith($"{storage}:{id}/", StringComparison.Ordinal) || expected.ContainsValue(dummy))
            throw new InvalidDataException("Proxmox did not report a new attempt-owned dummy disk.");
        expected.Add("scsi1", dummy);
        RequireLayout(after, expected, "sata0");
        await record("LegacyWindowsDummyAllocated", $"Temporary scsi1 volume {dummy}.", ct)
            .ConfigureAwait(false);
        return dummy;
    }

    private static Dictionary<string, string> ExpectedDisks(
        string id, IReadOnlyList<NativeQcow2ProxmoxVmCreator.ConvertedDisk> disks)
    {
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < disks.Count; i++)
        {
            var disk = disks[i];
            if (disk.Bus != (i == 0 ? "sata" : "scsi") || disk.Slot != i)
                throw new InvalidDataException("Server 2012 R2 requires SATA0 and sequential SCSI data disks.");
            var volume = $"{disk.Storage}:{id}/{disk.PublishedFilename}";
            if (!VolumeId.IsMatch(volume) || expected.ContainsValue(volume))
                throw new InvalidDataException("Invalid or duplicate destination disk volume.");
            expected.Add(i == 0 ? "sata0" : "scsi" + i.ToString(CultureInfo.InvariantCulture), volume);
        }
        return expected;
    }

    internal static async Task<Result> CompleteAsync(
        SshClient ssh, int vmid, string node,
        IReadOnlyList<NativeQcow2ProxmoxVmCreator.ConvertedDisk> disks,
        string? ownedDummyVolume,
        NativeQcow2ProxmoxBootVerifier bootVerifier, TimeSpan agentTimeout,
        Func<CancellationToken, Task> requireAttemptAndSourceOff,
        Func<string, string, CancellationToken, Task> record,
        CancellationToken ct)
    {
        if (vmid < 100 || !Regex.IsMatch(node, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,79}\z") ||
            agentTimeout < TimeSpan.FromMinutes(1) || agentTimeout > TimeSpan.FromHours(4) ||
            disks.Count is < 1 or > 31 || (disks.Count == 1) != (ownedDummyVolume is not null))
            throw new InvalidDataException("Invalid Server 2012 R2 destination context.");
        var id = vmid.ToString(CultureInfo.InvariantCulture);
        var expected = ExpectedDisks(id, disks);
        if (ownedDummyVolume is not null)
        {
            if (!VolumeId.IsMatch(ownedDummyVolume) || expected.ContainsValue(ownedDummyVolume))
                throw new InvalidDataException("Invalid attempt-owned dummy disk.");
            expected.Add("scsi1", ownedDummyVolume);
        }

        async Task GuardAsync(CancellationToken token)
        {
            await requireAttemptAndSourceOff(token).ConfigureAwait(false);
            ProxmoxHaOwnershipGuard.RequireUnmanagedBeforeStart(ssh, vmid, token);
        }

        await GuardAsync(ct).ConfigureAwait(false);
        var first = ReadConfig(ssh, node, id, ct);
        RequireLayout(first, expected, "sata0");
        if (Run(ssh, $"qm status {id}", TimeSpan.FromSeconds(20), ct).Trim() != "status: running")
            throw new InvalidOperationException("The first Proxmox boot must still be running.");
        var firstBoot = await WaitForGuestProofAsync(ssh, id, onScsi: false, agentTimeout,
            GuardAsync, ct).ConfigureAwait(false);

        var bootVolume = expected["sata0"];
        var initialDrive = first.GetProperty("sata0").GetString();
        // Accept the legacy discard option on an already-created SATA disk, but do not carry it to SCSI.
        var allowedSataOptions = new HashSet<string>(StringComparer.Ordinal) { "discard=on", "ssd=1" };
        if (initialDrive is null || initialDrive.Split(',').Skip(1).Any(option =>
            !allowedSataOptions.Contains(option) && !Regex.IsMatch(option, @"\Asize=[0-9]+[KMGT]?\z")))
            throw new InvalidDataException("Unexpected SATA boot disk options.");

        // The progress journal must persist before any one-way destination command.
        await record("LegacyWindowsShutdownIntent", $"Graceful shutdown before switching boot volume {bootVolume}.", ct)
            .ConfigureAwait(false);
        var bootBeforeShutdown = await WaitForGuestProofAsync(ssh, id, onScsi: false, agentTimeout,
            async token =>
            {
                await GuardAsync(token).ConfigureAwait(false);
                RequireLayout(ReadConfig(ssh, node, id, token), expected, "sata0");
            }, ct).ConfigureAwait(false);
        if (bootBeforeShutdown != firstBoot)
            throw new InvalidDataException("The SATA guest restarted before the shutdown request.");
        Run(ssh, $"qm shutdown {id} --timeout 120 --forceStop 0", TimeSpan.FromSeconds(145), ct);
        RequireStopped(ssh, id, ct);

        await record("LegacyWindowsDiskSwitchIntent", $"Reattach {bootVolume} as scsi0 after verified shutdown.", ct)
            .ConfigureAwait(false);
        await GuardAsync(ct).ConfigureAwait(false);
        RequireStopped(ssh, id, ct);
        var stopped = ReadConfig(ssh, node, id, ct);
        RequireLayout(stopped, expected, "sata0");
        if (stopped.GetProperty("sata0").GetString() != initialDrive)
            throw new InvalidDataException("The boot disk changed during shutdown.");

        // Detach to Proxmox's unused-volume list before attaching the same volume
        // on the new bus. A lost response stops this attempt for reconciliation.
        Run(ssh, $"qm set {id} --delete sata0 --digest {Digest(stopped)}",
            TimeSpan.FromSeconds(40), ct);
        var detached = ReadConfig(ssh, node, id, ct);
        if (detached.TryGetProperty("sata0", out _) || detached.TryGetProperty("scsi0", out _) ||
            detached.EnumerateObject().Count(p => p.Name.StartsWith("unused", StringComparison.Ordinal) &&
                p.Value.ValueKind == JsonValueKind.String && Volume(p.Value) == bootVolume) != 1)
            throw new InvalidDataException("Proxmox did not confirm the exact detached boot volume.");
        expected.Remove("sata0");
        RequireLayout(detached, expected, boot: null);
        await GuardAsync(ct).ConfigureAwait(false);
        RequireStopped(ssh, id, ct);
        // Keep the original size= (display only) when moving the boot disk.
        var sizeOption = initialDrive.Split(',').Skip(1)
            .FirstOrDefault(option => option.StartsWith("size=", StringComparison.Ordinal));
        Run(ssh, $"qm set {id} --scsi0 {bootVolume},iothread=1,ssd=1{(sizeOption is null ? "" : "," + sizeOption)} --boot order=scsi0 --digest {Digest(detached)}",
            TimeSpan.FromSeconds(40), ct);
        expected.Add("scsi0", bootVolume);
        RequireLayout(ReadConfig(ssh, node, id, ct), expected, "scsi0");

        string? keptDummyVolume = null;
        if (ownedDummyVolume is not null)
        {
            await record("LegacyWindowsDummyDetachIntent", $"Detach attempt-owned dummy disk {ownedDummyVolume}.", ct)
                .ConfigureAwait(false);
            await GuardAsync(ct).ConfigureAwait(false);
            RequireStopped(ssh, id, ct);
            var withDummy = ReadConfig(ssh, node, id, ct);
            RequireLayout(withDummy, expected, "scsi0");
            Run(ssh, $"qm set {id} --delete scsi1 --digest {Digest(withDummy)}",
                TimeSpan.FromSeconds(40), ct);
            expected.Remove("scsi1");
            var withoutDummy = ReadConfig(ssh, node, id, ct);
            RequireLayout(withoutDummy, expected, "scsi0");
            var unusedDummy = withoutDummy.EnumerateObject().Where(p => p.Name.StartsWith("unused", StringComparison.Ordinal) &&
                p.Value.ValueKind == JsonValueKind.String && Volume(p.Value) == ownedDummyVolume).ToList();
            if (unusedDummy.Count != 1 || !DriveKey.IsMatch(unusedDummy[0].Name))
                throw new InvalidDataException("Proxmox did not confirm the exact detached dummy volume.");
            keptDummyVolume = await DeleteDummyAsync(ssh, node, id, unusedDummy[0].Name, ownedDummyVolume,
                expected, GuardAsync, record, ct).ConfigureAwait(false);
        }

        await record("LegacyWindowsScsiBootIntent", $"Start and verify Windows from {bootVolume} on scsi0.", ct)
            .ConfigureAwait(false);
        var boot = await bootVerifier.StartAndVerifyAsync(ssh, vmid, async token =>
        {
            await GuardAsync(token).ConfigureAwait(false);
            RequireStopped(ssh, id, token);
            RequireLayout(ReadConfig(ssh, node, id, token), expected, "scsi0");
        }, agentTimeout, ct).ConfigureAwait(false);

        var scsiBoot = await WaitForGuestProofAsync(ssh, id, onScsi: true, agentTimeout,
            GuardAsync, ct).ConfigureAwait(false);
        if (scsiBoot <= firstBoot)
            throw new InvalidDataException("QEMU Guest Agent did not prove a fresh SCSI boot.");
        await GuardAsync(ct).ConfigureAwait(false);
        RequireLayout(ReadConfig(ssh, node, id, ct), expected, "scsi0");
        await requireAttemptAndSourceOff(ct).ConfigureAwait(false);
        await record("LegacyWindowsScsiBootVerified", $"QEMU Guest Agent verified Windows on {bootVolume}.", ct)
            .ConfigureAwait(false);
        return new Result(boot, new NativeLegacyWindowsBootSwitch(bootVolume, keptDummyVolume));
    }

    // Deletes the attempt-owned 1 GiB dummy once it is detached (VM stopped).
    // `qm unlink` of an unused[n] entry always removes the volume from storage.
    // The dummy carries no guest data, so a failed delete is a warning only:
    // the volume stays unused for the operator and the migration continues.
    // Returns the volume if it is still listed as unused, otherwise null.
    private static async Task<string?> DeleteDummyAsync(SshClient ssh, string node, string id,
        string unusedKey, string dummy, Dictionary<string, string> expected,
        Func<CancellationToken, Task> guard, Func<string, string, CancellationToken, Task> record,
        CancellationToken ct)
    {
        await record("LegacyWindowsDummyDeleteIntent", $"Delete attempt-owned dummy disk {dummy} ({unusedKey}).", ct)
            .ConfigureAwait(false);
        await guard(ct).ConfigureAwait(false);
        RequireStopped(ssh, id, ct);
        var before = ReadConfig(ssh, node, id, ct);
        RequireLayout(before, expected, "scsi0");
        if (!before.TryGetProperty(unusedKey, out var entry) || entry.ValueKind != JsonValueKind.String ||
            entry.GetString() != dummy ||
            before.EnumerateObject().Count(p => p.Value.ValueKind == JsonValueKind.String && Volume(p.Value) == dummy) != 1)
            throw new InvalidDataException("The dummy disk is no longer the single exact unused entry.");

        string? failure = null;
        try
        {
            Run(ssh, $"qm unlink {id} --idlist {unusedKey}", TimeSpan.FromSeconds(60), ct);
        }
        catch (IOException ex)
        {
            failure = ex.Message;
        }

        var after = ReadConfig(ssh, node, id, ct);
        RequireLayout(after, expected, "scsi0");
        var stillListed = after.EnumerateObject().Any(p =>
            p.Value.ValueKind == JsonValueKind.String && Volume(p.Value) == dummy);
        var storage = dummy[..dummy.IndexOf(':')];
        bool? stillStored = false;
        if (!stillListed)
        {
            try
            {
                stillStored = Run(ssh, $"pvesm list {storage} --vmid {id}", TimeSpan.FromSeconds(30), ct)
                    .Split('\n').Any(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == dummy);
            }
            catch (IOException)
            {
                stillStored = null; // Storage listing failed; deletion is unconfirmed.
            }
        }
        if (stillListed || stillStored != false || failure is not null)
        {
            var detail = stillListed ? $"it is still listed as {unusedKey}; remove it in Proxmox"
                : stillStored == true ? "it left the VM config but is still on storage; remove it with pvesm free"
                : stillStored is null ? "it left the VM config, but the storage listing failed; check the storage"
                : "Proxmox reported an error but the volume is gone";
            await record("LegacyWindowsDummyDeleteWarning",
                $"Dummy disk {dummy} was not deleted cleanly: {detail}." +
                (failure is null ? "" : " " + failure), ct).ConfigureAwait(false);
            return stillListed ? dummy : null;
        }
        await record("LegacyWindowsDummyDeleted", $"Deleted dummy disk {dummy}.", ct).ConfigureAwait(false);
        return null;
    }

    internal sealed record Result(NativeQcow2ProxmoxBootVerifier.BootResult Boot,
        NativeLegacyWindowsBootSwitch Switch);

    private sealed class GuestNotReadyException : IOException
    {
        public GuestNotReadyException(string message) : base(message) { }
    }

    // Read-only polling: the probes never change the guest, so repeating them
    // until the original agent timeout is safe. Ownership and source-off are
    // rechecked before every probe. A transient `qm guest exec` failure
    // (IOException) is retried too; failed proofs (InvalidDataException) are not.
    private static async Task<DateTimeOffset> WaitForGuestProofAsync(SshClient ssh, string id, bool onScsi,
        TimeSpan timeout, Func<CancellationToken, Task> guard, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (true)
        {
            await guard(ct).ConfigureAwait(false);
            try
            {
                return ReadGuestProof(ssh, id, onScsi, ct);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
        }
    }

    private static DateTimeOffset ReadGuestProof(SshClient ssh, string id, bool onScsi, CancellationToken ct)
    {
        var phase = onScsi ? "VerifyScsi" : "VerifySata";
        var probe = @"& 'C:\ProgramData\BareProx\Staging\Invoke-BareProxLegacyWindowsVirtio.ps1' -Phase " + phase +
            "; exit $LASTEXITCODE";
        // First boot only: wait for the post-migration task. 42 = task still
        // registered, 43 = status not yet complete (the task is deleted just
        // before the final status write), 45 = the task reported failure.
        if (!onScsi)
            probe = "$status=$null;$file='C:\\ProgramData\\BareProx\\PostMigration\\status.json';" +
                "try{if(Test-Path -LiteralPath $file){$status=Get-Content -LiteralPath $file -Raw -ErrorAction Stop | ConvertFrom-Json}}catch{exit 43};" +
                "if($status -and $status.Stage -eq 'failed'){[Console]::Error.WriteLine([string]$status.Message);exit 45};" +
                "if(Get-ScheduledTask -TaskName 'BareProx-PostMigration' -ErrorAction SilentlyContinue){exit 42};" +
                "if(-not $status -or $status.Success -ne $true -or $status.Stage -ne 'complete'){exit 43};" + probe;
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(probe));
        var result = Parse(Run(ssh,
            $"qm guest exec {id} --timeout 40 -- powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            TimeSpan.FromSeconds(50), ct));
        if (result.TryGetProperty("result", out var wrapped))
            result = wrapped;
        if (!result.TryGetProperty("exitcode", out var exitCode) ||
            exitCode.ValueKind != JsonValueKind.Number || !exitCode.TryGetInt32(out var code))
            throw new GuestNotReadyException("QEMU Guest Agent did not report the legacy Windows probe result.");
        if ((code is 42 or 43) && !onScsi)
            throw new GuestNotReadyException("Server 2012 R2 first-boot preparation is still running.");
        if (code == 45 && !onScsi)
            throw new InvalidDataException("Server 2012 R2 first-boot preparation failed: " + ErrorText(result));
        if (code == 44)
            throw new GuestNotReadyException("Server 2012 R2 " + (onScsi ? "SCSI" : "SATA") +
                " boot probe is not ready yet: " + ErrorText(result));
        if (code != 0)
            throw new InvalidDataException($"The legacy Windows {phase} probe failed (exit {code}): {ErrorText(result)}");
        var proof = Parse(result.GetProperty("out-data").GetString() ?? "");
        if (proof.GetProperty("Success").ValueKind != JsonValueKind.True ||
            proof.GetProperty("Build").GetInt32() != 9600 ||
            proof.GetProperty("VirtioScsiBootDriver").ValueKind != JsonValueKind.True ||
            proof.GetProperty("VirtioScsiDiskVisible").ValueKind != JsonValueKind.True ||
            proof.GetProperty("GuestAgentRunning").ValueKind != JsonValueKind.True ||
            proof.GetProperty("SystemDiskOnVirtioScsi").GetBoolean() != onScsi ||
            !proof.GetProperty("BootedAtUtc").TryGetDateTimeOffset(out var bootedAt))
            throw new InvalidDataException("Guest proof did not confirm the expected legacy Windows boot.");
        return bootedAt;
    }

    private static string ErrorText(JsonElement result)
    {
        var text = result.TryGetProperty("err-data", out var err) && err.ValueKind == JsonValueKind.String
            ? err.GetString() ?? "" : "";
        text = new string(text.Where(c => !char.IsControl(c) || c == ' ').ToArray()).Trim();
        return text.Length == 0 ? "no guest error text" : text.Length > 300 ? text[..300] : text;
    }

    private static void RequireStopped(SshClient ssh, string id, CancellationToken ct)
    {
        if (Run(ssh, $"qm status {id}", TimeSpan.FromSeconds(20), ct).Trim() != "status: stopped")
            throw new InvalidOperationException("Proxmox did not confirm a stopped VM.");
    }

    private static JsonElement ReadConfig(SshClient ssh, string node, string id, CancellationToken ct) =>
        Parse(Run(ssh, $"pvesh get /nodes/{node}/qemu/{id}/config --current 1 --output-format json",
            TimeSpan.FromSeconds(25), ct));

    private static string Digest(JsonElement config)
    {
        var digest = config.GetProperty("digest").GetString();
        if (digest is null || digest.Length != 40 || !digest.All(Uri.IsHexDigit))
            throw new InvalidDataException("Proxmox did not supply a configuration digest.");
        return digest;
    }

    private static string? Volume(JsonElement drive) => drive.GetString()?.Split(',', 2)[0];

    private static void RequireLayout(JsonElement config, Dictionary<string, string> expected, string? boot)
    {
        if (config.TryGetProperty("lock", out _) ||
            config.TryGetProperty("template", out var template) && template.ToString() != "0" ||
            config.TryGetProperty("onboot", out var onboot) && onboot.ToString() != "0" ||
            config.GetProperty("scsihw").GetString() != "virtio-scsi-single" ||
            boot is not null && config.GetProperty("boot").GetString() != "order=" + boot)
            throw new InvalidDataException("Unexpected lock, controller or Proxmox boot order.");
        foreach (var pair in expected)
        {
            if (!config.TryGetProperty(pair.Key, out var drive) || Volume(drive) != pair.Value)
                throw new InvalidDataException("Proxmox disk identity changed at " + pair.Key + ".");
        }
        foreach (var entry in config.EnumerateObject())
        {
            if (!DriveKey.IsMatch(entry.Name) || expected.ContainsKey(entry.Name))
                continue;
            if (entry.Name.StartsWith("unused", StringComparison.Ordinal))
            {
                if (expected.ContainsValue(Volume(entry.Value) ?? ""))
                    throw new InvalidDataException("A migrated volume is also listed as unused.");
                continue;
            }
            var drive = entry.Value.GetString();
            if (entry.Name == "ide2" && drive is not null &&
                drive.Split(',').Contains("media=cdrom", StringComparer.Ordinal))
                continue;
            throw new InvalidDataException("Unexpected attached disk at " + entry.Name + ".");
        }
    }

    private static JsonElement Parse(string json)
    {
        if (json.Length is < 2 or > 128 * 1024)
            throw new InvalidDataException("Proxmox returned empty or oversized JSON.");
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Proxmox returned an invalid JSON object.");
        return doc.RootElement.Clone();
    }

    private static string Run(SshClient ssh, string command, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var request = ssh.CreateCommand(command);
        request.CommandTimeout = timeout;
        var output = request.Execute();
        if (request.ExitStatus != 0)
            throw new IOException($"Legacy Windows Proxmox command failed (exit {request.ExitStatus}): {request.Error}");
        return output;
    }
}
