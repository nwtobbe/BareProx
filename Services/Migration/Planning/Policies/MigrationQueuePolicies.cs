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


// ===== MigrationPendingEditRevision.cs (unchanged declarations) =====
namespace BareProx.Services.Migration.Planning.Policies
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using System;


/// <summary>
/// Optimistic concurrency contract for a future pending-queue editor.
/// A single conditional database update and durable owner check are also required.
/// </summary>
public sealed record MigrationPendingEditRevision(
    int QueueItemId, long ExpectedRevision, string ExpectedStatus,
    string ExpectedVmUuid, string ExpectedVmxPath)
{
    public void Validate()
    {
        if (QueueItemId <= 0 || ExpectedRevision < 0 ||
            string.IsNullOrWhiteSpace(ExpectedVmUuid) ||
            string.IsNullOrWhiteSpace(ExpectedVmxPath) ||
            !MigrationQueueEditPolicy.IsPending(ExpectedStatus))
            throw new InvalidOperationException("Invalid pending queue revision or source identity.");
    }
}
}

// ===== MigrationQueueEditPolicy.cs (unchanged declarations) =====
namespace BareProx.Services.Migration.Planning.Policies
{
/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 * Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only
 */
using System;


/// <summary>
/// Edit eligibility only. Actual writers must also conditionally update the
/// database using queue status, revision, source identity and ownership.
/// </summary>
public static class MigrationQueueEditPolicy
{
    public static bool IsPending(string? status) =>
        string.Equals(status, "Queued", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status, "AutomationPending", StringComparison.OrdinalIgnoreCase);

    public static string? RejectEdit(string? status, bool alreadyClaimed, bool stopRequested)
    {
        if (alreadyClaimed)
            return "Migration settings are immutable after the worker claims the VM.";
        if (stopRequested)
            return "Queue stop/recovery reconciliation is in progress.";
        if (!IsPending(status))
            return "Only pending, unclaimed migrations may be edited.";
        return null;
    }
}
}

// ===== MigrationQueuedFormat.cs (unchanged declarations) =====
namespace BareProx.Services.Migration.Planning.Policies
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;

/// <summary>Preserves historical routes and rejects explicit format/route drift.</summary>
public static class MigrationQueuedFormat
{
    public static MigrationDiskMode Resolve(int? format, bool nativeSelected, bool linuxWorkflow = false)
    {
        if (!format.HasValue)
            return MigrationFormatPolicy.FromLegacyRoute(nativeSelected);
        var mode = (MigrationDiskMode)format.Value;
        // Retired mode 1 is historical evidence, never an executable route.
        // Refuse it before staging, GuestPrep, shutdown or disk cutover.
        if (mode is not (MigrationDiskMode.UseVmdks or MigrationDiskMode.Qcow2 or MigrationDiskMode.Raw))
            throw new InvalidOperationException("Queued disk format has no supported execution backend.");
        // Linux's OS preparation/verification owner is independent of disk
        // format. Historical/two-argument callers retain the original rule.
        if ((mode == MigrationDiskMode.Qcow2) != nativeSelected &&
            !(nativeSelected && (linuxWorkflow || mode is MigrationDiskMode.Raw or MigrationDiskMode.UseVmdks)))
            throw new InvalidOperationException("Queued disk format and frozen migration route disagree. Remove and requeue after review.");
        return mode;
    }
}
}
