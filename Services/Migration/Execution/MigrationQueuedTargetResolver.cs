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
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

/// <summary>
/// Resolve exactly the Proxmox cluster, host, NFS datastore and ONTAP
/// volume selected when an automated VM was queued. New queue rows must
/// never drift after a settings change. Old fully unpinned queue records
/// retain the original first-selection compatibility behavior.
/// </summary>
public static class MigrationQueuedTargetResolver
{
    public static async Task<MigrationSelection> ReadAsync(
        DbContext db, MigrationQueueItem queue, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(queue);

        bool pinned = queue.MigrationSelectionIdAtQueue.HasValue ||
            queue.ClusterIdAtQueue.HasValue ||
            queue.ProxmoxHostIdAtQueue.HasValue ||
            queue.StorageIdentifierAtQueue is not null ||
            queue.SelectedNetappVolumeIdAtQueue.HasValue;
        if (!pinned)
        {
            return await db.Set<MigrationSelection>().AsNoTracking()
                .OrderBy(x => x.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false) ??
                throw new InvalidOperationException(
                    "No migration Settings row exists for this historical unpinned queue item.");
        }
        if (queue.MigrationSelectionIdAtQueue is not > 0 ||
            queue.ClusterIdAtQueue is not > 0 ||
            queue.ProxmoxHostIdAtQueue is not > 0)
            throw new InvalidOperationException(
                "Pinned queued migration target fields are incomplete; requeue after review.");

        var selected = await db.Set<MigrationSelection>().AsNoTracking()
            .SingleOrDefaultAsync(x =>
                x.Id == queue.MigrationSelectionIdAtQueue.Value, ct)
            .ConfigureAwait(false) ??
            throw new InvalidOperationException(
                "The saved migration settings record for this VM no longer exists.");
        if (selected.ClusterId != queue.ClusterIdAtQueue ||
            selected.ProxmoxHostId != queue.ProxmoxHostIdAtQueue ||
            selected.StorageIdentifier != queue.StorageIdentifierAtQueue ||
            selected.SelectedNetappVolumeId != queue.SelectedNetappVolumeIdAtQueue)
            throw new InvalidOperationException(
                "Configured Proxmox host, cluster, datastore or ONTAP volume changed after queueing. No guest action is permitted.");
        return selected;
    }
}
