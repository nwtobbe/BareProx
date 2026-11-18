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

namespace BareProx.Services.Restore;

internal sealed record RetainedRestoreCleanupReceipt(int JobId, int ClusterId, int HostId,
    int ControllerId, string VolumeUuid, string Storage, string Root, string Stage, int Vmid, string[] Files)
{
    internal const string Prefix = "RetainedRestoreCleanupReceipt: ";
    internal const string LegacyPrefix = "Retained original configuration and descriptors at '";
    internal const string LegacySuffix = "'. Original VMware flat extents remain untouched.";
    internal const string RemovedPrefix = "Retained restore leftovers removed: ";
}
