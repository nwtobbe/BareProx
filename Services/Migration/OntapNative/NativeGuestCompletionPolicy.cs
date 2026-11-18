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
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Operator policy: after verified disk/configuration cutover, a running
/// destination with a responsive QGA may complete with guest-check warnings.
/// This helper never catches storage, source-power, ownership or DB checks.
/// It never starts a VM or repeats GuestPrep/cleanup/network mutations.
/// </summary>
internal static class NativeGuestCompletionPolicy
{
    internal sealed record Observation<T>(T? Result, string? Warning) where T : class;

    internal static async Task<Observation<T>> ObserveAsync<T>(
        Func<Task<T>> observe, SshClient ssh, int vmid, string stage,
        CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var result = await observe().ConfigureAwait(false);
            ArgumentNullException.ThrowIfNull(result);
            ct.ThrowIfCancellationRequested();
            return new(result, null);
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is TimeoutException or InvalidDataException or IOException or
                JsonException or InvalidOperationException or SshException)
        {
            // A previous boot receipt is not enough: loss of running state
            // or QGA access at this boundary remains a hard failure.
            RequireRunningAgent(ssh, vmid, ct);
            return new(null, stage + " was not verified (" + error.GetType().Name +
                "). Proxmox VM is running and QEMU Guest Agent responds. " +
                "Review guest PostMigration logs; no guest operation was retried.");
        }
    }

    internal static void RequireRunningTarget(SshClient ssh, int vmid, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ssh);
        if (!ssh.IsConnected || vmid < 100)
            throw new InvalidOperationException("Completion needs the connected original Proxmox target.");
        ct.ThrowIfCancellationRequested();
        using (var status = ssh.CreateCommand("qm status " + vmid))
        {
            status.CommandTimeout = TimeSpan.FromSeconds(20);
            var output = status.Execute().Trim();
            ct.ThrowIfCancellationRequested();
            if (status.ExitStatus != 0 || output != "status: running")
                throw new InvalidOperationException("Destination VM is not confirmed running; completion blocked.");
        }
    }

    // The guest agent can miss a ping briefly right after first-boot work
    // (device cleanup, network changes, service restarts). The ping is
    // read-only, so retry it for a bounded time. A VM that is not running
    // still fails at once; an agent that never answers still blocks completion.
    private static readonly TimeSpan AgentRetryWindow = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan AgentRetryDelay = TimeSpan.FromSeconds(5);

    internal static void RequireRunningAgent(SshClient ssh, int vmid, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + AgentRetryWindow;
        while (true)
        {
            RequireRunningTarget(ssh, vmid, ct);
            bool answered;
            try
            {
                using var agent = ssh.CreateCommand("qm agent " + vmid + " ping");
                agent.CommandTimeout = TimeSpan.FromSeconds(20);
                agent.Execute();
                answered = agent.ExitStatus == 0;
            }
            catch (SshOperationTimeoutException)
            {
                answered = false;
            }
            ct.ThrowIfCancellationRequested();
            if (answered)
                return;
            if (DateTime.UtcNow + AgentRetryDelay >= deadline)
                throw new InvalidOperationException(
                    "Destination QEMU Guest Agent did not answer for " + (int)AgentRetryWindow.TotalSeconds +
                    " seconds; completion blocked.");
            if (ct.WaitHandle.WaitOne(AgentRetryDelay))
                ct.ThrowIfCancellationRequested();
        }
    }

    internal static string? Merge(string? previous, string? next)
    {
        if (string.IsNullOrWhiteSpace(next)) return previous;
        var value = string.IsNullOrWhiteSpace(previous) ? next : previous + " " + next;
        return value.Length <= 6000 ? value : value[..6000];
    }
}
