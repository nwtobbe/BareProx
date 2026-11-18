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
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Starts a fully configured standalone-QCOW2 Proxmox VM, waits for a running
/// power state and, when selected, working QEMU Guest Agent. Never powers on VMware source.
/// Source power-off is checked immediately before starting destination.
/// </summary>
public sealed class NativeQcow2ProxmoxBootVerifier
{
    public sealed record BootResult(int VmId, TimeSpan StartElapsed,
        TimeSpan AgentReadyElapsed, string VmState, bool AgentResponded = true);

    private static string Brief(string? value) => string.IsNullOrWhiteSpace(value) ? "(empty)" :
        value.Length > 2048 ? value[..2048] : value;

    public async Task<BootResult> StartAndVerifyAsync(
        SshClient connectedProxmoxSsh,
        int vmid,
        Func<CancellationToken, Task> confirmVmwarePoweredOff,
        TimeSpan agentStartupTimeout,
        CancellationToken ct,
        Func<CancellationToken, Task>? onTimeout = null,
        bool requireGuestAgent = true)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        ArgumentNullException.ThrowIfNull(confirmVmwarePoweredOff);
        if (!connectedProxmoxSsh.IsConnected || vmid <= 0 ||
            agentStartupTimeout < TimeSpan.FromMinutes(1) ||
            agentStartupTimeout > TimeSpan.FromHours(4))
            throw new ArgumentException("Invalid Proxmox startup and guest-agent verification context.");

        await confirmVmwarePoweredOff(ct).ConfigureAwait(false);
        // Repeat admission's read-only HA exclusion immediately before start.
        // Existing ownership makes qm start an HA request, not a direct boot.
        ProxmoxHaOwnershipGuard.RequireUnmanagedBeforeStart(connectedProxmoxSsh, vmid, ct);
        var started = Stopwatch.GetTimestamp();
        string startOutput;
        string startError;
        using (var cmd = connectedProxmoxSsh.CreateCommand("qm start " + vmid))
        {
            cmd.CommandTimeout = TimeSpan.FromMinutes(3);
            ct.ThrowIfCancellationRequested();
            startOutput = cmd.Execute();
            startError = cmd.Error;
            if (cmd.ExitStatus != 0)
                throw new IOException($"Proxmox target VMID {vmid} start failed (exit {cmd.ExitStatus}): " + Brief(startError) + " " + Brief(startOutput));
            ProxmoxHaOwnershipGuard.RequireDirectStartResponse(startOutput, vmid);
        }
        var startDuration = Stopwatch.GetElapsedTime(started);
        var deadline = DateTime.UtcNow.Add(agentStartupTimeout);
        var agentWait = requireGuestAgent ? "Waiting for the Proxmox QEMU guest agent"
            : "Checking that the Proxmox VM is running";
        var onExpiry = onTimeout is null ? "Ends the agent verification wait" : "Pauses this VM for Resume";
        using var wait = MigrationWaitProgress.Start(agentWait,
            requireGuestAgent ? agentStartupTimeout : null, onExpiry);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline)
            {
                if (onTimeout is null)
                    throw new TimeoutException(
                        $"Proxmox VMID {vmid} started but guest agent did not respond within {agentStartupTimeout}.");
                await onTimeout(ct).ConfigureAwait(false);
                // Resume a fresh QGA probe only: qm start and disk conversion
                // must never be replayed for a verified original attempt.
                deadline = DateTime.UtcNow.Add(agentStartupTimeout);
                wait.Set(agentWait, agentStartupTimeout, onExpiry);
            }
            using (var state = connectedProxmoxSsh.CreateCommand("qm status " + vmid))
            {
                state.CommandTimeout = TimeSpan.FromSeconds(20);
                var output = state.Execute().Trim();
                if (state.ExitStatus != 0)
                    throw new IOException("Unable to query new Proxmox VM status: " + state.Error);
                if (!output.Equals("status: running", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"Proxmox target VMID {vmid} is not running after qm start returned success: {output}. " +
                        $"Elapsed {Stopwatch.GetElapsedTime(started).TotalSeconds:0}s. Start stdout: {Brief(startOutput)}; stderr: {Brief(startError)}. " +
                        "Inspect the Proxmox start task/QEMU log; no automatic start retry was attempted.");
            }
            // A fresh running state is the only observable boot milestone without QGA.
            // It does not attest that Windows completed boot or has working services.
            if (!requireGuestAgent)
                return new BootResult(vmid, startDuration,
                    Stopwatch.GetElapsedTime(started), "running", AgentResponded: false);
            using (var agent = connectedProxmoxSsh.CreateCommand(
                "qm agent " + vmid + " ping"))
            {
                agent.CommandTimeout = TimeSpan.FromSeconds(20);
                agent.Execute();
                if (agent.ExitStatus == 0)
                    return new BootResult(vmid, startDuration,
                        Stopwatch.GetElapsedTime(started), "running");
            }
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        }
    }
}
