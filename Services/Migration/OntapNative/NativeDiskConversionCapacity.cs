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

using System.Threading;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Process-wide admission capacity for independent ONTAP disk conversion
/// tasks, across automatic migration batches and disk formats. This is a
/// resource throttle, NOT a substitute for per-VM durable database leases,
/// unique source/VMID claims, or external ONTAP/Proxmox ownership proof.
/// </summary>
internal static class NativeDiskConversionCapacity
{
    internal const int MaximumActiveDisks = 8;
    internal static SemaphoreSlim Slots { get; } =
        new(MaximumActiveDisks, MaximumActiveDisks);

    // Use this wrapper for serial disk conversions as well as parallel
    // batches. Without it, concurrent legacy VM cutovers could bypass the
    // process-wide limit simply because each VM has only one disk.
    internal static async System.Threading.Tasks.Task<T> RunAsync<T>(
        System.Func<System.Threading.Tasks.Task<T>> convert,
        CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(convert);
        await Slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await convert().ConfigureAwait(false); }
        finally { Slots.Release(); }
    }
}
