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
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using BareProx.Services;
using BareProx.Services.Migration;
using BareProx.Services.Proxmox.Migration;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Orchestration for an exclusively reserved native Windows or Linux queue
/// item. The shared automated dispatcher owns admission and serialization;
/// this service never starts an independent competing queue worker.
/// The saved cluster feature switch, immutable queued route, independently
/// verified source/destination identities and active safety guards remain
/// mandatory. No compile-time activation gate exists.
/// </summary>
public sealed class NativeQcow2ExclusiveNativeWorkflow
{
    // Runtime eligibility is controlled by per-cluster feature selection and
    // the persisted per-VM route, not a compile-time validation switch.

    public sealed record Common(
        int QueueId,
        Guid AttemptId,
        int ConfiguredOntapControllerId,
        string ExactVcenterVmId,
        string ExpectedSourceBiosUuid,
        IReadOnlyList<string> IndependentlyVerifiedSourceMacs,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> ExpectedTargetNics,
        NativeQcow2CutoverService.Options NativeOptions,
        TimeSpan GuestAgentStartupTimeout,
        TimeSpan NetworkVerificationTimeout);

    public sealed record Windows(
        Common Source,
        HttpClientHandler SignedTransferHandler,
        string GuestUsername,
        string GuestPassword,
        string TrustedWebRootPath,
        string IndependentlyVerifiedWindowsRelease,
        IReadOnlyList<VmxNicDto> VerifiedSourceVmxNics,
        TimeSpan GuestPrepTimeout,
        TimeSpan VmwareShutdownTimeout,
        bool AllowUntrustedCertificate = false);

    public sealed record Linux(
        Common Source,
        NativeQcow2LinuxGuestPreparationService.Request GuestPreparation,
        string ShutdownGuestUsername,
        string ShutdownGuestPassword,
        TimeSpan VmwareShutdownTimeout,
        HttpClientHandler SignedTransferHandler,
        string TrustedWebRootPath,
        bool AllowUntrustedCertificate = false);

    private readonly DbContext _db;
    private readonly ApplicationDbContext _infrastructure;
    private readonly IMigrationQueueRunner _manualQueue;
    private readonly NativeQcow2ExclusiveQueueRecoveryInspector _recovery;
    private readonly NativeQcow2DatabaseRunLeaseService _databaseRunLease;
    private readonly NativeQcow2AuthenticatedVcenterSessionFactory _authenticatedVcenterSessions;
    private readonly NativeQcow2QueuedSourceEvidenceService _queuedSourceEvidence;
    private readonly NativeQcow2QueuedTargetEvidenceService _queuedTargetEvidence;
    private readonly NativeQcow2QueuedGuestCredentialService _queuedGuestCredentials;
    private readonly NativeQcow2QueuedMountEvidenceService _queuedMountEvidence;
    private readonly NativeQcow2ExclusiveQueueReservationService _reservation;
    private readonly NativeQcow2ExclusivePreShutdownGuard _preflight;
    private readonly NativeQcow2GuestOsAttestationService _guestOsAttestation;
    private readonly IProxmoxMigration _proxmox;
    private readonly NativeQcow2VmwareHardwareAttestationService _hardwareAttestation;
    private readonly IStorageSnapshotCoordinator _safetySnapshot;
    private readonly Microsoft.Extensions.Configuration.IConfiguration _configuration;
    private readonly NativeQcow2WindowsGuestStagingService _winStage;
    private readonly NativeQcow2WindowsNativeCheckpointService _winCheckpoint;
    private readonly NativeQcow2AutomationHandoffService _winHandoff;
    private readonly NativeQcow2LinuxPreparationCoordinator _linuxPrep;
    private readonly NativeQcow2LinuxGracefulShutdownService _linuxShutdown;
    private readonly NativeQcow2LinuxAutomationHandoffService _linuxHandoff;
    private readonly NativeRawCutoverCoordinator _diskBackends;

    public NativeQcow2ExclusiveNativeWorkflow(
        MigrationStoreDbContext store,
        ApplicationDbContext infrastructure,
        IMigrationQueueRunner manualQueue,
        NativeQcow2ExclusiveQueueRecoveryInspector recovery,
        NativeQcow2DatabaseRunLeaseService databaseRunLease,
        NativeQcow2AuthenticatedVcenterSessionFactory authenticatedVcenterSessions,
        NativeQcow2QueuedSourceEvidenceService queuedSourceEvidence,
        NativeQcow2QueuedTargetEvidenceService queuedTargetEvidence,
        NativeQcow2QueuedGuestCredentialService queuedGuestCredentials,
        NativeQcow2QueuedMountEvidenceService queuedMountEvidence,
        NativeQcow2ExclusiveQueueReservationService reservation,
        NativeQcow2ExclusivePreShutdownGuard preflight,
        NativeQcow2GuestOsAttestationService guestOsAttestation,
        IProxmoxMigration proxmox,
        NativeQcow2VmwareHardwareAttestationService hardwareAttestation,
        IStorageSnapshotCoordinator safetySnapshot,
        Microsoft.Extensions.Configuration.IConfiguration configuration,
        NativeQcow2WindowsGuestStagingService winStage,
        NativeQcow2WindowsNativeCheckpointService winCheckpoint,
        NativeQcow2AutomationHandoffService winHandoff,
        NativeQcow2LinuxPreparationCoordinator linuxPrep,
        NativeQcow2LinuxGracefulShutdownService linuxShutdown,
        NativeQcow2LinuxAutomationHandoffService linuxHandoff,
        NativeRawCutoverCoordinator diskBackends)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _infrastructure = infrastructure ?? throw new ArgumentNullException(nameof(infrastructure));
        _manualQueue = manualQueue ?? throw new ArgumentNullException(nameof(manualQueue));
        _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
        _databaseRunLease = databaseRunLease ??
            throw new ArgumentNullException(nameof(databaseRunLease));
        _authenticatedVcenterSessions = authenticatedVcenterSessions ??
            throw new ArgumentNullException(nameof(authenticatedVcenterSessions));
        _queuedSourceEvidence = queuedSourceEvidence ??
            throw new ArgumentNullException(nameof(queuedSourceEvidence));
        _queuedTargetEvidence = queuedTargetEvidence ??
            throw new ArgumentNullException(nameof(queuedTargetEvidence));
        _queuedGuestCredentials = queuedGuestCredentials ??
            throw new ArgumentNullException(nameof(queuedGuestCredentials));
        _queuedMountEvidence = queuedMountEvidence ??
            throw new ArgumentNullException(nameof(queuedMountEvidence));
        _reservation = reservation ?? throw new ArgumentNullException(nameof(reservation));
        _preflight = preflight ?? throw new ArgumentNullException(nameof(preflight));
        _guestOsAttestation = guestOsAttestation ??
            throw new ArgumentNullException(nameof(guestOsAttestation));
        _proxmox = proxmox ?? throw new ArgumentNullException(nameof(proxmox));
        _hardwareAttestation = hardwareAttestation ??
            throw new ArgumentNullException(nameof(hardwareAttestation));
        _safetySnapshot = safetySnapshot ?? throw new ArgumentNullException(nameof(safetySnapshot));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _winStage = winStage ?? throw new ArgumentNullException(nameof(winStage));
        _winCheckpoint = winCheckpoint ?? throw new ArgumentNullException(nameof(winCheckpoint));
        _winHandoff = winHandoff ?? throw new ArgumentNullException(nameof(winHandoff));
        _linuxPrep = linuxPrep ?? throw new ArgumentNullException(nameof(linuxPrep));
        _linuxShutdown = linuxShutdown ?? throw new ArgumentNullException(nameof(linuxShutdown));
        _diskBackends = diskBackends ?? throw new ArgumentNullException(nameof(diskBackends));
        _linuxHandoff = linuxHandoff ?? throw new ArgumentNullException(nameof(linuxHandoff));
    }

    public async Task<NativeQcow2MigrationExecutionFlow.Completed> ExecuteWindowsAsync(
        Windows inputs, CancellationToken ct,
        NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch = null,
        Func<CancellationToken, Task>? enterCutover = null,
        Func<NativeSharedSnapshotProvider?>? sharedSnapshotForCutover = null,
        Func<CancellationToken, Task>? onDisksReady = null,
        Func<CancellationToken, Task>? waitForSharedWave = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var s = inputs.Source;
        if (inheritedBatch is null)
            _ = await RequireWaveProviderForBatchAsync(s.QueueId, inheritedBatch, sharedSnapshotForCutover, ct);
        var selection = await RequireNativeAdmissionAsync(s,
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows, ct)
            .ConfigureAwait(false);
        // This lease covers live OS/hardware evidence, durable reservation,
        // guest staging, one-way source shutdown and clone/QGA proof.
        // The active legacy controller cannot also start in this process.
        using var nativeRun = await AcquireVerifiedExclusiveRunAsync(
            s.QueueId, s.AttemptId, inheritedBatch, enterCutover is not null, ct).ConfigureAwait(false);
        // A persisted singleton lease protects the eventual native route
        // from a second BareProx instance, once every route uses it.
        // On ANY failure leave the row owned for manual reconciliation:
        // VMware Guest Operations or an ONTAP clone may still be running.
        if (!s.NativeOptions.VerifyWindowsFirstBoot ||
            s.NativeOptions.VerifyLinuxBoot ||
            inputs.GuestPrepTimeout < TimeSpan.FromMinutes(2) ||
            inputs.VmwareShutdownTimeout < TimeSpan.FromMinutes(2))
            throw new InvalidDataException("Windows native boot and bounded GuestPrep/shutdown timeouts are required.");
        // Resolve the live source on the same authenticated session used
        // for Guest Operations, before creating the attempt recovery lease.
        await using var liveVcenter = await _authenticatedVcenterSessions.OpenAsync(ct)
            .ConfigureAwait(false);
        var liveSource = await RequireQueuedLiveEvidenceAsync(
            s, selection, ct, maximumFallbackBytesPerDisk: 0, authenticatedSession: liveVcenter)
            .ConfigureAwait(false);
        var queuedGuest = await _queuedGuestCredentials.ReadAsync(s.QueueId, ct)
            .ConfigureAwait(false);
        NativeQcow2QueuedGuestCredentialService.RequireMatchingCaller(
            queuedGuest, inputs.GuestUsername, inputs.GuestPassword);
        var authenticatedVcenter = liveVcenter.Client;
        var observedOs = await VerifyGuestOsAsync(
            s, liveVcenter,
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows,
            queuedGuest.Username, queuedGuest.Password, ct).ConfigureAwait(false);
        // Keep credential and Windows build verification ahead of the
        // non-expiring attempt lease, while the workflow is still read-only.
        var dbLease = await AcquireAttemptLeaseAsync(
            "NativeWindows", s, inheritedBatch, ct).ConfigureAwait(false);
        var queuedSource = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == s.QueueId, ct).ConfigureAwait(false);

        // Only the actual guest-side Windows build selects driver payloads.
        // Source NIC ordering comes from the independently scanned VMX.
        var windowsRelease = observedOs.VerifiedRelease;
        var driverSet = observedOs.Reused ? queuedSource.GuestResolvedDriverSet :
            NativeQcow2WindowsPayloadManifestBuilder.ResolveDriverSet(windowsRelease);
        var legacySataBoot = observedOs.Reused ? queuedSource.GuestResolvedLegacySata == true :
            windowsRelease == "Windows Server 2012 R2";
        var selectedOperations = await GuestPrepPlanStore.ReadWindowsSelectionAsync(_db, queuedSource, ct)
            .ConfigureAwait(false);
        GuestQueueVerificationReceipt.ValidateLegacySata(windowsRelease, selectedOperations, queuedSource.DisksJson);
        var vmxNics = liveSource.SourceVmxNicsInOrder;
        if (vmxNics.Length != s.IndependentlyVerifiedSourceMacs.Count ||
            Enumerable.Range(0, vmxNics.Length)
                .Any(i => NormalizeMac(vmxNics[i].Mac) !=
                    NormalizeMac(s.IndependentlyVerifiedSourceMacs[i])))
            throw new InvalidDataException(
                "Native Windows source NIC order changed since VMware source evidence was read.");
        var hardware = await _hardwareAttestation.VerifyAsync(
            s.QueueId, authenticatedVcenter,
            s.ExactVcenterVmId, s.ExpectedSourceBiosUuid,
            s.IndependentlyVerifiedSourceMacs, ct).ConfigureAwait(false);

        var route = NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows;
        await ReserveAsync(s, selection, route,
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows,
            hardware, ct, inheritedBatch).ConfigureAwait(false);
        await RecordSourceOsAsync(s, observedOs, route, ct).ConfigureAwait(false);
        // Best-effort flush, not a VSS/application-consistent snapshot;
        // no writes are frozen or VMware snapshots created.
        await PreserveInitialSafetySnapshotAsync(s, selection, ct, async token =>
        {
            await RequireSafeAsync(s, selection, authenticatedVcenter, route, token, inheritedBatch);
            await RecheckCloneEligibilityAsync(s, token);
            await TryFlushBeforeFirstSnapshotAsync(s, authenticatedVcenter,
                queuedGuest.Username, queuedGuest.Password, windows: true, ct: token);
        }).ConfigureAwait(false);

        // The staging owner can only upload new guest files. Its receipts
        // bind byte-exact GuestPrep/driver installers and the per-VM MAC map.
        var staged = await _winStage.StageAndRecordAsync(
            s.QueueId, s.AttemptId, authenticatedVcenter,
            inputs.SignedTransferHandler, s.ExactVcenterVmId,
            s.ExpectedSourceBiosUuid, queuedGuest.Username,
            queuedGuest.Password, inputs.TrustedWebRootPath,
            windowsRelease,
            vmxNics, ct, inputs.AllowUntrustedCertificate, driverSet).ConfigureAwait(false);

        var guestRequest = new NativeQcow2WindowsGuestPrepProcessService.Request(
            s.ExactVcenterVmId, s.ExpectedSourceBiosUuid,
            queuedGuest.Username, queuedGuest.Password,
            inputs.GuestPrepTimeout, staged.GuestSha256Manifest,
            selectedOperations, DeferVirtio: legacySataBoot);
        // D4: journal the exact original attempt BEFORE invoking the
        // source-modifying bundled guest helper. A missing/uncertain outcome
        // must never authorize another automatic guest process.
        await NativeGuestPrepBundleCheckpointJournal.StartAsync(
            _db, s.QueueId, s.AttemptId, GuestPrepPhase.BeforeShutdown, ct)
            .ConfigureAwait(false);
        var preparation = await _winCheckpoint.PrepareAsync(
            s.QueueId, s.AttemptId, authenticatedVcenter,
            guestRequest, s.ExpectedTargetNics, inputs.SignedTransferHandler,
            ct, inputs.AllowUntrustedCertificate).ConfigureAwait(false);
        var dhcpSourceMacs = (preparation.DhcpIpv4SourceMacs ?? Array.Empty<string>())
            .Select(NormalizeMac).ToHashSet(StringComparer.Ordinal);
        // The live source VMX order and the saved source-to-target MAC mapping
        // were verified before staging the first-boot network configuration.
        var expectedNics = s.ExpectedTargetNics.Select((nic, index) =>
            dhcpSourceMacs.Contains(NormalizeMac(vmxNics[index].Mac))
                ? nic with { SkipIpVerification = true }
                : nic).ToArray();
        await NativeGuestPrepBundleCheckpointJournal.VerifyAsync(
            _db, s.QueueId, s.AttemptId, GuestPrepPhase.BeforeShutdown, ct)
            .ConfigureAwait(false);
        // GuestPrep already checks SCSI and guest software installation.
        // Record both outcomes from the original structured report.
        if (!legacySataBoot)
            await NativeWindowsVirtioScsiEvidence.RecordGuestPrepResultAsync(
                _db, s.QueueId, s.AttemptId, ct).ConfigureAwait(false);

        // GuestPrep is complete. Parallel execution must acquire its own
        // durable cutover slot BEFORE any source shutdown begins.
        if (enterCutover is not null)
        {
            await enterCutover(ct).ConfigureAwait(false);
            await RequireParallelCutoverAsync(s, inheritedBatch, ct).ConfigureAwait(false);
        }

        // The shared ONTAP cohort may still be forming while this VM
        // initiates its ONE-WAY guest shutdown. The provider is acquired
        // only after independent source-off verification below. It remains
        // mandatory before any disk conversion or shared snapshot POST.
        // The Windows final GuestPrep stage has one-way state semantics:
        // shutdown claim is persisted BEFORE VMware Tools uninstall and
        // shutdown can begin. No automatic retry after a lost reply.
        var shutdown = guestRequest with { Timeout = inputs.VmwareShutdownTimeout };
        // Validate the original persisted initial outcomes again at shutdown;
        // GuestPrep-reported and historical independent receipts stay distinct.
        if (!legacySataBoot)
            await NativeWindowsVirtioScsiEvidence.RequireVerifiedAsync(
                _db, s.QueueId, s.AttemptId, ct).ConfigureAwait(false);
        await NativeGuestPrepBundleCheckpointJournal.StartAsync(
            _db, s.QueueId, s.AttemptId, GuestPrepPhase.FinalCutover, ct)
            .ConfigureAwait(false);
        await _winCheckpoint.BeginShutdownAndReserveAsync(
            s.QueueId, s.AttemptId, authenticatedVcenter,
            shutdown, async token =>
            {
                await RequireParallelCutoverAsync(s, inheritedBatch, token).ConfigureAwait(false);
                _ = await RequireSafeAsync(s, selection, authenticatedVcenter, route,
                    token, inheritedBatch).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        // BeginShutdownAndReserveAsync returns only after independently
        // verifying the exact original VMware VM is powered OFF.
        await NativeGuestPrepBundleCheckpointJournal.VerifyAsync(
            _db, s.QueueId, s.AttemptId, GuestPrepPhase.FinalCutover, ct)
            .ConfigureAwait(false);
        await AwaitSharedWaveAfterShutdownAsync(
            s.QueueId, inheritedBatch, waitForSharedWave, ct).ConfigureAwait(false);
        var sharedWindows = await RequireWaveProviderForBatchAsync(
            s.QueueId, inheritedBatch, sharedSnapshotForCutover, ct).ConfigureAwait(false);

        // ONTAP cloning is the only disk-data transfer mode. Reject any
        // non-cloneable physical ranges before GuestPrep or source shutdown.
        var boundedWindowsOptions = s.NativeOptions with
        {
            MaximumFallbackBytesPerDisk = 0,
            SharedSnapshotProvider = sharedWindows,
            OnDisksReady = onDisksReady,
            LegacyWindowsSataBoot = legacySataBoot
        };
        var complete = await _winHandoff.ExecuteVerifiedWindowsHandoffAsync(
            s.QueueId, boundedWindowsOptions, s.ConfiguredOntapControllerId,
            s.ExactVcenterVmId, s.ExpectedSourceBiosUuid,
            expectedNics, s.GuestAgentStartupTimeout,
            s.NetworkVerificationTimeout, ct, inheritedBatch).ConfigureAwait(false);
        // Verified Done is not permission to transfer the global batch
        // owner if this exact VM claim or stop barrier was lost.
        if (inheritedBatch is not null)
            await NativeMigrationAttemptClaimService.RequireRunningBatchAttemptAsync(
                _db, s.QueueId, s.AttemptId, s.ExpectedSourceBiosUuid,
                s.NativeOptions.AbsoluteVmxPathOnProxmox, "NativeWindows",
                inheritedBatch, CancellationToken.None).ConfigureAwait(false);
        // Only release after the entire handoff has completed, including
        // durable journal and guest proof. NEVER release from catch/finally.
        await CompleteAttemptLeaseAsync(
            "NativeWindows", s.QueueId, s.AttemptId, dbLease,
            inheritedBatch).ConfigureAwait(false);
        return complete with { SourceVcenterVmId = s.ExactVcenterVmId,
            SourceBiosUuid = s.ExpectedSourceBiosUuid, AttemptId = s.AttemptId,
            ExpectedNics = expectedNics, SourceDatastoreRoot = s.NativeOptions.SourceDatastoreRoot };
    }

    public async Task<NativeQcow2MigrationExecutionFlow.Completed> ExecuteLinuxAsync(
        Linux inputs, CancellationToken ct,
        NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch = null,
        Func<CancellationToken, Task>? enterCutover = null,
        Func<NativeSharedSnapshotProvider?>? sharedSnapshotForCutover = null,
        Func<CancellationToken, Task>? onDisksReady = null,
        Func<CancellationToken, Task>? waitForSharedWave = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var s = inputs.Source;
        if (inheritedBatch is null)
            _ = await RequireWaveProviderForBatchAsync(s.QueueId, inheritedBatch, sharedSnapshotForCutover, ct);
        var selection = await RequireNativeAdmissionAsync(s,
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux, ct)
            .ConfigureAwait(false);
        using var nativeRun = await AcquireVerifiedExclusiveRunAsync(
            s.QueueId, s.AttemptId, inheritedBatch, enterCutover is not null, ct).ConfigureAwait(false);
        if (!s.NativeOptions.VerifyLinuxBoot ||
            s.NativeOptions.VerifyWindowsFirstBoot ||
            inputs.GuestPreparation is null ||
            inputs.VmwareShutdownTimeout < TimeSpan.FromMinutes(2) ||
            inputs.GuestPreparation.ExactVcenterVmId != s.ExactVcenterVmId ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(
                inputs.GuestPreparation.ExpectedSourceBiosUuid) !=
                NativeVmwarePowerGuard.NormalizeBiosUuid(s.ExpectedSourceBiosUuid))
            throw new InvalidDataException("Linux native boot, guest identity and bounded shutdown are required.");
        await using var liveVcenter = await _authenticatedVcenterSessions.OpenAsync(ct)
            .ConfigureAwait(false);
        await RequireQueuedLiveEvidenceAsync(
            s, selection, ct, maximumFallbackBytesPerDisk: 0, authenticatedSession: liveVcenter)
            .ConfigureAwait(false);
        var queuedGuest = await _queuedGuestCredentials.ReadAsync(s.QueueId, ct)
            .ConfigureAwait(false);
        if (!NativeLinuxGuestSudoPolicy.IsValidUsername(queuedGuest.Username))
            throw new InvalidDataException(
                "Native Linux Guest Operations require a valid queued Linux account.");
        NativeQcow2QueuedGuestCredentialService.RequireMatchingCaller(
            queuedGuest, inputs.GuestPreparation.GuestUsername,
            inputs.GuestPreparation.GuestPassword);
        NativeQcow2QueuedGuestCredentialService.RequireMatchingCaller(
            queuedGuest, inputs.ShutdownGuestUsername, inputs.ShutdownGuestPassword);
        var queuedGuestPrep = inputs.GuestPreparation with {
            GuestUsername = queuedGuest.Username,
            GuestPassword = queuedGuest.Password,
            // The VMware source and Proxmox destination NICs may have
            // DIFFERENT MACs. The original VMX order is independently
            // attested before reservation, so preserve each pair.
            ExpectedSourceNics = s.IndependentlyVerifiedSourceMacs.Select(
                mac => new NativeQcow2LinuxGuestPreparationService.ExpectedNic(mac)).ToArray(),
            ExpectedDestinationNics = s.ExpectedTargetNics.Select(
                nic => new NativeQcow2LinuxGuestPreparationService.ExpectedNic(nic.MacAddress)).ToArray()
        };
        var authenticatedVcenter = liveVcenter.Client;

        var sourceOs = await VerifyGuestOsAsync(
            s, liveVcenter,
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux,
            queuedGuest.Username, queuedGuest.Password, ct).ConfigureAwait(false);
        // The independently attested Linux release selects the exact offline QGA
        // package bundle; never trust a guest name or the destination OS hint.
        var linuxQueue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == s.QueueId, ct).ConfigureAwait(false);
        var linuxBundle = await NativeLinuxOfflineBundleTransfer.RequireAvailableAsync(
            inputs.TrustedWebRootPath, sourceOs.VerifiedRelease, ct).ConfigureAwait(false);
        if (sourceOs.Reused && linuxQueue.GuestResolvedLinuxBundle != linuxBundle)
            throw new InvalidDataException("Saved Linux bundle no longer matches the verified source release.");
        queuedGuestPrep = queuedGuestPrep with
        {
            TrustedWebRootPath = inputs.TrustedWebRootPath,
            VerifiedLinuxRelease = sourceOs.VerifiedRelease,
            ResolvedLinuxBundle = sourceOs.Reused ? linuxQueue.GuestResolvedLinuxBundle : linuxBundle,
            SignedTransferHandler = inputs.SignedTransferHandler,
            AllowUntrustedCertificate = inputs.AllowUntrustedCertificate
        };
        // Both fresh and reused evidence must prove elevation for the exact
        // queued account. Only a reused receipt supplies the cached mode to
        // GuestPrep; its actual script still checks root, and shutdown still
        // checks its own permission immediately before the one-way request.
        if (!GuestQueueVerificationReceipt.ValidLinuxPrivileges(queuedGuest.Username, sourceOs.Privileges))
            throw new InvalidDataException(
                "Native Linux Guest Operations require verified root-shell and shutdown privileges for the queued account.");

        queuedGuestPrep = queuedGuestPrep with
        {
            KnownElevationMode = sourceOs.Reused
                ? sourceOs.Privileges!.Mode switch
                {
                    "Root" => NativeLinuxGuestSudoPolicy.ElevationMode.Root,
                    "Sudo" => NativeLinuxGuestSudoPolicy.ElevationMode.PasswordlessSudo,
                    "SudoPassword" => NativeLinuxGuestSudoPolicy.ElevationMode.PasswordSudo,
                    _ => throw new InvalidDataException("Unknown verified Linux elevation mode.")
                }
                : null
        };

        int minimumCpuTier = GuestQueueVerificationReceipt.MinimumCpuTier(sourceOs.VerifiedRelease);
        if (minimumCpuTier > 0)
        {
            var cpuType = await _db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.Id == s.QueueId)
                .Select(x => x.CpuType).SingleAsync(ct).ConfigureAwait(false);
            int selectedTier = MigrationCapabilityInventory.CpuTier(cpuType);
            var cpu = await _proxmox.GetClusterCpuRecommendationAsync(
                s.NativeOptions.VerifiedProxmoxNode, selection.ClusterId, ct).ConfigureAwait(false);
            if (!cpu.Verified || selectedTier < minimumCpuTier ||
                selectedTier > MigrationCapabilityInventory.CpuTier(cpu.CpuType))
                throw new InvalidOperationException($"{sourceOs.VerifiedRelease} requires a selected x86-64-v{minimumCpuTier} or newer CPU " +
                    "supported by the destination cluster. " + cpu.Note);
        }

        var dbLease = await AcquireAttemptLeaseAsync(
            "NativeLinux", s, inheritedBatch, ct).ConfigureAwait(false);

        var hardware = await _hardwareAttestation.VerifyAsync(
            s.QueueId, authenticatedVcenter,
            s.ExactVcenterVmId, s.ExpectedSourceBiosUuid,
            s.IndependentlyVerifiedSourceMacs, ct).ConfigureAwait(false);

        var route = NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux;
        await ReserveAsync(s, selection, route,
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux,
            hardware, ct, inheritedBatch).ConfigureAwait(false);
        await RecordSourceOsAsync(s, sourceOs, route, ct).ConfigureAwait(false);
        // Best-effort flush, not a VSS/application-consistent snapshot;
        // no writes are frozen or VMware snapshots created.
        await PreserveInitialSafetySnapshotAsync(s, selection, ct, async token =>
        {
            await RequireSafeAsync(s, selection, authenticatedVcenter, route, token, inheritedBatch);
            await RecheckCloneEligibilityAsync(s, token);
            await TryFlushBeforeFirstSnapshotAsync(s, authenticatedVcenter,
                queuedGuest.Username, queuedGuest.Password, windows: false, ct: token);
        }).ConfigureAwait(false);

        await NativeGuestPrepBundleCheckpointJournal.StartAsync(
            _db, s.QueueId, s.AttemptId, GuestPrepPhase.BeforeShutdown, ct)
            .ConfigureAwait(false);
        await _linuxPrep.PrepareAndRecordAsync(
            s.QueueId, s.AttemptId,
            authenticatedVcenter,
            queuedGuestPrep, s.ExpectedTargetNics, ct)
            .ConfigureAwait(false);
        await NativeGuestPrepBundleCheckpointJournal.VerifyAsync(
            _db, s.QueueId, s.AttemptId, GuestPrepPhase.BeforeShutdown, ct)
            .ConfigureAwait(false);

        if (enterCutover is not null)
            await enterCutover(ct).ConfigureAwait(false);

        // The shutdown callback verifies the durable cutover slot and
        // reruns the live preflight after any wait for capacity.

        // Linux also launches its OWN guest systemd shutdown immediately
        // after verified preparation and exact per-VM cutover reservation.
        // The shared snapshot provider is not needed until POWERED_OFF.
        await NativeGuestPrepBundleCheckpointJournal.StartAsync(
            _db, s.QueueId, s.AttemptId, GuestPrepPhase.FinalCutover, ct)
            .ConfigureAwait(false);
        await _linuxShutdown.RequestShutdownAndReserveAsync(
            s.QueueId, s.AttemptId, authenticatedVcenter,
            s.ExactVcenterVmId, s.ExpectedSourceBiosUuid,
            queuedGuest.Username, queuedGuest.Password,
            inputs.VmwareShutdownTimeout,
            async token =>
            {
                await RequireParallelCutoverAsync(s, inheritedBatch, token).ConfigureAwait(false);
                _ = await RequireSafeAsync(
                    s, selection, authenticatedVcenter, route, token, inheritedBatch)
                    .ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        // Linux shutdown coordinator returns after independent vCenter
        // POWERED_OFF verification and protected handoff reservation.
        await NativeGuestPrepBundleCheckpointJournal.VerifyAsync(
            _db, s.QueueId, s.AttemptId, GuestPrepPhase.FinalCutover, ct)
            .ConfigureAwait(false);
        await AwaitSharedWaveAfterShutdownAsync(
            s.QueueId, inheritedBatch, waitForSharedWave, ct).ConfigureAwait(false);
        var sharedLinux = await RequireWaveProviderForBatchAsync(
            s.QueueId, inheritedBatch, sharedSnapshotForCutover, ct).ConfigureAwait(false);

        var complete = await _linuxHandoff.ExecuteVerifiedLinuxHandoffAsync(
            s.QueueId, s.NativeOptions with
            {
                SharedSnapshotProvider = sharedLinux,
                OnDisksReady = onDisksReady
            }, s.ConfiguredOntapControllerId,
            s.ExactVcenterVmId, s.ExpectedSourceBiosUuid,
            s.ExpectedTargetNics, s.GuestAgentStartupTimeout,
            s.NetworkVerificationTimeout, ct, inheritedBatch).ConfigureAwait(false);
        if (inheritedBatch is not null)
            await NativeMigrationAttemptClaimService.RequireRunningBatchAttemptAsync(
                _db, s.QueueId, s.AttemptId, s.ExpectedSourceBiosUuid,
                s.NativeOptions.AbsoluteVmxPathOnProxmox, "NativeLinux",
                inheritedBatch, CancellationToken.None).ConfigureAwait(false);
        await CompleteAttemptLeaseAsync(
            "NativeLinux", s.QueueId, s.AttemptId, dbLease,
            inheritedBatch).ConfigureAwait(false);
        return complete with { SourceVcenterVmId = s.ExactVcenterVmId,
            SourceBiosUuid = s.ExpectedSourceBiosUuid, AttemptId = s.AttemptId,
            ExpectedNics = s.ExpectedTargetNics, SourceDatastoreRoot = s.NativeOptions.SourceDatastoreRoot };
    }

    /// <summary>
    /// Verify both sides from the configured DB and authenticated
    /// VMware/ONTAP inventory rather than trusting a caller's native
    /// Common record. This is read-only. After durable reservation the
    /// existing pre-shutdown and post-shutdown checks independently repeat
    /// source/target verification at each irreversible boundary.
    /// </summary>
    private async Task<NativeQcow2QueuedSourceEvidenceService.Evidence> RequireQueuedLiveEvidenceAsync(
        Common common, MigrationSelection selected, CancellationToken ct,
        long maximumFallbackBytesPerDisk,
        NativeQcow2AuthenticatedVcenterSessionFactory.Session? authenticatedSession = null)
    {
        var source = await _queuedSourceEvidence.ObserveAsync(
            common.QueueId, ct, authenticatedSession).ConfigureAwait(false);
        var target = await _queuedTargetEvidence.VerifyAsync(
            common.QueueId, ct).ConfigureAwait(false);
        var mount = await _queuedMountEvidence.VerifyAsync(
            common.QueueId, common.AttemptId, ct,
            maximumFallbackBytesPerDisk).ConfigureAwait(false);
        var backendQueue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == common.QueueId, ct).ConfigureAwait(false);
        if (backendQueue.OutputDiskModeAtQueue == 3)
            await _diskBackends.PreflightAsync(backendQueue, ct).ConfigureAwait(false);
        var opts = common.NativeOptions;
        if (source.QueueId != common.QueueId ||
            target.QueueId != common.QueueId ||
            source.MigrationSelectionId != selected.Id ||
            target.MigrationSelectionId != selected.Id ||
            source.Vmid != target.Vmid ||
            source.ExactVcenterVmId != common.ExactVcenterVmId ||
            source.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(
                common.ExpectedSourceBiosUuid) ||
            !string.Equals(source.VmxPath, opts.AbsoluteVmxPathOnProxmox,
                StringComparison.Ordinal) ||
            target.ClusterId != selected.ClusterId ||
            target.ProxmoxHostId != selected.ProxmoxHostId ||
            target.SelectedVolumeId != selected.SelectedNetappVolumeId ||
            target.OntapControllerId != common.ConfiguredOntapControllerId ||
            target.OntapVolumeUuid != opts.ExpectedOntapVolumeUuid ||
            mount.QueueId != common.QueueId ||
            mount.AttemptId != common.AttemptId ||
            mount.VolumeUuid != target.OntapVolumeUuid ||
            !string.Equals(mount.ActualProxmoxNode,
                opts.VerifiedProxmoxNode, StringComparison.Ordinal) ||
            !string.Equals(mount.SourceDatastoreRoot,
                opts.SourceDatastoreRoot, StringComparison.Ordinal) ||
            !string.Equals(target.ConfiguredProxmoxNode,
                opts.VerifiedProxmoxNode, StringComparison.Ordinal) ||
            !Guid.TryParse(opts.OntapClusterIdentity, out var clusterIdentity) ||
            clusterIdentity != target.OntapClusterUuid ||
            source.SourceMacsInVmxOrder.Length !=
                common.IndependentlyVerifiedSourceMacs.Count ||
            source.DestinationNicsInVmxOrder.Length !=
                common.ExpectedTargetNics.Count ||
            source.ActiveVmdkPaths.Length == 0)
            throw new InvalidDataException(
                "Native queue source, live ONTAP cluster/volume or Proxmox destination differs from the original requested route.");

        for (int i = 0; i < source.SourceMacsInVmxOrder.Length; i++)
        {
            if (NormalizeMac(source.SourceMacsInVmxOrder[i]) !=
                    NormalizeMac(common.IndependentlyVerifiedSourceMacs[i]) ||
                NormalizeMac(source.DestinationNicsInVmxOrder[i].MacAddress) !=
                    NormalizeMac(common.ExpectedTargetNics[i].MacAddress))
                throw new InvalidDataException(
                    "Native queue NIC ordering or VMware source-to-target MAC mapping changed.");
        }
        // The expected destination IP may be an operator-verified value,
        // but the MAC comes strictly from the saved queue. QGA verifies
        // any specified IP alongside the MAC after first Proxmox boot.
        return source;
    }

    private async Task RecordSourceOsAsync(
        Common common, NativeQcow2GuestOsAttestationService.Receipt source,
        NativeQcow2RouteSelectionPolicy.PlannedRoute route,
        CancellationToken ct)
    {
        if (route is not (
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux or
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows))
            throw new InvalidDataException("Only native Windows/Linux may record an OS receipt.");
        var claim = await _reservation.RequireReservationAsync(
            common.QueueId, common.AttemptId, route, ct)
            .ConfigureAwait(false);
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == common.QueueId, ct).ConfigureAwait(false);
        var requiredStatus = route == NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux
            ? NativeQcow2ExclusiveQueueReservationService.NativeLinuxPreparing
            : NativeQcow2ExclusiveQueueReservationService.NativeWindowsPreparing;
        if (queue.Status != requiredStatus ||
            claim.Vmid != queue.VmId ||
            source.ExactVcenterVmId != common.ExactVcenterVmId ||
            source.SourceBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid) ||
            source.GuestProcessId <= 0 ||
            source.VerifiedAtUtc > DateTimeOffset.UtcNow ||
            DateTimeOffset.UtcNow - source.VerifiedAtUtc >= (source.Reused
                ? GuestVerificationStore.GuestVerificationValidity : TimeSpan.FromMinutes(15)))
            throw new InvalidDataException(
                "Source OS proof does not belong to this exclusive native attempt.");
        var receipt = new NativeQcow2SourceOsContinuityGuard.Receipt(
            queue.Id, common.AttemptId, source.ExactVcenterVmId,
            source.SourceBiosUuid, source.VerifiedRelease,
            source.GuestProcessId, source.VerifiedAtUtc);
        await using var tx = await _db.Database.BeginTransactionAsync(ct)
            .ConfigureAwait(false);
        if (await _db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(x => x.ItemId == queue.Id &&
                    x.Step == NativeQcow2SourceOsContinuityGuard.ReceiptStep, ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "Source OS evidence already recorded; do not reissue.");
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queue.Id, ServerName = queue.Name, Utc = DateTime.UtcNow,
            Step = NativeQcow2SourceOsContinuityGuard.ReceiptStep,
            Level = "Info",
            Message = "Independent VMware guest-side OS release verified for this native attempt.",
            DataJson = JsonSerializer.Serialize(receipt)
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Standalone native jobs atomically INSERT their singleton run lease.
    /// A batch-owned job atomically transfers its preexisting lease to the
    /// same OS/attempt-specific owner the connected cutover service checks.
    /// The batch token is NEVER deleted or replaced between VMs.
    /// </summary>
    private async Task<NativeQcow2DatabaseRunLeaseService.Lease>
        AcquireAttemptLeaseAsync(string mode, Common common,
            NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch,
            CancellationToken ct)
    {
        var attempt = common.AttemptId;
        var owner = NativeOwner(attempt);
        if (inheritedBatch is null)
            return await _databaseRunLease.AcquireAsync(mode, owner, ct)
                .ConfigureAwait(false);
        // Before transferring the singleton from NativeBatch to the
        // current native OS, require the exact per-VM Reserved claim and
        // immutable pending queue identity under that original batch.
        // A stale/removed claim must fail while the owner is still Batch,
        // rather than strand an OS lease before route reservation.
        await NativeMigrationAttemptClaimService.RequireReservedBatchAttemptAsync(
            _db, common.QueueId, attempt, common.ExpectedSourceBiosUuid,
            common.NativeOptions.AbsoluteVmxPathOnProxmox,
            inheritedBatch, ct).ConfigureAwait(false);
        if (await NativeParallelOwnership.IsAdmittedAsync(_db, common.QueueId, inheritedBatch, ct))
        {
            await NativeParallelOwnership.RequireBatchAsync(_db, inheritedBatch, ct);
            return new NativeQcow2DatabaseRunLeaseService.Lease(
                inheritedBatch.Token, mode, owner, inheritedBatch.AcquiredUtc);
        }
        if (inheritedBatch.Token == Guid.Empty ||
            inheritedBatch.Mode != "NativeBatch" ||
            string.IsNullOrWhiteSpace(inheritedBatch.Owner) ||
            !await _databaseRunLease.TransferOwnedAsync(
                inheritedBatch.Token, "NativeBatch", inheritedBatch.Owner,
                mode, owner, ct,
                nativeQueueId: common.QueueId,
                nativeAttemptId: common.AttemptId).ConfigureAwait(false))
            throw new InvalidOperationException(
                "Native batch cannot atomically transfer its exact database owner to this guest.");

        var actual = await _databaseRunLease.ReadAsync(ct).ConfigureAwait(false);
        if (actual is null || actual.Token != inheritedBatch.Token ||
            actual.Mode != mode || actual.Owner != owner)
            throw new InvalidOperationException(
                "Native attempt lease transfer could not be independently verified.");
        return actual;
    }

    private async Task CompleteAttemptLeaseAsync(
        string mode, int queueId, Guid attempt,
        NativeQcow2DatabaseRunLeaseService.Lease completed,
        NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch)
    {
        if (inheritedBatch is null)
        {
            if (!await _databaseRunLease.ReleaseOwnedAsync(
                    completed.Token, CancellationToken.None).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "Verified native cutover cannot release its exact owned migration lease.");
            return;
        }

        if (await NativeParallelOwnership.IsAdmittedAsync(
                _db, queueId, inheritedBatch, CancellationToken.None))
        {
            // The parallel runner owns retirement AFTER RunOneAsync, all input
            // sessions and its per-VM service scope have actually unwound.
            return;
        }

        // Only after complete first-boot/QGA/network proof and the durable
        // Done record may this batch advance to its NEXT VM.
        if (completed.Token != inheritedBatch.Token ||
            !await _databaseRunLease.TransferOwnedAsync(
                completed.Token, mode, NativeOwner(attempt),
                "NativeBatch", inheritedBatch.Owner,
                CancellationToken.None,
                nativeQueueId: queueId,
                nativeAttemptId: attempt).ConfigureAwait(false))
            throw new InvalidOperationException(
                "Native cutover is Done but its exact batch owner cannot be restored; manual reconciliation required.");
        var state = await _databaseRunLease.ReadAsync(
            CancellationToken.None).ConfigureAwait(false);
        if (state is null || state.Token != inheritedBatch.Token ||
            state.Mode != "NativeBatch" || state.Owner != inheritedBatch.Owner)
            throw new InvalidOperationException(
                "Verified native cutover cannot confirm restored batch ownership.");
    }

    private static string NativeOwner(Guid attempt)
    {
        if (attempt == Guid.Empty)
            throw new ArgumentException("Unique native attempt required.");
        var machine = Environment.MachineName;
        if (machine.Length > 64) machine = machine[..64];
        return machine + ":" + Environment.ProcessId + ":" +
            attempt.ToString("N");
    }

    private async Task<IDisposable> AcquireVerifiedExclusiveRunAsync(
        int queueId, Guid attempt, NativeQcow2DatabaseRunLeaseService.Lease? batch, bool hasCutoverBoundary, CancellationToken ct)
    {
        bool parallel = batch is not null &&
            await NativeParallelOwnership.IsAdmittedAsync(_db, queueId, batch, ct);
        if (parallel && !hasCutoverBoundary)
            throw new InvalidOperationException("Parallel native execution requires its explicit durable cutover boundary.");
        // The standalone run or enclosing parallel batch holds the native
        // process gate until all accepted workers have actually exited. Unlike a status, it cannot be inferred from
        // stale queue logs and prevents Clear/legacy/manual execution.
        IDisposable lease;
        if (parallel)
        {
            if (!MigrationQueueControlGate.NativeRunning || batch is null)
                throw new InvalidOperationException("Parallel native batch has no local lifetime owner.");
            lease = new ParallelVmLifetime();
        }
        else
            lease = await MigrationQueueControlGate.AcquireNativeRunAsync(_manualQueue, ct).ConfigureAwait(false);
        try
        {
            if (batch is not null)
            {
                var pending = await _db.Set<MigrationQueueItem>().AsNoTracking()
                    .SingleAsync(x => x.Id == queueId, ct);
                await NativeMigrationAttemptClaimService.RequireReservedBatchAttemptAsync(
                    _db, queueId, attempt, pending.Uuid!, pending.VmxPath!, batch, ct);
                if (!await _db.Set<MigrationQueueLog>().AnyAsync(x => x.ItemId == queueId &&
                        x.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep, ct) &&
                    (_db is not MigrationDbContext ||
                     !await _db.Set<MigrationNativeCutoverLease>().AnyAsync(x => x.QueueItemId == queueId, ct)))
                    return lease; // Our exact new Reserved claim is not an old interrupted route.
                throw new InvalidOperationException("Native VM already crossed a route/cutover boundary; no replay is permitted.");
            }
            // A prior attempted native route can never be silently
            // reissued on the same queue row. The recovery inspector
            // is read-only and treats incomplete attempts as manual work.
            var inspection = await _recovery.InspectAsync(queueId, ct)
                .ConfigureAwait(false);
            if (inspection.State !=
                NativeQcow2ExclusiveQueueRecoveryInspector.Classification.NoNativeRoute ||
                inspection.RequiresManualReview)
                throw new InvalidOperationException(
                    "Native queue contains prior/ambiguous dispatch evidence and cannot be restarted automatically.");
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private sealed class ParallelVmLifetime : IDisposable
    {
        public void Dispose() { } // The enclosing batch owns the local run gate.
    }

    private async Task<MigrationSelection> RequireNativeAdmissionAsync(
        Common common,
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily guestFamily,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(common);
        ArgumentNullException.ThrowIfNull(common.NativeOptions);
        if (common.AttemptId == Guid.Empty ||
            common.NativeOptions.AttemptId != common.AttemptId ||
            common.ConfiguredOntapControllerId <= 0 ||
            !common.NativeOptions.UseNativeCloneOperationalProof ||
            common.NativeOptions.MaximumFallbackBytesPerDisk != 0 ||
            common.GuestAgentStartupTimeout <= TimeSpan.Zero ||
            common.NetworkVerificationTimeout <= TimeSpan.Zero ||
            common.IndependentlyVerifiedSourceMacs is null ||
            common.IndependentlyVerifiedSourceMacs.Count is < 1 or > 32 ||
            common.ExpectedTargetNics is null ||
            common.ExpectedTargetNics.Count != common.IndependentlyVerifiedSourceMacs.Count ||
            guestFamily is not (NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows or
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux))
            throw new InvalidDataException(
                "Native-only guest proof, source hardware evidence, destination identity and timeouts are required.");

        var q = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == common.QueueId, ct).ConfigureAwait(false);
        if (q.MigrationSelectionIdAtQueue is not > 0)
            throw new InvalidOperationException(
                "Native queue lacks a persistent destination-selection reference.");
        var selected = await _db.Set<MigrationSelection>().AsNoTracking()
            .SingleOrDefaultAsync(x =>
                x.Id == q.MigrationSelectionIdAtQueue.Value, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "Native queue's original migration settings no longer exist.");
        if (!q.NativeQcow2SelectedAtQueue)
            throw new InvalidOperationException(
                "The native route was not selected on this VM's immutable queued disk-method snapshot.");

        // A caller-supplied controller ID/volume UUID may not redirect
        // the cutover to a different ONTAP system. Use the saved queued
        // migration selection as the authority, not the request.
        if (q.SelectedNetappVolumeIdAtQueue != selected.SelectedNetappVolumeId ||
            selected.SelectedNetappVolumeId is not > 0 ||
            q.ClusterIdAtQueue != selected.ClusterId ||
            q.ProxmoxHostIdAtQueue != selected.ProxmoxHostId ||
            q.StorageIdentifierAtQueue != selected.StorageIdentifier ||
            !string.Equals(q.VmxPath, common.NativeOptions.AbsoluteVmxPathOnProxmox,
                StringComparison.Ordinal))
            throw new InvalidDataException(
                "Native queue source VMX, Proxmox destination or ONTAP source volume differs from its original selection.");

        var volume = await _infrastructure.SelectedNetappVolumes.AsNoTracking()
            .SingleOrDefaultAsync(v =>
                v.Id == selected.SelectedNetappVolumeId.Value, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "Native cutover's queued ONTAP volume is no longer configured.");
        if (volume.Disabled == true ||
            volume.NetappControllerId != common.ConfiguredOntapControllerId ||
            !Guid.TryParse(volume.Uuid, out var savedVolumeUuid) ||
            savedVolumeUuid == Guid.Empty ||
            savedVolumeUuid != common.NativeOptions.ExpectedOntapVolumeUuid)
            throw new InvalidDataException(
                "Native cutover controller/volume UUID mismatches the enabled ONTAP volume selected at queue time.");

        return selected;
    }

    private async Task<NativeQcow2GuestOsAttestationService.Receipt>
        VerifyGuestOsAsync(
            Common common, NativeQcow2AuthenticatedVcenterSessionFactory.Session liveVcenter,
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily family,
            string username, string password, CancellationToken ct)
    {
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == common.QueueId, ct).ConfigureAwait(false);
        var authenticatedVcenter = liveVcenter.Client;
        var reused = await GuestQueueVerificationReceipt.TryReuseAsync(item, _configuration,
            authenticatedVcenter, liveVcenter.SettingsFingerprint, common.ExactVcenterVmId,
            common.ExpectedSourceBiosUuid, family, username, password, ct).ConfigureAwait(false);
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = "GuestVerification", Level = "Info",
            Message = GuestQueueVerificationReceipt.Describe(reused)
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (reused is not null) return reused;

        // Obtain evidence in this workflow from the actual VMware guest.
        // A caller may supply credentials and expected OS family but cannot
        // substitute an invented PID/receipt or friendly VMX OS label.
        var receipt = await _guestOsAttestation.VerifyAsync(
            authenticatedVcenter,
            new NativeQcow2GuestOsAttestationService.Request(
                common.ExactVcenterVmId, common.ExpectedSourceBiosUuid,
                family, username, password, TimeSpan.FromMinutes(5)),
            ct).ConfigureAwait(false);
        if (receipt.Family != family ||
            receipt.ExactVcenterVmId != common.ExactVcenterVmId ||
            receipt.SourceBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(
                common.ExpectedSourceBiosUuid) ||
            receipt.GuestProcessId <= 0 ||
            receipt.VerifiedAtUtc < DateTimeOffset.UtcNow.AddMinutes(-1) ||
            receipt.VerifiedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Fresh live VMware Guest Operations OS attestation could not be bound to source.");

        if (!string.IsNullOrWhiteSpace(item.GuestVerifiedRelease) && item.GuestVerifiedRelease != receipt.VerifiedRelease)
        {
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog { ItemId = item.Id, ServerName = item.Name,
                Utc = DateTime.UtcNow, Step = "GuestVerification", Level = "Info",
                Message = $"Verified guest release changed from {item.GuestVerifiedRelease} to {receipt.VerifiedRelease}; resolving release-dependent choices again." });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        return receipt;
    }

    private async Task ReserveAsync(
        Common common, MigrationSelection selection,
        NativeQcow2RouteSelectionPolicy.PlannedRoute expectedRoute,
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily family,
        NativeQcow2VmwareHardwareAttestationService.Evidence hardware,
        CancellationToken ct,
        NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        if (hardware.QueueId != common.QueueId ||
            hardware.VcenterVmId != common.ExactVcenterVmId ||
            hardware.SourceBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(
                common.ExpectedSourceBiosUuid) ||
            hardware.ActiveBackingFilenames.Length == 0 ||
            hardware.SourceMacs.Length != common.IndependentlyVerifiedSourceMacs.Count ||
            hardware.VerifiedAtUtc < DateTimeOffset.UtcNow.AddMinutes(-2) ||
            hardware.VerifiedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Native route requires fresh independently observed vCenter NIC/disk hardware evidence.");

        // Construct VerifiedInput here after live VMware OS and hardware
        // checks, NOT from caller-controlled verification booleans.
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == common.QueueId, ct).ConfigureAwait(false);
        var proven = new NativeQcow2ExclusiveQueueReservationService.VerifiedInput(
            family,
            GuestFamilyIndependentlyVerified: true,
            VmwareIdentityVerified: true,
            SourceHardwareInventoryVerified: true,
            SourceNetworkMappingVerified: true,
            PerVmUseNative: item.NativeQcow2SelectedAtQueue);
        var claim = await _reservation.ReserveAsync(common.QueueId,
            common.AttemptId,
            // The operator's VM-wide disk method is already frozen in the
            // queue. Superseded cluster opt-in/default flags must never
            // override that saved selection during execution.
            new NativeQcow2RouteSelectionPolicy.GlobalPolicy(
                FeatureEnabled: true, UseNativeByDefault: false),
            proven, ct, inheritedBatch).ConfigureAwait(false);
        if (claim.Route != expectedRoute ||
            claim.AttemptId != common.AttemptId ||
            claim.Vmid < 100)
            throw new InvalidDataException(
                "Exclusive native route ownership differs from the requested OS family.");
    }

    private async Task<NativeQcow2ExclusivePreShutdownGuard.Evidence>
        RequireSafeAsync(
            Common s, MigrationSelection pinned, HttpClient vcenter,
            NativeQcow2RouteSelectionPolicy.PlannedRoute route,
            CancellationToken ct,
            NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch)
    {
        await MigrationQueuePlayback.WaitIfPausedAsync(ct).ConfigureAwait(false);
        // The same exact VM/lease/stop proof is checked by the downstream
        // cutover handoffs. A batch claimant cannot proceed on a queue status
        // or singleton lease alone, even when source metadata still matches.
        if (inheritedBatch is not null)
        {
            var mode = route switch
            {
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows => "NativeWindows",
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux => "NativeLinux",
                _ => throw new InvalidOperationException(
                    "Only a native OS route may retain a Running claim.")
            };
            await NativeMigrationAttemptClaimService.RequireRunningBatchAttemptAsync(
                _db, s.QueueId, s.AttemptId, s.ExpectedSourceBiosUuid,
                s.NativeOptions.AbsoluteVmxPathOnProxmox, mode,
                inheritedBatch, ct).ConfigureAwait(false);
        }

        var observed = await _preflight.AssertSafeAsync(
            s.QueueId, s.AttemptId, route, vcenter,
            s.ExactVcenterVmId, s.ExpectedSourceBiosUuid,
            s.IndependentlyVerifiedSourceMacs,
            s.ExpectedTargetNics, ct).ConfigureAwait(false);
        // A previously selected cluster, host, datastore and ONTAP volume
        // may not be swapped while a source is being prepared for shutdown.
        if (observed.MigrationSelectionId != pinned.Id ||
            observed.ClusterId != pinned.ClusterId ||
            observed.ProxmoxHostId != pinned.ProxmoxHostId ||
            observed.StorageIdentifier != (pinned.StorageIdentifier ?? "") ||
            observed.SelectedNetappVolumeId != pinned.SelectedNetappVolumeId ||
            !string.Equals(observed.ProxmoxNode,
                s.NativeOptions.VerifiedProxmoxNode,
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Native source/target selection changed since exclusive dispatch; shutdown and cutover blocked.");
        return observed;
    }

    private async Task RequireParallelCutoverAsync(Common common,
        NativeQcow2DatabaseRunLeaseService.Lease? batch, CancellationToken ct)
    {
        if (batch is null || !await NativeParallelOwnership.IsAdmittedAsync(_db, common.QueueId, batch, ct)) return;
        string mode = common.NativeOptions.VerifyWindowsFirstBoot ? "NativeWindows" : "NativeLinux";
        if (!await NativeParallelOwnership.OwnsAsync(_db, common.QueueId, common.AttemptId,
                batch.Token, mode, NativeParallelOwnership.Owner(common.AttemptId), ct))
            throw new InvalidOperationException("Native source shutdown requires its exact durable cutover slot.");
    }

    /// <summary>
    /// The source has ALREADY completed its exclusive one-way guest shutdown
    /// and independent vCenter POWERED_OFF verification. Wait only for the
    /// original prepared cohort's shared ONTAP planner. This waiting point
    /// never authorizes another shutdown, clone or snapshot POST.
    /// </summary>
    private async Task AwaitSharedWaveAfterShutdownAsync(
        int queueId, NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch,
        Func<CancellationToken, Task>? waitForSharedWave, CancellationToken ct)
    {
        if (inheritedBatch is null) return;
        // Format 0 reuses the original VMDKs. It has no shared clone
        // snapshot and must never wait for a snapshot roster. The same
        // source-off and one-way shutdown receipts remain mandatory.
        var outputMode = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => x.Id == queueId)
            .Select(x => x.OutputDiskModeAtQueue).SingleAsync(ct)
            .ConfigureAwait(false);
        if (outputMode == 0) return;
        if (outputMode is not (2 or 3))
            throw new InvalidDataException(
                "Unsupported native disk mode at post-shutdown wave admission.");
        if (waitForSharedWave is null)
            throw new InvalidOperationException(
                "Native batch has no post-shutdown shared-wave admission callback.");
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, Utc = DateTime.UtcNow,
            Step = "NativeWaveSnapshotAdmissionWaiting", Level = "Info",
            Message = "VM shut down and independently verified powered off. " +
                      "Waiting for shared wave membership before ONTAP snapshot."
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        await waitForSharedWave(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Native batch QCOW2/RAW conversion must use the planned shared ONTAP
    /// cutover source. A missing provider may never silently create a
    /// separate per-VM cutover snapshot after source shutdown.
    /// This also applies to standalone clone routes. Mode 0 references existing
    /// VMDKs and does not require a clone snapshot.
    /// </summary>
    private async Task<NativeSharedSnapshotProvider?> RequireWaveProviderForBatchAsync(
        int queueId, NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch,
        Func<NativeSharedSnapshotProvider?>? providerFactory, CancellationToken ct)
    {
        var provider = providerFactory?.Invoke();
        var mode = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => x.Id == queueId)
            .Select(x => x.OutputDiskModeAtQueue).SingleAsync(ct).ConfigureAwait(false);
        if (mode is 2 or 3 && provider is null)
            throw new InvalidOperationException(
                "QCOW2/RAW conversion requires the common ONTAP wave snapshot. Per-VM cutover snapshots are retired.");
        return provider;
    }

    private static string NormalizeMac(string? input)
    {
        var mac = (input ?? "").Trim().Replace(":", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        if (mac.Length != 12 || !mac.All(Uri.IsHexDigit))
            throw new InvalidDataException("VMware source MAC identity is invalid.");
        return mac;
    }

    private async Task TryFlushBeforeFirstSnapshotAsync(
        Common source, HttpClient vcenter,
        string username, string password, bool windows, CancellationToken ct)
    {
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = source.QueueId, Utc = DateTime.UtcNow,
            Step = "NativeSafetyGuestFlushStarting", Level = "Info",
            Message = "Requesting guest filesystem cache flush before the first ONTAP safety snapshot."
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        var result = await NativeGuestPreSnapshotFlush.TryFlushAsync(
            vcenter, source.ExactVcenterVmId, username, password, windows, ct)
            .ConfigureAwait(false);
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = source.QueueId, Utc = DateTime.UtcNow,
            Step = "NativeSafetyGuestFlush",
            Level = result.Confirmed ? "Info" : "Warning",
            Message = result.Confirmed
                ? "Guest filesystem cache flush confirmed. " + result.Detail +
                    " No VSS/application-consistency guarantee."
                : "Guest filesystem cache flush unconfirmed: " + result.Detail +
                    " Retaining normal crash-consistent ONTAP safety snapshot."
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task RecheckCloneEligibilityAsync(Common common, CancellationToken ct)
    {
        // Repeat metadata/extent validation after ONTAP waiting. The target
        // service accepts an active Preparing state only under this exact
        // original native owner; ordinary admission still requires Pending.
        var mount = await _queuedMountEvidence.VerifyAsync(common.QueueId, common.AttemptId, ct,
            maximumFallbackBytesPerDisk: 0, recheckOriginalPreparingAttempt: true);
        if (mount.AttemptId != common.AttemptId || mount.VolumeUuid != common.NativeOptions.ExpectedOntapVolumeUuid ||
            mount.ActualProxmoxNode != common.NativeOptions.VerifiedProxmoxNode ||
            mount.SourceDatastoreRoot != common.NativeOptions.SourceDatastoreRoot)
            throw new InvalidOperationException("Clone eligibility no longer matches the original source/target mapping.");
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(q => q.Id == common.QueueId, ct);
        if (queue.OutputDiskModeAtQueue == 3) await _diskBackends.PreflightAsync(queue, ct);
    }

    private async Task PreserveInitialSafetySnapshotAsync(
        Common common, MigrationSelection selection, CancellationToken ct,
        Func<CancellationToken, Task> snapshotBoundary)
    {
        var snapshots = _safetySnapshot as StorageSnapshotCoordinator ??
            throw new InvalidOperationException("Migration snapshot boundary coordinator unavailable.");
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == common.QueueId, ct).ConfigureAwait(false);
        if (queue.VmId is not >= 100)
            throw new InvalidDataException("No valid per-VM snapshot identity.");
        if (selection.SelectedNetappVolumeId.HasValue)
        {
            await snapshots.EnsureSnapshotsByVolumeIdsAsync(
                new[] { selection.SelectedNetappVolumeId.Value }, ct,
                queue.VmId.Value, snapshotBoundary).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(selection.StorageIdentifier))
        {
            await snapshots.EnsureSnapshotsAsync(
                new[] { selection.StorageIdentifier }, ct,
                queue.VmId.Value, snapshotBoundary).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException(
                "Native safety snapshot requires an explicitly selected ONTAP volume or datastore.");
        }
    }
}

