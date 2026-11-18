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

// BareProx - migration planning source consolidation.
// Namespace blocks deliberately keep each original file's using-scope isolated.


// ===== MigrationBackendSelection.cs (unchanged declarations) =====
namespace BareProx.Services.Migration.Planning.Policies
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using System;


/// <summary>
/// Format choice must dispatch through the existing StagePending queue owner,
/// not a separate migration engine. Unimplemented formats fail closed.
/// </summary>
public enum MigrationBackend
{
    ExistingVmdkImport,
    OntapNativeQcow2,
    ExistingRawImport
}

public static class MigrationBackendSelection
{
    public static MigrationBackend Resolve(MigrationDiskMode mode,
        bool nativeEnabledForCluster, bool isWindowsGuest)
    {
        var unavailable = MigrationFormatPolicy.UnsupportedReason(
            mode, nativeEnabledForCluster, isWindowsGuest);
        if (unavailable is not null) throw new NotSupportedException(unavailable);
        return mode switch
        {
            MigrationDiskMode.UseVmdks => MigrationBackend.ExistingVmdkImport,
            MigrationDiskMode.Qcow2 => MigrationBackend.OntapNativeQcow2,
            MigrationDiskMode.Raw => MigrationBackend.ExistingRawImport,
            _ => throw new NotSupportedException("No safe migration backend for chosen disk format.")
        };
    }

    public static MigrationDiskMode ResolveHistoricalRow(
        bool? explicitFormatIsPresent, MigrationDiskMode? diskFormat,
        bool nativeQcow2SelectedAtQueue)
    {
        if (explicitFormatIsPresent == true)
        {
            if (!diskFormat.HasValue || !Enum.IsDefined(diskFormat.Value))
                throw new InvalidOperationException("Explicit queued disk format is missing or invalid.");
            if ((diskFormat.Value == MigrationDiskMode.Qcow2) != nativeQcow2SelectedAtQueue)
                throw new InvalidOperationException("Queued output format and immutable route disagree.");
            return diskFormat.Value;
        }
        if (diskFormat.HasValue)
            throw new InvalidOperationException("Queued disk format lacks explicit provenance.");
        return MigrationFormatPolicy.FromLegacyRoute(nativeQcow2SelectedAtQueue);
    }
}
}

// ===== MigrationFormatPolicy.cs (unchanged declarations) =====
namespace BareProx.Services.Migration.Planning.Policies
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using System;


/// <summary>
/// VM-wide disk mode vocabulary shared by templates, planning and future queue admission.
/// This policy does not activate unimplemented storage backends or bypass source checks.
/// </summary>
public enum MigrationDiskMode
{
    UseVmdks = 0,
    // Numeric value 1 is retired; do not reuse it because stored
    // queue rows and immutable templates may still reference it.
    Qcow2 = 2,
    Raw = 3
}

public static class MigrationFormatPolicy
{
    /// <summary>
    /// An OVMF variables disk must use the same Proxmox image format as
    /// the queued VM's migrated disks. Reject retired and unknown modes
    /// instead of guessing.
    /// </summary>
    public static string EfiImageFormat(MigrationDiskMode mode) => mode switch
    {
        MigrationDiskMode.UseVmdks => "vmdk",
        MigrationDiskMode.Qcow2 => "qcow2",
        MigrationDiskMode.Raw => "raw",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    public static string DisplayName(MigrationDiskMode mode) => mode switch
    {
        MigrationDiskMode.UseVmdks => "Use VMDKs",
        MigrationDiskMode.Qcow2 => "Convert to QCOW2",
        MigrationDiskMode.Raw => "Convert to RAW",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    /// <summary>Render the saved VM-wide mode. Null is not proof of any format.</summary>
    public static string QueuedDisplayName(int? mode) => mode switch
    {
        0 => "Use existing VMDKs (fast)",
        1 => "Retired disk method (VMDK clone) — recovery only",
        2 => "Convert to QCOW2",
        3 => "Convert to RAW",
        null => "Not recorded",
        _ => $"Unknown disk mode ({mode})"
    };

    public static string? UnsupportedReason(MigrationDiskMode mode,
        bool nativeEnabled, bool isWindowsGuest) => mode switch
    {
        MigrationDiskMode.UseVmdks => null,
        MigrationDiskMode.Qcow2 when !nativeEnabled =>
            "ONTAP-native QCOW2 must be enabled for the destination cluster.",
        MigrationDiskMode.Qcow2 => null,
        MigrationDiskMode.Raw when !nativeEnabled =>
            "ONTAP-native storage operations must be enabled for RAW conversion.",
        MigrationDiskMode.Raw => null,
        _ => "Unrecognized migration disk mode."
    };

    /// <summary>Preserve historical queue routes even if defaults later change.</summary>
    public static MigrationDiskMode FromLegacyRoute(bool nativeQcow2SelectedAtQueue) =>
        nativeQcow2SelectedAtQueue ? MigrationDiskMode.Qcow2 : MigrationDiskMode.UseVmdks;
}
}
