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
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Dormant, explicit Linux pre-shutdown guest-preparation coordinator.
/// A future single queue dispatcher must FIRST exclusively reserve the
/// AutomationNativeLinuxPreparing status. This does not select a route,
/// power off VMware, create snapshots or call the legacy executor.
/// </summary>
public sealed class NativeQcow2LinuxPreparationCoordinator
{
    internal const string PreparationIntentStep = "NativeLinuxPreparationIntent";
    internal const string ProcessStartedStep = "NativeLinuxPreparationProcessStarted";
    internal const string ProcessCompletedStep = "NativeLinuxPreparationProcessCompleted";
    internal const string DisplayProgressStep = "NativeLinuxGuestPrepProgress";

    // A durable one-way source operation INTENT, not a completion receipt.
    // Original source and target NIC MACs are paired by index, never sorted.
    internal sealed record PreparationIntent(
        int SchemaVersion, Guid AttemptId, int QueueId, int VmId,
        string VcenterVmId, string BiosUuid, string VmxPath,
        string QueueFingerprint, string[] SourceMacAddresses,
        string[] DestinationMacAddresses, DateTimeOffset ReservedAtUtc);

    // vCenter's original PID is a launch observation, NOT proof of exit 0.
    internal sealed record ProcessStartEvidence(
        Guid AttemptId, int QueueId, int VmId, string VcenterVmId,
        string BiosUuid, string QueueFingerprint, long GuestProcessId,
        DateTimeOffset IssuedAtUtc, DateTimeOffset IntentReservedAtUtc);

    // Exit 0 is an ORIGINAL vCenter process observation, not independent
    // attestation that each guest operation or destination postcondition passed.
    internal sealed record ProcessCompletionEvidence(
        Guid AttemptId, int QueueId, int VmId, string VcenterVmId,
        string BiosUuid, string QueueFingerprint, long GuestProcessId,
        DateTimeOffset IssuedAtUtc, int ExitCode,
        DateTimeOffset ExitObservedAtUtc);

    private readonly DbContext _db;
    private readonly NativeQcow2LinuxGuestPreparationService _guest;
    private readonly NativeQcow2LinuxAutomationHandoffService _handoff;
    private readonly NativeQcow2ExclusiveQueueReservationService _reservation;
    private readonly ILogger<NativeQcow2LinuxPreparationCoordinator> _logger;

    public NativeQcow2LinuxPreparationCoordinator(
        MigrationStoreDbContext store,
        NativeQcow2LinuxGuestPreparationService guest,
        NativeQcow2LinuxAutomationHandoffService handoff,
        NativeQcow2ExclusiveQueueReservationService reservation,
        ILogger<NativeQcow2LinuxPreparationCoordinator> logger)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _guest = guest ?? throw new ArgumentNullException(nameof(guest));
        _handoff = handoff ?? throw new ArgumentNullException(nameof(handoff));
        _reservation = reservation ?? throw new ArgumentNullException(nameof(reservation));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<NativeQcow2LinuxGuestPreparationService.Receipt>
        PrepareAndRecordAsync(
            int queueId, Guid attemptId, HttpClient authenticatedVcenter,
            NativeQcow2LinuxGuestPreparationService.Request request,
            IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expectedNics,
            CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authenticatedVcenter);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(expectedNics);
        if (queueId <= 0 || attemptId == Guid.Empty)
            throw new InvalidDataException("Linux preparation requires queue identity and attempt GUID.");
        // A queue status is not a lease. Require the exact durable, uniquely
        // claimed route and attempt BEFORE touching the VMware Linux guest.
        await _reservation.RequireReservationAsync(queueId, attemptId,
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux, ct)
            .ConfigureAwait(false);
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        if (item.Status != "AutomationNativeLinuxPreparing" ||
            item.VmId is not >= 100 || string.IsNullOrWhiteSpace(item.VmxPath) ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid) !=
                NativeVmwarePowerGuard.NormalizeBiosUuid(request.ExpectedSourceBiosUuid))
            throw new InvalidOperationException("Linux source is not reserved for this native attempt.");
        bool ownsPreparation = false;
        try
        {
            // Preflight network identity BEFORE the guest modifies initramfs.
            var savedMacs = NativeQcow2LinuxAutomationHandoffService.RequireMatchingNics(
                item.NicsJson, expectedNics);
            if (request.ExpectedSourceNics is null ||
                request.ExpectedSourceNics.Count != expectedNics.Count ||
                request.ExpectedDestinationNics.Count != expectedNics.Count)
                throw new InvalidDataException(
                    "Linux source-to-destination NIC pairs must be complete and in VMX order.");
            var destinationMacs = NativeQcow2LinuxAutomationHandoffService.CanonicalMacs(
                request.ExpectedDestinationNics.Select(x =>
                    x?.MacAddress ?? throw new InvalidDataException("Missing Linux destination NIC.")).ToArray());
            var sourceMacs = NativeQcow2LinuxAutomationHandoffService.CanonicalMacs(
                request.ExpectedSourceNics.Select(x =>
                    x?.MacAddress ?? throw new InvalidDataException("Missing Linux source NIC.")).ToArray());
            if (!savedMacs.SequenceEqual(destinationMacs, StringComparer.Ordinal) ||
                sourceMacs.Length != destinationMacs.Length)
                throw new InvalidDataException(
                    "Linux queued target MAC set or source-to-destination NIC pairing changed.");

            // An interrupted previous GuestPrep call can have mutated the
            // guest even when no success receipt exists. Never reissue it
            // after an operator resets the queue status. The intent and
            // exclusive status claim commit in the SAME DB transaction.
            if (string.IsNullOrWhiteSpace(request.ExactVcenterVmId) ||
                request.ExactVcenterVmId.Length > 128 ||
                request.ExactVcenterVmId.Any(c =>
                    !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                throw new InvalidDataException("Linux source vCenter VM ID is invalid.");
            var intent = new PreparationIntent(
                1, attemptId, item.Id, item.VmId.Value,
                request.ExactVcenterVmId,
                NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid),
                item.VmxPath!,
                NativeQcow2LinuxAutomationHandoffService.Fingerprint(item),
                sourceMacs, destinationMacs, DateTimeOffset.UtcNow);
            await using (var tx = await _db.Database.BeginTransactionAsync(ct)
                .ConfigureAwait(false))
            {
                bool previous = await _db.Set<MigrationQueueLog>().AsNoTracking()
                    .AnyAsync(x => x.ItemId == item.Id &&
                        (x.Step == PreparationIntentStep ||
                         x.Step == "NativeLinuxPreparation" ||
                         x.Step == ProcessStartedStep ||
                         x.Step == ProcessCompletedStep ||
                         x.Step == NativeQcow2LinuxGracefulShutdownService.ShutdownIntentStep ||
                         x.Step == NativeQcow2LinuxGracefulShutdownService.ShutdownStartedStep ||
                         x.Step == "NativeLinuxShutdown" ||
                         x.Step == "NativeLinuxShutdownFailed" ||
                         x.Step == "NativeLinuxHandoff"), ct).ConfigureAwait(false);
                if (previous)
                    throw new InvalidOperationException(
                        "Previous Linux guest preparation or shutdown evidence requires manual recovery; never replay GuestPrep.");
                int claimed = await _db.Set<MigrationQueueItem>().Where(x =>
                        x.Id == item.Id && x.Status == "AutomationNativeLinuxPreparing" &&
                        x.VmId == item.VmId && x.Uuid == item.Uuid &&
                        x.VmxPath == item.VmxPath && x.DisksJson == item.DisksJson &&
                        x.NicsJson == item.NicsJson &&
                        x.NativeQcow2SelectedAtQueue == item.NativeQcow2SelectedAtQueue &&
                        x.NativeQcow2Override == item.NativeQcow2Override &&
                        x.MigrationSelectionIdAtQueue == item.MigrationSelectionIdAtQueue &&
                        x.ClusterIdAtQueue == item.ClusterIdAtQueue &&
                        x.ProxmoxHostIdAtQueue == item.ProxmoxHostIdAtQueue &&
                        x.StorageIdentifierAtQueue == item.StorageIdentifierAtQueue &&
                        x.SelectedNetappVolumeIdAtQueue == item.SelectedNetappVolumeIdAtQueue &&
                        x.OutputDiskModeAtQueue == item.OutputDiskModeAtQueue &&
                        x.TemplateIdAtQueue == item.TemplateIdAtQueue &&
                        x.TemplateVersionAtQueue == item.TemplateVersionAtQueue &&
                        x.TemplatePlanJsonAtQueue == item.TemplatePlanJsonAtQueue)
                    .ExecuteUpdateAsync(u => u.SetProperty(
                        x => x.Status, "AutomationNativeLinuxPreparationRunning"), ct)
                    .ConfigureAwait(false);
                if (claimed != 1)
                    throw new InvalidOperationException(
                        "Native Linux guest preparation was already claimed.");
                _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = item.Id, ServerName = item.Name,
                    Utc = DateTime.UtcNow, Step = PreparationIntentStep,
                    Level = "Info",
                    Message = "Original Linux GuestPrep mutation reserved; do not replay if outcome is unknown.",
                    DataJson = JsonSerializer.Serialize(intent)
                });
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                ownsPreparation = true;
                _logger.LogInformation("Migration queue {QueueId}, VMID {Vmid}: starting Linux Guest Prep.", item.Id, item.VmId);
            }

            // Bind any live pre-mutation APT pause to this exact durable
            // queue/attempt identity, not caller-controlled request fields.
            var ownedRequest = request with
            {
                QueueItemId = queueId,
                ReservedAttemptId = attemptId
            };
            var receipt = await _guest.PrepareAsync(authenticatedVcenter, ownedRequest, ct,
                (pid, issuedAt, processCt) => RecordOriginalProcessStartAsync(
                    item, intent, pid, issuedAt, processCt),
                (pid, issuedAt, exitCode, observedAt, processCt) =>
                    RecordOriginalProcessCompletionAsync(
                        item, intent, pid, issuedAt, exitCode, observedAt, processCt),
                (stage, progressCt) => TryRecordDisplayProgressAsync(
                    item, attemptId, stage, progressCt))
                .ConfigureAwait(false);
            await _handoff.RecordPreparedAsync(queueId, attemptId,
                request.ExactVcenterVmId, receipt, expectedNics, ct)
                .ConfigureAwait(false);
            _logger.LogInformation("Migration queue {QueueId}, VMID {Vmid}: Linux Guest Prep finished.", item.Id, item.VmId);
            return receipt;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Native Linux preparation failed for queue {QueueId}; manual review required.", queueId);
            // Only the caller that acquired the guest-modifying lease may
            // transition it to Failed. Do not abort a concurrent winner.
            if (!ownsPreparation) throw;
            try
            {
                await using var tx = await _db.Database.BeginTransactionAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                int changed = await _db.Set<MigrationQueueItem>().Where(x =>
                        x.Id == item.Id && x.Status == "AutomationNativeLinuxPreparationRunning" &&
                        x.VmId == item.VmId && x.Uuid == item.Uuid &&
                        x.VmxPath == item.VmxPath && x.DisksJson == item.DisksJson &&
                        x.NicsJson == item.NicsJson &&
                        x.NativeQcow2SelectedAtQueue == item.NativeQcow2SelectedAtQueue &&
                        x.NativeQcow2Override == item.NativeQcow2Override &&
                        x.MigrationSelectionIdAtQueue == item.MigrationSelectionIdAtQueue &&
                        x.ClusterIdAtQueue == item.ClusterIdAtQueue &&
                        x.ProxmoxHostIdAtQueue == item.ProxmoxHostIdAtQueue &&
                        x.StorageIdentifierAtQueue == item.StorageIdentifierAtQueue &&
                        x.SelectedNetappVolumeIdAtQueue == item.SelectedNetappVolumeIdAtQueue &&
                        x.OutputDiskModeAtQueue == item.OutputDiskModeAtQueue &&
                        x.TemplateIdAtQueue == item.TemplateIdAtQueue &&
                        x.TemplateVersionAtQueue == item.TemplateVersionAtQueue &&
                        x.TemplatePlanJsonAtQueue == item.TemplatePlanJsonAtQueue)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "Failed"),
                        CancellationToken.None).ConfigureAwait(false);
                if (changed == 1)
                {
                    if (ex is NativeQcow2LinuxGuestPreparationService.ReusedElevationRejectedException)
                    {
                        // This failure happened AFTER durable GuestPrep admission.
                        // Invalidate only the queue verification receipt, never
                        // remove preparation/route/PID evidence or replay GuestPrep.
                        var failed = await _db.Set<MigrationQueueItem>()
                            .SingleAsync(x => x.Id == item.Id, CancellationToken.None).ConfigureAwait(false);
                        await _db.Entry(failed).ReloadAsync(CancellationToken.None).ConfigureAwait(false);
                        GuestQueueVerificationReceipt.Clear(failed);
                    }
                    _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                    {
                        ItemId = item.Id, ServerName = item.Name,
                        Utc = DateTime.UtcNow, Step = "NativeLinuxPreparation",
                        Level = "Error", Message =
                            ex is NativeGuestInspectionTimeoutException or
                                NativeQcow2LinuxGuestPreparationService.ReusedElevationRejectedException ||
                            (ex is InvalidOperationException &&
                            ex.Message.StartsWith("Linux pre-cutover preparation failed inside the guest (exit code ", StringComparison.Ordinal))
                                ? ex.Message
                                : "Linux source preparation failed (" + ex.GetType().Name +
                                  "); no automatic retry or VMware shutdown. Consult server log."
                    });
                    await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                }
                await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception logError)
            {
                _logger.LogError(logError,
                    "Unable to record Linux preparation failure for queue {QueueId}", queueId);
            }
            throw;
        }
    }

    // Display-only stage checkpoints do not count as migration, PID or
    // completion evidence. Never expose guest output, paths or credentials,
    // and never let an optional UI log failure change a one-way GuestPrep.
    private async Task TryRecordDisplayProgressAsync(
        MigrationQueueItem original, Guid attemptId, string stage, CancellationToken ct)
    {
        var timeoutStep = stage switch
        {
            "APT lock remained busy: paused before GuestPrep; operator Resume required." => "NativeLinuxAptLockPaused",
            "Operator selected Resume. Rechecking the Linux APT lock." => "NativeLinuxAptLockResumed",
            _ => null
        };
        if (timeoutStep is null && stage is not (
            "Checking Linux privileges and guest agent" or
            "Checking Linux sudo privileges" or
            "Using verified sudo privileges from queue verification" or
            "Checking Linux source identity and power" or
            "Checking whether QEMU Guest Agent is installed" or
            "Checking APT/dpkg locks" or
            "Starting Linux GuestPrep (APT lock wait bounded to five minutes)" or
            "Staging mapped Linux network configuration" or
            "Staging verified offline QEMU Guest Agent bundle" or
            "Offline QEMU Guest Agent bundle staged" or
            "Starting Linux boot and network preparation" or
            "Verifying Linux preparation receipt"))
            return;

        MigrationQueueLog? progress = null;
        try
        {
            await _reservation.RequireReservationAsync(original.Id, attemptId,
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux, ct)
                .ConfigureAwait(false);
            var current = await _db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == original.Id, ct).ConfigureAwait(false);
            if (current is null ||
                current.Status != "AutomationNativeLinuxPreparationRunning" ||
                current.VmId != original.VmId ||
                current.Uuid != original.Uuid ||
                current.VmxPath != original.VmxPath)
                return;

            progress = new MigrationQueueLog
            {
                ItemId = original.Id, ServerName = original.Name,
                Utc = DateTime.UtcNow, Step = timeoutStep ?? DisplayProgressStep,
                Level = timeoutStep is null ? "Info" : "Warning", Message = stage
            };
            _db.Set<MigrationQueueLog>().Add(progress);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            _logger.Log(timeoutStep is null ? LogLevel.Debug : LogLevel.Warning,
                "Migration queue {QueueId}, VMID {Vmid}: Linux Guest Prep: {Stage}",
                original.Id, original.VmId, stage);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            _logger.LogWarning(error,
                "Linux queue {QueueId} display-only progress could not be saved.",
                original.Id);
        }
        finally
        {
            // A failed SaveChanges must not leave an Added display log that
            // is later persisted by an unrelated immutable evidence commit.
            if (progress is not null && _db.Entry(progress).State == EntityState.Added)
                _db.Entry(progress).State = EntityState.Detached;
        }
    }

    // Called only after the ORIGINAL vCenter PID poll reports a concrete
    // exit code. The process-start receipt and completion record are bound
    // to the same immutable intent. Unknown outcomes remain without an exit
    // receipt and MUST NOT trigger automatic replay.
    private async Task RecordOriginalProcessCompletionAsync(
        MigrationQueueItem original, PreparationIntent intent,
        long pid, DateTimeOffset issuedAt, int exitCode,
        DateTimeOffset observedAt, CancellationToken ct)
    {
        if (pid <= 0 || exitCode is < 0 or > 255 ||
            issuedAt < intent.ReservedAtUtc ||
            observedAt < issuedAt ||
            observedAt > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Original Linux GuestPrep exit observation is invalid.");
        await _reservation.RequireReservationAsync(original.Id, intent.AttemptId,
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux, ct)
            .ConfigureAwait(false);
        await using var tx = await _db.Database.BeginTransactionAsync(ct)
            .ConfigureAwait(false);
        var current = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == original.Id, ct).ConfigureAwait(false);
        if (current.Status != "AutomationNativeLinuxPreparationRunning" ||
            NativeQcow2LinuxAutomationHandoffService.Fingerprint(current) !=
                intent.QueueFingerprint)
            throw new InvalidOperationException(
                "Original Linux preparation queue changed before exit recording.");
        // Recheck the immutable original one-way intent INSIDE the same
        // transaction as the exit journal. A previously valid PID receipt
        // must not let a replaced/duplicated intent become a success.
        var intents = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == original.Id &&
                x.Step == PreparationIntentStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson }).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (intents.Count != 1 || intents[0].Level != "Info" ||
            !string.Equals(intents[0].DataJson, JsonSerializer.Serialize(intent),
                StringComparison.Ordinal))
            throw new InvalidDataException(
                "Original Linux GuestPrep intent changed before exit recording.");
        var expectedStart = new ProcessStartEvidence(
            intent.AttemptId, original.Id, intent.VmId,
            intent.VcenterVmId, intent.BiosUuid, intent.QueueFingerprint,
            pid, issuedAt, intent.ReservedAtUtc);
        var started = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == original.Id &&
                x.Step == ProcessStartedStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson }).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (started.Count != 1 || started[0].Level != "Info" ||
            !string.Equals(started[0].DataJson, JsonSerializer.Serialize(expectedStart),
                StringComparison.Ordinal))
            throw new InvalidDataException(
                "Original Linux GuestPrep process start receipt changed before exit recording.");
        if (await _db.Set<MigrationQueueLog>().AsNoTracking()
            .AnyAsync(x => x.ItemId == original.Id &&
                x.Step == ProcessCompletedStep, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "Original Linux GuestPrep process exit already recorded.");
        var completed = new ProcessCompletionEvidence(
            intent.AttemptId, original.Id, intent.VmId,
            intent.VcenterVmId, intent.BiosUuid, intent.QueueFingerprint,
            pid, issuedAt, exitCode, observedAt);
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = original.Id, ServerName = original.Name,
            Utc = DateTime.UtcNow, Step = ProcessCompletedStep, Level = "Info",
            Message = exitCode == 0
                ? "Original Linux GuestPrep process exited 0; guest receipt verification still required."
                : "Original Linux GuestPrep process exited nonzero; manual recovery required.",
            DataJson = JsonSerializer.Serialize(completed)
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    // Called only after vCenter returns the PID for the ORIGINAL mutating
    // GuestPrep process, before its exit poll. A failed journal write leaves
    // the prior intent in place and MUST NOT trigger another guest command.
    private async Task RecordOriginalProcessStartAsync(
        MigrationQueueItem original, PreparationIntent intent,
        long pid, DateTimeOffset issuedAt, CancellationToken ct)
    {
        if (pid <= 0 || issuedAt < intent.ReservedAtUtc ||
            issuedAt > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Original Linux GuestPrep PID or start time is invalid.");
        await _reservation.RequireReservationAsync(original.Id, intent.AttemptId,
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux, ct)
            .ConfigureAwait(false);
        await using var tx = await _db.Database.BeginTransactionAsync(ct)
            .ConfigureAwait(false);
        var current = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == original.Id, ct).ConfigureAwait(false);
        if (current.Status != "AutomationNativeLinuxPreparationRunning" ||
            NativeQcow2LinuxAutomationHandoffService.Fingerprint(current) !=
                intent.QueueFingerprint)
            throw new InvalidOperationException(
                "Original Linux preparation queue identity changed before PID recording.");
        var intents = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == original.Id &&
                x.Step == PreparationIntentStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => new { x.Level, x.DataJson }).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (intents.Count != 1 || intents[0].Level != "Info" ||
            !string.Equals(intents[0].DataJson, JsonSerializer.Serialize(intent),
                StringComparison.Ordinal))
            throw new InvalidDataException(
                "Original Linux GuestPrep intent changed before PID recording.");
        if (await _db.Set<MigrationQueueLog>().AsNoTracking()
            .AnyAsync(x => x.ItemId == original.Id &&
                x.Step == ProcessStartedStep, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "Original Linux GuestPrep process was already recorded; never launch it again.");
        var started = new ProcessStartEvidence(
            intent.AttemptId, original.Id, intent.VmId,
            intent.VcenterVmId, intent.BiosUuid, intent.QueueFingerprint,
            pid, issuedAt, intent.ReservedAtUtc);
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = original.Id, ServerName = original.Name,
            Utc = DateTime.UtcNow, Step = ProcessStartedStep, Level = "Info",
            Message = "Original Linux GuestPrep PID recorded; process completion remains unverified.",
            DataJson = JsonSerializer.Serialize(started)
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }
}
