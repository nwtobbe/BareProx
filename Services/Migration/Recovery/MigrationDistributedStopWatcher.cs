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

using System.Security.Cryptography;
using System.Text.Json;
using BareProx.Controllers;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration;

/// <summary>
/// Observes a durable stop request written in MigrationQueueLogs against
/// the CURRENT global lease acquisition. An acknowledged stop is not proof
/// that VMware, ONTAP or Proxmox has finished accepted work.
/// </summary>
public sealed class MigrationDistributedStopWatcher : BackgroundService
{
    public const string RequestStep = "OperatorDistributedStopRequested";
    public const string ObservedStep = "OperatorDistributedStopObserved";
    // A separately scoped, attempt-specific cooperative fence for future
    // independent native workers. This does not stop or release the global
    // batch, and does not assert that remote clone tasks have terminated.
    public const string NativeAttemptRequestStep = "OperatorNativeAttemptStopRequested";
    // Stable only for this running process, never reused after restart.
    // Logs retain this identity but it is not a credential.
    public static readonly string InstanceIdentity =
        Environment.MachineName + "/" + Environment.ProcessId + "/" + Guid.NewGuid().ToString("N");
    // Correlate every receipt to an exact lease, not timestamps from
    // potentially skewed instance clocks. Never persist the raw lease token.
    public static string LeaseTag(Guid token) =>
        JsonSerializer.Serialize(Convert.ToHexString(SHA256.HashData(token.ToByteArray())));
    public static string NativeAttemptTag(Guid attemptId)
    {
        if (attemptId == Guid.Empty)
            throw new ArgumentException("An exact native attempt ID is required.", nameof(attemptId));
        return LeaseTag(attemptId);
    }
    private readonly IServiceScopeFactory _scopes;
    private readonly IMigrationQueueRunner _manual;
    private readonly ILogger<MigrationDistributedStopWatcher> _log;

    public MigrationDistributedStopWatcher(IServiceScopeFactory scopes,
        IMigrationQueueRunner manual, ILogger<MigrationDistributedStopWatcher> log)
    {
        _scopes = scopes;
        _manual = manual;
        _log = log;
    }

    /// <summary>Records one local dispatcher's exit after its owned child tasks
    /// unwind. This is NOT all-instance or external task verification.</summary>
    public static async Task RecordDispatcherExitAsync(
        IServiceScopeFactory scopes, Guid leaseToken, string step,
        CancellationToken ct = default)
    {
        if (leaseToken == Guid.Empty ||
            step is not ("OperatorDistributedNativeWorkerExited" or
                "OperatorDistributedAutomatedWorkerExited" or
                "OperatorDistributedResumeWorkerExited"))
            throw new ArgumentException("Exact lease and approved exit phase required.");
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
        var owned = await db.Set<MigrationRunLease>().AsNoTracking()
            .AnyAsync(x => x.Id == 1 && x.Token == leaseToken, ct);
        var tag = LeaseTag(leaseToken);
        if (!owned ||
            !await db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(x => x.Step == RequestStep &&
                    x.DataJson == tag, ct))
            return;
        // A durable global lease/stop can survive removal of every queue
        // row. Preserve its dispatcher-exit evidence under ItemId=0.
        var anchor = await db.Set<MigrationQueueItem>().AsNoTracking()
            .OrderBy(x => x.Id).Select(x => (int?)x.Id)
            .FirstOrDefaultAsync(ct) ?? 0;
        db.Set<MigrationQueueLog>().Add(new BareProx.Models.MigrationQueueLog
        {
            ItemId = anchor,
            Utc = DateTime.UtcNow,
            Step = step,
            DataJson = tag,
            Level = "Warning",
            Message = "Instance " + InstanceIdentity +
                " local dispatcher exited after owned tasks unwound. Accepted VMware/ONTAP/Proxmox operations and other instances NOT verified."
        });
        await db.SaveChangesAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // On startup, the migration store is either verified and routed or
        // permanently failed closed for this process. A failed startup has
        // no admitted worker to poll; log once rather than issuing the same
        // guarded DbContext exception every two seconds. Recovery evidence
        // stays untouched, and no automatic worker resume is attempted.
        using (var scope = _scopes.CreateScope())
        {
            var route = scope.ServiceProvider
                .GetRequiredService<MigrationStoreRoutingState>();
            if (route.IsUnavailable)
            {
                _log.LogWarning(
                    "Migration stop watcher inactive because migration database initialization failed at {Phase}. " +
                    "Migration remains blocked; no lease, stop receipt or recovery data was modified.",
                    route.FailureStage ?? "migration database startup");
                return;
            }
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        Guid observedLease = Guid.Empty;
        do
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MigrationStoreDbContext>().Db;
                var lease = await db.Set<MigrationRunLease>().AsNoTracking()
                    .Where(x => x.Id == 1)
                    .Select(x => new { x.Token })
                    .SingleOrDefaultAsync(stoppingToken);
                if (lease is not null)
                {
                    var tag = LeaseTag(lease.Token);
                    var signaled = await db.Set<MigrationQueueLog>().AsNoTracking()
                        .AnyAsync(x => x.Step == RequestStep &&
                            x.DataJson == tag, stoppingToken);
                    if (signaled)
                    {
                        // Serialize the final identity recheck AND local
                        // cancellation with stopped-job retirement/reset.
                        // A poll holding an old snapshot must not cancel the
                        // next process-local stop generation after recovery.
                        await MigrationQueueControlGate.Sync.WaitAsync(stoppingToken);
                        try
                        {
                            // Reconfirm the same lease is still current. A
                            // finished batch may have released its lease while
                            // this poll was reading the journal; never attribute
                            // an old request to a newly acquired owner.
                            var stillOwned = await db.Set<MigrationRunLease>().AsNoTracking()
                                .AnyAsync(x => x.Id == 1 && x.Token == lease.Token,
                                    stoppingToken);
                            if (stillOwned)
                            {
                                // Repeat manual signalling only while the manual
                                // worker is active. The stop barrier is idempotent,
                                // but avoid flooding the log on each poll.
                                var newlyFenced =
                                    !MigrationAutomationQueueStageController.OperatorStopRequested;
                                if (newlyFenced)
                                    MigrationAutomationQueueStageController.RequestOperatorStop();
                                var manualSignaled = _manual.IsRunning && _manual.RequestStop();
                                if (newlyFenced || manualSignaled)
                                    _log.LogWarning(
                                        "Observed durable stop for current lease. Manual cancellation signaled: {Manual}. External operations remain unverified.",
                                        manualSignaled);
                            }

                            // A receipt proves this process noticed the request;
                            // it NEVER means its tasks or external jobs have stopped.
                            if (stillOwned && observedLease != lease.Token)
                            {
                                // Preserve a global observation even when
                                // the retained lease has no remaining queue row.
                                var anchor = await db.Set<MigrationQueueItem>().AsNoTracking()
                                    .OrderBy(x => x.Id)
                                    .Select(x => (int?)x.Id)
                                    .FirstOrDefaultAsync(stoppingToken) ?? 0;
                                db.Set<MigrationQueueLog>().Add(new BareProx.Models.MigrationQueueLog
                                {
                                    ItemId = anchor,
                                    Utc = DateTime.UtcNow,
                                    Step = ObservedStep,
                                    DataJson = tag,
                                    Level = "Warning",
                                    Message = "Instance " + InstanceIdentity +
                                        " observed cooperative stop. Worker termination and remote operations NOT verified."
                                });
                                await db.SaveChangesAsync(stoppingToken);
                                observedLease = lease.Token;
                            }
                        }
                        finally { MigrationQueueControlGate.Sync.Release(); }

                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A running migration cannot distinguish database outage
                // from an unseen remote stop request. Fail closed locally;
                // never release a lease or destroy recovery evidence.
                if (_manual.IsRunning ||
                    MigrationAutomationQueueStageController.IsRunning ||
                    MigrationAutomationQueueStageController.IsNativeDispatchScheduled ||
                    MigrationQueueControlGate.NativeRunning)
                {
                    MigrationAutomationQueueStageController.RequestOperatorStop();
                    _manual.RequestStop();
                    _log.LogError(ex,
                        "Durable stop polling failed during an active migration. Local cooperative stop requested; lease and recovery records retained.");
                }
                else
                {
                    _log.LogError(ex, "Unable to poll durable migration stop request.");
                }
            }
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        } while (!stoppingToken.IsCancellationRequested);
    }
}
