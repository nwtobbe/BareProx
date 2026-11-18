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

// BareProx — consolidated native source/boot integrity and ONTAP sessions.
// Individual namespace scopes preserve original imports and declarations.


// ===== NativeQcow2BootSourcePin.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Guards
{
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
using System.Text.RegularExpressions;


/// <summary>
/// Bind the queued boot disk to an attached VMware source and compatible
/// firmware. Destination boot priority comes from the queue, as in the working
/// master importer; VMware bios/efi bootOrder and hddOrder do not override it.
/// No VMware settings are changed.
/// </summary>
public static class NativeQcow2BootSourcePin
{
    private static readonly Regex VmProperty = new(
        @"^[ \t]*(?<name>firmware)[ \t]*=[ \t]*""(?<value>[^""\r\n]*)""[ \t]*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase |
        RegexOptions.CultureInvariant);
    public static void RequireQueuedPrimaryMatchesSource(
        string vmxText, bool uefi,
        IReadOnlyList<VmxActiveDiskReader.ActiveDisk> active,
        string queuedPrimaryDescriptor)
    {
        ArgumentNullException.ThrowIfNull(vmxText);
        ArgumentNullException.ThrowIfNull(active);
        if (active.Count is < 1 or > 256 ||
            string.IsNullOrWhiteSpace(queuedPrimaryDescriptor))
            throw new InvalidDataException("Cannot prove native primary boot disk.");

        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in vmxText.Split('\n'))
        {
            var parsed = VmProperty.Match(line.TrimEnd('\r'));
            if (!parsed.Success)
            {
                // Firmware compatibility is source evidence. VMware firmware
                // boot-priority properties are not destination queue policy.
                if (Regex.IsMatch(line.TrimStart(),
                    @"^firmware\s*=",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    throw new InvalidDataException("Malformed VMware VMX firmware property.");
                continue;
            }
            if (!properties.TryAdd(parsed.Groups["name"].Value,
                parsed.Groups["value"].Value))
                throw new InvalidDataException("Duplicate VMware VMX firmware property.");
        }

        if (properties.TryGetValue("firmware", out var firmware))
        {
            string expected = uefi ? "efi" : "bios";
            if (!firmware.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "VMware firmware differs from the queued Proxmox BIOS/UEFI configuration.");
        }
        else if (uefi)
        {
            throw new InvalidDataException(
                "VMware UEFI boot was requested but VMX does not explicitly prove EFI firmware.");
        }

        var known = new Dictionary<string, VmxActiveDiskReader.ActiveDisk>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var disk in active)
        {
            string address = disk.Bus + disk.Controller + ":" + disk.Slot;
            if (!known.TryAdd(address, disk))
                throw new InvalidDataException("VMware has duplicate source disk addresses.");
        }

        var queuedPrimary = active.SingleOrDefault(x =>
            string.Equals(x.ActiveDescriptorPath, queuedPrimaryDescriptor,
                StringComparison.Ordinal));
        if (queuedPrimary is null)
            throw new InvalidDataException(
                "Queued first disk does not correspond to a powered-off VMware attachment.");

        // The queue selects the destination boot disk. The target writer
        // emits its boot line and the final Proxmox reconciler verifies that
        // it refers to a published attached disk. Do not use VMware NVRAM/VMX
        // boot-priority settings as another authority over the saved plan.
    }
}
}

// ===== NativeQcow2PreBootGuard.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Guards
{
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
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using Renci.SshNet;


/// <summary>
/// Non-destructive, final destination gate immediately before the FIRST
/// Proxmox boot. Validates journal completion, every published disk's size and
/// resolved host path, exact disk bus/slot inventory, boot order and stopped
/// guest state. Never resumes a failed attempt or mutates either VM.
/// </summary>
public static class NativeQcow2PreBootGuard
{
    public static async Task RequireReadyAsync(
        MigrationQueueItem item,
        NativeQcow2CutoverService.Options options,
        SftpClient connectedSftp,
        SshClient connectedSsh,
        HttpClient authenticatedOntap,
        Func<CancellationToken, Task> confirmVmwarePoweredOff,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authenticatedOntap);
        ArgumentNullException.ThrowIfNull(confirmVmwarePoweredOff);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(connectedSftp);
        ArgumentNullException.ThrowIfNull(connectedSsh);
        if (!connectedSftp.IsConnected || !connectedSsh.IsConnected ||
            item.VmId is not > 0 || options.AttemptId == Guid.Empty)
            throw new InvalidOperationException("Native pre-boot identity or Proxmox connection is invalid.");
        ct.ThrowIfCancellationRequested();
        using var queue = JsonDocument.Parse(item.DisksJson);
        if (queue.RootElement.ValueKind != JsonValueKind.Array ||
            queue.RootElement.GetArrayLength() is < 1 or > 256)
            throw new InvalidDataException("Queued source disk inventory is incomplete.");

        var first = queue.RootElement[0];
        if (first.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("First queued disk is invalid.");
        string? storage = null;
        foreach (var p in first.EnumerateObject())
        {
            if (!p.Name.Equals("Storage", StringComparison.OrdinalIgnoreCase))
                continue;
            if (storage is not null || p.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("First queued disk storage is repeated or malformed.");
            storage = p.Value.GetString();
        }
        if (storage is null)
            throw new InvalidDataException("First queued disk storage is missing.");
        var paths = NativeQcow2AttemptPaths.Create(item.VmId.Value, 0,
            storage, options.AttemptId);
        string directory = paths.Published[..paths.Published.LastIndexOf('/')];
        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
            connectedSsh, directory);

        NativeSharedSnapshotSource? sharedSource = null;
        if (options.SharedSnapshotProvider is not null)
        {
            sharedSource = await options.SharedSnapshotProvider(
                item.Id, authenticatedOntap, confirmVmwarePoweredOff, ct);
            if (sharedSource.QueueId != item.Id)
                throw new InvalidDataException(
                    "Native preboot shared snapshot belongs to another VM.");
            await sharedSource.RequireAuthorizedAsync(ct);
        }
        var inspection = NativeQcow2AttemptJournalInspector.Inspect(
            connectedSftp, directory, item.VmId.Value, options.AttemptId, sharedSource);
        if (inspection.Journal.Status != NativeQcow2AttemptJournal.Phase.VmConfigured ||
            inspection.Disks.Count != queue.RootElement.GetArrayLength() ||
            inspection.Problems.Count != 0)
            throw new InvalidDataException(
                "Destination journal is incomplete or disagrees with the published disks.");

        foreach (var storageId in inspection.Disks
                     .Select(d => d.PublishedSftpPath)
                     .Where(p => !string.IsNullOrWhiteSpace(p))
                     .Select(p => p!["/mnt/pve/".Length..
                         p!.IndexOf("/images/", StringComparison.Ordinal)])
                     .Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            NativeQcow2DestinationStoragePreflight.RequireReady(
                connectedSsh, storageId, ct);
        }

        foreach (var disk in inspection.Disks)
        {
            ct.ThrowIfCancellationRequested();
            if (!disk.PublishedFileExists || disk.PublishedSftpPath is null ||
                disk.ExpectedPublishedFileBytes is not > 0 ||
                disk.PublishedFileBytes != disk.ExpectedPublishedFileBytes)
                throw new InvalidDataException(
                    $"Destination disk {disk.Index} is absent, truncated or lacks size evidence.");
            NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
                connectedSsh, disk.PublishedSftpPath);
            NativeQcow2PublishedHeaderGuard.RequireStandaloneHeader(
                connectedSftp, disk.PublishedSftpPath,
                disk.ExpectedPublishedFileBytes.Value,
                disk.ExpectedVirtualBytes ?? throw new InvalidDataException(
                    "Native disk receipt lacks the guest virtual capacity."));
        }

        string configPath = "/etc/pve/qemu-server/" + item.VmId.Value + ".conf";
        if (!connectedSftp.Exists(configPath))
            throw new InvalidDataException("Proxmox VM configuration disappeared before boot.");
        using (var file = connectedSftp.OpenRead(configPath))
        {
            if (file.Length <= 0 || file.Length > 1024 * 1024)
                throw new InvalidDataException("Proxmox VM configuration size is invalid.");
            var bytes = new byte[checked((int)file.Length)];
            file.ReadExactly(bytes);
            if (Array.IndexOf(bytes, (byte)0) >= 0)
                throw new InvalidDataException("Proxmox VM configuration contains binary data.");
            var config = Encoding.UTF8.GetString(bytes);
            var problems = NativeQcow2ProxmoxConfigurationReconciler.FindProblems(
                config, item.VmId.Value, inspection.Disks);
            problems = problems.Concat(
                NativeQcow2ProxmoxConfigurationReconciler.FindBootHardwareProblems(
                    config, item, storage)).ToArray();
            if (problems.Count != 0)
                throw new InvalidDataException(
                    "Proxmox boot hardware configuration changed before first boot: " +
                    string.Join("; ", problems.Take(4)));

            // Manual QCOW2 conversion only prepares a STOPPED Proxmox VM:
            // operators own destination NIC configuration and its later
            // guest network tests. The automated/native boot workflow must
            // still verify every configured NIC against the approved plan.
            if (!NativeDiskCutoverOwnership.IsManual(item))
            {
                var nics = JsonSerializer.Deserialize<
                    List<NativeQcow2ProxmoxVmCreator.Nic>>(
                    string.IsNullOrWhiteSpace(item.NicsJson) ? "[]" : item.NicsJson,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException("Queued native NIC inventory is invalid.");
                var expectedNics = NativeQcow2ProxmoxVmCreator.BuildNicLines(nics);
                NativeQcow2ProxmoxConfigurationReconciler.RequireExpectedNicLines(config,
                    expectedNics, "Proxmox network controller or bridge changed before native first boot.");
            }
        }

        // Another operator could remove an ISO after conversion. A boot
        // that depended on that media must not start with a stale path.
        NativeQcow2DestinationMediaPreflight.RequireAvailable(
            item, connectedSftp, connectedSsh, ct);

        ct.ThrowIfCancellationRequested();
        using var state = connectedSsh.CreateCommand("qm status " + item.VmId.Value);
        state.CommandTimeout = TimeSpan.FromSeconds(20);
        var response = state.Execute().Trim();
        if (state.ExitStatus != 0 ||
            !response.Equals("status: stopped", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Proxmox VM was not proven stopped before native first boot.");

        // The journal receipt alone is NOT evidence that the final VMware
        // recovery snapshot still exists on ONTAP. Require a live lookup of
        // its exact UUID and volume, then recheck VMware source power state
        // immediately before releasing the first-boot gate.
        var receipt = inspection.Journal.RecoverySnapshot ??
            throw new InvalidDataException(
                "Native pre-boot cannot prove the final ONTAP recovery snapshot.");
        if (receipt.VolumeUuid != options.ExpectedOntapVolumeUuid)
            throw new InvalidDataException(
                "Recorded recovery snapshot references a different ONTAP volume.");
        await new NativeOntapCutoverSnapshotService().RequireStillPresentAsync(
            authenticatedOntap, receipt, ct).ConfigureAwait(false);
        await confirmVmwarePoweredOff(ct).ConfigureAwait(false);

        // Check that VMware still exposes the exact original active VMDKs,
        // then reread the complete descriptor/CID/sparse-grain metadata for
        // every journaled disk. The conversion path pinned these identities
        // and fingerprints, but a mutation after VM configuration must not
        // escape the final FIRST-BOOT gate. Only source metadata is read.
        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
            connectedSsh, options.AbsoluteVmxPathOnProxmox);
        using var vmxStream = connectedSftp.OpenRead(
            options.AbsoluteVmxPathOnProxmox);
        if (vmxStream.Length is <= 0 or > 1024 * 1024)
            throw new InvalidDataException(
                "Source VMX is missing or too large for final first-boot proof.");
        var vmxBytes = new byte[checked((int)vmxStream.Length)];
        vmxStream.ReadExactly(vmxBytes);
        if (Array.IndexOf(vmxBytes, (byte)0) >= 0)
            throw new InvalidDataException(
                "Source VMX contains unexpected binary data.");
        string vmxText = Encoding.UTF8.GetString(vmxBytes);
        var sourceDisks = VmxActiveDiskReader.Read(
            vmxText, options.AbsoluteVmxPathOnProxmox);
        if (sourceDisks.Count != inspection.Journal.PublishedDisks.Count)
            throw new InvalidDataException(
                "VMware source attachment count differs from native cutover receipts.");
        var remaining = new HashSet<string>(
            sourceDisks.Select(x => x.ActiveDescriptorPath), StringComparer.Ordinal);
        foreach (var disk in inspection.Journal.PublishedDisks)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(disk.ActiveVmdkDescriptor) ||
                string.IsNullOrWhiteSpace(disk.SourceMetadataSha256) ||
                !remaining.Remove(disk.ActiveVmdkDescriptor))
                throw new InvalidDataException(
                    "Published native QCOW2 source descriptor no longer matches the powered-off VMware VMX.");
            var current = NativeQcow2SourceFileIdentityGuard.Verify(
                connectedSftp, connectedSsh, options.SourceDatastoreRoot,
                disk.ActiveVmdkDescriptor);
            if (!string.Equals(current.SourceMetadataSha256,
                    disk.SourceMetadataSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "VMware snapshot-chain CID, grain ownership, physical paths or offsets changed since QCOW2 conversion.");
        }
        if (remaining.Count != 0)
            throw new InvalidDataException(
                "VMware has a source disk absent from the native QCOW2 receipts.");
        NativeQcow2BootSourcePin.RequireQueuedPrimaryMatchesSource(
            vmxText, item.Uefi, sourceDisks,
            inspection.Journal.PublishedDisks[0].ActiveVmdkDescriptor!);

        // The full VMware grain-table reread may take substantial time on
        // a deep snapshot chain. Do not rely on the target-stopped and
        // ONTAP-snapshot proofs collected before that scan: both are
        // rechecked immediately before the caller may issue 'qm start'.
        await new NativeOntapCutoverSnapshotService().RequireStillPresentAsync(
            authenticatedOntap, receipt, ct).ConfigureAwait(false);
        using var finalState = connectedSsh.CreateCommand("qm status " + item.VmId.Value);
        finalState.CommandTimeout = TimeSpan.FromSeconds(20);
        string finalStatus = finalState.Execute().Trim();
        if (finalState.ExitStatus != 0 ||
            !string.Equals(finalStatus, "status: stopped", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Proxmox VM power state changed during final VMware source re-verification.");
        await confirmVmwarePoweredOff(ct).ConfigureAwait(false);
    }
}
}

// ===== NativeQcow2PublishedHeaderGuard.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Guards
{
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
using System.Buffers.Binary;
using System.IO;
using Renci.SshNet;


/// <summary>
/// Bounded read-only FIRST-BOOT guard for a published QCOW2 disk. Validates
/// immutable high-level image identity even when another process replaces
/// a published image with a same-sized, unrelated QCOW2 after conversion.
/// This is NOT a substitute for full structural/byte integrity validation
/// performed on the attempt-owned .partial file before publication.
/// </summary>
public static class NativeQcow2PublishedHeaderGuard
{
    private const long ClusterBytes = Qcow2StandaloneMetadataWriter.ClusterBytes;
    private const uint Magic = 0x514649fb;

    public static void RequireStandaloneHeader(SftpClient connectedSftp,
        string publishedSftpPath, long expectedFileLength,
        long expectedGuestVirtualBytes)
    {
        ArgumentNullException.ThrowIfNull(connectedSftp);
        if (!connectedSftp.IsConnected ||
            string.IsNullOrWhiteSpace(publishedSftpPath) ||
            !publishedSftpPath.StartsWith('/') ||
            expectedFileLength < ClusterBytes ||
            expectedGuestVirtualBytes <= 0)
            throw new InvalidDataException(
                "Native QCOW2 final header has no verified disk context.");
        using var stream = connectedSftp.OpenRead(publishedSftpPath);
        if (stream.Length != expectedFileLength ||
            stream.Length % ClusterBytes != 0)
            throw new InvalidDataException(
                "Published native QCOW2 differs in physical file length.");
        Span<byte> header = stackalloc byte[104];
        stream.ReadExactly(header);

        // Use static methods with an explicit span argument: a stackalloc
        // Span<byte> must not be captured by a nested function closure.
        static uint U32(ReadOnlySpan<byte> bytes, int offset) =>
            BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
        static ulong U64(ReadOnlySpan<byte> bytes, int offset) =>
            BinaryPrimitives.ReadUInt64BigEndian(bytes.Slice(offset, 8));
        if (U32(header, 0) != Magic || U32(header, 4) != 3 ||
            U64(header, 8) != 0 || U32(header, 16) != 0 || // no backing filename
            U32(header, 20) != 16 || U64(header, 24) != (ulong)expectedGuestVirtualBytes ||
            U32(header, 32) != 0 || // no encryption
            U32(header, 60) != 0 || U64(header, 64) != 0 || // no QCOW2 snapshots
            U64(header, 72) != 0 || U64(header, 80) != 0 || U64(header, 88) != 0 ||
            U32(header, 96) != 4 || U32(header, 100) != 104)
            throw new InvalidDataException(
                "Published QCOW2 is not the expected standalone v3 disk.");

        uint l1Entries = U32(header, 36);
        ulong l1 = U64(header, 40), table = U64(header, 48);
        uint tableClusters = U32(header, 56);
        ulong l1EntriesExpected = checked((ulong)(
            (expectedGuestVirtualBytes - 1) /
            (ClusterBytes * (ClusterBytes / 8L)) + 1));
        // Our standalone writer places L1 immediately after the header
        // cluster and the refcount table immediately after L1. Its compact
        // refcount table has exactly one entry for each 32768 physical
        // clusters (16-bit refcounts). Check this geometry, not merely
        // alignment, to reject foreign same-sized QCOW2 layouts.
        ulong l1Clusters = (l1EntriesExpected - 1) / (ulong)(ClusterBytes / 8) + 1;
        ulong expectedTable = (1 + l1Clusters) * (ulong)ClusterBytes;
        ulong physicalClusters = (ulong)(expectedFileLength / ClusterBytes);
        ulong expectedRefcountBlocks =
            (physicalClusters - 1) / (ulong)(ClusterBytes / 2) + 1;
        ulong expectedRefcountTableClusters =
            (expectedRefcountBlocks - 1) / (ulong)(ClusterBytes / 8) + 1;
        if (l1EntriesExpected > uint.MaxValue ||
            l1Entries != l1EntriesExpected ||
            l1 != (ulong)ClusterBytes ||
            table != expectedTable ||
            tableClusters != expectedRefcountTableClusters ||
            tableClusters == 0 ||
            table >= (ulong)expectedFileLength ||
            (ulong)expectedFileLength - table <
                (ulong)tableClusters * (ulong)ClusterBytes)
            throw new InvalidDataException(
                "Published QCOW2 L1/refcount metadata pointers differ from the expected native writer layout.");
    }
}
}
