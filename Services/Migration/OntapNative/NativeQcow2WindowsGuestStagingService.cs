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
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Isolated native Windows guest-file staging. This is NOT registered in
/// Program.cs and does not run under the current automated staging worker.
///
/// Requires an already authenticated vCenter connection, an exclusive native
/// route reservation and independently verified Windows guest release,
/// source NICs, VMware source identity and local asset root. The future
/// SINGLE dispatcher must supply those trusted inputs. No snapshot
/// consolidation, VMware shutdown or Proxmox import happens here.
/// </summary>
public sealed class NativeQcow2WindowsGuestStagingService
{
    private const string StageStatus = "AutomationNativeWindowsStaging";
    private const string PreparingStatus = "AutomationNativeWindowsPreparing";
    private const string StageStep = "NativeWindowsStaging";
    private const string GuestRoot = @"C:\ProgramData\BareProx";
    private const string Root = GuestRoot + @"\Staging";

    public sealed record StageEvidence(
        Guid AttemptId, int QueueId, int VmId, string VcenterVmId,
        string BiosUuid, string QueueSha256,
        string WindowsRelease, IReadOnlyDictionary<string, string> GuestSha256Manifest,
        DateTimeOffset StagedAtUtc);

    private readonly DbContext _db;
    private readonly NativeQcow2ExclusiveQueueReservationService _reservation;
    private readonly ILogger<NativeQcow2WindowsGuestStagingService> _logger;

    public NativeQcow2WindowsGuestStagingService(
        MigrationStoreDbContext store,
        NativeQcow2ExclusiveQueueReservationService reservation,
        ILogger<NativeQcow2WindowsGuestStagingService> logger)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _reservation = reservation ?? throw new ArgumentNullException(nameof(reservation));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// The signed upload handler has NO VMware API session header. It is
    /// owned and configured by the calling authenticated vCenter service;
    /// this method actively refuses cookie/credential/redirect handlers.
    /// Failed or interrupted staging ends in manual-review state, with
    /// previously uploaded files deliberately left intact.
    /// </summary>
    public async Task<StageEvidence> StageAndRecordAsync(
        int queueId, Guid attemptId,
        HttpClient authenticatedVcenter, HttpClientHandler signedTransferHandler,
        string exactVcenterVmId, string expectedSourceBiosUuid,
        string guestUsername, string guestPassword,
        string webRootPath, string verifiedGuestOsRelease,
        IReadOnlyList<VmxNicDto> independentlyVerifiedSourceNics,
        CancellationToken ct, bool allowUntrustedCertificate = false, string? resolvedDriverSet = null)
    {
        ArgumentNullException.ThrowIfNull(authenticatedVcenter);
        ArgumentNullException.ThrowIfNull(signedTransferHandler);
        // Signed URL transport is isolated from vCenter API credentials.
        // Honor the operator's saved certificate policy without redirects.
        NativeWindowsSignedGuestTransferPolicy.Require(
            signedTransferHandler, allowUntrustedCertificate);
        if (queueId <= 0 || attemptId == Guid.Empty ||
            string.IsNullOrWhiteSpace(exactVcenterVmId) ||
            exactVcenterVmId.Length > 128 ||
            exactVcenterVmId.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')) ||
            string.IsNullOrWhiteSpace(guestUsername) ||
            string.IsNullOrWhiteSpace(guestPassword))
            throw new InvalidDataException("Native Windows staging requires exact vCenter/guest identity.");
        if (authenticatedVcenter.BaseAddress is not { Scheme: "https" } server ||
            server.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(server.UserInfo) ||
            !string.IsNullOrEmpty(server.Query) ||
            !string.IsNullOrEmpty(server.Fragment) ||
            !authenticatedVcenter.DefaultRequestHeaders.Contains("vmware-api-session-id"))
            throw new InvalidOperationException("Native Windows stage needs authenticated vCenter HTTPS.");
        var owner = await _reservation.RequireReservationAsync(queueId, attemptId,
            NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows, ct)
            .ConfigureAwait(false);
        var q = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var uuid = NativeVmwarePowerGuard.NormalizeBiosUuid(expectedSourceBiosUuid);
        if (q.Status != PreparingStatus || q.VmId != owner.Vmid ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(q.Uuid) != uuid ||
            string.IsNullOrWhiteSpace(q.EncryptedGuestPassword) ||
            !string.Equals(q.GuestUsername, guestUsername, StringComparison.Ordinal))
            throw new InvalidOperationException("Windows stage cannot use an unowned or changed queue.");

        if (await _db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(x => x.ItemId == queueId &&
                    (x.Step == StageStep || x.Step == D4SiteTargetPolicy.StagingIntentStep ||
                     x.Step == "NativeWindowsStagingFailed"), ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException("Previous native Windows staging requires manual review.");

        // No guest change until every local asset and expected source-to-
        // target NIC mapping is validated and locally SHA-256 fingerprinted.
        var payload = NativeQcow2WindowsPayloadManifestBuilder.Build(
            webRootPath, verifiedGuestOsRelease,
            independentlyVerifiedSourceNics, q.NicsJson, resolvedDriverSet);

        var guestVmPath = "/api/vcenter/vm/" + Uri.EscapeDataString(exactVcenterVmId);
        await RequirePoweredOnAsync(authenticatedVcenter, guestVmPath, uuid, ct)
            .ConfigureAwait(false);
        var credentials = new
        {
            type = "USERNAME_PASSWORD",
            user_name = guestUsername,
            password = guestPassword,
            interactive_session = false
        };

        // Approval and staging arbitrate in the same SQLite transaction.
        // Persist the intent before the first guest directory/upload request;
        // interruption after commit is reserved for manual recovery, not replay.
        await using (var stagingTx = await _db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var currentOwner = await _reservation.RequireReservationAsync(queueId, attemptId,
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows, ct)
                .ConfigureAwait(false);
            if (currentOwner.QueueSha256 != owner.QueueSha256 ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId &&
                        (x.Step == StageStep || x.Step == D4SiteTargetPolicy.StagingIntentStep ||
                         x.Step == "NativeWindowsStagingFailed"), ct).ConfigureAwait(false))
                throw new InvalidOperationException("Original staging ownership changed or was already reserved.");
            var policySha = await D4SiteTargetPolicy.FreezeApprovalWithinStagingAsync(
                _db, q, attemptId, ct).ConfigureAwait(false);
            int claimed = await _db.Set<MigrationQueueItem>()
                .Where(x => x.Id == q.Id && x.Status == PreparingStatus &&
                    x.VmId == q.VmId && x.Uuid == q.Uuid &&
                    x.VmxPath == q.VmxPath &&
                    x.DisksJson == q.DisksJson && x.NicsJson == q.NicsJson)
                .ExecuteUpdateAsync(up => up.SetProperty(x => x.Status, StageStatus), ct)
                .ConfigureAwait(false);
            if (claimed != 1)
                throw new InvalidOperationException("A competing worker already claimed Windows guest staging.");
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = q.Id, ServerName = q.Name, Step = D4SiteTargetPolicy.StagingIntentStep,
                Level = "Info", Utc = DateTime.UtcNow,
                Message = "Original Windows staging reserved; site approval frozen before guest writes. No site probe authorized.",
                DataJson = JsonSerializer.Serialize(new D4SiteTargetPolicy.StagingIntent(
                    1, q.Id, attemptId, owner.QueueSha256, policySha))
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await stagingTx.CommitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            // Reuse the existing C:\ProgramData\BareProx parent folder and
            // both known staging directories. Never delete or replace folders.
            // Refresh only the pinned GuestPrep files with original hashes.
            // This does NOT authorize GuestPrep replay or VMware source boot.
            await CreateGuestDirectoryAsync(authenticatedVcenter,
                guestVmPath, credentials, GuestRoot, ct).ConfigureAwait(false);
            await CreateGuestDirectoryAsync(authenticatedVcenter,
                guestVmPath, credentials, Root, ct).ConfigureAwait(false);
            await CreateGuestDirectoryAsync(authenticatedVcenter,
                guestVmPath, credentials, Root + @"\vioscsi", ct)
                .ConfigureAwait(false);

            using var uploadClient = new HttpClient(
                signedTransferHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromMinutes(15)
            };
            foreach (var file in payload.Files)
            {
                ct.ThrowIfCancellationRequested();
                var info = new FileInfo(file.LocalPath);
                if (!info.Exists || info.Length != file.FileLengthBytes)
                    throw new InvalidDataException("Trusted Windows staged source file size changed.");
                using (var inspect = File.OpenRead(file.LocalPath))
                {
                    var hash = Convert.ToHexString(SHA256.HashData(inspect));
                    if (hash != file.Sha256)
                        throw new InvalidDataException("Trusted Windows staged source bytes changed.");
                }
                using var data = File.OpenRead(file.LocalPath);
                await UploadAsync(authenticatedVcenter, uploadClient,
                    guestVmPath, credentials,
                    Root + @"\" + file.GuestRelativePath,
                    data, file.FileLengthBytes, server, ct).ConfigureAwait(false);
            }
            using (var macStream = new MemoryStream(payload.MacMapJson, writable: false))
            {
                await UploadAsync(authenticatedVcenter, uploadClient,
                    guestVmPath, credentials,
                    Root + @"\mac-table.json",
                    macStream, payload.MacMapJson.Length, server, ct)
                    .ConfigureAwait(false);
            }

            await NativeQcow2WindowsStagedPayloadGuard.VerifyAsync(
                authenticatedVcenter, exactVcenterVmId, credentials,
                payload.GuestSha256Manifest, ct,
                legacy: payload.VerifiedWindowsRelease == "Windows Server 2012 R2").ConfigureAwait(false);

            var evidence = new StageEvidence(
                attemptId, q.Id, q.VmId!.Value, exactVcenterVmId,
                uuid, owner.QueueSha256,
                payload.VerifiedWindowsRelease,
                payload.GuestSha256Manifest, DateTimeOffset.UtcNow);

            await using var tx = await _db.Database.BeginTransactionAsync(ct)
                .ConfigureAwait(false);
            int ready = await _db.Set<MigrationQueueItem>().Where(x =>
                    x.Id == q.Id && x.Status == StageStatus &&
                    x.VmId == q.VmId && x.Uuid == q.Uuid &&
                    x.VmxPath == q.VmxPath &&
                    x.DisksJson == q.DisksJson &&
                    x.NicsJson == q.NicsJson)
                .ExecuteUpdateAsync(up =>
                    up.SetProperty(x => x.Status, PreparingStatus), ct)
                .ConfigureAwait(false);
            if (ready != 1)
                throw new InvalidOperationException("Native Windows guest staging queue changed.");
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = q.Id, ServerName = q.Name, Utc = DateTime.UtcNow,
                Step = StageStep, Level = "Info",
                Message = "Seven native Windows GuestPrep assets SHA-256 verified in exact VMware guest.",
                DataJson = JsonSerializer.Serialize(evidence)
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return evidence;
        }
        catch (Exception error)
        {
            _logger.LogError(error,
                "Native Windows guest staging failed; manual recovery of VM {QueueId} required.", queueId);
            try
            {
                await _db.Set<MigrationQueueItem>().Where(x =>
                        x.Id == q.Id && x.Status == StageStatus &&
                        x.VmId == q.VmId && x.Uuid == q.Uuid &&
                        x.VmxPath == q.VmxPath &&
                        x.DisksJson == q.DisksJson &&
                        x.NicsJson == q.NicsJson)
                    .ExecuteUpdateAsync(up => up.SetProperty(x => x.Status, "Failed"),
                        CancellationToken.None).ConfigureAwait(false);
                _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = q.Id, ServerName = q.Name, Utc = DateTime.UtcNow,
                    Step = "NativeWindowsStagingFailed", Level = "Error",
                    Message = "Native Windows staging failed (" + error.GetType().Name +
                        "); manual cleanup/recovery required. No GuestPrep replay or VMware shutdown."
                });
                await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception reportError)
            {
                _logger.LogError(reportError,
                    "Unable to record staging failure for queue {QueueId}", queueId);
            }
            throw;
        }
    }

    /// <summary>
    /// Read back the exact staging manifest used to accept subsequent
    /// native Windows GuestPrep. A caller-supplied alternate manifest may
    /// not substitute for the one actually uploaded.
    /// </summary>
    public async Task<StageEvidence> RequireStagedAsync(
        int queueId, Guid attemptId,
        NativeQcow2WindowsGuestPrepProcessService.Request guestRequest,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guestRequest);
        var claim = await _reservation.RequireReservationAsync(
            queueId, attemptId, NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows, ct)
            .ConfigureAwait(false);
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var rows = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == StageStep)
            .OrderBy(x => x.Utc).ThenBy(x => x.Id)
            .Select(x => x.DataJson).Take(2).ToListAsync(ct)
            .ConfigureAwait(false);
        if (rows.Count != 1 || string.IsNullOrWhiteSpace(rows[0]))
            throw new InvalidDataException("A unique native Windows staged-payload receipt is required.");
        StageEvidence receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<StageEvidence>(rows[0]!) ??
                throw new InvalidDataException("Windows staging receipt is missing.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Windows staging receipt is malformed.", ex);
        }
        if (receipt.AttemptId != attemptId || receipt.QueueId != queue.Id ||
            receipt.VmId != claim.Vmid || receipt.QueueSha256 != claim.QueueSha256 ||
            receipt.VcenterVmId != guestRequest.ExactVcenterVmId ||
            receipt.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(
                guestRequest.ExpectedSourceBiosUuid) ||
            receipt.StagedAtUtc == default ||
            receipt.StagedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException("Native Windows payload receipt mismatches the migration attempt.");
        if (guestRequest.DeferVirtio != (receipt.WindowsRelease == "Windows Server 2012 R2"))
            throw new InvalidDataException("GuestPrep mode differs from the verified staged Windows release.");
        var saved = NativeQcow2WindowsStagedPayloadGuard
            .ValidateManifest(receipt.GuestSha256Manifest, guestRequest.DeferVirtio);
        var supplied = NativeQcow2WindowsStagedPayloadGuard
            .ValidateManifest(guestRequest.StagedPayloadSha256, guestRequest.DeferVirtio);
        if (!saved.SequenceEqual(supplied, StringComparer.Ordinal))
            throw new InvalidDataException("GuestPrep payload manifest differs from staged source receipt.");
        return receipt;
    }

    private static async Task RequirePoweredOnAsync(
        HttpClient client, string vmPath, string expectedBiosUuid,
        CancellationToken ct)
    {
        using var response = await client.GetAsync(vmPath, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("identity", out var identity) ||
            identity.ValueKind != JsonValueKind.Object ||
            !identity.TryGetProperty("bios_uuid", out var id) ||
            id.ValueKind != JsonValueKind.String ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(id.GetString()) != expectedBiosUuid ||
            !root.TryGetProperty("power_state", out var state) ||
            state.ValueKind != JsonValueKind.String ||
            state.GetString() != "POWERED_ON")
            throw new InvalidOperationException("VMware source was not the exact expected powered-on guest.");
    }

    private static async Task CreateGuestDirectoryAsync(
        HttpClient vcenter, string vmPath, object credentials,
        string directory, CancellationToken ct)
    {
        using var json = new StringContent(JsonSerializer.Serialize(new
        {
            credentials, path = directory, create_parents = true
        }), Encoding.UTF8, "application/json");
        using var response = await vcenter.PostAsync(
            vmPath + "/guest/filesystem/directories?action=create",
            json, ct).ConfigureAwait(false);
        // A 400 from this endpoint is not necessarily a bad payload:
        // vCenter also reports ALREADY_EXISTS (old GuestPrep staging) as 400.
        // Distinguish only its documented, bounded error_type, never dump
        // the server's raw response (it can include guest path details).
        // Only an explicit ALREADY_EXISTS result is accepted: VMware does
        // not offer directory overwrite, so no delete/recreate is performed.
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var errorType = await ReadGuestDirectoryErrorTypeAsync(response, ct)
                .ConfigureAwait(false);
            if (errorType == "ALREADY_EXISTS")
                return; // Keep the existing directory; upload only pinned files.
            if (errorType == "INVALID_ARGUMENT")
                throw new InvalidDataException(
                    "VMware rejected the GuestPrep staging directory path (INVALID_ARGUMENT). " +
                    "Manual review required; do not infer that the path already exists.");
            if (errorType == "NOT_ALLOWED_IN_CURRENT_STATE")
                throw new InvalidOperationException(
                    "VMware reported that guest directory creation is not allowed in the current VM state. " +
                    "Manual review required; no automatic retry.");
            if (errorType == "UNSUPPORTED")
                throw new NotSupportedException(
                    "VMware Tools does not support GuestPrep guest directory creation. " +
                    "Manual review required; no automatic retry.");
            throw new InvalidDataException(
                "VMware rejected GuestPrep directory creation (HTTP 400, error type unavailable or unrecognized). " +
                "Inspect original VMware Guest Operations response; never interpret an unknown 400 as ALREADY_EXISTS.");
        }
        response.EnsureSuccessStatusCode();
    }

    // Guest error messages may contain private path and account values.
    // Consume at most 8 KiB; use only the documented vAPI error_type tag.
    private static async Task<string?> ReadGuestDirectoryErrorTypeAsync(
        HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct)
            .ConfigureAwait(false);
        var buffer = new byte[8193];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(count), ct)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            count += read;
        }
        if (count is 0 or >= 8193)
            return null;
        try
        {
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                   json.RootElement.TryGetProperty("error_type", out var type) &&
                   type.ValueKind == JsonValueKind.String
                ? type.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task UploadAsync(
        HttpClient vcenter, HttpClient signedUploadClient,
        string vmPath, object credentials, string guestPath,
        Stream content, long size, Uri server, CancellationToken ct)
    {
        if (size <= 0 || size > 2L * 1024 * 1024 * 1024)
            throw new InvalidDataException("Guest staging upload is empty or oversized.");
        using var request = new StringContent(JsonSerializer.Serialize(new
        {
            credentials,
            spec = new
            {
                path = guestPath,
                // Only the pinned files in the bounded staging manifest are
                // overwritten. Never delete the staging tree or other files.
                attributes = new { size, overwrite = true }
            }
        }), Encoding.UTF8, "application/json");
        using var response = await vcenter.PostAsync(
            vmPath + "/guest/filesystem?action=create", request, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string? raw;
        try
        {
            raw = JsonSerializer.Deserialize<string>(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("vCenter Guest Operations returned invalid upload URL.", ex);
        }
        if (raw is null)
            throw new InvalidDataException("vCenter Guest Operations did not provide an upload URL.");
        // Maintain the existing legacy vCenter '*' placeholder semantics.
        if (raw.Contains("https://*/", StringComparison.Ordinal))
            raw = raw.Replace("https://*/", "https://" + server.Authority + "/",
                StringComparison.Ordinal);
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(url.UserInfo))
            throw new InvalidDataException("vCenter returned an unsafe signed guest upload URL.");
        // NEVER forward the vmware-api-session-id or guest credentials to the
        // ESXi transfer URL. The upload client has no session headers.
        using var data = new StreamContent(content);
        data.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var uploaded = await signedUploadClient.PutAsync(url, data, ct)
            .ConfigureAwait(false);
        uploaded.EnsureSuccessStatusCode();
    }
}
