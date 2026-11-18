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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// ONE native-worker invocation intended solely for the existing unified
/// automated dispatcher, never for a second independent queue poller.
/// Guest OS target type is a provisional candidate only; an authenticated
/// live VMware guest process MUST prove its supported release before the
/// exclusive native workflow can reserve the queue or power down the VM.
/// </summary>
public sealed class NativeQcow2ExclusiveQueueWorker
{
    private readonly DbContext _db;
    private readonly NativeQcow2QueuedWorkflowInputsFactory _inputs;
    private readonly NativeQcow2QueuedSourceEvidenceService _sourceEvidence;
    private readonly NativeQcow2ExclusiveNativeWorkflow _workflow;
    private readonly ILogger<NativeQcow2ExclusiveQueueWorker> _logger;

    public NativeQcow2ExclusiveQueueWorker(
        MigrationStoreDbContext store,
        NativeQcow2QueuedWorkflowInputsFactory inputs,
        NativeQcow2QueuedSourceEvidenceService sourceEvidence,
        NativeQcow2ExclusiveNativeWorkflow workflow,
        ILogger<NativeQcow2ExclusiveQueueWorker> logger)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _inputs = inputs ?? throw new ArgumentNullException(nameof(inputs));
        _sourceEvidence = sourceEvidence ?? throw new ArgumentNullException(nameof(sourceEvidence));
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // This exact vCenter response identifies a wrong, LIVE source power
    // state before any GuestPrep, snapshot, reservation or shutdown. Do not
    // treat timeouts, HTTP failures, missing identity or unknown results as
    // safe to retry automatically.
    internal static bool IsInitialPowerStateMismatch(Exception error) =>
        error is InvalidOperationException &&
        error.Message == "The matching VMware source does not have the required power state.";

    /// <summary>
    /// A wrong live VMware power state is a repeatable OPERATOR problem,
    /// but only while this queue row is still untouched and not yet admitted
    /// into a durable native wave. Record a warning and retain Pending; the
    /// caller must remove the ID from the current Play session so playback
    /// cannot silently recheck the same powered-off VM.
    /// </summary>
    internal static async Task<bool> DeferUnstartedPowerMismatchAsync(
        DbContext db, int queueId,
        NativeQcow2DatabaseRunLeaseService.Lease batch, CancellationToken ct)
    {
        if (db is not MigrationDbContext || !db.Database.IsSqlite() ||
            batch.Mode != "NativeBatch" || batch.Token == Guid.Empty ||
            queueId <= 0)
            return false;

        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct).ConfigureAwait(false);
        if (!await db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.Token == batch.Token &&
                x.Owner == batch.Owner && x.Mode == "NativeBatch", ct))
            return false;
        if (await MigrationRecoveryEvidence.QueueIdsRequiringRetention(db)
                .AnyAsync(x => x == queueId, ct))
            return false;
        var item = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueId, ct);
        if (item is null || item.Status != "AutomationPending" ||
            !item.NativeQcow2SelectedAtQueue ||
            item.NativeQcow2Override == false ||
            await db.Set<MigrationNativeAttemptLease>().AnyAsync(x => x.QueueItemId == queueId, ct) ||
            await db.Set<MigrationNativeExecutionLease>().AnyAsync(x => x.QueueItemId == queueId, ct) ||
            await db.Set<MigrationNativeCutoverLease>().AnyAsync(x => x.QueueItemId == queueId, ct) ||
            await db.Set<MigrationQueueLog>().AnyAsync(x => x.ItemId == queueId &&
                (x.Step == BareProx.Services.Migration.Planning.NativeParallelOwnership.AdmissionStep ||
                 x.Step == BareProx.Services.Migration.Planning.NativeParallelOwnership.PlanStep ||
                 x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep), ct))
            return false;

        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = "NativeInitialPowerStateDeferred", Level = "Warning",
            DataJson = MigrationDistributedStopWatcher.LeaseTag(batch.Token),
            Message = "Initial VMware source power-state check failed: the source is not confirmed POWERED_ON. " +
                "VM excluded from this Play selection. Check VMware power state and press Play again. " +
                "No GuestPrep, snapshot, shutdown, clone, or Proxmox creation was started for this VM."
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Non-mutating native Play preflight. Use the latest shared inventory
    /// when it can establish readiness. RunOneAsync verifies the source
    /// against live infrastructure before guest staging or snapshots.
    /// </summary>
    public async Task CheckReadOnlyReadinessAsync(int queueId, CancellationToken ct)
    {
        var queued = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        if (queued.Status != "AutomationPending" ||
            !queued.NativeQcow2SelectedAtQueue ||
            queued.NativeQcow2Override == false ||
            queued.VmId is not >= 100)
            throw new InvalidDataException(
                "Native readiness requires an untouched pending, native-selected VMware VM.");
        var family = await _sourceEvidence.ReadInventoryReadinessAsync(queued, ct).ConfigureAwait(false);
        if (family is null)
        {
            var observed = await _sourceEvidence.ObserveAsync(queueId, ct).ConfigureAwait(false);
            if (observed.QueueId != queued.Id || observed.Vmid != queued.VmId ||
                !string.Equals(observed.VmxPath, queued.VmxPath, StringComparison.Ordinal))
                throw new InvalidDataException(
                    "Native readiness source identity differs from the frozen queue record.");
            family = observed.CandidateFamily;
        }
        var os = (queued.OsType ?? "").Trim().ToLowerInvariant();
        if (family ==
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows)
        {
            if (!os.StartsWith("win", StringComparison.Ordinal))
                throw new InvalidDataException(
                    "Native readiness detected a Windows source with a non-Windows target OS.");
        }
        else if (family ==
                 NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux)
        {
            if (os != "l26")
                throw new InvalidDataException(
                    "Native readiness detected a Linux source with a non-Linux target OS.");
        }
        else
            throw new InvalidDataException(
                "Native readiness cannot verify a supported source OS family.");
    }

    /// <summary>
    /// Returns only after the native workflow verifies first boot and final
    /// durable Done/lease release. Errors are terminal to this invocation;
    /// neither the source guest nor the QCOW2 partial output is retried,
    /// re-powered, consolidated or removed automatically.
    /// </summary>
    public async Task<NativeQcow2MigrationExecutionFlow.Completed> RunOneAsync(int queueId, CancellationToken ct,
        NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch = null,
        Guid? reservedAttemptId = null,
        Func<CancellationToken, Task>? enterCutover = null,
        Func<NativeSharedSnapshotProvider?>? sharedSnapshotForCutover = null,
        Func<CancellationToken, Task>? onDisksReady = null,
        Func<CancellationToken, Task>? waitForSharedWave = null)
    {
        if (reservedAttemptId == Guid.Empty)
            throw new InvalidDataException("Reserved native attempt identity must be nonempty.");
        var attempt = reservedAttemptId ?? Guid.NewGuid();
        try
        {
        var queued = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        BareProx.Services.Migration.Planning.Policies.MigrationQueuedFormat.Resolve(
            queued.OutputDiskModeAtQueue, queued.NativeQcow2SelectedAtQueue, queued.OsType == "l26");
        if (queued.Id <= 0 ||
            queued.Status != "AutomationPending" ||
            !queued.NativeQcow2SelectedAtQueue ||
            queued.NativeQcow2Override == false)
            throw new InvalidOperationException(
                "Only an untouched native-selected queue item can enter this exclusive worker.");

        // D4 read-only immutable plan admission. No plan-driven operation
        // execution yet: permit only the exact existing bundled route.
        // D4: require the original attempt and its atomically saved D3 plan
        // revision before the fixed Windows/Linux Guest Prep workflow starts.
        // No custom selection can pass this bundled compatibility boundary.
        await GuestPrepPlanStore.RequirePinnedAttemptAsync(
            _db, queued, attempt, ct).ConfigureAwait(false);

        // The queued Proxmox OS type is a TARGET configuration, not an
        // authoritative VMware source family. Require it to agree with
        // independently scanned VMX evidence before choosing which fixed,
        // read-only Guest Operations probe to run.
        var observedSource = await _sourceEvidence.ObserveAsync(queueId, ct)
            .ConfigureAwait(false);
        if (observedSource.QueueId != queued.Id ||
            observedSource.Vmid != queued.VmId ||
            !string.Equals(observedSource.VmxPath, queued.VmxPath,
                StringComparison.Ordinal))
            throw new InvalidDataException(
                "Native queue source changed while choosing its guest OS family.");
        var candidate = observedSource.CandidateFamily;
        var targetType = (queued.OsType ?? "").Trim().ToLowerInvariant();
        if ((candidate == NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows &&
                !targetType.StartsWith("win", StringComparison.Ordinal)) ||
            (candidate == NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux &&
                targetType != "l26") ||
            candidate is not (
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows or
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux))
            throw new NotSupportedException(
                "Queued Proxmox OS type conflicts with the observed VMware source family.");

        // VMX family is STILL just the probe candidate. The selected probe
        // must independently attest a supported exact OS release inside the
        // live source before any native route reservation or GuestPrep.
        // Never try the other family after a failed guest process probe.

            if (candidate == NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows)
            {
                await using var inputs = await _inputs.BuildWindowsAsync(
                    queueId, attempt, ct, observedSource).ConfigureAwait(false);
                var windows = inputs.Windows ??
                    throw new InvalidDataException(
                        "The authenticated native Windows inputs are unavailable.");
                return await _workflow.ExecuteWindowsAsync(
                    windows, ct, inheritedBatch, enterCutover,
                    sharedSnapshotForCutover, onDisksReady, waitForSharedWave).ConfigureAwait(false);
            }
            else
            {
                await using var inputs = await _inputs.BuildLinuxAsync(
                    queueId, attempt, ct).ConfigureAwait(false);
                var linux = inputs.Linux ??
                    throw new InvalidDataException(
                        "The authenticated native Linux inputs are unavailable.");
                return await _workflow.ExecuteLinuxAsync(
                    linux, ct, inheritedBatch, enterCutover,
                    sharedSnapshotForCutover, onDisksReady, waitForSharedWave).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            // This exception may occur after a VMware GuestPrep or ONTAP
            // storage operation has started. The exclusive workflow retains
            // its global database lease in that case for manual recovery.
            // Never include secret guest credentials in operator messages.
            _logger.LogError(error,
                "Native queue {QueueId} attempt {Attempt} failed. No automatic retry.",
                queueId, attempt.ToString("N"));

            // Do not leave Source OS verified as the last visible milestone
            // when an exception terminates the native worker. Persist a
            // terminal queue state and a non-secret, actionable error.
            try
            {
                var item = await _db.Set<MigrationQueueItem>()
                    .SingleOrDefaultAsync(x => x.Id == queueId, CancellationToken.None)
                    .ConfigureAwait(false);
                if (item is not null && item.Status is not ("Done" or "Archived"))
                {
                    // Expose only our fixed, non-secret source diagnostics.
                    // Other exception messages can contain API payloads or paths.
                    var rejected = error is GuestQueueVerificationReceipt.CredentialsRejectedException &&
                        item.Status == "AutomationPending";
                    if (rejected) GuestQueueVerificationReceipt.Clear(item);
                    var safeReason = rejected ? GuestQueueVerificationReceipt.RejectedMessage :
                        NativeQcow2QueuedSourceEvidenceService.DescribeHardwareChange(error)
                        ?? (error is NativeGuestInspectionTimeoutException or
                            NativeQcow2LinuxGuestPreparationService.ReusedElevationRejectedException ? error.Message
                            : error is InvalidDataException &&
                            error.Message.StartsWith("Pre-shutdown VMX check:", StringComparison.Ordinal)
                            ? error.Message
                            : error is InvalidDataException &&
                              error.Message == "Pinned VMware BIOS UUID must resolve to exactly one vCenter VM in the required power state."
                                ? "Source identity check failed: the queued VMware BIOS UUID did not uniquely identify a vCenter VM. Check the source VM identity and power state; the Proxmox destination name is independent."
                                : "Native migration stopped with " + error.GetType().Name +
                                  ". Consult the server log for the exact failure.");
                    item.Status = "Failed";
                    _db.Set<MigrationQueueLog>().Add(new BareProx.Models.MigrationQueueLog
                    {
                        ItemId = queueId,
                        ServerName = item.Name,
                        Utc = DateTime.UtcNow,
                        Step = rejected ? GuestQueueVerificationReceipt.RejectedStep : "NativeFailure",
                        Level = "Error",
                        Message = safeReason
                    });
                    await _db.SaveChangesAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception persistenceError)
            {
                _logger.LogError(persistenceError,
                    "Native queue {QueueId} failed and terminal state could not be persisted.",
                    queueId);
            }
            throw;
        }
    }
}
