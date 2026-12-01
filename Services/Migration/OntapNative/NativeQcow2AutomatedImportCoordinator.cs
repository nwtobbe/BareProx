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
using Microsoft.Extensions.Logging;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using BareProx.Data;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Converts all disks of an already prepared and powered-off VMware guest,
/// then writes a Proxmox VM definition referencing the standalone QCOW2 files.
/// It does not power on the destination and does not change VMware snapshots.
/// The existing automated migration executor is unaffected.
/// </summary>
public sealed class NativeQcow2AutomatedImportCoordinator
{
    private readonly ApplicationDbContext _infrastructure;
    private readonly IEncryptionService _encryption;
    private readonly NativeQcow2MigrationPipeline _converter;
    private readonly NativeQcow2ProxmoxVmCreator _vmCreator;
    private readonly NativeQcow2QueueReportService _reports;
    private readonly ILogger<NativeQcow2AutomatedImportCoordinator> _logger;

    public NativeQcow2AutomatedImportCoordinator(
        NativeQcow2MigrationPipeline converter,
        NativeQcow2ProxmoxVmCreator vmCreator,
        NativeQcow2QueueReportService reports,
        ILogger<NativeQcow2AutomatedImportCoordinator> logger,
        ApplicationDbContext infrastructure,
        IEncryptionService encryption)
    {
        _infrastructure = infrastructure ?? throw new ArgumentNullException(nameof(infrastructure));
        _encryption = encryption ?? throw new ArgumentNullException(nameof(encryption));
        _converter = converter ?? throw new ArgumentNullException(nameof(converter));
        _vmCreator = vmCreator ?? throw new ArgumentNullException(nameof(vmCreator));
        _reports = reports ?? throw new ArgumentNullException(nameof(reports));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Checks destination VMID and all queued image names before cutover
    /// snapshot creation or any destination disk write. Conversion repeats
    /// these checks against races before the first disk and VM configuration.
    /// </summary>
    public async Task AssertDestinationAvailableAsync(
        int? vmid, string verifiedNode,
        IReadOnlyList<DiskRequest> disks,
        SftpClient connectedSftp,
        CancellationToken ct, int? expectedClusterId = null)
    {
        NativeQcow2BatchPreflight.Validate(vmid, disks);
        if (!connectedSftp.IsConnected)
            throw new InvalidOperationException("Proxmox SFTP is not connected.");
        await _vmCreator.AssertVmidAvailableAsync(
            verifiedNode, vmid!.Value, ct).ConfigureAwait(false);
        // Before the ONTAP final snapshot or QCOW2 partial is allocated,
        // prove this cluster can actually represent the requested Q35 VM.
        _ = await _vmCreator.RequireCommonQ35MachineAsync(
            verifiedNode, ct, expectedClusterId).ConfigureAwait(false);
        foreach (var disk in disks)
        {
            ct.ThrowIfCancellationRequested();
            if (connectedSftp.Exists(disk.Conversion.DestinationSftpPartialPath) ||
                connectedSftp.Exists(disk.Conversion.DestinationSftpPublishedPath))
                throw new IOException(
                    "Native QCOW2 destination or previous partial already exists.");
        }
    }

    public sealed record DiskRequest(
        NativeQcow2MigrationPipeline.Input Conversion,
        NativeQcow2ProxmoxVmCreator.ConvertedDisk ProxmoxDisk,
        long MaximumFallbackBytes);

    public sealed record DiskResult(
        string PublishedFilename,
        long VirtualBytes,
        long DestinationFileBytes,
        long OntapClonedBytes,
        long SftpFallbackBytes,
        int OntapCloneJobs,
        TimeSpan ConversionElapsed,
        string? SourceMetadataSha256 = null,
        NativeQcow2OperationalProof.Receipt? OperationalProof = null,
        NativeQcow2IntegrityAcceptanceMode AcceptanceMode =
            NativeQcow2IntegrityAcceptanceMode.RequireExternalGuestDataProof)
    {
        internal NativeQcow2ProxmoxVmCreator.ConvertedDisk? DestinationDisk { get; init; }
    }

    /// <summary>
    /// Native conversion guarded by the FINAL powered-off VMX device inventory.
    /// A changed VMX disk attachment aborts the conversion. Existing migration
    /// paths are not selected or changed by this method.
    /// </summary>
    public async Task<IReadOnlyList<DiskResult>> ConvertWithPinnedVmxAsync(
        MigrationQueueItem vm,
        string verifiedProxmoxNode,
        string verifiedVmxAbsolutePath,
        IReadOnlyList<DiskRequest> disks,
        IReadOnlyList<NativeQcow2ProxmoxVmCreator.Nic> nics,
        SftpClient connectedProxmoxSftp,
        SshClient connectedProxmoxSsh,
        HttpClient authenticatedOntap,
        string trustedOntapClusterIdentity,
        Func<CancellationToken, Task> assertSourcePoweredOff,
        Func<CancellationToken, Task<string>> readVmxFromSource,
        Func<int, Stream, CancellationToken, Task> proveDiskEquivalent,
        CancellationToken ct,
        NativeQcow2AttemptJournal? journal = null)
    {
        var pin = new VmxCutoverDiskPin(verifiedVmxAbsolutePath,
            assertSourcePoweredOff, readVmxFromSource);
        await pin.PinAsync(disks, ct).ConfigureAwait(false);
        return await ConvertFromConnectedHostAsync(vm, verifiedProxmoxNode,
            disks, nics, connectedProxmoxSftp, connectedProxmoxSsh,
            authenticatedOntap, trustedOntapClusterIdentity,
            pin.AssertUnchangedAsync, proveDiskEquivalent, ct, journal)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Production-facing transport overload: obtains mountinfo from the
    /// already authenticated Proxmox SSH connection; the guest state and
    /// source-byte proof callbacks are still mandatory.
    /// </summary>
    public Task<IReadOnlyList<DiskResult>> ConvertFromConnectedHostAsync(
        MigrationQueueItem vm,
        string verifiedProxmoxNode,
        IReadOnlyList<DiskRequest> disks,
        IReadOnlyList<NativeQcow2ProxmoxVmCreator.Nic> nics,
        SftpClient connectedProxmoxSftp,
        SshClient connectedProxmoxSsh,
        HttpClient authenticatedOntap,
        string trustedOntapClusterIdentity,
        Func<CancellationToken, Task> assertSourcePoweredOff,
        Func<int, Stream, CancellationToken, Task> proveDiskEquivalent,
        CancellationToken ct,
        NativeQcow2AttemptJournal? journal = null,
        Func<CancellationToken, Task>? verifyRecoveryPointBeforeVmConfiguration = null,
        int maximumParallelDiskConversions = 1)
    {
        return ExecuteConnectedAsync();

        async Task<IReadOnlyList<DiskResult>> ExecuteConnectedAsync()
        {
            try
            {
                var mountInfo = ProxmoxMountInfoFetcher.ReadFromConnectedProxmox(connectedProxmoxSsh);
                return await ConvertAndCreateVmAsync(vm, verifiedProxmoxNode, disks, nics,
                    connectedProxmoxSftp, authenticatedOntap, trustedOntapClusterIdentity,
                    mountInfo, assertSourcePoweredOff, proveDiskEquivalent, ct, journal,
                    physical => NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
                        connectedProxmoxSsh, physical),
                    verifyRecoveryPointBeforeVmConfiguration,
                    connectedProxmoxSsh, maximumParallelDiskConversions)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (journal is not null)
                {
                    try
                    {
                        await journal.FailedAsync(ex.GetType().Name + ": " + ex.Message,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception journalException)
                    {
                        _logger.LogError(journalException,
                            "Failed to persist native QCOW2 attempt failure for VMID {Vmid}", vm.VmId);
                    }
                }
                throw;
            }
        }
    }

    public async Task<IReadOnlyList<DiskResult>> ConvertAndCreateVmAsync(
        MigrationQueueItem vm,
        string verifiedProxmoxNode,
        IReadOnlyList<DiskRequest> requestedDisks,
        IReadOnlyList<NativeQcow2ProxmoxVmCreator.Nic> nics,
        SftpClient connectedProxmoxSftp,
        HttpClient authenticatedOntap,
        string trustedOntapClusterIdentity,
        string trustedProxmoxMountInfo,
        Func<CancellationToken, Task> assertSourcePoweredOff,
        Func<int, Stream, CancellationToken, Task> proveDiskEquivalent,
        CancellationToken ct,
        NativeQcow2AttemptJournal? journal = null,
        Action<string>? verifyCanonicalPhysicalSource = null,
        Func<CancellationToken, Task>? verifyRecoveryPointBeforeVmConfiguration = null,
        SshClient? connectedPublishSsh = null,
        int maximumParallelDiskConversions = 1)
    {
        ArgumentNullException.ThrowIfNull(verifyCanonicalPhysicalSource);
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(requestedDisks);
        ArgumentNullException.ThrowIfNull(nics);
        ArgumentNullException.ThrowIfNull(assertSourcePoweredOff);
        ArgumentNullException.ThrowIfNull(proveDiskEquivalent);
        if (requestedDisks.Count == 0)
            throw new InvalidOperationException("A VM migration requires at least one source disk.");

        NativeQcow2BatchPreflight.Validate(vm.VmId, requestedDisks);
        // Early Proxmox VMID check: do not convert data for an occupied VMID.
        // The VM creator checks again immediately before writing the VM config.
        await _vmCreator.AssertVmidAvailableAsync(
            verifiedProxmoxNode, vm.VmId!.Value, ct).ConfigureAwait(false);
        // Check the complete VM-wide disk plan before starting the journal or
        // writing ANY destination disk. Sequential and parallel modes must
        // reject duplicate target identities with the same admission safety.
        if (maximumParallelDiskConversions is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(maximumParallelDiskConversions));
        if (!connectedProxmoxSftp.IsConnected)
            throw new InvalidOperationException("Proxmox SFTP is disconnected.");
        var filenames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var disk in requestedDisks)
        {
            if (disk.MaximumFallbackBytes != 0 ||
                disk.Conversion.MaximumHybridFallbackBytes != 0 ||
                disk.Conversion.AcceptanceMode == NativeQcow2IntegrityAcceptanceMode.RequireBoundedHybridOperationalProof ||
                !filenames.Add(disk.ProxmoxDisk.Storage + "/" +
                               disk.ProxmoxDisk.PublishedFilename) ||
                !disk.Conversion.DestinationSftpPublishedPath.EndsWith(
                    "/" + disk.ProxmoxDisk.PublishedFilename, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "QCOW2 disk destination is invalid or repeated.");
            if (connectedProxmoxSftp.Exists(disk.Conversion.DestinationSftpPartialPath) ||
                connectedProxmoxSftp.Exists(disk.Conversion.DestinationSftpPublishedPath))
                throw new IOException(
                    "Existing QCOW2 partial or published file prevents a new attempt.");
        }
        if (journal is not null)
            await journal.StartAsync(ct).ConfigureAwait(false);
        var results = new List<DiskResult>();
        var cloneProgressRows = new int?[requestedDisks.Count];
        // Only explicitly selected fully ONTAP-native disks may overlap. Each
        // converter receives separate SSH/SFTP sessions: SSH.NET sessions,
        // SFTP streams and their metadata operations are not thread-safe.
        // Other acceptance modes retain their exact sequential workflow.
        var eligibleParallel = maximumParallelDiskConversions > 1 &&
            connectedPublishSsh is { IsConnected: true } &&
            requestedDisks.Count > 1 &&
            requestedDisks.All(d => d.MaximumFallbackBytes == 0 &&
                d.Conversion.AcceptanceMode ==
                    NativeQcow2IntegrityAcceptanceMode.RequireFullyNativeCloneOperationalProof);
        if (eligibleParallel)
        {
            // ConnectionInfo itself is NOT thread safe. Never share even
            // a pre-authenticated ConnectionInfo between two SSH.NET clients.
            // Resolve the immutable selected Proxmox destination credentials
            // once, and construct completely independent configured
            // connections for every active disk.
            var pinnedHostId = vm.ProxmoxHostIdAtQueue ??
                throw new InvalidDataException("Parallel QCOW2 disk work requires a pinned Proxmox host.");
            var pinnedClusterId = vm.ClusterIdAtQueue ??
                throw new InvalidDataException("Parallel QCOW2 disk work requires a pinned cluster.");
            var host = await _infrastructure.ProxmoxHosts.AsNoTracking()
                .SingleAsync(x => x.Id == pinnedHostId, ct).ConfigureAwait(false);
            var cluster = await _infrastructure.ProxmoxClusters.AsNoTracking()
                .SingleAsync(x => x.Id == pinnedClusterId, ct).ConfigureAwait(false);
            var address = host.HostAddress;
            var username = BareProx.Services.ProxmoxSshAccess.Username(cluster);
            var password = _encryption.Decrypt(cluster.PasswordHash);
            if (host.ClusterId != pinnedClusterId ||
                !string.Equals(host.Hostname, verifiedProxmoxNode, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(username) ||
                (!cluster.UseSshKey && string.IsNullOrWhiteSpace(password)) ||
                connectedProxmoxSftp.ConnectionInfo.Host != address ||
                connectedPublishSsh!.ConnectionInfo.Host != address ||
                connectedProxmoxSftp.ConnectionInfo.Username != username ||
                connectedPublishSsh!.ConnectionInfo.Username != username)
                throw new InvalidDataException(
                    "Parallel QCOW2 transport credentials differ from the verified pinned Proxmox node.");
            // Keep the number of live SSH connections bounded to the
            // configured disk slots (never one connection per queued disk).
            using var slots = new SemaphoreSlim(
                Math.Min(maximumParallelDiskConversions, requestedDisks.Count));
            using var progressGate = new SemaphoreSlim(1, 1);
            using var sourceGate = new SemaphoreSlim(1, 1);
            var conversions = new OntapQcow2CloneCoordinator.Result[requestedDisks.Count];
            var durations = new TimeSpan[requestedDisks.Count];
            _logger.LogInformation(
                "Native QCOW2 VMID {Vmid}: {DiskCount} disks, at most {Workers} concurrent disk conversions.",
                vm.VmId, requestedDisks.Count,
                Math.Min(maximumParallelDiskConversions, requestedDisks.Count));

            async Task CheckedSourceOffAsync(CancellationToken token)
            {
                // The upstream VMX pin reads the original shared SFTP
                // connection. Never perform those reads concurrently.
                await sourceGate.WaitAsync(token).ConfigureAwait(false);
                try { await assertSourcePoweredOff(token).ConfigureAwait(false); }
                finally { sourceGate.Release(); }
            }

                async Task RecordProgressAsync(string message, CancellationToken token)
                {
                    await progressGate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        await TryRecordDiskProgressAsync(vm.Id, message, token)
                            .ConfigureAwait(false);
                    }
                    finally { progressGate.Release(); }
                }

                async Task ConvertDiskAsync(int index)
                {
                    await slots.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await NativeDiskConversionCapacity.Slots.WaitAsync(ct)
                            .ConfigureAwait(false);
                        try
                        {
                        ct.ThrowIfCancellationRequested();
                        var disk = requestedDisks[index];
                        // Each constructor owns fresh ConnectionInfo
                        // and authentication method state. No connection
                        // information is shared across live disk transports.
                        using var diskSftp = new BareProx.Services.ProxmoxSftpClient(host, cluster, _encryption) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
                        using var diskSsh = new BareProx.Services.ProxmoxSshClient(host, cluster, _encryption) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
                        await NativeSshConnect.ConnectAsync(diskSsh, ct);
                        await NativeSshConnect.ConnectAsync(diskSftp, ct);
                        await CheckedSourceOffAsync(ct).ConfigureAwait(false);
                        var started = Stopwatch.GetTimestamp();
                        await RecordProgressAsync(
                            $"Disk {index + 1}/{requestedDisks.Count}: converting " +
                            $"{disk.ProxmoxDisk.PublishedFilename} with ONTAP cloning.", ct)
                            .ConfigureAwait(false);
                        // A different SFTP/SSH pair is pinned to each disk.
                        // No external guest data callback is invoked in the
                        // fully-native operational-proof acceptance mode.
                        using var readback = new NativeDiskVerificationProgress(
                            vm.Id, vm.VmId, index + 1, requestedDisks.Count, "QCOW2", _logger);
                        conversions[index] = await _converter.ConvertWithFallbackBudgetAsync(
                            disk.Conversion, diskSftp, authenticatedOntap,
                            trustedOntapClusterIdentity, trustedProxmoxMountInfo,
                            0, CheckedSourceOffAsync,
                            (stream, token) => proveDiskEquivalent(index, stream, token),
                            ct,
                            path => NativeQcow2CanonicalPathGuard
                                .RequireCanonicalExistingPath(diskSsh, path),
                            diskSsh,
                            async (cloned, expected, jobs, token) =>
                            {
                                await progressGate.WaitAsync(token).ConfigureAwait(false);
                                try
                                {
                                    cloneProgressRows[index] = await _reports.RecordCloneProgressAsync(vm,
                                        "QCOW2 conversion", index + 1, requestedDisks.Count, cloned, expected,
                                        jobs, cloneProgressRows[index], token).ConfigureAwait(false);
                                }
                                finally { progressGate.Release(); }
                            },
                            onReadbackProgress: readback.ReportAsync)
                            .ConfigureAwait(false);
                        durations[index] = Stopwatch.GetElapsedTime(started);
                        _logger.LogInformation(
                            "Native QCOW2 VMID {Vmid} disk {DiskIndex}/{DiskCount} published in {Elapsed}.",
                            vm.VmId, index + 1, requestedDisks.Count, durations[index]);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        throw new InvalidOperationException(
                            $"QCOW2 disk {index + 1}/{requestedDisks.Count} could not be completed; " +
                            "other outstanding disk jobs must settle and recovery artifacts are retained.",
                            error);
                    }
                        finally { NativeDiskConversionCapacity.Slots.Release(); }
                    }
                    finally { slots.Release(); }
                }

                // Await EVERY started operation even when one fails. A failed
                // batch cannot write DisksPublished or create the target VM.
                // The exact cutover snapshot and disk artifacts remain for
                // manual reconciliation; no automatic retry is attempted.
                await Task.WhenAll(Enumerable.Range(0, requestedDisks.Count)
                    .Select(ConvertDiskAsync)).ConfigureAwait(false);

                // The existing attempt journal requires strictly ascending
                // disk indexes. All remote conversions have completed before
                // advancing its durable ordered disk receipts.
                for (int index = 0; index < requestedDisks.Count; index++)
                {
                    var disk = requestedDisks[index];
                    var result = conversions[index];
                    results.Add(new DiskResult(disk.ProxmoxDisk.PublishedFilename,
                        result.VirtualBytes, result.ImageBytes,
                        result.ClonedBytes, result.ExplicitFallbackBytes, result.CloneCalls,
                        durations[index], result.SourceMetadataSha256,
                        result.OperationalProof, disk.Conversion.AcceptanceMode) { DestinationDisk = disk.ProxmoxDisk });
                    if (journal is not null)
                        await journal.RecordDiskAsync(index, disk.ProxmoxDisk.PublishedFilename,
                            result.ClonedBytes, result.ExplicitFallbackBytes, result.CloneCalls,
                            ct, result.SourceMetadataSha256, result.ImageBytes,
                            disk.Conversion.DestinationSftpPublishedPath,
                            disk.ProxmoxDisk.Bus, disk.ProxmoxDisk.Slot,
                            result.VirtualBytes, disk.Conversion.ActiveVmdkDescriptor)
                            .ConfigureAwait(false);
                    var measuredMiBps =
                        (result.ClonedBytes + (double)result.ExplicitFallbackBytes) /
                        (1024d * 1024d * Math.Max(0.001d, durations[index].TotalSeconds));
                    await TryRecordDiskProgressAsync(vm.Id,
                        $"Disk {index + 1}/{requestedDisks.Count} verified and published: " +
                        $"ONTAP {result.ClonedBytes:N0} bytes, " +
                        $"{result.CloneCalls} clone jobs, elapsed {durations[index]}, " +
                        $"effective mapped throughput {measuredMiBps:F1} MiB/s.", ct)
                        .ConfigureAwait(false);
                }
        }
        else
        {
        for (int index = 0; index < requestedDisks.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var disk = requestedDisks[index];
            // Re-check that all disks share the same quiesced VMware cutover.
            await assertSourcePoweredOff(ct).ConfigureAwait(false);
            var started = Stopwatch.GetTimestamp();
            _logger.LogInformation("Native QCOW2 disk {DiskIndex}/{DiskCount} beginning for VMID {Vmid}.",
                index + 1, requestedDisks.Count, vm.VmId);
            await TryRecordDiskProgressAsync(vm.Id,
                $"Disk {index + 1}/{requestedDisks.Count}: converting " +
                $"{disk.ProxmoxDisk.PublishedFilename} with ONTAP cloning.",
                ct).ConfigureAwait(false);
            var result = await NativeDiskConversionCapacity.RunAsync(async () =>
            {
                using var readback = new NativeDiskVerificationProgress(
                    vm.Id, vm.VmId, index + 1, requestedDisks.Count, "QCOW2", _logger);
                return await _converter.ConvertWithFallbackBudgetAsync(
                    disk.Conversion, connectedProxmoxSftp, authenticatedOntap,
                    trustedOntapClusterIdentity, trustedProxmoxMountInfo,
                    disk.MaximumFallbackBytes, assertSourcePoweredOff,
                    (stream, token) => proveDiskEquivalent(index, stream, token),
                    ct, verifyCanonicalPhysicalSource, connectedPublishSsh,
                    async (cloned, expected, jobs, token) =>
                    {
                        cloneProgressRows[index] = await _reports.RecordCloneProgressAsync(vm,
                            "QCOW2 conversion", index + 1, requestedDisks.Count, cloned, expected,
                            jobs, cloneProgressRows[index], token).ConfigureAwait(false);
                    },
                    onReadbackProgress: readback.ReportAsync).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);

            results.Add(new DiskResult(disk.ProxmoxDisk.PublishedFilename,
                result.VirtualBytes, result.ImageBytes,
                result.ClonedBytes, result.ExplicitFallbackBytes, result.CloneCalls,
                Stopwatch.GetElapsedTime(started), result.SourceMetadataSha256,
                result.OperationalProof,
                disk.Conversion.AcceptanceMode) { DestinationDisk = disk.ProxmoxDisk });
            if (journal is not null)
                await journal.RecordDiskAsync(index, disk.ProxmoxDisk.PublishedFilename,
                    result.ClonedBytes, result.ExplicitFallbackBytes, result.CloneCalls,
                    ct, result.SourceMetadataSha256, result.ImageBytes,
                    disk.Conversion.DestinationSftpPublishedPath,
                    disk.ProxmoxDisk.Bus, disk.ProxmoxDisk.Slot,
                    result.VirtualBytes, disk.Conversion.ActiveVmdkDescriptor)
                    .ConfigureAwait(false);
            var diskElapsed = Stopwatch.GetElapsedTime(started);
            // End-to-end ONTAP-cloned mapped throughput including validation,
            // not management network-link throughput.
            var measuredMibPerSecond =
                (result.ClonedBytes + (double)result.ExplicitFallbackBytes) /
                (1024d * 1024d * Math.Max(0.001d, diskElapsed.TotalSeconds));
            _logger.LogInformation("Native QCOW2 disk {DiskIndex} published: ONTAP {CloneBytes} bytes, jobs {Jobs}, elapsed {Elapsed}.",
                index + 1, result.ClonedBytes, result.CloneCalls, diskElapsed);
            await TryRecordDiskProgressAsync(vm.Id,
                $"Disk {index + 1}/{requestedDisks.Count} verified and published: " +
                $"ONTAP {result.ClonedBytes:N0} bytes, " +
                $"{result.CloneCalls} clone jobs, elapsed {diskElapsed}, " +
                $"effective mapped throughput {measuredMibPerSecond:F1} MiB/s.",
                ct).ConfigureAwait(false);
        }
        }

        // Recheck all published disk files just before Proxmox VM creation.
        // An interrupted or externally removed disk must not produce a
        // destination VM pointing to missing or truncated QCOW2 data.
        for (int i = 0; i < requestedDisks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var published = requestedDisks[i].Conversion.DestinationSftpPublishedPath;
            if (!connectedProxmoxSftp.Exists(published))
                throw new IOException($"Published native QCOW2 disk {i} is missing.");
            var actualBytes = connectedProxmoxSftp.GetAttributes(published).Size;
            if (actualBytes != results[i].DestinationFileBytes)
                throw new InvalidDataException(
                    $"Published QCOW2 disk {i} changed size after native conversion.");
        }

        // VM creation occurs only after every source disk has been converted,
        // cloned, verified and published. It does not turn the guest on.
        await assertSourcePoweredOff(ct).ConfigureAwait(false);
        // This optional native-cutover gate proves that the *final* protected
        // ONTAP source snapshot still exists before exposing a Proxmox VM
        // configuration. It runs once after disk publication, not for each
        // sub-file clone batch (which would add significant REST latency).
        if (verifyRecoveryPointBeforeVmConfiguration is not null)
            await verifyRecoveryPointBeforeVmConfiguration(ct).ConfigureAwait(false);
        if (journal is not null)
            await journal.DisksPublishedAsync(ct).ConfigureAwait(false);
        await _vmCreator.CreateAsync(verifiedProxmoxNode, vm,
            requestedDisks.Select(d => d.ProxmoxDisk).ToArray(), nics,
            connectedProxmoxSftp, ct)
            .ConfigureAwait(false);
        if (journal is not null)
            await journal.VmConfiguredAsync(ct).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// Queue progress is observational. An unavailable log database must not
    /// turn an otherwise verified and published disk into a failed cutover.
    /// Explicit cancellation, however, still stops the one-way migration.
    /// </summary>
    private async Task TryRecordDiskProgressAsync(
        int queueId, string message, CancellationToken ct)
    {
        try
        {
            await _reports.RecordProgressAsync(
                queueId, "QCOW2 conversion", message, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception,
                "Could not persist QCOW2 disk progress for migration queue {QueueId}.",
                queueId);
        }
    }

}
