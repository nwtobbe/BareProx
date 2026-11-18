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
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>Live readback progress owned by the worker performing the disk conversion.</summary>
internal sealed class NativeDiskVerificationProgress : IDisposable
{
    internal sealed record Snapshot(int QueueId, int DiskNumber, int DiskCount,
        string Format, long ComparedBytes, long ExpectedBytes);

    private static readonly ConcurrentDictionary<(int QueueId, int DiskNumber), NativeDiskVerificationProgress>
        Active = new();
    private readonly (int QueueId, int DiskNumber) _key;
    private readonly int? _vmId;
    private readonly ILogger _logger;
    private readonly int _diskCount;
    private readonly string _format;
    private Snapshot? _latest;
    private long _lastDebugLog;

    internal NativeDiskVerificationProgress(int queueId, int? vmId, int diskNumber, int diskCount,
        string format, ILogger logger)
    {
        _key = (queueId, diskNumber);
        _vmId = vmId;
        _logger = logger;
        _diskCount = diskCount;
        _format = format;
        Active[_key] = this;
    }

    internal Task ReportAsync(long comparedBytes, long expectedBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Volatile.Write(ref _latest, new Snapshot(_key.QueueId, _key.DiskNumber,
            _diskCount, _format, comparedBytes, expectedBytes));

        bool complete = comparedBytes >= expectedBytes;
        long now = Stopwatch.GetTimestamp();
        if (_logger.IsEnabled(LogLevel.Debug) &&
            (comparedBytes == 0 || complete ||
                Stopwatch.GetElapsedTime(_lastDebugLog, now) >= TimeSpan.FromSeconds(30)))
        {
            _lastDebugLog = now;
            double completedFraction = complete ? 1 : Math.Min(0.999, (double)comparedBytes / expectedBytes);
            _logger.LogDebug(
                "Migration queue {QueueId}, VMID {Vmid}: Disk {DiskNumber}/{DiskCount} verifying {DiskFormat}, {Completed:P1} complete ({ComparedBytes:N0}/{ExpectedBytes:N0} bytes compared).",
                _key.QueueId, _vmId, _key.DiskNumber, _diskCount, _format, completedFraction, comparedBytes, expectedBytes);
        }
        return Task.CompletedTask;
    }

    internal static IReadOnlyDictionary<int, Snapshot> ReadQueue()
    {
        return Active.Values
            .Select(entry => Volatile.Read(ref entry._latest))
            .OfType<Snapshot>()
            .GroupBy(progress => progress.QueueId)
            .ToDictionary(group => group.Key, group => group.OrderBy(progress => progress.DiskNumber).First());
    }

    public void Dispose() => Active.TryRemove(KeyValuePair.Create(_key, this));
}
