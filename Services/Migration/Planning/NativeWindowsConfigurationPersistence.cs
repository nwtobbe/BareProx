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

// BareProx — consolidated migration-support helpers, source-only organization.
// Each original file retains a separate namespace block to isolate using scopes.


// ===== NativeWindowsConfigurationOwnership.cs (original declarations) =====
namespace BareProx.Services.Migration.Planning
{
// Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-only.
using BareProx.Models;
using Microsoft.EntityFrameworkCore;


internal sealed partial class NativeWindowsSelectedGuestOperationCoordinator
{
    // A saved plan or old receipt is not permission to run a new guest
    // process. Require the original live process/attempt owner and stop fences.
    private async Task RequireActiveConfigurationOwnerAsync(int queueId, Guid attempt,
        bool destination, CancellationToken ct)
    {
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var claim = await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueId, ct).ConfigureAwait(false);
        var execution = await _db.Set<MigrationNativeExecutionLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueId, ct).ConfigureAwait(false);
        var run = await _db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct).ConfigureAwait(false);
        var expectedWorker = NativeParallelOwnership.Owner(attempt);
        if (attempt == Guid.Empty || claim is null || claim.Token != attempt || claim.State != "Running" ||
            execution is null || execution.AttemptToken != attempt || execution.Mode != "NativeWindows" ||
            execution.WorkerOwner != expectedWorker || run is null || run.Token == Guid.Empty ||
            execution.RunLeaseToken != run.Token ||
            (destination ? queue.Status != "AutomationNativeCutover" : queue.Status is not
                ("AutomationNativeWindowsPreparing" or "AutomationNativeWindowsPrepRunning" or "AutomationNativeWindowsPrepared")))
            throw new InvalidOperationException("D4 configuration requires its original active Windows process and phase; recovery never replays guest work.");
        if (run.Mode == "NativeBatch")
        {
            if (!await NativeParallelOwnership.OwnsAsync(_db, queueId, attempt,
                run.Token, "NativeWindows", expectedWorker, ct, requireCutover: destination).ConfigureAwait(false))
                throw new InvalidOperationException("D4 configuration lost original native batch ownership.");
        }
        else if (run.Mode != "NativeWindows" || run.Owner != expectedWorker || claim.Owner != run.Owner)
            throw new InvalidOperationException("D4 configuration singleton ownership changed.");
        var runTag = MigrationDistributedStopWatcher.LeaseTag(run.Token);
        var attemptTag = MigrationDistributedStopWatcher.NativeAttemptTag(attempt);
        if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
            (x.Step == MigrationDistributedStopWatcher.RequestStep && x.DataJson == runTag) ||
            (x.ItemId == queueId && x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep &&
             x.DataJson == attemptTag), ct).ConfigureAwait(false))
            throw new OperationCanceledException("D4 configuration was stopped by its original owner.", ct);
    }
}
}

// ===== NativeWindowsNetworkConfigurationCheckpoint.cs (original declarations) =====
namespace BareProx.Services.Migration.Planning
{
// Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-only.
using System.Data;
using System.Text.Json;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;


internal sealed partial class NativeWindowsSelectedGuestOperationCoordinator
{
    private const string ConfigurationIntentStep = "GuestPrepD4NetworkConfigurationIntent";
    private const string ConfigurationObservedStep = "GuestPrepD4NetworkConfigurationObserved";
    private sealed record ConfigurationIntent(NetworkTaskIntent OriginalTask, int TargetVmId,
        string SourceSha256, string MappingSha256, string SourceNicInventorySha256,
        int SourceNicCount, DateTimeOffset ReservedUtc);
    private sealed record ConfigurationProof(ConfigurationIntent Intent, long QgaProcessId,
        DateTimeOffset ObservedUtc);

    // Alternative to the communication-diagnostic chain. This checkpoint
    // does NOT require, launch, or accept DNS/TCP/HTTPS probe receipts.
    // Local configuration observation is not application readiness or a
    // completed PreserveIpAddresses operation, and never retires a task.
    internal async Task<NativeQcow2WindowsFirstBootVerifier.D4NetworkConfigurationObservation>
        ObserveDestinationConfigurationAsync(int queueId, Guid attempt, int targetVmId,
            SshClient connectedProxmoxSsh, NativeQcow2WindowsFirstBootVerifier verifier,
            CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        ArgumentNullException.ThrowIfNull(verifier);
        async Task<(MigrationQueueItem Queue, MigrationGuestPrepPlanRevision Plan)> RequireTargetAsync()
        {
            await RequireActiveConfigurationOwnerAsync(queueId, attempt, destination: true, ct).ConfigureAwait(false);
            var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
            var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(_db, queue, ct)
                .ConfigureAwait(false) ?? throw new InvalidDataException("D4 configuration requires the original D3 plan.");
            await GuestPrepPlanStore.RequirePinnedAttemptAsync(_db, queue, attempt, ct).ConfigureAwait(false);
            if (attempt == Guid.Empty || plan.Provider != "Windows" || targetVmId <= 0 ||
                queue.VmId != targetVmId || plan.TargetVmId != targetVmId)
                throw new InvalidDataException("D4 configuration target does not match the original Windows attempt.");
            return (queue, plan);
        }
        ConfigurationIntent intent;
        await using (var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireTargetAsync().ConfigureAwait(false);
            var task = await RequireRegisteredNetworkTaskAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
            var fingerprint = await RequirePinnedSourceFingerprintAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
            await RequirePreparedConfigurationPhaseIfStartedAsync(queueId, attempt, plan,
                fingerprint, task, ct).ConfigureAwait(false);
            _ = await RequireSourceContinuityAsync(queueId, attempt, plan, fingerprint, task, ct).ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == queueId &&
                (x.Step == ConfigurationIntentStep || x.Step == ConfigurationObservedStep ||
                 x.Step == D4TaskRetireIntentStep || x.Step == D4TaskRetiredStep), ct).ConfigureAwait(false))
                throw new InvalidOperationException("D4 configuration was already reserved or task retirement began; no replay.");
            intent = new ConfigurationIntent(task, targetVmId, fingerprint.Sha256,
                fingerprint.MappingSha256, fingerprint.SourceNicInventorySha256,
                fingerprint.SourceNicCount, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Step = ConfigurationIntentStep,
                Level = "Info", Utc = DateTime.UtcNow, DataJson = JsonSerializer.Serialize(intent),
                Message = "Original destination local network configuration observation reserved; no communication probes."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        var observation = await verifier.ObserveD4NetworkConfigurationAsync(connectedProxmoxSsh,
            targetVmId, intent.OriginalTask.Plan.Capture.Nonce,
            intent.SourceSha256, intent.MappingSha256, ct).ConfigureAwait(false);
        await using (var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireTargetAsync().ConfigureAwait(false);
            var task = await RequireRegisteredNetworkTaskAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
            var fingerprint = await RequirePinnedSourceFingerprintAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
            await RequirePreparedConfigurationPhaseIfStartedAsync(queueId, attempt, plan,
                fingerprint, task, ct).ConfigureAwait(false);
            _ = await RequireSourceContinuityAsync(queueId, attempt, plan, fingerprint, task, ct).ConfigureAwait(false);
            var rows = await _db.Set<MigrationQueueLog>().AsNoTracking().Where(x =>
                x.ItemId == queueId && x.Step == ConfigurationIntentStep).OrderBy(x => x.Id).Select(x => x.DataJson)
                .Take(2).ToArrayAsync(ct).ConfigureAwait(false);
            ConfigurationIntent? original;
            try { original = rows.Length == 1 ? JsonSerializer.Deserialize<ConfigurationIntent>(rows[0] ?? "") : null; }
            catch (JsonException) { throw new InvalidDataException("D4 configuration intent is malformed."); }
            if (original is null || original != intent || task != intent.OriginalTask ||
                fingerprint.Sha256 != intent.SourceSha256 || fingerprint.MappingSha256 != intent.MappingSha256 ||
                fingerprint.SourceNicInventorySha256 != intent.SourceNicInventorySha256 ||
                fingerprint.SourceNicCount != intent.SourceNicCount || observation.VmId != targetVmId ||
                observation.Nonce != task.Plan.Capture.Nonce || observation.GuestProcessId <= 0 ||
                observation.ObservedUtc < intent.ReservedUtc || observation.ObservedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == queueId &&
                    (x.Step == ConfigurationObservedStep || x.Step == D4TaskRetireIntentStep ||
                     x.Step == D4TaskRetiredStep), ct).ConfigureAwait(false))
                throw new InvalidDataException("D4 configuration reply does not match the original reserved process/attempt.");
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Step = ConfigurationObservedStep,
                Level = "Info", Utc = DateTime.UtcNow,
                DataJson = JsonSerializer.Serialize(new ConfigurationProof(intent,
                    observation.GuestProcessId, observation.ObservedUtc)),
                Message = "Mapped NIC configuration observed locally. Communication testing skipped; application readiness not assessed."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return observation;
    }
}
}
