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

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;

namespace BareProx.Services.Proxmox.Migration
{
    /// <summary>
    /// Proxmox migration helpers that operate explicitly on a given node.
    /// Every SSH/API operation is pinned to the provided <paramref name="node"/>.
    /// </summary>
    public interface IProxmoxMigration
    {
        // VMID (node-scoped)
        // A VMID is only free for migration when its target storage does not
        // already contain images/<VMID>. Null preserves the API-only check for
        // existing code paths that are inspecting an already-created target.
        Task<bool> IsVmidAvailableAsync(string node, int vmid, CancellationToken ct = default,
            int? expectedClusterId = null, string? destinationStorageId = null);
        // A recovery check proves absence, not permission to allocate the
        // previously used ID again under the 9.3 uniqueness policy.
        Task<bool> IsVmidAbsentAsync(string node, int vmid, CancellationToken ct = default,
            int? expectedClusterId = null)
            => Task.FromException<bool>(new System.NotSupportedException("Proxmox VMID absence verification is unavailable."));
        Task<int[]> ReadOccupiedMigrationVmidsAsync(string node, int clusterId, string storage, CancellationToken ct)
            => Task.FromException<int[]>(new System.NotSupportedException("Migration VMID inventory is unavailable."));
        Task<ProxmoxVmidPolicy> ReadVmidPolicyAsync(string node, int clusterId, CancellationToken ct)
            => Task.FromException<ProxmoxVmidPolicy>(new System.NotSupportedException("Proxmox VMID policy discovery is unavailable."));
        IAsyncEnumerable<int> FindAvailableVmidsAsync(string node, int startingVmid,
            IReadOnlySet<int> reservedVmids, int expectedClusterId, string destinationStorageId,
            int batchSize, CancellationToken ct = default);

        // Files / directories on PVE (via SSH; node-scoped)
        Task EnsureDirectoryAsync(string node, string absPath, CancellationToken ct = default);
        Task<string> ReadTextFileAsync(string node, string absPath, CancellationToken ct = default);
        Task WriteTextFileAsync(string node, string absPath, string content, CancellationToken ct = default);
        Task<bool> FileExistsAsync(string node, string absPath, CancellationToken ct = default);

        // Dedicated create-only publication; never use the generic text
        // writer (which can truncate an existing configuration).
        Task<string> PublishMigrationVmConfigAsync(string node, int clusterId, int vmid, string configuration,
            CancellationToken ct = default)
            => Task.FromException<string>(new System.NotSupportedException("Migration VM registration is unavailable."));
        Task RequireMigrationVmIdentityAsync(string node, int clusterId, MigrationQueueItem item,
            CancellationToken ct = default)
            => Task.FromException(new System.NotSupportedException("Migration VM identity verification is unavailable."));

        Task RequirePublishedRawDiskAsync(string node, string path,
            long expectedBytes, CancellationToken ct = default)
            => throw new System.NotSupportedException("Canonical RAW disk validation is unavailable.");

        // QEMU/VM config helpers used by migration (node-scoped)
        Task<int?> FirstFreeVirtioSlotAsync(string node, int vmid, CancellationToken ct = default);
        Task AddDummyDiskAsync(string node, int vmid, string storage, int slot, int sizeGiB, CancellationToken ct = default);
        // Retain the legacy overload for older consumers. Migration paths
        // use the format-aware overload below instead.
        Task AddEfiDiskAsync(string node, int vmid, string storage, CancellationToken ct = default);
        Task AddEfiDiskAsync(string node, int vmid, string storage, string format,
            CancellationToken ct = default)
            => throw new System.NotSupportedException("Format-aware EFI disk provisioning is unavailable.");
        Task SetCdromAsync(string node, int vmid, string volidOrName, CancellationToken ct = default);
        Task SetOsTypeAsync(string node, int vmid, string osType, CancellationToken ct = default);

        // Capabilities / inventory
        Task<ProxmoxTagPolicy> GetVmTagPolicyAsync(string node, int clusterId, CancellationToken ct = default)
            => Task.FromException<ProxmoxTagPolicy>(new System.NotSupportedException("Proxmox tag policy discovery is unavailable."));
        Task<string?> ValidateVmTagsAsync(string node, int clusterId, int vmid, string? tags,
            CancellationToken ct = default)
            => string.IsNullOrWhiteSpace(tags) ? Task.FromResult<string?>(null) :
                Task.FromException<string?>(new System.NotSupportedException("Proxmox tag policy validation is unavailable."));
        Task SetVmTagsAsync(string node, int clusterId, int vmid, string tags, CancellationToken ct = default)
            => throw new System.NotSupportedException("Proxmox tag assignment is unavailable.");
        Task<bool> HasHaAsync(string node, int clusterId, CancellationToken ct = default)
            => Task.FromResult(false);
        Task EnableHaAsync(string node, int clusterId, int vmid, CancellationToken ct = default)
            => throw new System.NotSupportedException("HA registration is unavailable.");
        Task<string> GetLatestCommonQ35MachineAsync(string node, CancellationToken ct = default,
            int? expectedClusterId = null);
        Task<MigrationCapabilities> GetMigrationCapabilitiesAsync(string node, int clusterId,
            bool isosOnly, bool refresh, CancellationToken ct);

        /// <summary>
        /// Read-only virtual size in bytes of an existing volume (storage:path),
        /// as Proxmox reports it. Null when unknown; callers then omit size=.
        /// </summary>
        Task<long?> GetVolumeVirtualSizeAsync(string node, string storage, string volid,
            CancellationToken ct = default) => Task.FromResult<long?>(null);
        Task<ClusterCpuRecommendation> GetClusterCpuRecommendationAsync(
            string node, int clusterId, CancellationToken ct = default)
            => Task.FromResult(new ClusterCpuRecommendation("x86-64-v2-AES", false, 0,
                "Cluster CPU inspection is unavailable; review CPU compatibility before migration."));
    }
}

