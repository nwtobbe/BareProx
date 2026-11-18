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

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using BareProx.Services.Migration.Planning;
using BareProx.Services.Migration.OntapNative;

namespace BareProx.Services.Migration;

// Proof values only travel to/from the authenticated browser. The database
// stores their hash and is the sole authority across requests and restarts.
public static class VerifiedGuestProof
{
    public sealed record VerifiedCredentials(string Username, string EncryptedPassword,
        string SessionHash, DiscoveryContext Context,
        NativeQcow2GuestOsAttestationService.Receipt? Attestation = null,
        string? CredentialFingerprint = null)
    {
        public override string ToString() => "[verified guest credentials redacted]";
    }
    public sealed record DiscoveryContext(string VcenterAuthority, string VcenterVmId,
        string SettingsFingerprint, GuestPrepProvider Provider);
    internal sealed record DiscoveryAccess(string VmUuid, string Username, string EncryptedPassword,
        DateTimeOffset ExpiresAtUtc, DiscoveryContext Context, string RunId, string Nonce)
    {
        public override string ToString() => "[guest discovery credentials redacted]";
    }

    internal static string Normalize(string? uuid) =>
        new string((uuid ?? "").Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
    internal static string? Hash(string? token) => token is { Length: 64 } && token.All(Uri.IsHexDigit)
        ? Convert.ToHexString(SHA256.HashData(Convert.FromHexString(token))) : null;
    internal static string Actor(ClaimsPrincipal user, Microsoft.AspNetCore.Http.HttpContext? request = null)
    {
        if (user.Identity?.IsAuthenticated == true)
        {
            var id = user.FindFirst(ClaimTypes.NameIdentifier);
            return id is not null && id.Value.Length > 0
                ? "id:" + JsonSerializer.Serialize(new { issuer = id.Issuer, subject = id.Value })
                : user.Identity.Name is { Length: > 0 } name ? "name:" + name : "";
        }
#if DEBUG
        // The existing DEBUG default authorization policy intentionally allows
        // a developer to open BareProx without signing in. D3 originally
        // rejected these requests with Forbid() (HTTP 403) before ever
        // contacting VMware. Scope the development-only actor to the browser's
        // antiforgery cookie, which MVC validates on Verify, Discover and
        // QueueEdit. QueueAdd separately requires the unguessable guest proof
        // for automatic jobs and is intentionally exempt from antiforgery.
        // Never persist the raw cookie: only a one-way SHA-256 digest.
        // Do not use a process-wide "debug" actor shared by all browsers.
        if (request is not null)
        {
            var tokens = request.Request.Cookies
                .Where(pair =>
                    pair.Key.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(pair.Value))
                .Take(2).ToArray();
            if (tokens.Length == 1)
            {
                var digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(tokens[0].Value));
                return "development-antiforgery:" + Convert.ToHexString(digest);
            }
        }
#endif
        return "";
    }
    internal static string SettingsFingerprint(VCenterSettingsStore.StoredSettings settings) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            settings.Server, settings.Username, settings.EncryptedPassword, settings.AllowUntrustedCertificate
        })));
}
