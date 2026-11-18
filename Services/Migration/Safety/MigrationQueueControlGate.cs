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

namespace BareProx.Services.Migration;

/// <summary>Serializes queue starts and administrative clearing within one BareProx process.</summary>
public static class MigrationQueueControlGate
{
    public static SemaphoreSlim Sync { get; } = new(1, 1);

    private static int _nativeRunning;

    /// <summary>
    /// Cross-route in-process guard. A standalone native worker or the ONE
    /// native batch dispatcher holds it for the full worker lifetime, including
    /// draining parallel VM tasks. It prevents Clear/manual/legacy races.
    /// This is NOT a distributed lease between BareProx instances.
    /// </summary>
    public static bool NativeRunning => Volatile.Read(ref _nativeRunning) != 0;

    public static async Task<IDisposable> AcquireNativeRunAsync(
        IMigrationQueueRunner manualRunner, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(manualRunner);
        // The native execution owner must hold this lease from before
        // queue reservation until every native worker has finished.
        await Sync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (MigrationQueuePlayback.ReadState().Active && !MigrationQueuePlayback.IsDispatching)
                throw new InvalidOperationException("The current Play session owns migration admission.");
            if (NativeRunning || manualRunner.IsRunning ||
                BareProx.Controllers.MigrationAutomationQueueStageController.IsRunning)
                throw new InvalidOperationException(
                    "Another BareProx manual, legacy or native migration runner owns this process.");
            if (Interlocked.CompareExchange(ref _nativeRunning, 1, 0) != 0)
                throw new InvalidOperationException("A native execution lease is already active.");
            return new NativeRunLease();
        }
        finally
        {
            Sync.Release();
        }
    }

    // Read-only proof for operator removal of stopped failed/canceled jobs.
    // Unknown/foreign owners remain protected. A recycled PID is safe only
    // when its start time is later than the recorded lease acquisition.
    internal static bool IsStoppedLocalOwner(string? owner, DateTime acquiredUtc)
    {
        if (string.IsNullOrWhiteSpace(owner)) return false;
        int pid;
        var parts = owner.Split(':');
        var machine = Environment.MachineName;
        var nativeMachine = machine[..Math.Min(machine.Length, 64)];
        if (parts.Length >= 3 && string.Equals(parts[0], nativeMachine,
                StringComparison.OrdinalIgnoreCase) && int.TryParse(parts[1], out pid)) { }
        else
        {
            string prefix = "auto-" + Environment.MachineName + "-";
            if (!owner.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            string tail = owner[prefix.Length..];
            int separator = tail.IndexOf('-');
            if (separator <= 0 || !int.TryParse(tail[..separator], out pid)) return false;
        }
        if (pid <= 0) return false;
        if (pid == Environment.ProcessId)
            return !NativeRunning && !BareProx.Controllers.MigrationAutomationQueueStageController.IsRunning &&
                !BareProx.Controllers.MigrationAutomationQueueStageController.IsNativeDispatchScheduled;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            var acquired = acquiredUtc.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(acquiredUtc, DateTimeKind.Utc) : acquiredUtc.ToUniversalTime();
            return process.HasExited || process.StartTime.ToUniversalTime() > acquired;
        }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private sealed class NativeRunLease : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                Interlocked.Exchange(ref _nativeRunning, 0);
        }
    }
}
