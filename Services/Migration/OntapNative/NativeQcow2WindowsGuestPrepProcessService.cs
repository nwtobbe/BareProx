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
using System.Linq;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using BareProx.Services.Migration.Planning;
using BareProx.GuestPrep.Contracts;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Dormant, explicit Windows-native source preparation using the SAME
/// checked-in BareProx.GuestPrep command modes as the existing legacy
/// automated Windows executor. The existing executor is NOT changed.
/// An exclusive native route must be reserved before invoking this service.
///
/// Prerequisite: GuestPrep, VirtIO installers, matching boot INF and MAC map
/// have already been staged inside the exact source guest by a FUTURE native
/// staging owner. Do not invoke the legacy worker to do that staging.
/// </summary>
public sealed class NativeQcow2WindowsGuestPrepProcessService
{
    private const string Staging = @"C:\ProgramData\BareProx\Staging";

    public sealed record Request(
        string ExactVcenterVmId,
        string ExpectedSourceBiosUuid,
        string GuestUsername,
        string GuestPassword,
        TimeSpan Timeout,
        IReadOnlyDictionary<string, string> StagedPayloadSha256,
        IReadOnlyList<string>? SelectedOperations = null,
        bool DeferVirtio = false);

    public sealed record PreparedReceipt(
        string VcenterVmId,
        string BiosUuid,
        long GuestProcessId,
        DateTimeOffset ProcessStartedAtUtc,
        DateTimeOffset ProcessCompletedAtUtc,
        int ExitCode);

    public sealed record ShutdownStartedReceipt(
        string VcenterVmId,
        string BiosUuid,
        long GuestProcessId,
        DateTimeOffset ProcessStartedAtUtc);

    /// <summary>
    /// Runs the non-shutdown, non-VMware-Tools-uninstall GuestPrep mode.
    /// Exit 0 must come from the exact vCenter Guest Operations process PID.
    /// No snapshot, VM power action, Proxmox write or other migration occurs.
    /// </summary>
    public async Task<PreparedReceipt> PrepareAsync(
        HttpClient vcenter, Request request, CancellationToken ct,
        Func<long, DateTimeOffset, CancellationToken, Task>? reportProgress = null)
    {
        var path = Validate(vcenter, request);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(request.Timeout);
        using var wait = MigrationWaitProgress.Start("Windows GuestPrep and its result", request.Timeout,
            "Stops preparation for review");
        var token = timeout.Token;
        var expected = NativeVmwarePowerGuard.NormalizeBiosUuid(
            request.ExpectedSourceBiosUuid);
        // Verify all staged drivers, GuestPrep scripts and per-VM MAC
        // map before allowing the first guest-modifying migration command.
        await NativeQcow2WindowsStagedPayloadGuard.VerifyAsync(
            vcenter, request.ExactVcenterVmId, Credentials(request),
            request.StagedPayloadSha256, token, legacy: request.DeferVirtio).ConfigureAwait(false);
        await RequireSourceOnAsync(vcenter, path, expected, token)
            .ConfigureAwait(false);
        var started = DateTimeOffset.UtcNow;
        var args = "autoprep --virtio-scsi --inf \"" + Staging + @"\vioscsi\vioscsi.inf" +
            "\" --virtio-drivers --drivers-msi \"" + Staging + @"\virtio-win-gt-x64.msi" +
            "\" --qemu-agent --agent-msi \"" + Staging + @"\qemu-ga-x86_64.msi" +
            "\" --network --firstboot --mapping-json \"" + Staging + @"\mac-table.json" +
            "\" --workdir \"" + Staging + "\" --apply --yes";
        if (request.SelectedOperations is not null)
            args = WindowsGuestPrepSelection.Arguments(request.SelectedOperations, Staging, finalCutover: false, deferVirtio: request.DeferVirtio);
        long pid = await StartProcessAsync(vcenter, path, request, args, token)
            .ConfigureAwait(false);
        int code = await PollExitAsync(vcenter, path, request, pid, token,
            reportProgress is null ? null : progressToken => reportProgress(pid, started, progressToken))
            .ConfigureAwait(false);
        // The output reader verifies the source around the full report transfer.
        return new PreparedReceipt(request.ExactVcenterVmId, expected,
            pid, started, DateTimeOffset.UtcNow, code);
    }



    // D4 selected Windows operation provider (NOT connected to queue dispatch
    // until per-operation plan admission, journaling and dependencies are
    // complete). Each action runs in its own VMware Guest Operations process;
    // no fixed full autoprep bundle is started by these methods.
    public sealed record IndependentOperationReceipt(
        string Operation, string VcenterVmId, string BiosUuid,
        long GuestProcessId, DateTimeOffset StartedUtc,
        DateTimeOffset CompletedUtc, int ExitCode)
    {
        // Separate read-only postcondition process; zero means no proof.
        public long VerificationGuestProcessId { get; init; }
        public DateTimeOffset VerificationCompletedUtc { get; init; }
    }

    public async Task<IndependentOperationReceipt> InjectVirtioScsiAsync(
        HttpClient vcenter, Request request, CancellationToken ct)
    {
        var applied = await RunIndependentOperationAsync(
            vcenter, request, "InjectVirtioScsi",
            "prepare-scsi --inf \"" + Staging + @"\vioscsi\vioscsi.inf" + "\"",
            ct).ConfigureAwait(false);
        // An action's own exit status never replaces a distinct read-only
        // postcondition proof. Both guest PIDs bind to the same exact VM.
        var checkedBinding = await VerifyVirtioScsiAsync(vcenter, request, ct)
            .ConfigureAwait(false);
        return applied with
        {
            VerificationGuestProcessId = checkedBinding.GuestProcessId,
            VerificationCompletedUtc = checkedBinding.CompletedUtc
        };
    }

    public async Task<IndependentOperationReceipt> InstallGuestAgentAndDriversAsync(
        HttpClient vcenter, Request request, CancellationToken ct)
    {
        // The driver MSI and agent MSI form one user-visible operation in
        // the existing plan. Require an independent SCSI binding check first;
        // this does not grant permission to run the SCSI install step.
        _ = await VerifyVirtioScsiAsync(vcenter, request, ct)
            .ConfigureAwait(false);
        var nonce = Guid.NewGuid().ToString("N");
        var resultFile = Staging + @"\d4-guest-software-" +
            nonce + ".json";
        var args = "install-guest-software --drivers-msi \"" +
            Staging + @"\virtio-win-gt-x64.msi" +
            "\" --agent-msi \"" + Staging + @"\qemu-ga-x86_64.msi" +
            "\" --output \"" + resultFile +
            "\" --log-dir \"" + Staging + @"\guest-software-logs-" +
            nonce + "\" --apply --yes";
        var installed = await RunIndependentOperationAsync(
            vcenter, request, "InstallGuestAgentAndDrivers",
            args, ct).ConfigureAwait(false);
        var verified = await RunIndependentOperationAsync(
            vcenter, request, "VerifyGuestSoftware",
            "verify-guest-software --output \"" + Staging +
                @"\d4-guest-software-verified-" + nonce + ".json\"",
            ct).ConfigureAwait(false);
        return installed with
        {
            VerificationGuestProcessId = verified.GuestProcessId,
            VerificationCompletedUtc = verified.CompletedUtc
        };
    }

    /// <summary>
    /// D4 source-side network discovery only. Two separate, pinned VMware
    /// Guest Operations processes capture live source NIC configuration and
    /// validate the fresh artifact against the original staged MAC map.
    /// Does NOT mark PreserveIpAddresses completed: actual target-side
    /// restoration and network verification are separate first-boot work.
    /// NOT connected to queue dispatch or partial operation admission.
    /// </summary>
    public async Task<IndependentOperationReceipt> CaptureSourceNetworkAsync(
        HttpClient vcenter, Request request, string captureNonce,
        CancellationToken ct)
    {
        // The caller persists this exact random identifier in the original
        // migration attempt BEFORE either external process can be launched.
        if (captureNonce is null || captureNonce.Length != 32 ||
            captureNonce.Any(c => !Uri.IsHexDigit(c)) ||
            captureNonce != captureNonce.ToLowerInvariant())
            throw new InvalidDataException("Network capture requires an original lowercase 128-bit nonce.");
        var captureFile = Staging + @"\d4-source-network-" + captureNonce + ".json";
        var captured = await RunIndependentOperationAsync(
            vcenter, request, "CaptureSourceNetwork",
            "capture-network --output \"" + captureFile + "\"",
            ct).ConfigureAwait(false);
        // A successful capture process by itself is not sufficient. The
        // verifier checks freshness, original source MACs and capture shape.
        var validated = await RunIndependentOperationAsync(
            vcenter, request, "VerifySourceNetworkCapture",
            "verify-network-capture --input \"" + captureFile +
                "\" --mapping-json \"" + Staging + @"\mac-table.json" + "\"",
            ct).ConfigureAwait(false);
        if (validated.GuestProcessId == captured.GuestProcessId ||
            validated.StartedUtc < captured.StartedUtc ||
            validated.CompletedUtc < captured.CompletedUtc ||
            captured.VcenterVmId != validated.VcenterVmId ||
            captured.BiosUuid != validated.BiosUuid)
            throw new InvalidDataException(
                "Independent Windows network discovery and validation receipts do not match.");
        return captured with
        {
            VerificationGuestProcessId = validated.GuestProcessId,
            VerificationCompletedUtc = validated.CompletedUtc
        };
    }

    /// <summary>
    /// Read back the exact independently verified source NIC capture through
    /// authenticated vCenter Guest Operations and a separated HTTPS ESXi
    /// signed-file client. The caller journals a durable one-way intent before
    /// invoking this transfer; the bytes are hashed in BareProx, not in the
    /// source guest. No source file is created or modified.
    /// </summary>
    public sealed record SourceNetworkFingerprint(
        string VcenterVmId, string BiosUuid, string Nonce,
        string Sha256, int ByteCount, string MappingSha256,
        int MappingByteCount, string SourceNicInventorySha256, int SourceNicCount,
        DateTimeOffset ObservedUtc);

    public async Task<SourceNetworkFingerprint> ReadSourceNetworkFingerprintAsync(
        HttpClient vcenter, HttpClientHandler signedDownloadHandler,
        Request request, string captureNonce, CancellationToken ct,
        bool allowUntrustedCertificate = false)
    {
        NativeWindowsSignedGuestTransferPolicy.Require(
            signedDownloadHandler, allowUntrustedCertificate);
        if (captureNonce is null || captureNonce.Length != 32 ||
            captureNonce.Any(ch => !Uri.IsHexDigit(ch) || char.IsUpper(ch)))
            throw new InvalidDataException("Invalid original source network capture nonce.");

        var vmPath = Validate(vcenter, request);
        var uuid = NativeVmwarePowerGuard.NormalizeBiosUuid(
            request.ExpectedSourceBiosUuid);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(request.Timeout);
        var token = deadline.Token;
        await RequireSourceOnAsync(vcenter, vmPath, uuid, token)
            .ConfigureAwait(false);
        await NativeQcow2WindowsStagedPayloadGuard.VerifyAsync(
            vcenter, request.ExactVcenterVmId, Credentials(request),
            request.StagedPayloadSha256, token).ConfigureAwait(false);

        // Two original source guest files, one durable one-way journal intent.
        // Neither signed URL is persisted or sent to the Proxmox guest.
        // Hash only the exact downloaded bytes, never a guest-reported digest.
        async Task<byte[]> DownloadSourceFileAsync(
            string path, int minimum, int maximum)
        {
            using var spec = new StringContent(JsonSerializer.Serialize(new
            {
                credentials = Credentials(request),
                spec = new { path }
            }), Encoding.UTF8, "application/json");
            using var response = await vcenter.PostAsync(
                vmPath + "/guest/filesystem?action=create", spec, token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(token)
                .ConfigureAwait(false);
            if (body.Length is < 8 or > 8192)
                throw new InvalidDataException("Guest transfer response size is invalid.");
            string? raw;
            try { raw = JsonSerializer.Deserialize<string>(body); }
            catch (JsonException error)
            {
                throw new InvalidDataException(
                    "Guest transfer returned a malformed signed read URL.", error);
            }
            if (string.IsNullOrWhiteSpace(raw))
                throw new InvalidDataException("Guest transfer returned no signed file URL.");
            var vcenterBase = vcenter.BaseAddress ??
                throw new InvalidOperationException("Authenticated vCenter endpoint absent.");
            if (raw.Contains("https://*/", StringComparison.Ordinal))
                raw = raw.Replace("https://*/",
                    "https://" + vcenterBase.Authority + "/", StringComparison.Ordinal);
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrWhiteSpace(url.UserInfo) ||
                !string.IsNullOrWhiteSpace(url.Fragment) ||
                url.AbsolutePath.Length is < 2 or > 1024)
                throw new InvalidDataException(
                    "Guest transfer returned an invalid or unsafe signed HTTPS read URL.");

            using var transport = new HttpClient(
                signedDownloadHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
            using var downloaded = await transport.GetAsync(url,
                HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            downloaded.EnsureSuccessStatusCode();
            if (downloaded.Content.Headers.ContentLength is long reported &&
                (reported < minimum || reported > maximum))
                throw new InvalidDataException(
                    "Source guest transfer size is outside the approved bounds.");
            await using var input = await downloaded.Content.ReadAsStreamAsync(token)
                .ConfigureAwait(false);
            using var data = new MemoryStream();
            var buffer = new byte[65536];
            while (true)
            {
                int length = await input.ReadAsync(buffer.AsMemory(), token)
                    .ConfigureAwait(false);
                if (length == 0) break;
                if (data.Length + length > maximum)
                    throw new InvalidDataException(
                        "Source guest transfer exceeded its bounded read.");
                await data.WriteAsync(buffer.AsMemory(0, length), token)
                    .ConfigureAwait(false);
            }
            if (data.Length < minimum)
                throw new InvalidDataException("Source guest transfer is empty or truncated.");
            return data.ToArray();
        }

        var sourceBytes = await DownloadSourceFileAsync(
            Staging + @"\d4-source-network-" + captureNonce + ".json",
            64, 8_388_608).ConfigureAwait(false);
        using var json = JsonDocument.Parse(sourceBytes,
            new JsonDocumentOptions { MaxDepth = 48 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("SchemaVersion", out var schema) ||
            schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out var version) || version != 1 ||
            !root.TryGetProperty("NetworkAdaptersByMac", out var adapters) ||
            adapters.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("Warnings", out var warnings) ||
            warnings.ValueKind != JsonValueKind.Array ||
            warnings.GetArrayLength() != 0 ||
            !root.TryGetProperty("CapturedAtUtc", out var capturedAt) ||
            capturedAt.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParse(capturedAt.GetString(), out var instant) ||
            instant.Offset != TimeSpan.Zero ||
            instant > DateTimeOffset.UtcNow.AddMinutes(2) ||
            instant < DateTimeOffset.UtcNow.AddMinutes(-15))
            throw new InvalidDataException(
                "Read-back source NIC capture is structurally invalid or stale.");

        var mappingBytes = await DownloadSourceFileAsync(
            Staging + @"\mac-table.json", 2, 65_536).ConfigureAwait(false);
        using var mappingJson = JsonDocument.Parse(mappingBytes,
            new JsonDocumentOptions { MaxDepth = 16 });
        var mappingRoot = mappingJson.RootElement;
        if (mappingRoot.ValueKind != JsonValueKind.Array ||
            mappingRoot.GetArrayLength() is < 1 or > 32)
            throw new InvalidDataException("Original source MAC map is malformed.");
        var sourceMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in mappingRoot.EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Object ||
                !pair.TryGetProperty("SourceMac", out var sourceMac) ||
                !pair.TryGetProperty("DestinationMac", out var targetMac) ||
                sourceMac.ValueKind != JsonValueKind.String ||
                targetMac.ValueKind != JsonValueKind.String ||
                !IsValidMac(sourceMac.GetString()) ||
                !IsValidMac(targetMac.GetString()) ||
                !sourceMacs.Add(sourceMac.GetString()!) ||
                !targetMacs.Add(targetMac.GetString()!))
                throw new InvalidDataException(
                    "Original source MAC mapping contains missing or ambiguous NIC identities.");
        }
        static bool IsValidMac(string? mac) =>
            mac is { Length: 17 } &&
            Enumerable.Range(0, 17).All(i =>
                i % 3 == 2 ? mac[i] == ':' : Uri.IsHexDigit(mac[i]));

        var mapHash = Convert.ToHexString(SHA256.HashData(mappingBytes));
        if (!request.StagedPayloadSha256.TryGetValue(
                "mac-table.json", out var expectedStagedHash) ||
            !string.Equals(mapHash, expectedStagedHash, StringComparison.Ordinal))
            throw new InvalidDataException(
                "Original MAC mapping differs from the pinned staging manifest.");

        var currentSourceMacs = await D4SourceNicOwnership.ReadVcenterMacsAsync(
            vcenter, request.ExactVcenterVmId, token).ConfigureAwait(false);
        var sourceOwnership = D4SourceNicOwnership.Verify(sourceBytes, mappingBytes, currentSourceMacs);

        await NativeQcow2WindowsStagedPayloadGuard.VerifyAsync(
            vcenter, request.ExactVcenterVmId, Credentials(request),
            request.StagedPayloadSha256, token).ConfigureAwait(false);
        await RequireSourceOnAsync(vcenter, vmPath, uuid, token)
            .ConfigureAwait(false);
        return new SourceNetworkFingerprint(
            request.ExactVcenterVmId, uuid, captureNonce,
            Convert.ToHexString(SHA256.HashData(sourceBytes)), sourceBytes.Length,
            mapHash, mappingBytes.Length, sourceOwnership.InventorySha256, sourceOwnership.NicCount,
            DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// D4 dormant ISOLATED network-only first-boot plan generation. The
    /// original capture is reused by its previously persisted nonce.
    /// This MUST NOT call the existing generate-postmigration full bundle,
    /// which includes VMware/VMCI cleanup. No task is registered, no first-
    /// boot action runs, and a distinct read-only VMware guest process
    /// verifies the D4-only script template and pinned source MAC map.
    /// </summary>
    public async Task<IndependentOperationReceipt> PrepareNetworkFirstBootPlanAsync(
        HttpClient vcenter, Request request, string captureNonce,
        CancellationToken ct)
    {
        if (captureNonce is null || captureNonce.Length != 32 ||
            captureNonce.Any(c => !Uri.IsHexDigit(c)) ||
            captureNonce != captureNonce.ToLowerInvariant())
            throw new InvalidDataException(
                "First-boot network plan needs the original saved capture nonce.");
        var sourceJson = Staging + @"\d4-source-network-" + captureNonce + ".json";
        var script = Staging + @"\d4-firstboot-network-" + captureNonce + ".ps1";
        var mapping = Staging + @"\mac-table.json";
        var produced = await RunIndependentOperationAsync(
            vcenter, request, "PrepareNetworkFirstBootPlan",
            "generate-d4-network-firstboot --script \"" + script +
                "\" --network-json \"" + sourceJson +
                "\" --mapping-json \"" + mapping + "\"",
            ct).ConfigureAwait(false);
        var checkedPlan = await RunIndependentOperationAsync(
            vcenter, request, "VerifyNetworkFirstBootPlan",
            "verify-d4-network-firstboot --script \"" + script +
                "\" --network-json \"" + sourceJson +
                "\" --mapping-json \"" + mapping + "\"",
            ct).ConfigureAwait(false);
        if (produced.GuestProcessId == checkedPlan.GuestProcessId ||
            checkedPlan.StartedUtc < produced.StartedUtc ||
            checkedPlan.CompletedUtc < produced.CompletedUtc ||
            produced.VcenterVmId != checkedPlan.VcenterVmId ||
            produced.BiosUuid != checkedPlan.BiosUuid)
            throw new InvalidDataException(
                "First-boot network script generation and read-only verification disagree.");
        return produced with
        {
            VerificationGuestProcessId = checkedPlan.GuestProcessId,
            VerificationCompletedUtc = checkedPlan.CompletedUtc
        };
    }

    /// <summary>
    /// Dormant D4 registration of ONLY the isolated network firstboot task.
    /// The migration coordinator must durably claim this one-way operation
    /// before invocation. The registration command never uses /F and
    /// verifies the exact registered Task Scheduler XML before returning.
    /// An independently launched second process rechecks the definition.
    /// </summary>
    public async Task<IndependentOperationReceipt> RegisterNetworkFirstBootTaskAsync(
        HttpClient vcenter, Request request, string captureNonce,
        CancellationToken ct)
    {
        if (captureNonce is null || captureNonce.Length != 32 ||
            captureNonce.Any(c => !Uri.IsHexDigit(c)) ||
            captureNonce != captureNonce.ToLowerInvariant())
            throw new InvalidDataException(
                "D4 network task requires the original captured source nonce.");
        var sourceJson = Staging + @"\d4-source-network-" + captureNonce + ".json";
        var script = Staging + @"\d4-firstboot-network-" + captureNonce + ".ps1";
        var mapping = Staging + @"\mac-table.json";
        var options = " --script \"" + script +
            "\" --network-json \"" + sourceJson +
            "\" --mapping-json \"" + mapping + "\"";
        var registered = await RunIndependentOperationAsync(
            vcenter, request, "RegisterNetworkFirstBootTask",
            "register-d4-network-task" + options + " --apply --yes",
            ct).ConfigureAwait(false);
        var checkedTask = await RunIndependentOperationAsync(
            vcenter, request, "VerifyNetworkFirstBootTask",
            "verify-d4-network-task" + options,
            ct).ConfigureAwait(false);
        if (registered.GuestProcessId == checkedTask.GuestProcessId ||
            checkedTask.StartedUtc < registered.StartedUtc ||
            checkedTask.CompletedUtc < registered.CompletedUtc ||
            registered.VcenterVmId != checkedTask.VcenterVmId ||
            registered.BiosUuid != checkedTask.BiosUuid)
            throw new InvalidDataException(
                "Windows network firstboot task registration/inspection evidence is inconsistent.");
        return registered with
        {
            VerificationGuestProcessId = checkedTask.GuestProcessId,
            VerificationCompletedUtc = checkedTask.CompletedUtc
        };
    }

    public async Task<IndependentOperationReceipt> VerifySourceNetworkConfigurationAsync(
        HttpClient vcenter, Request request, string nonce, string sourceSha256,
        string mappingSha256, string sourceNicInventorySha256, int sourceNicCount, CancellationToken ct)
    {
        if (sourceNicCount is < 1 or > 32 || nonce is null || nonce.Length != 32 || nonce.Any(c => !Uri.IsHexDigit(c) || char.IsUpper(c)) ||
            new[] { sourceSha256, mappingSha256, sourceNicInventorySha256 }.Any(x => x is null || x.Length != 64 ||
                x.Any(c => !Uri.IsHexDigit(c) || char.IsLower(c))))
            throw new InvalidDataException("D4 source configuration requires the original nonce and server-pinned hashes.");
        _ = Validate(vcenter, request);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(request.Timeout);
        var token = deadline.Token;
        async Task RequireOriginalHardwareAsync()
        {
            var macs = await D4SourceNicOwnership.ReadVcenterMacsAsync(vcenter,
                request.ExactVcenterVmId, token).ConfigureAwait(false);
            var inventory = D4SourceNicOwnership.FingerprintInventory(macs);
            if (inventory.InventorySha256 != sourceNicInventorySha256 || inventory.NicCount != sourceNicCount)
                throw new InvalidDataException("Original source NIC hardware changed before shutdown.");
        }
        await RequireOriginalHardwareAsync().ConfigureAwait(false);
        var observed = await RunIndependentOperationAsync(vcenter, request, "VerifySourceNetworkContinuity",
            "verify-d4-source-network-configuration --nonce " + nonce +
            " --expected-source-sha256 " + sourceSha256 + " --expected-mapping-sha256 " + mappingSha256,
            token).ConfigureAwait(false);
        await RequireOriginalHardwareAsync().ConfigureAwait(false);
        return observed;
    }

    private static async Task<IndependentOperationReceipt>
        RunIndependentOperationAsync(HttpClient vcenter, Request request,
            string operation, string arguments, CancellationToken ct)
    {
        if (operation is not ("InjectVirtioScsi" or
            "InstallGuestAgentAndDrivers" or "VerifyGuestSoftware" or
            "CaptureSourceNetwork" or "VerifySourceNetworkCapture" or "VerifySourceNetworkContinuity" or
            "PrepareNetworkFirstBootPlan" or "VerifyNetworkFirstBootPlan" or
            "RegisterNetworkFirstBootTask" or "VerifyNetworkFirstBootTask"))
            throw new InvalidDataException("Unsupported selected Windows operation.");
        var vmPath = Validate(vcenter, request);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(request.Timeout);
        var token = deadline.Token;
        var uuid = NativeVmwarePowerGuard.NormalizeBiosUuid(
            request.ExpectedSourceBiosUuid);
        await RequireSourceOnAsync(vcenter, vmPath, uuid, token)
            .ConfigureAwait(false);
        // Revalidate all approved payload hashes, even if only a subset
        // is used, so the scripts and installers are bound to the original
        // source/queue staging receipt.
        await NativeQcow2WindowsStagedPayloadGuard.VerifyAsync(
            vcenter, request.ExactVcenterVmId, Credentials(request),
            request.StagedPayloadSha256, token).ConfigureAwait(false);
        await RequireSourceOnAsync(vcenter, vmPath, uuid, token)
            .ConfigureAwait(false);
        var started = DateTimeOffset.UtcNow;
        var pid = await StartProcessAsync(vcenter, vmPath, request,
            arguments, token).ConfigureAwait(false);
        var exit = await PollExitAsync(vcenter, vmPath, request,
            pid, token).ConfigureAwait(false);
        if (exit != 0)
            throw new InvalidOperationException(
                "Independent Windows operation " + operation +
                " failed inside the guest (exit code " + exit +
                "); source shutdown is forbidden.");
        await RequireSourceOnAsync(vcenter, vmPath, uuid, token)
            .ConfigureAwait(false);
        // This receipt confirms the corresponding shipped guest CLI returned
        // exit 0. It does NOT prove which MSI/driver state changed, nor first
        // boot readiness; separate post-execution verification is required.
        return new IndependentOperationReceipt(
            operation, request.ExactVcenterVmId, uuid,
            pid, started, DateTimeOffset.UtcNow, exit);
    }

    // D4 first independently verified Windows operation. This is a
    // read-only GuestPrep command with a source-bound PID and exit code.
    // It does NOT install the driver and does NOT authorize a partial plan.
    public sealed record VirtioScsiVerificationReceipt(
        string VcenterVmId, string BiosUuid, long GuestProcessId,
        DateTimeOffset StartedUtc, DateTimeOffset CompletedUtc, int ExitCode);

    public async Task<VirtioScsiVerificationReceipt> VerifyVirtioScsiAsync(
        HttpClient vcenter, Request request, CancellationToken ct)
    {
        var vmPath = Validate(vcenter, request);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(request.Timeout);
        var token = deadline.Token;
        var uuid = NativeVmwarePowerGuard.NormalizeBiosUuid(
            request.ExpectedSourceBiosUuid);
        await RequireSourceOnAsync(vcenter, vmPath, uuid, token)
            .ConfigureAwait(false);
        // Ensure the same uploaded guest utility is still byte-for-byte the
        // one approved by the original staging owner.
        await NativeQcow2WindowsStagedPayloadGuard.VerifyAsync(
            vcenter, request.ExactVcenterVmId, Credentials(request),
            request.StagedPayloadSha256, token).ConfigureAwait(false);
        await RequireSourceOnAsync(vcenter, vmPath, uuid, token)
            .ConfigureAwait(false);
        var started = DateTimeOffset.UtcNow;
        var pid = await StartProcessAsync(vcenter, vmPath, request,
            "verify-scsi", token).ConfigureAwait(false);
        var exit = await PollExitAsync(vcenter, vmPath, request, pid, token)
            .ConfigureAwait(false);
        if (exit != 0)
            throw new InvalidDataException(
                "Independent Windows VirtIO SCSI boot-binding verification failed (exit code " +
                exit + "). Source shutdown is forbidden.");
        await RequireSourceOnAsync(vcenter, vmPath, uuid, token)
            .ConfigureAwait(false);
        return new VirtioScsiVerificationReceipt(
            request.ExactVcenterVmId, uuid, pid, started,
            DateTimeOffset.UtcNow, exit);
    }

    /// <summary>
    /// Destructive guest stage: GuestPrep uninstalls VMware Tools and
    /// schedules shutdown. Only the exclusively reserved native Windows
    /// checkpoint service may call this AFTER independent preflight.
    /// Returning a PID is NOT shutdown success; a separate vCenter
    /// powered-off check is mandatory. Never invoke twice for one attempt.
    /// </summary>
    public async Task<ShutdownStartedReceipt> StartFinalShutdownAsync(
        HttpClient vcenter, Request request, CancellationToken ct)
    {
        var path = Validate(vcenter, request);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(request.Timeout);
        var token = timeout.Token;
        var expected = NativeVmwarePowerGuard.NormalizeBiosUuid(
            request.ExpectedSourceBiosUuid);
        await NativeQcow2WindowsStagedPayloadGuard.VerifyAsync(
            vcenter, request.ExactVcenterVmId, Credentials(request),
            request.StagedPayloadSha256, token, legacy: request.DeferVirtio).ConfigureAwait(false);
        await RequireSourceOnAsync(vcenter, path, expected, token)
            .ConfigureAwait(false);
        var args = "autoprep --virtio-scsi --inf \"" + Staging + @"\vioscsi\vioscsi.inf" +
            "\" --network --firstboot --mapping-json \"" + Staging + @"\mac-table.json" +
            "\" --uninstall-vmware-tools --disable-vmci --shutdown --workdir \"" + Staging +
            "\" --cleanup-workdir \"" + Staging + "\" --apply --yes";
        var started = DateTimeOffset.UtcNow;
        if (request.SelectedOperations is not null)
            args = WindowsGuestPrepSelection.Arguments(request.SelectedOperations, Staging, finalCutover: true, deferVirtio: request.DeferVirtio);
        var pid = await StartProcessAsync(vcenter, path, request, args, token)
            .ConfigureAwait(false);
        return new ShutdownStartedReceipt(
            request.ExactVcenterVmId, expected, pid, started);
    }

    /// <summary>
    /// Observes the *same* VMware VM without power changes, assuming VMware
    /// Tools may already have disappeared. The native handoff additionally
    /// repeats its independent vCenter powered-off guard at reservation and
    /// immediately before ONTAP cutover.
    /// </summary>
    public async Task WaitForSourcePowerOffAsync(
        HttpClient vcenter, Request request, CancellationToken ct)
    {
        var vm = Validate(vcenter, request);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(request.Timeout);
        using var wait = MigrationWaitProgress.Start("Waiting for VMware to confirm Windows is powered off",
            request.Timeout, "Pauses this VM for Resume");
        var token = timeout.Token;
        var uuid = NativeVmwarePowerGuard.NormalizeBiosUuid(
            request.ExpectedSourceBiosUuid);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var power = await ReadSourcePowerAsync(vcenter, vm, uuid, token)
                    .ConfigureAwait(false);
                if (power == "POWERED_OFF") return;
                if (power != "POWERED_ON")
                    throw new InvalidDataException("Unexpected VMware power state during Windows cutover.");
                await Task.Delay(TimeSpan.FromSeconds(10), token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException(
                "Exact VMware Windows source remained unconfirmed POWERED_OFF after the configured shutdown wait.");
        }
    }

    private static string Validate(HttpClient client, Request request)
    {
        if (request.SelectedOperations is not null) _ = WindowsGuestPrepSelection.Canonical(request.SelectedOperations);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        var endpoint = client.BaseAddress;
        if (endpoint is null || endpoint.Scheme != Uri.UriSchemeHttps ||
            endpoint.AbsolutePath != "/" || endpoint.Query.Length > 0 ||
            endpoint.Fragment.Length > 0 || !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !client.DefaultRequestHeaders.Contains("vmware-api-session-id"))
            throw new InvalidOperationException("An authenticated HTTPS vCenter session is required.");
        var vm = request.ExactVcenterVmId;
        if (string.IsNullOrWhiteSpace(vm) ||
            vm.Length > 128 || !System.Linq.Enumerable.All(vm, c =>
                char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            string.IsNullOrWhiteSpace(request.GuestUsername) ||
            string.IsNullOrWhiteSpace(request.GuestPassword) ||
            request.Timeout < TimeSpan.FromMinutes(2) ||
            request.Timeout > TimeSpan.FromMinutes(120))
            throw new InvalidDataException("Invalid native Windows GuestPrep request.");
        _ = NativeVmwarePowerGuard.NormalizeBiosUuid(request.ExpectedSourceBiosUuid);
        _ = NativeQcow2WindowsStagedPayloadGuard.ValidateManifest(
            request.StagedPayloadSha256, request.DeferVirtio);
        if (request.DeferVirtio && request.SelectedOperations is null)
            throw new InvalidDataException("Deferred VirtIO requires a saved Windows operation selection.");
        return "/api/vcenter/vm/" + Uri.EscapeDataString(vm);
    }

    private static async Task RequireSourceOnAsync(
        HttpClient client, string path, string uuid, CancellationToken ct)
    {
        if (await ReadSourcePowerAsync(client, path, uuid, ct)
                .ConfigureAwait(false) != "POWERED_ON")
            throw new InvalidOperationException(
                "Exact VMware Windows source is not powered on; refusing GuestPrep.");
    }

    private static async Task<string> ReadSourcePowerAsync(
        HttpClient client, string path, string uuid, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("identity", out var identity) ||
            identity.ValueKind != JsonValueKind.Object ||
            !identity.TryGetProperty("bios_uuid", out var bios) ||
            bios.ValueKind != JsonValueKind.String ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(bios.GetString()) != uuid ||
            !root.TryGetProperty("power_state", out var state) ||
            state.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("vCenter Windows source identity or power state changed.");
        return state.GetString()!;
    }

    private static object Credentials(Request request) => new
    {
        type = "USERNAME_PASSWORD",
        user_name = request.GuestUsername,
        password = request.GuestPassword,
        interactive_session = false
    };

    private static async Task<long> StartProcessAsync(
        HttpClient client, string vmPath, Request request,
        string arguments, CancellationToken ct)
    {
        using var body = new StringContent(JsonSerializer.Serialize(new
        {
            credentials = Credentials(request),
            spec = new
            {
                path = WindowsGuestPrepPayload.PowerShell,
                arguments = WindowsGuestPrepPayload.Arguments(Staging, arguments),
                working_directory = Staging,
                start_minimized = true
            }
        }), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(
            vmPath + "/guest/processes?action=create", body, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (document.RootElement.ValueKind != JsonValueKind.Number ||
            !document.RootElement.TryGetInt64(out long pid) || pid <= 0)
            throw new InvalidDataException("vCenter did not return a Windows GuestPrep PID.");
        return pid;
    }

    private static async Task<int> PollExitAsync(
        HttpClient client, string vmPath, Request request, long pid,
        CancellationToken ct, Func<CancellationToken, Task>? reportProgress = null)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var body = new StringContent(
                JsonSerializer.Serialize(new { credentials = Credentials(request) }),
                Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(
                vmPath + "/guest/processes/" + pid + "?action=get",
                body, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid Windows GuestPrep process response.");
            if (json.RootElement.TryGetProperty("exit_code", out var code) &&
                code.ValueKind == JsonValueKind.Number)
            {
                if (!code.TryGetInt32(out int value))
                    throw new InvalidDataException("Invalid Windows GuestPrep exit code.");
                return value;
            }
            if (reportProgress is not null) await reportProgress(ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
    }
}

