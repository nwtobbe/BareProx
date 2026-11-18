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
    private const string ConfigurationPrepareIntentStep = "GuestPrepD4ConfigurationPrepareIntent";
    private const string ConfigurationPreparedStep = "GuestPrepD4ConfigurationPrepared";
    private sealed record ConfigurationPrepareIntent(int QueueId, Guid Attempt, int Revision,
        string PlanDigest, string SourceBiosUuid, string SourceVcenterVmId, int TargetVmId,
        DateTimeOffset ReservedUtc);
    private sealed record ConfigurationPreparedProof(ConfigurationPrepareIntent Intent,
        string CaptureNonce, string SourceSha256, string MappingSha256,
        string SourceNicInventorySha256, int SourceNicCount, DateTimeOffset PreparedUtc);

    internal sealed record NetworkConfigurationPrepared(string CaptureNonce,
        string SourceSha256, string MappingSha256, string SourceNicInventorySha256,
        int SourceNicCount);

    // Complete SOURCE configuration phase, not guest migration or application
    // readiness. Deliberately not wired to legacy bundled dispatch: callers
    // must not register this alongside its existing full first-boot bundle.
    // The parent intent is permanent after commit. Never resume/replay an
    // interrupted phase by skipping previously completed child operations.
    internal async Task<NetworkConfigurationPrepared> PrepareNetworkConfigurationOnceAsync(
        int queueId, Guid attempt, HttpClient authenticatedVcenter,
        HttpClientHandler signedTransferHandler,
        NativeQcow2WindowsGuestPrepProcessService.Request request, CancellationToken ct,
        bool allowUntrustedCertificate = false)
    {
        NativeWindowsSignedGuestTransferPolicy.Require(
            signedTransferHandler, allowUntrustedCertificate);
        _ = await _staging.RequireStagedAsync(queueId, attempt, request, ct).ConfigureAwait(false);
        ConfigurationPrepareIntent intent;
        await using (var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(queueId, attempt, request, ct).ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == queueId &&
                (x.Step == ConfigurationPrepareIntentStep || x.Step == ConfigurationPreparedStep ||
                 x.Step == NetworkIntentStep || x.Step == NetworkVerifiedStep ||
                 x.Step == NetworkFingerprintIntentStep || x.Step == NetworkFingerprintVerifiedStep ||
                 x.Step == FirstBootPlanIntentStep || x.Step == FirstBootPlanVerifiedStep ||
                 x.Step == NetworkTaskIntentStep || x.Step == NetworkTaskVerifiedStep), ct).ConfigureAwait(false))
                throw new InvalidOperationException("D4 configuration source phase already has intent/evidence; manual recovery, never replay.");
            intent = new ConfigurationPrepareIntent(queueId, attempt, plan.Revision, plan.PlanDigest,
                plan.BiosUuid, plan.VcenterVmId!, plan.TargetVmId, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Step = ConfigurationPrepareIntentStep,
                Level = "Info", Utc = DateTime.UtcNow, DataJson = JsonSerializer.Serialize(intent),
                Message = "Original Windows network configuration source phase reserved; no communication diagnostics or shutdown."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        await CaptureSourceNetworkAsync(queueId, attempt, authenticatedVcenter, request, ct).ConfigureAwait(false);
        var fingerprint = await FingerprintSourceNetworkAsync(queueId, attempt,
            authenticatedVcenter, signedTransferHandler, request, ct,
            allowUntrustedCertificate).ConfigureAwait(false);
        await PrepareNetworkFirstBootPlanAsync(queueId, attempt, authenticatedVcenter, request, ct).ConfigureAwait(false);
        await RegisterNetworkFirstBootTaskAsync(queueId, attempt, authenticatedVcenter, request, ct).ConfigureAwait(false);
        await using (var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(queueId, attempt, request, ct).ConfigureAwait(false);
            var task = await RequireRegisteredNetworkTaskAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
            var original = await RequirePinnedSourceFingerprintAsync(queueId, attempt, plan, ct).ConfigureAwait(false);
            var rows = await _db.Set<MigrationQueueLog>().AsNoTracking().Where(x =>
                x.ItemId == queueId && x.Step == ConfigurationPrepareIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
            ConfigurationPrepareIntent? reserved;
            try { reserved = rows.Length == 1 ? JsonSerializer.Deserialize<ConfigurationPrepareIntent>(rows[0] ?? "") : null; }
            catch (JsonException) { throw new InvalidDataException("D4 source configuration intent is malformed."); }
            if (reserved is null || reserved != intent || plan.Revision != intent.Revision ||
                plan.PlanDigest != intent.PlanDigest || plan.BiosUuid != intent.SourceBiosUuid ||
                plan.VcenterVmId != intent.SourceVcenterVmId || plan.TargetVmId != intent.TargetVmId ||
                original.Intent.Capture != task.Plan.Capture || fingerprint.Nonce != task.Plan.Capture.Nonce ||
                fingerprint.Sha256 != original.Sha256 || fingerprint.MappingSha256 != original.MappingSha256 ||
                fingerprint.SourceNicInventorySha256 != original.SourceNicInventorySha256 ||
                fingerprint.SourceNicCount != original.SourceNicCount ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                    x.ItemId == queueId && x.Step == ConfigurationPreparedStep, ct).ConfigureAwait(false))
                throw new InvalidDataException("D4 prepared configuration does not match its original source phase.");
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Step = ConfigurationPreparedStep,
                Level = "Info", Utc = DateTime.UtcNow,
                DataJson = JsonSerializer.Serialize(new ConfigurationPreparedProof(intent,
                    fingerprint.Nonce, original.Sha256, original.MappingSha256,
                    original.SourceNicInventorySha256, original.SourceNicCount, DateTimeOffset.UtcNow)),
                Message = "Windows source configuration captured, signed NIC ownership verified and isolated first-boot task audited; destination verification pending."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return new NetworkConfigurationPrepared(fingerprint.Nonce, fingerprint.Sha256,
            fingerprint.MappingSha256, fingerprint.SourceNicInventorySha256, fingerprint.SourceNicCount);
    }
    // A caller may use the older individually journalled preparation steps.
    // Once the combined phase was requested, however, its completion must
    // exist as well: an incomplete parent must never become a resume hint.
    private async Task RequirePreparedConfigurationPhaseIfStartedAsync(int queueId, Guid attempt,
        MigrationGuestPrepPlanRevision plan, SourceNetworkFingerprintProof fingerprint,
        NetworkTaskIntent task, CancellationToken ct)
    {
        var rows = await _db.Set<MigrationQueueLog>().AsNoTracking().Where(x => x.ItemId == queueId &&
            (x.Step == ConfigurationPrepareIntentStep || x.Step == ConfigurationPreparedStep))
            .OrderBy(x => x.Id).Select(x => new { x.Step, x.DataJson }).Take(3).ToArrayAsync(ct).ConfigureAwait(false);
        if (rows.Length == 0) return;
        if (rows.Length != 2 || rows.Count(x => x.Step == ConfigurationPrepareIntentStep) != 1 ||
            rows.Count(x => x.Step == ConfigurationPreparedStep) != 1)
            throw new InvalidDataException("D4 combined source configuration phase is incomplete or ambiguous.");
        ConfigurationPrepareIntent? intent;
        ConfigurationPreparedProof? proof;
        try
        {
            intent = JsonSerializer.Deserialize<ConfigurationPrepareIntent>(rows.Single(x =>
                x.Step == ConfigurationPrepareIntentStep).DataJson ?? "");
            proof = JsonSerializer.Deserialize<ConfigurationPreparedProof>(rows.Single(x =>
                x.Step == ConfigurationPreparedStep).DataJson ?? "");
        }
        catch (JsonException) { throw new InvalidDataException("D4 prepared source configuration receipt is malformed."); }
        if (intent is null || proof is null || proof.Intent != intent || intent.QueueId != queueId ||
            intent.Attempt != attempt || intent.Revision != plan.Revision || intent.PlanDigest != plan.PlanDigest ||
            intent.SourceBiosUuid != plan.BiosUuid || intent.SourceVcenterVmId != plan.VcenterVmId ||
            intent.TargetVmId != plan.TargetVmId || proof.CaptureNonce != task.Plan.Capture.Nonce ||
            proof.SourceSha256 != fingerprint.Sha256 || proof.MappingSha256 != fingerprint.MappingSha256 ||
            proof.SourceNicInventorySha256 != fingerprint.SourceNicInventorySha256 ||
            proof.SourceNicCount != fingerprint.SourceNicCount || intent.ReservedUtc == default ||
            intent.ReservedUtc > task.Plan.Capture.ReservedUtc || proof.PreparedUtc < intent.ReservedUtc ||
            proof.PreparedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException("D4 prepared source configuration is not bound to the original attempt.");
    }

}
