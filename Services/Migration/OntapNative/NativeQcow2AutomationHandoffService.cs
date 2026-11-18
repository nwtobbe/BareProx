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
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using BareProx.Services.Migration.Planning;
using BareProx.Services.Proxmox.Migration;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Automated Windows handoff from the exclusively reserved post-GuestPrep
/// VMware POWERED_OFF checkpoint. The native dispatcher reserves
/// AutomationNativeReady instead of invoking the legacy VMDK importer.
/// This adapter must never claim the legacy AutomationPoweredOff status.
/// A single atomic queue claim prevents duplicate native execution; the
/// exclusive selection state prevents racing the original import worker.
/// No failed/partial attempt can be silently requeued or resumed.
/// </summary>
public sealed class NativeQcow2AutomationHandoffService
{
    // Only the mutually exclusive native dispatcher may reserve this state.
    // Never claim AutomationPoweredOff: the legacy worker can already be
    // entering its importer when that status is persisted.
    private const string Ready = "AutomationNativeReady";
    private const string Claimed = "AutomationNativeCutover";
    private readonly DbContext _db;
    private readonly NativeQcow2ConnectedExecutionService _native;
    private readonly NativeQcow2ExclusiveQueueReservationService _reservation;
    private readonly NativeQcow2WindowsNativeCheckpointService _checkpoint;
    private readonly NativeVmwarePowerGuard _sourcePower;
    private readonly ILogger<NativeQcow2AutomationHandoffService> _logger;
    private readonly ApplicationDbContext _infrastructure;
    private readonly IProxmoxMigration _pve;

    public NativeQcow2AutomationHandoffService(
        MigrationStoreDbContext store,
        NativeQcow2ConnectedExecutionService native,
        NativeQcow2ExclusiveQueueReservationService reservation,
        NativeQcow2WindowsNativeCheckpointService checkpoint,
        NativeVmwarePowerGuard sourcePower,
        ILogger<NativeQcow2AutomationHandoffService> logger,
        ApplicationDbContext infrastructure, IProxmoxMigration pve)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _native = native ?? throw new ArgumentNullException(nameof(native));
        _reservation = reservation ?? throw new ArgumentNullException(nameof(reservation));
        _checkpoint = checkpoint ?? throw new ArgumentNullException(nameof(checkpoint));
        _sourcePower = sourcePower ?? throw new ArgumentNullException(nameof(sourcePower));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _infrastructure = infrastructure;
        _pve = pve;
    }

    /// <summary>
    /// Only for a queue item whose Windows GuestPrep process has completed,
    /// shutdown has been independently confirmed and status is durably
    /// AutomationNativeReady, after a future selector has exclusively chosen
    /// native rather than legacy import. Requires final native clone-only acceptance,
    /// Windows post-migration task completion and verified guest NIC identity.
    /// The original VMware disk/snapshot data is NEVER modified here.
    /// </summary>
    public async Task<NativeQcow2MigrationExecutionFlow.Completed>
        ExecuteVerifiedWindowsHandoffAsync(
            int queueItemId,
            NativeQcow2CutoverService.Options nativeOptions,
            int configuredOntapControllerId,
            string exactVcenterVmId,
            string expectedSourceBiosUuid,
            IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expectedNics,
            TimeSpan guestAgentStartupTimeout,
            TimeSpan networkVerificationTimeout,
            CancellationToken ct,
            NativeQcow2DatabaseRunLeaseService.Lease? inheritedBatch = null)
    {
        ArgumentNullException.ThrowIfNull(nativeOptions);
        ArgumentNullException.ThrowIfNull(expectedNics);
        if (queueItemId <= 0 || configuredOntapControllerId <= 0 ||
            expectedNics.Count == 0 || nativeOptions.AttemptId == Guid.Empty ||
            nativeOptions.CloneBlockBytes != OntapSubfileCloneClient.FileCloneBlockBytes ||
            nativeOptions.MaximumFallbackBytesPerDisk < 0 ||
            !nativeOptions.UseNativeCloneOperationalProof ||
            !nativeOptions.VerifyWindowsFirstBoot || nativeOptions.VerifyLinuxBoot)
            throw new InvalidOperationException(
                "Windows automation handoff requires explicit clone-only native policy, Windows GuestPrep proof, a unique attempt and verified guest NIC identities.");

        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        if (item.Status != Ready || item.VmId is not >= 100 ||
            string.IsNullOrWhiteSpace(item.VmxPath) ||
            !string.Equals(item.VmxPath, nativeOptions.AbsoluteVmxPathOnProxmox,
                StringComparison.Ordinal) ||
            !string.Equals(
                NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid),
                NativeVmwarePowerGuard.NormalizeBiosUuid(expectedSourceBiosUuid),
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Native handoff requires an exclusive AutomationNativeReady reservation and matching VMware BIOS/VMX identity; the legacy-powered-off checkpoint alone is unsafe.");

        // Historical legacy GuestPrep text messages do NOT authorize an
        // isolated native cutover. Require the unique persisted route claim,
        // the exact PID-bound native Windows preparation receipt and the
        // separately recorded final-shutdown power-off evidence.
        await _reservation.RequireReservationAsync(queueItemId,
            nativeOptions.AttemptId,
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows, ct)
            .ConfigureAwait(false);
        await _checkpoint.RequireReadyForCutoverAsync(queueItemId,
            nativeOptions.AttemptId, exactVcenterVmId,
            expectedSourceBiosUuid, ct).ConfigureAwait(false);

        // Batch-owned native cutover must retain this exact VM's durable
        // Running claim after one-way GuestPrep/shutdown, not merely the
        // historical route receipt. Standalone routes keep prior behavior.
        if (inheritedBatch is not null)
            await NativeMigrationAttemptClaimService.RequireRunningBatchAttemptAsync(
                _db, queueItemId, nativeOptions.AttemptId,
                expectedSourceBiosUuid, nativeOptions.AbsoluteVmxPathOnProxmox,
                "NativeWindows", inheritedBatch, ct).ConfigureAwait(false);

        // Read the actual VMware powered-off state again immediately before
        // taking exclusive ownership and starting any storage conversion.
        await _sourcePower.AssertPoweredOffAsync(
            exactVcenterVmId, expectedSourceBiosUuid, ct).ConfigureAwait(false);

        // Compare and swap the full saved conversion identity, not merely
        // the status field. If settings or the disk/NIC selection changed
        // while preflight ran, a second worker must NOT import stale disks.
        int claimed = await _db.Set<MigrationQueueItem>()
            .Where(x => x.Id == queueItemId && x.Status == Ready &&
                x.VmId == item.VmId &&
                x.VmxPath == item.VmxPath &&
                x.Uuid == item.Uuid &&
                x.DisksJson == item.DisksJson &&
                x.NicsJson == item.NicsJson)
            .ExecuteUpdateAsync(up => up.SetProperty(x => x.Status, Claimed), ct)
            .ConfigureAwait(false);
        if (claimed != 1)
            throw new InvalidOperationException(
                "The native post-shutdown migration was already claimed or changed state.");

        var started = DateTime.UtcNow;
        try
        {
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = item.Id,
                ServerName = item.Name,
                Utc = started,
                Step = "Cutover",
                Level = "Info",
                Message = nativeOptions.MaximumFallbackBytesPerDisk > 0
                    ? nativeOptions.MaximumFallbackBytesPerDisk == long.MaxValue
                        ? "Storage cutover claimed. Hybrid QCOW2 enabled: ONTAP cloning plus required unaligned SFTP fallback (no fixed byte ceiling), with byte-exact fallback readback. Legacy VMDK import prohibited."
                        : $"Storage cutover claimed. Bounded hybrid QCOW2 enabled: ONTAP block clone with at most {nativeOptions.MaximumFallbackBytesPerDisk:N0} SFTP fallback bytes per disk and byte-exact fallback readback. Legacy VMDK import prohibited."
                    : "Storage cutover claimed from verified VMware-powered-off Windows GuestPrep checkpoint. Legacy VMDK import is not permitted for this attempt."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);

            // Repeat the attempt-bound lease and stop-barrier proof after
            // the queue's Ready-to-Cutover compare-and-swap, immediately
            // before any destination storage operation.
            if (inheritedBatch is not null)
                await NativeMigrationAttemptClaimService.RequireRunningBatchAttemptAsync(
                    _db, queueItemId, nativeOptions.AttemptId,
                    expectedSourceBiosUuid, nativeOptions.AbsoluteVmxPathOnProxmox,
                    "NativeWindows", inheritedBatch, ct).ConfigureAwait(false);

            // The connected service independently checks vCenter VM ID,
            // BIOS UUID and powered-off state at each cutover boundary.
            // This overload also requires QGA, Windows first-boot task
            // completion and queued MAC/IP identity through QEMU guest agent.
            var completed = await _native.ExecuteCloneOnlyOperationalWithNetworkAsync(
                item, nativeOptions, configuredOntapControllerId,
                exactVcenterVmId, expectedSourceBiosUuid,
                guestAgentStartupTimeout, expectedNics,
                networkVerificationTimeout, ct, inheritedBatch).ConfigureAwait(false);

            // Storage cutover, current running/QGA and source-off guards
            // must pass. Guest diagnostics can remain incomplete and are
            // retained as warnings, without inventing verified operations.
            var selection = await GuestPrepPlanStore.ReadWindowsSelectionAsync(_db, item, ct);
            bool requireGuestAgent = selection is null ||
                selection.Contains(nameof(GuestPrepOperation.InstallGuestAgentAndDrivers), StringComparer.Ordinal);
            if (completed.Boot.AgentResponded != requireGuestAgent)
                throw new InvalidOperationException("Saved Windows guest agent selection differs from final boot evidence.");
            // An admitted parallel worker has a second, independent final
            // disk/config/source/guest verification AFTER this handoff returns.
            // Do not issue Finished until its claim is durably retired.
            bool requiresParallelFinalVerification = inheritedBatch is not null &&
                await NativeParallelOwnership.IsAdmittedAsync(_db, item.Id, inheritedBatch, ct);
            bool deferHa = selection?.Contains(nameof(GuestPrepOperation.EnableHa), StringComparer.Ordinal) == true &&
                requiresParallelFinalVerification;
            var haWarning = deferHa ? null : await GuestPrepHaCompletion.CompleteAsync(_db, _infrastructure, _pve,
                item, !string.IsNullOrWhiteSpace(completed.FirstBootWarning), ct, nativeOptions.AttemptId);
            completed = completed with { FirstBootWarning = NativeGuestCompletionPolicy.Merge(completed.FirstBootWarning, haWarning) };
            bool hasFirstBootWarning = !string.IsNullOrWhiteSpace(completed.FirstBootWarning);
            int completedDiskCount = completed.ClonedDisks?.Raw?.Disks.Count ?? completed.Disks.Count;
            if (item.OutputDiskModeAtQueue == 0 && completedDiskCount == 0)
            {
                using var queuedDisks = System.Text.Json.JsonDocument.Parse(item.DisksJson);
                completedDiskCount = queuedDisks.RootElement.GetArrayLength();
            }
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = item.Id,
                ServerName = item.Name,
                Utc = DateTime.UtcNow,
                Step = !requireGuestAgent ? "BootConfirmed" : hasFirstBootWarning ? "CompletedWithWarnings" : "Verified",
                Level = hasFirstBootWarning ? "Warning" : "Info",
                Message = !requireGuestAgent
                    ? $"Migration finished: {completedDiskCount} disk(s), Proxmox VMID {completed.Boot.VmId}; Proxmox confirmed running. Guest agent installation was not selected; Windows first boot and network health were not verified."
                    : hasFirstBootWarning
                        ? $"Migration completed with warnings: {completedDiskCount} disk(s), Proxmox VMID {completed.Boot.VmId}; destination running and QGA responsive; guest checks remain unverified. {completed.FirstBootWarning}"
                        : $"Migration verified: {completedDiskCount} disk(s), Proxmox VMID {completed.Boot.VmId}; QGA, Windows first boot and guest network identities checked."
            });
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

            _logger.LogInformation("Queue {QueueId}: Worker verification receipts persisted; saving {CompletionState}.",
                queueItemId, requiresParallelFinalVerification ? "provisional handoff state (final parallel retirement pending)" :
                    deferHa ? "finalizing" : "Done");
            int updated = await _db.Set<MigrationQueueItem>()
                .Where(x => x.Id == item.Id && x.Status == Claimed)
                .ExecuteUpdateAsync(up => up
                    .SetProperty(x => x.Status, deferHa ? GuestPrepHaCompletion.PendingStatus : "Done")
                    .SetProperty(x => x.EncryptedGuestPassword, (string?)null),
                    CancellationToken.None).ConfigureAwait(false);
            if (updated != 1)
                throw new InvalidOperationException(
                    "Native migration completed but its queue claim was changed; manual reconciliation required.");
            if (requiresParallelFinalVerification)
            {
                _logger.LogInformation(
                    "Queue {QueueId}: Guest handoff completed; awaiting independent parallel verification and final retirement before Finished.",
                    queueItemId);
                return completed;
            }
            // Cleanup is already enrolled and bound to the verified guest
            // journal. The shared worker acts only after this run releases
            // its lease; no separate post-Done DELETE is issued here.
            // Best-effort completion audit, written only after the durable
            // queue status successfully changed to Done. A logging failure
            // must not turn an already completed migration into Failed.
            try
            {
                _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = item.Id,
                    ServerName = item.Name,
                    Utc = DateTime.UtcNow,
                    Step = "Finished",
                    Level = hasFirstBootWarning ? "Warning" : "Info",
                    Message = !requireGuestAgent
                        ? "Migration finished after Proxmox start. Guest agent was not selected; inspect Windows console and network manually."
                        : hasFirstBootWarning
                            ? "Migration completed with first-boot warnings. Review Windows first-boot logs and correct guest settings manually; source and disk cutover will not be retried."
                            : "Migration completed successfully."
                });
                await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception logError)
            {
                _logger.LogError(logError,
                    "Queue {QueueId} is Done, but its Finished log entry could not be persisted.",
                    queueItemId);
            }
            _logger.LogInformation("Queue {QueueId}: Migration marked Done.", queueItemId);
            return completed;
        }
        catch (Exception error)
        {
            _logger.LogError(error,
                "Native post-shutdown Windows handoff failed for migration {ItemId}. Manual recovery is required.",
                queueItemId);
            try
            {
                // Terminal state, not Queued: a repeat could overwrite a
                // partially published image or create a second source cutover.
                await _db.Set<MigrationQueueItem>()
                    .Where(x => x.Id == queueItemId && x.Status == Claimed)
                    .ExecuteUpdateAsync(up => up.SetProperty(x => x.Status, "Failed"),
                        CancellationToken.None).ConfigureAwait(false);
                _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = item.Id,
                    ServerName = item.Name,
                    Utc = DateTime.UtcNow,
                    Step = "Cutover",
                    Level = "Error",
                    Message = "Cutover failed (" + error.GetType().Name +
                        "). Destination and ONTAP recovery snapshot require manual inspection. No automatic retry or VMware power-on."
                });
                await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception dbError)
            {
                _logger.LogError(dbError,
                    "Unable to persist terminal native handoff failure for migration {ItemId}",
                    queueItemId);
            }
            throw;
        }
    }
}


