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

using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Wave snapshots are temporary clone sources, not recovery snapshots.
/// A failed migration may release its wave snapshot once every original
/// worker has exited and all identified ONTAP clone operations are terminal.
/// This journal never retires the failed VM's recovery reservations.
/// </summary>
internal static class NativeSharedWaveCleanupExitJournal
{
    internal const string ExitStep = "NativeSharedWaveCleanupWorkerExited";
    internal sealed record Receipt(Guid WaveId, Guid BatchToken, int QueueId,
        Guid AttemptToken, Guid VolumeUuid, Guid SnapshotUuid, string QueueSha256,
        string Status, NativeCloneExecutionWitness.Job[] Jobs,
        bool UnknownCloneOutcome, DateTime ExitedAtUtc);

    internal static async Task RecordAsync(DbContext db,
        NativeSharedCutoverWaveJournal.Cohort group,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot,
        int queueId, Guid attempt, NativeCloneExecutionWitness.Job[] jobs,
        bool unknown, CancellationToken ct)
    {
        if (db is not MigrationDbContext || !NativeSharedCutoverWaveJournal.IsValid(group) ||
            snapshot.VolumeUuid != group.VolumeUuid || snapshot.Name != group.SnapshotName ||
            snapshot.SnapshotUuid == Guid.Empty)
            throw new InvalidDataException("Cleanup exit requires an exact shared snapshot.");
        var member = group.Members.Single(x => x.QueueId == queueId);
        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        var row = await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == queueId, ct);
        if (member.AttemptToken != attempt || !SameQueue(row, member) ||
            row.Status is not ("Done" or "Failed" or "Canceled") ||
            await db.Set<MigrationQueueLog>().AnyAsync(x => x.ItemId == queueId && x.Step == ExitStep, ct))
            throw new InvalidOperationException("Cleanup exit lacks its original terminal worker identity or was already recorded.");
        if (!row.NativeQcow2SelectedAtQueue)
        {
            var original = await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId &&
                    (x.Step == NativeMixedManualCloneAdmission.AdmissionStep ||
                     x.Step == NativeMixedManualCloneAdmission.CutoverClaimStep))
                .Select(x => new { x.Step, x.DataJson }).ToArrayAsync(ct);
            if (original.Length != 2 ||
                original.Count(x => x.Step == NativeMixedManualCloneAdmission.AdmissionStep) != 1 ||
                original.Count(x => x.Step == NativeMixedManualCloneAdmission.CutoverClaimStep) != 1 ||
                !MatchesManualClaims(
                    original.Single(x => x.Step == NativeMixedManualCloneAdmission.AdmissionStep).DataJson,
                    original.Single(x => x.Step == NativeMixedManualCloneAdmission.CutoverClaimStep).DataJson,
                    group, member))
                throw new InvalidOperationException(
                    "Manual shared-wave exit requires the exact immutable admission and cutover receipts.");
        }
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
            ItemId = queueId, ServerName = row.Name, Utc = DateTime.UtcNow,
            Step = ExitStep, Level = unknown ? "Warning" : "Info",
            Message = unknown
                ? "Original wave worker exited; an unknown clone submission outcome still blocks wave snapshot cleanup. Recovery claims preserved."
                : "Original wave worker exited. Wave snapshot cleanup may proceed after all member exits and terminal ONTAP clone checks, regardless of migration success. Recovery claims preserved.",
            DataJson = JsonSerializer.Serialize(new Receipt(group.WaveId, group.BatchToken,
                queueId, attempt, group.VolumeUuid, snapshot.SnapshotUuid, member.QueueSha256,
                row.Status, jobs, unknown, DateTime.UtcNow))
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    // Null means an old run has no new exit evidence: use the existing
    // all-success preflight. Partial/new evidence must never use that fallback.
    internal static async Task<bool?> AllExitedAsync(DbContext db,
        NativeSharedCutoverWaveJournal.Cohort group,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot, CancellationToken ct)
    {
        var ids = group.Members.Select(x => x.QueueId).ToArray();
        var entries = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => ids.Contains(x.ItemId) &&
                (x.Step == ExitStep || x.Step == NativeSharedCutoverWaveJournal.PlanStep ||
                 x.Step == NativeSharedCutoverWaveJournal.SnapshotStep ||
                 x.Step == NativeSharedCutoverWaveJournal.SourceOffStep ||
                 x.Step == NativeParallelOwnership.FailedExitStep ||
                 x.Step == NativeMixedManualCloneAdmission.AdmissionStep ||
                 x.Step == NativeMixedManualCloneAdmission.CutoverClaimStep))
            .ToArrayAsync(ct);
        // The historical no-exit all-success path predates manual workers.
        // New Manual admission/cutover evidence must NEVER be interpreted
        // as an old automatic-only wave, even before its first worker exits.
        if (!entries.Any(x => x.Step == ExitStep))
        {
            if (entries.Any(x => x.Step is
                    NativeMixedManualCloneAdmission.AdmissionStep or
                    NativeMixedManualCloneAdmission.CutoverClaimStep) ||
                await db.Set<MigrationQueueItem>().AsNoTracking()
                    .AnyAsync(x => ids.Contains(x.Id) &&
                        !x.NativeQcow2SelectedAtQueue, ct))
                return false;
            return null;
        }
        var rows = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id)).ToArrayAsync(ct);
        if (rows.Length != ids.Length) return false;
        var attempts = await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .Where(x => ids.Contains(x.QueueItemId)).ToArrayAsync(ct);
        var workers = await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
            .Where(x => ids.Contains(x.QueueItemId)).ToArrayAsync(ct);
        var slots = await db.Set<MigrationNativeCutoverLease>().AsNoTracking()
            .Where(x => ids.Contains(x.QueueItemId)).ToArrayAsync(ct);
        string plan = JsonSerializer.Serialize(group);
        string shared = JsonSerializer.Serialize(new NativeSharedCutoverWaveJournal.SharedSnapshotReceipt(
            group.WaveId, group.BatchToken, group.VolumeUuid, snapshot.Name,
            snapshot.SnapshotUuid, ids, snapshot.VerifiedAtUtc));
        foreach (var member in group.Members)
        {
            var row = rows.Single(x => x.Id == member.QueueId);
            var logs = entries.Where(x => x.ItemId == member.QueueId).ToArray();
            if (!SameQueue(row, member) || row.Status is not ("Done" or "Failed" or "Canceled") ||
                logs.Count(x => x.Step == ExitStep) != 1 ||
                logs.Count(x => x.Step == NativeSharedCutoverWaveJournal.PlanStep) != 1 ||
                !logs.Any(x => x.Step == NativeSharedCutoverWaveJournal.PlanStep && x.DataJson == plan) ||
                logs.Count(x => x.Step == NativeSharedCutoverWaveJournal.SnapshotStep) != 1 ||
                !logs.Any(x => x.Step == NativeSharedCutoverWaveJournal.SnapshotStep && x.DataJson == shared) ||
                logs.Count(x => x.Step == NativeSharedCutoverWaveJournal.SourceOffStep) != 1)
                return false;
            Receipt? exit;
            NativeSharedCutoverWaveJournal.SourceOffReceipt? sourceOff;
            try
            {
                exit = JsonSerializer.Deserialize<Receipt>(logs.Single(x => x.Step == ExitStep).DataJson ?? "null");
                sourceOff = JsonSerializer.Deserialize<NativeSharedCutoverWaveJournal.SourceOffReceipt>(
                    logs.Single(x => x.Step == NativeSharedCutoverWaveJournal.SourceOffStep).DataJson ?? "null");
            }
            catch (JsonException) { return false; }
            // The original manual route cannot borrow generic automatic
            // worker-exit evidence. Require the one-time independently
            // persisted admission AND cutover receipts for THIS queue and
            // immutable wave member, regardless of whether success already
            // retired its execution/attempt/slot rows.
            var manualAdmissions = logs.Where(x =>
                x.Step == NativeMixedManualCloneAdmission.AdmissionStep).ToArray();
            var manualCutovers = logs.Where(x =>
                x.Step == NativeMixedManualCloneAdmission.CutoverClaimStep).ToArray();
            if (manualAdmissions.Length != manualCutovers.Length ||
                manualAdmissions.Length > 1 ||
                (manualAdmissions.Length == 1 &&
                 !MatchesManualClaims(manualAdmissions[0].DataJson,
                     manualCutovers[0].DataJson, group, member)) ||
                (manualAdmissions.Length == 0 && !row.NativeQcow2SelectedAtQueue))
                return false;

            if (!Matches(exit, group, snapshot, member, row.Status) || sourceOff is null ||
                sourceOff.WaveId != group.WaveId || sourceOff.BatchToken != group.BatchToken ||
                sourceOff.QueueId != member.QueueId || sourceOff.AttemptToken != member.AttemptToken ||
                sourceOff.QueueSha256 != member.QueueSha256 || sourceOff.VerifiedAtUtc == default ||
                sourceOff.SourceVmxPath != member.SourceVmxPath ||
                sourceOff.SourceBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid))
                return false;

            var claim = attempts.SingleOrDefault(x => x.QueueItemId == member.QueueId);
            var worker = workers.SingleOrDefault(x => x.QueueItemId == member.QueueId);
            var slot = slots.SingleOrDefault(x => x.QueueItemId == member.QueueId);
            if (row.Status == "Done")
            {
                if (claim is not null || worker is not null || slot is not null) return false;
            }
            else
            {
                // Retained recovery is allowed; active or replacement owners
                // cannot borrow an exited original attempt's cleanup receipt.
                if (!logs.Any(x => x.Step == NativeParallelOwnership.FailedExitStep &&
                        x.DataJson == MigrationDistributedStopWatcher.NativeAttemptTag(member.AttemptToken)) ||
                    (claim is not null && (claim.Token != member.AttemptToken ||
                        claim.State != NativeParallelOwnership.FailedRetainedState ||
                        claim.TargetVmId != member.TargetVmId || claim.SourceVmxPath != member.SourceVmxPath ||
                        claim.SourceBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid))) ||
                    (worker is not null && (claim is null || worker.AttemptToken != member.AttemptToken ||
                        worker.RunLeaseToken != group.BatchToken ||
                        worker.Mode != (manualAdmissions.Length == 1 ? "Manual" :
                            row.OsType == "l26" ? "NativeLinux" : "NativeWindows") ||
                        !NativeDiskCutoverOwnership.IsAttemptOwner(worker.WorkerOwner, member.AttemptToken))) ||
                    (slot is not null && (worker is null || slot.AttemptToken != member.AttemptToken ||
                        slot.BatchRunLeaseToken != group.BatchToken || slot.Owner != worker.WorkerOwner ||
                        slot.TargetVmId != member.TargetVmId || slot.ClusterId != row.ClusterIdAtQueue)))
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Pure post-exit validation: manual admission/cutover receipts survive
    /// successful lease retirement and cannot be replaced with automatic
    /// NativeWindows/NativeLinux admission or a historical terminal label.
    /// </summary>
    private static bool MatchesManualClaims(
        string? admissionJson, string? cutoverJson,
        NativeSharedCutoverWaveJournal.Cohort group,
        NativeSharedCutoverWaveJournal.Member member)
    {
        if (string.IsNullOrWhiteSpace(admissionJson) ||
            admissionJson != cutoverJson)
            return false;
        NativeMixedManualCloneAdmission.Receipt? claim;
        try
        {
            claim = JsonSerializer.Deserialize<
                NativeMixedManualCloneAdmission.Receipt>(admissionJson);
        }
        catch (JsonException) { return false; }
        return claim is not null &&
            claim.WorkerMode == "Manual" &&
            claim.BatchToken == group.BatchToken &&
            claim.AttemptToken == member.AttemptToken &&
            claim.QueueId == member.QueueId &&
            claim.TargetVmId == member.TargetVmId &&
            claim.QueueSha256 == member.QueueSha256 &&
            claim.SourceVmxPath == member.SourceVmxPath &&
            claim.SourceBiosUuid ==
                NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) &&
            claim.DiskMode == member.DiskMode;
    }

    internal static bool Matches(Receipt? exit, NativeSharedCutoverWaveJournal.Cohort group,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot,
        NativeSharedCutoverWaveJournal.Member member, string status) =>
        (status is "Done" or "Failed" or "Canceled") && exit is not null &&
        exit.WaveId == group.WaveId && exit.BatchToken == group.BatchToken &&
        exit.QueueId == member.QueueId && exit.AttemptToken == member.AttemptToken &&
        exit.VolumeUuid == snapshot.VolumeUuid && exit.SnapshotUuid == snapshot.SnapshotUuid &&
        exit.QueueSha256 == member.QueueSha256 && exit.Status == status &&
        exit.ExitedAtUtc != default && !exit.UnknownCloneOutcome && exit.Jobs is not null &&
        exit.Jobs.All(x => x is not null && x.Volume == group.VolumeUuid &&
            x.JobId != Guid.Empty && !string.IsNullOrWhiteSpace(x.Destination) &&
            !string.IsNullOrWhiteSpace(x.Source) && x.Source.StartsWith("./.snapshot/" + group.SnapshotName + "/", StringComparison.Ordinal));

    private static bool SameQueue(MigrationQueueItem row, NativeSharedCutoverWaveJournal.Member member) =>
        row.VmId == member.TargetVmId && row.VmxPath == member.SourceVmxPath &&
        row.SelectedNetappVolumeIdAtQueue == member.SelectedNetappVolumeId &&
        row.OutputDiskModeAtQueue == member.DiskMode &&
        NativeVmwarePowerGuard.NormalizeBiosUuid(row.Uuid) == NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) &&
        NativeVmdkQueueReceipt.Fingerprint(row) == member.QueueSha256;

    // NativeParallelCompletionVerifier independently checked every ONTAP
    // clone job's successful terminal state before it wrote RetiredStep.
    // Long after migration, ONTAP may have pruned the short-lived job IDs;
    // a missing job record is not evidence of failure when these exact,
    // durable all-success retirement receipts still match all wave exits.
    // The caller still checks the live volume, snapshot owners and expiry,
    // and claims one fenced DELETE intent. Mixed/failed/unknown waves must
    // continue using live terminal-job checks and never take this route.
    private sealed record RetirementReceipt(int QueueId, Guid Attempt, string BatchTag,
        string QueueSha256, DateTime VerifiedUtc, NativeCloneExecutionWitness.Job[] Operations);

    internal static async Task<bool> AllSuccessfulClonesRetiredAsync(
        DbContext db, NativeSharedCutoverWaveJournal.Cohort group,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot, CancellationToken ct)
    {
        if (!NativeSharedCutoverWaveJournal.IsValid(group) ||
            snapshot.VolumeUuid != group.VolumeUuid ||
            snapshot.SnapshotUuid == Guid.Empty ||
            snapshot.Name != group.SnapshotName)
            return false;
        var ids = group.Members.Select(x => x.QueueId).ToArray();
        var rows = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id)).ToArrayAsync(ct);
        if (rows.Length != ids.Length || rows.Any(x => x.Status != "Done") ||
            rows.Any(x => !x.NativeQcow2SelectedAtQueue))
            return false;
        // Historical independently retired native-OS job proofs must never
        // stand in for a new Manual worker's completed conversion.
        if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                ids.Contains(x.ItemId) &&
                (x.Step == NativeMixedManualCloneAdmission.AdmissionStep ||
                 x.Step == NativeMixedManualCloneAdmission.CutoverClaimStep), ct))
            return false;
        var logs = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => ids.Contains(x.ItemId) &&
                (x.Step == ExitStep || x.Step == NativeParallelOwnership.RetiredStep))
            .Select(x => new { x.ItemId, x.Step, x.DataJson }).ToArrayAsync(ct);
        foreach (var member in group.Members)
        {
            var receipts = logs.Where(x => x.ItemId == member.QueueId).ToArray();
            if (receipts.Count(x => x.Step == ExitStep) != 1 ||
                receipts.Count(x => x.Step == NativeParallelOwnership.RetiredStep) != 1)
                return false;
            Receipt? exit;
            RetirementReceipt? retired;
            try
            {
                exit = JsonSerializer.Deserialize<Receipt>(
                    receipts.Single(x => x.Step == ExitStep).DataJson ?? "null");
                retired = JsonSerializer.Deserialize<RetirementReceipt>(
                    receipts.Single(x => x.Step == NativeParallelOwnership.RetiredStep).DataJson ?? "null");
            }
            catch (JsonException) { return false; }
            if (!Matches(exit, group, snapshot, member, "Done") ||
                retired is null || retired.QueueId != member.QueueId ||
                retired.Attempt != member.AttemptToken ||
                retired.BatchTag != MigrationDistributedStopWatcher.LeaseTag(group.BatchToken) ||
                retired.QueueSha256 != member.QueueSha256 ||
                retired.VerifiedUtc == default || retired.Operations is null)
                return false;
            // The successful remote job ledger and the later worker-exit
            // ledger must name exactly the same ONTAP operations; parallel
            // finish order need not match operation-submission order.
            var confirmed = retired.Operations
                .OrderBy(x => x.Volume).ThenBy(x => x.JobId)
                .ThenBy(x => x.Source, StringComparer.Ordinal)
                .ThenBy(x => x.Destination, StringComparer.Ordinal)
                .ToArray();
            var exited = exit!.Jobs
                .OrderBy(x => x.Volume).ThenBy(x => x.JobId)
                .ThenBy(x => x.Source, StringComparer.Ordinal)
                .ThenBy(x => x.Destination, StringComparer.Ordinal)
                .ToArray();
            if (confirmed.Length != exited.Length ||
                !confirmed.SequenceEqual(exited) ||
                confirmed.Any(x => x.Volume != group.VolumeUuid ||
                    !x.Source.StartsWith("./.snapshot/" + group.SnapshotName + "/", StringComparison.Ordinal)))
                return false;
        }
        return true;
    }

    internal static async Task RequireTerminalCloneJobsAsync(HttpClient ontap,
        IEnumerable<NativeCloneExecutionWitness.Job> jobs, CancellationToken ct)
    {
        foreach (var id in jobs.Where(x => x.JobId.HasValue).Select(x => x.JobId!.Value).Distinct())
        {
            using var response = await MigrationHttpReadRetry.GetAsync(ontap,
                $"cluster/jobs/{id:D}?fields=state,code", ct);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var state = body.RootElement.GetProperty("state").GetString();
            if (!string.Equals(state, "success", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(state, "failure", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(state, "error", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Shared snapshot clone job is not terminal; wave cleanup deferred.");
        }
    }
}
