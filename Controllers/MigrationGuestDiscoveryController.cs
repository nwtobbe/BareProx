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

using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BareProx.Services;
using BareProx.Services.Migration;
using Microsoft.AspNetCore.Mvc;

namespace BareProx.Controllers;

public sealed partial class MigrationGuestController
{
    public sealed class DiscoverRequest
    {
        public string VerificationToken { get; set; } = "";
        public string BiosUuid { get; set; } = "";
    }

    [HttpPost("Discover")]
    [ValidateAntiForgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Discover([FromBody] DiscoverRequest? input,
        [FromServices] VCenterSettingsStore settings,
        [FromServices] IEncryptionService encryption,
        [FromServices] GuestVerificationStore proofs,
        [FromServices] ILogger<MigrationGuestController> logger, CancellationToken ct)
    {
        if (!proofs.Available)
            return StatusCode(503, new GuestDiscoveryOutcome(false, "DedicatedMigrationDatabaseUnavailable"));
        if (input is null || VerifiedGuestProof.Hash(input.VerificationToken) is null || UuidKey(input.BiosUuid).Length != 32)
            return BadRequest(new GuestDiscoveryOutcome(false, "InvalidDiscoveryRequest"));
        var identity = VerifiedGuestProof.Actor(User, HttpContext);
        if (identity.Length == 0) return Forbid();
        var access = await proofs.BeginDiscoveryAsync(input.VerificationToken, input.BiosUuid, identity, ct);
        if (access is null)
            return Conflict(new GuestDiscoveryOutcome(false, "VerificationExpiredOrDiscoveryAlreadyStarted"));
        GuestDiscoveryOutcome outcome;
        try
        {
            outcome = await CollectDiscoveryAsync(input, identity, access, settings, encryption, proofs, ct);
        }
        catch (OperationCanceledException)
        {
            outcome = new(false, "DiscoveryCancelledOrTimedOut");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or
            IOException or CryptographicException or FormatException or Microsoft.Data.Sqlite.SqliteException)
        {
            outcome = new(false, "DiscoveryUnavailableVerifyAgain");
        }
        // Even failed/stale/expired requests leave durable outcome evidence.
        // Client disconnect must not prevent this bounded server-side write.
        using var persistence = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { outcome = await proofs.FinishAsync(access, identity, outcome, persistence.Token); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or Microsoft.EntityFrameworkCore.DbUpdateException or
            InvalidOperationException or OperationCanceledException)
        {
            // Keep prior intent/PID rows; never return an unpersisted receipt.
            logger.LogWarning("Guest inventory request {RequestId}: final persistence unavailable; no replay authorized.", HttpContext.TraceIdentifier);
            return StatusCode(503, new GuestDiscoveryOutcome(false, "DiscoveryPersistenceUnavailable"));
        }
        logger.LogInformation("Guest inventory request {RequestId}: {Code}; failed stage {FailedStage}; cleanup {CleanupStatus}.",
            HttpContext.TraceIdentifier, outcome.Code, outcome.FailedStage ?? "None", outcome.CleanupWarning ?? "NotRequiredOrComplete");
        return Ok(outcome);
    }

    private static async Task<GuestDiscoveryOutcome> CollectDiscoveryAsync(DiscoverRequest input, string identity,
        VerifiedGuestProof.DiscoveryAccess access, VCenterSettingsStore settings, IEncryptionService encryption,
        GuestVerificationStore proofs, CancellationToken ct)
    {
        using var requestDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var remaining = access.ExpiresAtUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return new(false, "VerificationExpired");
        requestDeadline.CancelAfter(remaining < TimeSpan.FromSeconds(120) ? remaining : TimeSpan.FromSeconds(120));
        var requestToken = requestDeadline.Token;
        var config = await settings.ReadAsync(requestToken);
        if (VerifiedGuestProof.SettingsFingerprint(config) != access.Context.SettingsFingerprint)
            return new(false, "VcenterSettingsChangedVerifyAgain");
        if (!Uri.TryCreate(access.Context.VcenterAuthority, UriKind.Absolute, out var server) ||
            server.Scheme != Uri.UriSchemeHttps || server.UserInfo.Length != 0 ||
            server.AbsolutePath != "/" || server.Query.Length != 0 || server.Fragment.Length != 0)
            return new(false, "InvalidVcenterContext");
        using var apiHandler = DiscoveryHttpHandler(config.AllowUntrustedCertificate);
        using var transferHandler = DiscoveryHttpHandler(config.AllowUntrustedCertificate);
        using var api = new HttpClient(apiHandler) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(120) };
        using var transfer = new HttpClient(transferHandler) { Timeout = TimeSpan.FromSeconds(120) };
        using var login = new HttpRequestMessage(HttpMethod.Post, "/api/session");
        login.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(
            Encoding.UTF8.GetBytes(config.Username + ":" + encryption.Decrypt(config.EncryptedPassword))));
        using var loggedIn = await api.SendAsync(login, HttpCompletionOption.ResponseHeadersRead, requestToken);
        if (!loggedIn.IsSuccessStatusCode) return new(false, "VcenterSessionUnavailable");
        var session = JsonSerializer.Deserialize<string>(await GuestDiscoveryService.ReadBoundedAsync(loggedIn, 8192, requestToken));
        if (string.IsNullOrWhiteSpace(session)) return new(false, "VcenterSessionUnavailable");
        api.DefaultRequestHeaders.TryAddWithoutValidation("vmware-api-session-id", session);
        try
        {
            return await GuestDiscoveryService.RunAsync(api, transfer, access, encryption.Decrypt(access.EncryptedPassword),
                token => proofs.IsCurrentAsync(input.VerificationToken, input.BiosUuid, identity, token),
                (stage, pid, directory, token) => proofs.ProgressAsync(access, stage, pid, directory, token), requestToken);
        }
        finally
        {
            using var logoutDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { using var logout = await api.DeleteAsync("/api/session", logoutDeadline.Token); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
        }
    }

    private static HttpClientHandler DiscoveryHttpHandler(bool allowUntrusted)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (allowUntrusted) handler.ServerCertificateCustomValidationCallback =
            HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        return handler;
    }
}
