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
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Explicitly invoked, pre-shutdown preparation of an already powered-on Linux
/// VMware guest through authenticated vCenter Guest Operations. This is NOT
/// connected to the legacy queue or to the native cutover selector.
///
/// The preparation runs INSIDE the existing guest (no ESXi/ONTAP/Proxmox agent),
/// adds VirtIO drivers to the current kernel's initramfs and enables an already
/// installed QEMU guest agent. It never powers off the VM, removes VMware Tools,
/// modifies the bootloader or live guest IP/network settings.
/// Predictably named ens/enp/eno NICs are mapped by MAC for the next boot.
/// Unsupported distributions, unstable root references, missing QGA, mismatched
/// MAC addresses and unavailable initramfs tools fail closed.
///
/// This is a preparation building block, NOT evidence of a verified migrated
/// Linux guest. The native post-boot and network proof are still mandatory.
/// </summary>
public sealed class NativeQcow2LinuxGuestPreparationService
{
    private const string ReceiptDirectory = "/var/lib/bareprox/native-linux";

    public sealed record ExpectedNic(string MacAddress);

    public sealed record Request(
        string ExactVcenterVmId,
        string ExpectedSourceBiosUuid,
        string GuestUsername,
        string GuestPassword,
        IReadOnlyList<ExpectedNic> ExpectedDestinationNics,
        TimeSpan PreparationTimeout,
        IReadOnlyList<ExpectedNic>? ExpectedSourceNics = null,
        string? TrustedWebRootPath = null,
        string? VerifiedLinuxRelease = null,
        HttpClientHandler? SignedTransferHandler = null,
        bool AllowUntrustedCertificate = false,
        int QueueItemId = 0,
        Guid ReservedAttemptId = default, string? ResolvedLinuxBundle = null)
    {
        // Internal: only the workflow may supply independently reused evidence.
        internal NativeLinuxGuestSudoPolicy.ElevationMode? KnownElevationMode { get; init; }
    }

    internal sealed class ReusedElevationRejectedException() : InvalidOperationException(
        "Linux sudo no longer grants root to the queued account. Verify credentials again.") { }

    public sealed record Receipt(
        string ExactVcenterVmId,
        string SourceBiosUuid,
        string GuestReceiptPath,
        IReadOnlyList<string> PreservedMacAddresses,
        DateTimeOffset CompletedAtUtc,
        long OriginalGuestProcessId = 0,
        DateTimeOffset OriginalGuestProcessIssuedAtUtc = default,
        int OriginalGuestProcessExitCode = -1,
        DateTimeOffset OriginalGuestProcessExitObservedAtUtc = default);

    /// <summary>
    /// Requires a vCenter HttpClient that is already HTTPS-authenticated and
    /// contains the vmware-api-session-id header. The caller retains ownership
    /// of the session, credentials, source power management and queue state.
    /// Run this BEFORE the final VMware power-off and immutable ONTAP snapshot.
    /// </summary>
    public async Task<Receipt> PrepareAsync(
        HttpClient authenticatedVcenter,
        Request request,
        CancellationToken ct,
        Func<long, DateTimeOffset, CancellationToken, Task>? recordOriginalProcessStart = null,
        Func<long, DateTimeOffset, int, DateTimeOffset, CancellationToken, Task>?
            recordOriginalProcessCompletion = null,
        Func<string, CancellationToken, Task>? reportPreparationStage = null)
    {
        ArgumentNullException.ThrowIfNull(authenticatedVcenter);
        ArgumentNullException.ThrowIfNull(request);
        if (recordOriginalProcessStart is null ||
            recordOriginalProcessCompletion is null)
            throw new InvalidOperationException(
                "Linux guest preparation requires original one-way PID and exit journals before mutation.");
        var endpoint = authenticatedVcenter.BaseAddress;
        if (endpoint is null || endpoint.Scheme != Uri.UriSchemeHttps ||
            endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0 ||
            endpoint.Fragment.Length != 0 || !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !authenticatedVcenter.DefaultRequestHeaders.Contains("vmware-api-session-id"))
            throw new InvalidOperationException(
                "Linux guest preparation requires an already authenticated HTTPS vCenter session.");

        // Match the original coordinator and one-way shutdown's canonical
        // vCenter VM ID rules even if this service is invoked directly.
        // Do not let a different URI spelling become a separate source.
        if (string.IsNullOrWhiteSpace(request.ExactVcenterVmId) ||
            request.ExactVcenterVmId.Length > 128 ||
            request.ExactVcenterVmId.Any(c =>
                !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
            !NativeLinuxGuestSudoPolicy.IsValidUsername(request.GuestUsername) ||
            string.IsNullOrEmpty(request.GuestPassword) ||
            request.PreparationTimeout < TimeSpan.FromMinutes(2) ||
            request.PreparationTimeout > TimeSpan.FromMinutes(120))
            throw new InvalidDataException(
                "Native Linux preparation requires an exact VM identity, verified root or sudo-capable credentials and a bounded timeout.");

        var uuid = NormalizeBiosUuid(request.ExpectedSourceBiosUuid);
        var macs = RequireMacs(request.ExpectedDestinationNics);
        if (request.ExpectedSourceNics is null ||
            request.ExpectedSourceNics.Count != request.ExpectedDestinationNics.Count)
            throw new InvalidDataException(
                "Native Linux source-to-destination NIC mapping is missing or ambiguous.");
        // Source MACs identify the currently running VMware interfaces;
        // destination MACs identify the new Proxmox VirtIO NICs. They
        // frequently differ, and a link file must match the NEW MAC while
        // preserving the CURRENT interface name.
        var sourceMacs = RequireMacs(request.ExpectedSourceNics);
        var vmPath = "/api/vcenter/vm/" + Uri.EscapeDataString(request.ExactVcenterVmId);
        // Bound HTTP calls as well as process polling. Expiry does not kill or
        // retry a guest process; it blocks source cutover for manual review.
        using var preparationDeadline = new NativeGuestInspectionDeadline(ct, request.PreparationTimeout);
        const string preparationTimeoutAction = "Stops preparation for review";
        using var preparationWait = MigrationWaitProgress.Start(request.QueueItemId,
            "Preparing the Linux source guest", request.PreparationTimeout, preparationTimeoutAction);
        var operationToken = preparationDeadline.Token;
        var currentStage = "Preparing the Linux source guest";
        var waitingForAptLock = false;
        void ThrottlePreparation(bool waiting)
        {
            preparationDeadline.SetThrottled(waiting);
            if (!waiting && !waitingForAptLock)
                preparationWait.Set(currentStage, preparationDeadline.Remaining, preparationTimeoutAction);
        }
        // Fixed, server-authored display stages only. The coordinator
        // decides whether to persist these; they are never success evidence.
        async Task ReportStageAsync(string stage)
        {
            currentStage = stage;
            preparationWait.Describe(stage);
            if (reportPreparationStage is not null)
                await reportPreparationStage(stage, operationToken).ConfigureAwait(false);
        }

        try
        {
            await ReportStageAsync(request.KnownElevationMode.HasValue
                ? "Using verified sudo privileges from queue verification"
                : "Checking Linux sudo privileges").ConfigureAwait(false);
            var credentials = new
            {
                type = "USERNAME_PASSWORD",
                user_name = request.GuestUsername,
                password = request.GuestPassword,
                interactive_session = false
            };
            // Elevation discovery is read-only. A passwordless policy is preferred,
            // but an existing password-required sudo policy also works. Never
            // discover privilege by retrying the mutating preparation process.
            var elevationMode = request.KnownElevationMode ?? await NativeLinuxGuestSudoPolicy.DiscoverAsync(
                authenticatedVcenter, vmPath, request.GuestUsername,
                request.GuestPassword, credentials, operationToken, ThrottlePreparation).ConfigureAwait(false);

            // The nonce prevents accepting a stale success marker from a previous
            // attempt. The guest-side receipt is created only at the end of the
            // complete preparation script, with root-only permissions.
            var nonce = Guid.NewGuid().ToString("N");
            var receiptPath = ReceiptDirectory + "/" + nonce + ".ready";
            await ReportStageAsync("Checking Linux source identity and power").ConfigureAwait(false);
            await RequirePoweredOnSourceAsync(authenticatedVcenter, vmPath, uuid, operationToken)
                .ConfigureAwait(false);

            // Read-only probe: QGA already installed means no package upload, no
            // network probe and no alteration of the existing guest. Nonzero 1 is
            // specifically the missing agent; any other probe result fails closed.
            await ReportStageAsync("Checking whether QEMU Guest Agent is installed").ConfigureAwait(false);
            var agentProbe = await RunGuestProcessAsync(authenticatedVcenter, vmPath,
                credentials, "/bin/sh",
                "-c 'if command -v qemu-ga >/dev/null 2>&1 || [ -x /usr/sbin/qemu-ga ] || [ -x /usr/bin/qemu-ga ]; then exit 0; else exit 1; fi'",
                ct: operationToken, onThrottleWait: ThrottlePreparation).ConfigureAwait(false);
            if (agentProbe.ExitCode is not (0 or 1))
                throw new InvalidOperationException("Unable to inspect Linux QEMU Guest Agent before source preparation.");
            // A read-only, pre-PID APT lock observation is the ONLY place a
            // live manual Resume can safely rejoin original Linux GuestPrep:
            // the one-way mutating process has NOT been launched or journaled.
            // Do not try to resume an exited process (including exit 91).
            // A missing fuser means use the existing bounded APT installation
            // and retain any failed outcome; it never authorizes a replay.
            var preflightLockWaitSeconds = 0;
            if (agentProbe.ExitCode == 1 &&
                request.QueueItemId > 0 && request.ReservedAttemptId != Guid.Empty &&
                request.VerifiedLinuxRelease is string aptRelease &&
                (aptRelease.StartsWith("Ubuntu ", StringComparison.Ordinal) ||
                 aptRelease.StartsWith("Debian ", StringComparison.Ordinal)))
            {
                async Task<bool?> IsAptBusyAsync(CancellationToken checkToken)
                {
                    // fuser inspects open lock handles without taking an APT
                    // lock or modifying the guest. A positive result may be
                    // conservative (open file without active lock), which is
                    // preferable to issuing GuestPrep during package activity.
                    const string readOnlyLockProbe =
                        "-c 'command -v fuser >/dev/null 2>&1 || exit 2; " +
                        "[ -e /var/lib/dpkg/lock-frontend ] || exit 2; " +
                        "if fuser -s /var/lib/dpkg/lock-frontend /var/lib/dpkg/lock " +
                        "/var/lib/apt/lists/lock /var/cache/apt/archives/lock 2>/dev/null; " +
                        "then exit 9; else exit 0; fi'";
                    var command = NativeLinuxGuestSudoPolicy.ShellCommand(
                        request.GuestUsername, readOnlyLockProbe,
                        request.GuestPassword, elevationMode);
                    var budget = TimeSpan.FromSeconds(60);
                    using var inspection = new NativeGuestInspectionDeadline(checkToken, budget);
                    using var inspectionWait = MigrationWaitProgress.Start(request.QueueItemId,
                        "Checking APT/dpkg locks", budget, "Ends this lock inspection");
                    void ThrottleInspection(bool waiting)
                    {
                        ThrottlePreparation(waiting);
                        inspection.SetThrottled(waiting);
                        if (!waiting)
                            inspectionWait.Set("Checking APT/dpkg locks", inspection.Remaining, "Ends this lock inspection");
                    }
                    GuestProcessExit probe;
                    try
                    {
                        probe = await RunGuestProcessAsync(
                            authenticatedVcenter, vmPath, credentials,
                            command.Path, command.Arguments, inspection.Token,
                            environmentVariables: command.EnvironmentVariables,
                            onThrottleWait: ThrottleInspection).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (!checkToken.IsCancellationRequested)
                    {
                        throw new NativeGuestInspectionTimeoutException(
                            inspection.WallExpired
                                ? "Linux APT/dpkg lock inspection exceeded its bounded vCenter wait deadline."
                                : "Linux APT/dpkg lock inspection timed out; no guest process was replayed.",
                            ex);
                    }
                    return probe.ExitCode switch
                    {
                        0 => false,
                        9 => true,
                        2 => null,
                        _ => throw new InvalidOperationException(
                            "Linux APT lock read-only preflight failed; no mutating GuestPrep started.")
                    };
                }

                await ReportStageAsync("Checking APT/dpkg locks").ConfigureAwait(false);
                var aptBusy = await IsAptBusyAsync(operationToken).ConfigureAwait(false);
                if (aptBusy == true)
                {
                    // The bounded automatic lock wait consumes preparation time.
                    // Only an explicit operator Resume checkpoint suspends the
                    // preparation budget; caller cancellation stays active.
                    waitingForAptLock = true;
                    var lockWaitStartedUtc = DateTimeOffset.UtcNow;
                    var operatorResumed = false;
                    try
                    {
                        var remaining = preparationDeadline.Remaining - TimeSpan.FromMinutes(2);
                        var waitSeconds = Math.Clamp(
                            Math.Max(0, remaining.TotalSeconds), 0, 300);
                        var waitUntil = DateTimeOffset.UtcNow.AddSeconds(waitSeconds);
                        preparationWait.Set("Waiting for the Linux APT/dpkg lock to clear",
                            TimeSpan.FromSeconds(waitSeconds), "Pauses this VM for Resume");
                        await ReportStageAsync(
                            "APT/dpkg is busy: waiting up to five minutes before original Linux GuestPrep.")
                            .ConfigureAwait(false);
                        while (aptBusy == true && DateTimeOffset.UtcNow < waitUntil)
                        {
                            var delay = waitUntil - DateTimeOffset.UtcNow;
                            if (delay > TimeSpan.FromSeconds(30))
                                delay = TimeSpan.FromSeconds(30);
                            if (delay <= TimeSpan.Zero) break;
                            await Task.Delay(delay, operationToken).ConfigureAwait(false);
                            aptBusy = await IsAptBusyAsync(operationToken)
                                .ConfigureAwait(false);
                        }
                        if (aptBusy is null)
                            throw new InvalidOperationException(
                                "Linux APT lock state became unobservable before GuestPrep.");

                        while (aptBusy == true)
                        {
                            preparationWait.Set("Waiting for the Linux APT/dpkg lock to clear", null);
                            preparationDeadline.SuspendForOperatorResume();
                            // Only the original in-process worker can register
                            // this pause. After a restart, no Resume is exposed;
                            // retained one-way intent requires manual review.
                            using var resumeCancel = CancellationTokenSource.CreateLinkedTokenSource(
                                operationToken);
                            var resume = NativeVerificationTimeoutPause.WaitAsync(
                                request.QueueItemId, "Linux APT lock",
                                request.ReservedAttemptId, resumeCancel.Token);
                            try
                            {
                                await ReportStageAsync(
                                    "APT lock remained busy: paused before GuestPrep; operator Resume required.")
                                    .ConfigureAwait(false);
                                await resume.ConfigureAwait(false);
                                preparationDeadline.RestartAfterOperatorResume(request.PreparationTimeout);
                                operatorResumed = true;
                                await ReportStageAsync(
                                    "Operator selected Resume. Rechecking the Linux APT lock.")
                                    .ConfigureAwait(false);
                            }
                            finally { resumeCancel.Cancel(); }

                            // Resume never repeats package installation, GuestPrep,
                            // VMware poweroff or an ONTAP clone. The source's
                            // original identity/power is checked before the first
                            // mutating VMware Guest Operations PID is launched.
                            await RequirePoweredOnSourceAsync(
                                authenticatedVcenter, vmPath, uuid, operationToken)
                                .ConfigureAwait(false);
                            aptBusy = await IsAptBusyAsync(operationToken)
                                .ConfigureAwait(false);
                            if (aptBusy is null)
                                throw new InvalidOperationException(
                                    "APT lock state cannot be verified after operator Resume.");
                        }
                        await ReportStageAsync(
                            "APT lock released: continuing the original Linux GuestPrep.")
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        // No operator Resume: keep the original shared five-minute
                        // lock allowance, including elapsed preflight observation.
                        if (!operatorResumed)
                            preflightLockWaitSeconds = (int)Math.Min(300, Math.Ceiling(
                                (DateTimeOffset.UtcNow - lockWaitStartedUtc).TotalSeconds));
                        waitingForAptLock = false;
                        preparationWait.Set("Preparing the Linux source guest",
                            preparationDeadline.Remaining, preparationTimeoutAction);
                    }
                }
            }
            NativeLinuxOfflineBundleTransfer.Staged? offline = null;
            if (agentProbe.ExitCode == 1)
            {
                await ReportStageAsync("Staging verified offline QEMU Guest Agent bundle").ConfigureAwait(false);
                if (request.SignedTransferHandler is null ||
                    string.IsNullOrWhiteSpace(request.TrustedWebRootPath) ||
                    string.IsNullOrWhiteSpace(request.VerifiedLinuxRelease))
                    throw new InvalidDataException(
                        "Linux offline transfer requires exact OS evidence and isolated signed VMware transport.");
                offline = await NativeLinuxOfflineBundleTransfer.StageOnceAsync(
                    authenticatedVcenter, request.SignedTransferHandler,
                    credentials, request.ExactVcenterVmId,
                    request.TrustedWebRootPath, request.VerifiedLinuxRelease,
                    nonce, request.AllowUntrustedCertificate, operationToken, request.ResolvedLinuxBundle)
                    .ConfigureAwait(false);
                await ReportStageAsync("Offline QEMU Guest Agent bundle staged").ConfigureAwait(false);
                // The exact original one-way Linux preparation INTENT has already
                // committed before this transfer. Unknown staging outcomes must
                // never cause an automatic second attempt.
                await RequirePoweredOnSourceAsync(authenticatedVcenter, vmPath,
                    uuid, operationToken).ConfigureAwait(false);
            }
            var guestScript = BuildPreparationScript(receiptPath, uuid, macs, sourceMacs, offline, request.VerifiedLinuxRelease,
                preparationDeadline.Remaining,
                Math.Max(0, 300 - preflightLockWaitSeconds));
            var changedMac = macs.Where((mac, i) =>
                !string.Equals(mac, sourceMacs[i], StringComparison.Ordinal)).Any();
            // The network profile handler is shared with unchanged-MAC Linux.
            // A new destination MAC merely adds old->new profile mappings.
            // Their first-boot shell library is too large to safely send as a
            // Base64 process argument: use VMware's existing signed guest-file
            // transfer and verify the exact staged bytes before ONE execution.
            // An uncertain upload is never repeated and leaves the original
            // source powered on, with its committed attempt for manual review.
            string executeArguments;
            if (changedMac)
            {
                if (request.SignedTransferHandler is null)
                    throw new InvalidOperationException(
                        "Changed-MAC Linux preparation requires verified signed guest-file staging.");
                await ReportStageAsync("Staging mapped Linux network configuration")
                    .ConfigureAwait(false);
                var staged = await NativeLinuxGuestScriptTransfer.StageOnceAsync(
                    authenticatedVcenter, request.SignedTransferHandler,
                    credentials, request.ExactVcenterVmId, nonce, guestScript,
                    request.AllowUntrustedCertificate, operationToken)
                    .ConfigureAwait(false);
                executeArguments = NativeLinuxGuestScriptTransfer
                    .CheckedExecutionArguments(staged);
            }
            else
            {
                // The existing small unchanged-MAC preparation keeps its original
                // one-shot process path and decoder verification.
                executeArguments = EncodeCheckedShellScript(guestScript);
            }
            var preparationCommand = NativeLinuxGuestSudoPolicy.ShellCommand(
                request.GuestUsername, executeArguments, request.GuestPassword, elevationMode);
            await ReportStageAsync(request.VerifiedLinuxRelease is string os &&
                (os.StartsWith("Ubuntu ", StringComparison.Ordinal) ||
                 os.StartsWith("Debian ", StringComparison.Ordinal))
                    ? "Starting Linux GuestPrep (APT lock wait bounded to five minutes)"
                    : "Starting Linux boot and network preparation").ConfigureAwait(false);
            // The caller can persist the ORIGINAL mutating Guest Operations PID
            // before polling its result. If that journal write fails, the process
            // may already be running: fail closed and NEVER reissue it.
            var originalProcess = await RunGuestProcessAsync(authenticatedVcenter, vmPath,
                credentials, preparationCommand.Path, preparationCommand.Arguments,
                operationToken,
                recordOriginalProcessStart, recordOriginalProcessCompletion,
                preparationCommand.EnvironmentVariables, ThrottlePreparation)
                .ConfigureAwait(false);
            if (request.KnownElevationMode.HasValue && originalProcess.ExitCode is 31 or 39)
                throw new ReusedElevationRejectedException();
            if (originalProcess.ExitCode != 0)
                throw new InvalidOperationException(
                    "Linux pre-cutover preparation failed inside the guest (exit code " +
                    originalProcess.ExitCode + ": " +
                    ExplainExitCode(originalProcess.ExitCode) +
                    (originalProcess.ExitCode == 76 && offline is not null
                        ? "; installer output retained in " + offline.Directory + "/offline-install.log; original exit code in offline-install.exit"
                        : "") +
                    "). No VMware shutdown was requested.");

            await ReportStageAsync("Verifying Linux preparation receipt").ConfigureAwait(false);
            await RequirePoweredOnSourceAsync(authenticatedVcenter, vmPath, uuid, operationToken)
                .ConfigureAwait(false);
            // Bind the unique guest receipt to both the current attempt and BIOS UUID.
            // Early UUID/header lines do not prove that all NIC link files
            // and the guest receipt were completed. A separate read-only guest
            // process requires every MAC and a final completion footer.
            // The receipt is ordered: header, original BIOS UUID, exactly one
            // destination-MAC=source-interface pair per planned NIC, then footer.
            // A grep for MAC= anywhere is insufficient: it cannot prove that
            // the selected .link Name still agrees with the receipt.
            var checks = new List<string>
            {
                // Read-only post-process verification must reject a swapped
                // symlink too, not just rely on the original shell preflight.
                "test -d /var/lib/bareprox",
                "test ! -L /var/lib/bareprox",
                "test -d " + ReceiptDirectory,
                "test ! -L " + ReceiptDirectory,
                "test -d /etc/systemd/network",
                "test ! -L /etc/systemd/network",
                "test -f " + receiptPath,
                "test ! -L " + receiptPath,
                // 32 canonical MAC=interface rows plus header/UUID/footer fit
                // comfortably within 4 KiB. Never parse unbounded guest data.
                "[ \"$(wc -c < " + receiptPath + ")\" -gt 0 ]",
                "[ \"$(wc -c < " + receiptPath + ")\" -le 4096 ]",
                "[ \"$(wc -l < " + receiptPath + ")\" -eq " +
                    (macs.Length + 3) + " ]",
                "[ \"$(awk 'NR==1 {print; exit}' " + receiptPath +
                    ")\" = BareProx-native-linux-prepared-v1 ]",
                "[ \"$(awk 'NR==2 {print; exit}' " + receiptPath +
                    ")\" = " + uuid + " ]",
                "[ \"$(awk 'NR==" + (macs.Length + 3) +
                    " {print; exit}' " + receiptPath +
                    ")\" = BareProx-native-linux-receipt-complete-v1 ]"
            };
            for (var i = 0; i < macs.Length; i++)
            {
                var mac = macs[i];
                var id = mac.Replace(":", "", StringComparison.Ordinal);
                var link = "/etc/systemd/network/10-bareprox-" + id + ".link";
                checks.Add("entry=$(awk 'NR==" + (i + 3) +
                    " {print; exit}' " + receiptPath + ")");
                checks.Add("case \"$entry\" in '" + mac +
                    "='*) true ;; *) false ;; esac");
                checks.Add("name=${entry#*=}");
                checks.Add("case \"$name\" in ens*|enp*|eno*|enx*|eth*) true ;; *) false ;; esac");
                checks.Add("case \"$name\" in ''|*[!A-Za-z0-9_.-]*) false ;; *) true ;; esac");
                checks.Add("[ ${#name} -le 15 ]");
                checks.Add("test -f " + link);
                checks.Add("test ! -L " + link);
                checks.Add("test -s " + link);
                checks.Add("[ \"$(wc -c < " + link + ")\" -le 512 ]");
                // The original GuestPrep generator writes exactly these five
                // lines. Merely finding one MACAddress and Name would also
                // accept extra conflicting [Match]/[Link] directives, which
                // systemd could interpret differently at the destination.
                // Compare complete bytes without executing or rewriting it.
                checks.Add("printf '[Match]\\nMACAddress=%s\\n[Link]\\nNamePolicy=\\nName=%s\\n' '" +
                    mac + "' \"$name\" | cmp -s - " + link);
            }
            // The normal destination QGA network-get-interfaces proof validates
            // the target adapter and expected IP after first boot. There is no
            // second changed-MAC-specific guest-exec/receipt inspection.
            var verifyScript = "#!/bin/sh\n[ \"$(id -u)\" = 0 ] && " +
                string.Join(" && ", checks) + "\n";
            var verify = EncodeCheckedShellScript(verifyScript);
            var verificationCommand = NativeLinuxGuestSudoPolicy.ShellCommand(
                request.GuestUsername, verify, request.GuestPassword, elevationMode);
            var receiptCheck = await RunGuestProcessAsync(authenticatedVcenter, vmPath,
                credentials, verificationCommand.Path, verificationCommand.Arguments,
                operationToken,
                environmentVariables: verificationCommand.EnvironmentVariables,
                onThrottleWait: ThrottlePreparation).ConfigureAwait(false);
            if (receiptCheck.ExitCode == 72)
                throw new InvalidDataException(
                    "Linux guest preparation receipt verifier could not decode its generated script; no completion proof exists.");
            if (receiptCheck.ExitCode != 0)
                throw new InvalidDataException(
                    "Linux guest preparation lacks an exact source-bound completion receipt.");
            await RequirePoweredOnSourceAsync(authenticatedVcenter, vmPath, uuid, operationToken)
                .ConfigureAwait(false);

            operationToken.ThrowIfCancellationRequested();
            return new Receipt(request.ExactVcenterVmId, uuid, receiptPath,
                Array.AsReadOnly(macs), DateTimeOffset.UtcNow,
                originalProcess.Pid, originalProcess.IssuedAtUtc,
                originalProcess.ExitCode, originalProcess.ExitObservedAtUtc);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new NativeGuestInspectionTimeoutException(
                "Linux GuestPrep: " + currentStage + (preparationDeadline.WallExpired
                    ? " exceeded the bounded preparation and vCenter throttle-wait deadline."
                    : " timed out before preparation could be verified."), ex);
        }
    }

    private static async Task RequirePoweredOnSourceAsync(
        HttpClient client, string vmPath, string expectedUuid, CancellationToken ct)
    {
        using var response = await client.GetAsync(vmPath,
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new IOException("vCenter guest identity inspection failed: HTTP " +
                (int)response.StatusCode + ".");
        using var document = await ReadBoundedVcenterJsonAsync(response, ct)
            .ConfigureAwait(false);
        var vm = document.RootElement;
        if (vm.ValueKind != JsonValueKind.Object ||
            !vm.TryGetProperty("power_state", out var power) ||
            power.ValueKind != JsonValueKind.String ||
            power.GetString() != "POWERED_ON" ||
            !vm.TryGetProperty("identity", out var identity) ||
            identity.ValueKind != JsonValueKind.Object ||
            !identity.TryGetProperty("bios_uuid", out var bios) ||
            bios.ValueKind != JsonValueKind.String ||
            NormalizeBiosUuid(bios.GetString()) != expectedUuid)
            throw new InvalidOperationException(
                "Linux guest preparation is not attached to the exact expected powered-on VMware VM.");
    }

    private sealed record GuestProcessExit(
        long Pid, DateTimeOffset IssuedAtUtc, int ExitCode,
        DateTimeOffset ExitObservedAtUtc);

    private static async Task<GuestProcessExit> RunGuestProcessAsync(
        HttpClient client, string vmPath, object credentials,
        string executable, string arguments, CancellationToken ct,
        Func<long, DateTimeOffset, CancellationToken, Task>? recordStarted = null,
        Func<long, DateTimeOffset, int, DateTimeOffset, CancellationToken, Task>?
            recordCompleted = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        Action<bool>? onThrottleWait = null)
    {
        ct.ThrowIfCancellationRequested();
        object spec = environmentVariables is null
            ? new { path = executable, arguments }
            : new { path = executable, arguments, environment_variables = environmentVariables };
        using var creationPayload = new StringContent(JsonSerializer.Serialize(new
        {
            credentials,
            // VMware start_minimized is Windows-only. The transient sudo
            // password is supplied only via process environment when needed,
            // never command arguments or BareProx's process logs.
            spec
        }), Encoding.UTF8, "application/json");
        using var createRequest = new HttpRequestMessage(HttpMethod.Post,
            vmPath + "/guest/processes?action=create")
        {
            Content = creationPayload
        };
        // Stamp dispatch, not entry into the throttle queue: a long local
        // wait must not make an otherwise valid VMware PID appear stale.
        var issuedAt = DateTimeOffset.UtcNow;
        void CreateThrottle(bool waiting)
        {
            onThrottleWait?.Invoke(waiting);
            if (!waiting) issuedAt = DateTimeOffset.UtcNow;
        }
        using var created = await NativeVcenterGuestProcessHttp.SendCreateOnceAsync(
            client, createRequest, ct, CreateThrottle).ConfigureAwait(false);
        if (!created.IsSuccessStatusCode)
        {
            // Changed-MAC preparation adds a larger nonce-bound network
            // transition script to the original one-shot vCenter process
            // request. Report only the command's byte count, NEVER its
            // contents, the serialized request, credentials or guest output.
            // A 503 does not establish that VMware never launched it.
            throw new IOException("vCenter Linux Guest Operations start failed: HTTP " +
                (int)created.StatusCode + " (guest command argument bytes " +
                Encoding.UTF8.GetByteCount(arguments) +
                "). Creation outcome is uncertain; no automatic retry.");
        }
        using var process = await ReadBoundedVcenterJsonAsync(created, ct)
            .ConfigureAwait(false);
        if (process.RootElement.ValueKind != JsonValueKind.Number ||
            !process.RootElement.TryGetInt64(out var pid) || pid <= 0)
            throw new InvalidDataException("vCenter Guest Operations returned no valid Linux process ID.");
        if (recordStarted is not null)
            await recordStarted(pid, issuedAt, ct).ConfigureAwait(false);

        // The original PID can be reused after its process exits. A start
        // timestamp that changes between polls must NEVER be interpreted as
        // completion of the original mutating GuestPrep invocation.
        DateTimeOffset? originalVcenterStartedAt = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var statusResponse = await NativeVcenterGuestProcessHttp.PostStatusAsync(
                client, vmPath + "/guest/processes/" + pid + "?action=get",
                credentials, ct, onThrottleWait).ConfigureAwait(false);
            if (!statusResponse.IsSuccessStatusCode)
                throw new IOException("vCenter Linux process status failed: HTTP " +
                    (int)statusResponse.StatusCode + ".");
            using var status = await ReadBoundedVcenterJsonAsync(statusResponse, ct)
                .ConfigureAwait(false);
            if (status.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Unexpected vCenter Linux guest process status.");
            // vCenter always supplies the process start timestamp, even
            // while it is running. Check it on EVERY poll: an old/reused
            // PID must not be waited on or mistaken for this attempt.
            if (!status.RootElement.TryGetProperty("started", out var started) ||
                started.ValueKind != JsonValueKind.String ||
                !TryReadVcenterTimestamp(started.GetString(), out var startedAt) ||
                startedAt < issuedAt.AddMinutes(-5) ||
                startedAt > issuedAt.AddMinutes(5))
                throw new InvalidDataException(
                    "Linux vCenter guest process start is missing or not bound to the original launch.");
            if (originalVcenterStartedAt is { } pinnedStart &&
                startedAt != pinnedStart)
                throw new InvalidDataException(
                    "Linux vCenter guest process PID was reused or its original start changed.");
            originalVcenterStartedAt ??= startedAt;
            var hasExit = status.RootElement.TryGetProperty("exit_code", out var code) &&
                code.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
            var hasFinished = status.RootElement.TryGetProperty("finished", out var finished) &&
                finished.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
            if (hasExit != hasFinished)
                throw new InvalidDataException(
                    "vCenter Linux guest process exit code and finish time disagree.");
            if (hasExit)
            {
                // The official vCenter process-info contract publishes
                // exit_code and finished only for a recently exited PID.
                // A bare zero without a valid finished timestamp must not
                // become an original source GuestPrep success receipt.
                if (code.ValueKind != JsonValueKind.Number ||
                    !code.TryGetInt32(out var value) || value < 0 || value > 255 ||
                    finished.ValueKind != JsonValueKind.String ||
                    !TryReadVcenterTimestamp(finished.GetString(), out var finishedAt) ||
                    finishedAt < startedAt ||
                    finishedAt > DateTimeOffset.UtcNow.AddMinutes(5))
                    throw new InvalidDataException(
                        "Invalid Linux vCenter original guest process completion metadata.");
                var observedAt = DateTimeOffset.UtcNow;
                if (recordCompleted is not null)
                    await recordCompleted(pid, issuedAt, value, observedAt, ct)
                        .ConfigureAwait(false);
                return new GuestProcessExit(pid, issuedAt, value, observedAt);
            }
            // The caller's active-time and wall-clock tokens bound this poll.
            // No automatic process replay or guest process termination.
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
    }

    private static bool TryReadVcenterTimestamp(
        string? value, out DateTimeOffset timestamp)
    {
        // vCenter Guest Processes Info uses offset-aware ISO 8601. The
        // permissive DateTimeOffset parser also accepts local/offset-free
        // dates, which depend on the BareProx host timezone and are unsafe
        // for the original one-way PID provenance check. Use ASCII digits
        // rather than Regex \d, which also matches Unicode digits.
        timestamp = default;
        return value is { Length: >= 20 and <= 48 } &&
            Regex.IsMatch(value,
                @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,9})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z",
                RegexOptions.CultureInvariant) &&
            DateTimeOffset.TryParse(value,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out timestamp);
    }

    // These are authenticated vCenter VM/process metadata responses, never
    // raw guest output. Reject unexpected sizes/depths before using them as
    // original source identity or one-way process outcome evidence.
    internal static async Task<JsonDocument> ReadBoundedVcenterJsonAsync(
        HttpResponseMessage response, CancellationToken ct)
    {
        const int maximum = 128 * 1024;
        if (response.Content.Headers.ContentLength is long length &&
            (length <= 0 || length > maximum))
            throw new InvalidDataException(
                "Linux vCenter guest identity/process response exceeds the supported bound.");
        // Read at most maximum+1 BYTES. ReadAsStringAsync can buffer an
        // unbounded response and a UTF-16 character count is not a UTF-8
        // wire-size limit. Keep the original request and JSON schema.
        await using var stream = await response.Content.ReadAsStreamAsync(ct)
            .ConfigureAwait(false);
        var body = new byte[maximum + 1];
        var used = 0;
        while (used < body.Length)
        {
            var count = await stream.ReadAsync(body.AsMemory(used), ct)
                .ConfigureAwait(false);
            if (count == 0) break;
            used += count;
        }
        if (used == 0 || used > maximum)
            throw new InvalidDataException(
                "Linux vCenter guest identity/process response is empty or oversized.");
        var document = JsonDocument.Parse(body.AsMemory(0, used),
            new JsonDocumentOptions { MaxDepth = 24 });
        try
        {
            RequireUniqueVcenterProperties(document.RootElement);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    // vCenter metadata is original-source/PID evidence. Duplicate or
    // case-aliased JSON fields could make different consumers select
    // different BIOS UUID, power state, PID or exit code values.
    private static void RequireUniqueVcenterProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray())
                RequireUniqueVcenterProperties(entry);
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!keys.Add(property.Name))
                    throw new InvalidDataException(
                        "Linux vCenter metadata contains duplicate or case-aliased JSON properties.");
                RequireUniqueVcenterProperties(property.Value);
            }
        }
    }

    // Keep the same VMware BIOS identity rules as the native powered-off guard.
    private static string NormalizeBiosUuid(string? value) =>
        NativeVmwarePowerGuard.NormalizeBiosUuid(value);

    private static string[] RequireMacs(IReadOnlyList<ExpectedNic> nics)
    {
        ArgumentNullException.ThrowIfNull(nics);
        if (nics.Count is < 1 or > 32)
            throw new InvalidDataException("A Linux migration needs 1-32 expected target NIC identities.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>(nics.Count);
        foreach (var nic in nics)
        {
            var mac = nic?.MacAddress?.Trim().Replace('-', ':').ToLowerInvariant();
            if (mac is null || mac.Length != 17 ||
                Enumerable.Range(0, 17).Any(i =>
                    i % 3 == 2 ? mac[i] != ':' : !Uri.IsHexDigit(mac[i])) ||
                !seen.Add(mac) ||
                (Convert.ToByte(mac[..2], 16) & 1) != 0 ||
                mac == "00:00:00:00:00:00")
                throw new InvalidDataException("Missing, multicast/zero, invalid or duplicated Linux NIC MAC address.");
            // DO NOT sort: source and destination lists are positional.
            // Sorting each one independently would pair NICs incorrectly.
            ordered.Add(mac);
        }
        return ordered.ToArray();
    }

    private static string ExplainExitCode(int code) => code switch
    {
        34 => "unsupported Linux release",
        36 => "root /etc/fstab entry is missing, duplicated or does not use an accepted stable reference",
        37 or 38 => "unstable root filesystem reference",
        73 => "persistent root device path in /etc/fstab does not resolve to a block device",
        41 => "VMware source NIC MAC was not found uniquely",
        43 or 44 => "QEMU Guest Agent is unavailable after attempted installation",
        46 or 47 or 48 or 49 or 50 => "initramfs tool or configuration unavailable",
        52 => "udevadm missing",
        53 or 54 or 55 => "unsupported guest NIC name",
        56 or 57 => "destination NIC .link configuration already exists or could not be created",
        58 or 59 => "VirtIO kernel support cannot be verified",
        60 or 61 => "initramfs regeneration failed",
        62 => "no supported package manager available",
        63 => "QEMU Guest Agent could not be installed online and no matching verified offline bundle was available; configure the exact distribution package bundle (for RHEL use Settings > Migration > Linux offline packages)",
        64 => "QEMU Guest Agent could not be enabled",
        65 => "failed to read /etc/os-release",
        66 => "update-initramfs exited unsuccessfully",
        67 => "dracut exited unsuccessfully",
        68 => "cannot create systemd network configuration directory",
        69 => "cannot create BareProx receipt directory",
        70 => "source-MAC-bound profile is unsupported or ambiguous; safe first-KVM-boot network transition is unavailable (preserve source MAC or review the profile)",
        71 => "required Linux MAC-safety or receipt-verification tool is missing",
        72 => "generated Linux guest script could not be decoded",
        74 => "staged offline QGA package archive is not intact",
        75 => "offline QGA archive could not be extracted safely",
        76 => "local offline QGA package installation failed",
        91 => "APT/dpkg package lock remained busy; no additional package install was attempted after the bounded wait; original VMware source remains powered on and requires manual recovery",
        77 => "cannot inspect required VirtIO modules in the generated initramfs",
        78 => "generated boot initramfs is missing required VirtIO modules; source shutdown blocked",
        79 => "no verified boot initramfs matches the running source kernel",
        80 => "lsinitrd could not read the generated boot initramfs",
        81 => "unable to stage the one-shot Linux destination MAC transition",
        82 => "unable to enable the one-shot Linux destination MAC transition",
        83 => "a competing local or runtime systemd .link file could override the planned destination NIC name",
        84 => "a source network-profile path is symlinked, unreadable or has an unsafe filename",
        85 => "a source MAC occurs in an unsupported profile or is not an exact supported MAC binding",
        86 => "the same source MAC appears in multiple network profiles; ownership is ambiguous",
        87 => "a matching Netplan profile is cloud-init managed or the Netplan generator is unavailable",
        88 => "the source MAC reference scan could not read or inspect a network profile",
        89 => "the Linux QEMU Guest Agent RPC allow-list could not be safely updated with guest-exec and guest-exec-status during GuestPrep; manual review is required",
        90 => "unable to install SELinux policy or label the Linux MAC transition proof for read-only guest-agent access",
        _ => "a Linux guest preparation prerequisite or command failed"
    };

    // Use the same fail-closed decoder for the original mutating guest
    // process and its independent read-only receipt check. The payload is
    // generated by BareProx and Base64-encoded; no guest/operator text is
    // interpolated into the command line. POSIX sh checks the decoder's exit
    // status before executing ANY decoded script. Command substitution strips
    // only trailing newlines, which do not change these generated scripts.
    private static string EncodeCheckedShellScript(string script)
    {
        if (string.IsNullOrWhiteSpace(script))
            throw new InvalidDataException("Linux GuestPrep cannot execute an empty script.");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(script.ReplaceLineEndings("\n")));
        return "-c 'decoded=$(printf %s " + encoded +
            " | base64 -d) || exit 72; [ -n \"$decoded\" ] || exit 72; exec /bin/sh -c \"$decoded\"'";
    }

    private static string BuildPreparationScript(
        string receiptPath, string biosUuid, IReadOnlyList<string> macs,
        IReadOnlyList<string> sourceMacs,
        NativeLinuxOfflineBundleTransfer.Staged? offline,
        string? verifiedLinuxRelease,
        TimeSpan preparationTimeout,
        int maximumAptLockWaitSeconds)
    {
        // Leave headroom for initramfs, receipt verification and bounded
        // process polling. The online and offline APT paths share ONE deadline.
        var aptLockBudgetSeconds = Math.Clamp(
            (int)Math.Max(0, preparationTimeout.TotalSeconds - 180),
            0, Math.Clamp(maximumAptLockWaitSeconds, 0, 300));
        // All interpolated values are strictly normalized GUIDs, fixed paths
        // or MAC strings. No user-supplied shell source is interpolated.
        var script = new StringBuilder();
        script.AppendLine("#!/bin/sh");
        // A sudo account must actually run the complete generated script
        // as root, not merely authenticate through VMware Tools.
        script.AppendLine("[ \"$(id -u)\" = 0 ] || exit 39");
        script.AppendLine("set -eu");
        script.AppendLine("umask 077");
        script.AppendLine("[ \"$(id -u)\" = 0 ] || exit 31");
        script.AppendLine("[ \"$(uname -s)\" = Linux ] || exit 32");
        script.AppendLine("[ -f /etc/os-release ] || exit 33");
        // These are used by the source MAC-lock preflight and by the
        // separate read-only receipt verifier. A missing grep must never
        // turn a failed MAC-lock search into a false safe-to-change result.
        // Fail before any package, initramfs, service or .link mutation.
        script.AppendLine("for tool in awk grep wc cmp; do command -v \"$tool\" >/dev/null 2>&1 || exit 71; done");
        script.AppendLine(". /etc/os-release || exit 65");
        // The QGA destination verifier accepts only a numeric optional
        // Rocky/Alma/CentOS/RHEL numeric minor release. A shell wildcard by itself would
        // also admit unsupported "8.preview" or "8.1.2" before mutation.
        // The read-only destination QGA verifier caps version-id at 16.
        // Enforce the same cap before any guest-side mutation.
        script.AppendLine("[ -n \"${VERSION_ID:-}\" ] && [ \"${#VERSION_ID}\" -le 16 ] || exit 34");
        script.AppendLine("case \"${ID:-}:${VERSION_ID:-}\" in");
        script.AppendLine("  ubuntu:22.04|ubuntu:24.04|ubuntu:26.04|debian:12|debian:13|rocky:8|rocky:9|rocky:10|almalinux:9|almalinux:10|centos:8|centos:9|centos:10|rhel:8|rhel:9|rhel:10) ;;");
        script.AppendLine("  rocky:8.*|rocky:9.*|rocky:10.*|almalinux:9.*|almalinux:10.*|centos:8.*|centos:9.*|centos:10.*|rhel:8.*|rhel:9.*|rhel:10.*) minor=${VERSION_ID#*.}; case \"$minor\" in ''|*[!0123456789]*) exit 34 ;; esac ;;");
        script.AppendLine("  *) exit 34 ;;");
        script.AppendLine("esac");
        // Reconfirm the pinned RHEL identity immediately before any package,
        // initramfs or network mutation; no cross-distribution fallback.
        var rhelMajor = verifiedLinuxRelease switch
        {
            "Red Hat Enterprise Linux 8" => "8",
            "Red Hat Enterprise Linux 9" => "9",
            "Red Hat Enterprise Linux 10" => "10",
            _ => null
        };
        if (rhelMajor is not null)
            script.AppendLine("[ \"$ID\" = rhel ] && [ \"$(uname -m)\" = x86_64 ] && [ \"${VERSION_ID%%.*}\" = '" + rhelMajor + "' ] || exit 34");
        else
            script.AppendLine("[ \"$ID\" != rhel ] || exit 34");
        script.AppendLine("[ -f /etc/fstab ] || exit 35");
        script.AppendLine("rootref=$(awk '$1 !~ /^#/ && $2 == \"/\" {print $1}' /etc/fstab)");
        // A second root entry is ambiguous even when the first one uses a
        // supported stable UUID/PARTUUID/LABEL/device-mapper reference.
        script.AppendLine("[ \"$(awk '$1 !~ /^#/ && $2 == \"/\" {n++} END {print n+0}' /etc/fstab)\" = 1 ] || exit 36");
        // An empty UUID=, PARTUUID=, LABEL= or /dev/mapper/ token is
        // not a stable source root reference. Ubuntu installers also use
        // persistent /dev/disk/by-uuid (or by-partuuid) links in /etc/fstab;
        // LVM/MD may use explicit dm-uuid/md-uuid symlinks. Accept only
        // those UUID-based paths when they resolve to a real block device.
        // Reject physical /dev/sdX/nvme paths, unresolved links, missing or
        // duplicate root entries before installing QGA or mutating initramfs.
        script.AppendLine("case \"$rootref\" in");
        script.AppendLine("  UUID=?*|PARTUUID=?*|LABEL=?*|/dev/mapper/?*) ;;");
        script.AppendLine("  /dev/disk/by-uuid/?*|/dev/disk/by-partuuid/?*|/dev/disk/by-id/dm-uuid-?*|/dev/disk/by-id/md-uuid-?*)");
        script.AppendLine("    [ -b \"$rootref\" ] || exit 73 ;;");
        script.AppendLine("  *) exit 36 ;;");
        script.AppendLine("esac");
        script.AppendLine("case \"$rootref\" in *' '*) exit 37 ;; esac");
        // A failed command substitution in "for arg in $(cat ...)" can
        // silently produce an empty argument list even with set -e.
        // Require a successful nonempty read before checking root=.
        script.AppendLine("IFS= read -r cmdline < /proc/cmdline || exit 38");
        script.AppendLine("[ -n \"$cmdline\" ] || exit 38");
        script.AppendLine("for arg in $cmdline; do case \"$arg\" in root=/dev/sd*|root=/dev/vd*|root=/dev/nvme*|root=/dev/hd*) exit 38 ;; esac; done");
        script.AppendLine("[ -d /sys/class/net ] || exit 39");
        script.AppendLine("command -v udevadm >/dev/null 2>&1 || exit 52");
        // Refuse symlinked BareProx-managed output directories before any
        // package, initramfs or persistent network mutation. Checking only
        // the final .link/receipt filename is insufficient if its parent
        // redirects writes outside the expected configuration tree.
        script.AppendLine("[ ! -L /etc/systemd/network ] && { [ ! -e /etc/systemd/network ] || [ -d /etc/systemd/network ]; } || exit 56");
        script.AppendLine("[ ! -L /var/lib/bareprox ] && { [ ! -e /var/lib/bareprox ] || [ -d /var/lib/bareprox ]; } || exit 69");
        script.AppendLine("[ ! -L " + ReceiptDirectory + " ] && { [ ! -e " +
            ReceiptDirectory + " ] || [ -d " + ReceiptDirectory + " ]; } || exit 69");
        // A nonce collision or pre-existing symlink must fail before
        // installing packages, regenerating initramfs or enabling services.
        // The final no-clobber open remains the authoritative write guard.
        script.AppendLine("[ ! -e '" + receiptPath + "' ] && [ ! -L '" +
            receiptPath + "' ] || exit 51");
        // Find VMware interfaces by CURRENT source MAC, not the FUTURE
        // Proxmox MAC. Index-preserving mapping is already verified by
        // the queued source VMX and destination NIC evidence.
        for (var i = 0; i < macs.Count; i++)
        {
            var mac = macs[i];
            var currentMac = sourceMacs[i];
            var id = mac.Replace(":", "", StringComparison.Ordinal);
            script.AppendLine("found=0");
            script.AppendLine("iface=''");
            script.AppendLine("for addr in /sys/class/net/*/address; do");
            script.AppendLine("  [ -r \"$addr\" ] || continue");
            // Ignore bridges, bonds and VLAN interfaces that may share a source NIC MAC.
            script.AppendLine("  [ -e \"${addr%/address}/device\" ] || continue");
            script.AppendLine("  read -r actual < \"$addr\" || exit 40");
            script.AppendLine("  if [ \"$actual\" = '" + currentMac + "' ]; then");
            script.AppendLine("    found=$((found + 1))");
            script.AppendLine("    iface=${addr%/address}");
            script.AppendLine("    iface=${iface##*/}");
            script.AppendLine("  fi");
            script.AppendLine("done");
            script.AppendLine("[ \"$found\" = 1 ] || exit 41");
            script.AppendLine("case \"$iface\" in ens*|enp*|eno*|enx*|eth*) ;; *) exit 53 ;; esac");
            // systemd.link warns that explicitly reusing kernel ethX names
            // can race another NIC. Changing MACs on those names must be
            // planned manually rather than risk a post-cutover name collision.
            if (!string.Equals(currentMac, mac, StringComparison.Ordinal))
                script.AppendLine("case \"$iface\" in eth*) exit 70 ;; esac");
            script.AppendLine("case \"$iface\" in ''|*[!A-Za-z0-9_.-]*) exit 54 ;; esac");
            script.AppendLine("[ ${#iface} -le 15 ] || exit 55");
            // -e misses dangling symlinks. Never follow an existing
            // attacker-supplied .link path when running as root.
            script.AppendLine("[ ! -e '/etc/systemd/network/10-bareprox-" + id +
                ".link' ] && [ ! -L '/etc/systemd/network/10-bareprox-" +
                id + ".link' ] || exit 56");
            script.AppendLine("iface_" + id + "=\"$iface\"");
        }
        // Source networking remains intact. Analyze every old-MAC reference
        // against an explicit supported profile binding before modifying the
        // source guest. Stage a one-way transition for first KVM boot only.
        // Unknown MAC locks, volatile profiles, spoofing and ambiguous mapping
        // continue to fail closed before package/initramfs mutation.
        // A changed MAC is a profile mapping, not an additional source
        // preparation mode. The first-boot mapping script is installed below.
        // Check all required boot-image tooling and destination paths BEFORE
        // package installation. An unsupported kernel/configuration must not
        // leave a partially installed agent merely because a later dracut or
        // initramfs check would have failed. Recheck again at actual mutation.
        script.AppendLine("kernel=$(uname -r)");
        script.AppendLine("case \"$kernel\" in ''|*[!A-Za-z0-9._+-]*) exit 45 ;; esac");
        script.AppendLine("command -v modprobe >/dev/null 2>&1 || exit 58");
        script.AppendLine("for module in virtio_pci virtio_scsi virtio_blk virtio_net; do");
        script.AppendLine("  modprobe -n \"$module\" >/dev/null 2>&1 || [ -d \"/sys/module/$module\" ] || grep -Eq \"/$module[.]ko([.]|$)\" \"/lib/modules/$kernel/modules.builtin\" 2>/dev/null || exit 59");
        script.AppendLine("done");
        script.AppendLine("[ -d /boot ] && [ ! -L /boot ] || exit 49");
        script.AppendLine("if command -v update-initramfs >/dev/null 2>&1; then");
        script.AppendLine("  [ -d /etc/initramfs-tools ] && [ ! -L /etc/initramfs-tools ] || exit 46");
        script.AppendLine("  [ -f /etc/initramfs-tools/modules ] && [ ! -L /etc/initramfs-tools/modules ] && [ -r /etc/initramfs-tools/modules ] || exit 46");
        script.AppendLine("  [ ! -L \"/boot/initrd.img-$kernel\" ] || exit 49");
        script.AppendLine("  for module in virtio_pci virtio_scsi virtio_blk virtio_net; do");
        script.AppendLine("    if grep -Eq \"^[[:space:]]*$module([[:space:]]|$)\" /etc/initramfs-tools/modules; then :; else rc=$?; [ \"$rc\" -eq 1 ] || exit 46; fi");
        script.AppendLine("  done");
        script.AppendLine("elif command -v dracut >/dev/null 2>&1; then");
        script.AppendLine("  [ -d /etc/dracut.conf.d ] && [ ! -L /etc/dracut.conf.d ] || exit 47");
        script.AppendLine("  config=/etc/dracut.conf.d/98-bareprox-virtio.conf");
        script.AppendLine("  desired='add_drivers+=\" virtio_pci virtio_scsi virtio_blk virtio_net \"'");
        script.AppendLine("  [ ! -L \"$config\" ] || exit 48");
        script.AppendLine("  if [ -e \"$config\" ]; then [ -f \"$config\" ] || exit 48; printf '%s\\n' \"$desired\" | cmp -s - \"$config\" || exit 48; fi");
        script.AppendLine("  [ ! -L \"/boot/initramfs-$kernel.img\" ] || exit 49");
        script.AppendLine("else exit 50; fi");
        script.AppendLine("command -v systemctl >/dev/null 2>&1 || exit 42");
        // The ORIGINAL one-way guest process first tries configured guest
        // repositories. If they are unreachable or the transaction fails, it
        // uses the already staged, hash-verified, exact-distribution bundle.
        // The staging transfer was completed BEFORE this original PID started;
        // there is no second mutating Guest Operations replay after failure.
        script.AppendLine("if ! (command -v qemu-ga >/dev/null 2>&1 || [ -x /usr/sbin/qemu-ga ] || [ -x /usr/bin/qemu-ga ]); then");
        script.AppendLine("  online=0");
        // Trust only an internally bounded numeric budget. APT uses native
        // dpkg fcntl locks; do not use flock, remove locks, stop updates or
        // retry a Guest Operations process. This deadline spans both paths.
        script.AppendLine("  bp_apt_lock_seconds=" + aptLockBudgetSeconds);
        script.AppendLine("  bp_apt_lock_deadline=0");
        script.AppendLine("  if command -v apt-get >/dev/null 2>&1; then");
        script.AppendLine("    command -v date >/dev/null 2>&1 || exit 91");
        script.AppendLine("    bp_apt_lock_deadline=$(( $(date +%s) + bp_apt_lock_seconds ))");
        script.AppendLine("  fi");
        // Limit online installation to one bounded attempt. Some minimal
        // source guests do not ship GNU timeout: if a verified offline bundle
        // was staged, use it directly instead of failing before fallback.
        // Never execute unbounded package installation in Guest Operations.
        script.AppendLine("  if command -v timeout >/dev/null 2>&1; then");
        script.AppendLine("    if command -v apt-get >/dev/null 2>&1; then");
        script.AppendLine("      if timeout -k 5 " + (aptLockBudgetSeconds + 90) +
            " env DEBIAN_FRONTEND=noninteractive LC_ALL=C apt-get -o DPkg::Lock::Timeout=$bp_apt_lock_seconds -o Acquire::Retries=0 -o Acquire::http::Timeout=15 -o Acquire::https::Timeout=15 install -y --no-install-recommends qemu-guest-agent; then online=1; fi");
        script.AppendLine("    elif command -v dnf >/dev/null 2>&1; then");
        script.AppendLine("      if timeout -k 5 90 dnf -y --setopt=timeout=15 --setopt=retries=0" + (rhelMajor is not null ? " --setopt=gpgcheck=1 --setopt=install_weak_deps=False" : "") + " install qemu-guest-agent; then online=1; fi");
        script.AppendLine("    elif command -v yum >/dev/null 2>&1; then");
        script.AppendLine("      if timeout -k 5 90 yum -y --setopt=timeout=15 --setopt=retries=0 install qemu-guest-agent; then online=1; fi");
        script.AppendLine("    else exit 62; fi");
        script.AppendLine("  fi");
        script.AppendLine("  if [ \"$online\" != 1 ]; then");
        if (offline is null)
        {
            script.AppendLine("    exit 63");
        }
        else
        {
            // Both strings originate entirely from the current attempt and
            // SHA-256 of an independently read-back original-guest archive.
            var stageDir = offline.Directory;
            var archive = stageDir + "/bundle.tar.gz";
            var extracted = stageDir + "/extracted";
            script.AppendLine("    command -v sha256sum >/dev/null 2>&1 || exit 74");
            script.AppendLine("    command -v tar >/dev/null 2>&1 || exit 75");
            script.AppendLine("    [ -d '" + stageDir + "' ] && [ ! -L '" + stageDir + "' ] || exit 74");
            script.AppendLine("    chown root:root '" + stageDir + "' && chmod 0700 '" + stageDir + "' || exit 74");
            script.AppendLine("    [ -f '" + archive + "' ] && [ ! -L '" + archive + "' ] || exit 74");
            script.AppendLine("    printf '%s  %s\\n' '" + offline.ArchiveSha256 + "' '" + archive + "' | sha256sum -c - >/dev/null || exit 74");
            script.AppendLine("    mkdir -m 0700 '" + extracted + "' || exit 75");
            script.AppendLine("    tar -xzf '" + archive + "' -C '" + extracted + "' || exit 75");
            // Pass the remaining lock-wait deadline, not another full 300 s.
            // The same guest process may have already spent its allowance
            // waiting for unattended-upgrades during the online attempt.
            script.AppendLine("    if BAREPROX_APT_LOCK_DEADLINE=\"$bp_apt_lock_deadline\" sh '" + extracted + "/install-offline-agent.sh' '" + extracted + "' >'" + stageDir + "/offline-install.log' 2>&1; then");
            script.AppendLine("      printf '%s\\n' 0 >'" + stageDir + "/offline-install.exit'");
            script.AppendLine("    else");
            script.AppendLine("      installer_exit=$?");
            script.AppendLine("      printf '%s\\n' \"$installer_exit\" >'" + stageDir + "/offline-install.exit'");
            script.AppendLine("      [ \"$installer_exit\" -ne 7 ] || exit 91");
            script.AppendLine("      exit 76");
            script.AppendLine("    fi");
        }
        script.AppendLine("  fi");
        script.AppendLine("fi");
        script.AppendLine("(command -v qemu-ga >/dev/null 2>&1 || [ -x /usr/sbin/qemu-ga ] || [ -x /usr/bin/qemu-ga ]) || exit 43");
        // A successful grep in a pipeline does not prove systemctl itself
        // completed. Capture and check the original service inventory first.
        script.AppendLine("unitfiles=$(systemctl list-unit-files qemu-guest-agent.service --no-legend 2>/dev/null) || exit 44");
        script.AppendLine("printf '%s\\n' \"$unitfiles\" | grep -q '^qemu-guest-agent\\.service ' || exit 44");
        // Some source systems acquire RHEL's restricted qemu-ga RPC policy
        // only when the package is installed here. Detect this while VMware
        // is still running, before the KVM one-shot can be relied upon.
        // No temporary QGA guest-exec allowance is needed for MAC changes:
        // Linux first-boot and NIC/IP checks use ordinary read-only QGA RPCs.
        script.AppendLine("kernel=$(uname -r)");
        script.AppendLine("case \"$kernel\" in ''|*[!A-Za-z0-9._+-]*) exit 45 ;; esac");
        // modprobe -n checks available modules (including built-ins)
        // without modifying the running kernel. Do this BEFORE writing
        // initramfs configuration or persistent network link names.
        script.AppendLine("command -v modprobe >/dev/null 2>&1 || exit 58");
        script.AppendLine("for module in virtio_pci virtio_scsi virtio_blk virtio_net; do");
        script.AppendLine("  modprobe -n \"$module\" >/dev/null 2>&1 || [ -d \"/sys/module/$module\" ] || grep -Eq \"/$module[.]ko([.]|$)\" \"/lib/modules/$kernel/modules.builtin\" 2>/dev/null || exit 59");
        script.AppendLine("done");
        // Install destination-only MAC-to-original-interface naming files
        // BEFORE regenerating initramfs. Some Linux distributions copy .link
        // configuration into early boot; generating the images first would
        // leave those early naming rules stale on the Proxmox first boot.
        // The source's live VMware NICs do not have the destination MACs,
        // so this stage does not rename or change live source networking.
        // Recheck directory safety before mkdir after guest package work.
        script.AppendLine("[ ! -L /etc/systemd/network ] && { [ ! -e /etc/systemd/network ] || [ -d /etc/systemd/network ]; } || exit 68");
        script.AppendLine("mkdir -p /etc/systemd/network || exit 68");
        script.AppendLine("[ -d /etc/systemd/network ] && [ ! -L /etc/systemd/network ] || exit 68");
        foreach (var mac in macs)
        {
            var id = mac.Replace(":", "", StringComparison.Ordinal);
            script.AppendLine("link='/etc/systemd/network/10-bareprox-" + id + ".link'");
            script.AppendLine("[ ! -e \"$link\" ] && [ ! -L \"$link\" ] || exit 57");
            script.AppendLine("name=\"$iface_" + id + "\"");
            script.AppendLine("( set -C; printf '[Match]\\nMACAddress=%s\\n[Link]\\nNamePolicy=\\nName=%s\\n' '" +
                mac + "' \"$name\" > \"$link\" ) || exit 57");
        }
        script.AppendLine("if command -v update-initramfs >/dev/null 2>&1; then");
        script.AppendLine("  [ -d /etc/initramfs-tools ] && [ ! -L /etc/initramfs-tools ] || exit 46");
        script.AppendLine("  [ -f /etc/initramfs-tools/modules ] && [ ! -L /etc/initramfs-tools/modules ] || exit 46");
        script.AppendLine("  for module in virtio_pci virtio_scsi virtio_blk virtio_net; do");
        // grep exit 1 means the module is absent. A read/parse error
        // (exit 2) must NOT be mistaken for absence before appending.
        script.AppendLine("    if grep -Eq \"^[[:space:]]*$module([[:space:]]|$)\" /etc/initramfs-tools/modules; then :; else rc=$?; [ \"$rc\" -eq 1 ] || exit 46; printf '%s\\n' \"$module\" >> /etc/initramfs-tools/modules || exit 46; fi");
        script.AppendLine("  done");
        script.AppendLine("  [ -d /boot ] && [ ! -L /boot ] && [ ! -L \"/boot/initrd.img-$kernel\" ] || exit 49");
        script.AppendLine("  update-initramfs -u -k \"$kernel\" || exit 66");
        script.AppendLine("  [ -s \"/boot/initrd.img-$kernel\" ] || exit 60");
        script.AppendLine("elif command -v dracut >/dev/null 2>&1; then");
        script.AppendLine("  [ -d /etc/dracut.conf.d ] && [ ! -L /etc/dracut.conf.d ] || exit 47");
        script.AppendLine("  config=/etc/dracut.conf.d/98-bareprox-virtio.conf");
        script.AppendLine("  desired='add_drivers+=\" virtio_pci virtio_scsi virtio_blk virtio_net \"'");
        // -e alone misses a dangling symlink. No-clobber at the final
        // create also prevents a swapped symlink from redirecting writes.
        script.AppendLine("  [ ! -L \"$config\" ] || exit 48");
        // An existing config is accepted only if it is exactly the one
        // generated by BareProx; a matching line plus conflicting dracut
        // directives is not a safe reuse of the original source state.
        script.AppendLine("  if [ -e \"$config\" ]; then [ -f \"$config\" ] || exit 48; printf '%s\\n' \"$desired\" | cmp -s - \"$config\" || exit 48");
        script.AppendLine("  else ( set -C; printf '%s\\n' \"$desired\" > \"$config\" ) || exit 48; fi");
        script.AppendLine("  [ -d /boot ] || exit 49");
        script.AppendLine("  [ ! -L /boot ] && [ ! -L \"/boot/initramfs-$kernel.img\" ] || exit 49");
        script.AppendLine("  # Include and load VirtIO explicitly, even in a VMware host-only image.");
        script.AppendLine("  # Rebuild every regular boot kernel, since the GRUB default may differ");
        script.AppendLine("  # from the source's currently running kernel. Rescue images are excluded.");
        script.AppendLine("  command -v lsinitrd >/dev/null 2>&1 || exit 77");
        script.AppendLine("  prepared_kernel=0");
        script.AppendLine("  for boot_kernel in /boot/vmlinuz-*; do");
        script.AppendLine("    [ -f \"$boot_kernel\" ] || continue");
        script.AppendLine("    version=${boot_kernel#/boot/vmlinuz-}");
        script.AppendLine("    case \"$version\" in 0-rescue-*) continue ;; ''|*[!A-Za-z0-9._+-]*) exit 49 ;; esac");
        script.AppendLine("    [ ! -L \"$boot_kernel\" ] && [ -d \"/lib/modules/$version\" ] || exit 49");
        script.AppendLine("    image=\"/boot/initramfs-$version.img\"");
        script.AppendLine("    [ ! -L \"$image\" ] || exit 49");
        script.AppendLine("    dracut --force --no-hostonly --force-drivers 'virtio_pci virtio_scsi virtio_blk virtio_net' \"$image\" \"$version\" || exit 67");
        script.AppendLine("    [ -s \"$image\" ] || exit 61");
        script.AppendLine("    inventory=$(lsinitrd \"$image\") || exit 80");
        script.AppendLine("    for module in virtio_pci virtio_scsi virtio_blk virtio_net; do");
        // The image must be portable across VMware/Proxmox hardware.
        // Keep content inspection mandatory even after generic generation.
        // Older EL8 modinfo may not report built-in modules. The archive
        // itself proves loadable modules; the matching kernel's build manifest
        // is authoritative for drivers compiled into that kernel.
        script.AppendLine("      if printf '%s\\n' \"$inventory\" | grep -Eq \"(^|/)$module[.]ko([.](xz|gz|zst))?([[:space:]]|$)\"; then continue; fi");
        script.AppendLine("      builtin=\"/lib/modules/$version/modules.builtin\"");
        script.AppendLine("      [ -f \"$builtin\" ] && [ -r \"$builtin\" ] || exit 78");
        script.AppendLine("      grep -Eq \"(^|/)$module[.]ko([[:space:]]|$)\" \"$builtin\" || exit 78");
        script.AppendLine("    done");
        script.AppendLine("    [ \"$version\" != \"$kernel\" ] || prepared_kernel=1");
        script.AppendLine("  done");
        script.AppendLine("  [ \"$prepared_kernel\" -eq 1 ] || exit 79");
        script.AppendLine("else exit 50; fi");
        script.AppendLine("systemctl enable qemu-guest-agent.service >/dev/null || exit 64");
        // Disable the VMware Tools units for FUTURE boots on Proxmox while
        // deliberately leaving the RUNNING vmtoolsd process active now.
        // Guest Operations still needs it to issue the original one-way
        // systemd shutdown. Never use --now/stop or uninstall VMware Tools
        // before that final guest-originated shutdown is dispatched.
        script.AppendLine("for vmware_unit in open-vm-tools.service vmtoolsd.service vmware-tools.service; do");
        script.AppendLine("  vmware_state=$(systemctl is-enabled \"$vmware_unit\" 2>/dev/null || :)");
        script.AppendLine("  case \"$vmware_state\" in");
        script.AppendLine("    enabled|enabled-runtime|linked|linked-runtime)");
        script.AppendLine("      systemctl disable \"$vmware_unit\" >/dev/null 2>&1 || exit 93");
        script.AppendLine("      vmware_state=$(systemctl is-enabled \"$vmware_unit\" 2>/dev/null || :)");
        script.AppendLine("      case \"$vmware_state\" in enabled|enabled-runtime|linked|linked-runtime) exit 93 ;; esac ;;");
        script.AppendLine("    disabled|masked|masked-runtime|static|alias|indirect|generated|not-found|'') ;;");
        script.AppendLine("    *) exit 93 ;;");
        script.AppendLine("  esac");
        script.AppendLine("done");
        // A redirected /var/lib/bareprox parent can otherwise receive
        // an unintended new directory BEFORE the post-mkdir guard runs.
        // This narrows, but cannot eliminate, root-level TOCTOU.
        script.AppendLine("[ ! -L /var/lib/bareprox ] && { [ ! -e /var/lib/bareprox ] || [ -d /var/lib/bareprox ]; } || exit 69");
        script.AppendLine("[ ! -L " + ReceiptDirectory + " ] && { [ ! -e " +
            ReceiptDirectory + " ] || [ -d " + ReceiptDirectory + " ]; } || exit 69");
        script.AppendLine("mkdir -p " + ReceiptDirectory + " || exit 69");
        script.AppendLine("[ -d /var/lib/bareprox ] && [ ! -L /var/lib/bareprox ] || exit 69");
        script.AppendLine("[ -d " + ReceiptDirectory + " ] && [ ! -L " +
            ReceiptDirectory + " ] || exit 69");
        script.AppendLine("[ ! -e '" + receiptPath + "' ] && [ ! -L '" +
            receiptPath + "' ] || exit 51");
        // Install a root-owned, next-KVM-boot-only network profile transition
        // AFTER the source NIC naming link files and receipt directory exist.
        // It never rewrites live VMware network profiles; on KVM it rechecks
        // unique destination MACs and backs up exact original profile bytes.
        NativeLinuxMacTransition.AppendInstall(script, receiptPath, macs, sourceMacs);
        // Produce the COMPLETE original receipt through a single
        // no-clobber redirection. Reopening it for each NIC with >> could
        // follow a swapped symlink or leave an apparently completed receipt
        // after a later append failed. The footer is the final printf arg.
        // The original one-way intent still prevents automatic retries.
        var receiptFields = new List<string>
        {
            "'BareProx-native-linux-prepared-v1'",
            "'" + biosUuid + "'"
        };
        foreach (var mac in macs)
        {
            var id = mac.Replace(":", "", StringComparison.Ordinal);
            // MAC and variable identifier are already strictly canonical.
            // The shell expands the captured interface name as one argument.
            receiptFields.Add("'" + mac + "='\"$iface_" + id + "\"");
        }
        receiptFields.Add("'BareProx-native-linux-receipt-complete-v1'");
        script.AppendLine("( set -C; printf '%s\\n' " +
            string.Join(" ", receiptFields) + " > '" + receiptPath + "' ) || exit 51");
        // No custom SELinux proof labels or QGA-only network marker checks.
        return script.ToString();
    }
}
