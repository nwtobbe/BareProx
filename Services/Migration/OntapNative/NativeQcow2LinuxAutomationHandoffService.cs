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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using BareProx.Services.Proxmox.Migration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Isolated, dormant Linux preparation and native cutover handoff.
/// A future SINGLE exclusive dispatcher must first reserve
/// AutomationNativeLinuxPreparing. The existing legacy executor does not
/// call this service; this class never shuts down or restarts VMware.
/// </summary>
public sealed class NativeQcow2LinuxAutomationHandoffService
{
    private const string Preparing = "AutomationNativeLinuxPreparationRunning";
    private const string Prepared = "AutomationNativeLinuxPrepared";
    private const string ShutdownStarting = NativeQcow2LinuxGracefulShutdownService.ShutdownStartingStatus;
    private const string Ready = "AutomationNativeReady";
    private const string Running = "AutomationNativeCutover";
    private const string PreparationStep = "NativeLinuxPreparation";
    private const string ShutdownStep = "NativeLinuxShutdown";
    private const string CutoverStep = "NativeLinuxHandoff";

    public sealed record PreparationEvidence(
        Guid AttemptId, int QueueId, int Vmid, string VcenterVmId,
        string BiosUuid, string VmxPath, string QueueFingerprint,
        string GuestReceiptPath, string[] MacAddresses, DateTimeOffset PreparedAtUtc,
        long OriginalGuestProcessId = 0,
        DateTimeOffset OriginalGuestProcessIssuedAtUtc = default,
        int OriginalGuestProcessExitCode = -1,
        DateTimeOffset OriginalGuestProcessExitObservedAtUtc = default);

    private sealed record ShutdownEvidence(
        Guid AttemptId, string QueueFingerprint,
        string BiosUuid, string VcenterVmId,
        long GuestProcessId, DateTimeOffset ProcessStartedAtUtc,
        DateTimeOffset VerifiedAtUtc);

    private readonly DbContext _db;
    private readonly ApplicationDbContext _infrastructure;
    private readonly IProxmoxMigration _pve;
    private readonly NativeVmwarePowerGuard _power;
    private readonly NativeQcow2ConnectedExecutionService _native;
    private readonly NativeQcow2ExclusiveQueueReservationService _reservation;
    private readonly ILogger<NativeQcow2LinuxAutomationHandoffService> _logger;

    public NativeQcow2LinuxAutomationHandoffService(
        MigrationStoreDbContext store, NativeVmwarePowerGuard power,
        ApplicationDbContext infrastructure, IProxmoxMigration pve,
        NativeQcow2ConnectedExecutionService native,
        NativeQcow2ExclusiveQueueReservationService reservation,
        ILogger<NativeQcow2LinuxAutomationHandoffService> logger)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _infrastructure = infrastructure;
        _pve = pve;
        _power = power ?? throw new ArgumentNullException(nameof(power));
        _native = native ?? throw new ArgumentNullException(nameof(native));
        _reservation = reservation ?? throw new ArgumentNullException(nameof(reservation));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Store the result of an explicitly invoked, source-side Linux prep.
    /// All source-modifying operations belong to the preparation service;
    /// this method only advances a uniquely reserved queue row.
    /// </summary>
    public async Task RecordPreparedAsync(
        int queueId, Guid attemptId, string exactVcenterVmId,
        NativeQcow2LinuxGuestPreparationService.Receipt receipt,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expectedNics,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ValidateAttempt(attemptId, exactVcenterVmId);
        await _reservation.RequireReservationAsync(queueId, attemptId,
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux, ct)
            .ConfigureAwait(false);
        var queue = await ReadQueueAsync(queueId, ct).ConfigureAwait(false);
        if (queue.Status != Preparing || queue.VmId is not >= 100 ||
            string.IsNullOrWhiteSpace(queue.VmxPath))
            throw new InvalidOperationException("Linux preparation requires the uniquely claimed running-preparation state.");

        var uuid = NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid);
        var macs = RequireMatchingNics(queue.NicsJson, expectedNics);
        if (receipt.ExactVcenterVmId != exactVcenterVmId ||
            receipt.SourceBiosUuid != uuid ||
            !macs.SequenceEqual(CanonicalMacs(receipt.PreservedMacAddresses)) ||
            !ValidReceiptPath(receipt.GuestReceiptPath) ||
            receipt.CompletedAtUtc < DateTimeOffset.UtcNow.AddMinutes(-15) ||
            receipt.CompletedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException("Linux preparation receipt is stale or does not match the queued source.");

        // Never reuse previous attempt evidence or allow two successful prep records.
        bool existing = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .AnyAsync(x => x.ItemId == queueId &&
                (x.Step == PreparationStep || x.Step == ShutdownStep ||
                 x.Step == CutoverStep ||
                 x.Step == NativeQcow2LinuxGracefulShutdownService.ShutdownIntentStep ||
                 x.Step == NativeQcow2LinuxGracefulShutdownService.ShutdownStartedStep ||
                 x.Step == "NativeLinuxShutdownFailed"), ct).ConfigureAwait(false);
        if (existing)
            throw new InvalidOperationException("Previous Linux-native evidence requires manual review.");

        var proof = new PreparationEvidence(
            attemptId, queue.Id, queue.VmId.Value, exactVcenterVmId,
            uuid, queue.VmxPath!, Fingerprint(queue),
            receipt.GuestReceiptPath, macs, receipt.CompletedAtUtc,
            receipt.OriginalGuestProcessId, receipt.OriginalGuestProcessIssuedAtUtc,
            receipt.OriginalGuestProcessExitCode, receipt.OriginalGuestProcessExitObservedAtUtc);
        await using var tx = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        // The original intent and final status CAS are checked within the
        // same transaction; a concurrent receipt edit cannot be promoted.
        var originalIntent = await ReadPreparationIntentAsync(queue.Id, ct)
            .ConfigureAwait(false);
        RequirePreparationIntentMatches(originalIntent, proof);
        var originalProcess = await ReadOriginalPreparationProcessAsync(queue.Id, ct)
            .ConfigureAwait(false);
        RequireOriginalPreparationProcessMatches(originalProcess, originalIntent, proof);
        var originalExit = await ReadOriginalPreparationExitAsync(queue.Id, ct)
            .ConfigureAwait(false);
        RequireOriginalPreparationExitMatches(originalExit, originalProcess, proof);
        if (await _db.Set<MigrationQueueLog>().AsNoTracking()
            .AnyAsync(x => x.ItemId == queueId &&
                (x.Step == PreparationStep || x.Step == ShutdownStep ||
                 x.Step == CutoverStep ||
                 x.Step == NativeQcow2LinuxGracefulShutdownService.ShutdownIntentStep ||
                 x.Step == NativeQcow2LinuxGracefulShutdownService.ShutdownStartedStep ||
                 x.Step == "NativeLinuxShutdownFailed"), ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "Previous Linux preparation/shutdown/cutover evidence changed before Prepared commit.");
        if (await MoveAsync(queue, Preparing, Prepared, ct).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Linux preparation reservation was changed.");
        Log(queue, PreparationStep, "Info", "Source Linux preparation recorded; VMware shutdown has NOT been requested.",
            JsonSerializer.Serialize(proof));
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Authoritative, read-only guest-prepared attestation for the future
    /// Linux graceful-shutdown owner. Source is still expected powered ON.
    /// No raw queue status can substitute for a unique original preparation
    /// receipt bound to the immutable route reservation.
    /// </summary>
    public async Task<PreparationEvidence> RequirePreparedForShutdownAsync(
        int queueId, Guid attemptId, string exactVcenterVmId,
        string expectedBiosUuid, CancellationToken ct)
    {
        ValidateAttempt(attemptId, exactVcenterVmId);
        await _reservation.RequireReservationAsync(queueId, attemptId,
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux, ct)
            .ConfigureAwait(false);
        var queue = await ReadQueueAsync(queueId, ct).ConfigureAwait(false);
        if (queue.Status != Prepared)
            throw new InvalidOperationException(
                "Linux source must have a completed, exclusively reserved GuestPrep receipt.");
        var prep = await ReadPrepAsync(queue, ct).ConfigureAwait(false);
        RequireSameAttempt(queue, prep, attemptId,
            exactVcenterVmId, expectedBiosUuid);
        return prep;
    }

    /// <summary>
    /// Verify the one-way guest-initiated graceful shutdown receipt. A VM
    /// that was merely powered off out-of-band is NOT sufficient to start
    /// ONTAP clone-only cutover. Only the dedicated Linux shutdown owner may
    /// issue this terminal READY transition after a genuine guest PID.
    /// </summary>
    public async Task ReserveAfterVerifiedPowerOffAsync(
        int queueId, Guid attemptId, string exactVcenterVmId,
        string expectedBiosUuid, CancellationToken ct)
    {
        ValidateAttempt(attemptId, exactVcenterVmId);
        await _reservation.RequireReservationAsync(queueId, attemptId,
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux, ct)
            .ConfigureAwait(false);
        var queue = await ReadQueueAsync(queueId, ct).ConfigureAwait(false);
        if (queue.Status != ShutdownStarting)
            throw new InvalidOperationException("Linux graceful shutdown was not exclusively started.");
        var prep = await ReadPrepAsync(queue, ct).ConfigureAwait(false);
        RequireSameAttempt(queue, prep, attemptId, exactVcenterVmId, expectedBiosUuid);
        var started = await ReadShutdownStartedAsync(queue.Id, ct)
            .ConfigureAwait(false);
        RequireShutdownStartedMatches(started, prep);
        var intent = await ReadShutdownIntentAsync(queue.Id, ct)
            .ConfigureAwait(false);
        RequireShutdownIntentMatches(intent, prep, started);
        await _power.AssertPoweredOffAsync(exactVcenterVmId, expectedBiosUuid, ct)
            .ConfigureAwait(false);
        var proof = new ShutdownEvidence(attemptId, prep.QueueFingerprint,
            prep.BiosUuid, exactVcenterVmId, started.GuestProcessId,
            started.ProcessStartedAtUtc, DateTimeOffset.UtcNow);
        await using var tx = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        // The vCenter power check is external/read-only. Immediately before
        // the durable READY CAS, re-read the original source, shutdown intent
        // and original shutdown PID INSIDE this transaction. A changed or
        // duplicated log must not be promoted from an earlier preflight.
        var committedPrep = await ReadPrepAsync(queue, ct).ConfigureAwait(false);
        RequireSameAttempt(queue, committedPrep, attemptId,
            exactVcenterVmId, expectedBiosUuid);
        var committedStart = await ReadShutdownStartedAsync(queue.Id, ct)
            .ConfigureAwait(false);
        RequireShutdownStartedMatches(committedStart, committedPrep);
        var committedIntent = await ReadShutdownIntentAsync(queue.Id, ct)
            .ConfigureAwait(false);
        RequireShutdownIntentMatches(committedIntent, committedPrep, committedStart);
        if (committedStart.GuestProcessId != started.GuestProcessId ||
            committedStart.ProcessStartedAtUtc != started.ProcessStartedAtUtc ||
            !string.Equals(JsonSerializer.Serialize(committedPrep),
                JsonSerializer.Serialize(prep), StringComparison.Ordinal))
            throw new InvalidDataException(
                "Original Linux shutdown proof changed before the READY transition.");
        if (await MoveAsync(queue, ShutdownStarting, Ready, ct).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Linux native queue ownership changed during shutdown.");
        Log(queue, ShutdownStep, "Info",
            "vCenter confirms exact source BIOS UUID and POWERED_OFF; native handoff reserved.",
            JsonSerializer.Serialize(proof));
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        _logger.LogInformation("Migration queue {QueueId}, VMID {Vmid}: VMware confirmed the Linux source is powered off.",
            queue.Id, queue.VmId);
    }

    /// <summary>
    /// Explicit clone-only ONTAP cutover. Requires immutable queue identity,
    /// a matching Linux preparation/shutdown history and independent fresh
    /// VMware POWERED_OFF evidence before acquiring the native running state.
    /// The existing native executor provides disk, QGA, Linux boot, network
    /// and journal checks. A failure is terminal and needs manual recovery.
    /// </summary>
    public async Task<NativeQcow2MigrationExecutionFlow.Completed>
        ExecuteVerifiedLinuxHandoffAsync(
            int queueId, NativeQcow2CutoverService.Options options,
            int ontapControllerId, string exactVcenterVmId,
            string expectedBiosUuid,
            IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expectedNics,
            TimeSpan guestAgentTimeout, TimeSpan networkTimeout, CancellationToken ct,
            NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateAttempt(options.AttemptId, exactVcenterVmId);
        if (ontapControllerId <= 0 ||
            options.CloneBlockBytes != OntapSubfileCloneClient.FileCloneBlockBytes ||
            options.MaximumFallbackBytesPerDisk != 0 ||
            !options.UseNativeCloneOperationalProof ||
            !options.VerifyLinuxBoot || options.VerifyWindowsFirstBoot ||
            guestAgentTimeout <= TimeSpan.Zero || networkTimeout <= TimeSpan.Zero)
            throw new InvalidOperationException("Linux handoff requires explicit native-only operational acceptance and Linux/network proof.");

        await _reservation.RequireReservationAsync(queueId, options.AttemptId,
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux, ct)
            .ConfigureAwait(false);
        var queue = await ReadQueueAsync(queueId, ct).ConfigureAwait(false);
        if (queue.Status != Ready || queue.VmId is not >= 100 ||
            !string.Equals(queue.VmxPath, options.AbsoluteVmxPathOnProxmox,
                StringComparison.Ordinal))
            throw new InvalidOperationException("Linux cutover must own the exact reserved native-ready queue.");
        var prep = await ReadPrepAsync(queue, ct).ConfigureAwait(false);
        RequireSameAttempt(queue, prep, options.AttemptId,
            exactVcenterVmId, expectedBiosUuid);
        if (!prep.MacAddresses.SequenceEqual(
                RequireMatchingNics(queue.NicsJson, expectedNics), StringComparer.Ordinal))
            throw new InvalidDataException("Queued Linux NIC mapping changed since preparation.");
        // The original batch must still own this exact Running VM claim
        // after guest preparation but before post-shutdown mutation.
        if (inheritedBatch is not null)
            await NativeMigrationAttemptClaimService.RequireRunningBatchAttemptAsync(
                _db, queueId, options.AttemptId,
                expectedBiosUuid, options.AbsoluteVmxPathOnProxmox,
                "NativeLinux", inheritedBatch, ct).ConfigureAwait(false);

        await RequireShutdownProofAsync(queue, prep, ct).ConfigureAwait(false);
        await _power.AssertPoweredOffAsync(exactVcenterVmId, expectedBiosUuid, ct)
            .ConfigureAwait(false);

        // Original preparation and shutdown evidence must still be unique
        // and bound to the SAME queue at the actual READY -> RUNNING CAS.
        // A prior read-only preflight cannot substitute for this transaction.
        await using (var claim = await _db.Database.BeginTransactionAsync(ct)
            .ConfigureAwait(false))
        {
            var current = await ReadQueueAsync(queueId, ct).ConfigureAwait(false);
            if (current.Status != Ready || Fingerprint(current) != Fingerprint(queue))
                throw new InvalidOperationException(
                    "Linux queue identity changed before the native cutover claim.");
            var committedPrep = await ReadPrepAsync(current, ct).ConfigureAwait(false);
            RequireSameAttempt(current, committedPrep, options.AttemptId,
                exactVcenterVmId, expectedBiosUuid);
            if (!string.Equals(JsonSerializer.Serialize(committedPrep),
                    JsonSerializer.Serialize(prep), StringComparison.Ordinal))
                throw new InvalidDataException(
                    "Original Linux preparation receipt changed before native cutover.");
            await RequireShutdownProofAsync(current, committedPrep, ct)
                .ConfigureAwait(false);
            if (await MoveAsync(current, Ready, Running, ct).ConfigureAwait(false) != 1)
                throw new InvalidOperationException(
                    "Native Linux queue is already claimed or changed.");
            await claim.CommitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            Log(queue, CutoverStep, "Info", "Exclusive ONTAP-native Linux cutover claimed; no legacy importer may own this queue.");
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            // Recheck after the exact Ready-to-Cutover CAS; a lost
            // VM/lease claim or distributed stop blocks destination writes.
            if (inheritedBatch is not null)
                await NativeMigrationAttemptClaimService.RequireRunningBatchAttemptAsync(
                    _db, queueId, options.AttemptId,
                    expectedBiosUuid, options.AbsoluteVmxPathOnProxmox,
                    "NativeLinux", inheritedBatch, ct).ConfigureAwait(false);
            await _reservation.RequireReservationAsync(queueId, options.AttemptId,
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux, ct)
                .ConfigureAwait(false);
            var completed = await _native.ExecuteCloneOnlyOperationalWithNetworkAsync(
                queue, options, ontapControllerId, exactVcenterVmId,
                expectedBiosUuid, guestAgentTimeout, expectedNics,
                networkTimeout, ct, inheritedBatch).ConfigureAwait(false);
            // The target may have finished while the original queue/lease
            // owner was replaced. Never mark another attempt Done or clear
            // its guest credentials based on this worker's observations.
            await _reservation.RequireReservationAsync(queueId, options.AttemptId,
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux,
                CancellationToken.None).ConfigureAwait(false);
            if (inheritedBatch is not null)
                await NativeMigrationAttemptClaimService.RequireRunningBatchAttemptAsync(
                    _db, queueId, options.AttemptId,
                    expectedBiosUuid, options.AbsoluteVmxPathOnProxmox,
                    "NativeLinux", inheritedBatch, CancellationToken.None)
                    .ConfigureAwait(false);
            // The parallel runner still has to independently verify the
            // completed VM and retire its exact worker/cutover claims.
            bool requiresParallelFinalVerification = inheritedBatch is not null &&
                await NativeParallelOwnership.IsAdmittedAsync(_db, queueId, inheritedBatch, ct);
            // Preserve the existing HA deferral contract for inherited
            // batches, including any not enrolled in the parallel admission log.
            bool deferHa = inheritedBatch is not null &&
                await GuestPrepPlanStore.HasHaSelectionAsync(_db, queue, ct);
            var haWarning = deferHa ? null : await GuestPrepHaCompletion.CompleteAsync(
                _db, _infrastructure, _pve, queue, !string.IsNullOrWhiteSpace(completed.FirstBootWarning),
                ct, options.AttemptId);
            int done = await _db.Set<MigrationQueueItem>().Where(
                    x => x.Id == queueId && x.Status == Running &&
                        x.VmId == queue.VmId && x.Uuid == queue.Uuid &&
                        x.VmxPath == queue.VmxPath &&
                        x.DisksJson == queue.DisksJson && x.NicsJson == queue.NicsJson &&
                        x.NativeQcow2SelectedAtQueue == queue.NativeQcow2SelectedAtQueue &&
                        x.NativeQcow2Override == queue.NativeQcow2Override &&
                        x.MigrationSelectionIdAtQueue == queue.MigrationSelectionIdAtQueue &&
                        x.ClusterIdAtQueue == queue.ClusterIdAtQueue &&
                        x.ProxmoxHostIdAtQueue == queue.ProxmoxHostIdAtQueue &&
                        x.StorageIdentifierAtQueue == queue.StorageIdentifierAtQueue &&
                        x.SelectedNetappVolumeIdAtQueue == queue.SelectedNetappVolumeIdAtQueue &&
                        x.OutputDiskModeAtQueue == queue.OutputDiskModeAtQueue &&
                        x.TemplateIdAtQueue == queue.TemplateIdAtQueue &&
                        x.TemplateVersionAtQueue == queue.TemplateVersionAtQueue &&
                        x.TemplatePlanJsonAtQueue == queue.TemplatePlanJsonAtQueue)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.Status, deferHa ? GuestPrepHaCompletion.PendingStatus : "Done")
                    .SetProperty(x => x.EncryptedGuestPassword, (string?)null),
                    CancellationToken.None).ConfigureAwait(false);
            if (done != 1)
                throw new InvalidOperationException("Native queue claim changed before verified completion could be persisted.");
            if (deferHa || requiresParallelFinalVerification) return completed;
            // Standalone completion has no later parallel verifier.
            // Match native Windows: this event is written only AFTER the
            // durable queue state becomes Done. A logging failure must not
            // turn a verified Linux migration into a failed attempt.
            try
            {
                bool hasWarnings = !string.IsNullOrWhiteSpace(completed.FirstBootWarning) || haWarning is not null;
                Log(queue, hasWarnings ? "CompletedWithWarnings" : CutoverStep,
                    hasWarnings ? "Warning" : "Info", hasWarnings
                        ? "Linux migration completed with warnings; review the completion warnings. " + (completed.FirstBootWarning ?? haWarning)
                        : "Linux native cutover verified; Proxmox first boot, QGA, root filesystem and NIC/IP evidence recorded.");
                Log(queue, "Finished", hasWarnings ? "Warning" : "Info", hasWarnings
                    ? "Migration completed with guest-check warnings; review the per-VM log."
                    : "Migration completed successfully.");
                await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception logError)
            {
                _logger.LogError(logError,
                    "Linux migration {QueueId} is Done, but its Finished log could not be persisted.", queueId);
            }
            return completed;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Native Linux cutover failed for queue {QueueId}", queueId);
            try
            {
                // A worker that lost its original route/attempt must not
                // mark a later owner Failed. Reuse the same full queue
                // fingerprint CAS used for the one-way Linux transitions.
                await _reservation.RequireReservationAsync(queueId, options.AttemptId,
                    NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux,
                    CancellationToken.None).ConfigureAwait(false);
                int failed = await MoveAsync(queue, Running, "Failed",
                    CancellationToken.None).ConfigureAwait(false);
                if (failed == 1)
                {
                    Log(queue, CutoverStep, "Error",
                        "Native Linux cutover failed (" + ex.GetType().Name +
                        "); manual recovery required. No automatic retry, cleanup or VMware power-on.");
                    await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    _logger.LogWarning(
                        "Linux cutover {QueueId} lost its original queue identity; terminal failure was not written over another owner.",
                        queueId);
                }
            }
            catch (Exception persistenceError)
            {
                _logger.LogError(persistenceError,
                    "Could not record terminal Linux cutover failure {QueueId}", queueId);
            }
            throw;
        }
    }

    private async Task<MigrationQueueItem> ReadQueueAsync(int id, CancellationToken ct)
    {
        if (id <= 0) throw new ArgumentException("Positive queue ID required.");
        return await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == id, ct).ConfigureAwait(false);
    }

    private async Task<int> MoveAsync(MigrationQueueItem q,
        string expected, string next, CancellationToken ct) =>
        await _db.Set<MigrationQueueItem>()
            .Where(x => x.Id == q.Id && x.Status == expected &&
                x.VmId == q.VmId && x.Uuid == q.Uuid &&
                x.VmxPath == q.VmxPath && x.DisksJson == q.DisksJson &&
                x.NicsJson == q.NicsJson &&
                x.NativeQcow2SelectedAtQueue == q.NativeQcow2SelectedAtQueue &&
                x.NativeQcow2Override == q.NativeQcow2Override &&
                x.MigrationSelectionIdAtQueue == q.MigrationSelectionIdAtQueue &&
                x.ClusterIdAtQueue == q.ClusterIdAtQueue &&
                x.ProxmoxHostIdAtQueue == q.ProxmoxHostIdAtQueue &&
                x.StorageIdentifierAtQueue == q.StorageIdentifierAtQueue &&
                x.SelectedNetappVolumeIdAtQueue == q.SelectedNetappVolumeIdAtQueue &&
                x.OutputDiskModeAtQueue == q.OutputDiskModeAtQueue &&
                x.TemplateIdAtQueue == q.TemplateIdAtQueue &&
                x.TemplateVersionAtQueue == q.TemplateVersionAtQueue &&
                x.TemplatePlanJsonAtQueue == q.TemplatePlanJsonAtQueue)
            .ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, next), ct)
            .ConfigureAwait(false);

    private async Task<PreparationEvidence> ReadPrepAsync(
        MigrationQueueItem q, CancellationToken ct)
    {
        var rows = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == q.Id && x.Step == PreparationStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson }).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count != 1 || rows[0].Level != "Info" || string.IsNullOrWhiteSpace(rows[0].DataJson))
            throw new InvalidDataException("Exactly one Linux preparation receipt is required.");
        var prep = ParseOriginalEvidence<PreparationEvidence>(
            rows[0].DataJson, "Linux preparation");
        var originalIntent = await ReadPreparationIntentAsync(q.Id, ct)
            .ConfigureAwait(false);
        RequirePreparationIntentMatches(originalIntent, prep);
        var originalProcess = await ReadOriginalPreparationProcessAsync(q.Id, ct)
            .ConfigureAwait(false);
        RequireOriginalPreparationProcessMatches(originalProcess, originalIntent, prep);
        var originalExit = await ReadOriginalPreparationExitAsync(q.Id, ct)
            .ConfigureAwait(false);
        RequireOriginalPreparationExitMatches(originalExit, originalProcess, prep);
        return prep;
    }

    // A completed receipt is not proof of a source GuestPrep call unless
    // its ORIGINAL one-way intent was durably committed before mutation.
    // Missing/duplicated intent means unknown outcome, never auto-replay.
    private async Task<NativeQcow2LinuxPreparationCoordinator.PreparationIntent>
        ReadPreparationIntentAsync(int queueId, CancellationToken ct)
    {
        var records = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == NativeQcow2LinuxPreparationCoordinator.PreparationIntentStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson }).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (records.Count != 1 || records[0].Level != "Info")
            throw new InvalidDataException(
                "Exactly one original Linux GuestPrep mutation intent is required.");
        return ParseOriginalEvidence<
            NativeQcow2LinuxPreparationCoordinator.PreparationIntent>(
                records[0].DataJson, "Linux GuestPrep mutation intent");
    }

    private static void RequirePreparationIntentMatches(
        NativeQcow2LinuxPreparationCoordinator.PreparationIntent intent,
        PreparationEvidence prep)
    {
        if (intent.SchemaVersion != 1 ||
            intent.AttemptId != prep.AttemptId ||
            intent.QueueId != prep.QueueId ||
            intent.VmId != prep.Vmid ||
            intent.VcenterVmId != prep.VcenterVmId ||
            intent.BiosUuid != prep.BiosUuid ||
            intent.VmxPath != prep.VmxPath ||
            intent.QueueFingerprint != prep.QueueFingerprint ||
            intent.DestinationMacAddresses is null ||
            intent.SourceMacAddresses is null ||
            prep.MacAddresses is null ||
            !intent.DestinationMacAddresses.SequenceEqual(
                prep.MacAddresses, StringComparer.Ordinal) ||
            !CanonicalMacs(intent.DestinationMacAddresses).SequenceEqual(
                intent.DestinationMacAddresses, StringComparer.Ordinal) ||
            intent.SourceMacAddresses.Length != prep.MacAddresses.Length ||
            !CanonicalMacs(intent.SourceMacAddresses).SequenceEqual(
                intent.SourceMacAddresses, StringComparer.Ordinal) ||
            intent.ReservedAtUtc == default ||
            intent.ReservedAtUtc > prep.PreparedAtUtc ||
            intent.ReservedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Original Linux GuestPrep intent does not match the prepared source, target NIC order and attempt.");
    }

    private async Task<NativeQcow2LinuxPreparationCoordinator.ProcessStartEvidence>
        ReadOriginalPreparationProcessAsync(int queueId, CancellationToken ct)
    {
        var rows = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == NativeQcow2LinuxPreparationCoordinator.ProcessStartedStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson }).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count != 1 || rows[0].Level != "Info")
            throw new InvalidDataException(
                "Exactly one original Linux mutating GuestPrep PID receipt is required.");
        return ParseOriginalEvidence<
            NativeQcow2LinuxPreparationCoordinator.ProcessStartEvidence>(
                rows[0].DataJson, "Linux original GuestPrep process start");
    }

    private static void RequireOriginalPreparationProcessMatches(
        NativeQcow2LinuxPreparationCoordinator.ProcessStartEvidence started,
        NativeQcow2LinuxPreparationCoordinator.PreparationIntent intent,
        PreparationEvidence prep)
    {
        if (started.AttemptId != intent.AttemptId ||
            started.QueueId != intent.QueueId ||
            started.VmId != intent.VmId ||
            started.VcenterVmId != intent.VcenterVmId ||
            started.BiosUuid != intent.BiosUuid ||
            started.QueueFingerprint != intent.QueueFingerprint ||
            started.IntentReservedAtUtc != intent.ReservedAtUtc ||
            started.GuestProcessId <= 0 ||
            started.GuestProcessId != prep.OriginalGuestProcessId ||
            started.IssuedAtUtc != prep.OriginalGuestProcessIssuedAtUtc ||
            started.IssuedAtUtc < intent.ReservedAtUtc ||
            started.IssuedAtUtc > prep.PreparedAtUtc ||
            started.IssuedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Original Linux GuestPrep PID receipt does not match the one-way source intent and completion.");
    }

    private async Task<NativeQcow2LinuxPreparationCoordinator.ProcessCompletionEvidence>
        ReadOriginalPreparationExitAsync(int queueId, CancellationToken ct)
    {
        var rows = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == NativeQcow2LinuxPreparationCoordinator.ProcessCompletedStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson }).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count != 1 || rows[0].Level != "Info")
            throw new InvalidDataException(
                "Exactly one original Linux GuestPrep process exit receipt is required.");
        return ParseOriginalEvidence<
            NativeQcow2LinuxPreparationCoordinator.ProcessCompletionEvidence>(
                rows[0].DataJson, "Linux original GuestPrep process exit");
    }

    private static void RequireOriginalPreparationExitMatches(
        NativeQcow2LinuxPreparationCoordinator.ProcessCompletionEvidence exit,
        NativeQcow2LinuxPreparationCoordinator.ProcessStartEvidence started,
        PreparationEvidence prep)
    {
        if (exit.AttemptId != started.AttemptId ||
            exit.QueueId != started.QueueId ||
            exit.VmId != started.VmId ||
            exit.VcenterVmId != started.VcenterVmId ||
            exit.BiosUuid != started.BiosUuid ||
            exit.QueueFingerprint != started.QueueFingerprint ||
            exit.GuestProcessId != started.GuestProcessId ||
            exit.IssuedAtUtc != started.IssuedAtUtc ||
            exit.ExitCode != 0 ||
            prep.OriginalGuestProcessExitCode != 0 ||
            exit.ExitCode != prep.OriginalGuestProcessExitCode ||
            exit.ExitObservedAtUtc != prep.OriginalGuestProcessExitObservedAtUtc ||
            exit.ExitObservedAtUtc < started.IssuedAtUtc ||
            exit.ExitObservedAtUtc > prep.PreparedAtUtc ||
            exit.ExitObservedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Original Linux GuestPrep exit-0 observation is missing or differs from the original PID and receipt.");
    }

    private async Task RequireShutdownProofAsync(
        MigrationQueueItem q, PreparationEvidence prep, CancellationToken ct)
    {
        var rows = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == q.Id && x.Step == ShutdownStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson }).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count != 1 || rows[0].Level != "Info" || string.IsNullOrWhiteSpace(rows[0].DataJson))
            throw new InvalidDataException("Exactly one native Linux power-off record is required.");
        var off = ParseOriginalEvidence<ShutdownEvidence>(
            rows[0].DataJson, "Linux shutdown");
        var started = await ReadShutdownStartedAsync(q.Id, ct).ConfigureAwait(false);
        RequireShutdownStartedMatches(started, prep);
        var intent = await ReadShutdownIntentAsync(q.Id, ct).ConfigureAwait(false);
        RequireShutdownIntentMatches(intent, prep, started);
        if (off is null || off.AttemptId != prep.AttemptId ||
            off.QueueFingerprint != prep.QueueFingerprint ||
            off.BiosUuid != prep.BiosUuid || off.VcenterVmId != prep.VcenterVmId ||
            off.GuestProcessId != started.GuestProcessId ||
            off.ProcessStartedAtUtc != started.ProcessStartedAtUtc ||
            off.VerifiedAtUtc < started.ProcessStartedAtUtc ||
            off.VerifiedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException("Linux shutdown receipt belongs to another attempt.");
    }

    // The one-way intent is committed BEFORE the mutating Guest Operations
    // poweroff request. A later PID or POWERED_OFF observation without this
    // original unique intent cannot authorize cutover, even if the source
    // is now off. Never invent or replay the missing command.
    private async Task<NativeQcow2LinuxGracefulShutdownService.IntentEvidence>
        ReadShutdownIntentAsync(int queueId, CancellationToken ct)
    {
        var records = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == NativeQcow2LinuxGracefulShutdownService.ShutdownIntentStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson }).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (records.Count != 1 || records[0].Level != "Info")
            throw new InvalidDataException(
                "Exactly one original Linux one-way shutdown intent is required.");
        return ParseOriginalEvidence<
            NativeQcow2LinuxGracefulShutdownService.IntentEvidence>(
                records[0].DataJson, "Linux one-way shutdown intent");
    }

    private static void RequireShutdownIntentMatches(
        NativeQcow2LinuxGracefulShutdownService.IntentEvidence intent,
        PreparationEvidence prep,
        NativeQcow2LinuxGracefulShutdownService.StartEvidence started)
    {
        if (intent.AttemptId != prep.AttemptId ||
            intent.QueueId != prep.QueueId ||
            intent.QueueFingerprint != prep.QueueFingerprint ||
            intent.ExactVcenterVmId != prep.VcenterVmId ||
            intent.SourceBiosUuid != prep.BiosUuid ||
            intent.ReservedAtUtc < prep.PreparedAtUtc ||
            intent.ReservedAtUtc > started.ProcessStartedAtUtc ||
            intent.ReservedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Linux one-way shutdown intent does not match the original prepared attempt and PID.");
    }

    private async Task<NativeQcow2LinuxGracefulShutdownService.StartEvidence>
        ReadShutdownStartedAsync(int queueId, CancellationToken ct)
    {
        var records = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == NativeQcow2LinuxGracefulShutdownService.ShutdownStartedStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson }).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (records.Count != 1 || records[0].Level != "Info" || string.IsNullOrWhiteSpace(records[0].DataJson))
            throw new InvalidDataException(
                "Exactly one guest-initiated Linux graceful shutdown process is required.");
        return ParseOriginalEvidence<
            NativeQcow2LinuxGracefulShutdownService.StartEvidence>(
                records[0].DataJson, "Linux graceful shutdown process");
    }

    // Historical log rows are evidence, not execution instructions. A
    // duplicate/case-aliased JSON property can otherwise change which
    // attempt/PID/identity the deserializer selects. Do not normalize or
    // retrofit old receipts: ambiguous data requires supervised recovery.
    private static T ParseOriginalEvidence<T>(string? json, string stage)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(json) ||
            Encoding.UTF8.GetByteCount(json) > 32 * 1024)
            throw new InvalidDataException(stage + " receipt is missing or oversized.");
        try
        {
            using var document = JsonDocument.Parse(json,
                new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(stage + " receipt is not a JSON object.");
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
                if (!keys.Add(property.Name))
                    throw new InvalidDataException(
                        stage + " receipt has duplicate or case-aliased properties.");
            return JsonSerializer.Deserialize<T>(document.RootElement)
                ?? throw new InvalidDataException(stage + " receipt is unreadable.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(stage + " receipt is malformed.", ex);
        }
    }

    private static void RequireShutdownStartedMatches(
        NativeQcow2LinuxGracefulShutdownService.StartEvidence started,
        PreparationEvidence prep)
    {
        if (started.AttemptId != prep.AttemptId ||
            started.QueueId != prep.QueueId ||
            started.VmId != prep.Vmid ||
            started.ExactVcenterVmId != prep.VcenterVmId ||
            started.SourceBiosUuid != prep.BiosUuid ||
            started.QueueFingerprint != prep.QueueFingerprint ||
            started.GuestProcessId <= 0 ||
            started.ProcessStartedAtUtc < prep.PreparedAtUtc ||
            started.ProcessStartedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Guest-initiated Linux shutdown process does not match the prepared migration attempt.");
    }

    private static void RequireSameAttempt(MigrationQueueItem q,
        PreparationEvidence proof, Guid attemptId,
        string vcenterVmId, string expectedUuid)
    {
        if (proof.AttemptId != attemptId || proof.QueueId != q.Id ||
            proof.Vmid != q.VmId || proof.VcenterVmId != vcenterVmId ||
            proof.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(expectedUuid) ||
            proof.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(q.Uuid) ||
            proof.VmxPath != q.VmxPath ||
            proof.QueueFingerprint != Fingerprint(q) ||
            proof.MacAddresses is null ||
            // Source shutdown must recheck the original ordered NIC binding,
            // not merely the queue fingerprint and receipt filename. Older
            // sorted-only or tampered receipts fail closed for manual review.
            !proof.MacAddresses.SequenceEqual(
                ReadQueuedNics(q.NicsJson), StringComparer.Ordinal) ||
            !ValidReceiptPath(proof.GuestReceiptPath) ||
            proof.PreparedAtUtc == default ||
            proof.PreparedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException("Native Linux attempt identity changed since preparation.");
    }

    private static void ValidateAttempt(Guid attemptId, string vm)
    {
        if (attemptId == Guid.Empty || string.IsNullOrWhiteSpace(vm) ||
            vm.Length > 128 ||
            vm.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new InvalidDataException("Native attempt requires an exact vCenter VM ID and a unique attempt GUID.");
    }

    private static bool ValidReceiptPath(string? path)
    {
        const string prefix = "/var/lib/bareprox/native-linux/";
        if (path is null || !path.StartsWith(prefix, StringComparison.Ordinal) ||
            !path.EndsWith(".ready", StringComparison.Ordinal) ||
            path.Length != prefix.Length + 32 + 6)
            return false;
        return path.AsSpan(prefix.Length, 32)
            .IndexOfAnyExcept("0123456789abcdef".AsSpan()) < 0;
    }

    internal static string Fingerprint(MigrationQueueItem q)
    {
        var body = q.Id.ToString() + "\n" + q.VmId + "\n" + q.Uuid +
            "\n" + q.VmxPath + "\n" + q.DisksJson + "\n" + q.NicsJson +
            "\n" + q.NativeQcow2SelectedAtQueue +
            "\n" + (q.NativeQcow2Override.HasValue
                ? q.NativeQcow2Override.Value.ToString() : "inherit") +
            "\n" + q.MigrationSelectionIdAtQueue +
            "\n" + q.ClusterIdAtQueue +
            "\n" + q.ProxmoxHostIdAtQueue +
            "\n" + q.StorageIdentifierAtQueue +
            "\n" + q.SelectedNetappVolumeIdAtQueue +
            // Match the route reservation's versioned optional format and
            // template suffixes. The old Linux-only fingerprint omitted
            // them, allowing a queued disk format/template edit to escape
            // the original one-way source intent and cutover proof.
            (q.OutputDiskModeAtQueue.HasValue
                ? "\noutput-format-v1:" + q.OutputDiskModeAtQueue.Value.ToString(
                    System.Globalization.CultureInfo.InvariantCulture)
                : "") +
            (q.TemplatePlanJsonAtQueue is not null
                ? "\ntemplate-v1:" + q.TemplateIdAtQueue + ":" + q.TemplateVersionAtQueue +
                    "\n" + q.TemplatePlanJsonAtQueue
                : "");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
    }

    internal static string[] RequireMatchingNics(
        string? nicsJson,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var queueMacs = ReadQueuedNics(nicsJson);
        var expectedMacs = CanonicalMacs(expected.Select(x =>
            x?.MacAddress ?? throw new InvalidDataException("Missing expected NIC.")).ToArray());
        if (!queueMacs.SequenceEqual(expectedMacs, StringComparer.Ordinal))
            throw new InvalidDataException("Expected Linux NIC order differs from queued Proxmox adapters.");
        return queueMacs;
    }

    private static string[] ReadQueuedNics(string? nicsJson)
    {
        if (string.IsNullOrWhiteSpace(nicsJson) ||
            Encoding.UTF8.GetByteCount(nicsJson) > 1024 * 1024)
            throw new InvalidDataException("Native Linux queued NIC inventory is missing or oversized.");
        using var json = JsonDocument.Parse(nicsJson,
            new JsonDocumentOptions { MaxDepth = 16 });
        RequireUniqueQueuedNicProperties(json.RootElement);
        if (json.RootElement.ValueKind != JsonValueKind.Array ||
            json.RootElement.GetArrayLength() is < 1 or > 32)
            throw new InvalidDataException("Native Linux requires 1-32 queued NIC identities.");
        var queued = new List<string>();
        foreach (var entry in json.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Malformed native Linux NIC entry.");
            string? value = null;
            foreach (var property in entry.EnumerateObject())
            {
                // All nested aliases were rejected before this extraction.
                if (!property.Name.Equals("Mac", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (property.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Ambiguous native Linux NIC MAC.");
                value = property.Value.GetString();
            }
            queued.Add(CanonicalMac(value));
        }
        return CanonicalMacs(queued);
    }

    // The queued NIC inventory may include nested device/bridge settings.
    // Reject aliases at every depth so a different JSON consumer cannot
    // reinterpret those fields while the Linux source receipt still looks
    // pinned to the same original queue bytes.
    private static void RequireUniqueQueuedNicProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in element.EnumerateArray())
                RequireUniqueQueuedNicProperties(entry);
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!keys.Add(property.Name))
                    throw new InvalidDataException(
                        "Native Linux queued NIC JSON contains duplicate or case-aliased properties.");
                RequireUniqueQueuedNicProperties(property.Value);
            }
        }
    }

    internal static string[] CanonicalMacs(IReadOnlyList<string> macs)
    {
        ArgumentNullException.ThrowIfNull(macs);
        if (macs.Count is < 1 or > 32)
            throw new InvalidDataException("Native Linux requires 1-32 NICs.");
        // The source and destination NIC lists are positionally paired by
        // the original VMware/Proxmox plan. Sorting here previously accepted
        // a swapped target NIC order as the same set, while GuestPrep itself
        // writes .link files in the supplied order. Preserve original order
        // through preflight, receipt recording and cutover readback.
        var values = macs.Select(CanonicalMac).ToArray();
        if (values.Distinct(StringComparer.Ordinal).Count() != values.Length)
            throw new InvalidDataException("Duplicate Linux NIC MAC.");
        return values;
    }

    private static string CanonicalMac(string? address)
    {
        var value = (address ?? "").Trim()
            .Replace(":", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        if (value.Length != 12 || !value.All(Uri.IsHexDigit) ||
            (Convert.ToByte(value[..2], 16) & 1) != 0 ||
            value == "000000000000")
            throw new InvalidDataException("Malformed, multicast or zero Linux MAC address.");
        return string.Join(":", Enumerable.Range(0, 6)
            .Select(index => value.Substring(index * 2, 2)));
    }

    private void Log(MigrationQueueItem q, string step, string level,
        string message, string? json = null) =>
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = q.Id, ServerName = q.Name, Utc = DateTime.UtcNow,
            Step = step, Level = level, Message = message, DataJson = json
        });
}

