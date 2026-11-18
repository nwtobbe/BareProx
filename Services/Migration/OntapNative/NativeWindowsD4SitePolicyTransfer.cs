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
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Services.Migration.Planning;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Dormant D4 one-shot Windows Guest Operations upload and SIGNED read-back
/// of a nonce-bound, server-approved site-target policy. This never probes a
/// TCP endpoint, edits a NIC, runs GuestPrep, or accepts guest-reported hashes.
/// The caller MUST persist a unique original-attempt one-way intent before
/// invoking this class. Unknown transfer outcomes cannot be retried.
/// </summary>
internal static class NativeWindowsD4SitePolicyTransfer
{
    private const string Staging = @"C:\ProgramData\BareProx\Staging";
    private const int MinimumBytes = 64;
    private const int MaximumBytes = 8192;

    internal sealed record Receipt(
        string VcenterVmId, string BiosUuid, string NetworkNonce,
        string ArtifactSha256, int ByteCount, string OriginalMacMapSha256,
        string SourceNicInventorySha256, int SourceNicCount, DateTimeOffset VerifiedUtc);

    internal static async Task<Receipt> UploadAndReadbackOnceAsync(
        HttpClient authenticatedVcenter, HttpClientHandler signedTransferHandler,
        NativeQcow2WindowsGuestPrepProcessService.Request request,
        string networkNonce, D4SiteTargetPolicy.GuestArtifact artifact,
        string originalPinnedMacMapSha256, string originalPinnedSourceSha256,
        string originalPinnedSourceNicInventorySha256, int originalPinnedSourceNicCount,
        Action<byte[]> verifyOriginalSignedMacMap, CancellationToken ct,
        bool allowUntrustedCertificate = false)
    {
        ArgumentNullException.ThrowIfNull(authenticatedVcenter);
        ArgumentNullException.ThrowIfNull(signedTransferHandler);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(verifyOriginalSignedMacMap);
        if (originalPinnedSourceNicCount is < 1 or > 32 ||
            !ValidSha(originalPinnedSourceSha256) || !ValidSha(originalPinnedSourceNicInventorySha256))
            throw new InvalidDataException("Original source inventory and capture fingerprints are required.");
        static bool ValidSha(string? value) => value is { Length: 64 } &&
            value.All(c => Uri.IsHexDigit(c) && !char.IsLower(c));
        if (originalPinnedMacMapSha256 is null ||
            originalPinnedMacMapSha256.Length != 64 ||
            originalPinnedMacMapSha256.Any(c =>
                !Uri.IsHexDigit(c) || char.IsLower(c)))
            throw new InvalidDataException(
                "Original signed MAC mapping SHA-256 is required.");
        NativeWindowsSignedGuestTransferPolicy.Require(
            signedTransferHandler, allowUntrustedCertificate);

        var vcenterBase = authenticatedVcenter.BaseAddress;
        if (vcenterBase is null || vcenterBase.Scheme != Uri.UriSchemeHttps ||
            vcenterBase.AbsolutePath != "/" ||
            vcenterBase.UserInfo.Length != 0 ||
            vcenterBase.Query.Length != 0 ||
            vcenterBase.Fragment.Length != 0 ||
            !authenticatedVcenter.DefaultRequestHeaders.Contains("vmware-api-session-id"))
            throw new InvalidOperationException(
                "D4 site policy transfer needs an authenticated HTTPS vCenter session.");
        if (request.ExactVcenterVmId is null ||
            request.ExactVcenterVmId.Length is < 1 or > 128 ||
            request.ExactVcenterVmId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
            string.IsNullOrWhiteSpace(request.GuestUsername) ||
            string.IsNullOrWhiteSpace(request.GuestPassword) ||
            request.Timeout < TimeSpan.FromMinutes(2) ||
            request.Timeout > TimeSpan.FromMinutes(120) ||
            networkNonce.Length != 32 ||
            networkNonce.Any(c => !Uri.IsHexDigit(c) || char.IsUpper(c)) ||
            artifact.FileName != "d4-site-targets-" + networkNonce + ".json" ||
            artifact.Bytes is null || artifact.Bytes.Length is < MinimumBytes or > MaximumBytes ||
            artifact.Sha256 is null || artifact.Sha256.Length != 64 ||
            artifact.Sha256.Any(c => !Uri.IsHexDigit(c) || char.IsLower(c)) ||
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(artifact.Bytes), Convert.FromHexString(artifact.Sha256)))
            throw new InvalidDataException(
                "Original D4 site policy artifact identity or size is invalid.");

        var uuid = NativeVmwarePowerGuard.NormalizeBiosUuid(
            request.ExpectedSourceBiosUuid);
        var vmPath = "/api/vcenter/vm/" +
            Uri.EscapeDataString(request.ExactVcenterVmId);
        var guestPath = Staging + @"\" + artifact.FileName;
        var credentials = new
        {
            type = "USERNAME_PASSWORD",
            user_name = request.GuestUsername,
            password = request.GuestPassword,
            interactive_session = false
        };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(request.Timeout);
        var token = linked.Token;

        async Task RequireOriginalVmOnAsync()
        {
            using var response = await authenticatedVcenter.GetAsync(vmPath, token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(token)
                    .ConfigureAwait(false));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("identity", out var identity) ||
                identity.ValueKind != JsonValueKind.Object ||
                !identity.TryGetProperty("bios_uuid", out var bios) ||
                bios.ValueKind != JsonValueKind.String ||
                NativeVmwarePowerGuard.NormalizeBiosUuid(bios.GetString()) != uuid ||
                !root.TryGetProperty("power_state", out var power) ||
                power.ValueKind != JsonValueKind.String ||
                power.GetString() != "POWERED_ON")
                throw new InvalidDataException(
                    "D4 site policy target VMware VMID, BIOS UUID or powered-on state differs.");
        }

        Uri RequireSignedUrl(string body)
        {
            if (body.Length is < 8 or > 8192)
                throw new InvalidDataException("D4 signed transfer URL response is malformed.");
            string? signed;
            try { signed = JsonSerializer.Deserialize<string>(body); }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    "D4 signed transfer URL JSON is malformed.", ex);
            }
            if (string.IsNullOrWhiteSpace(signed))
                throw new InvalidDataException("D4 signed transfer URL missing.");
            if (signed.Contains("https://*/", StringComparison.Ordinal))
                signed = signed.Replace("https://*/",
                    "https://" + vcenterBase.Authority + "/",
                    StringComparison.Ordinal);
            if (!Uri.TryCreate(signed, UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(url.UserInfo) ||
                !string.IsNullOrEmpty(url.Fragment) ||
                url.AbsolutePath.Length is < 2 or > 1024)
                throw new InvalidDataException("D4 signed transfer URL unsafe.");
            return url;
        }

        await RequireOriginalVmOnAsync().ConfigureAwait(false);
        await NativeQcow2WindowsStagedPayloadGuard.VerifyAsync(
            authenticatedVcenter, request.ExactVcenterVmId, credentials,
            request.StagedPayloadSha256, token).ConfigureAwait(false);

        using var signedClient = new HttpClient(
            signedTransferHandler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        // Source capture and map must BOTH be the original signed bytes.
        // No NIC values or signed URLs are persisted in the migration journal.
        async Task<byte[]> ReadOriginalFileAsync(string fileName, int minimum, int maximum)
        {
            using var spec = new StringContent(JsonSerializer.Serialize(new
            {
                credentials, spec = new { path = Staging + @"\" + fileName }
            }), Encoding.UTF8, "application/json");
            using var response = await authenticatedVcenter.PostAsync(
                vmPath + "/guest/filesystem?action=create", spec, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var signed = RequireSignedUrl(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            using var downloaded = await signedClient.GetAsync(signed,
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            downloaded.EnsureSuccessStatusCode();
            if (downloaded.Content.Headers.ContentLength is long length && (length < minimum || length > maximum))
                throw new InvalidDataException("D4 original source evidence byte length is unsupported.");
            await using var stream = await downloaded.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var data = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                if (data.Length + read > maximum) throw new InvalidDataException("D4 source evidence exceeded bounds.");
                data.Write(buffer, 0, read);
            }
            if (data.Length < minimum) throw new InvalidDataException("D4 original source evidence is truncated.");
            return data.ToArray();
        }
        var originalSource = await ReadOriginalFileAsync(
            "d4-source-network-" + networkNonce + ".json", 64, 8_388_608).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(originalSource),
                Convert.FromHexString(originalPinnedSourceSha256)))
            throw new InvalidDataException("D4 signed source NIC bytes differ from the original capture.");
        var originalMap = await ReadOriginalFileAsync("mac-table.json", 2, 65_536).ConfigureAwait(false);
        if (originalMap.Length < 2 ||
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(originalMap),
                Convert.FromHexString(originalPinnedMacMapSha256)))
            throw new InvalidDataException(
                "Original signed guest MAC map bytes differ from the migration fingerprint.");
        var sourceMacs = await D4SourceNicOwnership.ReadVcenterMacsAsync(
            authenticatedVcenter, request.ExactVcenterVmId, token).ConfigureAwait(false);
        var ownership = D4SourceNicOwnership.Verify(originalSource, originalMap, sourceMacs);
        if (ownership.InventorySha256 != originalPinnedSourceNicInventorySha256 ||
            ownership.NicCount != originalPinnedSourceNicCount)
            throw new InvalidDataException("D4 source hardware inventory changed since original signed capture.");
        verifyOriginalSignedMacMap(originalMap);
        await RequireOriginalVmOnAsync().ConfigureAwait(false);

        // 'overwrite=false': a previous/uncertain attempt is a hard failure.
        // The caller's SQLite intent must have committed BEFORE this POST.
        using (var body = new StringContent(JsonSerializer.Serialize(new
        {
            credentials,
            spec = new
            {
                path = guestPath,
                attributes = new
                {
                    size = artifact.Bytes.Length,
                    overwrite = false
                }
            }
        }), Encoding.UTF8, "application/json"))
        using (var result = await authenticatedVcenter.PostAsync(
            vmPath + "/guest/filesystem?action=create", body, token)
            .ConfigureAwait(false))
        {
            result.EnsureSuccessStatusCode();
            var url = RequireSignedUrl(
                await result.Content.ReadAsStringAsync(token)
                    .ConfigureAwait(false));
            using var data = new ByteArrayContent(artifact.Bytes);
            data.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var uploaded = await signedClient.PutAsync(url, data, token)
                .ConfigureAwait(false);
            uploaded.EnsureSuccessStatusCode();
        }

        await RequireOriginalVmOnAsync().ConfigureAwait(false);

        // Signed GET: read actual guest file bytes, not metadata or a digest
        // supplied by the guest/ESXi. This GET is a single request, no replay.
        byte[] readback;
        using (var body = new StringContent(JsonSerializer.Serialize(new
        {
            credentials,
            spec = new { path = guestPath }
        }), Encoding.UTF8, "application/json"))
        using (var response = await authenticatedVcenter.PostAsync(
            vmPath + "/guest/filesystem?action=create", body, token)
            .ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            var signedUrl = RequireSignedUrl(
                await response.Content.ReadAsStringAsync(token)
                    .ConfigureAwait(false));
            using var downloaded = await signedClient.GetAsync(
                signedUrl, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            downloaded.EnsureSuccessStatusCode();
            if (downloaded.Content.Headers.ContentLength is long size &&
                size != artifact.Bytes.Length)
                throw new InvalidDataException(
                    "D4 guest site-policy read-back length differs from approved artifact.");
            await using var stream = await downloaded.Content
                .ReadAsStreamAsync(token).ConfigureAwait(false);
            using var content = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(), token)
                    .ConfigureAwait(false);
                if (count == 0) break;
                if (content.Length + count > artifact.Bytes.Length)
                    throw new InvalidDataException(
                        "D4 guest site-policy read-back is oversized.");
                await content.WriteAsync(buffer.AsMemory(0, count), token)
                    .ConfigureAwait(false);
            }
            if (content.Length != artifact.Bytes.Length)
                throw new InvalidDataException(
                    "D4 guest site-policy read-back was incomplete.");
            readback = content.ToArray();
        }

        if (!CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(readback),
                Convert.FromHexString(artifact.Sha256)) ||
            !CryptographicOperations.FixedTimeEquals(
                readback, artifact.Bytes))
            throw new InvalidDataException(
                "D4 guest site-policy exact read-back did not match the original approved file.");

        await NativeQcow2WindowsStagedPayloadGuard.VerifyAsync(
            authenticatedVcenter, request.ExactVcenterVmId, credentials,
            request.StagedPayloadSha256, token).ConfigureAwait(false);
        await RequireOriginalVmOnAsync().ConfigureAwait(false);

        return new Receipt(
            request.ExactVcenterVmId, uuid, networkNonce,
            artifact.Sha256, artifact.Bytes.Length,
            originalPinnedMacMapSha256, ownership.InventorySha256, ownership.NicCount, DateTimeOffset.UtcNow);
    }
}
