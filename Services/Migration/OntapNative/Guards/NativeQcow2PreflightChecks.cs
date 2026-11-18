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

// BareProx — mechanical consolidation of NFS/ONTAP and native preflight helpers.
// Per-source namespace blocks preserve original using scopes and declarations.


// ===== NativeQcow2BatchPreflight.cs (original declarations) =====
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


/// <summary>
/// Fail-closed validation of a multi-disk native conversion request before
/// the first QCOW2 partial file is created. This prevents a VM with several
/// disks from overwriting its own staged or published output.
/// </summary>
public static class NativeQcow2BatchPreflight
{
    public static void Validate(
        int? vmid,
        IReadOnlyList<NativeQcow2AutomatedImportCoordinator.DiskRequest> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);
        if (vmid is null or <= 0 || disks.Count is < 1 or > 256)
            throw new InvalidDataException("Valid VMID and 1-256 disks are required.");

        Guid? batchAttemptId = null;
        var published = new HashSet<string>(StringComparer.Ordinal);
        var partials = new HashSet<string>(StringComparer.Ordinal);
        var slots = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < disks.Count; i++)
        {
            var item = disks[i] ?? throw new InvalidDataException("Null disk request.");
            var c = item.Conversion ?? throw new InvalidDataException("Missing conversion input.");
            var d = item.ProxmoxDisk ?? throw new InvalidDataException("Missing Proxmox disk mapping.");
            NativeQcow2ProxmoxVmCreator.RequireSupportedDiskSlot(d.Bus, d.Slot);
            if (item.MaximumFallbackBytes != 0 || c.CloneJobTimeout <= TimeSpan.Zero ||
                c.VerifiedCommonOntapVolumeUuid == Guid.Empty ||
                c.ConfirmedOntapCloneBlockBytes != OntapSubfileCloneClient.FileCloneBlockBytes)
                throw new InvalidDataException("Native QCOW2 requires clone-only conversion; SFTP disk-data fallback is disabled.");

            // Both paths must be generated for this exact VM/disk/storage
            // and share one attempt ID across the complete disk batch.
            var diskAttemptId = NativeQcow2AttemptPaths.RequireExpectedPaths(
                vmid.Value, i, d.Storage,
                c.DestinationSftpPartialPath, c.DestinationSftpPublishedPath);
            if (batchAttemptId is Guid expectedAttemptId &&
                expectedAttemptId != diskAttemptId)
                throw new InvalidDataException(
                    "Native QCOW2 disk batch mixes different attempt identities.");
            batchAttemptId ??= diskAttemptId;
            if (!string.Equals(d.PublishedFilename,
                    $"vm-{vmid.Value}-disk-{i}.qcow2", StringComparison.Ordinal))
                throw new InvalidDataException(
                    "Native QCOW2 published filename does not match the disk index.");

            if (!published.Add(c.DestinationSftpPublishedPath) ||
                !partials.Add(c.DestinationSftpPartialPath) ||
                !slots.Add(d.Bus + ":" + d.Slot) ||
                string.IsNullOrWhiteSpace(d.Storage) ||
                !d.PublishedFilename.StartsWith($"vm-{vmid.Value}-disk-", StringComparison.Ordinal))
                throw new InvalidDataException("Overlapping native disk targets or duplicate Proxmox slots.");
        }

        if (published.Overlaps(partials))
            throw new InvalidDataException("A QCOW2 partial path collides with another disk's published path.");
    }
}
}

// ===== NativeQcow2Preflight.cs (original declarations) =====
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


/// <summary>
/// Mandatory fail-closed input guards independent of migration settings/UI.
/// This is a preflight of geometry and mapped physical data, not ONTAP
/// authentication or source provenance. Those require external verification.
/// </summary>
public static class NativeQcow2Preflight
{
    public sealed record Summary(long VirtualBytes, long MappedDataBytes,
        long ZeroBytes, int SourceLayerCount, int PhysicalFileCount);

    public static Summary Validate(IReadOnlyList<VmdkLayerMetadata> chain)
    {
        if (chain is null || chain.Count == 0)
            throw new InvalidOperationException("Missing VMDK parent chain.");

        var resolved = VmdkFlatExtentResolver.Resolve(chain);
        return ValidateResolved(resolved, chain[0].VirtualSizeBytes, chain.Count);
    }

    /// <summary>
    /// Validate an already-resolved flat VMDK map. Used by source and
    /// pre-GuestPrep fallback audits to avoid resolving a large extent
    /// list twice, without bypassing any coverage/zero/data checks.
    /// </summary>
    public static Summary ValidateResolved(
        IReadOnlyList<ResolvedGuestExtent> resolved, long expected,
        int sourceLayerCount = 1)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        if (expected <= 0 || sourceLayerCount != 1)
            throw new InvalidDataException(
                "Snapshot-free VMDK preflight requires one positive-size layer.");
        long covered = 0, data = 0, zero = 0;
        var physical = new HashSet<string>(StringComparer.Ordinal);
        foreach (var extent in resolved)
        {
            if (extent.GuestOffset != covered || extent.Length <= 0)
                throw new InvalidDataException("VMDK resolved map has invalid coverage.");
            covered = checked(covered + extent.Length);
            if (extent.Kind == ResolvedExtentKind.Data)
            {
                if (string.IsNullOrWhiteSpace(extent.SourceFilePath) ||
                    extent.SourceFileOffset < 0)
                    throw new InvalidDataException("Unresolved VMDK physical data offset.");
                physical.Add(extent.SourceFilePath);
                data = checked(data + extent.Length);
            }
            else if (extent.Kind == ResolvedExtentKind.Zero)
            {
                zero = checked(zero + extent.Length);
            }
            else throw new NotSupportedException("Unknown resolved VMDK extent kind.");
        }
        if (covered != expected || checked(data + zero) != expected)
            throw new InvalidDataException("VMDK source coverage is incomplete.");
        return new Summary(expected, data, zero, sourceLayerCount, physical.Count);
    }
}
}

// ===== NativeQcow2DestinationStoragePreflight.cs (original declarations) =====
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
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Renci.SshNet;


/// <summary>
/// Proves the selected destination NFS storage is ACTIVE and enabled for VM
/// images on the actual Proxmox node. This is an additional read-only
/// eligibility check after ONTAP NFS/volume mapping and before cutover.
/// </summary>
public static class NativeQcow2DestinationStoragePreflight
{
    private static readonly Regex StorageId = new(
        "^[A-Za-z][A-Za-z0-9_-]{0,63}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static void RequireReady(
        SshClient connectedSsh, string storageId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedSsh);
        if (!connectedSsh.IsConnected || !StorageId.IsMatch(storageId ?? ""))
            throw new InvalidOperationException(
                "Native destination storage proof requires a selected Proxmox node and safe storage ID.");
        ct.ThrowIfCancellationRequested();

        // Proxmox pvesm status supports all three filters. An inactive,
        // disabled or non-images storage is absent from its filtered table.
        // The storage ID contains no whitespace or shell metacharacters.
        using var command = connectedSsh.CreateCommand(
            "pvesm status --storage " + storageId +
            " --enabled 1 --content images");
        command.CommandTimeout = TimeSpan.FromSeconds(30);
        string output = command.Execute();
        if (command.ExitStatus != 0 || output.Length > 256 * 1024)
            throw new IOException(
                "Proxmox could not verify the selected NFS VM-images datastore.");
        var records = output.Split('\n',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var matches = records.Skip(1).Select(line =>
                line.Split((char[]?)null,
                    StringSplitOptions.RemoveEmptyEntries))
            .Where(fields => fields.Length >= 3 &&
                string.Equals(fields[0], storageId, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length != 1 ||
            !matches[0][2].Equals("active", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Selected Proxmox storage is inactive, disabled, unavailable, or not enabled for VM images.");
        ct.ThrowIfCancellationRequested();
    }
}
}

// ===== NativeQcow2DestinationMediaPreflight.cs (original declarations) =====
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
using System.IO;
using System.Threading;
using BareProx.Models;
using Renci.SshNet;


/// <summary>
/// Read-only, selected-node check for the requested boot-driver ISO. Proxmox
/// resolves storage-specific ISO volids via pvesm, rather than guessing that
/// every storage lives under /var/lib/vz. No mounting, file creation or
/// change to Proxmox storage is performed.
/// </summary>
public static class NativeQcow2DestinationMediaPreflight
{
    public static void RequireAvailable(MigrationQueueItem vm,
        SftpClient connectedSftp, SshClient connectedSsh, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(connectedSftp);
        ArgumentNullException.ThrowIfNull(connectedSsh);
        var volid = NativeQcow2ProxmoxVmCreator.GetRequestedIsoVolid(vm);
        if (volid is null) return;
        if (!connectedSftp.IsConnected || !connectedSsh.IsConnected)
            throw new InvalidOperationException(
                "Native media proof requires connected Proxmox SFTP and SSH.");
        ct.ThrowIfCancellationRequested();

        // GetRequestedIsoVolid permits only a confirmed Proxmox storage ID
        // and ASCII alphanumeric, dot, underscore, hyphen and slash in the
        // ISO path, without traversal, shell punctuation or control chars.
        // Consequently the unquoted volid is safe as exactly one CLI token.
        using var command = connectedSsh.CreateCommand("pvesm path " + volid);
        command.CommandTimeout = TimeSpan.FromSeconds(30);
        var resolved = command.Execute().Trim();
        if (command.ExitStatus != 0 || resolved.Length == 0 ||
            resolved.Length > 4096 || !resolved.StartsWith('/') ||
            resolved.Contains('\n') || resolved.Contains('\r') ||
            resolved.Contains('\0') || resolved.Contains('\\'))
            throw new IOException(
                "Proxmox could not resolve the requested native migration VirtIO ISO volume.");

        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
            connectedSsh, resolved);
        if (!connectedSftp.Exists(resolved) ||
            connectedSftp.GetAttributes(resolved).Size <= 0)
            throw new FileNotFoundException(
                "Required native migration VirtIO ISO is absent or empty on selected Proxmox node.");
        // Directory metadata can report a nonzero size too. Confirm that
        // the Proxmox-resolved volume is truly a regular file, not merely
        // a canonical directory or special filesystem object.
        static string Quote(string path) =>
            "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        using var regular = connectedSsh.CreateCommand(
            "/usr/bin/test -f " + Quote(resolved));
        regular.CommandTimeout = TimeSpan.FromSeconds(15);
        regular.Execute();
        if (regular.ExitStatus != 0)
            throw new InvalidDataException(
                "Proxmox VirtIO installation media does not resolve to a regular ISO file.");
        ct.ThrowIfCancellationRequested();
    }
}
}

// ===== NativeQcow2LegacyOnlyAdmissionGuard.cs (original declarations) =====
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
using BareProx.Models;


/// <summary>
/// Admission check for the standalone legacy Windows staging controller.
/// That controller must reject native-selected queue items rather than
/// silently staging them through the legacy Windows-only path. Native jobs
/// belong to the shared native dispatcher, subject to saved cluster settings
/// and the independent source/route safety checks.
/// </summary>
public static class NativeQcow2LegacyOnlyAdmissionGuard
{
    public static string? RejectNativeRequests(
        IReadOnlyCollection<MigrationQueueItem> queuedItems)
    {
        ArgumentNullException.ThrowIfNull(queuedItems);

        foreach (var item in queuedItems)
        {
            if (item is null)
                return "Malformed automated queue entry.";
            try
            {
                BareProx.Services.Migration.Planning.Policies.MigrationQueuedFormat.Resolve(
                    item.OutputDiskModeAtQueue, item.NativeQcow2SelectedAtQueue);
            }
            catch (InvalidOperationException ex) { return ex.Message; }
            // This is exclusively the LEGACY Windows queue owner. An
            // explicit native opt-in can never be interpreted as legacy
            // even when a stale or externally changed snapshot says false.
            if (item.NativeQcow2Override == true)
                return "VMID " + item.VmId +
                    " explicitly requests ONTAP-native conversion. The legacy Windows dispatcher refuses this route.";

            // Once a VM was queued, a later settings change must not
            // change its conversion route. The snapshot is authoritative.
            bool nativeRequested = item.NativeQcow2SelectedAtQueue;
            // Historic, manually created or externally modified native
            // requests must never be silently routed to the legacy executor.
            if (nativeRequested)
                return "VMID " + item.VmId +
                    " requests ONTAP-native conversion. Use the shared native " +
                    "migration dispatcher; standalone legacy staging cannot " +
                    "claim or process this item.";
        }
        return null;
    }
}
}
