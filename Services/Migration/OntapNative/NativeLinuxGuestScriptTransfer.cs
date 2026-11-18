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

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Stages the generated, attempt-bound Linux GuestPrep script via the original
/// guest's VMware signed filesystem transport instead of sending tens of KiB
/// of Base64 script through guest/processes?action=create.
/// The caller MUST have committed its one-way preparation intent already.
/// Upload, independently download, then launch the original process ONCE.
/// Any uncertain transfer or launch fails closed; no retry/overwrite.
/// </summary>
internal static class NativeLinuxGuestScriptTransfer
{
    // The in-guest verified script is passed once to /bin/sh -c; stay below
    // Linux's per-argument MAX_ARG_STRLEN (normally 128 KiB), with headroom.
    private const int MaximumScriptBytes = 96 * 1024;
    internal sealed record Staged(string GuestPath, string Sha256, int Bytes);

    internal static async Task<Staged> StageOnceAsync(
        HttpClient vcenter, HttpClientHandler transferHandler,
        object credentials, string exactVmId, string nonce,
        string generatedScript, bool allowUntrustedCertificate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(vcenter);
        ArgumentNullException.ThrowIfNull(transferHandler);
        ArgumentNullException.ThrowIfNull(credentials);
        NativeWindowsSignedGuestTransferPolicy.Require(
            transferHandler, allowUntrustedCertificate);

        if (vcenter.BaseAddress is not { Scheme: "https" } origin ||
            origin.AbsolutePath != "/" || origin.UserInfo.Length != 0 ||
            origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
            !vcenter.DefaultRequestHeaders.Contains("vmware-api-session-id") ||
            string.IsNullOrEmpty(exactVmId) || exactVmId.Length > 128 ||
            exactVmId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
            nonce.Length != 32 || nonce.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')) ||
            string.IsNullOrWhiteSpace(generatedScript))
            throw new InvalidDataException(
                "Changed-MAC Linux script staging requires exact guest identity and authenticated signed transfer.");

        // A shell command substitution strips trailing newlines. Upload the
        // same exact bytes that the short in-guest wrapper will hash and execute
        // from a single captured shell variable, avoiding file TOCTOU.
        var normalized = generatedScript.ReplaceLineEndings("\n").TrimEnd('\n');
        var payload = Encoding.UTF8.GetBytes(normalized);
        if (payload.Length is < 1 or > MaximumScriptBytes ||
            normalized.IndexOf('\0') >= 0)
            throw new InvalidDataException("Changed-MAC Linux script size is outside fixed staging bounds.");
        var digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var guestPath = "/var/tmp/bareprox-native-" + nonce + ".sh";
        var vmPath = "/api/vcenter/vm/" + exactVmId;

        using var transfer = new HttpClient(transferHandler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromMinutes(5)
        };

        async Task<Uri> SignedUrlAsync(bool upload)
        {
            object request = upload
                ? new { credentials, spec = new {
                    path = guestPath, attributes = new {
                        size = payload.Length, overwrite = false
                    }
                }}
                : new { credentials, spec = new { path = guestPath } };
            using var body = new StringContent(
                JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
            using var response = await vcenter.PostAsync(
                vmPath + "/guest/filesystem?action=create", body, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new IOException(
                    "vCenter refused signed Linux GuestPrep script transfer (HTTP " +
                    (int)response.StatusCode + "); the original attempt requires review.");
            var rawJson = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (rawJson.Length > 8192)
                throw new InvalidDataException("Linux GuestPrep signed transfer response is oversized.");
            string? raw;
            try { raw = JsonSerializer.Deserialize<string>(rawJson); }
            catch (JsonException error) {
                throw new InvalidDataException("Invalid signed Linux script transfer URL.", error);
            }
            if (raw?.Contains("https://*/", StringComparison.Ordinal) == true)
                raw = raw.Replace("https://*/", "https://" + origin.Authority + "/",
                    StringComparison.Ordinal);
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 ||
                url.Fragment.Length != 0)
                throw new InvalidDataException("Unsafe signed Linux script transfer destination.");
            return url;
        }

        // VMware must create this exact nonce-bound path without overwrite.
        // An ambiguous result is retained, NEVER replayed or overwritten.
        var uploadUrl = await SignedUrlAsync(upload: true).ConfigureAwait(false);
        using (var data = new ByteArrayContent(payload))
        {
            data.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var uploaded = await transfer.PutAsync(uploadUrl, data, ct)
                .ConfigureAwait(false);
            if (!uploaded.IsSuccessStatusCode)
                throw new IOException(
                    "Linux GuestPrep script upload was not independently accepted; no retry.");
        }

        // Check the original guest's bytes, not only VMware's PUT status.
        var readUrl = await SignedUrlAsync(upload: false).ConfigureAwait(false);
        using (var response = await transfer.GetAsync(
                   readUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                   .ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode ||
                response.Content.Headers.ContentLength is long length &&
                length != payload.Length)
                throw new InvalidDataException(
                    "Linux GuestPrep script staging readback is unavailable or has the wrong length.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct)
                .ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[8192];
            long total = 0;
            while (true)
            {
                var count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (count == 0) break;
                total = checked(total + count);
                if (total > payload.Length)
                    throw new InvalidDataException("Linux GuestPrep staged script readback is oversized.");
                hash.AppendData(buffer, 0, count);
            }
            if (total != payload.Length ||
                !CryptographicOperations.FixedTimeEquals(
                    hash.GetHashAndReset(), Convert.FromHexString(digest)))
                throw new InvalidDataException(
                    "Linux GuestPrep staged script did not match the generated original bytes.");
        }
        return new Staged(guestPath, digest, payload.Length);
    }

    /// <summary>
    /// Checks exact captured bytes inside the original guest and executes
    /// those bytes, not a separately reopened, possibly swapped file.
    /// Only the digest, nonce-bound path and fixed shell code cross process
    /// creation. No command or credential text is logged by BareProx.
    /// </summary>
    internal static string CheckedExecutionArguments(Staged staged)
    {
        if (staged.GuestPath.Length != "/var/tmp/bareprox-native-".Length + 32 + 3 ||
            !staged.GuestPath.StartsWith("/var/tmp/bareprox-native-", StringComparison.Ordinal) ||
            !staged.GuestPath.EndsWith(".sh", StringComparison.Ordinal) ||
            staged.GuestPath.Skip("/var/tmp/bareprox-native-".Length).Take(32)
                .Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')) ||
            staged.Sha256.Length != 64 ||
            staged.Sha256.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')) ||
            staged.Bytes is < 1 or > MaximumScriptBytes)
            throw new InvalidDataException("Changed-MAC staged script evidence is invalid.");

        // All interpolated fields above have fixed, canonical syntax.
        // POSIX shell substitution strips only newline bytes (none staged).
        // The in-memory digest protects against guest-file swaps.
        return "-c 'set -eu; [ -d /var/tmp ] && [ ! -L /var/tmp ] || exit 72; " +
            "bp_path=" + staged.GuestPath + "; " +
            "[ -f \"$bp_path\" ] && [ ! -L \"$bp_path\" ] || exit 72; " +
            "command -v sha256sum >/dev/null 2>&1 || exit 72; " +
            "bp_script=$(cat \"$bp_path\") || exit 72; " +
            "[ -n \"$bp_script\" ] || exit 72; " +
            "bp_sum=$(printf %s \"$bp_script\" | sha256sum) || exit 72; " +
            "[ \"$bp_sum\" = \"" + staged.Sha256 + "  -\" ] || exit 72; " +
            "exec /bin/sh -c \"$bp_script\"'";
    }
}
