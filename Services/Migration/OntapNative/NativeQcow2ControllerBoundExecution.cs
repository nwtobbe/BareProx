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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Uses an explicitly configured BareProx NetApp controller for native
/// conversion and first-boot verification. The caller supplies the already
/// connected Proxmox SSH/SFTP transports and the verified VMware source
/// power-state and guest disk integrity gates. No fallback to another
/// controller, filesystem volume, or migration mode is permitted.
/// </summary>
public sealed class NativeQcow2ControllerBoundExecution
{
    private readonly NativeOntapControllerSessionFactory _controllers;
    private readonly NativeQcow2MigrationExecutionFlow _flow;

    public NativeQcow2ControllerBoundExecution(
        NativeOntapControllerSessionFactory controllers,
        NativeQcow2MigrationExecutionFlow flow)
    {
        _controllers = controllers ?? throw new ArgumentNullException(nameof(controllers));
        _flow = flow ?? throw new ArgumentNullException(nameof(flow));
    }

    public async Task<NativeQcow2MigrationExecutionFlow.Completed> ExecuteAsync(
        int configuredOntapControllerId,
        MigrationQueueItem vm,
        NativeQcow2CutoverService.Options options,
        SftpClient proxmoxSftp,
        SshClient proxmoxSsh,
        Func<CancellationToken, Task> assertVmwarePoweredOff,
        Func<int, Stream, CancellationToken, Task> proveGuestDiskEquivalent,
        TimeSpan guestAgentStartupTimeout,
        CancellationToken ct)
    {
        if (configuredOntapControllerId <= 0)
            throw new ArgumentOutOfRangeException(nameof(configuredOntapControllerId));
        ArgumentNullException.ThrowIfNull(options);
        // This lower-level adapter cannot independently attest the guest's
        // expected network adapters; it may not accept fully-native clone
        // operational proof. Native Windows/Linux handoff both use the
        // network-verified connected adapter instead.
        if (options.UseNativeCloneOperationalProof)
            throw new NotSupportedException(
                "Controller-bound clone-only cutover requires the network-verified exclusive handoff.");
        using var ontap = await _controllers.OpenForQueuedVolumeAsync(
            configuredOntapControllerId, vm, options.ExpectedOntapVolumeUuid, ct)
            .ConfigureAwait(false);
        return await _flow.ExecuteAfterShutdownAsync(vm, options,
            proxmoxSftp, proxmoxSsh, ontap,
            assertVmwarePoweredOff, proveGuestDiskEquivalent,
            guestAgentStartupTimeout, ct).ConfigureAwait(false);
    }
}
