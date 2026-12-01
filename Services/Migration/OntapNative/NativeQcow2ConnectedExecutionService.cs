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
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using BareProx.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Opt-in composition root for native post-shutdown migration. Reuses the
/// selected BareProx Proxmox host and NetApp controller credentials.
/// This service is NOT selected by the existing automated queue executor.
/// </summary>
public sealed class NativeQcow2ConnectedExecutionService
{
    private readonly DbContext _db;
    private readonly ApplicationDbContext _infrastructure;
    private readonly IEncryptionService _encryption;
    private readonly NativeOntapControllerSessionFactory _ontap;
    private readonly NativeQcow2MigrationExecutionFlow _flow;
    private readonly NativeAlternativeDiskExecutionService _alternativeDisks;
    private readonly NativeQcow2WindowsFirstBootVerifier _windowsFirstBoot;
    private readonly NativeQcow2LinuxGuestVerifier _linuxFirstBoot;
    private readonly NativeQcow2ExclusiveQueueReservationService _reservation;
    private readonly NativeQcow2QueueReportService _reports;
    private readonly NativeVmwarePowerGuard _powerGuard;
    private readonly ILogger<NativeQcow2ConnectedExecutionService> _logger;

    public NativeQcow2ConnectedExecutionService(
        MigrationStoreDbContext store,
        ApplicationDbContext infrastructure,
        IEncryptionService encryption,
        NativeOntapControllerSessionFactory ontap,
        NativeQcow2MigrationExecutionFlow flow,
        NativeAlternativeDiskExecutionService alternativeDisks,
        NativeQcow2WindowsFirstBootVerifier windowsFirstBoot,
        NativeQcow2LinuxGuestVerifier linuxFirstBoot,
        NativeQcow2ExclusiveQueueReservationService reservation,
        NativeQcow2QueueReportService reports,
        NativeVmwarePowerGuard powerGuard,
        ILogger<NativeQcow2ConnectedExecutionService> logger)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _infrastructure = infrastructure ?? throw new ArgumentNullException(nameof(infrastructure));
        _encryption = encryption ?? throw new ArgumentNullException(nameof(encryption));
        _ontap = ontap ?? throw new ArgumentNullException(nameof(ontap));
        _flow = flow ?? throw new ArgumentNullException(nameof(flow));
        _alternativeDisks = alternativeDisks ?? throw new ArgumentNullException(nameof(alternativeDisks));
        _windowsFirstBoot = windowsFirstBoot ?? throw new ArgumentNullException(nameof(windowsFirstBoot));
        _linuxFirstBoot = linuxFirstBoot ?? throw new ArgumentNullException(nameof(linuxFirstBoot));
        _reservation = reservation ?? throw new ArgumentNullException(nameof(reservation));
        _reports = reports ?? throw new ArgumentNullException(nameof(reports));
        _powerGuard = powerGuard ?? throw new ArgumentNullException(nameof(powerGuard));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Explicit clone-only fast path: no bulk SFTP equivalence scan.
    /// The pipeline instead requires its full native operational coverage
    /// receipt, zero fallback, stable VMware chain, successful ONTAP clone
    /// jobs, validated QCOW2 and a retained verified recovery snapshot.
    /// This opt-in is NOT connected to the default automated queue.
    /// </summary>
    public Task<NativeQcow2MigrationExecutionFlow.Completed>
        ExecuteCloneOnlyOperationalAsync(
            MigrationQueueItem queuedVm,
            NativeQcow2CutoverService.Options options,
            int configuredOntapControllerId,
            string exactVcenterVmId,
            string expectedSourceBiosUuid,
            TimeSpan guestAgentStartupTimeout,
            CancellationToken ct)
    {
        // This legacy adapter has no source-bound destination NIC evidence.
        // A bootable clone must not be marked operationally accepted without
        // comparing the target QGA MAC/IP inventory to the original queue.
        // Keep the signature for source/API compatibility, but fail closed.
        throw new NotSupportedException(
            "Clone-only operational migration requires per-VM network continuity proof. Use ExecuteCloneOnlyOperationalWithNetworkAsync.");
    }

    /// <summary>
    /// Optional guarded network verification can only use expected MAC/IP
    /// identities captured before cutover or supplied explicitly by an
    /// operator. Merely having a QEMU guest agent is not network proof.
    /// </summary>
    public Task<NativeQcow2MigrationExecutionFlow.Completed> ExecuteWithNetworkAsync(
        MigrationQueueItem queuedVm,
        NativeQcow2CutoverService.Options options,
        int configuredOntapControllerId,
        string exactVcenterVmId,
        string expectedSourceBiosUuid,
        Func<int, Stream, CancellationToken, Task> proveDiskEquivalent,
        TimeSpan guestAgentStartupTimeout,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expectedNics,
        TimeSpan networkVerificationTimeout,
        CancellationToken ct,
        NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch = null)
    {
        ArgumentNullException.ThrowIfNull(expectedNics);
        if (expectedNics.Count == 0)
            throw new InvalidOperationException(
                "A native guest network proof requires at least one known expected adapter.");
        return ExecuteAsync(queuedVm, options, configuredOntapControllerId,
            exactVcenterVmId, expectedSourceBiosUuid, proveDiskEquivalent,
            guestAgentStartupTimeout, ct, expectedNics, networkVerificationTimeout,
            inheritedBatch);
    }

    /// <summary>
    /// Clone-only storage proof plus guarded NIC identity verification,
    /// without a full SFTP disk scan. Both acceptance modes are explicit.
    /// </summary>
    public Task<NativeQcow2MigrationExecutionFlow.Completed>
        ExecuteCloneOnlyOperationalWithNetworkAsync(
            MigrationQueueItem queuedVm,
            NativeQcow2CutoverService.Options options,
            int configuredOntapControllerId,
            string exactVcenterVmId,
            string expectedSourceBiosUuid,
            TimeSpan guestAgentStartupTimeout,
            IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expectedNics,
            TimeSpan networkVerificationTimeout,
            CancellationToken ct,
            NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        RequireConnectedOperationalGuestProof(options);
        if (options.MaximumFallbackBytesPerDisk != 0)
            throw new NotSupportedException(
                "Native operational conversion requires ONTAP-only disk-data cloning; SFTP fallback is disabled.");
        return ExecuteWithNetworkAsync(queuedVm,
            options with { UseNativeCloneOperationalProof = true },
            configuredOntapControllerId, exactVcenterVmId,
            expectedSourceBiosUuid,
            (index, stream, token) => Task.CompletedTask,
            guestAgentStartupTimeout, expectedNics, networkVerificationTimeout, ct,
            inheritedBatch);
    }

    /// <summary>
    /// Compare the operator's first-boot MAC/IP verification expectations
    /// with the actual target NICs selected for this queue item. A copied
    /// expectation from another VM must fail before source cutover.
    /// </summary>
    private static void RequireNetworkExpectationsMatchQueuedNics(
        MigrationQueueItem vm,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expectations)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(expectations);
        if (string.IsNullOrWhiteSpace(vm.NicsJson))
            throw new InvalidDataException("Queued target NIC inventory is missing.");
        using var document = JsonDocument.Parse(vm.NicsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array ||
            document.RootElement.GetArrayLength() != expectations.Count)
            throw new InvalidDataException(
                "Network verification expectations do not cover every queued target NIC.");

        static string CanonicalMac(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidDataException("Network verification requires an explicit target MAC.");
            var text = value.Trim().Replace(":", "", StringComparison.Ordinal)
                .Replace("-", "", StringComparison.Ordinal);
            if (text.Length != 12 || !text.All(Uri.IsHexDigit))
                throw new InvalidDataException("Expected or queued target MAC is malformed.");
            return text.ToLowerInvariant();
        }

        var queued = new HashSet<string>(StringComparer.Ordinal);
        foreach (var nic in document.RootElement.EnumerateArray())
        {
            if (nic.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Queued target NIC entry is malformed.");
            string? mac = null;
            foreach (var property in nic.EnumerateObject())
            {
                if (!property.Name.Equals("Mac", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (mac is not null || property.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Ambiguous queued target MAC identity.");
                mac = property.Value.GetString();
            }
            if (!queued.Add(CanonicalMac(mac)))
                throw new InvalidDataException("Duplicate queued target MAC address.");
        }
        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var nic in expectations)
        {
            if (nic is null)
                throw new InvalidDataException("Null expected NIC.");
            if (!expected.Add(CanonicalMac(nic.MacAddress)))
                throw new InvalidDataException("Duplicate expected guest MAC.");
            if (!string.IsNullOrWhiteSpace(nic.RequiredIpAddress) &&
                !IPAddress.TryParse(nic.RequiredIpAddress, out _))
                throw new InvalidDataException("Expected guest IP address is invalid.");
        }
        if (!queued.SetEquals(expected))
            throw new InvalidDataException(
                "Expected guest MAC identities differ from the queued Proxmox adapters.");
    }

    /// <summary>
    /// The connected, fully automated ONTAP-only acceptance path must prove
    /// an actual guest operating system after Proxmox boots. QEMU guest agent
    /// availability alone is NOT enough to declare guest migration complete.
    /// Standalone disk conversion/recovery tools remain separately available.
    /// </summary>
    private async Task PauseVerificationAsync(int queueId, string step, CancellationToken ct)
    {
        await _reports.RecordProgressAsync(queueId, "Verification timeout",
            step + " timed out. This VM is paused; use Resume on its queue row.", ct)
            .ConfigureAwait(false);
        await NativeVerificationTimeoutPause.WaitAsync(queueId, step, ct)
            .ConfigureAwait(false);
        await _reports.RecordProgressAsync(queueId, "Verification resumed",
            step + " resumed on the original migration attempt.", ct)
            .ConfigureAwait(false);
    }

    private async Task<string> RequireOriginalOsAsync(
        MigrationQueueItem queue, NativeQcow2CutoverService.Options options,
        NativeQcow2RouteSelectionPolicy.PlannedRoute route,
        string exactVmId, string expectedBiosUuid, CancellationToken ct)
    {
        await _reservation.RequireReservationAsync(queue.Id, options.AttemptId,
            route, ct)
            .ConfigureAwait(false);
        var rows = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queue.Id &&
                x.Step == NativeQcow2SourceOsContinuityGuard.ReceiptStep &&
                x.Level == "Info")
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => x.DataJson).Take(2).ToListAsync(ct)
            .ConfigureAwait(false);
        if (rows.Count != 1 || string.IsNullOrWhiteSpace(rows[0]))
            throw new InvalidDataException(
                "Unique source OS release attestation is required before destination QGA success.");
        NativeQcow2SourceOsContinuityGuard.Receipt receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<NativeQcow2SourceOsContinuityGuard.Receipt>(
                rows[0]!) ?? throw new InvalidDataException("Source OS attestation is absent.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Source OS attestation is malformed.", ex);
        }
        if (receipt.QueueId != queue.Id ||
            receipt.AttemptId != options.AttemptId ||
            receipt.VcenterVmId != exactVmId ||
            receipt.SourceBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(expectedBiosUuid) ||
            receipt.GuestProcessId <= 0 ||
            receipt.VerifiedAtUtc == default ||
            receipt.VerifiedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Original OS proof belongs to a different VM/attempt.");
        return receipt.VerifiedRelease;
    }

    private static void RequireConnectedOperationalGuestProof(
        NativeQcow2CutoverService.Options options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.VerifyWindowsFirstBoot == options.VerifyLinuxBoot)
            throw new NotSupportedException(
                "The connected clone-only migration requires exactly one OS-specific Windows or Linux first-boot verification mode.");
    }

    public async Task<NativeQcow2MigrationExecutionFlow.Completed> ExecuteAsync(
        MigrationQueueItem queuedVm,
        NativeQcow2CutoverService.Options options,
        int configuredOntapControllerId,
        string exactVcenterVmId,
        string expectedSourceBiosUuid,
        Func<int, Stream, CancellationToken, Task> proveDiskEquivalent,
        TimeSpan guestAgentStartupTimeout,
        CancellationToken ct,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter>? expectedNics = null,
        TimeSpan? networkVerificationTimeout = null,
        NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch = null)
    {
        ArgumentNullException.ThrowIfNull(queuedVm);
        if (expectedNics is not null &&
            (expectedNics.Count == 0 || networkVerificationTimeout is null ||
             networkVerificationTimeout.Value <= TimeSpan.Zero))
            throw new ArgumentException("Network proof requires known adapters and a positive timeout.");
        if (expectedNics is null && networkVerificationTimeout is not null)
            throw new ArgumentException("Network timeout without expected guest adapters is invalid.");
        if (expectedNics is not null)
            RequireNetworkExpectationsMatchQueuedNics(queuedVm, expectedNics);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(proveDiskEquivalent);
        if (options.UseNativeCloneOperationalProof)
        {
            RequireConnectedOperationalGuestProof(options);
            if (expectedNics is null || expectedNics.Count == 0)
                throw new NotSupportedException(
                    "Native clone-only acceptance requires bound destination NIC identities and live post-boot network proof.");
        }
        if (queuedVm.VmId is not > 0 || configuredOntapControllerId <= 0)
            throw new InvalidOperationException("Migration VMID and configured ONTAP controller are required.");

        // The high-level connected service is a potentially destructive
        // native post-shutdown entry point. Do not trust a caller-supplied
        // MigrationQueueItem or claim that merely passing the feature gate
        // authorizes cloning. Both native handoffs must first have durably
        // reserved and claimed their exact attempt.
        var original = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(q => q.Id == queuedVm.Id, ct)
            .ConfigureAwait(false);
        if (original is null ||
            original.Status != "AutomationNativeCutover" ||
            !original.NativeQcow2SelectedAtQueue ||
            original.VmId != queuedVm.VmId ||
            original.Uuid != queuedVm.Uuid ||
            original.VmxPath != queuedVm.VmxPath ||
            original.DisksJson != queuedVm.DisksJson ||
            original.NicsJson != queuedVm.NicsJson ||
            original.NativeQcow2Override != queuedVm.NativeQcow2Override ||
            original.MigrationSelectionIdAtQueue != queuedVm.MigrationSelectionIdAtQueue ||
            original.ClusterIdAtQueue != queuedVm.ClusterIdAtQueue ||
            original.ProxmoxHostIdAtQueue != queuedVm.ProxmoxHostIdAtQueue ||
            original.StorageIdentifierAtQueue != queuedVm.StorageIdentifierAtQueue ||
            original.SelectedNetappVolumeIdAtQueue != queuedVm.SelectedNetappVolumeIdAtQueue ||
            !string.Equals(original.VmxPath, options.AbsoluteVmxPathOnProxmox,
                StringComparison.Ordinal) ||
            options.AttemptId == Guid.Empty)
            throw new InvalidOperationException(
                "Native connected cutover requires an exclusively claimed and unchanged queue attempt.");

        var expectedRoute = options.VerifyWindowsFirstBoot
            ? NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows
            : NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux;
        if (options.VerifyWindowsFirstBoot == options.VerifyLinuxBoot)
            throw new InvalidOperationException(
                "Native cutover requires exactly one OS-specific first-boot proof.");

        await _reservation.RequireReservationAsync(
            original.Id, options.AttemptId, expectedRoute, ct).ConfigureAwait(false);

        // Check the real persistent cross-instance owner, not only the
        // process-local runner flag. Fail if the row is missing, belongs to
        // another OS attempt, or was retained by a different BareProx process.
        var held = await NativeParallelOwnership.ReadOsLeaseAsync(
            _db, original.Id, options.AttemptId, ct).ConfigureAwait(false);
        var machine = Environment.MachineName;
        if (machine.Length > 64) machine = machine[..64];
        var expectedOwner = machine + ":" + Environment.ProcessId + ":" +
            options.AttemptId.ToString("N");
        var expectedMode = options.VerifyWindowsFirstBoot
            ? "NativeWindows" : "NativeLinux";
        if (held is null || held.Token == Guid.Empty ||
            held.Mode != expectedMode ||
            !string.Equals(held.Owner, expectedOwner, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Native connected cutover lacks the exact persistent owner for this OS and attempt.");

        // Re-check after network connection setup as well: a durable stop,
        // unexpected owner handoff or removed/altered native VM claim must
        // prevent a new ONTAP snapshot or destination disk publication.
        // A legacy standalone native execution may have no batch claim;
        // if a batch claim exists, it MUST describe this exact Running VM.
        async Task RequireConnectedOwnerAsync(CancellationToken token)
        {
            await MigrationQueuePlayback.WaitIfPausedAsync(token,
                allowIndividualPause: options.SharedSnapshotProvider is null).ConfigureAwait(false);
            var stopTag = MigrationDistributedStopWatcher.LeaseTag(held.Token);
            var owns = await NativeParallelOwnership.OwnsAsync(_db, original.Id,
                options.AttemptId, held.Token, expectedMode, expectedOwner, token).ConfigureAwait(false);
            if (!owns)
                throw new InvalidOperationException(
                    "Native connected cutover owner changed or an operator stop was requested; no destination mutation is authorized.");

            if (inheritedBatch is not null)
                await NativeMigrationAttemptClaimService.RequireRunningBatchAttemptAsync(
                    _db, original.Id, options.AttemptId,
                    expectedSourceBiosUuid, options.AbsoluteVmxPathOnProxmox,
                    expectedMode, inheritedBatch, token).ConfigureAwait(false);

            var claim = await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.QueueItemId == original.Id, token)
                .ConfigureAwait(false);
            if (claim is not null &&
                (claim.State != "Running" || claim.Token != options.AttemptId ||
                 string.IsNullOrWhiteSpace(claim.Owner) ||
                 claim.TargetVmId != original.VmId ||
                 claim.SourceVmxPath != original.VmxPath ||
                 claim.SourceBiosUuid !=
                     NativeVmwarePowerGuard.NormalizeBiosUuid(original.Uuid)))
                throw new InvalidOperationException(
                    "Native connected cutover lost its exact durable per-VM Running claim; snapshot and disk operations are blocked.");
        }

        await RequireConnectedOwnerAsync(ct).ConfigureAwait(false);

        // A native batch runs under an attempt-specific OS handoff of its
        // retained global lease. Standalone callers can have no batch claim,
        // but a batch caller MUST match the identical durable Running VM
        // claim and the exact original batch token. Do not treat a missing
        // per-VM row as a valid standalone fallback.
        if (inheritedBatch is not null)
        {
            if (held.Token != inheritedBatch.Token)
                throw new InvalidOperationException(
                    "Native connected cutover batch lease differs from its inherited owner.");
            await NativeMigrationAttemptClaimService.RequireRunningBatchAttemptAsync(
                _db, original.Id, options.AttemptId,
                expectedSourceBiosUuid, options.AbsoluteVmxPathOnProxmox,
                expectedMode, inheritedBatch, ct).ConfigureAwait(false);
        }

        // Read the settings once. Never silently choose a different cluster,
        // Proxmox node, NFS storage or ONTAP controller during an attempt.
        if (queuedVm.MigrationSelectionIdAtQueue is not > 0)
            throw new InvalidOperationException(
                "Native migration has no frozen queued destination settings identity.");
        var selected = await _db.Set<MigrationSelection>().AsNoTracking()
            .SingleOrDefaultAsync(x =>
                x.Id == queuedVm.MigrationSelectionIdAtQueue.Value, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "The original queued Proxmox/ONTAP migration settings no longer exist.");
        if (selected.ClusterId != queuedVm.ClusterIdAtQueue ||
            selected.ProxmoxHostId != queuedVm.ProxmoxHostIdAtQueue ||
            selected.StorageIdentifier != queuedVm.StorageIdentifierAtQueue ||
            selected.SelectedNetappVolumeId != queuedVm.SelectedNetappVolumeIdAtQueue)
            throw new InvalidOperationException(
                "Native destination settings changed after the source guest was prepared; cutover blocked.");
        var requireGuestAgent = !options.VerifyWindowsFirstBoot ||
            await _reports.ShouldRequireGuestAgentAsync(queuedVm.Id, ct).ConfigureAwait(false);
        var cluster = await _infrastructure.ProxmoxClusters.AsNoTracking()
            .SingleAsync(x => x.Id == selected.ClusterId, ct).ConfigureAwait(false);
        var host = await _infrastructure.ProxmoxHosts.AsNoTracking()
            .SingleAsync(x => x.Id == selected.ProxmoxHostId, ct).ConfigureAwait(false);
        var address = host.HostAddress;
        var node = string.IsNullOrWhiteSpace(host.Hostname) ? address : host.Hostname;
        if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(node) ||
            !string.Equals(node, options.VerifiedProxmoxNode, StringComparison.Ordinal))
            throw new InvalidOperationException("Selected Proxmox node changed since native preflight.");
        var user = BareProx.Services.ProxmoxSshAccess.Username(cluster);
        if (string.IsNullOrWhiteSpace(user))
            throw new InvalidOperationException("Proxmox SSH username not configured.");
        var password = _encryption.Decrypt(cluster.PasswordHash);

        using var ssh = new BareProx.Services.ProxmoxSshClient(host, cluster, _encryption) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
        using var sftp = new BareProx.Services.ProxmoxSftpClient(host, cluster, _encryption) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
        using var ontap = await _ontap.OpenForQueuedVolumeAsync(
            configuredOntapControllerId, queuedVm, options.ExpectedOntapVolumeUuid, ct)
            .ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        await NativeSshConnect.ConnectAsync(ssh, ct);
        // Keep the exact shared-wave permit available to the failure
        // reporter if a later guest verification step fails. A failure
        // before cutover finishes deliberately has no such permit.
        NativeSharedSnapshotSource? sharedSource = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            await NativeSshConnect.ConnectAsync(sftp, ct);
            await RequireConnectedOwnerAsync(ct).ConfigureAwait(false);
            NativeQcow2MigrationExecutionFlow.Completed completed;
            bool qcow2 = queuedVm.OutputDiskModeAtQueue is null or 2;
            if (options.LegacyWindowsSataBoot)
            {
                if (!options.VerifyWindowsFirstBoot || !requireGuestAgent)
                    throw new InvalidOperationException("Server 2012 R2 requires Windows first-boot and QEMU Guest Agent verification.");
                var sourceRelease = await RequireOriginalOsAsync(queuedVm, options,
                    NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows,
                    exactVcenterVmId, expectedSourceBiosUuid, ct).ConfigureAwait(false);
                if (sourceRelease != "Windows Server 2012 R2")
                    throw new InvalidDataException("The two-boot handoff requires verified Server 2012 R2 source evidence.");
                options = options with { RequireDestinationOwner = RequireConnectedOwnerAsync };
            }
            // Resolve the changed-MAC requirement from the original attempt
            // evidence so both disk backends can defer their initial network poll.
            bool hasLinuxMacChange = options.VerifyLinuxBoot &&
                await NativeLinuxMacDestinationVerifier
                    .HasVerifiedMacChangeAsync(_db, queuedVm, options.AttemptId, ct)
                    .ConfigureAwait(false);
            if (hasLinuxMacChange && (expectedNics is null || expectedNics.Count == 0 ||
                networkVerificationTimeout is null || networkVerificationTimeout.Value <= TimeSpan.Zero))
                throw new InvalidOperationException(
                    "Linux MAC change requires complete pinned guest NIC/IP expectations.");
            if (!qcow2)
            {
                if (!(options.VerifyLinuxBoot && !options.VerifyWindowsFirstBoot ||
                      options.VerifyWindowsFirstBoot && !options.VerifyLinuxBoot && NativeDiskCutoverOwnership.IsWindowsAlternative(queuedVm)) || expectedNics is null ||
                    networkVerificationTimeout is null)
                    throw new NotSupportedException("Alternative native disk methods require Linux preparation and network verification.");
                completed = await _alternativeDisks.ExecuteAsync(queuedVm, options, sftp, ssh, ontap,
                    token => _powerGuard.AssertPoweredOffAsync(exactVcenterVmId, expectedSourceBiosUuid, token),
                    expectedNics, guestAgentStartupTimeout, networkVerificationTimeout.Value, ct,
                    deferNetworkVerification: hasLinuxMacChange).ConfigureAwait(false);
            }
            else if (expectedNics is null || hasLinuxMacChange)
            {
                completed = await _flow.ExecuteVerifiedVcenterCutoverAsync(
                    queuedVm, options, exactVcenterVmId, expectedSourceBiosUuid,
                    sftp, ssh, ontap, proveDiskEquivalent,
                    guestAgentStartupTimeout, ct).ConfigureAwait(false);
            }
            else
            {
                var withNetwork = await _flow.ExecuteVerifiedWithNetworkAsync(
                    queuedVm, options, exactVcenterVmId, expectedSourceBiosUuid,
                    sftp, ssh, ontap, proveDiskEquivalent, expectedNics,
                    guestAgentStartupTimeout, networkVerificationTimeout!.Value, ct)
                    .ConfigureAwait(false);
                completed = withNetwork.Migration;
            }

            if (completed.Boot.AgentResponded != requireGuestAgent)
                throw new InvalidOperationException("Boot evidence differs from the saved guest agent selection.");
            if (qcow2 && options.SharedSnapshotProvider is not null)
            {
                // This read-only revisit returns the SAME immutable wave
                // source authorization used by conversion. It cannot create
                // another ONTAP snapshot or change its member list.
                sharedSource = await options.SharedSnapshotProvider(
                    queuedVm.Id, ontap, token => _powerGuard.AssertPoweredOffAsync(
                        exactVcenterVmId, expectedSourceBiosUuid, token), ct)
                    .ConfigureAwait(false);
                await sharedSource.RequireAuthorizedAsync(ct).ConfigureAwait(false);
                completed = completed with { SharedSnapshotSource = sharedSource };
            }

            try
            {
                await MigrationQueuePlayback.WaitIfPausedAsync(ct).ConfigureAwait(false);
                if (options.VerifyWindowsFirstBoot && requireGuestAgent && !options.LegacyWindowsSataBoot)
                {
                    var timeout = TimeSpan.FromMinutes(Math.Clamp(
                        selected.GuestVerificationTimeoutMinutes, 5, 180));
                    await _reports.RecordProgressAsync(queuedVm.Id, "Windows first boot", "Checking Windows post-migration readiness and cleanup.", ct).ConfigureAwait(false);
                    _logger.LogInformation("Queue {QueueId} VMID {Vmid}: Windows first-boot verification started; timeout {Minutes} minutes.", queuedVm.Id, queuedVm.VmId, timeout.TotalMinutes);
                    var originalWindows = await RequireOriginalOsAsync(
                        queuedVm, options,
                        NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows,
                        exactVcenterVmId, expectedSourceBiosUuid, ct).ConfigureAwait(false);
                    var firstBootTimer = System.Diagnostics.Stopwatch.StartNew();
                    var observed = await NativeGuestCompletionPolicy.ObserveAsync(async () =>
                    {
                        var proof = await _windowsFirstBoot.VerifyAsync(
                            ssh, queuedVm.VmId.Value, timeout, ct,
                            async (state, token) =>
                                await _reports.RecordProgressAsync(
                                    queuedVm.Id, "Windows first boot",
                                    "Waiting for Windows first-boot verification: " + state + ".",
                                    token).ConfigureAwait(false)).ConfigureAwait(false);
                        NativeQcow2SourceOsContinuityGuard.RequireSameWindowsRelease(
                            originalWindows, proof.WindowsBuildNumber);
                        return proof;
                    }, ssh, queuedVm.VmId.Value, "Windows first boot", ct).ConfigureAwait(false);
                    var firstBoot = observed.Result ?? new NativeQcow2WindowsFirstBootVerifier.Result(
                        queuedVm.VmId.Value, firstBootTimer.Elapsed,
                        "BAREPROX_WARNING:postboot-observation-unavailable", "unknown", observed.Warning);
                    await _powerGuard.AssertPoweredOffAsync(
                        exactVcenterVmId, expectedSourceBiosUuid, ct).ConfigureAwait(false);
                    await RequireConnectedOwnerAsync(ct).ConfigureAwait(false);
                    if (firstBoot.Warning is null)
                    {
                        await _reports.RecordWindowsFirstBootVerifiedAsync(
                            queuedVm.Id, options.AttemptId, firstBoot, ct).ConfigureAwait(false);
                        _logger.LogInformation("Queue {QueueId}: Windows first-boot verified; build {Build}, elapsed {Elapsed}.", queuedVm.Id, firstBoot.WindowsBuildNumber, firstBoot.Elapsed);
                    }
                    else
                    {
                        // Guest diagnostics can be incomplete even when the
                        // destination is running, QGA responds and source is off.
                        // Preserve the warning; do not record a false completed
                        // first-boot task or retry a potentially mutating stage.
                        await _reports.RecordWindowsFirstBootWarningAsync(
                            queuedVm.Id, options.AttemptId, firstBoot, ct).ConfigureAwait(false);
                        completed = completed with { FirstBootWarning = NativeGuestCompletionPolicy.Merge(
                            completed.FirstBootWarning, firstBoot.Warning) };
                    }
                }
                if (options.VerifyLinuxBoot)
                {
                    var timeout = TimeSpan.FromMinutes(Math.Clamp(
                        selected.GuestVerificationTimeoutMinutes, 5, 180));
                    await _reports.RecordProgressAsync(queuedVm.Id, "Linux first boot", "Checking Linux guest readiness.", ct).ConfigureAwait(false);
                    _logger.LogInformation("Queue {QueueId} VMID {Vmid}: Linux first-boot verification started; timeout {Minutes} minutes.", queuedVm.Id, queuedVm.VmId, timeout.TotalMinutes);
                    var sourceRelease = await RequireOriginalOsAsync(
                        queuedVm, options,
                        NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux,
                        exactVcenterVmId, expectedSourceBiosUuid, ct).ConfigureAwait(false);
                    var observed = await NativeGuestCompletionPolicy.ObserveAsync(async () =>
                    {
                        var proof = await _linuxFirstBoot.VerifyAsync(
                            ssh, queuedVm.VmId.Value, timeout, ct).ConfigureAwait(false);
                        NativeQcow2SourceOsContinuityGuard.RequireSameLinuxRelease(
                            sourceRelease, proof.OsId, proof.OsVersionId);
                        return proof;
                    }, ssh, queuedVm.VmId.Value, "Linux first boot", ct).ConfigureAwait(false);
                    await _powerGuard.AssertPoweredOffAsync(
                        exactVcenterVmId, expectedSourceBiosUuid, ct).ConfigureAwait(false);
                    await RequireConnectedOwnerAsync(ct).ConfigureAwait(false);
                    await RequireConnectedOwnerAsync(ct).ConfigureAwait(false);
                    if (hasLinuxMacChange)
                    {
                        // The old IP-preservation preference is not an excuse
                        // to accept a changed MAC without working networking.
                        // Optional GuestCompletionPolicy can downgrade an
                        // ordinary QGA warning, but not this required fresh
                        // exact MAC/IP proof for the original Linux attempt.
                        var networkProof = await new NativeQcow2GuestNetworkVerifier()
                            .VerifyAsync(ssh, queuedVm.VmId.Value, expectedNics!,
                                networkVerificationTimeout!.Value, ct).ConfigureAwait(false);
                        if (networkProof.VmId != queuedVm.VmId.Value)
                            throw new InvalidDataException(
                                "Linux MAC change network proof belongs to another VM.");
                        await RequireConnectedOwnerAsync(ct).ConfigureAwait(false);
                        await _powerGuard.AssertPoweredOffAsync(
                            exactVcenterVmId, expectedSourceBiosUuid, ct).ConfigureAwait(false);
                        await _reports.RecordGuestNetworkVerifiedAsync(queuedVm.Id, networkProof, ct)
                            .ConfigureAwait(false);
                        await _reports.RecordProgressAsync(queuedVm.Id,
                            "Linux MAC transition",
                            "Mapped destination NIC MAC/IP verified using normal QGA network inspection.",
                            ct).ConfigureAwait(false);
                    }
                    if (observed.Result is not null)
                        await _reports.RecordLinuxFirstBootVerifiedAsync(
                            queuedVm.Id, observed.Result, ct).ConfigureAwait(false);
                    else
                    {
                        await _reports.RecordPostBootWarningAsync(queuedVm.Id,
                            queuedVm.VmId.Value, "Linux first boot", observed.Warning!, ct).ConfigureAwait(false);
                        completed = completed with
                        {
                            FirstBootWarning = NativeGuestCompletionPolicy.Merge(
                                completed.FirstBootWarning, observed.Warning)
                        };
                    }
                    // Changed-MAC Linux now follows the same guest-agent
                    // finalization path as unchanged MAC. No extra guest-exec,
                    // temporary RHEL qemu-ga permissions or rollback is
                    // necessary: the standard guest-network-get-interfaces
                    // proof above has verified the mapped destination MAC/IP.

                }
            }
            catch (Exception error)
            {
                var stage = options.VerifyWindowsFirstBoot
                    ? "WindowsFirstBoot" : "LinuxFirstBoot";
                try
                {
                    await _reports.RecordFailureAsync(queuedVm.Id, stage,
                        error, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception reportingError)
                {
                    _logger.LogError(reportingError,
                        "Unable to record native {Stage} failure for queue {QueueId}",
                        stage, queuedVm.Id);
                }
                throw;
            }
            if (options.VerifyWindowsFirstBoot || options.VerifyLinuxBoot)
            {
                // Optional Windows QGA changes the observable completion proof,
                // never the source-power, storage or original owner guards.
                if (requireGuestAgent)
                    NativeGuestCompletionPolicy.RequireRunningAgent(ssh, queuedVm.VmId!.Value, ct);
                else
                    NativeGuestCompletionPolicy.RequireRunningTarget(ssh, queuedVm.VmId!.Value, ct);
                await RequireConnectedOwnerAsync(ct).ConfigureAwait(false);
                await _powerGuard.AssertPoweredOffAsync(
                    exactVcenterVmId, expectedSourceBiosUuid, ct).ConfigureAwait(false);
                await _reports.RecordProgressAsync(queuedVm.Id, "Final verification",
                    requireGuestAgent ? "Guest checks complete; recording recovery journal."
                        : "Proxmox running state confirmed; recording boot-only recovery evidence.", ct).ConfigureAwait(false);
                if (!qcow2)
                    await _alternativeDisks.RecordGuestVerifiedAsync(queuedVm, completed, options.AttemptId, ct,
                        requireGuestAgent).ConfigureAwait(false);
                else
                {
                    var verifiedJournal = requireGuestAgent
                        ? await NativeQcow2PostBootJournalRecorder.MarkGuestVerifiedWithReceiptAsync(
                            queuedVm, options, sftp, ssh, ct, sharedSource).ConfigureAwait(false)
                        : await NativeQcow2PostBootJournalRecorder.MarkBootConfirmedWithReceiptAsync(
                            queuedVm, options, sftp, ssh, ct, sharedSource).ConfigureAwait(false);
                    if (verifiedJournal is null)
                        throw new InvalidDataException(
                            "Native post-boot completion cannot be bound to the retained cutover journal.");
                    if (sharedSource is null)
                        await _reports.RecordSnapshotCleanupReadyAsync(
                            queuedVm.Id, verifiedJournal, ct).ConfigureAwait(false);
                    // A group snapshot must never be enlisted in the
                    // historical per-VM cleanup queue. Its durable group
                    // conversion receipt follows independent VM verification.
                }
            }
            await _reports.RecordProgressAsync(queuedVm.Id, "Finalizing",
                requireGuestAgent ? "Guest checks complete; finalizing migration."
                    : "Proxmox boot confirmed without selected agent; finalizing without Windows health checks.", ct).ConfigureAwait(false);
            _logger.LogInformation("Queue {QueueId}: Destination completion recorded; handing control to queue finalizer.", queuedVm.Id);
            return completed;
        }
        catch (Exception cutoverFailure)
        {
            // The disk journal is marked VmConfigured before the destination
            // guest boots. A later QGA, network or first-boot failure MUST
            // also be reflected in that same durable recovery evidence.
            if (queuedVm.OutputDiskModeAtQueue is (null or 2) && sftp.IsConnected && ssh.IsConnected)
            {
                try
                {
                    await NativeQcow2PostBootJournalRecorder.MarkFailedIfConfiguredAsync(
                        queuedVm, options, sftp, ssh,
                        cutoverFailure.GetType().Name, CancellationToken.None,
                        sharedSource)
                        .ConfigureAwait(false);
                }
                catch (Exception reportingError)
                {
                    _logger.LogError(reportingError,
                        "Unable to mark post-configuration native journal failure for queue {QueueId}",
                        queuedVm.Id);
                }
            }
            throw;
        }
        finally
        {
            if (sftp.IsConnected) sftp.Disconnect();
            if (ssh.IsConnected) ssh.Disconnect();
        }
    }
}


