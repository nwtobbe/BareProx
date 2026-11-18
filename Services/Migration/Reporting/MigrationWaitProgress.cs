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

using System.Diagnostics;

namespace BareProx.Services.Migration;

// Display-only state for original live workers. A deadline here cannot pause,
// eject or complete a migration. The existing worker still owns that decision.
internal static class MigrationWaitProgress
{
    private static readonly object Gate = new();
    private static readonly Dictionary<int, List<Wait>> Active = new();

    internal sealed record Snapshot(string Reason, int? RemainingSeconds, string? OnTimeout);

    internal static Wait Start(string reason, TimeSpan? timeout = null, string? onTimeout = null) =>
        Start(MigrationQueuePlayback.CurrentWorkerQueueId, reason, timeout, onTimeout);

    internal static Wait Start(int queueId, string reason, TimeSpan? timeout = null, string? onTimeout = null) =>
        Start(queueId > 0 ? [queueId] : [], reason, timeout, onTimeout);

    internal static Wait Start(IReadOnlyList<int> queueIds, string reason,
        TimeSpan? timeout = null, string? onTimeout = null)
    {
        var wait = new Wait(queueIds, reason, timeout, onTimeout);
        lock (Gate)
        {
            foreach (var id in queueIds)
            {
                if (!Active.TryGetValue(id, out var list))
                    Active[id] = list = [];
                list.Add(wait);
            }
        }
        return wait;
    }

    internal static Snapshot? Current(long queueId)
    {
        if (queueId is <= 0 or > int.MaxValue) return null;
        lock (Gate)
            return Active.TryGetValue((int)queueId, out var list) ? list[^1].Read() : null;
    }

    internal sealed class Wait(IReadOnlyList<int> queueIds, string reason, TimeSpan? timeout,
        string? onTimeout) : IDisposable
    {
        private string _reason = reason;
        private TimeSpan? _timeout = timeout;
        private string? _onTimeout = onTimeout;
        private long _started = Stopwatch.GetTimestamp();

        internal void Describe(string reason)
        {
            lock (Gate) _reason = reason;
        }

        internal void SetTimeoutEffect(string onTimeout)
        {
            lock (Gate) _onTimeout = onTimeout;
        }

        internal void Set(string reason, TimeSpan? timeout, string? onTimeout = null)
        {
            lock (Gate)
            {
                _reason = reason;
                _timeout = timeout;
                _onTimeout = onTimeout;
                _started = Stopwatch.GetTimestamp();
            }
        }

        internal Snapshot Read() => new(_reason,
            _timeout is { } budget ? (int)Math.Ceiling(Math.Max(0,
                (budget - Stopwatch.GetElapsedTime(_started)).TotalSeconds)) : null, _onTimeout);

        public void Dispose()
        {
            lock (Gate)
            {
                foreach (var id in queueIds)
                {
                    if (Active.TryGetValue(id, out var list) && list.Remove(this) && list.Count == 0)
                        Active.Remove(id);
                }
            }
        }
    }
}
