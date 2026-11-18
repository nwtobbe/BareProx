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
/// DORMANT Windows-native GuestPrep/VMware-power checkpoint owner.
/// The active legacy worker is NOT connected to this service. A future
/// single exclusive dispatcher must first reserve NativeWindows and stage
/// the existing GuestPrep assets/MAC map without invoking the legacy
/// post-shutdown importer.
/// </summary>
public sealed class NativeQcow2WindowsNativeCheckpointService
{
    private const string Preparing = "AutomationNativeWindowsPreparing";
    private const string PreparationRunning = "AutomationNativeWindowsPrepRunning";
    private const string Prepared = "AutomationNativeWindowsPrepared";
    private const string ShutdownStarting = "AutomationNativeWindowsShutdownStarting";
    private const string ShutdownPaused = "AutomationNativeWindowsShutdownPaused";
    private const string Ready = "AutomationNativeReady";
    private const string PreparationStep = "NativeWindowsPreparation";
    private const string ShutdownStep = "NativeWindowsShutdown";
    public const string ShutdownIntentStep = "NativeWindowsShutdownIntent";

    public sealed record PreparationEvidence(
        Guid AttemptId, int QueueId, int VmId,
        string VcenterVmId, string BiosUuid, string QueueSha256,
        IReadOnlyList<string> ExpectedMacAddresses, long GuestProcessId,
        DateTimeOffset StartedAtUtc, DateTimeOffset CompletedAtUtc)
    {
        public IReadOnlyList<string>? DhcpIpv4SourceMacs { get; init; }
    }

    public sealed record ShutdownEvidence(
        Guid AttemptId, int QueueId, int VmId,
        string VcenterVmId, string BiosUuid, string QueueSha256,
        long GuestProcessId, DateTimeOffset StartedAtUtc,
        DateTimeOffset PoweredOffVerifiedAtUtc);

    public sealed record ShutdownIntentEvidence(
        Guid AttemptId, int QueueId, int VmId,
        string VcenterVmId, string BiosUuid, string QueueSha256,
        DateTimeOffset IntentCommittedAtUtc);

    private readonly DbContext _db;
    private readonly NativeQcow2ExclusiveQueueReservationService _reservation;
    private readonly NativeQcow2WindowsGuestPrepProcessService _guest;
    private readonly NativeQcow2WindowsGuestStagingService _staging;
    private readonly NativeVmwarePowerGuard _power;
    private readonly ILogger<NativeQcow2WindowsNativeCheckpointService> _log;

    public NativeQcow2WindowsNativeCheckpointService(
        MigrationStoreDbContext store,
        NativeQcow2ExclusiveQueueReservationService reservation,
        NativeQcow2WindowsGuestPrepProcessService guest,
        NativeQcow2WindowsGuestStagingService staging,
        NativeVmwarePowerGuard power,
        ILogger<NativeQcow2WindowsNativeCheckpointService> log)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _reservation = reservation ?? throw new ArgumentNullException(nameof(reservation));
        _guest = guest ?? throw new ArgumentNullException(nameof(guest));
        _staging = staging ?? throw new ArgumentNullException(nameof(staging));
        _power = power ?? throw new ArgumentNullException(nameof(power));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Exactly one initial GuestPrep process is launched via vCenter Guest
    /// Operations. Success requires PID-bound exit 0, unchanged VMware
    /// powered-on identity and durable route-bound evidence. Failed
    /// preparation becomes terminal; never automatically retry.
    /// </summary>
    public async Task<PreparationEvidence> PrepareAsync(
        int queueId, Guid attemptId, HttpClient authenticatedVcenter,
        NativeQcow2WindowsGuestPrepProcessService.Request guestRequest,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expectedNics,
        HttpClientHandler signedTransferHandler, CancellationToken ct,
        bool allowUntrustedCertificate = false)
    {
        ArgumentNullException.ThrowIfNull(guestRequest);
        // Validate the exact saved TLS choice BEFORE the original one-way
        // GuestPrep process. Never fail only after guest mutation.
        NativeWindowsSignedGuestTransferPolicy.Require(
            signedTransferHandler, allowUntrustedCertificate);
        var claim = await RequireNativeRouteAsync(queueId, attemptId, ct).ConfigureAwait(false);
        var queue = await ReadQueueAsync(queueId, ct).ConfigureAwait(false);
        RequireQueue(queue, claim, Preparing, guestRequest);
        var macs = RequireNics(queue, expectedNics);
        // Staging evidence must belong to this exact route/VM/disk/NIC
        // inventory, and the manifest must equal the guest request.
        await _staging.RequireStagedAsync(queueId, attemptId, guestRequest, ct)
            .ConfigureAwait(false);

        if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queueId &&
                    (x.Step == PreparationStep || x.Step == ShutdownStep ||
                     x.Step == NativeWindowsGuestPrepOutputReader.LogStep),
                ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "A previous Windows native preparation attempt already exists; no automatic retry.");

        // Claim the guest-modifying phase BEFORE starting GuestPrep.
        // A second caller can no longer launch a concurrent initial process.
        bool ownsPreparation = false;
        try
        {
            if (await MoveAsync(queue, Preparing, PreparationRunning, ct)
                    .ConfigureAwait(false) != 1)
                throw new InvalidOperationException(
                    "Windows preparation already claimed or queue inventory changed.");
            ownsPreparation = true;
            bool installsAgent = guestRequest.SelectedOperations is null || guestRequest.SelectedOperations.Contains(
                nameof(BareProx.Services.Migration.Planning.GuestPrepOperation.InstallGuestAgentAndDrivers), StringComparer.Ordinal);
            WriteLog(queue, "NativeWindowsGuestPrepRunning", "Info", installsAgent
                ? "Preparing selected Windows steps, including VirtIO drivers and QEMU guest agent."
                : "Applying selected Windows preparation steps.");
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            _log.LogInformation("Migration queue {QueueId}, VMID {Vmid}: starting Windows Guest Prep.", queue.Id, queue.VmId);
            string? lastProgress = null;
            DateTimeOffset nextProgress = DateTimeOffset.MinValue;
            var result = await _guest.PrepareAsync(authenticatedVcenter,
                guestRequest, ct, async (pid, started, token) =>
                {
                    if (DateTimeOffset.UtcNow < nextProgress) return;
                    nextProgress = DateTimeOffset.UtcNow.AddSeconds(10);
                    var progress = await NativeWindowsGuestPrepProgressReader.TryReadAsync(
                        authenticatedVcenter, signedTransferHandler, guestRequest, pid, started,
                        allowUntrustedCertificate, token).ConfigureAwait(false);
                    if (progress is null || progress.Stage == lastProgress) return;
                    var row = _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                    {
                        ItemId = queue.Id, ServerName = queue.Name, Utc = DateTime.UtcNow,
                        Step = "NativeWindowsGuestPrepProgress", Level = "Info", Message = progress.Label,
                        DataJson = JsonSerializer.Serialize(new { Attempt = attemptId, ProcessId = pid,
                            progress.Stage, progress.UpdatedUtc, Provenance = "DisplayOnlyGuestReported" })
                    });
                    try
                    {
                        await _db.SaveChangesAsync(token).ConfigureAwait(false);
                        lastProgress = progress.Stage;
                        _log.LogDebug("Migration queue {QueueId}, VMID {Vmid}: Windows Guest Prep: {Stage}.",
                            queue.Id, queue.VmId, progress.Label);
                    }
                    catch (Exception e) when (e is DbUpdateException or Microsoft.Data.Sqlite.SqliteException)
                    {
                        // Only this optional display row may be discarded.
                        // Mandatory preparation/ownership receipts stay strict.
                        row.State = EntityState.Detached;
                    }
                }).ConfigureAwait(false);
            var output = await NativeWindowsGuestPrepOutputReader.ReadInitialAsync(authenticatedVcenter,
                signedTransferHandler, guestRequest, result, ct,
                allowUntrustedCertificate).ConfigureAwait(false);
            var reported = string.Join(", ", output.Stages.Select(stage => stage.Name +
                (stage.Success ? "=passed" : "=failed")));
            WriteLog(queue, NativeWindowsGuestPrepOutputReader.LogStep, output.Success ? "Info" : "Error",
                "GuestPrep reported: " + (reported.Length == 0 ? "no completed stages" : reported) +
                ". Source captures/first-boot registration do not mean destination operations completed.",
                JsonSerializer.Serialize(new NativeWindowsGuestPrepOutputReader.StoredOutput(
                    1, queueId, attemptId, result.VcenterVmId, result.BiosUuid,
                    result.GuestProcessId, result.ExitCode, result.ProcessStartedAtUtc, result.ProcessCompletedAtUtc,
                    claim.QueueSha256, output)));
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            // ReadInitialAsync has already checked that the signed guest JSON
            // Success flag agrees with the original vCenter process exit code.
            // A valid failure report is NOT a missing receipt: identify the
            // failed stage so an operator can inspect the source guest without
            // ever admitting an unsafe shutdown/cutover or auto-retrying.
            if (result.ExitCode != 0 || !output.Success)
            {
                var failedStage = output.Stages.FirstOrDefault(stage => !stage.Success || stage.ExitCode != 0);
                var location = failedStage is not null
                    ? " at " + failedStage.Name + " (stage exit " + failedStage.ExitCode + ")"
                    : output.Stages.Length == 0
                        ? " before any reported stage"
                        : " after " + output.Stages[^1].Name;
                throw new InvalidDataException(
                    "Windows initial GuestPrep failed" + location +
                    " (VMware guest process exit " + result.ExitCode + "). " +
                    "Inspect C:\\ProgramData\\BareProx\\Staging\\autoprep-result.json " +
                    "and the corresponding autoprep stage result on the source VM. " +
                    "Source shutdown and disk cutover were not authorized; no automatic retry.");
            }
            if (result.GuestProcessId <= 0 ||
                result.VcenterVmId != guestRequest.ExactVcenterVmId ||
                result.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid) ||
                result.ProcessCompletedAtUtc < result.ProcessStartedAtUtc)
                throw new InvalidDataException(
                    "Windows initial GuestPrep process identity/timing receipt is incomplete; " +
                    "source shutdown and disk cutover were not authorized.");

            var receipt = new PreparationEvidence(attemptId, queue.Id,
                queue.VmId!.Value, result.VcenterVmId, result.BiosUuid,
                claim.QueueSha256, macs, result.GuestProcessId,
                result.ProcessStartedAtUtc, result.ProcessCompletedAtUtc)
            {
                DhcpIpv4SourceMacs = output.SourceCaptures
                    ?.SingleOrDefault(capture => capture.Name == "network")?.DhcpIpv4SourceMacs
            };

            await using var transaction = await _db.Database
                .BeginTransactionAsync(ct).ConfigureAwait(false);
            if (await MoveAsync(queue, PreparationRunning, Prepared, ct).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("Windows preparation queue reservation changed.");
            WriteLog(queue, PreparationStep, "Info",
                "Windows preparation process finished: driver installation, guest agent, network capture and first-boot preparation requested; validating pre-shutdown safety checks.",
                JsonSerializer.Serialize(receipt));
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            _log.LogInformation("Migration queue {QueueId}, VMID {Vmid}: Windows Guest Prep finished.", queue.Id, queue.VmId);
            return receipt;
        }
        catch (Exception error)
        {
            // Never fail a phase that another worker successfully claimed.
            if (ownsPreparation)
                await RecordTerminalFailureAsync(queue, PreparationRunning,
                    "initial-guestprep", error).ConfigureAwait(false);
            throw;
        }
    }


    /// <summary>
    /// Separately attest the VirtIO SCSI boot-critical driver binding after
    /// the original full-bundle preparation. No mutation or retry occurs.
    /// A successful GuestPrep bundle exit alone is not this evidence.
    /// </summary>
    public async Task<NativeQcow2WindowsGuestPrepProcessService.VirtioScsiVerificationReceipt>
        VerifyPreparedVirtioScsiAsync(
            int queueId, Guid attemptId, HttpClient authenticatedVcenter,
            NativeQcow2WindowsGuestPrepProcessService.Request guestRequest,
            CancellationToken ct)
    {
        var claim = await RequireNativeRouteAsync(queueId, attemptId, ct)
            .ConfigureAwait(false);
        var queue = await ReadQueueAsync(queueId, ct).ConfigureAwait(false);
        RequireQueue(queue, claim, Prepared, guestRequest);
        _ = await RequirePreparedAsync(queue, claim, ct).ConfigureAwait(false);
        await _staging.RequireStagedAsync(queueId, attemptId, guestRequest, ct)
            .ConfigureAwait(false);
        return await _guest.VerifyVirtioScsiAsync(
            authenticatedVcenter, guestRequest, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The caller supplies a mandatory independent pre-shutdown safety
    /// check: revalidate unchanged VMware snapshots/VMX, vCenter identity,
    /// destination VMID and staged source hardware/NIC inventory.
    /// Status is moved to a non-retryable state BEFORE a shutdown process
    /// can possibly be launched. A timeout requires manual recovery.
    /// </summary>
    public async Task<ShutdownEvidence> BeginShutdownAndReserveAsync(
        int queueId, Guid attemptId, HttpClient authenticatedVcenter,
        NativeQcow2WindowsGuestPrepProcessService.Request guestRequest,
        Func<CancellationToken, Task> assertPreShutdownSafe,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guestRequest);
        ArgumentNullException.ThrowIfNull(assertPreShutdownSafe);
        var claim = await RequireNativeRouteAsync(queueId, attemptId, ct).ConfigureAwait(false);
        var queue = await ReadQueueAsync(queueId, ct).ConfigureAwait(false);
        RequireQueue(queue, claim, Prepared, guestRequest);
        var prepared = await RequirePreparedAsync(queue, claim, ct).ConfigureAwait(false);
        await _staging.RequireStagedAsync(queueId, attemptId, guestRequest, ct)
            .ConfigureAwait(false);

        await assertPreShutdownSafe(ct).ConfigureAwait(false);

        // Prior to any potentially destructive GuestPrep invocation,
        // reserve a one-way state. Even a lost vCenter response cannot
        // cause a second process to start automatically.
        var intent = new ShutdownIntentEvidence(
            attemptId, queue.Id, queue.VmId!.Value,
            guestRequest.ExactVcenterVmId,
            NativeVmwarePowerGuard.NormalizeBiosUuid(
                guestRequest.ExpectedSourceBiosUuid),
            claim.QueueSha256, DateTimeOffset.UtcNow);
        await using (var tx = await _db.Database.BeginTransactionAsync(ct)
            .ConfigureAwait(false))
        {
            if (await MoveAsync(queue, Prepared, ShutdownStarting, ct)
                    .ConfigureAwait(false) != 1)
                throw new InvalidOperationException(
                    "Final GuestPrep was already started or queue identity changed.");
            WriteLog(queue, ShutdownIntentStep, "Info",
                "Exclusive one-way native Windows shutdown intent recorded BEFORE starting VMware GuestPrep. Do not retry.",
                JsonSerializer.Serialize(intent));
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            var started = await _guest.StartFinalShutdownAsync(
                authenticatedVcenter, guestRequest, ct).ConfigureAwait(false);
            if (started.GuestProcessId <= 0 ||
                started.VcenterVmId != prepared.VcenterVmId ||
                started.BiosUuid != prepared.BiosUuid ||
                started.ProcessStartedAtUtc < prepared.CompletedAtUtc)
                throw new InvalidDataException("Final GuestPrep start is not bound to initial preparation.");

            // UI-only milestone: a PID was returned for this exact final
            // shutdown invocation. It does NOT prove VMware is powered off.
            // Logging must not fail or replay a one-way GuestPrep/shutdown.
            MigrationQueueLog? shutdownProgress = null;
            try
            {
                shutdownProgress = new MigrationQueueLog
                {
                    ItemId = queue.Id, ServerName = queue.Name,
                    Utc = DateTime.UtcNow, Step = "NativeWindowsShutdownStarted",
                    Level = "Info",
                    Message = "Original Windows final GuestPrep/shutdown process started; waiting for VMware POWERED_OFF."
                };
                _db.Set<MigrationQueueLog>().Add(shutdownProgress);
                using var progressBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                progressBudget.CancelAfter(TimeSpan.FromSeconds(10));
                await _db.SaveChangesAsync(progressBudget.Token).ConfigureAwait(false);
                _log.LogDebug("Migration queue {QueueId}, VMID {Vmid}: Windows shutdown process started; waiting for VMware power-off.",
                    queue.Id, queue.VmId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception progressError)
            {
                _log.LogWarning(progressError,
                    "Windows shutdown PID was observed for queue {QueueId}, but display-only progress could not be saved.",
                    queueId);
            }
            finally
            {
                // An unsuccessful UI log must never be written by a later
                // irreversible shutdown/status transaction.
                if (shutdownProgress is not null &&
                    _db.Entry(shutdownProgress).State == EntityState.Added)
                    _db.Entry(shutdownProgress).State = EntityState.Detached;
            }

            // The guest may remove VMware Tools before exit status can be
            // read. We do NOT accept process start as shutdown success.
            // A POWERED_ON timeout is a *reversible wait checkpoint*, not
            // permission to retry the one-way final Windows GuestPrep process.
            // Keep the original native worker, cutover slot and attempt alive.
            while (true)
            {
                try
                {
                    await _guest.WaitForSourcePowerOffAsync(authenticatedVcenter,
                        guestRequest, ct).ConfigureAwait(false);
                    break;
                }
                catch (TimeoutException) when (!ct.IsCancellationRequested)
                {
                    await using (var pause = await _db.Database.BeginTransactionAsync(ct)
                        .ConfigureAwait(false))
                    {
                        if (await MoveAsync(queue, ShutdownStarting, ShutdownPaused, ct)
                                .ConfigureAwait(false) != 1)
                            throw new InvalidOperationException(
                                "Original Windows shutdown owner changed before timeout pause.");
                        WriteLog(queue, "NativeWindowsShutdownTimeoutPaused", "Warning",
                            "VMware source shutdown was not confirmed within the configured wait. " +
                            "VM paused; use Resume on this original running worker to recheck power. " +
                            "Final GuestPrep/shutdown is NEVER reissued.");
                        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                        await pause.CommitAsync(ct).ConfigureAwait(false);
                        _log.LogWarning("Migration queue {QueueId}, VMID {Vmid}: paused waiting for Windows shutdown confirmation.",
                            queue.Id, queue.VmId);
                    }

                    // Only the original, live worker may leave this gate.
                    await NativeVerificationTimeoutPause.WaitAsync(queueId,
                        "VMware shutdown", attemptId, ct).ConfigureAwait(false);
                    await RequireNativeRouteAsync(queueId, attemptId, ct).ConfigureAwait(false);
                    if (await MoveAsync(queue, ShutdownPaused, ShutdownStarting, ct)
                            .ConfigureAwait(false) != 1)
                        throw new InvalidOperationException(
                            "Original Windows shutdown pause or queue ownership changed.");
                    WriteLog(queue, "NativeWindowsShutdownTimeoutResumed", "Warning",
                        "Operator resumed read-only VMware POWERED_OFF polling; " +
                        "no GuestPrep or shutdown process was reissued.");
                    await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                    _log.LogInformation("Migration queue {QueueId}, VMID {Vmid}: resumed waiting for VMware power-off.",
                        queue.Id, queue.VmId);
                }
            }
            await _power.AssertPoweredOffAsync(guestRequest.ExactVcenterVmId,
                guestRequest.ExpectedSourceBiosUuid, ct).ConfigureAwait(false);

            var receipt = new ShutdownEvidence(attemptId, queue.Id,
                queue.VmId!.Value, started.VcenterVmId, started.BiosUuid,
                claim.QueueSha256, started.GuestProcessId,
                started.ProcessStartedAtUtc, DateTimeOffset.UtcNow);

            await using var transaction = await _db.Database
                .BeginTransactionAsync(ct).ConfigureAwait(false);
            if (await MoveAsync(queue, ShutdownStarting, Ready, ct)
                    .ConfigureAwait(false) != 1)
                throw new InvalidOperationException("Native Windows shutdown queue identity changed.");
            WriteLog(queue, ShutdownStep, "Info",
                "Final Windows GuestPrep launched once and exact VMware source independently confirmed POWERED_OFF.",
                JsonSerializer.Serialize(receipt));
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            _log.LogInformation("Migration queue {QueueId}, VMID {Vmid}: VMware confirmed the Windows source is powered off.",
                queue.Id, queue.VmId);
            return receipt;
        }
        catch (Exception error)
        {
            await RecordTerminalFailureAsync(queue, ShutdownStarting,
                "final-guestprep-shutdown", error).ConfigureAwait(false);
            // A real operator stop/fault can also interrupt an already
            // paused owner. Timeout alone never reaches this catch path.
            await RecordTerminalFailureAsync(queue, ShutdownPaused,
                "final-guestprep-shutdown", error).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Read-only proof used by the Windows ONTAP cutover handoff. A
    /// historical legacy GuestPrep message, a bare queue status, or a
    /// powered-off VM alone cannot authorize native conversion.
    /// </summary>
    public async Task<ShutdownEvidence> RequireReadyForCutoverAsync(
        int queueId, Guid attemptId, string exactVcenterVmId,
        string expectedBiosUuid, CancellationToken ct)
    {
        var claim = await RequireNativeRouteAsync(queueId, attemptId, ct)
            .ConfigureAwait(false);
        var queue = await ReadQueueAsync(queueId, ct).ConfigureAwait(false);
        if (queue.Status != Ready || queue.VmId != claim.Vmid ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid) !=
                NativeVmwarePowerGuard.NormalizeBiosUuid(expectedBiosUuid))
            throw new InvalidOperationException("Native Windows source or reserved queue state changed.");

        var prepared = await RequirePreparedAsync(queue, claim, ct).ConfigureAwait(false);
        var intent = await ReadOneAsync<ShutdownIntentEvidence>(
            queueId, ShutdownIntentStep, ct).ConfigureAwait(false);
        var finished = await ReadOneAsync<ShutdownEvidence>(
            queueId, ShutdownStep, ct).ConfigureAwait(false);
        if (intent.AttemptId != attemptId ||
            intent.QueueId != queue.Id ||
            intent.VmId != claim.Vmid ||
            intent.VcenterVmId != exactVcenterVmId ||
            intent.BiosUuid != prepared.BiosUuid ||
            intent.QueueSha256 != claim.QueueSha256 ||
            intent.IntentCommittedAtUtc < prepared.CompletedAtUtc ||
            intent.IntentCommittedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
            finished.StartedAtUtc < intent.IntentCommittedAtUtc ||
            finished.AttemptId != attemptId || finished.QueueId != queue.Id ||
            finished.VmId != queue.VmId || finished.VcenterVmId != exactVcenterVmId ||
            finished.VcenterVmId != prepared.VcenterVmId ||
            finished.BiosUuid != prepared.BiosUuid ||
            finished.QueueSha256 != claim.QueueSha256 ||
            finished.GuestProcessId <= 0 ||
            finished.StartedAtUtc < prepared.CompletedAtUtc ||
            finished.PoweredOffVerifiedAtUtc < finished.StartedAtUtc ||
            finished.PoweredOffVerifiedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException("Native Windows power-off proof is not from this attempt.");

        return finished;
    }

    private async Task<NativeQcow2ExclusiveQueueReservationService.Reservation>
        RequireNativeRouteAsync(int queueId, Guid attemptId, CancellationToken ct) =>
        await _reservation.RequireReservationAsync(queueId, attemptId,
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows, ct)
            .ConfigureAwait(false);

    private async Task<MigrationQueueItem> ReadQueueAsync(int queueId, CancellationToken ct) =>
        await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);

    private static void RequireQueue(
        MigrationQueueItem queue,
        NativeQcow2ExclusiveQueueReservationService.Reservation claim,
        string expectedStatus,
        NativeQcow2WindowsGuestPrepProcessService.Request request)
    {
        if (queue.Status != expectedStatus || queue.Id != claim.QueueId ||
            queue.VmId is not >= 100 || queue.VmId != claim.Vmid ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid) !=
                NativeVmwarePowerGuard.NormalizeBiosUuid(request.ExpectedSourceBiosUuid) ||
            string.IsNullOrWhiteSpace(queue.VmxPath) ||
            string.IsNullOrWhiteSpace(queue.GuestUsername) ||
            string.IsNullOrWhiteSpace(queue.EncryptedGuestPassword) ||
            !string.Equals(queue.GuestUsername, request.GuestUsername, StringComparison.Ordinal))
            throw new InvalidOperationException("Windows GuestPrep is not bound to the reserved VM and guest credentials.");
    }

    private static string[] RequireNics(MigrationQueueItem queue,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> nics)
    {
        // Reuse the same canonical queued MAC identity comparison as the
        // isolated Linux route. Actual Windows MAC table staging must be
        // performed by the future exclusive native staging owner.
        return NativeQcow2LinuxAutomationHandoffService.RequireMatchingNics(
            queue.NicsJson, nics);
    }

    private async Task<PreparationEvidence> RequirePreparedAsync(
        MigrationQueueItem queue,
        NativeQcow2ExclusiveQueueReservationService.Reservation claim,
        CancellationToken ct)
    {
        var receipt = await ReadOneAsync<PreparationEvidence>(
            queue.Id, PreparationStep, ct).ConfigureAwait(false);
        if (receipt.AttemptId != claim.AttemptId ||
            receipt.QueueId != queue.Id || receipt.VmId != queue.VmId ||
            receipt.QueueSha256 != claim.QueueSha256 ||
            receipt.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid) ||
            receipt.GuestProcessId <= 0 ||
            receipt.ExpectedMacAddresses is null ||
            receipt.ExpectedMacAddresses.Count == 0 ||
            receipt.StartedAtUtc == default ||
            receipt.CompletedAtUtc < receipt.StartedAtUtc ||
            receipt.CompletedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException("Windows preparation receipt cannot authorize cutover.");
        return receipt;
    }

    private async Task<T> ReadOneAsync<T>(
        int queueId, string step, CancellationToken ct) where T : class
    {
        var evidence = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == step)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => x.DataJson).Take(2).ToListAsync(ct)
            .ConfigureAwait(false);
        if (evidence.Count != 1 || string.IsNullOrWhiteSpace(evidence[0]))
            throw new InvalidDataException("Exactly one " + step + " receipt is required.");
        try
        {
            return JsonSerializer.Deserialize<T>(evidence[0]!) ??
                throw new InvalidDataException("Native Windows receipt is absent.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Native Windows receipt is malformed.", ex);
        }
    }

    private async Task<int> MoveAsync(
        MigrationQueueItem q, string current, string next,
        CancellationToken ct) =>
        await _db.Set<MigrationQueueItem>()
            .Where(x => x.Id == q.Id && x.Status == current &&
                x.VmId == q.VmId && x.Uuid == q.Uuid &&
                x.VmxPath == q.VmxPath &&
                x.DisksJson == q.DisksJson && x.NicsJson == q.NicsJson)
            .ExecuteUpdateAsync(up => up.SetProperty(x => x.Status, next), ct)
            .ConfigureAwait(false);

    private async Task RecordTerminalFailureAsync(
        MigrationQueueItem q, string expectedState,
        string phase, Exception error)
    {
        try
        {
            int changed = await MoveAsync(q, expectedState,
                "Failed", CancellationToken.None).ConfigureAwait(false);
            if (changed == 1)
            {
                WriteLog(q, phase, "Error",
                    "Native Windows " + phase + " failed (" +
                    error.GetType().Name +
                    "). Manual recovery required; never re-run GuestPrep or power on VMware.");
                await _db.SaveChangesAsync(CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception persistenceError)
        {
            _log.LogError(persistenceError,
                "Cannot record terminal Windows GuestPrep failure for queue {QueueId}",
                q.Id);
        }
    }

    private void WriteLog(MigrationQueueItem queue, string step,
        string level, string message, string? data = null) =>
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queue.Id, ServerName = queue.Name, Utc = DateTime.UtcNow,
            Step = step, Level = level, Message = message, DataJson = data
        });
}
