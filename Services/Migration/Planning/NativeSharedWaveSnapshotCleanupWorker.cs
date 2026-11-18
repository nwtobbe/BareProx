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

using System.Net;
using System.Text.Json;
using BareProx.Data;
using BareProx.Services.Features;
using BareProx.Models;
using BareProx.Services.Migration;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Independent, durable cleanup of common ONTAP final cutover snapshots.
/// NEVER infer group completion from a single VM's Done status, infer
/// snapshot deletion from a timeout, or clear the original VM/clone owners.
/// Historical per-VM snapshot cleanup is a separate, unchanged worker.
/// </summary>
internal sealed class NativeSharedWaveSnapshotCleanupWorker(
    IServiceScopeFactory scopes,
    ILogger<NativeSharedWaveSnapshotCleanupWorker> logger) : BackgroundService
{
    internal const string DeleteIntentStep = "NativeSharedWaveDeleteIntent";
    internal const string ExplicitlyRejectedStep = "NativeSharedWaveDeleteExplicitlyRejected";
    internal const string DeletedStep = "NativeSharedWaveDeleted";
    internal const string DeferredStep = "NativeSharedWaveCleanupDeferred";

    // Wake cleanup when a batch finishes rather than waiting for the next
    // periodic sweep. Coalesce notifications; startup still scans durable logs.
    private static readonly SemaphoreSlim cleanupRequested = new(0, 1);
    internal static void RequestSweep()
    {
        try { cleanupRequested.Release(); }
        catch (SemaphoreFullException) { /* A sweep is already requested. */ }
    }

    private int cursor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using (var startup = scopes.CreateScope())
        {
            var routing = startup.ServiceProvider.GetRequiredService<MigrationStoreRoutingState>();
            if (routing.IsUnavailable)
            {
                logger.LogWarning("Shared ONTAP cutover cleanup disabled: dedicated migration DB is unavailable.");
                return;
            }
        }
        do
        {
            try { await SweepAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning(error, "Shared ONTAP snapshot cleanup sweep failed; claims retained."); }
            try
            {
                await cleanupRequested.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        } while (!stoppingToken.IsCancellationRequested);
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        using var activity = await MigrationFeatureActivity.TryEnterEnabledAsync(
            scope.ServiceProvider.GetRequiredService<IFeatureService>(), ct);
        if (activity is null) return;
        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        const int page = 100;
        var pending = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.Id > cursor &&
                x.Step == NativeSharedCutoverWaveJournal.SnapshotStep &&
                x.DataJson != null &&
                !db.Set<MigrationQueueLog>().Any(done =>
                    done.Step == DeletedStep && done.DataJson == x.DataJson))
            .OrderBy(x => x.Id).Take(page).ToArrayAsync(ct);
        foreach (var record in pending)
        {
            ct.ThrowIfCancellationRequested();
            cursor = record.Id;
            try { await ProcessAsync(record, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (CleanupDeferredException deferred)
            {
                // A supported wait condition is readable operational status,
                // not an exception stack every minute.
                await RecordDeferredAsync(record, "Wave snapshot cleanup deferred: " + deferred.Message, ct);
            }
            catch (Exception error)
            {
                // A timeout, ambiguous POST or missing job never authorizes
                // retrying a DELETE. Record only an operator-readable reason.
                logger.LogDebug(error, "Shared ONTAP cleanup diagnostic for snapshot log {LogId}.", record.Id);
                try
                {
                    var diagnostic = error is HttpRequestException http
                        ? http.StatusCode.HasValue ? "ONTAP request returned HTTP " + (int)http.StatusCode.Value + ". Snapshot retained."
                            : "ONTAP could not be reached. Snapshot retained; check network and controller availability."
                        : error is InvalidOperationException or InvalidDataException ? error.Message
                            : "Cleanup could not verify the ONTAP response (" + error.GetType().Name + "). Snapshot retained.";
                    if (diagnostic.Length > 400) diagnostic = diagnostic[..400];
                    await RecordDeferredAsync(record,
                        "Wave snapshot cleanup deferred: " + diagnostic, ct, warning: true);
                }
                catch (Exception reportError) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(reportError,
                        "Cannot journal wave cleanup deferral for snapshot log {LogId}.", record.Id);
                }
            }
        }
        if (pending.Length < page) cursor = 0;
    }

    private async Task ProcessAsync(MigrationQueueLog entry, CancellationToken ct)
    {
        if (entry.DataJson is null) return;
        NativeSharedCutoverWaveJournal.SharedSnapshotReceipt? journal;
        try { journal = JsonSerializer.Deserialize<
            NativeSharedCutoverWaveJournal.SharedSnapshotReceipt>(entry.DataJson); }
        catch (JsonException)
        {
            await RecordDeferredAsync(entry,
                "Wave snapshot cleanup deferred: saved snapshot receipt cannot be decoded. Manual journal review required.", ct, warning: true);
            return;
        }
        // The scheduler and immutable wave planner both accept up to
        // MaximumParallelMigrations VMs. The old <= 8 filter silently
        // ignored every larger wave, leaving its exact ONTAP snapshot forever
        // and holding the following same-volume wave at 100% splits.
        if (journal is null || journal.WaveId == Guid.Empty ||
            journal.BatchToken == Guid.Empty || journal.SnapshotUuid == Guid.Empty ||
            journal.MemberQueueIds is not { Length: > 0 and <= NativeMigrationConcurrencyPlan.MaximumParallelMigrations } ||
            journal.MemberQueueIds.Distinct().Count() != journal.MemberQueueIds.Length)
        {
            await RecordDeferredAsync(entry,
                "Wave snapshot cleanup deferred: invalid wave snapshot identity or roster (supported 1-" +
                NativeMigrationConcurrencyPlan.MaximumParallelMigrations +
                " participants). The snapshot is retained for review.", ct, warning: true);
            return;
        }

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        var infra = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<NativeOntapControllerSessionFactory>();
        var plans = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == entry.ItemId &&
                x.Step == NativeSharedCutoverWaveJournal.PlanStep)
            .Select(x => x.DataJson).ToArrayAsync(ct);
        if (plans.Length != 1 || plans[0] is null)
        {
            await RecordDeferredAsync(entry, "Wave snapshot cleanup deferred: exact source wave plan missing or ambiguous.", ct);
            return;
        }
        NativeSharedCutoverWaveJournal.Cohort? group;
        try { group = JsonSerializer.Deserialize<
            NativeSharedCutoverWaveJournal.Cohort>(plans[0]!); }
        catch (JsonException)
        {
            await RecordDeferredAsync(entry,
                "Wave snapshot cleanup deferred: saved wave plan cannot be decoded. Manual journal review required.", ct, warning: true);
            return;
        }
        if (!NativeSharedCutoverWaveJournal.IsValid(group) ||
            group.BatchToken != journal.BatchToken ||
            group.WaveId != journal.WaveId ||
            group.VolumeUuid != journal.VolumeUuid ||
            group.SnapshotName != journal.SnapshotName ||
            !group.Members.Select(x => x.QueueId).SequenceEqual(journal.MemberQueueIds))
        {
            await RecordDeferredAsync(entry, "Wave snapshot cleanup deferred: frozen wave identity differs from its recorded ONTAP snapshot.", ct);
            return;
        }
        var snapshot = new NativeOntapCutoverSnapshotService.SnapshotReceipt(
            journal.VolumeUuid, journal.SnapshotUuid,
            journal.SnapshotName, journal.VerifiedAtUtc);
        if (!await NativeSharedCutoverWaveJournal.AllDependentsVerifiedForCleanupAsync(
                db, group, snapshot, ct))
        {
            var exits = await NativeSharedWaveCleanupExitJournal.AllExitedAsync(db, group, snapshot, ct);
            // A null result is the historical no-exit-receipt path, NOT proof
            // that the original workers exited. Report actual journal gaps
            // without treating a zero ONTAP split counter as deletion consent.
            var reason = await DescribeMissingWaveProofAsync(db, group, exits, ct);
            await RecordDeferredAsync(entry, "Wave snapshot cleanup deferred: " + reason, ct);
            return;
        }

        var pinned = group.Members.Select(x => x.SelectedNetappVolumeId).Distinct().ToArray();
        var volumes = await infra.SelectedNetappVolumes.AsNoTracking()
            .Where(x => pinned.Contains(x.Id)).ToArrayAsync(ct);
        if (volumes.Length != pinned.Length || volumes.Any(x =>
            x.Disabled == true || x.NetappControllerId <= 0 ||
            !Guid.TryParse(x.Uuid, out var exact) || exact != snapshot.VolumeUuid))
        {
            await RecordDeferredAsync(entry, "Wave snapshot cleanup deferred: pinned ONTAP volume/controller is missing, disabled or has changed identity.", ct);
            return;
        }
        // Disk-ready receipts certify that every clone POST belonging to
        // this immutable wave has been sealed, independent of guest first
        // boot or terminal VM state. Incomplete/legacy waves still follow
        // the original terminal-worker path.
        var diskReady = await NativeSharedWaveDisksReadyJournal
            .ReadCompleteAsync(db, group, snapshot, ct);
        var cleanupIds = group.Members.Select(x => x.QueueId).ToArray();
        var exitJson = diskReady is null
            ? await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => cleanupIds.Contains(x.ItemId) &&
                    x.Step == NativeSharedWaveCleanupExitJournal.ExitStep)
                .Select(x => x.DataJson).ToArrayAsync(ct)
            : Array.Empty<string?>();
        var cloneJobs = diskReady is not null
            ? diskReady.SelectMany(x => x.Jobs).ToArray()
            : exitJson.SelectMany(x =>
                JsonSerializer.Deserialize<NativeSharedWaveCleanupExitJournal.Receipt>(x!)!.Jobs).ToArray();
        var first = volumes[0];
        if (volumes.Any(x => x.NetappControllerId != first.NetappControllerId ||
            x.VolumeName != first.VolumeName || x.Vserver != first.Vserver))
        {
            await RecordDeferredAsync(entry, "Wave snapshot cleanup deferred: shared volume aliases disagree on controller, SVM or name.", ct);
            return;
        }

        // Failed jobs may have accepted asynchronous clones before failing.
        // Never infer remote completion from a terminal queue label or local exit.
        // Both successful and failed ONTAP jobs are terminal for cleanup.
        // Unknown POST outcomes have already been fenced by the exit preflight.
        // Do not replay an uncertain DELETE. However an independently
        // verified absent snapshot MAY be retired without any new DELETE;
        // first prove the live ONTAP volume and exact snapshot UUID.
        using var ontap = await factory.OpenAsync(first.NetappControllerId, ct);
        bool isFlexVol;
        using (var volumeResponse = await MigrationHttpReadRetry.GetAsync(ontap,
            $"storage/volumes/{snapshot.VolumeUuid:D}?fields=uuid,name,state,svm.name,style", ct))
        {
            volumeResponse.EnsureSuccessStatusCode();
            using var volumeBody = JsonDocument.Parse(await volumeResponse.Content.ReadAsStringAsync(ct));
            var live = volumeBody.RootElement;
            if (live.GetProperty("uuid").GetString() != snapshot.VolumeUuid.ToString("D") ||
                live.GetProperty("name").GetString() != first.VolumeName ||
                live.GetProperty("svm").GetProperty("name").GetString() != first.Vserver ||
                live.GetProperty("state").GetString() != "online")
                throw new CleanupDeferredException("Live ONTAP volume identity or online state differs from the saved wave. Snapshot retained.");
            if (!live.TryGetProperty("style", out var style) || style.ValueKind != JsonValueKind.String ||
                style.GetString() is not ("flexvol" or "flexgroup"))
                throw new CleanupDeferredException("ONTAP volume style is unavailable or unsupported. Snapshot retained.");
            isFlexVol = style.GetString() == "flexvol";
        }

        var route = $"storage/volumes/{snapshot.VolumeUuid:D}/snapshots/{snapshot.SnapshotUuid:D}?fields=uuid,name,owners,expiry_time,snaplock_expiry_time,state";
        // A missing exact snapshot is a completed cleanup state only
        // after the configured volume was positively verified above.
        if (await CheckAbsentOrDeferredAsync(ontap, route, snapshot, isFlexVol, ct))
        {
            await MarkDeletedAsync(group, entry.DataJson, ct,
                "Shared final snapshot already absent on the verified ONTAP volume.");
            return;
        }
        // Verify again immediately before claiming the immutable SQL
        // DELETE intent. A stale first read never authorizes mutation.
        if (await CheckAbsentOrDeferredAsync(ontap, route, snapshot, isFlexVol, ct))
        {
            await MarkDeletedAsync(group, entry.DataJson, ct,
                "Shared final snapshot absent after independent ONTAP recheck.");
            return;
        }

        // Every disks-ready receipt was written ONLY after an independent
        // ONTAP job SUCCESS/code-zero GET at the original clone handoff.
        // Do not query short-lived job UUIDs again after SIS splits take hours:
        // the durable, exact sealed ledger survives ONTAP job-history expiry.
        // Fresh ONTAP snapshot UUID/owner/busy checks still protect DELETE.
        // Legacy/failed-before-disks-ready waves require live terminal jobs.
        if (diskReady is null &&
            !await NativeSharedWaveCleanupExitJournal
                .AllSuccessfulClonesRetiredAsync(db, group, snapshot, ct))
            await NativeSharedWaveCleanupExitJournal.RequireTerminalCloneJobsAsync(
                ontap, cloneJobs, ct);
        // Existing pending/unknown DELETE stays fenced; TryClaimDeleteAsync
        // checks the complete ordered journal inside a SERIALIZABLE SQLite
        // transaction and only appends another intent after an explicit
        // terminal rejection of the previous attempt.
        if (!await TryClaimDeleteAsync(group, snapshot, entry.DataJson, ct))
        {
            await RecordDeferredAsync(entry, "Wave snapshot cleanup deferred: a prior DELETE intent is unresolved or exact group ownership no longer validates.", ct);
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            await new NativeOntapCutoverSnapshotService().DeleteVerifiedSharedAsync(
                ontap, snapshot, group, async token =>
                {
                    using var verifyScope = scopes.CreateScope();
                    var exactDb = verifyScope.ServiceProvider
                        .GetRequiredService<MigrationStoreDbContext>().Db;
                    if (!await NativeSharedCutoverWaveJournal
                            .AllDependentsVerifiedForCleanupAsync(
                                exactDb, group, snapshot, token) ||
                        !await HasOutstandingDeleteIntentAsync(
                            exactDb, entry.DataJson, token))
                        throw new InvalidOperationException(
                            "Exact shared snapshot cleanup intent or all-member completion changed immediately before DELETE.");
                }, deadline.Token);
        }
        catch (NativeOntapCutoverSnapshotService.SnapshotDeleteCloneBusyRejectedException)
        {
            // A verified HTTP 409 or terminal failed ONTAP DELETE job
            // with clone-busy reason + exact same snapshot UUID is a
            // definitive rejection, not an uncertain in-flight mutation.
            await RecordExplicitCloneBusyRejectionAsync(group.Members[0].QueueId,
                entry.DataJson, ct);
            return;
        }
        await MarkDeletedAsync(group, entry.DataJson, ct,
            "Shared ONTAP snapshot deletion and exact UUID absence confirmed.");
    }

    // Diagnostics only. Absence of a receipt is never reconstructed from
    // queue status or a live ONTAP split counter, and this method cannot
    // authorize DELETE or replacement wave admission.
    private static async Task<string> DescribeMissingWaveProofAsync(
        DbContext db, NativeSharedCutoverWaveJournal.Cohort group,
        bool? exited, CancellationToken ct)
    {
        var ids = group.Members.Select(x => x.QueueId).ToArray();
        var jobs = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.Status })
            .ToArrayAsync(ct);
        var proofs = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => ids.Contains(x.ItemId) &&
                (x.Step == NativeSharedWaveCleanupExitJournal.ExitStep ||
                 x.Step == NativeSharedWaveDisksReadyJournal.ReadyStep ||
                  x.Step == NativeSharedCutoverWaveJournal.ConversionVerifiedStep ||
                 x.Step == "Finished"))
            .Select(x => new { x.ItemId, x.Step, x.Level })
            .ToArrayAsync(ct);
        var sealedIds = proofs.Where(x =>
                x.Step == NativeSharedWaveDisksReadyJournal.ReadyStep &&
                x.Level == "Info").Select(x => x.ItemId).Distinct().ToHashSet();
        var unsealed = ids.Where(id => !sealedIds.Contains(id)).ToArray();
        var disksNote = sealedIds.Count + "/" + ids.Length +
            " sealed disk-ready wave receipts. " +
            (unsealed.Length == 0 ? "" :
                " Missing disk-ready queue IDs: " + string.Join(", ", unsealed) + ". ");
        var terminal = jobs.Count(x => x.Status is "Done" or "Failed" or "Canceled");
        var failureIds = jobs.Where(x => x.Status is "Failed" or "Canceled")
            .Select(x => x.Id).ToArray();
        var warningIds = proofs.Where(x => x.Step == "Finished" &&
                x.Level == "Warning").Select(x => x.ItemId).Distinct().ToArray();
        // Neither a terminal Failed row nor a verified Finished/Warning
        // is by itself a reason to retain the temporary clone-source
        // snapshot. We still require exact exited-worker/clone witnesses,
        // plus live ONTAP owner/job and fenced DELETE proof.
        var terminalNote = (failureIds.Length == 0 ? "" :
                " Terminal Failed/Canceled queue IDs: " +
                string.Join(", ", failureIds) + " (not an automatic DELETE veto).") +
            (warningIds.Length == 0 ? "" :
                " Finished with warnings queue IDs: " +
                string.Join(", ", warningIds) + " (not a DELETE veto).");
        var exitedIds = proofs.Where(x =>
                x.Step == NativeSharedWaveCleanupExitJournal.ExitStep)
            .Select(x => x.ItemId).Distinct().Count();
        var pending = group.Members
            .Where(x => !jobs.Any(job => job.Id == x.QueueId &&
                job.Status is "Done" or "Failed" or "Canceled"))
            .Select(x => x.QueueId).ToArray();
        var pendingText = pending.Length == 0 ? "" :
            " Nonterminal/missing queue IDs: " + string.Join(", ", pending) + ".";
        if (exited is null)
        {
            var conversions = proofs.Where(x =>
                    x.Step == NativeSharedCutoverWaveJournal.ConversionVerifiedStep)
                .Select(x => x.ItemId).Distinct().Count();
            var finished = proofs.Where(x =>
                    x.Step == "Finished" &&
                    (x.Level == "Info" || x.Level == "Warning"))
                .Select(x => x.ItemId).Distinct().Count();
            return disksNote + "Legacy fallback: no original worker-exit receipts; " +
                terminal + "/" + ids.Length + " terminal queue states, " +
                conversions + "/" + ids.Length + " conversion receipts and " +
                finished + "/" + ids.Length + " verified Finished records (including Done with warnings)." +
                terminalNote + pendingText + " Snapshot retained.";
        }
        return disksNote + exitedIds + "/" + ids.Length +
            " original worker-exit receipts; " + terminal + "/" +
            ids.Length + " terminal queue states. Exit identity, recovery " +
            "ownership or clone witness validation incomplete." +
            terminalNote + pendingText + " Snapshot retained.";
    }

    // Keep one journal entry per changed reason for an immutable snapshot,
    // not one entry per five-minute poll or per VM in the same wave.
    // This is diagnostic only: it never relaxes deletion eligibility.
    private async Task RecordDeferredAsync(MigrationQueueLog snapshot, string reason, CancellationToken ct, bool warning = false)
    {
        if (string.IsNullOrWhiteSpace(snapshot.DataJson)) return;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.Id == snapshot.Id && x.Step == NativeSharedCutoverWaveJournal.SnapshotStep &&
                x.DataJson == snapshot.DataJson, ct))
            return;
        var prior = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.Step == DeferredStep && x.DataJson == snapshot.DataJson)
            .OrderByDescending(x => x.Id)
            .Select(x => x.Message).FirstOrDefaultAsync(ct);
        if (prior == reason) return;
        logger.Log(warning ? LogLevel.Warning : LogLevel.Information,
            "Shared ONTAP cleanup for snapshot log {LogId}: {Reason}", snapshot.Id, reason);
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = snapshot.ItemId, ServerName = snapshot.ServerName,
            Utc = DateTime.UtcNow, Step = DeferredStep, Level = "Info",
            Message = reason, DataJson = snapshot.DataJson
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private sealed class CleanupDeferredException(string reason) : Exception(reason) { }

    // Missing owners is already supported for shared-wave normal DELETE:
    // ONTAP omits optional empty collections. Malformed or nonempty owners
    // still defer. ONTAP remains the final dependency guard on non-forced DELETE.
    private static async Task<bool> CheckAbsentOrDeferredAsync(HttpClient ontap,
        string url, NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot,
        bool isFlexVol, CancellationToken ct)
    {
        using var response = await MigrationHttpReadRetry.GetAsync(ontap, url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return true;
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var reason = NativeOntapSnapshotCleanupWorker.DeferralReason(body.RootElement, snapshot,
            allowOmittedOwners: true, allowOmittedFlexVolState: isFlexVol);
        if (reason is not null) throw new CleanupDeferredException(reason);
        return false;
    }

    private static async Task<bool> CanSubmitDeleteAsync(DbContext db,
        string dataJson, CancellationToken ct)
    {
        var events = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.DataJson == dataJson &&
                (x.Step == DeleteIntentStep || x.Step == ExplicitlyRejectedStep ||
                 x.Step == DeletedStep))
            .OrderBy(x => x.Id).Select(x => x.Step).ToArrayAsync(ct);
        bool outstanding = false;
        foreach (var step in events)
        {
            if (step == DeletedStep) return false;
            if (step == DeleteIntentStep)
            {
                if (outstanding) return false;
                outstanding = true;
            }
            else if (step == ExplicitlyRejectedStep)
            {
                if (!outstanding) return false;
                outstanding = false;
            }
        }
        return !outstanding;
    }

    private static async Task<bool> HasOutstandingDeleteIntentAsync(
        DbContext db, string dataJson, CancellationToken ct)
    {
        var events = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.DataJson == dataJson &&
                (x.Step == DeleteIntentStep || x.Step == ExplicitlyRejectedStep ||
                 x.Step == DeletedStep))
            .OrderBy(x => x.Id).Select(x => x.Step).ToArrayAsync(ct);
        bool outstanding = false;
        foreach (var step in events)
        {
            if (step == DeletedStep) return false;
            if (step == DeleteIntentStep)
            {
                if (outstanding) return false;
                outstanding = true;
            }
            else if (step == ExplicitlyRejectedStep)
            {
                if (!outstanding) return false;
                outstanding = false;
            }
        }
        return outstanding && events.Length != 0 &&
            events[^1] == DeleteIntentStep;
    }

    private async Task<bool> TryClaimDeleteAsync(
        NativeSharedCutoverWaveJournal.Cohort group,
        NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot,
        string dataJson, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.Step == NativeSharedCutoverWaveJournal.SnapshotStep && x.DataJson == dataJson, ct) ||
            !await NativeSharedCutoverWaveJournal.AllDependentsVerifiedForCleanupAsync(
                db, group, snapshot, ct) ||
            !await CanSubmitDeleteAsync(db, dataJson, ct))
            return false;
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = group.Members[0].QueueId, Utc = DateTime.UtcNow,
            Step = DeleteIntentStep, Level = "Info", DataJson = dataJson,
            Message = "One exact durable group DELETE intent claimed for all terminal shared snapshot workers; migration success is not required."
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        logger.LogDebug("Migration wave {WaveId}, volume {VolumeUuid}: committed delete intent for shared snapshot {SnapshotUuid}.",
            group.WaveId, group.VolumeUuid, snapshot.SnapshotUuid);
        return true;
    }

    private async Task MarkDeletedAsync(
        NativeSharedCutoverWaveJournal.Cohort group,
        string dataJson, CancellationToken ct, string message)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.Step == NativeSharedCutoverWaveJournal.SnapshotStep && x.DataJson == dataJson, ct) ||
            await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.Step == DeletedStep && x.DataJson == dataJson, ct))
            return;
        foreach (var member in group.Members)
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = member.QueueId, Utc = DateTime.UtcNow,
                Step = DeletedStep, Level = "Info",
                DataJson = dataJson, Message = message
            });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        logger.LogInformation("Migration wave {WaveId}, volume {VolumeUuid}: shared snapshot removal verified for {MemberCount} members.",
            group.WaveId, group.VolumeUuid, group.Members.Length);
    }

    /// <summary>
    /// EACH definitively rejected DELETE must settle its OWN preceding
    /// intent. Deduplicating by step + snapshot JSON made a second HTTP 409
    /// irrecoverable: the 2nd intent stayed outstanding forever. Never write
    /// this event for a timeout, transport error, ambiguous POST or an ONTAP
    /// job that was accepted but has not reached a known terminal rejection.
    /// </summary>
    private async Task RecordExplicitCloneBusyRejectionAsync(
        int queueId, string dataJson, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        if (!await HasOutstandingDeleteIntentAsync(db, dataJson, ct))
            throw new InvalidOperationException(
                "Cannot record clone-busy rejection without one exact outstanding shared-wave DELETE intent.");
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId,
            Utc = DateTime.UtcNow,
            Step = ExplicitlyRejectedStep,
            Level = "Info",
            DataJson = dataJson,
            Message = "ONTAP definitively rejected this shared-wave snapshot DELETE because SIS Clone still depends on it; future scheduled cleanup may retry after owners clear."
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
