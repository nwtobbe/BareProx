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

namespace BareProx.Services.Proxmox
{
    public interface IProxmoxRestore
    {
        Task<bool> RestoreVmFromConfigAsync(
            RestoreFormViewModel model,
            string hostAddress,
            string cloneStorageName,
            bool snapshotChainActive = false,
            CancellationToken ct = default,
            Func<string, string, Task>? log = null);

        Task<bool> RestoreVmFromConfigWithOriginalIdAsync(
            RestoreFormViewModel model,
            string hostAddress,
            string cloneStorageName,
            bool snapshotChainActive = false,
            CancellationToken ct = default,
            Func<string, string, Task>? log = null);
    }
}
