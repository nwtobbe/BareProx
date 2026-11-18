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
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using BareProx.Services;
using BareProx.Services.Migration;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Read-only vCenter source power guard for native ONTAP cutovers. The exact
/// vCenter VM ID AND BIOS UUID must match: names are never sufficient.
/// Every call queries the live VMware power state. No power-state inference
/// from a VMX file, GuestPrep result, or earlier queue snapshot is allowed.
/// </summary>
public sealed class NativeVmwarePowerGuard
{
    private readonly VCenterSettingsStore _settings;
    private readonly IEncryptionService _encryption;

    public NativeVmwarePowerGuard(
        VCenterSettingsStore settings,
        IEncryptionService encryption)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _encryption = encryption ?? throw new ArgumentNullException(nameof(encryption));
    }

    public static string NormalizeBiosUuid(string? value)
    {
        var hex = new string((value ?? "").Where(Uri.IsHexDigit).ToArray());
        if (hex.Length != 32)
            throw new InvalidOperationException("Expected source VM BIOS UUID is invalid.");
        return hex.ToLowerInvariant();
    }

    public Task AssertPoweredOffAsync(
        string exactVcenterVmId,
        string expectedBiosUuid,
        CancellationToken ct) => AssertPoweredOffAsync(exactVcenterVmId, expectedBiosUuid, null, ct);

    internal async Task AssertPoweredOffAsync(
        string exactVcenterVmId,
        string expectedBiosUuid,
        string? expectedAuthority,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(exactVcenterVmId) ||
            exactVcenterVmId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new ArgumentException("An exact vCenter VM identifier is required.");
        var expected = NormalizeBiosUuid(expectedBiosUuid);
        var cfg = await _settings.ReadAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(cfg.Server) ||
            string.IsNullOrWhiteSpace(cfg.Username) ||
            string.IsNullOrWhiteSpace(cfg.EncryptedPassword))
            throw new InvalidOperationException("vCenter credentials are not configured.");

        var server = cfg.Server.Trim();
        if (!server.Contains("://", StringComparison.Ordinal))
            server = "https://" + server;
        if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Invalid vCenter REST endpoint.");
        if (expectedAuthority is not null &&
            !string.Equals(uri.GetLeftPart(UriPartial.Authority), expectedAuthority, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The configured vCenter changed during Revert.");

        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        };
        if (cfg.AllowUntrustedCertificate)
            handler.ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        using var client = new HttpClient(handler)
        {
            BaseAddress = uri,
            Timeout = TimeSpan.FromSeconds(35)
        };
        var password = _encryption.Decrypt(cfg.EncryptedPassword);
        // A name-resolution failure happens before the request reaches vCenter.
        // Retry only that failure class, never an uncertain session POST or a
        // non-DNS HTTP error. Construct a fresh HttpRequestMessage per attempt.
        var authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(
                Encoding.UTF8.GetBytes(cfg.Username + ":" + password)));
        string? token;
        using (var loginResult = await MigrationDnsRetry.RunAsync(
            async retryCt =>
            {
                using var login = new HttpRequestMessage(HttpMethod.Post, "/api/session");
                login.Headers.Authorization = authorization;
                return await client.SendAsync(login, retryCt).ConfigureAwait(false);
            }, ct).ConfigureAwait(false))
        {
            loginResult.EnsureSuccessStatusCode();
            token = JsonSerializer.Deserialize<string>(
                await loginResult.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("vCenter did not return a session token.");
        }
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "vmware-api-session-id", token);

        try
        {
            // Bounded retries on transient read-only vCenter failures;
            // every response must still confirm the
            // EXACT vCenter VM ID, BIOS UUID, and live POWERED_OFF state.
            using var response = await MigrationHttpReadRetry.GetAsync(
                client, "/api/vcenter/vm/" + Uri.EscapeDataString(exactVcenterVmId),
                ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = json.RootElement;
            var identity = root.GetProperty("identity").GetProperty("bios_uuid").GetString();
            var actual = NormalizeBiosUuid(identity);
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
                throw new InvalidOperationException("vCenter VM BIOS UUID changed or VM ID is incorrect.");
            var power = root.GetProperty("power_state").GetString();
            if (!string.Equals(power, "POWERED_OFF", StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "VMware source is not confirmed POWERED_OFF; refusing QCOW2 cutover.");
        }
        finally
        {
            using var logout = new HttpRequestMessage(HttpMethod.Delete, "/api/session");
            try
            {
                using var result = await client.SendAsync(logout,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
        }
    }
}
