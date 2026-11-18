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
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Dormant Linux native graceful-shutdown checkpoint. It MUST be invoked
/// only by the future SINGLE exclusive queue owner, never alongside the
/// existing automated Windows controller.
///
/// One-way state transition is committed BEFORE the vCenter Guest Operations
/// call that starts "systemctl --no-block poweroff". The source VMware VM
/// is never restarted and no cleanup or retry is attempted if an API reply
/// is lost, the guest takes too long, or logging fails.
/// </summary>
public sealed class NativeQcow2LinuxGracefulShutdownService
{
    public const string ShutdownStartingStatus = "AutomationNativeLinuxShutdownStarting";
    public const string ShutdownPausedStatus = "AutomationNativeLinuxShutdownPaused";
    public const string ShutdownStartedStep = "NativeLinuxShutdownStarted";
    internal const string ShutdownIntentStep = "NativeLinuxShutdownIntent";

    public sealed record StartEvidence(
        Guid AttemptId,
        int QueueId,
        int VmId,
        string ExactVcenterVmId,
        string SourceBiosUuid,
        string QueueFingerprint,
        long GuestProcessId,
        DateTimeOffset ProcessStartedAtUtc);

    internal sealed record IntentEvidence(
        Guid AttemptId, int QueueId, string QueueFingerprint,
        string ExactVcenterVmId, string SourceBiosUuid,
        DateTimeOffset ReservedAtUtc);

    private readonly DbContext _db;
    private readonly NativeQcow2LinuxAutomationHandoffService _handoff;
    private readonly ILogger<NativeQcow2LinuxGracefulShutdownService> _logger;

    public NativeQcow2LinuxGracefulShutdownService(
        MigrationStoreDbContext store,
        NativeQcow2LinuxAutomationHandoffService handoff,
        ILogger<NativeQcow2LinuxGracefulShutdownService> logger)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _handoff = handoff ?? throw new ArgumentNullException(nameof(handoff));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Guest operations require an authenticated vCenter HttpClient and
    /// verified root or sudo-capable guest credentials (passwordless or password-required).
    /// The callback is REQUIRED to recheck the final
    /// source VMX/snapshot chain, intended target VMID and OS/NIC inventory
    /// before any guest shutdown action; it MUST throw if unsafe.
    ///
    /// The session owner handles vCenter login/logout, never this service.
    /// The POWERED_OFF proof still comes from NativeVmwarePowerGuard inside
    /// the existing Linux handoff after a unique PID receipt is persisted.
    /// </summary>
    public async Task<StartEvidence> RequestShutdownAndReserveAsync(
        int queueId,
        Guid attemptId,
        HttpClient authenticatedVcenter,
        string exactVcenterVmId,
        string expectedSourceBiosUuid,
        string guestUsername,
        string guestPassword,
        TimeSpan shutdownTimeout,
        Func<CancellationToken, Task> assertPreShutdownSafe,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authenticatedVcenter);
        ArgumentNullException.ThrowIfNull(assertPreShutdownSafe);
        if (queueId <= 0 || attemptId == Guid.Empty ||
            string.IsNullOrWhiteSpace(exactVcenterVmId) ||
            exactVcenterVmId.Length > 128 ||
            System.Linq.Enumerable.Any(exactVcenterVmId, c =>
                !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
            !NativeLinuxGuestSudoPolicy.IsValidUsername(guestUsername) ||
            string.IsNullOrWhiteSpace(guestPassword) ||
            shutdownTimeout < TimeSpan.FromMinutes(2) ||
            shutdownTimeout > TimeSpan.FromMinutes(120))
            throw new InvalidDataException("A unique Linux shutdown attempt, verified root or sudo-capable credentials and bounded timeout are required.");
        var endpoint = authenticatedVcenter.BaseAddress;
        if (endpoint is null || endpoint.Scheme != Uri.UriSchemeHttps ||
            endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0 ||
            endpoint.Fragment.Length != 0 || !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !authenticatedVcenter.DefaultRequestHeaders.Contains("vmware-api-session-id"))
            throw new InvalidOperationException("A clean authenticated HTTPS vCenter session is required.");
        var biosUuid = NativeVmwarePowerGuard.NormalizeBiosUuid(
            expectedSourceBiosUuid);
        var vmPath = "/api/vcenter/vm/" + Uri.EscapeDataString(exactVcenterVmId);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(shutdownTimeout);
        using var wait = MigrationWaitProgress.Start(queueId, "Checking Linux shutdown readiness",
            shutdownTimeout, "Stops the shutdown attempt for review");
        var token = limit.Token;

        // This is an attestation of the EXACT prepared queue/attempt, not
        // merely a plausible legacy log message or a raw status string.
        var prep = await _handoff.RequirePreparedForShutdownAsync(
            queueId, attemptId, exactVcenterVmId,
            expectedSourceBiosUuid, token).ConfigureAwait(false);
        await RequireVmPowerAsync(authenticatedVcenter, vmPath,
            biosUuid, "POWERED_ON", token).ConfigureAwait(false);

        var q = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, token).ConfigureAwait(false);
        if (q.Status != "AutomationNativeLinuxPrepared" ||
            q.VmId != prep.Vmid || q.VmxPath != prep.VmxPath)
            throw new InvalidOperationException("Linux shutdown source queue identity changed.");

        // These guest operations are read-only. Choose passwordless sudo
        // first; if the existing account policy requires a password, use
        // the original authenticated account password via a transient
        // environment-to-stdin pipeline. Do not acquire the one-way
        // shutdown intent until required permissions have been confirmed.
        var credentials = new
        {
            type = "USERNAME_PASSWORD",
            user_name = guestUsername,
            password = guestPassword,
            interactive_session = false
        };
        var elevationMode = await NativeLinuxGuestSudoPolicy.DiscoverAsync(
            authenticatedVcenter, vmPath, guestUsername, guestPassword,
            credentials, token).ConfigureAwait(false);
        await NativeLinuxGuestSudoPolicy.RequireShutdownPermissionAsync(
            authenticatedVcenter, vmPath, guestUsername, guestPassword,
            credentials, elevationMode, token).ConfigureAwait(false);
        // Keep the original worker alive for the bounded read-only wait
        // and any operator pause. Cancellation of the migration still applies.
        limit.CancelAfter(Timeout.InfiniteTimeSpan);
        wait.Set("Waiting for the Linux shutdown inhibitor check", null);
        var inhibitorProbe = NativeLinuxGuestSudoPolicy.ShutdownInhibitorProbe(
            guestUsername, guestPassword, elevationMode);
        await WaitForShutdownInhibitorsAsync(
            q, attemptId, authenticatedVcenter, vmPath, credentials, inhibitorProbe, token)
            .ConfigureAwait(false);
        limit.CancelAfter(shutdownTimeout);
        wait.Set("Validating and issuing the Linux shutdown request", shutdownTimeout,
            "Stops the shutdown attempt for review");
        await assertPreShutdownSafe(token).ConfigureAwait(false);
        await RequireVmPowerAsync(authenticatedVcenter, vmPath,
            biosUuid, "POWERED_ON", token).ConfigureAwait(false);
        var shutdownCommand = NativeLinuxGuestSudoPolicy.ShutdownCommand(
            guestUsername, guestPassword, elevationMode);

        // A failed or interrupted call to Guest Operations MUST NOT result
        // in a second shutdown request. The claim and immutable intent
        // are committed in one database transaction before the VM is touched.
        var claimedAt = DateTimeOffset.UtcNow;
        await using (var tx = await _db.Database.BeginTransactionAsync(token)
            .ConfigureAwait(false))
        {
            // An operator may have reset Failed/ShutdownStarting to Prepared
            // after a lost Guest Operations response. A status alone must
            // NEVER permit a second irreversible poweroff request.
            bool previousShutdown = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(x => x.ItemId == q.Id &&
                    (x.Step == ShutdownIntentStep ||
                     x.Step == ShutdownStartedStep ||
                     x.Step == "NativeLinuxShutdown" ||
                     x.Step == "NativeLinuxShutdownFailed" ||
                     x.Step == "NativeLinuxHandoff"), token).ConfigureAwait(false);
            if (previousShutdown)
                throw new InvalidOperationException(
                    "Original Linux shutdown history exists; manual recovery required, never reissue poweroff.");
            // Re-read the original prepared source receipt in this same
            // transaction as the irreversible shutdown intent/status CAS.
            // An earlier source preflight may be stale after another DB
            // writer altered the original intent or PID proof.
            var committedPrep = await _handoff.RequirePreparedForShutdownAsync(
                queueId, attemptId, exactVcenterVmId,
                expectedSourceBiosUuid, token).ConfigureAwait(false);
            if (!string.Equals(JsonSerializer.Serialize(committedPrep),
                    JsonSerializer.Serialize(prep), StringComparison.Ordinal))
                throw new InvalidDataException(
                    "Original Linux source preparation proof changed before shutdown reservation.");
            int claimed = await _db.Set<MigrationQueueItem>()
                .Where(x => x.Id == q.Id &&
                    x.Status == "AutomationNativeLinuxPrepared" &&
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
                .ExecuteUpdateAsync(u => u.SetProperty(
                    x => x.Status, ShutdownStartingStatus), token)
                .ConfigureAwait(false);
            if (claimed != 1)
                throw new InvalidOperationException("Linux graceful shutdown already claimed or inventory changed.");
            Log(q, ShutdownIntentStep, "Info",
                "Final graceful shutdown exclusively reserved BEFORE guest execution. Do not reissue.",
                JsonSerializer.Serialize(new IntentEvidence(
                    attemptId, q.Id, prep.QueueFingerprint,
                    exactVcenterVmId, biosUuid, claimedAt)));
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            await tx.CommitAsync(token).ConfigureAwait(false);
        }

        try
        {
            // Guest Operations launches systemd graceful poweroff within the
            // guest; no ESXi reset, vCenter power-off, or hard power action.
            // A process PID is evidence of launch, NOT completion or poweroff.
            object spec = shutdownCommand.EnvironmentVariables is null
                ? new { path = shutdownCommand.Path, arguments = shutdownCommand.Arguments }
                : new { path = shutdownCommand.Path, arguments = shutdownCommand.Arguments,
                    environment_variables = shutdownCommand.EnvironmentVariables };
            using var content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    credentials,
                    // VMware start_minimized is Windows-only. The original
                    // shutdown intent is still journaled before this call.
                    spec
                }), Encoding.UTF8, "application/json");
            var issuedAt = DateTimeOffset.UtcNow;
            using var startRequest = new HttpRequestMessage(HttpMethod.Post,
                vmPath + "/guest/processes?action=create")
            {
                Content = content
            };
            using var start = await NativeVcenterGuestProcessHttp.SendCreateOnceAsync(
                authenticatedVcenter, startRequest, token).ConfigureAwait(false);
            start.EnsureSuccessStatusCode();
            using var json = await NativeQcow2LinuxGuestPreparationService
                .ReadBoundedVcenterJsonAsync(start, token).ConfigureAwait(false);
            if (json.RootElement.ValueKind != JsonValueKind.Number ||
                !json.RootElement.TryGetInt64(out var pid) || pid <= 0)
                throw new InvalidDataException(
                    "vCenter did not return a Linux graceful shutdown process PID.");

            var started = new StartEvidence(attemptId, q.Id, q.VmId!.Value,
                exactVcenterVmId, biosUuid, prep.QueueFingerprint,
                pid, issuedAt);
            Log(q, ShutdownStartedStep, "Info",
                "Guest Operations returned a unique Linux graceful shutdown PID; waiting for VMware POWERED_OFF.",
                JsonSerializer.Serialize(started));
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            _logger.LogDebug("Migration queue {QueueId}, VMID {Vmid}: Linux shutdown process started; waiting for VMware power-off.",
                q.Id, q.VmId);

            // The pre-shutdown and one-way VMware Guest Operations request
            // have completed. Keep their original intent/PID evidence and
            // stop the prelaunch timer. From here only read-only POWERED_OFF
            // polling may time out or be resumed; NEVER launch shutdown again.
            token.ThrowIfCancellationRequested();
            limit.CancelAfter(Timeout.InfiniteTimeSpan);
            var shutdownObservationStarted = Stopwatch.GetTimestamp();
            bool inspectShutdownExit = true;
            while (true)
            {
                string? pauseReason = null;
                string pauseStep = "NativeLinuxShutdownTimeoutPaused";
                using var powerWait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                powerWait.CancelAfter(shutdownTimeout);
                wait.Set("Waiting for VMware to confirm Linux is powered off", shutdownTimeout,
                    "Pauses this VM for Resume");
                try
                {
                    while (true)
                    {
                        powerWait.Token.ThrowIfCancellationRequested();
                        string power = await ReadVmPowerAsync(authenticatedVcenter,
                            vmPath, biosUuid, powerWait.Token).ConfigureAwait(false);
                        if (power == "POWERED_OFF") break;
                        if (power != "POWERED_ON")
                            throw new InvalidDataException(
                                "Linux VMware source entered an unexpected power state.");
                        if (inspectShutdownExit &&
                            Stopwatch.GetElapsedTime(shutdownObservationStarted) < TimeSpan.FromSeconds(45))
                        {
                            int? exit = await TryReadShutdownExitAsync(authenticatedVcenter,
                                vmPath, pid, credentials, powerWait.Token).ConfigureAwait(false);
                            if (exit.HasValue)
                            {
                                inspectShutdownExit = false;
                                if (exit.Value != 0)
                                {
                                    pauseStep = "NativeLinuxShutdownWaitingForOperator";
                                    pauseReason = $"The Linux shutdown command exited with code {exit.Value} while the source was on. Check the guest journal and systemd-inhibit --list, then shut down Linux gracefully before resuming.";
                                    break;
                                }
                            }
                        }
                        await Task.Delay(TimeSpan.FromSeconds(10), powerWait.Token)
                            .ConfigureAwait(false);
                    }
                    if (pauseReason is null) break;
                }
                catch (OperationCanceledException) when
                    (!ct.IsCancellationRequested && powerWait.IsCancellationRequested)
                {
                    pauseReason = "VMware shutdown not confirmed within the configured wait.";
                }
                wait.Set("Recording the VMware shutdown pause", null);
                // The original PID is already recorded. Resume can only
                // recheck vCenter, even if the guest command reported failure.
                await using (var pause = await _db.Database.BeginTransactionAsync(ct)
                    .ConfigureAwait(false))
                {
                    int moved = await _db.Set<MigrationQueueItem>()
                        .Where(x => x.Id == q.Id && x.Status == ShutdownStartingStatus &&
                            x.VmId == q.VmId && x.Uuid == q.Uuid &&
                            x.VmxPath == q.VmxPath && x.DisksJson == q.DisksJson &&
                            x.NicsJson == q.NicsJson)
                        .ExecuteUpdateAsync(u =>
                            u.SetProperty(x => x.Status, ShutdownPausedStatus), ct)
                        .ConfigureAwait(false);
                    if (moved != 1)
                        throw new InvalidOperationException(
                            "Original Linux shutdown owner changed before timeout pause.");
                    Log(q, pauseStep, "Warning", pauseReason + " Resume rechecks source power only.");
                    await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                    await pause.CommitAsync(ct).ConfigureAwait(false);
                    _logger.LogWarning("Migration queue {QueueId}, VMID {Vmid}: Linux shutdown paused at {Stage}.",
                        q.Id, q.VmId, pauseStep);
                }
                await NativeVerificationTimeoutPause.WaitAsync(queueId,
                    "VMware shutdown", attemptId, ct).ConfigureAwait(false);
                int continued = await _db.Set<MigrationQueueItem>()
                    .Where(x => x.Id == q.Id && x.Status == ShutdownPausedStatus &&
                        x.VmId == q.VmId && x.Uuid == q.Uuid &&
                        x.VmxPath == q.VmxPath && x.DisksJson == q.DisksJson &&
                        x.NicsJson == q.NicsJson)
                    .ExecuteUpdateAsync(u =>
                        u.SetProperty(x => x.Status, ShutdownStartingStatus), ct)
                    .ConfigureAwait(false);
                if (continued != 1 ||
                    !await _db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                        .AnyAsync(x => x.QueueItemId == queueId &&
                            x.Token == attemptId, ct).ConfigureAwait(false))
                    throw new InvalidOperationException(
                        "Original Linux shutdown pause or attempt ownership changed.");
                Log(q, "NativeLinuxShutdownTimeoutResumed", "Warning",
                    "Operator resumed read-only VMware power polling; " +
                    "original Linux Guest Operations shutdown was not reissued.");
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                _logger.LogInformation("Migration queue {QueueId}, VMID {Vmid}: resumed waiting for VMware power-off.",
                    q.Id, q.VmId);
            }

            // This handoff repeats VMware POWERED_OFF under an independent
            // vCenter session and commits Ready + its shutdown proof together.
            await _handoff.ReserveAfterVerifiedPowerOffAsync(
                queueId, attemptId, exactVcenterVmId,
                expectedSourceBiosUuid, token).ConfigureAwait(false);
            return started;
        }
        catch (Exception error)
        {
            _logger.LogError(error,
                "Linux graceful shutdown checkpoint failed; queue {QueueId} needs manual recovery.",
                queueId);
            try
            {
                int changed = await _db.Set<MigrationQueueItem>().Where(x =>
                        x.Id == q.Id &&
                        (x.Status == ShutdownStartingStatus || x.Status == ShutdownPausedStatus) &&
                        x.VmId == q.VmId && x.Uuid == q.Uuid &&
                        x.VmxPath == q.VmxPath &&
                        x.DisksJson == q.DisksJson && x.NicsJson == q.NicsJson &&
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
                    .ExecuteUpdateAsync(u =>
                        u.SetProperty(x => x.Status, "Failed"),
                        CancellationToken.None).ConfigureAwait(false);
                if (changed == 1)
                {
                    Log(q, "NativeLinuxShutdownFailed", "Error",
                        "Graceful shutdown failed (" + error.GetType().Name +
                        "); inspect VMware power and retained snapshots. Never auto-retry or power on source.");
                    await _db.SaveChangesAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception logError)
            {
                _logger.LogError(logError,
                    "Unable to preserve terminal graceful shutdown failure for {QueueId}", queueId);
            }
            throw;
        }
    }

    private async Task WaitForShutdownInhibitorsAsync(
        MigrationQueueItem queue, Guid attempt, HttpClient client, string vmPath,
        object credentials, NativeLinuxGuestSudoPolicy.GuestCommand probe, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var budget = TimeSpan.FromMinutes(2);
        using var wait = MigrationWaitProgress.Start(queue.Id, "Waiting for Linux shutdown inhibitors to clear",
            budget, "Pauses this VM for Resume");
        var waited = false;
        while (true)
        {
            int exit = await NativeLinuxGuestSudoPolicy.ExitCodeAsync(
                client, vmPath, credentials, probe, ct).ConfigureAwait(false);
            if (exit == 0) return;
            if (exit != 78)
                throw new InvalidOperationException("Linux shutdown inhibitor inspection failed before power-off.");

            if (!waited)
            {
                waited = true;
                Log(queue, "NativeLinuxShutdownInhibitorWaiting", "Info",
                    "Linux is blocking shutdown. Waiting for the inhibitor to clear; run systemd-inhibit --list on the source to see its owner and reason.");
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            var remaining = budget - Stopwatch.GetElapsedTime(started);
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining < TimeSpan.FromSeconds(10)
                    ? remaining : TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                continue;
            }

            Log(queue, "NativeLinuxShutdownInhibitorPaused", "Warning",
                "Linux shutdown is still blocked after the wait. Clear the blocker and select Resume to recheck it before the first shutdown request.");
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await NativeVerificationTimeoutPause.WaitAsync(queue.Id,
                NativeVerificationTimeoutPause.LinuxShutdownInhibitor, attempt, ct).ConfigureAwait(false);
            Log(queue, "NativeLinuxShutdownInhibitorResumed", "Warning",
                "Operator selected Resume. Rechecking the Linux shutdown inhibitor.");
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            started = Stopwatch.GetTimestamp();
            wait.Set("Waiting for Linux shutdown inhibitors to clear", budget, "Pauses this VM for Resume");
        }
    }

    private static async Task<int?> TryReadShutdownExitAsync(
        HttpClient client, string vmPath, long pid, object credentials, CancellationToken ct)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await NativeVcenterGuestProcessHttp.PostStatusAsync(
                client, vmPath + "/guest/processes/" + pid + "?action=get",
                credentials, probe.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var document = await NativeQcow2LinuxGuestPreparationService
                .ReadBoundedVcenterJsonAsync(response, probe.Token).ConfigureAwait(false);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("exit_code", out var code) &&
                code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out int exit)
                ? exit : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or IOException or JsonException)
        {
            // VMware Tools can exit during a successful shutdown. The VM
            // power-state proof remains authoritative when the PID disappears.
            return null;
        }
    }

    private static async Task RequireVmPowerAsync(
        HttpClient client, string path, string uuid,
        string expectedPower, CancellationToken ct)
    {
        if (await ReadVmPowerAsync(client, path, uuid, ct).ConfigureAwait(false)
            != expectedPower)
            throw new InvalidOperationException(
                "Exact Linux VMware source is not in the required power state.");
    }

    private static async Task<string> ReadVmPowerAsync(
        HttpClient client, string path, string expectedUuid,
        CancellationToken ct)
    {
        using var response = await client.GetAsync(path,
            HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = await NativeQcow2LinuxGuestPreparationService
            .ReadBoundedVcenterJsonAsync(response, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("identity", out var identity) ||
            identity.ValueKind != JsonValueKind.Object ||
            !identity.TryGetProperty("bios_uuid", out var bios) ||
            bios.ValueKind != JsonValueKind.String ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(bios.GetString()) != expectedUuid ||
            !root.TryGetProperty("power_state", out var power) ||
            power.ValueKind != JsonValueKind.String)
            throw new InvalidDataException(
                "Exact VMware source BIOS UUID or power identity changed during Linux shutdown.");
        return power.GetString()!;
    }

    private void Log(MigrationQueueItem q, string step,
        string level, string message, string? data = null)
    {
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = q.Id,
            ServerName = q.Name,
            Utc = DateTime.UtcNow,
            Step = step,
            Level = level,
            Message = message,
            DataJson = data
        });
    }
}
