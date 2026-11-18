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
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>Disk backends under the existing Linux or powered-off manual owner; no worker or retry loop.</summary>
public sealed class NativeAlternativeDiskExecutionService(MigrationStoreDbContext store,
    NativeRawCutoverCoordinator rawCoordinator, IMigrationExecutor importer,
    NativeQcow2ProxmoxBootVerifier boot,
    NativeQcow2GuestNetworkVerifier network, NativeQcow2QueueReportService reports)
{
    private DbContext db => store.Db;
    private sealed record Disk(string Source, string Storage, string Bus, int Index);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public async Task<NativeQcow2MigrationExecutionFlow.Completed> ExecuteAsync(
        MigrationQueueItem item, NativeQcow2CutoverService.Options options,
        SftpClient sftp, SshClient ssh, HttpClient ontap,
        Func<CancellationToken, Task> assertSourceOff,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expectedNics,
        TimeSpan agentTimeout, TimeSpan networkTimeout, CancellationToken ct, bool prepareOnly = false,
        bool deferNetworkVerification = false)
    {
        bool manual = prepareOnly && NativeDiskCutoverOwnership.IsManual(item) && item.Status == "Processing";
        if (!manual && (!NativeDiskCutoverOwnership.IsNativeAlternative(item) ||
            item.Status != "AutomationNativeReady" && item.Status != "AutomationNativeCutover" ||
            options.VerifyWindowsFirstBoot != NativeDiskCutoverOwnership.IsWindowsAlternative(item) ||
            options.VerifyLinuxBoot != NativeDiskCutoverOwnership.IsLinux(item)))
            throw new InvalidOperationException("Alternative disk backend requires the exact verified OS owner.");
        var disks = JsonSerializer.Deserialize<Disk[]>(item.DisksJson, Json)
            ?? throw new InvalidDataException("Queued disk list is missing.");
        if (item.VmId is not >= 100 || disks.Length is < 1 or > 256 ||
            !Regex.IsMatch(item.Name ?? "", @"^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$") ||
            new[] { item.CpuType, item.OsType, item.ScsiController }.Any(value =>
                value?.Any(c => char.IsControl(c) || c is ',' or ':') == true))
            throw new InvalidDataException("Queued destination hardware contains invalid configuration values.");
        var slots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var disk in disks)
        {
            NativeQcow2ProxmoxVmCreator.RequireSupportedDiskSlot(disk.Bus, disk.Index);
            if (!Regex.IsMatch(disk.Storage ?? "", @"^[A-Za-z0-9][A-Za-z0-9_-]*$") ||
                !slots.Add(disk.Bus + disk.Index))
                throw new InvalidDataException("Queued target storage or disk slot is invalid or duplicated.");
        }
        // Manual migrations only prepare a STOPPED destination. NIC setup is
        // the operator's responsibility; do not gate a completed RAW or VMDK
        // import on NIC mapping or guest network verification. Automatic Linux
        // migrations still require the exact saved destination NIC mapping.
        var expectedNicLines = manual ? null :
            NativeQcow2ProxmoxVmCreator.BuildNicLines(
                JsonSerializer.Deserialize<List<NativeQcow2ProxmoxVmCreator.Nic>>(item.NicsJson, Json)
                ?? throw new InvalidDataException("Queued NICs missing."));
        var owner = await NativeParallelOwnership.ReadOsLeaseAsync(db, item.Id, options.AttemptId, ct)
            ?? throw new InvalidOperationException("Disk backend has no exact native owner.");
        string leaseMode = NativeDiskCutoverOwnership.LeaseMode(item);
        if (owner.Token == Guid.Empty || owner.Mode != leaseMode ||
            (!manual && owner.Owner != NativeDiskCutoverOwnership.LinuxOwner(options.AttemptId)) ||
            (manual && owner.Token != options.ManualLeaseToken))
            throw new InvalidOperationException("Disk backend lost the exact original workflow owner.");
        string vmx = NativeMigrationMetadata.ReadText(sftp, ssh, options.AbsoluteVmxPathOnProxmox);
        var sources = NativeQcow2QueuedDiskSourceParser.Parse(item.DisksJson);
        var active = VmxActiveDiskReader.Read(vmx, options.AbsoluteVmxPathOnProxmox);
        NativeQcow2QueuedDiskSourceParser.RequireExactSourceSet(sources,
            active.Select(d => d.ActiveDescriptorPath).ToArray());
        NativeQcow2BootSourcePin.RequireQueuedPrimaryMatchesSource(vmx, item.Uefi, active, sources[0]);
        var metadata = sources.ToDictionary(path => path, path =>
            NativeQcow2SourceFileIdentityGuard.Verify(sftp, ssh, options.SourceDatastoreRoot, path),
            StringComparer.Ordinal);
        async Task AssertPinned(CancellationToken token)
        {
            if (!await NativeParallelOwnership.OwnsAsync(db, item.Id, options.AttemptId,
                owner.Token, leaseMode, owner.Owner, token))
                throw new InvalidOperationException("Original disk backend lease changed.");
            await assertSourceOff(token);
            if (NativeMigrationMetadata.ReadText(sftp, ssh, options.AbsoluteVmxPathOnProxmox) != vmx)
                throw new InvalidDataException("VMX attachments changed during disk cutover.");
        }
        void AssertMetadata()
        {
            foreach (var source in sources)
                if (NativeQcow2SourceFileIdentityGuard.Verify(sftp, ssh,
                    options.SourceDatastoreRoot, source).SourceMetadataSha256 != metadata[source].SourceMetadataSha256)
                    throw new InvalidDataException("Source VMDK metadata changed during disk cutover.");
        }
        NativeRawCutoverCoordinator.Completed? converted = null;
        if (item.OutputDiskModeAtQueue == 3)
        {
            await AssertPinned(ct);
            converted = await rawCoordinator.ConvertAfterShutdownAsync(
                item, AssertPinned, ct, options.AttemptId, options.SharedSnapshotProvider);
        }
        else
        {
            // Reference imports preserve the legacy descriptor convention;
            // reject layouts it cannot represent instead of selecting wrong bytes.
            foreach (var disk in disks)
            {
                var chain = VmdkSftpMetadataChainLoader.Load(sftp, options.SourceDatastoreRoot, disk.Source, maximumLayers: 1);
                var extent = chain.BaseToActive.Single().AllocatedGrains;
                if (extent.Count != 1 || extent[0].Kind != VmdkGrainKind.Data || extent[0].SourceFileOffset != 0 ||
                    extent[0].Length != chain.VirtualBytes || extent[0].SourceFilePath != disk.Source[..^5] + "-flat.vmdk")
                    throw new NotSupportedException("Existing VMDK import cannot represent this source flat extent.");
                string destination = $"/mnt/pve/{disk.Storage}/images/{item.VmId}/vm-{item.VmId}-disk-{disk.Index}.vmdk";
                if (sftp.Exists(destination)) throw new IOException("Existing descriptor destination is occupied.");
            }
        }
        AssertMetadata();
        await reports.RecordProgressAsync(item.Id, "Destination importing", "Importing the selected disks and VM configuration into Proxmox.", ct);
        await AssertPinned(ct);
        if (converted?.SharedSnapshotSource is not null)
            await importer.ExecuteWithSharedRawSnapshotAsync(item, converted.SharedSnapshotSource, ct);
        else
            await importer.ExecuteAsync(item, ct);
        if (converted is not null)
            await rawCoordinator.CompleteAfterImportAsync(item, converted, AssertPinned, ct);

        // Require published disk, boot hardware and stopped-state proof for
        // both routes; NIC identity is checked only on AUTOMATIC migration.
        var expected = new List<NativeQcow2AttemptJournalInspector.DiskInspection>();
        for (int i = 0; i < disks.Length; i++)
        {
            var disk = disks[i];
            string path = converted?.Raw?.Disks[i].PublishedPath ??
                $"/mnt/pve/{disk.Storage}/images/{item.VmId}/vm-{item.VmId}-disk-{disk.Index}.vmdk";
            NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, path);
            long bytes = sftp.GetAttributes(path).Size;
            if (bytes <= 0) throw new InvalidDataException("Published disk/descriptor is empty.");
            if (item.OutputDiskModeAtQueue == 0)
            {
                var descriptor = VmdkDescriptorMetadataReader.Parse(NativeMigrationMetadata.ReadText(sftp, ssh, path));
                if (descriptor.Extents.Count != 1 || descriptor.Extents[0].File != disk.Source[..^5] + "-flat.vmdk" ||
                    descriptor.Extents[0].FlatOffsetSectors != 0 || descriptor.VirtualBytes != metadata[disk.Source].VirtualBytes ||
                    !string.Equals(descriptor.CreateType, "monolithicFlat", StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrWhiteSpace(descriptor.ParentFileNameHint) ||
                    (descriptor.ParentCid is not null && !string.Equals(descriptor.ParentCid, "ffffffff", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Imported VMDK descriptor does not reference the exact source flat extent.");
            }
            expected.Add(new(i, path[(path.LastIndexOf('/') + 1)..], true, bytes, bytes, path,
                disk.Bus, disk.Index, metadata[disk.Source].VirtualBytes));
        }
        await reports.RecordProgressAsync(item.Id, "Destination preboot", "Checking imported Proxmox VM configuration.", ct);
        string config = NativeMigrationMetadata.ReadVmConfiguration(sftp, item.VmId!.Value);
        // Keep diagnostic inputs even if the following preboot guard rejects
        // them. Capturing context is not certification that the config is safe.
        if (!manual)
            await reports.RecordDestinationStartContextAsync(item, options.AttemptId,
                options.VerifiedProxmoxNode, config, ct).ConfigureAwait(false);
        var problems = NativeQcow2ProxmoxConfigurationReconciler.FindProblems(config, item.VmId!.Value, expected)
            .Concat(NativeQcow2ProxmoxConfigurationReconciler.FindBootHardwareProblems(config, item, disks[0].Storage)).ToArray();
        if (problems.Length != 0) throw new InvalidDataException("Destination configuration differs from queued disks/hardware: " + string.Join("; ", problems.Take(4)));
        if (!manual)
        {
            NativeQcow2ProxmoxConfigurationReconciler.RequireExpectedNicLines(config, expectedNicLines!,
                "Destination NIC mapping changed before first boot.");
        }
        using (var state = ssh.CreateCommand("qm status " + item.VmId.Value))
        {
            state.CommandTimeout = TimeSpan.FromSeconds(20);
            if (state.Execute().Trim() != "status: stopped" || state.ExitStatus != 0)
                throw new InvalidOperationException("Destination must be stopped before its first verified boot.");
        }
        // The retained-VMDK boot guard checks power just before qm start.
        // A stopped manual destination still needs an end-of-import check.
        if (converted is not null || manual)
            await AssertPinned(ct);
        AssertMetadata();
        if (converted is not null)
            await new NativeOntapCutoverSnapshotService().RequireStillPresentAsync(ontap, converted.RecoverySnapshot, ct);
        BareProx.Services.Proxmox.Migration.ProxmoxMigrationRegistration.RequireIdentity(ssh, item, ct);
        var legacy = options.LegacyWindowsSataBoot;
        string? dummy = null;
        NativeQcow2ProxmoxVmCreator.ConvertedDisk[]? legacyDisks = null;
        async Task RequireLegacyOwnerAsync(CancellationToken token)
        {
            var requireOwner = options.RequireDestinationOwner ??
                throw new InvalidOperationException("Server 2012 R2 boot requires an active destination owner.");
            await requireOwner(token).ConfigureAwait(false);
            await AssertPinned(token).ConfigureAwait(false);
            BareProx.Services.Proxmox.Migration.ProxmoxMigrationRegistration.RequireIdentity(ssh, item, token);
        }
        async Task RequireBootIdentityAsync(CancellationToken token)
        {
            await AssertPinned(token).ConfigureAwait(false);
            BareProx.Services.Proxmox.Migration.ProxmoxMigrationRegistration.RequireIdentity(ssh, item, token);
        }
        Task RecordLegacyStepAsync(string step, string message, CancellationToken token) =>
            reports.RecordProgressAsync(item.Id, step, message, token);

        if (legacy)
        {
            if (manual || !options.VerifyWindowsFirstBoot)
                throw new InvalidOperationException("Server 2012 R2 boot requires the native Windows workflow.");
            legacyDisks = expected.Select((disk, i) =>
                new NativeQcow2ProxmoxVmCreator.ConvertedDisk(
                    disks[i].Storage, disk.Filename, disks[i].Bus, disks[i].Index))
                .ToArray();
            dummy = await NativeLegacyWindowsBootHandoff.PrepareAsync(ssh, item.VmId.Value,
                options.VerifiedProxmoxNode, legacyDisks, RequireLegacyOwnerAsync, RecordLegacyStepAsync, ct)
                .ConfigureAwait(false);
        }
        if (options.OnDisksReady is not null)
            await options.OnDisksReady(ct).ConfigureAwait(false);
        if (manual)
            return new(Array.Empty<NativeQcow2AutomatedImportCoordinator.DiskResult>(),
                new(item.VmId.Value, TimeSpan.Zero, TimeSpan.Zero, "stopped"), converted);
        var requireGuestAgent = await reports.ShouldRequireGuestAgentAsync(item.Id, ct);
        await reports.RecordProgressAsync(item.Id, "Destination booting",
            requireGuestAgent ? "Starting Proxmox and waiting for QEMU Guest Agent."
                : "Starting Proxmox without selected guest agent installation.", ct);
        var booted = await boot.StartAndVerifyAsync(ssh, item.VmId.Value,
            legacy ? RequireLegacyOwnerAsync : RequireBootIdentityAsync,
            agentTimeout, ct, requireGuestAgent: requireGuestAgent);
        NativeLegacyWindowsBootSwitch? legacySwitch = null;
        if (legacy)
        {
            var handoff = await NativeLegacyWindowsBootHandoff.CompleteAsync(ssh, item.VmId.Value,
                options.VerifiedProxmoxNode, legacyDisks!, dummy, boot, agentTimeout,
                RequireLegacyOwnerAsync, RecordLegacyStepAsync, ct).ConfigureAwait(false);
            booted = handoff.Boot;
            legacySwitch = handoff.Switch;
        }
        await reports.RecordProgressAsync(item.Id,
            requireGuestAgent ? "Destination agent verified" : "Destination running",
            requireGuestAgent ? "Proxmox VM is running and its agent responded."
                : "Proxmox VM running; Windows OS and network health unverified.", ct);
        if ((options.VerifyLinuxBoot && deferNetworkVerification) ||
            (options.VerifyWindowsFirstBoot && !await reports.ShouldVerifyGuestNetworkAsync(item.Id, ct)))
        {
            await AssertPinned(ct);
            await reports.RecordDestinationBootVerifiedAsync(item.Id, booted, ct);
            return new(Array.Empty<NativeQcow2AutomatedImportCoordinator.DiskResult>(), booted, converted, LegacyWindowsBoot: legacySwitch);
        }
        var observed = await NativeGuestCompletionPolicy.ObserveAsync(
            () => network.VerifyAsync(ssh, item.VmId.Value, expectedNics, networkTimeout, ct),
            ssh, item.VmId.Value, "Guest network", ct);
        await AssertPinned(ct);
        await reports.RecordDestinationBootVerifiedAsync(item.Id, booted, ct);
        if (observed.Result is not null)
            await reports.RecordGuestNetworkVerifiedAsync(item.Id, observed.Result, ct);
        else
            await reports.RecordPostBootWarningAsync(item.Id, item.VmId.Value,
                "Guest network", observed.Warning!, ct);
        return new(Array.Empty<NativeQcow2AutomatedImportCoordinator.DiskResult>(), booted,
            converted, FirstBootWarning: observed.Warning, LegacyWindowsBoot: legacySwitch);
    }

    public async Task RecordGuestVerifiedAsync(MigrationQueueItem item,
        NativeQcow2MigrationExecutionFlow.Completed completed, Guid attempt, CancellationToken ct,
        bool requireGuestAgent = true)
    {
        var clone = completed.ClonedDisks;
        if (clone is null) return; // Use existing VMDKs creates no clone cleanup.
        if (clone.SharedSnapshotSource is not null)
        {
            // Shared ONTAP snapshots can only be retired through the
            // exact all-member group cleanup worker, never from this
            // legacy per-VM guest-success receipt.
            await clone.SharedSnapshotSource.RequireAuthorizedAsync(ct);
            return;
        }
        if (!NativeDiskCutoverOwnership.IsNativeAlternative(item) || clone.QueueId != item.Id || clone.AttemptId != attempt ||
            !await NativeParallelOwnership.OwnsAsync(db, item.Id, attempt, clone.LeaseToken,
                NativeDiskCutoverOwnership.LeaseMode(item), NativeDiskCutoverOwnership.LinuxOwner(attempt), ct))
            throw new InvalidOperationException("Guest verification no longer owns the original cloned disks.");
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow, Level = "Info",
            Step = NativeOntapSnapshotCleanupWorker.Qcow2ReadyStep,
            Message = !requireGuestAgent
                ? "Proxmox running without selected guest agent; Windows health not verified. Cleanup still requires durable Done."
                : completed.FirstBootWarning is null
                    ? "Guest OS and network verified after selected disk cutover; final snapshot cleanup still requires durable Done."
                    : "Proxmox running and QGA responsive; guest checks have warnings. Final snapshot cleanup still requires durable Done. " + completed.FirstBootWarning,
            DataJson = JsonSerializer.Serialize(clone.RecoverySnapshot)
        });
        await db.SaveChangesAsync(ct);
    }
}


