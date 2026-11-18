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
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>Fresh RAW conversion under the existing Windows queue owner; no retries.</summary>
public sealed class NativeRawQueuedConversionService(
    MigrationStoreDbContext store, ApplicationDbContext infrastructure,
    NativeRawMigrationPipeline pipeline, IServiceScopeFactory scopeFactory,
    ILogger<NativeRawQueuedConversionService> logger)
{
    private DbContext db => store.Db;
    private sealed record QueuedDisk(string? Source, string? Storage);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public async Task<NativeRawQueueReceipt.Receipt> ExecuteAsync(
        int queueId, Guid attemptId, Guid leaseToken,
        NativeOntapCutoverSnapshotService.SnapshotReceipt recovery,
        string verifiedSourceRoot, string verifiedOntapClusterIdentity,
        SftpClient sftp, SshClient ssh, HttpClient ontap,
        Func<CancellationToken, Task> assertSourceOffAndPinned,
        Func<CancellationToken, Task> assertDestinationVmidAvailable, CancellationToken ct,
        Func<SftpClient>? createDiskSftp = null,
        Func<SshClient>? createDiskSsh = null,
        NativeSharedSnapshotSource? sharedSource = null)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentNullException.ThrowIfNull(assertSourceOffAndPinned);
        ArgumentNullException.ThrowIfNull(assertDestinationVmidAvailable);
        if (attemptId == Guid.Empty || leaseToken == Guid.Empty)
            throw new ArgumentException("RAW attempt and shared lease identities are required.");
        var item = await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == queueId, ct);
        if (item.OutputDiskModeAtQueue != 3 || !NativeDiskCutoverOwnership.AllowsClone(item) ||
            item.VmId is not >= 100 || item.Status != NativeDiskCutoverOwnership.ImportStatus(item))
            throw new InvalidOperationException("RAW conversion requires a claimed RAW cutover job.");
        var selection = await MigrationQueuedTargetResolver.ReadAsync(db, item, ct);
        var verificationHundredths = await MigrationDiskVerificationSettings
            .ReadAsync(db, selection.ClusterId, ct).ConfigureAwait(false);
        // RAW is authorized by its immutable per-VM disk mode, not the
        // retired ONTAP-native cluster enable switch.
        if (item.SelectedNetappVolumeIdAtQueue is not > 0 ||
            selection.SelectedNetappVolumeId != item.SelectedNetappVolumeIdAtQueue)
            throw new InvalidDataException("RAW has no frozen ONTAP volume.");
        var volume = await infrastructure.SelectedNetappVolumes.AsNoTracking()
            .SingleAsync(x => x.Id == item.SelectedNetappVolumeIdAtQueue.Value, ct);
        if (volume.Disabled == true || !Guid.TryParse(volume.Uuid, out var volumeId) ||
            recovery.VolumeUuid != volumeId || recovery.SnapshotUuid == Guid.Empty ||
            (sharedSource is null
                ? recovery.Name != $"bareprox-cutover-{item.VmId.Value}-{attemptId:N}"
                : !recovery.Name.StartsWith("bareprox-wave-", StringComparison.Ordinal) ||
                  !sharedSource.Matches(queueId, recovery)))
            throw new InvalidDataException("RAW recovery snapshot differs from the queued volume/attempt or authenticated shared wave.");
        if (sharedSource is not null)
            await sharedSource.RequireAuthorizedAsync(ct);
        var sources = NativeQcow2QueuedDiskSourceParser.Parse(item.DisksJson);
        var disks = JsonSerializer.Deserialize<QueuedDisk[]>(item.DisksJson, Json)
            ?? throw new InvalidDataException("RAW queued disks are missing.");
        if (disks.Length is < 1 or > 256 || disks.Length != sources.Length)
            throw new InvalidDataException("RAW needs a complete bounded disk inventory.");
        string hash = NativeVmdkQueueReceipt.Fingerprint(item);
        async Task AssertOwned(CancellationToken token)
        {
            if (sharedSource is not null)
                await sharedSource.RequireAuthorizedAsync(token);
            var current = await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == queueId, token);
            string leaseMode = NativeDiskCutoverOwnership.LeaseMode(item);
            string? owner = NativeDiskCutoverOwnership.IsNativeAlternative(item) ? NativeDiskCutoverOwnership.LinuxOwner(attemptId) : null;
            if (current.Status != NativeDiskCutoverOwnership.ImportStatus(item) ||
                NativeVmdkQueueReceipt.Fingerprint(current) != hash ||
                !await NativeParallelOwnership.OwnsAsync(db, queueId, attemptId,
                    leaseToken, leaseMode, owner, token))
                throw new InvalidOperationException("RAW queue identity or original owner changed.");
            await assertDestinationVmidAvailable(token);
        }
        await AssertOwned(ct);
        await assertSourceOffAndPinned(ct);
        var mounts = ProxmoxMountInfoFetcher.ReadFromConnectedProxmox(ssh);
        var maps = new List<VerifiedOntapVolumePathMap>();
        for (int i = 0; i < disks.Length; i++)
        {
            if (disks[i].Source != sources[i] || string.IsNullOrWhiteSpace(disks[i].Storage))
                throw new InvalidDataException("RAW queued source/storage is ambiguous.");
            var target = NativeRawAttemptPaths.Create(item.VmId.Value, i, disks[i].Storage!, attemptId);
            var map = await OntapNfsMountDiscovery.DiscoverAsync(ontap,
                verifiedOntapClusterIdentity, volumeId, mounts, sources[i], target.Partial, ct);
            var chain = VmdkSftpMetadataChainLoader.Load(sftp, verifiedSourceRoot, sources[i], maximumLayers: 1);
            var plan = RawDiskLayout.Build(chain.BaseToActive,
                path => "./.snapshot/" + recovery.Name + "/" + map.MapSourceFile(path),
                OntapSubfileCloneClient.FileCloneBlockBytes);
            if (plan.ClonePlan.FallbackBytes != 0 || sftp.Exists(target.Partial) || sftp.Exists(target.Published))
                throw new NotSupportedException("RAW needs an unoccupied target and a complete ONTAP-only clone plan.");
            NativeQcow2DestinationStoragePreflight.RequireReady(ssh, disks[i].Storage!, ct);
            maps.Add(map);
        }
        await using (var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct))
        {
            if (await db.Set<MigrationQueueLog>().AnyAsync(x => x.ItemId == queueId &&
                (x.Step == NativeRawQueueReceipt.StartedStep || x.Step == NativeRawQueueReceipt.CompletedStep), ct))
                throw new InvalidOperationException("An earlier RAW attempt exists; automatic retry is disabled.");
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = item.Name, Utc = DateTime.UtcNow,
                Step = NativeRawQueueReceipt.StartedStep, Level = "Info",
                Message = "RAW ONTAP-only conversion started.",
                DataJson = JsonSerializer.Serialize(new { AttemptId = attemptId, LeaseToken = leaseToken,
                    QueueSha256 = hash, Recovery = recovery })
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        async Task RecordDiskStartAsync(int index, CancellationToken token)
        {
            // Progress is independent of the conversion and recovery receipts.
            await using var progress = scopeFactory.CreateAsyncScope();
            try
            {
                await progress.ServiceProvider.GetRequiredService<NativeQcow2QueueReportService>()
                    .RecordProgressAsync(queueId, NativeRawQueueReceipt.DiskStartedStep,
                        $"Disk {index + 1}/{disks.Length}: converting RAW.", token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                logger.LogWarning(error, "Could not record RAW disk progress for migration queue {QueueId}.", queueId);
            }
        }

        var cloneProgressRows = new int?[disks.Length];
        async Task ReportCloneProgressAsync(int index, long cloned, long expected, CancellationToken token)
        {
            await using var progress = scopeFactory.CreateAsyncScope();
            cloneProgressRows[index] = await progress.ServiceProvider
                .GetRequiredService<NativeQcow2QueueReportService>()
                .RecordCloneProgressAsync(item, "RAW conversion", index + 1, disks.Length,
                    cloned, expected, null, cloneProgressRows[index], token).ConfigureAwait(false);
        }

        void LogDiskPublished(int index, NativeRawMigrationPipeline.Result result, TimeSpan elapsed) =>
            logger.LogInformation(
                "Migration queue {QueueId}, VMID {Vmid}: RAW disk {DiskIndex}/{DiskCount} verified and published; ONTAP cloned {ClonedBytes} bytes in {CloneJobs} jobs, elapsed {Elapsed}.",
                queueId, item.VmId, index + 1, disks.Length, result.ClonedBytes, result.CloneJobs, elapsed);

        var done = new List<NativeRawQueueReceipt.Disk>();
        // This opt-in path uses the already saved cutover budget, only for
        // distinct clone-only target disks, and never shares an SSH.NET
        // session or EF Core DbContext between concurrent disk workers.
        // The retired independent cutover limit must not silently influence
        // disk conversion. One disk at a time per VM; the wave-level migration
        // setting controls the number of independent VMs in flight.
        int diskWorkers = 1;
        if (diskWorkers > 1 && createDiskSftp is not null && createDiskSsh is not null)
        {
            // Directory creation is serialized before any parallel disk
            // publication. It is safe to run again for an existing directory,
            // and cannot create/overwrite a destination disk.
            foreach (var storage in disks.Select(x => x.Storage!).Distinct(StringComparer.Ordinal))
                NativeQcow2DestinationDirectoryProvisioner.EnsureVmDirectory(
                    ssh, sftp, storage, item.VmId.Value);

            using var perVmSlots = new SemaphoreSlim(diskWorkers, diskWorkers);
            using var sharedSourceGate = new SemaphoreSlim(1, 1);
            using var recordGate = new SemaphoreSlim(1, 1);

            async Task VerifySourceAsync(CancellationToken token)
            {
                await sharedSourceGate.WaitAsync(token).ConfigureAwait(false);
                try { await assertSourceOffAndPinned(token).ConfigureAwait(false); }
                finally { sharedSourceGate.Release(); }
            }

            async Task VerifyDestinationAsync(CancellationToken token)
            {
                // The original destination callback closes over one legacy
                // coordinator context; it cannot be entered by two workers.
                await sharedSourceGate.WaitAsync(token).ConfigureAwait(false);
                try { await assertDestinationVmidAvailable(token).ConfigureAwait(false); }
                finally { sharedSourceGate.Release(); }
            }

            async Task<NativeRawQueueReceipt.Disk> ConvertDiskAsync(int index)
            {
                await perVmSlots.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await NativeDiskConversionCapacity.Slots.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        using var workScope = scopeFactory.CreateScope();
                        var workDb = workScope.ServiceProvider
                            .GetRequiredService<MigrationStoreDbContext>().Db;
                        // Each delegate creates a fresh password connection;
                        // SSH.NET ConnectionInfo must NEVER be shared.
                        using var diskSftp = createDiskSftp!();
                        using var diskSsh = createDiskSsh!();
                        await NativeSshConnect.ConnectAsync(diskSsh, ct);
                        await NativeSshConnect.ConnectAsync(diskSftp, ct);

                        async Task RequireDiskOwnershipAsync(CancellationToken token)
                        {
                            var current = await workDb.Set<MigrationQueueItem>().AsNoTracking()
                                .SingleAsync(x => x.Id == queueId, token).ConfigureAwait(false);
                            string leaseMode = NativeDiskCutoverOwnership.LeaseMode(item);
                            string? owner = NativeDiskCutoverOwnership.IsNativeAlternative(item)
                                ? NativeDiskCutoverOwnership.LinuxOwner(attemptId) : null;
                            if (current.Status != NativeDiskCutoverOwnership.ImportStatus(item) ||
                                NativeVmdkQueueReceipt.Fingerprint(current) != hash ||
                                !await NativeParallelOwnership.OwnsAsync(workDb, queueId, attemptId,
                                    leaseToken, leaseMode, owner, token).ConfigureAwait(false))
                                throw new InvalidOperationException(
                                    "RAW queued disk has lost its exact original migration ownership.");
                            await VerifyDestinationAsync(token).ConfigureAwait(false);
                        }

                        await RequireDiskOwnershipAsync(ct).ConfigureAwait(false);
                        await VerifySourceAsync(ct).ConfigureAwait(false);
                        await recordGate.WaitAsync(ct).ConfigureAwait(false);
                        try { await RecordDiskStartAsync(index, ct).ConfigureAwait(false); }
                        finally { recordGate.Release(); }
                        var started = System.Diagnostics.Stopwatch.GetTimestamp();
                        using var readback = new NativeDiskVerificationProgress(
                            queueId, item.VmId, index + 1, disks.Length, "RAW", logger);
                        var result = await pipeline.ConvertCloneOnlyAsync(
                            new NativeRawMigrationPipeline.Input(
                                item.VmId.Value, index, disks[index].Storage!, attemptId,
                                verifiedSourceRoot, sources[index], recovery,
                                OntapSubfileCloneClient.FileCloneBlockBytes, TimeSpan.FromMinutes(10),
                                SharedSource: sharedSource, DiskVerificationHundredths: verificationHundredths),
                            diskSftp, diskSsh, ontap, maps[index],
                            VerifySourceAsync, RequireDiskOwnershipAsync, ct,
                            (_, cloned, expected, token) => ReportCloneProgressAsync(index, cloned, expected, token),
                            readback.ReportAsync)
                            .ConfigureAwait(false);
                        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                        var proof = result.OperationalProof ??
                            throw new InvalidDataException("RAW clone evidence is missing.");
                        var receipt = new NativeRawQueueReceipt.Disk(
                            index, disks[index].Storage!, sources[index],
                            result.PublishedPath, result.VirtualBytes,
                            result.SourceMetadataSha256, proof);
                        NativeRawQueueReceipt.RequireDisk(receipt, index,
                            disks[index].Storage!, sources[index],
                            item.VmId.Value, attemptId, recovery);
                        // Persist this disk as soon as it completes, even when
                        // siblings are still running. SQLite writes are gated
                        // within this attempt; each worker owns its context.
                        await recordGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            workDb.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                            {
                                ItemId = queueId, ServerName = item.Name, Utc = DateTime.UtcNow,
                                Step = NativeRawQueueReceipt.DiskStep, Level = "Info",
                                Message = $"RAW disk {index + 1}/{disks.Length} verified and published.",
                                DataJson = JsonSerializer.Serialize(new { AttemptId = attemptId, Disk = receipt })
                            });
                            await workDb.SaveChangesAsync(ct).ConfigureAwait(false);
                        }
                        finally { recordGate.Release(); }
                        LogDiskPublished(index, result, elapsed);
                        return receipt;
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        throw new InvalidOperationException(
                            $"RAW disk {index + 1}/{disks.Length} failed; partial artifacts and snapshot are retained.", e);
                    }
                    finally { NativeDiskConversionCapacity.Slots.Release(); }
                }
                finally { perVmSlots.Release(); }
            }

            // Task.WhenAll drains every started operation before the owner may
            // decide whether to publish an all-disk completion receipt.
            var finished = await Task.WhenAll(
                Enumerable.Range(0, disks.Length).Select(ConvertDiskAsync))
                .ConfigureAwait(false);
            done.AddRange(finished); // Task.WhenAll preserves input disk order.
        }
        else
        {
        for (int i = 0; i < disks.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            await AssertOwned(ct);
            await assertSourceOffAndPinned(ct);
            NativeQcow2DestinationDirectoryProvisioner.EnsureVmDirectory(ssh, sftp, disks[i].Storage!, item.VmId.Value);
            var started = 0L;
            var result = await NativeDiskConversionCapacity.RunAsync(
                async () =>
                {
                    await RecordDiskStartAsync(i, ct).ConfigureAwait(false);
                    started = System.Diagnostics.Stopwatch.GetTimestamp();
                    using var readback = new NativeDiskVerificationProgress(
                        queueId, item.VmId, i + 1, disks.Length, "RAW", logger);
                    return await pipeline.ConvertCloneOnlyAsync(new NativeRawMigrationPipeline.Input(
                        item.VmId.Value, i, disks[i].Storage!, attemptId, verifiedSourceRoot, sources[i],
                        recovery, OntapSubfileCloneClient.FileCloneBlockBytes, TimeSpan.FromMinutes(10),
                        SharedSource: sharedSource, DiskVerificationHundredths: verificationHundredths),
                        sftp, ssh, ontap, maps[i], assertSourceOffAndPinned, AssertOwned, ct,
                        (_, cloned, expected, token) => ReportCloneProgressAsync(i, cloned, expected, token),
                        readback.ReportAsync)
                        .ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            var proof = result.OperationalProof ?? throw new InvalidDataException("RAW clone evidence is missing.");
            var receipt = new NativeRawQueueReceipt.Disk(i, disks[i].Storage!, sources[i],
                result.PublishedPath, result.VirtualBytes, result.SourceMetadataSha256, proof);
            NativeRawQueueReceipt.RequireDisk(receipt, i, disks[i].Storage!, sources[i],
                item.VmId.Value, attemptId, recovery);
            done.Add(receipt);
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = item.Name, Utc = DateTime.UtcNow,
                Step = NativeRawQueueReceipt.DiskStep, Level = "Info",
                Message = $"RAW disk {i + 1}/{disks.Length} verified and published.",
                DataJson = JsonSerializer.Serialize(new { AttemptId = attemptId, Disk = receipt })
            });
            await db.SaveChangesAsync(ct);
            LogDiskPublished(i, result, elapsed);
        }
        }
        await AssertOwned(ct);
        await assertSourceOffAndPinned(ct);
        var final = new NativeRawQueueReceipt.Receipt(queueId, item.VmId.Value, attemptId,
            leaseToken, hash, recovery, done.AsReadOnly());
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = NativeRawQueueReceipt.CompletedStep, Level = "Info",
            Message = "All RAW disks verified and published; guarded import may proceed.",
            DataJson = JsonSerializer.Serialize(final)
        });
        await db.SaveChangesAsync(ct);
        return final;
    }
}

