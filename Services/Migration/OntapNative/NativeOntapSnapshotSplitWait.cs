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
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Services.Migration.Safety;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Read-only ONTAP file clone split preflight for an EXACT configured volume.
/// Never splits files, deletes snapshots, forces SIS or retries uncertain
/// snapshot creation. An outstanding split only delays the next snapshot POST.
/// </summary>
internal static class NativeOntapSnapshotSplitWait
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    internal static string EtaLabel(TimeSpan? estimate)
    {
        if (!estimate.HasValue)
            return "ETA unavailable until split progress is measured.";
        return "Estimated remaining ~" +
            Math.Max(1, (int)Math.Ceiling(estimate.Value.TotalMinutes)) +
            " min (based on observed split progress).";
    }

    internal sealed record SplitStatus(int PendingSplits, long UnsplitBytes);
    internal sealed record SplitObservation(int Percent, TimeSpan? Eta, bool Restarted);

    internal sealed class SplitProgress
    {
        private int? _baselineCount;
        private int? _previousCount;
        private DateTimeOffset _baselineTime;
        private int _decreases;

        internal SplitObservation Observe(int pendingSplits)
        {
            var now = DateTimeOffset.UtcNow;
            bool restarted = _previousCount.HasValue && pendingSplits > _previousCount.Value;
            if (!_baselineCount.HasValue || restarted)
            {
                _baselineCount = pendingSplits;
                _baselineTime = now;
                _decreases = 0;
            }
            else if (_previousCount.HasValue && pendingSplits < _previousCount.Value)
                _decreases++;
            _previousCount = pendingSplits;

            int baseline = _baselineCount.Value;
            int percent = pendingSplits == 0 ? 100 : baseline > 0
                ? (int)Math.Floor(100d * (baseline - pendingSplits) / baseline) : 0;
            double elapsedSeconds = (now - _baselineTime).TotalSeconds;
            TimeSpan? eta = null;
            if (pendingSplits > 0 && _decreases >= 2 && baseline > pendingSplits && elapsedSeconds >= 90)
            {
                double remainingSeconds = pendingSplits / ((baseline - pendingSplits) / elapsedSeconds);
                if (remainingSeconds <= TimeSpan.FromHours(24).TotalSeconds)
                    eta = TimeSpan.FromSeconds(remainingSeconds);
            }
            return new(percent, eta, restarted);
        }
    }

    internal static async Task<SplitStatus> ReadStatusAsync(
        HttpClient ontap, Guid volumeUuid, CancellationToken ct, bool retryReads = false)
    {
        string uri = $"storage/file/clone/split-status/{volumeUuid:D}";
        using var response = await (retryReads
            ? MigrationHttpReadRetry.GetForSharedSnapshotAsync(ontap, uri, ct)
            : ontap.GetAsync(uri, ct)).ConfigureAwait(false);
        // Fail closed: API/permission failures are not proof that splits
        // are finished. Do not initiate the protected snapshot POST.
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("volume", out var volume) ||
            volume.ValueKind != JsonValueKind.Object ||
            !volume.TryGetProperty("uuid", out var uuid) ||
            uuid.ValueKind != JsonValueKind.String ||
            !Guid.TryParse(uuid.GetString(), out var returned) ||
            returned != volumeUuid ||
            !root.TryGetProperty("pending_splits", out var pending) ||
            pending.ValueKind != JsonValueKind.Number ||
            !pending.TryGetInt32(out int count) || count < 0)
            throw new InvalidDataException(
                "ONTAP clone split status did not identify the pinned volume and pending split count.");
        long bytes = 0;
        var sizeField = root.TryGetProperty("unsplit_clone_size", out var oldSize)
            ? oldSize : root.TryGetProperty("unsplit_size", out var newSize)
                ? newSize : default;
        if (sizeField.ValueKind == JsonValueKind.Number &&
            (!sizeField.TryGetInt64(out bytes) || bytes < 0))
            throw new InvalidDataException("ONTAP unsplit clone size is invalid.");
        return new(count, bytes);
    }

    // Snapshot owners are a separate ONTAP signal: pending_splits may reach zero
    // while a snapshot is still retained by SIS Clone. Do not start a NEW
    // migration snapshot until the exact volume reports no such owner.
    internal static async Task WaitForSisCloneOwnersClearAsync(
        HttpClient ontap, Guid volumeUuid,
        Func<int, CancellationToken, Task> reportWaiting,
        CancellationToken ct, Func<TimeSpan, CancellationToken, Task>? delay = null,
        bool retryReads = false)
    {
        ArgumentNullException.ThrowIfNull(ontap);
        ArgumentNullException.ThrowIfNull(reportWaiting);
        if (volumeUuid == Guid.Empty)
            throw new InvalidDataException("SIS Clone check requires an exact volume UUID.");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int busy = await ReadSisCloneOwnerCountAsync(ontap, volumeUuid, ct, retryReads);
            if (busy == 0) return;
            await reportWaiting(busy, ct).ConfigureAwait(false);
            await (delay ?? ((time, token) => Task.Delay(time, token)))(PollInterval, ct).ConfigureAwait(false);
        }
    }

    internal static async Task<int> ReadSisCloneOwnerCountAsync(
        HttpClient ontap, Guid volumeUuid, CancellationToken ct, bool retryReads = false)
    {
        if (volumeUuid == Guid.Empty || ontap.BaseAddress is not { } address)
            throw new InvalidDataException("SIS Clone check requires an exact controller and volume UUID.");

        var endpoint = new Uri(address,
            $"storage/volumes/{volumeUuid:D}/snapshots?fields=name,owners&max_records=1000");
        var page = endpoint;
        var visited = new HashSet<Uri>();
        int busy = 0;
        while (visited.Count < 1024 && visited.Add(page))
        {
            using var response = await (retryReads
                ? MigrationHttpReadRetry.GetForSharedSnapshotAsync(ontap, page.AbsoluteUri, ct)
                : ontap.GetAsync(page, ct)).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("records", out var records) ||
                records.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("ONTAP snapshot ownership response is invalid.");
            foreach (var snapshot in records.EnumerateArray())
            {
                if (snapshot.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("ONTAP returned a malformed snapshot record.");
                if (!snapshot.TryGetProperty("owners", out var owners) ||
                    owners.ValueKind == JsonValueKind.Null)
                    continue; // ONTAP may omit empty optional owners.
                if (owners.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("ONTAP snapshot owners are malformed.");
                foreach (var owner in owners.EnumerateArray())
                {
                    if (owner.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("ONTAP snapshot owner value is malformed.");
                    var name = owner.GetString();
                    if (name?.Contains("SIS Clone", StringComparison.OrdinalIgnoreCase) == true ||
                        name?.Contains("SISClone", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        busy++;
                        break;
                    }
                }
            }
            if (!root.TryGetProperty("_links", out var links) || links.ValueKind == JsonValueKind.Null)
                return busy;
            if (links.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("ONTAP snapshot pagination links are invalid.");
            if (!links.TryGetProperty("next", out var next) || next.ValueKind == JsonValueKind.Null)
                return busy;
            if (next.ValueKind != JsonValueKind.Object ||
                !next.TryGetProperty("href", out var href) || href.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(href.GetString()) || !Uri.TryCreate(page, href.GetString(), out var continuation) ||
                continuation.GetLeftPart(UriPartial.Authority) != endpoint.GetLeftPart(UriPartial.Authority) ||
                continuation.AbsolutePath != endpoint.AbsolutePath || continuation.UserInfo.Length != 0 ||
                continuation.Fragment.Length != 0)
                throw new InvalidDataException("ONTAP snapshot pagination left the pinned volume endpoint.");
            page = continuation;
        }
        throw new InvalidDataException("ONTAP snapshot pagination did not finish.");
    }

    internal static async Task<bool> WaitForClearAsync(
        HttpClient ontap, Guid volumeUuid,
        Func<int, long, TimeSpan?, CancellationToken, Task> reportWaiting,
        CancellationToken ct, Func<TimeSpan, CancellationToken, Task>? delay = null,
        bool retryReads = false)
    {
        ArgumentNullException.ThrowIfNull(ontap);
        ArgumentNullException.ThrowIfNull(reportWaiting);
        if (volumeUuid == Guid.Empty)
            throw new InvalidDataException("ONTAP split wait requires an exact volume UUID.");
        bool waited = false;
        var progress = new SplitProgress();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var status = await ReadStatusAsync(ontap, volumeUuid, ct, retryReads);
            int count = status.PendingSplits;
            long bytes = status.UnsplitBytes;
            if (count == 0) return waited;
            waited = true;

            var sample = progress.Observe(count);
            await reportWaiting(count, bytes, sample.Eta, ct).ConfigureAwait(false);
            await (delay ?? ((time, token) => Task.Delay(time, token)))(PollInterval, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Snapshot creation was blocked by snapshot-backed clones, either
/// before submission or by a definitive ONTAP rejection. An unknown POST
/// outcome or a still-running ONTAP job cannot use this exception.</summary>
internal sealed class NativeOntapSnapshotCloneBusyRejectedException(string message)
    : InvalidOperationException(message);
