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
using System.Linq;
using System.Net.Http;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;
namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Before creating a NEW migration snapshot, require all previously
/// recorded shared cutover wave snapshots on the SAME ONTAP volume to have
/// independent durable deletion confirmations. Never delete or adopt the
/// prior snapshot from this path. The dedicated cleanup worker owns DELETE.
/// </summary>
internal static class NativePriorWaveSnapshotGate
{
    internal static async Task WaitAsync(
        MigrationStoreDbContext store, HttpClient ontap, Guid volumeUuid,
        Func<int, string, CancellationToken, Task> reportWaiting,
        CancellationToken ct)
    {
        if (volumeUuid == Guid.Empty)
            throw new ArgumentException("Exact ONTAP volume required.", nameof(volumeUuid));
        var db = store.Db;
        var sampling = new NativeOntapSnapshotSplitWait.SplitProgress();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var snapshots = await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.Step == NativeSharedCutoverWaveJournal.SnapshotStep &&
                    x.DataJson != null)
                .Select(x => x.DataJson).Distinct().ToArrayAsync(ct);
            var deleted = (await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.Step == NativeSharedWaveSnapshotCleanupWorker.DeletedStep &&
                    x.DataJson != null)
                .Select(x => x.DataJson).Distinct().ToArrayAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            var outstanding = new HashSet<Guid>();
            var unresolved = new List<string>();
            foreach (var raw in snapshots)
            {
                if (string.IsNullOrWhiteSpace(raw) || deleted.Contains(raw))
                    continue;
                NativeSharedCutoverWaveJournal.SharedSnapshotReceipt? receipt;
                try
                {
                    receipt = JsonSerializer.Deserialize<
                        NativeSharedCutoverWaveJournal.SharedSnapshotReceipt>(raw);
                }
                catch (JsonException)
                {
                    // An unparseable historical snapshot cannot be assigned
                    // to this volume. Reject rather than trust a corrupted
                    // record or accidentally bypass a dependency.
                    throw new InvalidOperationException(
                        "An unresolved shared-wave snapshot receipt is malformed; manual recovery is required.");
                }
                if (receipt is null || receipt.VolumeUuid == Guid.Empty ||
                    receipt.SnapshotUuid == Guid.Empty)
                    throw new InvalidOperationException(
                        "An unresolved shared-wave snapshot receipt has invalid identity.");
                if (receipt.VolumeUuid == volumeUuid)
                {
                    outstanding.Add(receipt.SnapshotUuid);
                    unresolved.Add(raw);
                }
            }
            if (outstanding.Count == 0) return;

            string progress;
            try
            {
                var splits = await NativeOntapSnapshotSplitWait.ReadStatusAsync(ontap, volumeUuid, ct);
                var count = splits.PendingSplits;

                var sample = sampling.Observe(count);
                progress = "Split progress: " + sample.Percent + "% by file count since this wait began; " + count +
                    " pending file clone splits on this volume. " +
                    (sample.Restarted ? "Progress baseline restarted because new splits appeared. " : "") +
                    (count > 0 ? NativeOntapSnapshotSplitWait.EtaLabel(sample.Eta) + " " : "") +
                    (count == 0
                        ? "No pending clone splits; the previous shared ONTAP snapshot is STILL present in the durable deletion ledger. Waiting for exact verified deletion. "
                        : "Snapshot deletion remains unconfirmed until all clone, ownership and ONTAP checks pass. ");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is HttpRequestException or JsonException or IOException or
                InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException or OperationCanceledException)
            {
                // Display-only observation. Failure cannot authorize a new
                // snapshot or bypass the independent cleanup/deletion gate.
                progress = error is HttpRequestException http && http.StatusCode.HasValue
                    ? "Split progress unavailable: ONTAP returned HTTP " + (int)http.StatusCode.Value + ". "
                    : "Split progress unavailable: ONTAP did not provide a valid split status. ";
            }
            var latestReason = await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(log =>
                    (log.Step == NativeSharedWaveSnapshotCleanupWorker.DeferredStep ||
                     log.Step == NativeSharedWaveSnapshotCleanupWorker.ExplicitlyRejectedStep) &&
                    log.DataJson != null && unresolved.Contains(log.DataJson))
                .OrderByDescending(log => log.Id).Select(log => new { log.Utc, log.Message }).FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(latestReason?.Message))
                progress += "Last cleanup check (" + latestReason.Utc.ToString("u") + "): " + latestReason.Message + " ";
            await reportWaiting(outstanding.Count, progress, ct);
            // Request an immediate background cleanup attempt. Its
            // independent exact ownership, clone and DELETE proofs decide
            // when a deleted receipt can be written.
            NativeSharedWaveSnapshotCleanupWorker.RequestSweep();
            await Task.Delay(TimeSpan.FromMinutes(1), ct);
            db.ChangeTracker.Clear();
        }
    }
}
