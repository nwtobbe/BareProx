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
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Services.Features;
using BareProx.Models;
using BareProx.Services.Migration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Durable cleanup queue backed by MigrationQueueLogs: immutable Pending receipts
/// and terminal Deleted receipts survive queue archival and process restarts.
/// Per-snapshot durable delete intents, claimed atomically in SQLite, serialize
/// DELETE across instances WITHOUT holding or waiting for the migration-wide
/// run lease. Uncertain outcomes prevent resubmission after a restart.
/// </summary>
public sealed class NativeOntapSnapshotCleanupWorker : BackgroundService
{
    public const string PendingStep = "OntapSnapshotCleanupPending";
    public const string DeletedStep = "OntapSnapshotCleanupDeleted";
    public const string DeleteIntentStep = "OntapSnapshotCleanupDeleteIntent";
    public const string ExplicitRejectedStep = "OntapSnapshotCleanupExplicitlyRejected";
    public const string CheckStep = "OntapSnapshotCleanupCheck";
    public const string Qcow2ReadyStep = "NativeQcow2CleanupReady";
    public const string ManualReadyStep = NativeManualDiskExecutionService.ReadyStep;
    public const string BlockedStep = "OntapSnapshotCleanupBlocked";
    private const int PageSize = 200;
    // Scheduling only: deletion eligibility always comes from durable records.
    private int _lastPendingId;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<NativeOntapSnapshotCleanupWorker> _logger;

    public NativeOntapSnapshotCleanupWorker(IServiceScopeFactory scopes,
        ILogger<NativeOntapSnapshotCleanupWorker> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Migration ownership is finalized (or permanently failed closed) by
        // Program before hosted services start. Do not repeatedly open the
        // guarded migration DbContext when MainDB/dedicated startup failed.
        // Never fall back to MainDB or attempt recovery snapshot deletion.
        using (var startupScope = _scopes.CreateScope())
        {
            var routing = startupScope.ServiceProvider
                .GetRequiredService<MigrationStoreRoutingState>();
            if (routing.IsUnavailable)
            {
                _logger.LogWarning(
                    "ONTAP migration snapshot cleanup disabled because migration database initialization failed at {Phase}. " +
                    "No snapshot, cutover journal or migration ownership was changed.",
                    routing.FailureStage ?? "migration database startup");
                return;
            }
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try { await CheckOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogWarning(ex, "ONTAP cleanup scan could not complete."); }
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        } while (!stoppingToken.IsCancellationRequested);
    }

    private async Task CheckOnceAsync(CancellationToken ct)
    {
        using var queryScope = _scopes.CreateScope();
        using var activity = await MigrationFeatureActivity.TryEnterEnabledAsync(
            queryScope.ServiceProvider.GetRequiredService<IFeatureService>(), ct);
        if (activity is null) return;
        var queryDb = queryScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        // Snapshot cleanup is independent of migration execution ownership.
        // Each completed VM must be eligible even if another VM holds the
        // global migration lease or a separate failed VM retains a cutover
        // slot. The exact, immutable guest/clone completion evidence and
        // per-snapshot atomic DELETE intent guard every destructive action.
        // Exclude resolved/duplicate receipts BEFORE limiting the page. Advance
        // through unresolved work so permanently deferred jobs cannot starve it.
        var unresolved = queryDb.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.Step == PendingStep && x.DataJson != null &&
                !queryDb.Set<MigrationQueueLog>().Any(done => done.ItemId == x.ItemId &&
                    done.Step == DeletedStep && done.DataJson == x.DataJson) &&
                !queryDb.Set<MigrationQueueLog>().Any(earlier => earlier.ItemId == x.ItemId &&
                    earlier.Step == PendingStep && earlier.DataJson == x.DataJson && earlier.Id < x.Id));
        // Stay idle when no durable cleanup work exists. This lightweight
        // existence check still discovers receipts from another instance or
        // after a restart, without loading a page or opening ONTAP sessions.
        if (!await unresolved.AnyAsync(ct))
        {
            _lastPendingId = 0;
            return;
        }
        var cursor = _lastPendingId;
        var pending = await unresolved.Where(x => x.Id > cursor)
            .OrderBy(x => x.Id).Take(PageSize)
            .ToListAsync(ct);
        // A cursor can reach the end while earlier deferred work remains,
        // or another cleaner can resolve the last receipt after AnyAsync.
        // Wrap silently; an empty page is not an active cleanup scan.
        if (pending.Count == 0)
        {
            _lastPendingId = 0;
            return;
        }
        _logger.LogInformation("ONTAP cleanup scan: {Count} pending receipts selected.", pending.Count);
        foreach (var record in pending)
        {
            ct.ThrowIfCancellationRequested();
            _lastPendingId = record.Id;
            // Use an isolated scoped context for each snapshot receipt; a
            // failed or uncertain result must not affect the next receipt.
            using var receiptScope = _scopes.CreateScope();
            var db = receiptScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
            var infrastructure = receiptScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var factory = receiptScope.ServiceProvider.GetRequiredService<NativeOntapControllerSessionFactory>();
            try
            {
                if (string.IsNullOrWhiteSpace(record.DataJson)) continue;
                var receipt = JsonSerializer.Deserialize<NativeOntapCutoverSnapshotService.SnapshotReceipt>(record.DataJson);
                if (receipt is null || receipt.SnapshotUuid == Guid.Empty || receipt.VolumeUuid == Guid.Empty)
                {
                    await RecordStateAsync(db, record, CheckStep, "Invalid persisted cutover snapshot identity; retained for operator inspection.", ct);
                    continue;
                }
                // The existing cleaner is explicitly per-VM and per-attempt.
                // A native shared wave snapshot is referenced by MULTIPLE
                // source VMs, so neither an old pending per-VM receipt nor a
                // forged common-name receipt may authorize DELETE here.
                // A future group-aware cleaner must prove all dependents and
                // retain an unknown/failed member's recovery snapshot.
                if (receipt.Name.StartsWith("bareprox-wave-", StringComparison.Ordinal) ||
                    await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                        x.ItemId == record.ItemId &&
                        x.Step == BareProx.Services.Migration.Planning
                            .NativeSharedCutoverWaveJournal.SnapshotStep, ct))
                {
                    await RecordStateAsync(db, record, CheckStep,
                        "Shared wave snapshot requires reference-aware cleanup for every VM/clone; per-VM deletion refused.", ct);
                    continue;
                }
                // A confirmed resolution is never processed again.
                if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == record.ItemId &&
                    x.Step == DeletedStep && x.DataJson == record.DataJson, ct)) continue;
                var item = await db.Set<MigrationQueueItem>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == record.ItemId, ct);
                if (item is null || item.VmId is not >= 100 || item.SelectedNetappVolumeIdAtQueue is not > 0)
                {
                    await RecordStateAsync(db, record, CheckStep, "Missing pinned queue, VMID or ONTAP volume; snapshot retained.", ct);
                    continue;
                }
                // Do not delete source recovery points of Failed/Cancelled/unverified attempts.
                if (item.Status is not ("Done" or "Archived"))
                {
                    await RecordStateAsync(db, record, CheckStep, "Waiting for a completed migration; failed, cancelled and unverified attempts retain recovery snapshots.", ct);
                    continue;
                }
                if ((item.NativeQcow2SelectedAtQueue && item.OutputDiskModeAtQueue is not (null or 2) &&
                        !NativeDiskCutoverOwnership.AllowsClone(item)) ||
                    (!item.NativeQcow2SelectedAtQueue && item.OutputDiskModeAtQueue is not (1 or 2 or 3)))
                {
                    await RecordStateAsync(db, record, CheckStep, "Queued disk mode does not match a supported cloned-disk cleanup route; retained.", ct);
                    continue;
                }
                // QCOW2 needs its exact guest-verified snapshot receipt. Linux
                // does not write the legacy Windows completion messages.
                // Legacy RAW/VMDK records completion as Status=Done with a
                // VerifyGuest info receipt; it does NOT write Step=Finished.
                // Accept only explicit persisted guest-success evidence, never
                // a generic Timing cutover-finished message.
                if (!await HasGuestVerificationAsync(db, item, record.DataJson, ct))
                {
                    await RecordStateAsync(db, record, CheckStep, "No positive guest completion journal; recovery snapshot retained.", ct);
                    continue;
                }
                var volume = await infrastructure.SelectedNetappVolumes.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == item.SelectedNetappVolumeIdAtQueue, ct);
                if (volume is null || volume.Disabled == true ||
                    !Guid.TryParse(volume.Uuid, out var volumeId) || volumeId != receipt.VolumeUuid)
                {
                    await RecordStateAsync(db, record, CheckStep, "Configured ONTAP volume is unavailable or differs from the receipt; retained.", ct);
                    continue;
                }
                // The snapshot is never guessed from its prefix.
                if (string.IsNullOrEmpty(receipt.Name) ||
                    !receipt.Name.StartsWith("bareprox-cutover-" + item.VmId.Value + "-", StringComparison.Ordinal))
                {
                    await RecordStateAsync(db, record, CheckStep, "Snapshot is not an attempt-owned cutover snapshot for this VM; retained.", ct);
                    continue;
                }
                if (!Guid.TryParseExact(receipt.Name[("bareprox-cutover-" + item.VmId.Value + "-").Length..], "N", out var attempt) ||
                    attempt == Guid.Empty)
                {
                    await RecordStateAsync(db, record, CheckStep, "Cutover snapshot attempt identity is invalid; retained.", ct);
                    continue;
                }

                using var ontap = await factory.OpenAsync(volume.NetappControllerId, ct);
                // A missing/offline/wrong volume must not look like an already
                // deleted snapshot. Verify its configured identity first.
                using var volumeResponse = await MigrationHttpReadRetry.GetAsync(ontap, 
                    $"storage/volumes/{receipt.VolumeUuid:D}?fields=uuid,name,state,svm.name", ct);
                volumeResponse.EnsureSuccessStatusCode();
                using var volumeJson = JsonDocument.Parse(await volumeResponse.Content.ReadAsStringAsync(ct));
                var liveVolume = volumeJson.RootElement;
                if (!Guid.TryParse(liveVolume.GetProperty("uuid").GetString(), out var liveVolumeId) ||
                    liveVolumeId != receipt.VolumeUuid ||
                    liveVolume.GetProperty("name").GetString() != volume.VolumeName ||
                    liveVolume.GetProperty("svm").GetProperty("name").GetString() != volume.Vserver ||
                    liveVolume.GetProperty("state").GetString() != "online")
                {
                    await RecordStateAsync(db, record, CheckStep,
                        "Live ONTAP volume identity/state differs from the pinned configuration; snapshot retained.", ct);
                    continue;
                }
                using var response = await MigrationHttpReadRetry.GetAsync(ontap, 
                    $"storage/volumes/{receipt.VolumeUuid:D}/snapshots/{receipt.SnapshotUuid:D}?fields=uuid,name,owners,expiry_time,snaplock_expiry_time,state", ct);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    await RecordAsync(db, record, DeletedStep, "Snapshot already absent on ONTAP; marked resolved.", ct);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var snap = body.RootElement;
                if (!await HasOnlyExplicitlyRejectedDeletesAsync(db, record, ct))
                {
                    // Another cleaner may currently own this exact snapshot
                    // DELETE, or an old ambiguous intent may need manual
                    // reconciliation. Do NOT write Blocked here: doing so
                    // could fence a concurrent, legitimate in-flight DELETE.
                    _logger.LogInformation(
                        "ONTAP cleanup queue {QueueId} has an unconfirmed or blocked deletion intent; no new DELETE will be submitted.",
                        record.ItemId);
                    continue;
                }
                var reason = DeferralReason(snap, receipt);
                if (reason is not null)
                {
                    await RecordStateAsync(db, record, CheckStep, reason, ct);
                    continue;
                }
                // Verify the live snapshot again before the atomic SQL
                // intent: no forced deletion of SIS clone owners or locks.
                using var currentResponse = await MigrationHttpReadRetry.GetAsync(ontap, 
                    $"storage/volumes/{receipt.VolumeUuid:D}/snapshots/{receipt.SnapshotUuid:D}?fields=uuid,name,owners,state,expiry_time,snaplock_expiry_time", ct);
                if (currentResponse.StatusCode == HttpStatusCode.NotFound)
                {
                    await RecordAsync(db, record, DeletedStep,
                        "Snapshot no longer exists on ONTAP.", ct);
                    continue;
                }
                currentResponse.EnsureSuccessStatusCode();
                using var currentJson = JsonDocument.Parse(
                    await currentResponse.Content.ReadAsStringAsync(ct));
                reason = DeferralReason(currentJson.RootElement, receipt);
                if (reason is not null)
                {
                    await RecordStateAsync(db, record, CheckStep, reason, ct);
                    continue;
                }

                // The Serializable transaction is short and contains ONLY
                // database checks/intent publication. SQLite serializes its
                // writers across instances; no migration-wide lease is used.
                // Its immutable intent fences a second DELETE even after a
                // worker crash or a lost HTTP reply.
                if (!await TryClaimSnapshotDeleteAsync(db, record, item, ct))
                {
                    _logger.LogInformation(
                        "ONTAP cleanup queue {QueueId} could not claim its exact snapshot deletion intent; it remains untouched.",
                        record.ItemId);
                    continue;
                }
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMinutes(10));
                try
                {
                    // This service independently re-reads the exact snapshot
                    // identity before submitting DELETE, then confirms absence.
                    await new NativeOntapCutoverSnapshotService().DeleteVerifiedAsync(
                        ontap, receipt, item.VmId.Value, attempt, deadline.Token);
                }
                catch (NativeOntapCutoverSnapshotService.SnapshotDeleteCloneBusyRejectedException)
                {
                    // Only a definitive HTTP 409 refusal or an ONTAP
                    // DELETE job confirmed terminal-failed with SIS clone
                    // dependency, with its original snapshot UUID still
                    // present, qualifies. Unknown jobs, lost replies and
                    // transport failures retain their unresolved intent.
                    await RecordAsync(db, record, ExplicitRejectedStep,
                        "ONTAP definitively rejected cutover snapshot deletion due to SIS clone dependency. Will recheck in a later cleanup scan.", ct);
                    continue;
                }
                await RecordAsync(db, record, DeletedStep,
                    "Final ONTAP cutover snapshot deletion confirmed.", ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ONTAP snapshot cleanup check failed for queue {QueueId}.", record.ItemId);
                await TryRecordFailureStateAsync(record,
                    "Cleanup check failed; snapshot retained. Inspect server logs. A persisted deletion intent prevents resubmission.", ct);
            }
        }
        if (pending.Count < PageSize) _lastPendingId = 0;
    }

    /// <summary>
    /// Cross-instance, per-snapshot claim. The SERIALIZABLE SQLite write
    /// transaction protects the check + durable intent against a second
    /// cleanup worker, while remaining independent of the migration lease.
    /// No network call or ONTAP DELETE occurs inside this transaction.
    /// </summary>
    private static async Task<bool> TryClaimSnapshotDeleteAsync(
        DbContext db, MigrationQueueLog record,
        MigrationQueueItem item, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.Id == record.Id && x.ItemId == item.Id &&
                x.Step == PendingStep && x.DataJson == record.DataJson, ct) ||
            await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.ItemId == record.ItemId && x.Step == DeletedStep &&
                x.DataJson == record.DataJson, ct) ||
            !await HasOnlyExplicitlyRejectedDeletesAsync(db, record, ct) ||
            !await db.Set<MigrationQueueItem>().AsNoTracking().AnyAsync(x =>
                x.Id == item.Id && (x.Status == "Done" || x.Status == "Archived") &&
                x.VmId == item.VmId &&
                x.SelectedNetappVolumeIdAtQueue == item.SelectedNetappVolumeIdAtQueue &&
                x.NativeQcow2SelectedAtQueue == item.NativeQcow2SelectedAtQueue &&
                x.OutputDiskModeAtQueue == item.OutputDiskModeAtQueue &&
                x.DisksJson == item.DisksJson, ct) ||
            !await HasGuestVerificationAsync(db, item, record.DataJson, ct))
            return false;
        await RecordAsync(db, record, DeleteIntentStep,
            "Exact cutover snapshot deletion claimed independently of migration leases; awaiting confirmed ONTAP absence.", ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private async Task TryRecordFailureStateAsync(MigrationQueueLog record,
        string message, CancellationToken ct)
    {
        // The failed context can still track an unconfirmed intent/completion
        // insert. Diagnostics must not resubmit its changes or abort later items.
        try
        {
            using var failureScope = _scopes.CreateScope();
            var failureDb = failureScope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
            await RecordStateAsync(failureDb, record, CheckStep, message, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception loggingError)
        {
            _logger.LogError(loggingError,
                "Could not persist cleanup failure status for queue {QueueId}; processing other receipts without reusing the failed context.", record.ItemId);
        }
    }

    /// <summary>
    /// The immutable journal is the only basis for repeating a DELETE. A
    /// durable intent without a later definitive 409 SIS-clone rejection
    /// could have reached ONTAP, so it must never be resubmitted.
    /// A Blocked receipt also fences automatic retries (including older
    /// attempts where outcome uncertainty was already recorded).
    /// </summary>
    private static async Task<bool> HasOnlyExplicitlyRejectedDeletesAsync(
        DbContext db, MigrationQueueLog record, CancellationToken ct)
    {
        var events = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == record.ItemId && x.DataJson == record.DataJson &&
                (x.Step == DeleteIntentStep || x.Step == ExplicitRejectedStep ||
                 x.Step == BlockedStep))
            .OrderBy(x => x.Id)
            .Select(x => x.Step).ToListAsync(ct);
        return RejectedDeleteIntentsAreSettled(events);
    }

    // Pure, deterministic journal rule used by the optional local smoke
    // fixtures. Every prior DELETE intent needs its own later definitive
    // rejection; all uncertain outcomes or blocked attempts fail closed.
    internal static bool RejectedDeleteIntentsAreSettled(
        System.Collections.Generic.IEnumerable<string> steps)
    {
        bool outstandingIntent = false;
        foreach (var step in steps)
        {
            if (step == BlockedStep) return false;
            if (step == DeleteIntentStep)
            {
                if (outstandingIntent) return false;
                outstandingIntent = true;
            }
            else if (step == ExplicitRejectedStep)
            {
                if (!outstandingIntent) return false;
                outstandingIntent = false;
            }
        }
        return !outstandingIntent;
    }

    private static async Task<bool> HasGuestVerificationAsync(DbContext db,
        MigrationQueueItem item, string? snapshotJson, CancellationToken ct)
    {
        if (item.NativeQcow2SelectedAtQueue)
            return await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.ItemId == item.Id && x.Step == Qcow2ReadyStep && x.Level == "Info" &&
                x.DataJson == snapshotJson, ct);
        bool manual = item.OutputDiskModeAtQueue == 2 ||
            await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == item.Id &&
                x.Step == NativeManualDiskExecutionService.StartedStep, ct);
        if (manual)
            return await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.ItemId == item.Id && x.Level == "Info" && x.Step == ManualReadyStep &&
                x.DataJson == snapshotJson &&
                (item.Status == "Done" || db.Set<MigrationQueueLog>().Any(done => done.ItemId == item.Id &&
                    done.Step == "Item" && done.Level == "Info" && done.Message.StartsWith("Processing done (run "))), ct);
        return await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.ItemId == item.Id && x.Level == "Info" &&
                ((x.Step == "VerifyGuest" && x.Message.StartsWith("Verified: Windows is running;")) ||
                 (x.Step == "Done" && x.Message.StartsWith("Migration completed successfully;")) ||
                 x.Step == "Finished"), ct);
    }

    internal static string? DeferralReason(JsonElement snap,
        NativeOntapCutoverSnapshotService.SnapshotReceipt receipt,
        bool allowOmittedOwners = false, bool allowOmittedFlexVolState = false)
    {
        if (snap.ValueKind != JsonValueKind.Object ||
            !snap.TryGetProperty("uuid", out var uuid) || uuid.ValueKind != JsonValueKind.String ||
            !Guid.TryParse(uuid.GetString(), out var id) || id != receipt.SnapshotUuid ||
            !snap.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() != receipt.Name)
            return "Live snapshot identity differs from the exact receipt; retained.";
        if (!snap.TryGetProperty("owners", out var owners) || owners.ValueKind == JsonValueKind.Null)
        {
            if (!allowOmittedOwners)
                return "ONTAP omitted snapshot owners; ownership could not be read. Snapshot retained.";
        }
        else if (owners.ValueKind != JsonValueKind.Array)
            return "ONTAP returned malformed snapshot owners; an array is required. Snapshot retained.";
        else if (owners.GetArrayLength() != 0)
            return "ONTAP reports snapshot owners (possibly SIS Clone); waiting for dependency release.";
        if ((snap.TryGetProperty("expiry_time", out var expiry) && expiry.ValueKind != JsonValueKind.Null) ||
            (snap.TryGetProperty("snaplock_expiry_time", out var snaplock) && snaplock.ValueKind != JsonValueKind.Null))
            return "ONTAP reports retention/lock expiry metadata; snapshot retained for operator verification.";
        // ONTAP defines snapshot state for FlexGroup. Its absence on an
        // independently verified FlexVol does not make that snapshot invalid.
        if (!snap.TryGetProperty("state", out var state))
        {
            if (!allowOmittedFlexVolState)
                return "ONTAP omitted snapshot state for a volume not verified as FlexVol. Snapshot retained.";
        }
        else if (state.ValueKind != JsonValueKind.String || state.GetString() != "valid")
            return "ONTAP snapshot state is not valid. Snapshot retained.";
        return null;
    }

    private static async Task RecordStateAsync(DbContext db,
        MigrationQueueLog original, string step, string message, CancellationToken ct)
    {
        var previous = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == original.ItemId && x.DataJson == original.DataJson &&
                (x.Step == CheckStep || x.Step == BlockedStep))
            .OrderByDescending(x => x.Id).Select(x => new { x.Step, x.Message }).FirstOrDefaultAsync(ct);
        // Avoid an ever-growing five-minute journal of identical deferrals.
        if (previous?.Step == step && previous.Message == message) return;
        await RecordAsync(db, original, step, message, ct);
    }

    private static async Task RecordAsync(DbContext db,
        MigrationQueueLog original, string step, string message, CancellationToken ct)
    {
        // A background scan can outlive a reset requested by another
        // instance. Never journal against a receipt that was cleared.
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct)
            : null;
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.Id == original.Id && x.ItemId == original.ItemId &&
                x.Step == PendingStep && x.DataJson == original.DataJson, ct))
            return;
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
            ItemId = original.ItemId, ServerName = original.ServerName,
            Utc = DateTime.UtcNow, Step = step, Level = "Info",
            Message = message, DataJson = original.DataJson
        });
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }
}
