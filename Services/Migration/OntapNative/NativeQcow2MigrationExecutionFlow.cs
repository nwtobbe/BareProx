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
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Native post-shutdown flow: create independently verified QCOW2 disks,
/// configure Proxmox VM, then boot and wait for the QEMU guest agent.
/// Feature selection remains separate and disabled in production by default.
/// </summary>
public sealed class NativeQcow2MigrationExecutionFlow
{
    private readonly NativeQcow2CutoverReportingFacade _cutover;
    private readonly NativeQcow2ProxmoxBootVerifier _boot;
    private readonly NativeVmwarePowerGuard _vmwarePower;
    private readonly NativeQcow2GuestNetworkVerifier _network;
    private readonly NativeQcow2QueueReportService _queueReports;
    private readonly ILogger<NativeQcow2MigrationExecutionFlow> _logger;

    public NativeQcow2MigrationExecutionFlow(
        NativeQcow2CutoverReportingFacade cutover,
        NativeQcow2ProxmoxBootVerifier boot,
        NativeVmwarePowerGuard vmwarePower,
        NativeQcow2GuestNetworkVerifier network,
        NativeQcow2QueueReportService queueReports,
        ILogger<NativeQcow2MigrationExecutionFlow> logger)
    {
        _cutover = cutover ?? throw new ArgumentNullException(nameof(cutover));
        _boot = boot ?? throw new ArgumentNullException(nameof(boot));
        _vmwarePower = vmwarePower ?? throw new ArgumentNullException(nameof(vmwarePower));
        _network = network ?? throw new ArgumentNullException(nameof(network));
        _queueReports = queueReports ?? throw new ArgumentNullException(nameof(queueReports));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public sealed record Completed(
        IReadOnlyList<NativeQcow2AutomatedImportCoordinator.DiskResult> Disks,
        NativeQcow2ProxmoxBootVerifier.BootResult Boot,
        NativeRawCutoverCoordinator.Completed? ClonedDisks = null,
        string? SourceVcenterVmId = null, string? SourceBiosUuid = null,
        Guid? AttemptId = null,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter>? ExpectedNics = null,
        string? SourceDatastoreRoot = null,
        NativeSharedSnapshotSource? SharedSnapshotSource = null,
        string? FirstBootWarning = null,
        NativeLegacyWindowsBootSwitch? LegacyWindowsBoot = null);

    /// <summary>
    /// Native execution using the exact vCenter VM identifier and BIOS UUID.
    /// Revalidates VMware state throughout clone and before Proxmox first boot.
    /// </summary>
    public sealed record CompletedWithNetwork(
        Completed Migration,
        NativeQcow2GuestNetworkVerifier.NetworkProof? Network);

    /// <summary>
    /// End-to-end guarded native cutover including first-boot network identity
    /// validation. Expected MAC/IP addresses must come from pre-cutover
    /// GuestPrep inventory or an explicit operator configuration.
    /// </summary>
    public async Task<CompletedWithNetwork> ExecuteVerifiedWithNetworkAsync(
        MigrationQueueItem queuedVm,
        NativeQcow2CutoverService.Options cutoverOptions,
        string exactVcenterVmId,
        string expectedVmwareBiosUuid,
        SftpClient connectedProxmoxSftp,
        SshClient connectedProxmoxSsh,
        HttpClient authenticatedOntap,
        Func<int, Stream, CancellationToken, Task> proveGuestDiskEquivalent,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expectedNics,
        TimeSpan guestAgentStartupTimeout,
        TimeSpan networkVerificationTimeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expectedNics);
        var migrated = await ExecuteVerifiedVcenterCutoverAsync(
            queuedVm, cutoverOptions, exactVcenterVmId, expectedVmwareBiosUuid,
            connectedProxmoxSftp, connectedProxmoxSsh, authenticatedOntap,
            proveGuestDiskEquivalent, guestAgentStartupTimeout, ct)
            .ConfigureAwait(false);
        if (queuedVm.VmId is not > 0)
            throw new InvalidOperationException("Missing target Proxmox VMID for network verification.");
        if (!await _queueReports.ShouldVerifyGuestNetworkAsync(queuedVm.Id, ct))
        {
            await _vmwarePower.AssertPoweredOffAsync(exactVcenterVmId, expectedVmwareBiosUuid, ct);
            await _queueReports.RecordProgressAsync(queuedVm.Id, "Guest network",
                "IP preservation was not selected; network restoration verification skipped.", ct);
            return new CompletedWithNetwork(migrated, null);
        }
        try
        {
            var observed = await NativeGuestCompletionPolicy.ObserveAsync(
                () => _network.VerifyAsync(connectedProxmoxSsh,
                    queuedVm.VmId.Value, expectedNics, networkVerificationTimeout, ct),
                connectedProxmoxSsh, queuedVm.VmId.Value, "Guest network", ct)
                .ConfigureAwait(false);
            await _vmwarePower.AssertPoweredOffAsync(
                exactVcenterVmId, expectedVmwareBiosUuid, ct).ConfigureAwait(false);
            if (observed.Result is not null)
                await _queueReports.RecordGuestNetworkVerifiedAsync(
                    queuedVm.Id, observed.Result, ct).ConfigureAwait(false);
            else
                await _queueReports.RecordPostBootWarningAsync(queuedVm.Id,
                    queuedVm.VmId.Value, "Guest network", observed.Warning!, ct).ConfigureAwait(false);
            return new CompletedWithNetwork(migrated with
            {
                FirstBootWarning = NativeGuestCompletionPolicy.Merge(migrated.FirstBootWarning, observed.Warning)
            }, observed.Result);
        }
        catch (Exception error)
        {
            await TryReportFailureAsync(queuedVm.Id, "DestinationNetwork", error)
                .ConfigureAwait(false);
            throw;
        }
    }

    public Task<Completed> ExecuteVerifiedVcenterCutoverAsync(
        MigrationQueueItem queuedVm,
        NativeQcow2CutoverService.Options cutoverOptions,
        string exactVcenterVmId,
        string expectedVmwareBiosUuid,
        SftpClient connectedProxmoxSftp,
        SshClient connectedProxmoxSsh,
        HttpClient authenticatedOntap,
        Func<int, Stream, CancellationToken, Task> proveGuestDiskEquivalent,
        TimeSpan guestAgentStartupTimeout,
        CancellationToken ct)
    {
        return ExecuteAfterShutdownAsync(queuedVm, cutoverOptions,
            connectedProxmoxSftp, connectedProxmoxSsh, authenticatedOntap,
            token => _vmwarePower.AssertPoweredOffAsync(
                exactVcenterVmId, expectedVmwareBiosUuid, token),
            proveGuestDiskEquivalent, guestAgentStartupTimeout, ct);
    }

    public async Task<Completed> ExecuteAfterShutdownAsync(
        MigrationQueueItem queuedVm,
        NativeQcow2CutoverService.Options cutoverOptions,
        SftpClient connectedProxmoxSftp,
        SshClient connectedProxmoxSsh,
        HttpClient authenticatedOntap,
        Func<CancellationToken, Task> verifyVmwarePoweredOff,
        Func<int, Stream, CancellationToken, Task> proveGuestDiskEquivalent,
        TimeSpan guestAgentStartupTimeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(queuedVm);
        ArgumentNullException.ThrowIfNull(verifyVmwarePoweredOff);
        // Strictly no new destination activity until VMware reports power-off.
        await MigrationQueuePlayback.WaitIfPausedAsync(ct,
            allowIndividualPause: cutoverOptions.SharedSnapshotProvider is null).ConfigureAwait(false);
        await verifyVmwarePoweredOff(ct).ConfigureAwait(false);
        await _queueReports.RecordProgressAsync(queuedVm.Id, "Destination importing",
            "Importing and verifying migrated disks and Proxmox VM configuration.", ct).ConfigureAwait(false);
        var converted = await _cutover.ExecuteAsync(queuedVm, cutoverOptions,
            connectedProxmoxSftp, connectedProxmoxSsh, authenticatedOntap,
            verifyVmwarePoweredOff, proveGuestDiskEquivalent, ct).ConfigureAwait(false);
        if (queuedVm.VmId is not > 0)
            throw new InvalidOperationException("Queue target VMID disappeared after conversion.");
        var stage = "DestinationPreBoot";
        try
        {
            // After VM creation, re-check exactly what the Proxmox guest
            // would see. A concurrent configuration edit or missing disk
            // must abort before qm start, never after a bad guest boots.
            await MigrationQueuePlayback.WaitIfPausedAsync(ct).ConfigureAwait(false);
            await _queueReports.RecordProgressAsync(queuedVm.Id, "Destination preboot",
                "Checking imported disks and VM configuration before boot.", ct).ConfigureAwait(false);
            stage = "DestinationStartContext";
            await _queueReports.RecordDestinationStartContextAsync(queuedVm,
                cutoverOptions.AttemptId, cutoverOptions.VerifiedProxmoxNode,
                NativeMigrationMetadata.ReadVmConfiguration(connectedProxmoxSftp, queuedVm.VmId.Value), ct)
                .ConfigureAwait(false);
            stage = "DestinationPreBoot";
            await NativeQcow2PreBootGuard.RequireReadyAsync(
                queuedVm, cutoverOptions, connectedProxmoxSftp,
                connectedProxmoxSsh, authenticatedOntap,
                verifyVmwarePoweredOff, ct).ConfigureAwait(false);
            BareProx.Services.Proxmox.Migration.ProxmoxMigrationRegistration.RequireIdentity(
                connectedProxmoxSsh, queuedVm, ct);
            var legacy = cutoverOptions.LegacyWindowsSataBoot;
            string? dummy = null;
            NativeQcow2ProxmoxVmCreator.ConvertedDisk[]? legacyDisks = null;
            async Task RequireLegacyOwnerAsync(CancellationToken token)
            {
                var owner = cutoverOptions.RequireDestinationOwner ??
                    throw new InvalidOperationException("Legacy Windows boot requires an active destination owner.");
                await owner(token).ConfigureAwait(false);
                await verifyVmwarePoweredOff(token).ConfigureAwait(false);
                BareProx.Services.Proxmox.Migration.ProxmoxMigrationRegistration.RequireIdentity(
                    connectedProxmoxSsh, queuedVm, token);
            }
            async Task RequireBootIdentityAsync(CancellationToken token)
            {
                await verifyVmwarePoweredOff(token).ConfigureAwait(false);
                BareProx.Services.Proxmox.Migration.ProxmoxMigrationRegistration.RequireIdentity(
                    connectedProxmoxSsh, queuedVm, token);
            }
            if (legacy)
            {
                legacyDisks = converted.Select(d => d.DestinationDisk ??
                    throw new InvalidDataException("Legacy Windows destination disk receipt is missing.")).ToArray();
                dummy = await NativeLegacyWindowsBootHandoff.PrepareAsync(connectedProxmoxSsh,
                    queuedVm.VmId.Value, cutoverOptions.VerifiedProxmoxNode, legacyDisks,
                    RequireLegacyOwnerAsync, (step, message, token) => _queueReports.RecordProgressAsync(queuedVm.Id, step, message, token), ct)
                    .ConfigureAwait(false);
            }
            // All converted files and the stopped Proxmox configuration have passed
            // the final pre-boot guard. Release ONLY disk-work capacity; guest
            // QGA/OS/network verification and the original attempt lease continue.
            if (cutoverOptions.OnDisksReady is not null)
                await cutoverOptions.OnDisksReady(ct).ConfigureAwait(false);
            var requireGuestAgent = await _queueReports.ShouldRequireGuestAgentAsync(queuedVm.Id, ct).ConfigureAwait(false);
            stage = "DestinationGuestAgent";
            await _queueReports.RecordProgressAsync(queuedVm.Id, "Destination booting",
                requireGuestAgent ? "Starting the Proxmox VM and waiting for QEMU Guest Agent."
                    : "Starting the Proxmox VM; QEMU Guest Agent installation was not selected.", ct).ConfigureAwait(false);
            var boot = await _boot.StartAndVerifyAsync(connectedProxmoxSsh,
                queuedVm.VmId.Value, legacy ? RequireLegacyOwnerAsync : RequireBootIdentityAsync,
                guestAgentStartupTimeout, ct,
                async token =>
                {
                    await PauseVerificationAsync(queuedVm.Id, "QEMU Guest Agent", token)
                        .ConfigureAwait(false);
                    await verifyVmwarePoweredOff(token).ConfigureAwait(false);
                }, requireGuestAgent: requireGuestAgent).ConfigureAwait(false);
            await _queueReports.RecordProgressAsync(queuedVm.Id,
                requireGuestAgent ? "Destination agent verified" : "Destination running",
                requireGuestAgent ? "Proxmox VM started and QEMU Guest Agent responded."
                    : "Proxmox confirmed the VM is running; Windows guest health was not checked.", ct).ConfigureAwait(false);
            NativeLegacyWindowsBootSwitch? legacySwitch = null;
            if (legacy)
            {
                stage = "LegacyWindowsScsiBoot";
                var handoff = await NativeLegacyWindowsBootHandoff.CompleteAsync(connectedProxmoxSsh,
                    queuedVm.VmId.Value, cutoverOptions.VerifiedProxmoxNode, legacyDisks!, dummy,
                    _boot, guestAgentStartupTimeout, RequireLegacyOwnerAsync,
                    (step, message, token) => _queueReports.RecordProgressAsync(queuedVm.Id, step, message, token), ct)
                    .ConfigureAwait(false);
                boot = handoff.Boot;
                legacySwitch = handoff.Switch;
            }
            stage = "PostBootSourcePowerGuard";
            // Detect, but never automatically resolve, a dangerous dual-boot
            // situation. The VMware source must remain off even after QGA works.
            await verifyVmwarePoweredOff(ct).ConfigureAwait(false);
            await _queueReports.RecordProgressAsync(queuedVm.Id, "Destination source guard",
                "Confirming VMware source remains powered off after destination boot.", ct).ConfigureAwait(false);
            stage = "DestinationBootReporting";
            await _queueReports.RecordDestinationBootVerifiedAsync(
                queuedVm.Id, boot, ct).ConfigureAwait(false);
            return new Completed(converted, boot, LegacyWindowsBoot: legacySwitch);
        }
        catch (Exception error)
        {
            await TryReportFailureAsync(queuedVm.Id, stage, error)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task PauseVerificationAsync(int queueId, string step, CancellationToken ct)
    {
        await _queueReports.RecordProgressAsync(queueId, "Verification timeout",
            step + " timed out. This VM is paused; use Resume on its queue row.", ct, warning: true)
            .ConfigureAwait(false);
        await NativeVerificationTimeoutPause.WaitAsync(queueId, step, ct)
            .ConfigureAwait(false);
        await _queueReports.RecordProgressAsync(queueId, "Verification resumed",
            step + " resumed on its original migration attempt.", ct, warning: true)
            .ConfigureAwait(false);
    }

    private async Task TryReportFailureAsync(int queueItemId, string stage,
        Exception error)
    {
        try
        {
            await _queueReports.RecordFailureAsync(queueItemId, stage,
                error, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception reportingError)
        {
            // A secondary database/logging outage must not hide the original
            // cutover, QGA or source power-state failure.
            _logger.LogError(reportingError,
                "Unable to record native failure stage {Stage} for queue {QueueId}",
                stage, queueItemId);
        }
    }
}


