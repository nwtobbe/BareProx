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

using System.Data;
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// The shared ONTAP wave snapshot is a temporary disk-clone source. A sealed,
/// independently postcondition-checked disk handoff is sufficient to retire
/// that source; Windows/Linux first boot and queue Done are separate owners.
/// This durable receipt NEVER authorizes a retry or mutating clone operation.
/// </summary>
internal static class NativeSharedWaveDisksReadyJournal
{
    internal const string ReadyStep = "NativeSharedWaveDisksReady";
    internal sealed record Receipt(
        Guid WaveId, Guid BatchToken, int QueueId, Guid AttemptToken,
        Guid VolumeUuid, Guid SnapshotUuid, string QueueSha256,
        NativeCloneExecutionWitness.Job[] Jobs, DateTime VerifiedUtc);

    internal static async Task RecordAsync(
        DbContext db, NativeSharedCutoverWaveJournal.Cohort group,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot,
        int queueId, Guid attempt, NativeCloneExecutionWitness.Job[] jobs,
        CancellationToken ct)
    {
        if (db is not MigrationDbContext || !db.Database.IsSqlite() ||
            !NativeSharedCutoverWaveJournal.IsValid(group) ||
            snapshot.SnapshotUuid == Guid.Empty ||
            snapshot.VolumeUuid != group.VolumeUuid ||
            snapshot.Name != group.SnapshotName || jobs is null ||
            jobs.Length > 4096)
            throw new InvalidDataException("Disk-ready wave receipt lacks an exact shared snapshot.");
        var member = group.Members.Single(x => x.QueueId == queueId);
        if (attempt != member.AttemptToken || !ValidJobs(jobs, group))
            throw new InvalidDataException("Disk-ready clone witness differs from the original wave.");

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var row = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct);
        if (!Matches(row, member) ||
            await db.Set<MigrationQueueLog>().AnyAsync(x =>
                x.ItemId == queueId && x.Step == ReadyStep, ct))
            throw new InvalidOperationException("Disk-ready wave receipt is stale or duplicated.");

        var evidence = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                (x.Step == NativeSharedCutoverWaveJournal.PlanStep ||
                 x.Step == NativeSharedCutoverWaveJournal.SnapshotStep ||
                 x.Step == NativeSharedCutoverWaveJournal.SourceOffStep ||
                 x.Step == NativeParallelOwnership.DisksReadyStep ||
                 x.Step == NativeManualDiskExecutionService.ReadyStep))
            .Select(x => new { x.Step, x.Level, x.DataJson }).ToArrayAsync(ct);
        if (!HasImmutableWaveProof(evidence.Select(x => (x.Step, x.DataJson)).ToArray(),
                group, snapshot, member) ||
            (row.NativeQcow2SelectedAtQueue
                ? row.Status != "AutomationNativeCutover" ||
                  evidence.Count(x => x.Step == NativeParallelOwnership.DisksReadyStep &&
                      x.Level == "Info" && x.DataJson == attempt.ToString("D")) != 1
                : row.Status != "Done" ||
                  evidence.Count(x => x.Step == NativeManualDiskExecutionService.ReadyStep &&
                      x.Level == "Info") != 1))
            throw new InvalidOperationException("Original disk-ready checkpoint is absent or not owned.");

        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, ServerName = row.Name, Utc = DateTime.UtcNow,
            Step = ReadyStep, Level = "Info",
            Message = "Disk conversion and original clone witness sealed; first-boot verification continues independently.",
            DataJson = JsonSerializer.Serialize(new Receipt(group.WaveId,
                group.BatchToken, queueId, attempt, group.VolumeUuid,
                snapshot.SnapshotUuid, member.QueueSha256, jobs, DateTime.UtcNow))
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    internal static async Task<Receipt[]?> ReadCompleteAsync(
        DbContext db, NativeSharedCutoverWaveJournal.Cohort group,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot, CancellationToken ct)
    {
        if (db is not MigrationDbContext || !NativeSharedCutoverWaveJournal.IsValid(group) ||
            snapshot is null || snapshot.SnapshotUuid == Guid.Empty ||
            snapshot.VolumeUuid != group.VolumeUuid || snapshot.Name != group.SnapshotName)
            return null;

        var ids = group.Members.Select(x => x.QueueId).ToArray();
        var entries = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => ids.Contains(x.ItemId) &&
                (x.Step == ReadyStep ||
                 x.Step == NativeSharedCutoverWaveJournal.PlanStep ||
                 x.Step == NativeSharedCutoverWaveJournal.SourceOffStep ||
                 x.Step == NativeSharedCutoverWaveJournal.SnapshotStep ||
                 x.Step == NativeParallelOwnership.DisksReadyStep ||
                 x.Step == NativeManualDiskExecutionService.ReadyStep))
            .Select(x => new { x.ItemId, x.Step, x.Level, x.DataJson })
            .ToArrayAsync(ct);
        var rows = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id)).ToArrayAsync(ct);
        if (rows.Length != ids.Length) return null;

        var receipts = new List<Receipt>(ids.Length);
        foreach (var member in group.Members)
        {
            var row = rows.Single(x => x.Id == member.QueueId);
            var logs = entries.Where(x => x.ItemId == member.QueueId).ToArray();
            if (!Matches(row, member) || row.Status is "Archived" or "AutomationPending" ||
                logs.Count(x => x.Step == ReadyStep && x.Level == "Info") != 1 ||
                !HasImmutableWaveProof(logs.Select(x => (x.Step, x.DataJson)).ToArray(),
                    group, snapshot, member))
                return null;
            var checkpoint = row.NativeQcow2SelectedAtQueue
                ? logs.Count(x => x.Step == NativeParallelOwnership.DisksReadyStep &&
                    x.Level == "Info" && x.DataJson == member.AttemptToken.ToString("D")) == 1
                : logs.Count(x => x.Step == NativeManualDiskExecutionService.ReadyStep &&
                    x.Level == "Info") == 1;
            if (!checkpoint) return null;

            Receipt? receipt;
            try
            {
                receipt = JsonSerializer.Deserialize<Receipt>(
                    logs.Single(x => x.Step == ReadyStep).DataJson ?? "null");
            }
            catch (JsonException) { return null; }
            if (receipt is null || receipt.WaveId != group.WaveId ||
                receipt.BatchToken != group.BatchToken ||
                receipt.QueueId != member.QueueId ||
                receipt.AttemptToken != member.AttemptToken ||
                receipt.VolumeUuid != group.VolumeUuid ||
                receipt.SnapshotUuid != snapshot.SnapshotUuid ||
                receipt.QueueSha256 != member.QueueSha256 ||
                receipt.VerifiedUtc == default ||
                receipt.Jobs is null || receipt.Jobs.Length > 4096 ||
                !ValidJobs(receipt.Jobs, group))
                return null;
            receipts.Add(receipt);
        }
        return receipts.ToArray();
    }

    internal static async Task<bool> IsDeletedAsync(DbContext db,
        NativeSharedCutoverWaveJournal.Cohort group,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot, CancellationToken ct)
    {
        if (await ReadCompleteAsync(db, group, snapshot, ct) is null) return false;
        var ids = group.Members.Select(x => x.QueueId).ToArray();
        string shared = JsonSerializer.Serialize(
            new NativeSharedCutoverWaveJournal.SharedSnapshotReceipt(
                group.WaveId, group.BatchToken, group.VolumeUuid, snapshot.Name,
                snapshot.SnapshotUuid, ids, snapshot.VerifiedAtUtc));
        var deleted = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => ids.Contains(x.ItemId) &&
                x.Step == NativeSharedWaveSnapshotCleanupWorker.DeletedStep &&
                x.Level == "Info" && x.DataJson == shared)
            .Select(x => x.ItemId).ToArrayAsync(ct);
        return deleted.Length == ids.Length &&
            deleted.Distinct().Count() == ids.Length;
    }

    private static bool ValidJobs(NativeCloneExecutionWitness.Job[] jobs,
        NativeSharedCutoverWaveJournal.Cohort group) =>
        jobs.All(x => x is not null && x.Volume == group.VolumeUuid &&
            x.JobId.HasValue && x.JobId.Value != Guid.Empty &&
            !string.IsNullOrWhiteSpace(x.Destination) &&
            !string.IsNullOrWhiteSpace(x.Source) &&
            x.Source.StartsWith("./.snapshot/" + group.SnapshotName + "/",
                StringComparison.Ordinal));

    private static bool Matches(MigrationQueueItem row,
        NativeSharedCutoverWaveJournal.Member member) =>
        row.VmId == member.TargetVmId && row.VmxPath == member.SourceVmxPath &&
        row.OutputDiskModeAtQueue == member.DiskMode &&
        row.SelectedNetappVolumeIdAtQueue == member.SelectedNetappVolumeId &&
        NativeVmwarePowerGuard.NormalizeBiosUuid(row.Uuid) ==
            NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) &&
        NativeVmdkQueueReceipt.Fingerprint(row) == member.QueueSha256;

    private static bool HasImmutableWaveProof(
        (string Step, string? DataJson)[] logs,
        NativeSharedCutoverWaveJournal.Cohort group,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot,
        NativeSharedCutoverWaveJournal.Member member)
    {
        var ids = group.Members.Select(x => x.QueueId).ToArray();
        string exactPlan = JsonSerializer.Serialize(group);
        string shared = JsonSerializer.Serialize(
            new NativeSharedCutoverWaveJournal.SharedSnapshotReceipt(
                group.WaveId, group.BatchToken, group.VolumeUuid, snapshot.Name,
                snapshot.SnapshotUuid, ids, snapshot.VerifiedAtUtc));
        if (logs.Count(x => x.Step == NativeSharedCutoverWaveJournal.PlanStep &&
                x.DataJson == exactPlan) != 1 ||
            logs.Count(x => x.Step == NativeSharedCutoverWaveJournal.SnapshotStep &&
                x.DataJson == shared) != 1 ||
            logs.Count(x => x.Step == NativeSharedCutoverWaveJournal.SourceOffStep) != 1)
            return false;
        NativeSharedCutoverWaveJournal.SourceOffReceipt? source;
        try
        {
            source = JsonSerializer.Deserialize<NativeSharedCutoverWaveJournal.SourceOffReceipt>(
                logs.Single(x => x.Step == NativeSharedCutoverWaveJournal.SourceOffStep)
                    .DataJson ?? "null");
        }
        catch (JsonException) { return false; }
        return source is not null && source.WaveId == group.WaveId &&
            source.BatchToken == group.BatchToken &&
            source.QueueId == member.QueueId &&
            source.AttemptToken == member.AttemptToken &&
            source.QueueSha256 == member.QueueSha256 &&
            source.SourceVmxPath == member.SourceVmxPath &&
            source.SourceBiosUuid ==
                NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) &&
            source.VerifiedAtUtc != default;
    }
}
