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

namespace BareProx.Services.Proxmox.Migration;

// PVE 9.3 stores previously used guest IDs as inclusive ranges, not as a
// list of existing VMs. Keep ranges compact even for very large histories.
// The configured upper boundary of next-id is EXCLUSIVE.
public sealed record ProxmoxVmidPolicy(bool Supported, int Lower, int Upper,
    bool Unique, bool Enforce, int[][] UsedRanges)
{
    public static ProxmoxVmidPolicy Legacy { get; } =
        new(false, 100, 1000000000, false, false, Array.Empty<int[]>());

    public bool PermitsExplicit(int id) => !Supported || !Enforce ||
        (id >= Lower && id < Upper && (!Unique || NextSuggested(id) == id));

    // Caller bounds the search by Upper and excludes its own occupied/queued
    // IDs. Jump across historic ranges instead of expanding them in memory.
    public int NextSuggested(int id)
    {
        if (!Supported) return id;
        id = Math.Max(id, Lower);
        if (!Unique || id >= Upper) return id;
        int left = 0, right = UsedRanges.Length;
        while (left < right)
        {
            int middle = left + (right - left) / 2;
            if (UsedRanges[middle][1] < id) left = middle + 1;
            else right = middle;
        }
        while (left < UsedRanges.Length && UsedRanges[left][0] <= id)
        {
            id = Math.Max(id, UsedRanges[left][1] + 1);
            left++;
        }
        return id;
    }
}
