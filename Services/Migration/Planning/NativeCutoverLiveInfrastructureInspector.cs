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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Renci.SshNet;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Dormant read-only EXTERNAL observation for a native cutover attempt.
/// Not registered with a running dispatcher and never authorizes deletion,
/// slot retirement, source power actions or another VM's admission.
///
/// Caller supplies independently authenticated/connected Proxmox SSH+SFTP,
/// ONTAP REST and an authenticated VMware power-off callback. No external
/// process or credentials are created or saved by this inspector.
/// </summary>
public static class NativeCutoverLiveInfrastructureInspector
{
    public sealed record Observation(
        int QueueItemId,
        Guid AttemptToken,
        int TargetVmId,
        bool SourceOffAndExactOntapSnapshotPresent,
        bool ProxmoxVmRunning,
        bool GuestVerifiedRemoteJournal,
        bool ProxmoxDiskPathsAndConfigurationMatch,
        bool FurtherWorkerAndOwnerVerificationRequired,
        DateTime ObservedAtUtc,
        IReadOnlyList<string> Problems);

    // The public read-only recovery API requires durable Done, as before.
    public static Task<Observation> InspectAsync(
        MigrationQueueItem queuedVm,
        Guid attemptToken,
        int expectedDiskCount,
        string canonicalVmDirectory,
        SftpClient connectedProxmoxSftp,
        SshClient connectedProxmoxSsh,
        HttpClient authenticatedOntap,
        Func<CancellationToken, Task<bool>> isVmwareSourcePoweredOff,
        CancellationToken ct,
        NativeSharedSnapshotSource? sharedSource = null,
        bool verifiedSharedSnapshotDeleted = false)
        => InspectCoreAsync(queuedVm, attemptToken, expectedDiskCount,
            canonicalVmDirectory, connectedProxmoxSftp, connectedProxmoxSsh,
            authenticatedOntap, isVmwareSourcePoweredOff, ct,
            sharedSource, verifiedSharedSnapshotDeleted,
            allowParallelHaFinalizing: false);

    // Only the original parallel finalizer calls this after verifying the
    // immutable attempt, batch owner and selected EnableHa operation.
    // The intermediate status is not a completion certificate or retry permit.
    internal static Task<Observation> InspectForOwnedParallelCompletionAsync(
        MigrationQueueItem queuedVm,
        Guid attemptToken,
        int expectedDiskCount,
        string canonicalVmDirectory,
        SftpClient connectedProxmoxSftp,
        SshClient connectedProxmoxSsh,
        HttpClient authenticatedOntap,
        Func<CancellationToken, Task<bool>> isVmwareSourcePoweredOff,
        CancellationToken ct,
        NativeSharedSnapshotSource? sharedSource,
        bool verifiedSharedSnapshotDeleted,
        bool pendingHa,
        bool allowBootOnlyCompletion = false,
        NativeLegacyWindowsBootSwitch? legacyWindowsBoot = null)
        => InspectCoreAsync(queuedVm, attemptToken, expectedDiskCount,
            canonicalVmDirectory, connectedProxmoxSftp, connectedProxmoxSsh,
            authenticatedOntap, isVmwareSourcePoweredOff, ct,
            sharedSource, verifiedSharedSnapshotDeleted,
            allowParallelHaFinalizing: pendingHa,
            allowBootConfirmed: allowBootOnlyCompletion,
            legacyWindowsBoot: legacyWindowsBoot);

    private static async Task<Observation> InspectCoreAsync(
        MigrationQueueItem queuedVm,
        Guid attemptToken,
        int expectedDiskCount,
        string canonicalVmDirectory,
        SftpClient connectedProxmoxSftp,
        SshClient connectedProxmoxSsh,
        HttpClient authenticatedOntap,
        Func<CancellationToken, Task<bool>> isVmwareSourcePoweredOff,
        CancellationToken ct,
        NativeSharedSnapshotSource? sharedSource,
        bool verifiedSharedSnapshotDeleted,
        bool allowParallelHaFinalizing,
        bool allowBootConfirmed = false,
        NativeLegacyWindowsBootSwitch? legacyWindowsBoot = null)
    {
        ArgumentNullException.ThrowIfNull(queuedVm);
        ArgumentNullException.ThrowIfNull(connectedProxmoxSftp);
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        ArgumentNullException.ThrowIfNull(authenticatedOntap);
        ArgumentNullException.ThrowIfNull(isVmwareSourcePoweredOff);
        if (attemptToken == Guid.Empty ||
            queuedVm.Id <= 0 ||
            queuedVm.VmId is not >= 100 ||
            queuedVm.ClusterIdAtQueue is not > 0 ||
            queuedVm.MigrationSelectionIdAtQueue is null ||
            !queuedVm.NativeQcow2SelectedAtQueue ||
            queuedVm.NativeQcow2Override == false ||
            queuedVm.OutputDiskModeAtQueue is not (null or 2) ||
            (queuedVm.Status != "Done" &&
             !(allowParallelHaFinalizing && queuedVm.Status == GuestPrepHaCompletion.PendingStatus)) ||
            string.IsNullOrWhiteSpace(queuedVm.VmxPath) ||
            string.IsNullOrWhiteSpace(queuedVm.Uuid) ||
            expectedDiskCount is < 1 or > 256 ||
            string.IsNullOrWhiteSpace(queuedVm.DisksJson))
            throw new InvalidOperationException(
                "External native inspection requires an exact completed QCOW2 VM queue and disk inventory.");

        var sources = NativeQcow2QueuedDiskSourceParser.Parse(queuedVm.DisksJson);
        if (sources.Length != expectedDiskCount)
            throw new InvalidOperationException(
                "Native queue and independently requested disk counts differ.");

        // Calls existing read-only recovery procedures. They verify
        // canonical Proxmox directory, journal and published file sizes,
        // VM configuration/disk/NIC attachments, live VM running state,
        // exact ONTAP snapshot UUID, and VMware source powered-off state
        // before AND after the ONTAP query. Any uncertain remote state
        // remains an observation problem, not permission for recovery.
        if (verifiedSharedSnapshotDeleted && sharedSource is null)
            throw new InvalidDataException(
                "Only an exact, durably deleted shared wave may skip the live ONTAP snapshot lookup.");
        // Disk-clone wave snapshots can be durably deleted while Windows
        // first boot is still running. This alternate observation requires
        // the caller's exact group deletion receipt; the original source-off,
        // canonical Proxmox disk, VM config, NIC and guest-journal checks
        // remain unchanged.
        var report = verifiedSharedSnapshotDeleted
            ? await NativeQcow2AttemptRecoveryService.InspectAsync(
                connectedProxmoxSftp, connectedProxmoxSsh,
                canonicalVmDirectory, queuedVm.VmId.Value,
                attemptToken, expectedDiskCount,
                isVmwareSourcePoweredOff, ct, queuedVm, sharedSource, legacyWindowsBoot).ConfigureAwait(false)
            : await NativeQcow2AttemptRecoveryService.InspectWithVerifiedSnapshotAsync(
                connectedProxmoxSftp, connectedProxmoxSsh, authenticatedOntap,
                canonicalVmDirectory, queuedVm.VmId.Value,
                attemptToken, expectedDiskCount,
                isVmwareSourcePoweredOff, ct, queuedVm, sharedSource, legacyWindowsBoot).ConfigureAwait(false);

        var problems = new List<string>(report.Inspection.Problems);
        var journal = report.Inspection.Journal;
        // The existing recovery service reconciles target disk attachments,
        // hardware, NFS canonical paths and queued network settings in its
        // decision. Its initial Inspection.Problems does not include those
        // later configuration mismatches. A reset to InspectBeforeRetry
        // after the read-only checks therefore blocks a clean observation.
        var recoveryFoundInconsistency =
            report.Decision.NextAction ==
                NativeQcow2RecoveryPlanner.Recommendation.InspectBeforeRetry;
        if (recoveryFoundInconsistency)
        {
            problems.Add("Native recovery reported incomplete or mismatched destination configuration or source/snapshot evidence.");
            foreach (var check in report.Decision.RequiredChecks)
                if (!string.IsNullOrWhiteSpace(check) &&
                    check.Contains("differ", StringComparison.OrdinalIgnoreCase))
                    problems.Add(check);
        }
        // The external read-only API remains GuestVerified-only. Only the
        // original parallel owner, after validating immutable Windows
        // deselection of QGA, may accept a BootConfirmed journal phase.
        var expectedCompletionPhase = allowBootConfirmed
            ? NativeQcow2AttemptJournal.Phase.BootConfirmed
            : NativeQcow2AttemptJournal.Phase.GuestVerified;
        if (journal.AttemptId != attemptToken.ToString("N") ||
            journal.VmId != queuedVm.VmId.Value ||
            journal.Status != expectedCompletionPhase ||
            journal.ExpectedDiskCount != expectedDiskCount ||
            journal.PublishedDisks is null ||
            journal.PublishedDisks.Count != expectedDiskCount)
            problems.Add("The remote Proxmox journal does not contain the exact expected completion phase and disk set.");

        if (report.Inspection.JournalTemporaryFileExists)
            problems.Add("An unfinished remote native journal temporary write remains.");

        if (!report.ProxmoxVmConfigurationExists)
            problems.Add("The target Proxmox VM configuration is missing.");

        if (!report.ProxmoxVmRunning)
            problems.Add("The target Proxmox VM is not running.");

        if (!verifiedSharedSnapshotDeleted &&
            !report.OntapRecoverySnapshotPresenceVerified)
            problems.Add("The exact ONTAP cutover snapshot or VMware source-off state could not be independently verified.");

        if (journal.RecoverySnapshot is null ||
            journal.RecoverySnapshot.VolumeUuid == Guid.Empty ||
            journal.RecoverySnapshot.SnapshotUuid == Guid.Empty ||
            (sharedSource is null
                ? journal.RecoverySnapshot.Name !=
                    $"bareprox-cutover-{queuedVm.VmId.Value}-{attemptToken:N}"
                : !journal.RecoverySnapshot.Name.StartsWith(
                    "bareprox-wave-", StringComparison.Ordinal) ||
                  !sharedSource.Matches(queuedVm.Id, journal.RecoverySnapshot)) ||
            journal.CutoverSnapshotDeleted ||
            journal.CutoverSnapshotDeletionRequested)
            problems.Add("The remote exact recovery snapshot identity or deletion intent is inconsistent.");

        var disksMatch = report.Inspection.Disks.Count == expectedDiskCount &&
            report.Inspection.Disks.All(d =>
                d.PublishedFileExists &&
                d.PublishedFileBytes is > 0 &&
                d.ExpectedPublishedFileBytes is > 0 &&
                d.PublishedFileBytes == d.ExpectedPublishedFileBytes &&
                !string.IsNullOrWhiteSpace(d.PublishedSftpPath));
        if (!disksMatch)
            problems.Add("Proxmox published QCOW2 files or measured sizes no longer match the journal.");

        // A consistent observation is not a completion certificate:
        // live state can change, clone tasks may still run, the original OS
        // worker can still own resources and persistent cancellation may
        // arrive after inspection. A future transaction must recheck exact
        // batch/VM/stop/terminal ownership before ANY slot release.
        return new Observation(
            queuedVm.Id,
            attemptToken,
            queuedVm.VmId.Value,
            verifiedSharedSnapshotDeleted || report.OntapRecoverySnapshotPresenceVerified,
            report.ProxmoxVmRunning,
            journal.Status == expectedCompletionPhase &&
                journal.ExpectedDiskCount == expectedDiskCount,
            disksMatch && report.ProxmoxVmConfigurationExists &&
                !recoveryFoundInconsistency &&
                report.Inspection.Problems.Count == 0,
            true,
            DateTime.UtcNow,
            problems);
    }
}
