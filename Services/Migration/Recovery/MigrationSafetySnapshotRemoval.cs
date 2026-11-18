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
using System.Globalization;
using System.Net;
using System.Text.Json;
using BareProx.Data;
using BareProx.Services.Features;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.OntapNative.Storage;
using BareProx.Services.Migration.Recovery;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration;

/// <summary>Processes explicit safety-snapshot deletions after their queue items have been removed.</summary>
internal sealed class MigrationSafetySnapshotRemoval(IServiceScopeFactory scopes,
    ILogger<MigrationSafetySnapshotRemoval> logger) : BackgroundService
{
    internal const string QueueRemovedStep = "Queue removal";
    internal const string DeferredRevertRemovalStep = "OperatorQueueRemoveAfterRevertClone";
    private const string RequestedStep = "MigrationSafetySnapshotDeleteRequested";
    internal const string IntentStep = "MigrationSafetySnapshotDeleteIntent";
    internal const string RejectedStep = "MigrationSafetySnapshotDeleteRejected";
    internal const string ResolvedStep = "MigrationSafetySnapshotDeleteResolved";
    private const string StatusStep = "MigrationSafetySnapshotDeleteStatus";

    internal sealed record Snapshot(int VmId, int ControllerId, Guid ClusterUuid,
        Guid VolumeUuid, Guid SnapshotUuid, string Name, DateTime CapturedUtc)
    {
        internal string Route => $"storage/volumes/{VolumeUuid:D}/snapshots/{SnapshotUuid:D}";
    }

    private static readonly SemaphoreSlim sweepRequested = new(0, 1);
    private int cursor;

    internal static bool IsSafetySnapshotName(string? name, int vmid)
    {
        string prefix = FormattableString.Invariant($"BareProx.Migration.VMID.{vmid}.");
        return vmid >= 100 && name is not null && name.StartsWith(prefix, StringComparison.Ordinal) &&
            DateTime.TryParseExact(name[prefix.Length..], "yyyyMMdd.HHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    internal static async Task<Snapshot?> ReadAsync(DbContext db, MigrationQueueItem item, CancellationToken ct)
    {
        var receipts = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == item.Id && x.Step == MigrationSourceManifestService.Step)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct);
        if (receipts.Length != 1) return null;
        try
        {
            var manifest = MigrationRevertManifest.ReadSnapshotIdentity(item, receipts[0]);
            return IsSafetySnapshotName(manifest.SnapshotName, manifest.TargetVmid)
                ? new(manifest.TargetVmid, manifest.NetappControllerId, Guid.Parse(manifest.OntapClusterUuid),
                    manifest.VolumeUuid, manifest.SnapshotUuid, manifest.SnapshotName, manifest.CapturedUtc)
                : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    internal static async Task<HttpClient> OpenVerifiedClusterAsync(ApplicationDbContext infrastructure,
        NativeOntapRestClientFactory factory, Snapshot snapshot, CancellationToken ct)
    {
        var controller = await infrastructure.NetappControllers.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == snapshot.ControllerId, ct)
            ?? throw new InvalidDataException("The original ONTAP controller is unavailable.");
        var ontap = factory.Create(controller);
        try
        {
            using var response = await ontap.GetAsync("cluster?fields=uuid", ct);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!json.RootElement.TryGetProperty("uuid", out var uuid) ||
                !Guid.TryParse(uuid.GetString(), out var live) || live != snapshot.ClusterUuid)
                throw new InvalidDataException("The ONTAP cluster differs from the original snapshot receipt.");
            return ontap;
        }
        catch
        {
            ontap.Dispose();
            throw;
        }
    }

    internal static async Task StageRequestAsync(DbContext db, MigrationQueueItem item,
        Snapshot snapshot, CancellationToken ct)
    {
        var request = await db.Set<MigrationQueueLog>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.ItemId == item.Id && x.Step == RequestedStep, ct);
        string payload = JsonSerializer.Serialize(snapshot);
        if (request is null)
            db.Set<MigrationQueueLog>().Add(Entry(item.Id, item.Name, payload, RequestedStep,
                "Operator requested deletion of the exact migration safety snapshot after queue removal."));
        else if (request.DataJson != payload)
            throw new InvalidOperationException("This queue item already has a request for a different snapshot.");
    }

    internal static async Task ScheduleAfterRevertCloneAsync(MigrationDbContext db, int id,
        Guid attempt, Guid? snapshotUuid, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (!await db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(x => x.Id == 1 &&
            x.Mode == "Revert" && x.Token == attempt && x.Owner == "revert-" + attempt.ToString("N"), ct))
            throw new InvalidOperationException("The Revert owner changed. Reopen Remove and review the current state.");
        var item = await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == id, ct);
        if (snapshotUuid.HasValue)
        {
            var snapshot = await ReadAsync(db, item, ct);
            if (snapshot is null || snapshot.SnapshotUuid != snapshotUuid.Value)
                throw new InvalidOperationException("The recorded safety snapshot changed. Reopen Remove to review it.");
            await StageRequestAsync(db, item, snapshot, ct);
        }
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == id &&
            x.Step == DeferredRevertRemovalStep, ct))
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = id, ServerName = item.Name, Utc = DateTime.UtcNow, Level = "Info",
                Step = DeferredRevertRemovalStep,
                Message = "Operator requested removal after the journaled Revert clone job finishes."
            });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        RequestSweep();
    }

    internal static void RequestSweep()
    {
        try { sweepRequested.Release(); }
        catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using (var startup = scopes.CreateScope())
            if (startup.ServiceProvider.GetRequiredService<MigrationStoreRoutingState>().IsUnavailable)
                return;

        do
        {
            try
            {
                await SweepAsync(stoppingToken);
                await sweepRequested.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogWarning(error, "Could not scan requested migration safety snapshot deletions.");
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
        } while (!stoppingToken.IsCancellationRequested);
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        using var activity = await MigrationFeatureActivity.TryEnterEnabledAsync(
            scope.ServiceProvider.GetRequiredService<IFeatureService>(), ct);
        if (activity is null) return;
        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        if (db is not MigrationDbContext migrationDb) return;

        await ProcessDeferredRevertRemovalAsync(scope.ServiceProvider, migrationDb, ct);

        const int pageSize = 50;
        var requests = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(r => r.Id > cursor && r.Step == RequestedStep && r.DataJson != null &&
                !db.Set<MigrationQueueItem>().Any(item => item.Id == r.ItemId) &&
                db.Set<MigrationQueueLog>().Any(removed => removed.ItemId == r.ItemId &&
                    removed.Step == QueueRemovedStep && removed.Id > r.Id) &&
                !db.Set<MigrationQueueLog>().Any(done => done.ItemId == r.ItemId &&
                    done.Step == ResolvedStep && done.DataJson == r.DataJson))
            .OrderBy(x => x.Id).Take(pageSize).ToArrayAsync(ct);
        foreach (var request in requests)
        {
            cursor = request.Id;
            await using var work = scopes.CreateAsyncScope();
            var requestDb = work.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMinutes(3));
                await ProcessAsync(requestDb, work.ServiceProvider, request, deadline.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                requestDb.ChangeTracker.Clear();
                if (await RecordStatusAsync(requestDb, request,
                    "Safety snapshot deletion could not be verified. Inspect the server log and the ONTAP snapshot; an unresolved DELETE intent prevents replay.", ct))
                    logger.LogWarning("Safety snapshot deletion for queue {QueueId} could not be verified ({ErrorType}).",
                        request.ItemId, error.GetType().Name);
            }
        }
        if (requests.Length < pageSize) cursor = 0;
    }

    private async Task ProcessDeferredRevertRemovalAsync(IServiceProvider services, MigrationDbContext db,
        CancellationToken ct)
    {
        var runner = services.GetRequiredService<IMigrationQueueRunner>();
        if (MigrationStoppedJobReleaseService.LocalBusy(runner)) return;

        var ids = await db.Set<MigrationQueueItem>().AsNoTracking()
            .Where(item => db.Set<MigrationQueueLog>().Any(x => x.ItemId == item.Id &&
                x.Step == DeferredRevertRemovalStep))
            .OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync(ct);
        foreach (int id in ids)
        {
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                await MigrationRevertExecution.ReconcileStageOnlyForRemovalAsync(db,
                    services.GetRequiredService<ApplicationDbContext>(), runner, id,
                    services.GetRequiredService<NativeOntapRestClientFactory>(), deadline.Token);
                await MigrationQueueRemovalService.RemoveAsync(db, runner, id, ct);
            }
            catch (MigrationRevertPriorAttempt.CloneJobRunningException) { }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                db.ChangeTracker.Clear();
                logger.LogDebug("Deferred queue {QueueId} removal could not be verified ({ErrorType}).",
                    id, error.GetType().Name);
            }
            finally
            {
                MigrationQueueControlGate.Sync.Release();
            }
        }
    }

    private static async Task ProcessAsync(DbContext db, IServiceProvider services,
        MigrationQueueLog request, CancellationToken ct)
    {
        var snapshot = JsonSerializer.Deserialize<Snapshot>(request.DataJson!);
        if (snapshot is null || snapshot.ControllerId <= 0 || snapshot.ClusterUuid == Guid.Empty ||
            snapshot.VolumeUuid == Guid.Empty || snapshot.SnapshotUuid == Guid.Empty ||
            !IsSafetySnapshotName(snapshot.Name, snapshot.VmId))
            throw new InvalidDataException("Invalid migration safety snapshot deletion receipt.");

        using var ontap = await OpenVerifiedClusterAsync(services.GetRequiredService<ApplicationDbContext>(),
            services.GetRequiredService<NativeOntapRestClientFactory>(), snapshot, ct);
        using var volume = await ontap.GetAsync($"storage/volumes/{snapshot.VolumeUuid:D}?fields=uuid,style", ct);
        volume.EnsureSuccessStatusCode();
        using var volumeJson = JsonDocument.Parse(await volume.Content.ReadAsStringAsync(ct));
        if (!Guid.TryParse(volumeJson.RootElement.GetProperty("uuid").GetString(), out var liveVolume) ||
            liveVolume != snapshot.VolumeUuid)
            throw new InvalidDataException("The ONTAP volume differs from the original snapshot receipt.");
        bool flexVol = string.Equals(volumeJson.RootElement.GetProperty("style").GetString(),
            "flexvol", StringComparison.OrdinalIgnoreCase);

        using var response = await ontap.GetAsync(
            snapshot.Route + "?fields=uuid,name,state,owners,expiry_time,snaplock_expiry_time", ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            if (await MigrationSourceManifestService.FindSnapshotAsync(
                ontap, snapshot.VolumeUuid, snapshot.Name, ct) == snapshot.SnapshotUuid)
                throw new InvalidDataException("ONTAP returned conflicting evidence for the original snapshot.");
            await RecordAsync(db, request, ResolvedStep, "The original ONTAP safety snapshot is absent.", ct);
            return;
        }
        response.EnsureSuccessStatusCode();
        if (await HasOutstandingIntentAsync(db, request, ct))
        {
            await RecordStatusAsync(db, request,
                "A previous safety snapshot DELETE has no confirmed outcome. Waiting for ONTAP to confirm absence.", ct);
            return;
        }

        var receipt = new NativeOntapCutoverSnapshotService.SnapshotReceipt(
            snapshot.VolumeUuid, snapshot.SnapshotUuid, snapshot.Name, snapshot.CapturedUtc);
        using var current = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var reason = NativeOntapSnapshotCleanupWorker.DeferralReason(current.RootElement, receipt,
            allowOmittedOwners: true, allowOmittedFlexVolState: flexVol);
        if (reason is not null)
        {
            await RecordStatusAsync(db, request, reason, ct);
            return;
        }
        var splits = await NativeOntapSnapshotSplitWait.ReadStatusAsync(ontap, snapshot.VolumeUuid, ct);
        if (splits.PendingSplits != 0)
        {
            await RecordStatusAsync(db, request,
                "Safety snapshot deletion is waiting for ONTAP file-clone splits to finish.", ct);
            return;
        }

        try
        {
            await new NativeOntapCutoverSnapshotService().DeleteVerifiedSafetyAsync(
                ontap, receipt, snapshot.VmId, token => ClaimAsync(db, request, token), ct);
        }
        catch (DeleteAlreadyClaimedException)
        {
            return;
        }
        catch (NativeOntapCutoverSnapshotService.SnapshotDeleteCloneBusyRejectedException)
        {
            await RecordAsync(db, request, RejectedStep,
                "ONTAP rejected the safety snapshot DELETE because clones still depend on it. Background cleanup will recheck.", ct);
            return;
        }
        await RecordAsync(db, request, ResolvedStep, "ONTAP safety snapshot deletion confirmed.", ct);
    }

    private static async Task ClaimAsync(DbContext db, MigrationQueueLog request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.Id == request.Id &&
                x.ItemId == request.ItemId && x.Step == RequestedStep && x.DataJson == request.DataJson, ct) ||
            await db.Set<MigrationQueueItem>().AsNoTracking().AnyAsync(x => x.Id == request.ItemId, ct) ||
            await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == request.ItemId &&
                x.DataJson == request.DataJson && x.Step == ResolvedStep, ct) ||
            await HasOutstandingIntentAsync(db, request, ct))
            throw new DeleteAlreadyClaimedException();
        await RecordAsync(db, request, IntentStep,
            "Recorded the exact ONTAP safety snapshot DELETE intent.", ct);
        await tx.CommitAsync(ct);
    }

    private static async Task<bool> HasOutstandingIntentAsync(DbContext db, MigrationQueueLog request,
        CancellationToken ct)
    {
        var last = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == request.ItemId && x.DataJson == request.DataJson &&
                (x.Step == IntentStep || x.Step == RejectedStep))
            .OrderByDescending(x => x.Id).Select(x => x.Step).FirstOrDefaultAsync(ct);
        return last == IntentStep;
    }

    private static async Task<bool> RecordStatusAsync(DbContext db, MigrationQueueLog request, string message,
        CancellationToken ct)
    {
        var latest = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == request.ItemId && x.Step == StatusStep && x.DataJson == request.DataJson)
            .OrderByDescending(x => x.Id).Select(x => x.Message).FirstOrDefaultAsync(ct);
        if (latest == message) return false;
        await RecordAsync(db, request, StatusStep, message, ct);
        return true;
    }

    private static async Task RecordAsync(DbContext db, MigrationQueueLog request,
        string step, string message, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct)
            : null;
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.Id == request.Id && x.ItemId == request.ItemId &&
                x.Step == RequestedStep && x.DataJson == request.DataJson, ct))
            return;
        var entry = db.Set<MigrationQueueLog>().Add(
            Entry(request.ItemId, request.ServerName, request.DataJson!, step, message));
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        entry.State = EntityState.Detached;
    }

    private static MigrationQueueLog Entry(int itemId, string? name, string payload, string step, string message) =>
        new() { ItemId = itemId, ServerName = name, Utc = DateTime.UtcNow, Level = "Info",
            Step = step, Message = message, DataJson = payload };

    private sealed class DeleteAlreadyClaimedException : Exception { }
}
