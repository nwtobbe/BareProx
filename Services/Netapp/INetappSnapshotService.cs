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

using BareProx.Models;

namespace BareProx.Services
{
    public interface INetappSnapshotService
    {
        // Optional migrationVmId is deliberately after CancellationToken to preserve
        // existing positional callers. Null keeps all existing snapshot names unchanged.
        Task<SnapshotResult> CreateSnapshotAsync(int controllerId, string storageName, string snapmirrorLabel, bool snapLocking = false, int? lockRetentionCount = null, string? lockRetentionUnit = null, string? volumeUuid = null, string? svmName = null, CancellationToken ct = default, int? migrationVmId = null, bool verifyBackupCloneReadiness = false);
        Task<string> WaitForBackupSnapshotReadyAsync(int controllerId, string volumeName, string? volumeUuid, string? svmName,
            TimeSpan maximumWait, Func<CancellationToken, Task> checkCancelled, Func<int, CancellationToken, Task> reportWaiting, CancellationToken ct);
        Task RequireBackupSnapshotReadyAsync(int controllerId, string volumeUuid, CancellationToken ct);
        Task<List<string>> GetSnapshotsAsync(int controllerId, string volumeName, CancellationToken ct = default, bool requireExactVolume = false);
        Task<DeleteSnapshotResult> DeleteSnapshotAsync(int controllerId, string volumeName, string snapshotName, CancellationToken ct = default);
    }
}
