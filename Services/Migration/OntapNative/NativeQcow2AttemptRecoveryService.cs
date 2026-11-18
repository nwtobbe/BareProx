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
using System.Linq;
using System.Text.Json;
using BareProx.Models;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Reads Proxmox VM state and a native migration journal, then requests a
/// non-destructive recovery recommendation. It never retries, powers on
/// either VM, removes partials or changes ONTAP snapshots.
/// </summary>
public static class NativeQcow2AttemptRecoveryService
{
    public sealed record Report(
        NativeQcow2AttemptJournalInspector.Inspection Inspection,
        NativeQcow2RecoveryPlanner.Decision Decision,
        bool ProxmoxVmConfigurationExists,
        bool ProxmoxVmRunning,
        bool OntapRecoverySnapshotPresenceVerified = false);

    /// <summary>
    /// Unlike the offline journal inspection below, this overload performs
    /// a live ONTAP lookup for the exact retained recovery-snapshot UUID.
    /// It never creates/deletes storage objects or changes VM power state.
    /// The returned boolean records what was actually verified, and a source
    /// power-state change after the lookup invalidates recovery eligibility.
    /// </summary>
    public static async Task<Report> InspectWithVerifiedSnapshotAsync(
        SftpClient connectedSftp,
        SshClient connectedSsh,
        HttpClient authenticatedOntap,
        string canonicalVmDirectory,
        int vmid,
        Guid attemptId,
        int expectedDiskCount,
        Func<CancellationToken, Task<bool>> isSourceVmwarePoweredOff,
        CancellationToken ct,
        MigrationQueueItem? queuedVm = null,
        NativeSharedSnapshotSource? sharedSource = null,
        NativeLegacyWindowsBootSwitch? legacyWindowsBoot = null)
    {
        ArgumentNullException.ThrowIfNull(authenticatedOntap);
        var report = await InspectAsync(connectedSftp, connectedSsh,
            canonicalVmDirectory, vmid, attemptId, expectedDiskCount,
            isSourceVmwarePoweredOff, ct, queuedVm, sharedSource, legacyWindowsBoot).ConfigureAwait(false);
        var receipt = report.Inspection.Journal.RecoverySnapshot;
        if (receipt is null)
            return report; // Old/incomplete journal remains manual only.

        // The service checks exact ONTAP volume/snapshot identity, not just
        // a snapshot with a similar name or an in-memory receipt.
        var snapshots = new NativeOntapCutoverSnapshotService();
        try
        {
            await snapshots.RequireStillPresentAsync(authenticatedOntap,
                receipt, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or
            InvalidDataException or InvalidOperationException)
        {
            // A missing snapshot or temporarily unavailable ONTAP must not
            // prevent a read-only recovery report from being displayed. It
            // must instead force a clearly non-actionable, manual decision.
            // Cancellation and unrelated runtime faults are never hidden.
            var required = new List<string>(report.Decision.RequiredChecks)
            {
                "Could not prove that the exact protected ONTAP cutover snapshot still exists: " +
                error.GetType().Name
            };
            return report with
            {
                Decision = new NativeQcow2RecoveryPlanner.Decision(
                    NativeQcow2RecoveryPlanner.Recommendation.InspectBeforeRetry,
                    false, false,
                    "ONTAP source recovery snapshot was not verified. Do not resume, retry or boot either source VM without operator reconciliation.",
                    required)
            };
        }
        if (!await isSourceVmwarePoweredOff(ct).ConfigureAwait(false))
        {
            var required = new List<string>(report.Decision.RequiredChecks)
            {
                "VMware source power state changed after live ONTAP snapshot verification."
            };
            return report with
            {
                Decision = new NativeQcow2RecoveryPlanner.Decision(
                    NativeQcow2RecoveryPlanner.Recommendation.InspectBeforeRetry,
                    false, false,
                    "Source power state changed during native recovery inspection; no automatic recovery action permitted.",
                    required)
            };
        }
        return report with { OntapRecoverySnapshotPresenceVerified = true };
    }

    public static async Task<Report> InspectAsync(
        SftpClient connectedSftp,
        SshClient connectedSsh,
        string canonicalVmDirectory,
        int vmid,
        Guid attemptId,
        int expectedDiskCount,
        Func<CancellationToken, Task<bool>> isSourceVmwarePoweredOff,
        CancellationToken ct,
        MigrationQueueItem? queuedVm = null,
        NativeSharedSnapshotSource? sharedSource = null,
        NativeLegacyWindowsBootSwitch? legacyWindowsBoot = null)
    {
        ArgumentNullException.ThrowIfNull(connectedSftp);
        ArgumentNullException.ThrowIfNull(connectedSsh);
        ArgumentNullException.ThrowIfNull(isSourceVmwarePoweredOff);
        if (!connectedSsh.IsConnected || !connectedSftp.IsConnected ||
            vmid <= 0 || expectedDiskCount < 1 || expectedDiskCount > 256)
            throw new InvalidOperationException("Connected Proxmox and a valid disk count are required.");
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(canonicalVmDirectory) ||
            !canonicalVmDirectory.StartsWith("/mnt/pve/", StringComparison.Ordinal) ||
            !canonicalVmDirectory.EndsWith("/images/" + vmid, StringComparison.Ordinal))
            throw new InvalidDataException(
                "Native recovery journal must reside in the selected Proxmox VMID image directory.");
        var prefix = "/mnt/pve/";
        var suffix = "/images/" + vmid;
        var storage = canonicalVmDirectory[prefix.Length..^suffix.Length];
        if (!Regex.IsMatch(storage, "^[A-Za-z][A-Za-z0-9_-]{0,63}$"))
            throw new InvalidDataException("Invalid Proxmox storage in native recovery journal location.");
        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
            connectedSsh, canonicalVmDirectory);

        if (queuedVm is not null &&
            (queuedVm.VmId != vmid || string.IsNullOrWhiteSpace(queuedVm.DisksJson)))
            throw new InvalidDataException(
                "Read-only native recovery queue does not match the selected Proxmox VMID.");
        var inspection = NativeQcow2AttemptJournalInspector.Inspect(
            connectedSftp, canonicalVmDirectory, vmid, attemptId, sharedSource);
        var configPath = "/etc/pve/qemu-server/" + vmid + ".conf";
        bool configExists = connectedSftp.Exists(configPath);
        bool running = false;
        if (configExists)
        {
            using var command = connectedSsh.CreateCommand("qm status " + vmid);
            command.CommandTimeout = TimeSpan.FromSeconds(20);
            var text = command.Execute().Trim();
            if (command.ExitStatus != 0)
                throw new IOException("Could not establish Proxmox destination VM state.");
            if (text.Equals("status: running", StringComparison.OrdinalIgnoreCase))
                running = true;
            else if (!text.Equals("status: stopped", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unrecognized Proxmox VM status during native recovery.");
        }

        // Read-only recovery must also prove that each published path still
        // resolves to the same real Proxmox file (not a symlink) and that a
        // destination VM config, if present, actually attaches every disk.
        var problems = new List<string>(inspection.Problems);
        foreach (var disk in inspection.Disks)
        {
            ct.ThrowIfCancellationRequested();
            if (!disk.PublishedFileExists || disk.PublishedSftpPath is null)
                continue;
            try
            {
                NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
                    connectedSsh, disk.PublishedSftpPath);
            }
            catch (Exception error) when (error is IOException or
                InvalidDataException or NotSupportedException or
                InvalidOperationException)
            {
                problems.Add($"Published QCOW2 disk {disk.Index} no longer has a verified canonical path.");
            }
        }
        if (configExists)
        {
            using var file = connectedSftp.OpenRead(configPath);
            if (file.Length <= 0 || file.Length > 1024 * 1024)
                throw new InvalidDataException("Proxmox VM configuration is empty or exceeds the recovery read limit.");
            var bytes = new byte[checked((int)file.Length)];
            file.ReadExactly(bytes);
            if (Array.IndexOf(bytes, (byte)0) >= 0)
                throw new InvalidDataException("Proxmox VM configuration contains binary data.");
            var configuration = Encoding.UTF8.GetString(bytes);
            problems.AddRange(NativeQcow2ProxmoxConfigurationReconciler.FindProblems(
                configuration, vmid, inspection.Disks, legacyWindowsBoot));
            if (queuedVm is not null)
            {
                // The original read-only API can inspect a journal without
                // queue settings. When the exact queued machine is supplied,
                // never recommend completion without reconciling firmware,
                // EFI storage, installed ISO and every target NIC too.
                problems.AddRange(
                    NativeQcow2ProxmoxConfigurationReconciler.FindBootHardwareProblems(
                        configuration, queuedVm, storage));
                var nics = JsonSerializer.Deserialize<
                    List<NativeQcow2ProxmoxVmCreator.Nic>>(
                    string.IsNullOrWhiteSpace(queuedVm.NicsJson)
                        ? "[]" : queuedVm.NicsJson,
                    new JsonSerializerOptions {
                        PropertyNameCaseInsensitive = true
                    }) ?? throw new InvalidDataException(
                        "Queued native network adapter inventory is invalid.");
                var expectedNics = NativeQcow2ProxmoxVmCreator.BuildNicLines(nics);
                try
                {
                    NativeQcow2ProxmoxConfigurationReconciler.RequireExpectedNicLines(configuration,
                        expectedNics, "Proxmox NIC models, MAC addresses, bridges or VLANs differ from the queued source.");
                }
                catch (InvalidDataException)
                {
                    problems.Add("Proxmox NIC models, MAC addresses, bridges or VLANs differ from the queued source.");
                }
                using var disks = JsonDocument.Parse(queuedVm.DisksJson);
                if (disks.RootElement.ValueKind != JsonValueKind.Array ||
                    disks.RootElement.GetArrayLength() != expectedDiskCount)
                    problems.Add("Queued disk count differs from native journal recovery inventory.");
            }
        }

        bool sourceOff = await isSourceVmwarePoweredOff(ct).ConfigureAwait(false);
        var input = new NativeQcow2RecoveryPlanner.State(
            vmid, attemptId.ToString("N"), inspection.Journal.Status,
            inspection.Disks.Count, expectedDiskCount, configExists, running, sourceOff);
        var initial = NativeQcow2RecoveryPlanner.Evaluate(input);

        // Complete phases cannot be trusted without the expected complete
        // disk set. Files with missing size receipts, truncation or mismatch
        // must be manually reconciled, never automatically retried.
        if ((inspection.Journal.Status is
                NativeQcow2AttemptJournal.Phase.DisksPublished or
                NativeQcow2AttemptJournal.Phase.VmConfigured or
                NativeQcow2AttemptJournal.Phase.GuestVerified or
                NativeQcow2AttemptJournal.Phase.BootConfirmed) &&
            inspection.Disks.Count != expectedDiskCount)
            problems.Add("Completed journal phase has an incomplete disk count.");
        if (problems.Count != 0)
        {
            var checks = new List<string>(initial.RequiredChecks);
            checks.AddRange(problems);
            var manual = new NativeQcow2RecoveryPlanner.Decision(
                NativeQcow2RecoveryPlanner.Recommendation.InspectBeforeRetry,
                false, false,
                "Native attempt journal and destination files disagree. Reconcile before any migration action.",
                checks);
            return new Report(inspection, manual, configExists, running);
        }
        return new Report(inspection, initial, configExists, running);
    }
}
