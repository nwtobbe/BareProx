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
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

internal sealed partial class NativeWindowsSelectedGuestOperationCoordinator
{
    private const string SourceContinuityIntentStep = "GuestPrepD4SourceConfigurationContinuityIntent";
    private const string SourceContinuityVerifiedStep = "GuestPrepD4SourceConfigurationContinuityVerified";
    private sealed record SourceContinuityIntent(NetworkTaskIntent Task, string SourceSha256,
        string MappingSha256, string SourceNicInventorySha256, int SourceNicCount, DateTimeOffset ReservedUtc);
    private sealed record SourceContinuityProof(SourceContinuityIntent Intent, long GuestProcessId,
        DateTimeOffset StartedUtc, DateTimeOffset VerifiedUtc);

    // Final source checkpoint, performed once by the original worker before
    // shutdown. It never shuts down a VM, reinstalls software, contacts site
    // endpoints or turns an uncertain attempt into a resumable operation.
    internal async Task VerifySourceConfigurationBeforeShutdownOnceAsync(int queueId, Guid attempt,
        HttpClient authenticatedVcenter, NativeQcow2WindowsGuestPrepProcessService.Request request,
        CancellationToken ct)
    {
        _ = await _staging.RequireStagedAsync(queueId, attempt, request, ct).ConfigureAwait(false);
        SourceContinuityIntent intent;
        await using (var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(queueId, attempt, request, ct).ConfigureAwait(false);
            var task = await RequireRegisteredNetworkTaskAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
            var fingerprint = await RequirePinnedSourceFingerprintAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
            await RequirePreparedConfigurationPhaseIfStartedAsync(queueId, attempt, plan, fingerprint, task, ct).ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == queueId &&
                (x.Step == SourceContinuityIntentStep || x.Step == SourceContinuityVerifiedStep), ct).ConfigureAwait(false))
                throw new InvalidOperationException("D4 source continuity already reserved; an uncertain process must not be replayed.");
            intent = new SourceContinuityIntent(task, fingerprint.Sha256, fingerprint.MappingSha256,
                fingerprint.SourceNicInventorySha256, fingerprint.SourceNicCount, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Step = SourceContinuityIntentStep,
                Utc = DateTime.UtcNow, Level = "Info", DataJson = JsonSerializer.Serialize(intent),
                Message = "Final original source NIC configuration continuity reserved before shutdown; no communication diagnostics."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        var observed = await _provider.VerifySourceNetworkConfigurationAsync(authenticatedVcenter,
            request, intent.Task.Plan.Capture.Nonce, intent.SourceSha256, intent.MappingSha256,
            intent.SourceNicInventorySha256, intent.SourceNicCount, ct).ConfigureAwait(false);
        await using (var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(queueId, attempt, request, ct).ConfigureAwait(false);
            var task = await RequireRegisteredNetworkTaskAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
            var fingerprint = await RequirePinnedSourceFingerprintAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
            var rows = await _db.Set<MigrationQueueLog>().AsNoTracking().Where(x =>
                x.ItemId == queueId && x.Step == SourceContinuityIntentStep).OrderBy(x => x.Id).Select(x => x.DataJson)
                .Take(2).ToArrayAsync(ct).ConfigureAwait(false);
            SourceContinuityIntent? original;
            try { original = rows.Length == 1 ? JsonSerializer.Deserialize<SourceContinuityIntent>(rows[0] ?? "") : null; }
            catch (JsonException) { throw new InvalidDataException("D4 source continuity intent is malformed."); }
            if (original is null || original != intent || task != intent.Task ||
                fingerprint.Sha256 != intent.SourceSha256 || fingerprint.MappingSha256 != intent.MappingSha256 ||
                fingerprint.SourceNicInventorySha256 != intent.SourceNicInventorySha256 ||
                fingerprint.SourceNicCount != intent.SourceNicCount || observed.Operation != "VerifySourceNetworkContinuity" ||
                observed.VcenterVmId != plan.VcenterVmId || observed.BiosUuid != plan.BiosUuid ||
                observed.ExitCode != 0 || observed.GuestProcessId <= 0 || observed.StartedUtc < intent.ReservedUtc ||
                observed.CompletedUtc < observed.StartedUtc || observed.CompletedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == queueId &&
                    x.Step == SourceContinuityVerifiedStep, ct).ConfigureAwait(false))
                throw new InvalidDataException("D4 final source continuity does not match the original process and configuration.");
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Step = SourceContinuityVerifiedStep,
                Utc = DateTime.UtcNow, Level = "Info", DataJson = JsonSerializer.Serialize(new SourceContinuityProof(
                    intent, observed.GuestProcessId, observed.StartedUtc, observed.CompletedUtc)),
                Message = "Final source local NIC configuration matches its original capture; no shutdown or reachability claim."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    // Used by a future selected-operation shutdown boundary. Freshness is
    // checked separately from the historical receipt used after first boot.
    internal async Task RequireFreshSourceConfigurationBeforeShutdownAsync(int queueId, Guid attempt,
        NativeQcow2WindowsGuestPrepProcessService.Request request, CancellationToken ct)
    {
        var (_, plan) = await RequireBoundNetworkPlanAsync(queueId, attempt, request, ct).ConfigureAwait(false);
        var task = await RequireRegisteredNetworkTaskAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
        var fingerprint = await RequirePinnedSourceFingerprintAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
        var proof = await RequireSourceContinuityAsync(queueId, attempt, plan, fingerprint, task, ct).ConfigureAwait(false);
        if (proof.VerifiedUtc < DateTimeOffset.UtcNow.AddMinutes(-2))
            throw new InvalidOperationException("Final source configuration evidence expired; shutdown is blocked, not automatically retried.");
    }

    private async Task<SourceContinuityProof> RequireSourceContinuityAsync(int queueId, Guid attempt,
        MigrationGuestPrepPlanRevision plan, SourceNetworkFingerprintProof fingerprint,
        NetworkTaskIntent task, CancellationToken ct)
    {
        var rows = await _db.Set<MigrationQueueLog>().AsNoTracking().Where(x => x.ItemId == queueId &&
            (x.Step == SourceContinuityIntentStep || x.Step == SourceContinuityVerifiedStep))
            .OrderBy(x => x.Id).Select(x => new { x.Step, x.DataJson }).Take(3).ToArrayAsync(ct).ConfigureAwait(false);
        if (rows.Length != 2 || rows.Count(x => x.Step == SourceContinuityIntentStep) != 1 ||
            rows.Count(x => x.Step == SourceContinuityVerifiedStep) != 1)
            throw new InvalidDataException("Final source configuration requires one original intent and process receipt.");
        SourceContinuityIntent? intent;
        SourceContinuityProof? proof;
        try
        {
            intent = JsonSerializer.Deserialize<SourceContinuityIntent>(rows.Single(x => x.Step == SourceContinuityIntentStep).DataJson ?? "");
            proof = JsonSerializer.Deserialize<SourceContinuityProof>(rows.Single(x => x.Step == SourceContinuityVerifiedStep).DataJson ?? "");
        }
        catch (JsonException) { throw new InvalidDataException("Final source configuration receipt is malformed."); }
        if (intent is null || proof is null || proof.Intent != intent || intent.Task != task ||
            task.Plan.Capture.QueueItemId != queueId || task.Plan.Capture.AttemptToken != attempt ||
            task.Plan.Capture.PlanDigest != plan.PlanDigest || intent.SourceSha256 != fingerprint.Sha256 ||
            intent.MappingSha256 != fingerprint.MappingSha256 ||
            intent.SourceNicInventorySha256 != fingerprint.SourceNicInventorySha256 ||
            intent.SourceNicCount != fingerprint.SourceNicCount || intent.ReservedUtc < task.ReservedUtc ||
            proof.GuestProcessId <= 0 || proof.StartedUtc < intent.ReservedUtc || proof.VerifiedUtc < proof.StartedUtc ||
            proof.VerifiedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException("Final source configuration receipt does not match the pinned migration attempt.");
        return proof;
    }
}
