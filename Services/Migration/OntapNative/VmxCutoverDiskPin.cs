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
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Pins the active VMDK filenames from the powered-off VMware VMX. Rechecks
/// the current VMX attachments before each native clone phase, preventing a
/// pre-staging or stale base VMDK from being mistaken for the final delta.
/// </summary>
public sealed class VmxCutoverDiskPin
{
    private readonly Func<CancellationToken, Task> _confirmPoweredOff;
    private readonly Func<CancellationToken, Task<string>> _readVmx;
    private readonly string _vmxPath;
    private IReadOnlyList<VmxActiveDiskReader.ActiveDisk>? _pinned;

    public VmxCutoverDiskPin(string verifiedAbsoluteVmxPath,
        Func<CancellationToken, Task> confirmPoweredOff,
        Func<CancellationToken, Task<string>> readFinalVmxText)
    {
        if (string.IsNullOrWhiteSpace(verifiedAbsoluteVmxPath) ||
            !verifiedAbsoluteVmxPath.StartsWith('/'))
            throw new ArgumentException("Verified absolute VMX path required.");
        _vmxPath = verifiedAbsoluteVmxPath;
        _confirmPoweredOff = confirmPoweredOff ??
            throw new ArgumentNullException(nameof(confirmPoweredOff));
        _readVmx = readFinalVmxText ??
            throw new ArgumentNullException(nameof(readFinalVmxText));
    }

    public async Task<IReadOnlyList<VmxActiveDiskReader.ActiveDisk>> PinAsync(
        IReadOnlyList<NativeQcow2AutomatedImportCoordinator.DiskRequest> requested,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requested);
        if (_pinned is not null)
            throw new InvalidOperationException("VMware cutover disk set already pinned.");
        await _confirmPoweredOff(ct).ConfigureAwait(false);
        var disks = VmxActiveDiskReader.Read(await _readVmx(ct).ConfigureAwait(false), _vmxPath);
        ValidateExactDiskSet(requested, disks);
        _pinned = disks;
        return disks;
    }

    public async Task AssertUnchangedAsync(CancellationToken ct)
    {
        await _confirmPoweredOff(ct).ConfigureAwait(false);
        var pinned = _pinned ??
            throw new InvalidOperationException("VMware cutover disk set is not pinned.");
        var now = VmxActiveDiskReader.Read(await _readVmx(ct).ConfigureAwait(false), _vmxPath);
        if (now.Count != pinned.Count)
            throw new InvalidDataException("VMware attached disk count changed after cutover.");
        for (int i = 0; i < now.Count; i++)
            if (now[i] != pinned[i])
                throw new InvalidDataException("VMware active VMDK chain attachment changed after cutover.");
    }

    private static void ValidateExactDiskSet(
        IReadOnlyList<NativeQcow2AutomatedImportCoordinator.DiskRequest> requested,
        IReadOnlyList<VmxActiveDiskReader.ActiveDisk> disks)
    {
        if (disks.Count != requested.Count)
            throw new InvalidDataException(
                "Native migration must include every VMware active disk, without duplicates.");
        var expected = new HashSet<string>(
            disks.Select(x => x.ActiveDescriptorPath), StringComparer.Ordinal);
        foreach (var request in requested)
        {
            var path = request.Conversion.ActiveVmdkDescriptor;
            if (!expected.Remove(path))
                throw new InvalidDataException(
                    "Conversion input does not match a powered-off VMX active VMDK descriptor.");
        }
        if (expected.Count != 0)
            throw new InvalidDataException("VMX contains unmigrated active VMDK disks.");
    }
}
