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

using System.Collections.Concurrent;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>Original-worker-only read-only verification timeout checkpoint.
/// Restart cannot resume an in-memory worker; durable recovery claims remain.</summary>
internal static class NativeVerificationTimeoutPause
{
    private sealed record Checkpoint(string Step, Guid? AttemptId, TaskCompletionSource Resume, DateTime EnteredUtc);
    private static readonly ConcurrentDictionary<int, Checkpoint> Waiting = new();

    internal const string LinuxShutdownInhibitor = "Linux shutdown inhibitor";

    // Exact lifecycle events are visible warnings in Logs. A later verified
    // completion or HA registration uses the actual migration outcome.
    internal static readonly string[] TimeoutActivitySteps =
    [
        "NativeLinuxShutdownTimeoutPaused", "NativeLinuxShutdownTimeoutResumed",
        "NativeWindowsShutdownTimeoutPaused", "NativeWindowsShutdownTimeoutResumed",
        "NativeLinuxShutdownInhibitorPaused", "NativeLinuxShutdownInhibitorResumed",
        "NativeLinuxShutdownWaitingForOperator",
        "NativeLinuxAptLockPaused", "NativeLinuxAptLockResumed",
        "Verification timeout", "Verification resumed"
    ];

    internal static object[] Current() => Waiting.Select(x => (object)new {
        queueId = x.Key, step = x.Value.Step, enteredUtc = x.Value.EnteredUtc
    }).ToArray();
    internal static bool IsWaiting(int queueId) => Waiting.ContainsKey(queueId);
    internal static bool Resume(int queueId) =>
        Waiting.TryGetValue(queueId, out var checkpoint) &&
        checkpoint.AttemptId is null &&
        checkpoint.Resume.TrySetResult();
    internal static bool Resume(int queueId, Guid attemptId, string step) =>
        attemptId != Guid.Empty && Waiting.TryGetValue(queueId, out var checkpoint) &&
        checkpoint.Step == step && checkpoint.AttemptId == attemptId &&
        checkpoint.Resume.TrySetResult();
    // A shutdown timeout may be resumed only by the matching original
    // native attempt and its still-running worker, never by queue ID alone.
    internal static Guid? ShutdownAttempt(int queueId) =>
        Waiting.TryGetValue(queueId, out var checkpoint) &&
        checkpoint.Step == "VMware shutdown" ? checkpoint.AttemptId : null;
    // A live APT lock pause is deliberately before the original mutating
    // Linux GuestPrep PID. Its one owner/attempt may be resumed in process,
    // never reconstructed from a failed queue after restart.
    internal static Guid? ShutdownInhibitorAttempt(int queueId) =>
        Waiting.TryGetValue(queueId, out var checkpoint) &&
        checkpoint.Step == LinuxShutdownInhibitor ? checkpoint.AttemptId : null;

    internal static Guid? AptLockAttempt(int queueId) =>
        Waiting.TryGetValue(queueId, out var checkpoint) &&
        checkpoint.Step == "Linux APT lock" ? checkpoint.AttemptId : null;

    internal static Task WaitAsync(int queueId, string step, CancellationToken ct) =>
        WaitCoreAsync(queueId, step, null, ct);

    internal static Task WaitAsync(int queueId, string step, Guid attemptId, CancellationToken ct)
    {
        if (attemptId == Guid.Empty)
            throw new ArgumentException("An exact native shutdown attempt is required.");
        return WaitCoreAsync(queueId, step, attemptId, ct);
    }

    private static async Task WaitCoreAsync(
        int queueId, string step, Guid? attemptId, CancellationToken ct)
    {
        if (queueId <= 0 || string.IsNullOrWhiteSpace(step))
            throw new ArgumentException("A valid original VM and step are required.");
        var checkpoint = new Checkpoint(step, attemptId,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            DateTime.UtcNow);
        if (!Waiting.TryAdd(queueId, checkpoint))
            throw new InvalidOperationException("Verification already paused for this VM.");
        Func<CancellationToken, Task>? rejoin;
        try
        {
            rejoin = MigrationQueuePlayback.NotifyWorkerParked(queueId);
            using var wait = MigrationWaitProgress.Start(queueId, step + " · waiting for Resume");
            await checkpoint.Resume.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally {
            ((ICollection<KeyValuePair<int, Checkpoint>>)Waiting)
                .Remove(new KeyValuePair<int, Checkpoint>(queueId, checkpoint));
        }
        if (rejoin is not null) await rejoin(ct).ConfigureAwait(false);
        await MigrationQueuePlayback.WaitIfPausedAsync(ct).ConfigureAwait(false);
    }
}
