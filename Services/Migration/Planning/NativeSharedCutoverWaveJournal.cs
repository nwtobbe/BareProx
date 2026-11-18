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
/// Durable foundation for ONE final ONTAP snapshot shared by native VMs
/// in the SAME prepared wave and on the SAME verified ONTAP volume.
///
/// This journal deliberately does NOT create/delete a snapshot or authorize
/// clones. The live shutdown barrier, shared QCOW2/RAW receipt integration
/// and reference-aware cleanup must all exist before any caller activates it.
/// Historical per-VM snapshot receipts are never rewritten or adopted.
/// </summary>
internal static class NativeSharedCutoverWaveJournal
{
    internal const string PlanStep = "NativeSharedWavePlan";
    internal const string SourceOffStep = "NativeSharedWaveSourceOff";
    internal const string SnapshotStep = "NativeSharedWaveSnapshot";
    internal const string ConversionVerifiedStep = "NativeSharedWaveConversionVerified";

    internal sealed record Member(
        int QueueId, int TargetVmId, Guid AttemptToken, string QueueSha256,
        int SelectedNetappVolumeId, Guid VolumeUuid,
        string SourceVmxPath, string SourceBiosUuid, int DiskMode);

    internal sealed record Cohort(
        Guid WaveId, Guid BatchToken, Guid VolumeUuid,
        string SnapshotName, Member[] Members);

    internal sealed record SourceOffReceipt(
        Guid WaveId, Guid BatchToken, int QueueId, Guid AttemptToken,
        string QueueSha256, string SourceVmxPath, string SourceBiosUuid,
        DateTime VerifiedAtUtc);

    internal sealed record SharedSnapshotReceipt(
        Guid WaveId, Guid BatchToken, Guid VolumeUuid,
        string SnapshotName, Guid SnapshotUuid, int[] MemberQueueIds,
        DateTime VerifiedAtUtc);

    internal sealed record ConversionVerifiedReceipt(
        Guid WaveId, Guid BatchToken, int QueueId, Guid AttemptToken,
        Guid VolumeUuid, Guid SnapshotUuid, string QueueSha256,
        DateTime VerifiedAtUtc);

    internal static Cohort Freeze(
        Guid waveId, Guid batchToken, IReadOnlyList<Member> members)
    {
        if (waveId == Guid.Empty || batchToken == Guid.Empty ||
            members is null || members.Count is < 1 or > NativeMigrationConcurrencyPlan.MaximumParallelMigrations)
            throw new InvalidDataException("Shared cutover requires a distinct nonempty native wave and original run owner.");
        if (members.Any(x => x is null))
            throw new InvalidDataException("Shared snapshot roster contains a missing VM.");
        var ordered = members.OrderBy(x => x.QueueId).ToArray();
        if (ordered.Any(x => x.QueueId <= 0 || x.TargetVmId < 100 ||
                x.AttemptToken == Guid.Empty || x.VolumeUuid == Guid.Empty ||
                x.SelectedNetappVolumeId <= 0 ||
                x.QueueSha256 is not { Length: 64 } ||
                !x.QueueSha256.All(Uri.IsHexDigit) ||
                string.IsNullOrWhiteSpace(x.SourceVmxPath) ||
                NativeVmwarePowerGuard.NormalizeBiosUuid(x.SourceBiosUuid).Length != 32 ||
                x.DiskMode is not (2 or 3)) ||
            ordered.Select(x => x.QueueId).Distinct().Count() != ordered.Length ||
            ordered.Select(x => x.TargetVmId).Distinct().Count() != ordered.Length ||
            ordered.Select(x => x.AttemptToken).Distinct().Count() != ordered.Length ||
            ordered.Select(x => x.SourceVmxPath).Distinct(StringComparer.Ordinal).Count() != ordered.Length ||
            ordered.Select(x => NativeVmwarePowerGuard.NormalizeBiosUuid(x.SourceBiosUuid)).Distinct().Count() != ordered.Length ||
            ordered.Select(x => x.VolumeUuid).Distinct().Count() != 1)
            throw new InvalidDataException(
                "Shared cutover members require unique VMware source/VMID/attempt, the same verified ONTAP volume, and clone-capable disks.");

        var volume = ordered[0].VolumeUuid;
        // Unambiguous, independently scoped ONTAP snapshot name. Unlike the
        // historical cutover prefix it cannot pass per-VM cleanup guards.
        var name = $"bareprox-wave-{waveId:N}-{volume:N}";
        return new Cohort(waveId, batchToken, volume, name, ordered);
    }

    /// <summary>
    /// Resolve the exact ONTAP volume UUID for each prepared VM from
    /// migration-owned pinned volume IDs AND independent infrastructure
    /// inventory. Aliases of one UUID must agree on SVM, volume and
    /// authenticated controller. A mixed-volume wave is split into one
    /// snapshot cohort PER pinned datastore and verified volume. Existing-VMDK references never
    /// participate in ONTAP clone snapshots.
    ///
    /// Read-only planning; the original attempts and pinned source identities
    /// are revalidated transactionally by RegisterAsync before any future
    /// shutdown or snapshot operation.
    /// </summary>
    internal static async Task<Cohort[]> PlanVerifiedVolumesAsync(
        DbContext migration, ApplicationDbContext infrastructure,
        NativeQcow2DatabaseRunLeaseService.Lease batch,
        Guid waveId, IReadOnlyList<int> waveQueueIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(infrastructure);
        if (migration is not MigrationDbContext || batch.Mode != "NativeBatch" ||
            batch.Token == Guid.Empty || waveId == Guid.Empty ||
            waveQueueIds is null || waveQueueIds.Count is < 1 or > NativeMigrationConcurrencyPlan.MaximumParallelMigrations ||
            waveQueueIds.Any(x => x <= 0) ||
            waveQueueIds.Distinct().Count() != waveQueueIds.Count)
            throw new InvalidDataException("Shared snapshot planning requires a distinct original native wave.");

        var ids = waveQueueIds.ToArray();
        var jobs = await migration.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id)).ToArrayAsync(ct);
        var claims = await migration.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .Where(x => ids.Contains(x.QueueItemId)).ToArrayAsync(ct);
        if (jobs.Length != ids.Length || claims.Length != ids.Length)
            throw new InvalidOperationException(
                "Every shared-wave participant requires its frozen queued source and exact original attempt.");
        var pinnedIds = jobs.Where(x => x.OutputDiskModeAtQueue is 2 or 3)
            .Select(x => x.SelectedNetappVolumeIdAtQueue).ToArray();
        if (pinnedIds.Any(x => x is not > 0))
            throw new InvalidDataException("A clone-selected VM lacks its original pinned ONTAP volume.");
        var selectedIds = pinnedIds.Select(x => x!.Value).Distinct().ToArray();
        var volumes = await infrastructure.SelectedNetappVolumes.AsNoTracking()
            .Where(x => selectedIds.Contains(x.Id))
            .ToArrayAsync(ct);
        if (volumes.Length != selectedIds.Length ||
            volumes.Any(x => x.Disabled == true || x.NetappControllerId <= 0 ||
                string.IsNullOrWhiteSpace(x.VolumeName) ||
                string.IsNullOrWhiteSpace(x.Vserver) ||
                !Guid.TryParse(x.Uuid, out var parsed) || parsed == Guid.Empty))
            throw new InvalidDataException("Pinned ONTAP volume UUID, controller or SVM is unavailable.");
        var byId = volumes.ToDictionary(x => x.Id);
        var aliases = volumes.GroupBy(x => Guid.Parse(x.Uuid));
        foreach (var alias in aliases)
            if (alias.Select(x => (x.NetappControllerId, x.Vserver, x.VolumeName))
                .Distinct().Count() != 1)
                throw new InvalidDataException(
                    "Same ONTAP volume UUID appears under conflicting controller/SVM identity; shared snapshot refused.");

        var cohortMembers = new List<Member>();
        foreach (var job in jobs)
        {
            bool manual = !job.NativeQcow2SelectedAtQueue;
            if (job.VmId is not >= 100 || job.MigrationSelectionIdAtQueue is not > 0 ||
                job.Status is "Failed" or "Canceled" or "Done" or "Archived" ||
                (manual ? (job.Status != "Processing" ||
                           job.OutputDiskModeAtQueue is not (2 or 3))
                        : job.NativeQcow2Override == false) ||
                job.VmxPath is not { Length: > 0 } ||
                job.Uuid is not { Length: > 0 })
                throw new InvalidOperationException(
                    "A frozen native/manual wave member lacks its original running route or source identity.");
            // Manual disk conversion has its own typed "Manual" owner,
            // not the automatic QCOW2 route bit. Resolve() intentionally
            // rejects that legacy route mismatch, so the manual branch uses
            // its already pinned explicit 2/3 format instead.
            var mode = manual
                ? (MigrationDiskMode)job.OutputDiskModeAtQueue!.Value
                : MigrationQueuedFormat.Resolve(job.OutputDiskModeAtQueue,
                    job.NativeQcow2SelectedAtQueue, job.OsType == "l26");
            if (mode == MigrationDiskMode.UseVmdks) continue;
            if (mode is not (MigrationDiskMode.Qcow2 or MigrationDiskMode.Raw) ||
                job.SelectedNetappVolumeIdAtQueue is not int volumeId ||
                !byId.TryGetValue(volumeId, out var volume))
                throw new InvalidDataException("Shared snapshot only supports pinned QCOW2/RAW clone conversion.");
            var claim = claims.Single(x => x.QueueItemId == job.Id);
            if (claim.Token == Guid.Empty || claim.Owner != batch.Owner ||
                claim.State != "Running" ||
                claim.TargetVmId != job.VmId ||
                claim.SourceVmxPath != job.VmxPath ||
                claim.SourceBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(job.Uuid))
                throw new InvalidOperationException("Native wave source/VMID/attempt ownership changed.");
            if (manual && !await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                    migration, job.Id, claim.Token, batch.Token, ct))
                throw new InvalidOperationException(
                    "Manual shared-wave planning requires the original Running Manual cutover claim and immutable admission.");
            cohortMembers.Add(new Member(job.Id, job.VmId.Value,
                claim.Token, NativeVmdkQueueReceipt.Fingerprint(job),
                volumeId, Guid.Parse(volume.Uuid), job.VmxPath,
                claim.SourceBiosUuid, (int)mode));
        }
        // Never merge datastore aliases into one snapshot cohort. Give each
        // cohort its own wave identity, including aliases of a physical volume.
        // The coordinator serializes same-volume snapshot creation.
        var selectionByQueue = jobs.ToDictionary(x => x.Id, x => x.MigrationSelectionIdAtQueue);
        return cohortMembers.GroupBy(x => new { Selection = selectionByQueue[x.QueueId], x.VolumeUuid })
            .OrderBy(x => x.Key.Selection).ThenBy(x => x.Key.VolumeUuid)
            .Select((x, index) => Freeze(index == 0 ? waveId : Guid.NewGuid(),
                batch.Token, x.ToArray())).ToArray();
    }

    // Manual clone workers use the original Manual admission, immutable
    // queue fingerprint and per-VM cutover slot. They are NEVER substituted
    // for NativeWindows/NativeLinux guest-preparation workers.
    private static async Task<bool> IsOriginalWaveWorkerAsync(
        DbContext db, NativeQcow2DatabaseRunLeaseService.Lease batch,
        MigrationQueueItem job, MigrationNativeExecutionLease execution,
        Member member, CancellationToken ct)
    {
        if (execution.AttemptToken != member.AttemptToken ||
            execution.RunLeaseToken != batch.Token ||
            execution.WorkerOwner != NativeParallelOwnership.Owner(member.AttemptToken))
            return false;
        if (execution.Mode == "Manual")
            return !job.NativeQcow2SelectedAtQueue &&
                   await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                       db, job.Id, member.AttemptToken, batch.Token, ct);
        return execution.Mode is ("NativeWindows" or "NativeLinux") &&
               job.NativeQcow2SelectedAtQueue &&
               await NativeParallelOwnership.IsAdmittedAsync(
                   db, member.QueueId, batch, ct) &&
               await NativeParallelOwnership.OwnsAsync(
                   db, member.QueueId, member.AttemptToken, batch.Token,
                   execution.Mode, execution.WorkerOwner, ct);
    }

    internal static bool IsValid(Cohort cohort)
    {
        if (cohort is null) return false;
        try
        {
            var canonical = Freeze(cohort.WaveId, cohort.BatchToken, cohort.Members);
            return canonical.VolumeUuid == cohort.VolumeUuid &&
                   canonical.SnapshotName == cohort.SnapshotName &&
                   canonical.Members.SequenceEqual(cohort.Members);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentNullException or
            InvalidOperationException or NullReferenceException)
        {
            return false;
        }
    }

    /// <summary>
    /// Register only after ALL members have finished their source GuestPrep.
    /// The caller must independently verify each member's pinned ONTAP
    /// volume UUID against the infrastructure database. All membership and
    /// original run/attempt ownership is rechecked in this SQLite transaction.
    /// No network requests, source shutdown or disk writes are performed.
    /// </summary>
    internal static async Task RegisterAsync(
        DbContext db, NativeQcow2DatabaseRunLeaseService.Lease batch,
        Cohort group, CancellationToken ct)
    {
        if (db is not MigrationDbContext || !db.Database.IsSqlite() ||
            !IsValid(group) || group.BatchToken != batch.Token ||
            batch.Mode != "NativeBatch")
            throw new InvalidDataException("A native shared snapshot plan requires an exact verified cohort and migration SQLite.");

        var ids = group.Members.Select(x => x.QueueId).ToArray();
        await using var tx = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct);
        var owner = await db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (owner is null || owner.Token != batch.Token ||
            owner.Mode != batch.Mode || owner.Owner != batch.Owner)
            throw new InvalidOperationException("Original native wave batch lease changed.");

        var jobs = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        var attempts = await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .Where(x => ids.Contains(x.QueueItemId)).ToListAsync(ct);
        var workers = await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
            .Where(x => ids.Contains(x.QueueItemId)).ToListAsync(ct);
        if (jobs.Count != ids.Length || attempts.Count != ids.Length ||
            workers.Count != ids.Length ||
            jobs.Any(x => x.MigrationSelectionIdAtQueue is not > 0) ||
            jobs.Select(x => x.MigrationSelectionIdAtQueue).Distinct().Count() != 1 ||
            // A wave ID and physical volume UUID must map to ONE
            // immutable group, even if a future caller supplies disjoint
            // queue IDs. A duplicate plan could otherwise double-POST the
            // same ONTAP name with unrelated membership.
            await db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(x => x.Step == PlanStep && x.DataJson != null &&
                    x.DataJson.Contains(group.SnapshotName), ct) ||
            await db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(x => ids.Contains(x.ItemId) &&
                    (x.Step == PlanStep || x.Step == SourceOffStep || x.Step == SnapshotStep ||
                     x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep ||
                     x.Step == "OperatorPendingCancel"), ct) ||
            await db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(x => x.Step == MigrationDistributedStopWatcher.RequestStep &&
                    x.DataJson == MigrationDistributedStopWatcher.LeaseTag(batch.Token), ct))
            throw new InvalidOperationException("Shared wave already journaled, missing a claim or stopped; no replay.");

        foreach (var member in group.Members)
        {
            var job = jobs.Single(x => x.Id == member.QueueId);
            var claim = attempts.Single(x => x.QueueItemId == member.QueueId);
            var execution = workers.Single(x => x.QueueItemId == member.QueueId);
            if (job.Status is "Done" or "Failed" or "Canceled" or "Archived" ||
                job.VmId != member.TargetVmId ||
                job.SelectedNetappVolumeIdAtQueue != member.SelectedNetappVolumeId ||
                job.OutputDiskModeAtQueue != member.DiskMode ||
                !string.Equals(job.VmxPath, member.SourceVmxPath, StringComparison.Ordinal) ||
                NativeVmwarePowerGuard.NormalizeBiosUuid(job.Uuid) !=
                    NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) ||
                NativeVmdkQueueReceipt.Fingerprint(job) != member.QueueSha256 ||
                claim.Token != member.AttemptToken ||
                claim.State != "Running" ||
                claim.TargetVmId != member.TargetVmId ||
                claim.SourceVmxPath != member.SourceVmxPath ||
                claim.SourceBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) ||
                execution.AttemptToken != member.AttemptToken ||
                execution.RunLeaseToken != batch.Token ||
                execution.WorkerOwner != NativeParallelOwnership.Owner(member.AttemptToken) ||
                !await IsOriginalWaveWorkerAsync(db, batch, job, execution, member, ct))
                throw new InvalidOperationException(
                    "Shared cutover wave member changed its exact source, disk format, frozen plan or original worker identity.");
        }
        var json = JsonSerializer.Serialize(group);
        foreach (var member in group.Members)
        {
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = member.QueueId,
                Utc = DateTime.UtcNow,
                Step = PlanStep,
                Level = "Info",
                Message = "Shared ONTAP cutover wave planned; no shared snapshot has been created.",
                DataJson = json
            });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// AFTER this exact VM was independently verified powered off with its
    /// active flat-disk chain pinned, persist its own immutable membership
    /// proof. The verifier is invoked outside SQLite's short write lock.
    /// This is NOT permission to POST a shared snapshot until EVERY member
    /// has a matching receipt and passes a fresh live inspection.
    /// </summary>
    internal static async Task RecordSourceOffAsync(
        DbContext db, NativeQcow2DatabaseRunLeaseService.Lease batch,
        Cohort group, int queueId,
        Func<CancellationToken, Task> verifySourceOffAndChain,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(verifySourceOffAndChain);
        if (db is not MigrationDbContext || !IsValid(group) ||
            group.BatchToken != batch.Token || batch.Mode != "NativeBatch")
            throw new InvalidDataException("Invalid native shared wave shutdown evidence.");
        var member = group.Members.SingleOrDefault(x => x.QueueId == queueId) ??
            throw new InvalidDataException("VM is not a participant of this immutable shared cutover.");
        await verifySourceOffAndChain(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var exactPlan = JsonSerializer.Serialize(group);
        if (await db.Set<MigrationQueueLog>().AsNoTracking().CountAsync(x =>
                x.ItemId == queueId && x.Step == PlanStep && x.DataJson == exactPlan, ct) != 1 ||
            await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.ItemId == queueId && (x.Step == SourceOffStep || x.Step == SnapshotStep ||
                    x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep ||
                    x.Step == "NativeFailure" || x.Step == "OperatorPendingCancel"), ct) ||
            await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.Step == MigrationDistributedStopWatcher.RequestStep &&
                x.DataJson == MigrationDistributedStopWatcher.LeaseTag(batch.Token), ct))
            throw new InvalidOperationException("Source-off proof cannot be issued for repeated/stopped shared cutover.");
        var os = await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueId && x.AttemptToken == member.AttemptToken &&
                x.RunLeaseToken == batch.Token, ct);
        var job = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct);
        if (os is null ||
            os.WorkerOwner != NativeParallelOwnership.Owner(member.AttemptToken) ||
            !await IsOriginalWaveWorkerAsync(db, batch, job, os, member, ct))
            throw new InvalidOperationException("Original per-VM cutover worker and durable snapshot slot not owned.");
        if (job.VmId != member.TargetVmId ||
            job.VmxPath != member.SourceVmxPath ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(job.Uuid) !=
                NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) ||
            NativeVmdkQueueReceipt.Fingerprint(job) != member.QueueSha256)
            throw new InvalidOperationException("Source changed after its shared-wave planning checkpoint.");
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, Utc = DateTime.UtcNow,
            Step = SourceOffStep, Level = "Info",
            Message = "Original VMware source confirmed powered off with unchanged disk chain; shared wave is not yet snapshotted.",
            DataJson = JsonSerializer.Serialize(new SourceOffReceipt(
                group.WaveId, group.BatchToken, queueId, member.AttemptToken,
                member.QueueSha256, member.SourceVmxPath,
                NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid),
                DateTime.UtcNow))
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Read-only barrier: every expected member must have EXACTLY one
    /// shutdown evidence receipt for THIS original attempt and wave, as
    /// well as its exact durable cutover lease. Each snapshot submission
    /// also requires live source-off and disk-chain verification immediately
    /// before the POST. This database barrier checks the original receipts
    /// and ownership after that live verification.
    /// </summary>
    internal static async Task RequireAllShutdownAsync(
        DbContext db, NativeQcow2DatabaseRunLeaseService.Lease batch,
        Cohort group, CancellationToken ct)
    {
        await RequireUnchangedAsync(db, batch, group, ct);
        var ids = group.Members.Select(x => x.QueueId).ToArray();
        var data = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => ids.Contains(x.ItemId) && x.Step == SourceOffStep)
            .Select(x => new { x.ItemId, x.DataJson }).ToArrayAsync(ct);
        if (data.Length != ids.Length ||
            data.Select(x => x.ItemId).Distinct().Count() != ids.Length)
            throw new InvalidOperationException("Not all native wave participants have an exact powered-off proof.");
        foreach (var member in group.Members)
        {
            var raw = data.Single(x => x.ItemId == member.QueueId).DataJson;
            SourceOffReceipt? receipt;
            try { receipt = raw is null ? null : JsonSerializer.Deserialize<SourceOffReceipt>(raw); }
            catch (JsonException) { receipt = null; }
            if (receipt is null || receipt.WaveId != group.WaveId ||
                receipt.BatchToken != batch.Token ||
                receipt.QueueId != member.QueueId ||
                receipt.AttemptToken != member.AttemptToken ||
                receipt.QueueSha256 != member.QueueSha256 ||
                receipt.SourceVmxPath != member.SourceVmxPath ||
                receipt.SourceBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) ||
                receipt.VerifiedAtUtc == default ||
                receipt.VerifiedAtUtc > DateTime.UtcNow.AddMinutes(1))
                throw new InvalidOperationException("Native shared cutover has a missing or conflicting original source-off receipt.");
        }
    }

    /// <summary>
    /// Immediately AFTER independently verified ONTAP POST+job success,
    /// persist the exact common UUID for every member under one SQLite
    /// transaction. Never enroll this receipt into the historic per-VM
    /// snapshot cleanup engine: it has no group reference awareness.
    /// Failed persistence after a successful POST retains the snapshot for
    /// explicit manual reconciliation, not automated replay.
    /// </summary>
    internal static async Task RecordSharedSnapshotAsync(
        DbContext db, NativeQcow2DatabaseRunLeaseService.Lease batch,
        Cohort group,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot,
        CancellationToken ct)
    {
        if (!IsValid(group) || snapshot is null ||
            snapshot.VolumeUuid != group.VolumeUuid ||
            snapshot.SnapshotUuid == Guid.Empty ||
            snapshot.Name != group.SnapshotName ||
            snapshot.VerifiedAtUtc == default)
            throw new InvalidDataException("Shared snapshot UUID, volume, name or verified time differs from frozen wave.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await RequireAllShutdownAsync(db, batch, group, ct);
        var ids = group.Members.Select(x => x.QueueId).ToArray();
        if (await db.Set<MigrationQueueLog>().AnyAsync(x =>
                ids.Contains(x.ItemId) && x.Step == SnapshotStep, ct))
            throw new InvalidOperationException("A shared snapshot receipt already exists; never replay ONTAP creation.");
        var receipt = new SharedSnapshotReceipt(
            group.WaveId, batch.Token, group.VolumeUuid, snapshot.Name,
            snapshot.SnapshotUuid, ids, snapshot.VerifiedAtUtc);
        string json = JsonSerializer.Serialize(receipt);
        foreach (var member in group.Members)
        {
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = member.QueueId, Utc = DateTime.UtcNow,
                Step = SnapshotStep, Level = "Info", DataJson = json,
                Message = "Shared final ONTAP snapshot UUID verified for the exact wave/volume; retained until all dependent conversions and recovery are reconciled."
            });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Exact, read-only conversion-source authorization. A converter must
    /// invoke this BEFORE entering the shared snapshot namespace, and again
    /// after completing the last clone job. It refuses an unjournaled wave,
    /// an independently chosen snapshot UUID, and any unexpected member.
    ///
    /// It does NOT dispense with live ONTAP snapshot-present, source-off,
    /// disk-chain, mount and physical-clone-range checks.
    /// </summary>
    internal static async Task RequireSharedSourceForConversionAsync(
        DbContext db, NativeQcow2DatabaseRunLeaseService.Lease batch,
        Cohort group, int queueId,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot,
        CancellationToken ct)
    {
        if (!IsValid(group) || snapshot is null ||
            group.BatchToken != batch.Token ||
            !group.Members.Any(x => x.QueueId == queueId) ||
            snapshot.VolumeUuid != group.VolumeUuid ||
            snapshot.SnapshotUuid == Guid.Empty ||
            snapshot.Name != group.SnapshotName ||
            snapshot.VerifiedAtUtc == default)
            throw new InvalidDataException(
                "Shared conversion requires the exact immutable ONTAP wave/volume/snapshot UUID.");
        // AFTER snapshot capture, sibling VMs may finish/retire or fail
        // without changing the bytes of this immutable ONTAP snapshot.
        // Requiring every sibling to remain Running would incorrectly kill
        // slower VM clones when a faster VM reaches Done. Instead require
        // immutable group plan, original off receipts and exact common UUID
        // for ALL members, but an active exact owner only for THIS converter.
        var ids = group.Members.Select(x => x.QueueId).ToArray();
        var rows = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => ids.Contains(x.ItemId) &&
                (x.Step == SnapshotStep || x.Step == PlanStep || x.Step == SourceOffStep))
            .Select(x => new { x.ItemId, x.Step, x.DataJson }).ToArrayAsync(ct);
        var canonicalPlan = JsonSerializer.Serialize(group);
        foreach (var participant in group.Members)
        {
            if (rows.Count(x => x.ItemId == participant.QueueId &&
                x.Step == PlanStep && x.DataJson == canonicalPlan) != 1 ||
                rows.Count(x => x.ItemId == participant.QueueId && x.Step == SourceOffStep) != 1)
                throw new InvalidOperationException(
                    "Original shared snapshot plan or source-off evidence disappeared.");
        }
        var liveOwner = await db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        var memberOwner = group.Members.Single(x => x.QueueId == queueId);
        var execution = await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueId, ct);
        if (liveOwner is null || liveOwner.Token != batch.Token ||
            liveOwner.Owner != batch.Owner || liveOwner.Mode != "NativeBatch" ||
            execution is null || execution.AttemptToken != memberOwner.AttemptToken ||
            execution.RunLeaseToken != batch.Token ||
            execution.Mode is not ("NativeWindows" or "NativeLinux" or "Manual") ||
            execution.WorkerOwner != NativeParallelOwnership.Owner(memberOwner.AttemptToken) ||
            !await NativeParallelOwnership.OwnsAsync(db, queueId,
                memberOwner.AttemptToken, batch.Token,
                execution.Mode, execution.WorkerOwner, ct) ||
            (execution.Mode == "Manual" &&
             !await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                 db, queueId, memberOwner.AttemptToken, batch.Token, ct)))
            throw new InvalidOperationException(
                "Shared snapshot converter lost its original running batch, OS execution or cutover claim.");
        string exact = JsonSerializer.Serialize(new SharedSnapshotReceipt(
            group.WaveId, group.BatchToken, group.VolumeUuid, snapshot.Name,
            snapshot.SnapshotUuid, ids, snapshot.VerifiedAtUtc));
        var snapshots = rows.Where(x => x.Step == SnapshotStep).ToArray();
        if (snapshots.Length != ids.Length ||
            snapshots.Select(x => x.ItemId).Distinct().Count() != ids.Length ||
            snapshots.Any(x => x.DataJson != exact))
            throw new InvalidOperationException(
                "One or more participants lack the same exact shared snapshot creation receipt.");
        var member = group.Members.Single(x => x.QueueId == queueId);
        var current = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueId, ct);
        if (current is null || current.Status is "Failed" or "Canceled" or "Archived" ||
            current.VmId != member.TargetVmId ||
            current.OutputDiskModeAtQueue != member.DiskMode ||
            current.SelectedNetappVolumeIdAtQueue != member.SelectedNetappVolumeId ||
            current.VmxPath != member.SourceVmxPath ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(current.Uuid) !=
                NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) ||
            NativeVmdkQueueReceipt.Fingerprint(current) != member.QueueSha256)
            throw new InvalidOperationException(
                "Shared clone consumer lost its originally pinned source, VMID or disk selection.");
    }

    /// <summary>
    /// Read-only database preflight for the group cleanup owner. New runs
    /// require every original worker's exact exit, irrespective of success.
    /// Historical all-success conversion receipts remain supported. A successful
    /// answer still requires fresh ONTAP state/clone-job checks and one atomic
    /// group DELETE intent; it is NOT permission to DELETE.
    /// </summary>
    internal static async Task<bool> AllDependentsVerifiedForCleanupAsync(
        DbContext db, Cohort group,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot,
        CancellationToken ct)
    {
        if (db is not MigrationDbContext || !IsValid(group) ||
            snapshot is null || snapshot.SnapshotUuid == Guid.Empty ||
            snapshot.VolumeUuid != group.VolumeUuid ||
            snapshot.Name != group.SnapshotName)
            return false;

        // The wave snapshot is a temporary disk-clone source. After EVERY
        // original member has durably sealed its clone submissions and
        // published an exact disk-ready receipt, guest verification/Done must
        // not hold the next wave. ONTAP live job and snapshot state checks
        // remain mandatory in the independent cleanup worker.
        if (await NativeSharedWaveDisksReadyJournal
                .ReadCompleteAsync(db, group, snapshot, ct) is not null)
            return true;

        // Legacy and failed-before-disks-ready runs retain the older
        // conservative original-worker-exit cleanup path.
        var exited = await NativeSharedWaveCleanupExitJournal.AllExitedAsync(db, group, snapshot, ct);
        if (exited.HasValue) return exited.Value;

        var ids = group.Members.Select(x => x.QueueId).ToArray();
        var jobs = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id)).ToArrayAsync(ct);
        if (jobs.Length != ids.Length ||
            jobs.Any(job => job.Status != "Done") ||
            await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                .AnyAsync(x => ids.Contains(x.QueueItemId), ct) ||
            await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                .AnyAsync(x => ids.Contains(x.QueueItemId), ct) ||
            await db.Set<MigrationNativeCutoverLease>().AsNoTracking()
                .AnyAsync(x => ids.Contains(x.QueueItemId), ct))
            return false;

        var entries = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => ids.Contains(x.ItemId) &&
                (x.Step == PlanStep || x.Step == SourceOffStep ||
                 x.Step == SnapshotStep || x.Step == ConversionVerifiedStep ||
                 x.Step == "NativeFailure" || x.Step == "OperatorPendingCancel" ||
                 x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep ||
                 x.Step == "Finished"))
            .Select(x => new { x.ItemId, x.Step, x.Level, x.DataJson })
            .ToArrayAsync(ct);
        if (entries.Any(x => x.Step is "NativeFailure" or "OperatorPendingCancel" ||
                x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep))
            return false;

        string exactPlan = JsonSerializer.Serialize(group);
        string exactShared = JsonSerializer.Serialize(new SharedSnapshotReceipt(
            group.WaveId, group.BatchToken, group.VolumeUuid, snapshot.Name,
            snapshot.SnapshotUuid, ids, snapshot.VerifiedAtUtc));
        foreach (var member in group.Members)
        {
            var job = jobs.Single(x => x.Id == member.QueueId);
            if (job.VmId != member.TargetVmId ||
                job.VmxPath != member.SourceVmxPath ||
                job.SelectedNetappVolumeIdAtQueue != member.SelectedNetappVolumeId ||
                job.OutputDiskModeAtQueue != member.DiskMode ||
                NativeVmwarePowerGuard.NormalizeBiosUuid(job.Uuid) !=
                    NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) ||
                NativeVmdkQueueReceipt.Fingerprint(job) != member.QueueSha256 ||
                entries.Count(x => x.ItemId == member.QueueId &&
                    x.Step == PlanStep) != 1 ||
                entries.Count(x => x.ItemId == member.QueueId &&
                    x.Step == PlanStep && x.DataJson == exactPlan) != 1 ||
                entries.Count(x => x.ItemId == member.QueueId &&
                    x.Step == SourceOffStep) != 1 ||
                entries.Count(x => x.ItemId == member.QueueId &&
                    x.Step == SnapshotStep) != 1 ||
                entries.Count(x => x.ItemId == member.QueueId &&
                    x.Step == SnapshotStep && x.DataJson == exactShared) != 1 ||
                // Finished/Warning is a verified Done with warnings, not
                // a failed clone. Require the same exact conversion receipt,
                // source-off proof, retired leases and Done state below.
                !entries.Any(x => x.ItemId == member.QueueId &&
                    x.Step == "Finished" &&
                    (x.Level == "Info" || x.Level == "Warning")))
                return false;

            var shutdownRaw = entries.Single(x => x.ItemId == member.QueueId &&
                x.Step == SourceOffStep).DataJson;
            SourceOffReceipt? shutdown;
            try { shutdown = shutdownRaw is null ? null :
                    JsonSerializer.Deserialize<SourceOffReceipt>(shutdownRaw); }
            catch (JsonException) { return false; }
            if (shutdown is null ||
                shutdown.WaveId != group.WaveId ||
                shutdown.BatchToken != group.BatchToken ||
                shutdown.QueueId != member.QueueId ||
                shutdown.AttemptToken != member.AttemptToken ||
                shutdown.QueueSha256 != member.QueueSha256 ||
                shutdown.SourceVmxPath != member.SourceVmxPath ||
                shutdown.SourceBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) ||
                shutdown.VerifiedAtUtc == default)
                return false;

            var conversion = entries.Where(x => x.ItemId == member.QueueId &&
                x.Step == ConversionVerifiedStep).ToArray();
            if (conversion.Length != 1 || conversion[0].Level != "Info" ||
                conversion[0].DataJson is null)
                return false;
            ConversionVerifiedReceipt? exact;
            try { exact = JsonSerializer.Deserialize<ConversionVerifiedReceipt>(
                conversion[0].DataJson); }
            catch (JsonException) { return false; }
            if (exact is null || exact.WaveId != group.WaveId ||
                exact.BatchToken != group.BatchToken ||
                exact.QueueId != member.QueueId ||
                exact.AttemptToken != member.AttemptToken ||
                exact.VolumeUuid != snapshot.VolumeUuid ||
                exact.SnapshotUuid != snapshot.SnapshotUuid ||
                exact.QueueSha256 != member.QueueSha256 ||
                exact.VerifiedAtUtc == default)
                return false;
        }
        // An operator or batch stop fence may be persisted against ItemId=0.
        return !await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
            x.Step == MigrationDistributedStopWatcher.RequestStep &&
            x.DataJson == MigrationDistributedStopWatcher.LeaseTag(group.BatchToken), ct);
    }

    /// <summary>
    /// A snapshot must NEVER be created solely from the persisted plan.
    /// A future caller must prove each source VM is powered off NOW and
    /// its flat-disk chain remains pinned, then repeat this read-only
    /// membership check and live power verification immediately before POST.
    /// </summary>
    internal static async Task RequireUnchangedAsync(
        DbContext db, NativeQcow2DatabaseRunLeaseService.Lease batch,
        Cohort group, CancellationToken ct)
    {
        if (db is not MigrationDbContext || !IsValid(group) ||
            batch.Mode != "NativeBatch" || group.BatchToken != batch.Token)
            throw new InvalidDataException("Invalid shared ONTAP cutover group.");
        var tags = group.Members.Select(x => x.QueueId).ToArray();
        var exact = JsonSerializer.Serialize(group);
        var records = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => tags.Contains(x.ItemId) && x.Step == PlanStep)
            .Select(x => new { x.ItemId, x.DataJson }).ToListAsync(ct);
        if (records.Count != group.Members.Length ||
            records.Any(x => x.DataJson != exact) ||
            records.Select(x => x.ItemId).Distinct().Count() != group.Members.Length)
            throw new InvalidOperationException("Shared ONTAP wave membership journal is missing or altered.");
        var owner = await db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (owner is null || owner.Token != batch.Token ||
            owner.Mode != batch.Mode || owner.Owner != batch.Owner)
            throw new InvalidOperationException("Original native shared-wave owner is not active.");
        if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                (tags.Contains(x.ItemId) &&
                    (x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep ||
                     x.Step == "OperatorPendingCancel" ||
                     x.Step == "NativeFailure")) ||
                (x.Step == MigrationDistributedStopWatcher.RequestStep &&
                    x.DataJson == MigrationDistributedStopWatcher.LeaseTag(batch.Token)), ct))
            throw new InvalidOperationException("Stopped/failed native wave cannot authorize a shared ONTAP snapshot.");
        var jobs = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => tags.Contains(x.Id)).ToListAsync(ct);
        var attempts = await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .Where(x => tags.Contains(x.QueueItemId)).ToListAsync(ct);
        var workers = await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
            .Where(x => tags.Contains(x.QueueItemId)).ToListAsync(ct);
        if (jobs.Count != tags.Length || attempts.Count != tags.Length ||
            workers.Count != tags.Length)
            throw new InvalidOperationException("Shared snapshot participants lost their original durable identities.");
        foreach (var member in group.Members)
        {
            var job = jobs.Single(x => x.Id == member.QueueId);
            var claim = attempts.Single(x => x.QueueItemId == member.QueueId);
            var worker = workers.Single(x => x.QueueItemId == member.QueueId);
            if (job.Status is "Done" or "Failed" or "Canceled" or "Archived" ||
                job.VmId != member.TargetVmId ||
                job.SelectedNetappVolumeIdAtQueue != member.SelectedNetappVolumeId ||
                job.OutputDiskModeAtQueue != member.DiskMode ||
                job.VmxPath != member.SourceVmxPath ||
                NativeVmwarePowerGuard.NormalizeBiosUuid(job.Uuid) !=
                    NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) ||
                NativeVmdkQueueReceipt.Fingerprint(job) != member.QueueSha256 ||
                claim.Token != member.AttemptToken ||
                claim.State != "Running" ||
                claim.TargetVmId != member.TargetVmId ||
                claim.SourceVmxPath != member.SourceVmxPath ||
                claim.SourceBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(member.SourceBiosUuid) ||
                worker.AttemptToken != member.AttemptToken ||
                worker.RunLeaseToken != batch.Token ||
                worker.WorkerOwner != NativeParallelOwnership.Owner(member.AttemptToken) ||
                !await IsOriginalWaveWorkerAsync(db, batch, job, worker, member, ct))
                throw new InvalidOperationException(
                    "Shared snapshot member's source identity, fingerprint or original durable cutover owner changed.");
        }
    }
}
