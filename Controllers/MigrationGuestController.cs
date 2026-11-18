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

using BareProx.Services;
using BareProx.Services.Migration;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.Planning;
using BareProx.Services.Migration.Planning.Templates;
using BareProx.Services.Migration.Safety;
using BareProx.Services.Security;
using BareProx.Models;
using System.IO;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace BareProx.Controllers;

/// <summary>Read-only Windows credential test using VMware Guest Operations.</summary>

[Route("Migration/Guest")]
[Authorize]
public sealed partial class MigrationGuestController : Controller
{
    public sealed class VerifyRequest
    {
        public string Name { get; set; } = "";
        public string BiosUuid { get; set; } = "";
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";
        public bool StreamProgress { get; set; }
        public Guid? TemplateId { get; set; }
        public int? TemplateVersion { get; set; }
        public int? QueueItemId { get; set; }
    }

    private static string UuidKey(string? v)
    {
        var chars = new string((v ?? "").Where(Uri.IsHexDigit).ToArray());
        return chars.Length == 32 ? chars.ToLowerInvariant() : "";
    }

    [HttpPost("Verify")]
    [ValidateAntiForgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> Verify(
        [FromBody] VerifyRequest input,
        [FromServices] VCenterSettingsStore settings,
        [FromServices] IEncryptionService encryption,
        [FromServices] GuestVerificationStore proofs,
        [FromServices] NativeQcow2GuestOsAttestationService osAttestation,
        [FromServices] ILogger<MigrationGuestController> logger,
        CancellationToken ct) =>
        VerifyWithProgressAsync(input, settings, encryption, proofs, osAttestation, logger,
            linux: false, ct);

    /// <summary>
    /// A separate Linux-native proof endpoint. Exactly the same single-use
    /// queue credential token binding applies, but the fixed guest-side
    /// Linux OS-release process must also attest a supported distribution.
    /// </summary>
    [HttpPost("VerifyLinux")]
    [ValidateAntiForgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> VerifyLinux(
        [FromBody] VerifyRequest input,
        [FromServices] VCenterSettingsStore settings,
        [FromServices] IEncryptionService encryption,
        [FromServices] GuestVerificationStore proofs,
        [FromServices] NativeQcow2GuestOsAttestationService osAttestation,
        [FromServices] ILogger<MigrationGuestController> logger,
        CancellationToken ct) =>
        VerifyWithProgressAsync(input, settings, encryption, proofs, osAttestation, logger,
            linux: true, ct);

    private async Task<IActionResult> VerifyCore(
        VerifyRequest input,
        VCenterSettingsStore settings,
        IEncryptionService encryption,
        GuestVerificationStore proofs,
        NativeQcow2GuestOsAttestationService osAttestation,
        ILogger<MigrationGuestController> logger,
        bool linux, CancellationToken ct, Func<string, Task>? reportProgress = null)
    {
        if (!proofs.Available)
            return StatusCode(503, new { ok = false, message =
                "Guest Prep requires an available dedicated migration database. Existing queued jobs retain their saved workflow." });
        var actor = VerifiedGuestProof.Actor(User, HttpContext);
        if (actor.Length == 0) return Forbid();
        if (input is not null && (input.TemplateId.HasValue || input.TemplateVersion.HasValue))
        {
            if (User.Identity?.IsAuthenticated != true) return Forbid();
            // Saved template credentials require the normal authenticated
            // Identity principal in both development and release.
            if (input.TemplateId is null || input.TemplateId == Guid.Empty || input.TemplateVersion is null or < 1 ||
                !string.IsNullOrEmpty(input.Password))
                return BadRequest(new { ok = false, message = "Choose either saved template credentials or a typed password." });
            var features = HttpContext.RequestServices.GetRequiredService<BareProx.Services.Features.IFeatureService>();
            if (!await features.IsEnabledAsync("ExperimentalExtra", ct)) return NotFound();
            var templates = HttpContext.RequestServices.GetRequiredService<MigrationTemplateStore>();
            // Removing or replacing saved credentials in a new revision must
            // prevent a stale browser from using an older revision's password.
            var template = await templates.ReadAsync(input.TemplateId.Value, null, ct);
            if (template?.Version != input.TemplateVersion)
                return Conflict(new { ok = false, message = "The template changed. Apply its latest version before using saved credentials." });
            if (template is null || !template.IsSelective || template.MigrationMode != "Automatic" ||
                template.GuestFamily != (linux ? "Linux" : "Windows") || !template.UseSavedCredentials ||
                template.GuestUsername != input.Username || string.IsNullOrEmpty(template.EncryptedGuestPassword))
                return BadRequest(new { ok = false, message = "Saved credentials are unavailable for this guest. Choose the template again or type credentials." });
            try { input.Password = encryption.Decrypt(template.EncryptedGuestPassword); }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException or ArgumentException)
            {
                return BadRequest(new { ok = false, message = "Saved template credentials could not be read. Edit the template and save its password again." });
            }
        }
        if (linux && !NativeLinuxGuestSudoPolicy.IsValidUsername(input?.Username))
            return BadRequest(new { ok = false,
                message = "Enter a valid Linux account name (root or a local account with non-interactive sudo)." });
        if (input == null || (input.QueueItemId is null && string.IsNullOrWhiteSpace(input.Name)) ||
            UuidKey(input.BiosUuid).Length != 32 || string.IsNullOrWhiteSpace(input.Username) ||
            string.IsNullOrEmpty(input.Password))
            return BadRequest(new { ok = false, message = "VM identity and guest credentials are required." });
        if (input.QueueItemId is int queueId)
        {
            var store = HttpContext.RequestServices.GetRequiredService<MigrationStoreDbContext>();
            var queued = await store.Db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == queueId, ct);
            if (queued is null ||
                (queued.Status != "AutomationPending" &&
                 !await MigrationController.CanReverifyRejectedCredentialsAsync(store.Db, queueId, ct)) ||
                (queued.OsType == "l26") != linux ||
                UuidKey(queued.Uuid) != UuidKey(input.BiosUuid))
                return Conflict(new { ok = false, message =
                    "The original automatic queue entry changed or started. Reload it before changing credentials." });
        }
        var config = await settings.ReadAsync(ct);
        if (string.IsNullOrWhiteSpace(config.Server) || string.IsNullOrWhiteSpace(config.Username) ||
            string.IsNullOrWhiteSpace(config.EncryptedPassword))
            return Ok(new { ok = false, message = "vCenter settings or credentials are missing." });

        var server = config.Server.Trim();
        if (!server.Contains("://", StringComparison.Ordinal)) server = "https://" + server;
        if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return BadRequest(new { ok = false, message = "Invalid vCenter server URL." });

        string stage = "vCenter session";
        if (reportProgress is not null) await reportProgress(stage);
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            if (config.AllowUntrustedCertificate)
                handler.ServerCertificateCustomValidationCallback =
                    HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            using var client = new HttpClient(handler) {
                BaseAddress = uri, Timeout = linux ? TimeSpan.FromMinutes(7) : TimeSpan.FromSeconds(40)
            };
            using (var login = new HttpRequestMessage(HttpMethod.Post, "/api/session"))
            {
                var vcPassword = encryption.Decrypt(config.EncryptedPassword);
                login.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(
                    Encoding.UTF8.GetBytes(config.Username + ":" + vcPassword)));
                using var response = await client.SendAsync(login, ct);
                if (!response.IsSuccessStatusCode)
                    return Ok(new { ok = false, message = "Could not authenticate with vCenter. Check the configured vCenter service credentials." });
                var token = JsonSerializer.Deserialize<string>(await response.Content.ReadAsStringAsync(ct));
                if (string.IsNullOrWhiteSpace(token))
                    return Ok(new { ok = false, message = "No vCenter session token was returned." });
                client.DefaultRequestHeaders.TryAddWithoutValidation("vmware-api-session-id", token);
            }
            try
            {
                stage = "vCenter VM inventory";
                if (reportProgress is not null) await reportProgress(stage);
                using var listResponse = await client.GetAsync("/api/vcenter/vm", ct);
                if (!listResponse.IsSuccessStatusCode)
                    return Ok(new { ok = false, message = "Cannot read vCenter VM inventory." });
                using var list = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync(ct));
                if (list.RootElement.ValueKind != JsonValueKind.Array)
                    return Ok(new { ok = false, message = "Unexpected vCenter inventory response." });
                var matches = new List<string>();
                List<SourceNicNetwork> matchedNics = [];
                foreach (var vm in list.RootElement.EnumerateArray())
                {
                    if (!vm.TryGetProperty("vm", out var id)) continue;
                    if (!string.IsNullOrWhiteSpace(input.Name) &&
                        (!vm.TryGetProperty("name", out var name) ||
                         !string.Equals(name.GetString(), input.Name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var vmId = id.GetString();
                    if (string.IsNullOrWhiteSpace(vmId)) continue;
                    stage = "vCenter VM identity";
                    if (reportProgress is not null) await reportProgress(stage);
                    using var detailResponse = await client.GetAsync(
                        "/api/vcenter/vm/" + Uri.EscapeDataString(vmId), ct);
                    if (!detailResponse.IsSuccessStatusCode) continue;
                    using var detail = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync(ct));
                    var root = detail.RootElement;
                    if (!root.TryGetProperty("identity", out var identity) ||
                        !identity.TryGetProperty("bios_uuid", out var biosUuid) ||
                        UuidKey(biosUuid.GetString()) != UuidKey(input.BiosUuid)) continue;
                    if (!root.TryGetProperty("power_state", out var power) ||
                        !string.Equals(power.GetString(), "POWERED_ON", StringComparison.OrdinalIgnoreCase))
                        return Ok(new { ok = false, message = "Source VM must be powered on to verify guest credentials." });
                    matches.Add(vmId);
                    matchedNics = ReadNicNetworks(root);
                }
                if (matches.Count != 1)
                    return Ok(new { ok = false, message = "The source VM could not be uniquely matched in vCenter." });
                stage = "VMware Guest Operations";
                if (reportProgress is not null) await reportProgress(stage);
                // The actual guest process attests both Windows builds and
                // Linux releases. A successful filesystem list or VMX hint
                // cannot establish release or privileges.
                var receipt = await osAttestation.VerifyAsync(
                    client,
                    new NativeQcow2GuestOsAttestationService.Request(
                        matches[0], input.BiosUuid,
                        linux ? NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux :
                            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows,
                        input.Username, input.Password, TimeSpan.FromMinutes(5)),
                    ct, reportProgress is null ? null : async (message, token) =>
                    {
                        stage = message;
                        await reportProgress(message);
                    }, captureToolsIdentity: true);
                var linuxPrivileges = receipt.Privileges;
                var verifiedLinuxRelease = receipt.VerifiedRelease;
                if (linux)
                {
                    if (receipt.Family != NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux ||
                        receipt.GuestProcessId <= 0 ||
                        linuxPrivileges is null ||
                        !linuxPrivileges.RootShellVerified ||
                        ((linuxPrivileges.Mode is "Sudo" or "SudoPassword") && linuxPrivileges.ShutdownCommandAuthorized != true) ||
                        string.IsNullOrWhiteSpace(receipt.VerifiedRelease))
                        return Ok(new { ok = false, message =
                            "Guest could not independently attest a supported Linux release." });
                    // VMware's OS label/raw ID is not release evidence. Offer
                    // verification like other Linux guests, then require the
                    // exact release bundle before issuing a new queue proof.
                    // Existing queued credential replacement is unchanged.
                    if (input.QueueItemId is null &&
                        RhelOfflineBundleStore.VerifiedRhelMajor(verifiedLinuxRelease) is string rhelMajor)
                    {
                        stage = "Checking RHEL " + rhelMajor + " offline packages";
                        if (reportProgress is not null) await reportProgress(stage);
                        if (!RhelOfflineBundleStore.HasUploadedBundle(rhelMajor))
                            return Ok(new { ok = false, message =
                                "RHEL " + rhelMajor + " offline packages are missing. Automatic migration is unavailable for this VM. " +
                                "Upload or acquire the matching packages in Settings → Migration → Linux offline packages, then verify again.",
                                verifiedRelease = verifiedLinuxRelease, stage });
                    }
                }
                // Resolve display-only names before saving a credential proof so
                // leaving the page during a network read does not issue one.
                var sourceNetworks = await ResolveNetworkNamesAsync(client, matchedNics, logger, ct);
                ct.ThrowIfCancellationRequested();
                stage = "guest verification database proof";
                if (reportProgress is not null) await reportProgress(stage);
                var proof = await proofs.IssueAsync(input.BiosUuid, input.Username, actor,
                    encryption.Encrypt(input.Password),
                    new VerifiedGuestProof.DiscoveryContext(uri.GetLeftPart(UriPartial.Authority),
                        matches[0], VerifiedGuestProof.SettingsFingerprint(config),
                        linux ? GuestPrepProvider.Linux : GuestPrepProvider.Windows), receipt, ct);
                return Ok(new {
                    ok = true,
                    message = linux
                        ? "Linux guest credentials, required privileges and supported OS release verified through VMware Tools."
                        : "Windows guest credentials and supported OS release verified through VMware Tools.",
                    privileges = linuxPrivileges,
                    verifiedRelease = receipt.VerifiedRelease,
                    resolvedDriverSet = linux ? null : NativeQcow2WindowsPayloadManifestBuilder.ResolveDriverSet(receipt.VerifiedRelease),
                    resolvedLinuxBundle = linux ? NativeLinuxOfflineBundleTransfer.ResolveBundle(receipt.VerifiedRelease) : null,
                    verificationToken = proof.Token,
                    expiresAtUtc = proof.ExpiresAtUtc,
                    sourceNetworks
                });
            }
            finally
            {
                await CloseVCenterSessionAsync(client);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is OperationCanceledException or NativeGuestInspectionTimeoutException)
        {
            logger.LogWarning("Guest verification timed out at {Stage}; request {Trace}.",
                stage, HttpContext.TraceIdentifier);
            return Ok(new { ok = false, message = "Guest verification timed out while checking " + stage + ".",
                stage, requestId = HttpContext.TraceIdentifier });
        }
        catch (NativeQcow2GuestOsAttestationService.GuestSudoUnavailableException ex)
        {
            // Shutdown privilege is checked by sudo -l; shutdown is NEVER
            // executed here. Root-shell proof is actual read-only execution.
            var shellVerified = ex.Requirement == "Shutdown";
            logger.LogWarning("Linux guest sudo {Requirement} not verified at {Stage}; request {Trace}.",
                ex.Requirement, stage, HttpContext.TraceIdentifier);
            return Ok(new { ok = false,
                message = shellVerified
                    ? "The account authenticated and root execution succeeded, but sudo policy did not authorize the exact shutdown command. Check the account's existing sudo privileges; no shutdown was attempted."
                    : "The Linux account authenticated, but neither passwordless sudo nor password-based sudo using the account password could execute a root shell. Check existing sudo rights, account password and any terminal restrictions.",
                privileges = new {
                    mode = "Sudo",
                    rootShellVerified = shellVerified,
                    shutdownCommandAuthorized = shellVerified ? (bool?)false : null
                },
                stage = "GuestOperations", requestId = HttpContext.TraceIdentifier });
        }
        catch (NativeQcow2GuestOsAttestationService.GuestProcessHttpException ex)
        {
            // The VM inventory/session calls have already passed. Only this
            // typed failure comes from the guest process create/status calls.
            // Keep guest secrets and raw vCenter responses out of the UI/log.
            var guestCode = (int)ex.StatusCode;
            var explanation = guestCode switch
            {
                401 => linux
                    ? "VMware Guest Operations rejected the Linux account password. Check the account credentials and vmtoolsd/PAM guest authentication; SSH keys or sudo access do not replace guest password authentication."
                    : "VMware Guest Operations rejected the Windows guest credentials.",
                403 => "Guest process execution was denied. Check vCenter GuestOperations.Execute privileges and whether the guest permits the requested executable.",
                400 => "VMware Guest Operations rejected or does not support the guest process request.",
                404 => "The VMware VM or guest process could no longer be found.",
                500 => "VMware reported a problem starting or checking the guest process.",
                503 => "VMware Tools is unavailable or not running in the guest.",
                _ => "VMware Guest Operations could not verify guest access."
            };
            logger.LogWarning("Guest process {Operation} rejected at {Stage}: vCenter HTTP {Status}; request {Trace}.",
                ex.Operation, stage, guestCode, HttpContext.TraceIdentifier);
            return Ok(new { ok = false, message = explanation + " vCenter HTTP " + guestCode + ".",
                stage = "GuestOperations", vcenterStatus = guestCode });
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or
            InvalidOperationException or InvalidDataException or NotSupportedException or
            TimeoutException or System.Security.Cryptography.CryptographicException or
            DbUpdateException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Full exception belongs only in server logs. Avoid guest names,
            // usernames, passwords or raw vCenter response bodies in UI.
            logger.LogError(ex, "Guest verification failed at {Stage}; request {Trace}.",
                stage, HttpContext.TraceIdentifier);
            return Ok(new { ok = false,
                message = "Guest verification failed while checking " + stage +
                    " (" + ex.GetType().Name + "). Check the BareProx server log.",
                stage, requestId = HttpContext.TraceIdentifier });
        }
    }

    public sealed class SourceNetworksRequest
    {
        public string Name { get; set; } = "";
        public string BiosUuid { get; set; } = "";
        public bool IncludeStatus { get; set; }
    }

    /// <summary>
    /// Read-only source network lookup, with optional live power and VMware Tools status.
    /// Uses the saved vCenter service account and an exact VM name and BIOS UUID match.
    /// No guest access or datastore scan is performed.
    /// </summary>
    [HttpPost("SourceNetworks")]
    [ValidateAntiForgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> SourceNetworks(
        [FromBody] SourceNetworksRequest input,
        [FromServices] VCenterSettingsStore settings,
        [FromServices] IEncryptionService encryption,
        [FromServices] ILogger<MigrationGuestController> logger,
        CancellationToken ct)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 256 ||
            UuidKey(input.BiosUuid).Length != 32)
            return BadRequest(new { ok = false, message = "VM name and BIOS UUID are required." });
        try
        {
            var config = await settings.ReadAsync(ct);
            if (string.IsNullOrWhiteSpace(config.Server) || string.IsNullOrWhiteSpace(config.Username) ||
                string.IsNullOrWhiteSpace(config.EncryptedPassword))
                return Ok(new { ok = false, configured = false, sourceNetworks = Array.Empty<object>(),
                    message = "Configure vCenter in Migration settings to refresh VMware status and networks." });
            var server = config.Server.Trim();
            if (!server.Contains("://", StringComparison.Ordinal)) server = "https://" + server;
            if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) ||
                uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
                return Ok(new { ok = false, configured = true, sourceNetworks = Array.Empty<object>() });

            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(TimeSpan.FromSeconds(30));

            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            if (config.AllowUntrustedCertificate)
                handler.ServerCertificateCustomValidationCallback =
                    HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            using var client = new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = uri, Timeout = TimeSpan.FromSeconds(30)
            };
            var authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(
                Encoding.UTF8.GetBytes(config.Username + ":" + encryption.Decrypt(config.EncryptedPassword))));
            // Session creation can be repeated only when DNS failed before delivery.
            using (var response = await MigrationDnsRetry.RunAsync(async token =>
            {
                using var login = new HttpRequestMessage(HttpMethod.Post, "/api/session");
                login.Headers.Authorization = authorization;
                return await client.SendAsync(login, token);
            }, bounded.Token))
            {
                if (!response.IsSuccessStatusCode)
                    return Ok(new { ok = false, configured = true, sourceNetworks = Array.Empty<object>() });
                var token = JsonSerializer.Deserialize<string>(await response.Content.ReadAsStringAsync(bounded.Token));
                if (string.IsNullOrWhiteSpace(token))
                    return Ok(new { ok = false, configured = true, sourceNetworks = Array.Empty<object>() });
                client.DefaultRequestHeaders.TryAddWithoutValidation("vmware-api-session-id", token);
            }
            try
            {
                var readTimeout = TimeSpan.FromSeconds(5);
                using var listResponse = await MigrationHttpReadRetry.GetAsync(client,
                    "/api/vcenter/vm?names=" + Uri.EscapeDataString(input.Name.Trim()),
                    bounded.Token, requestTimeout: readTimeout);
                if (!listResponse.IsSuccessStatusCode)
                    return Ok(new { ok = false, configured = true, sourceNetworks = Array.Empty<object>() });
                using var list = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync(bounded.Token));
                if (list.RootElement.ValueKind != JsonValueKind.Array)
                    return Ok(new { ok = false, configured = true, sourceNetworks = Array.Empty<object>() });
                if (input.IncludeStatus && list.RootElement.GetArrayLength() > 16)
                    return Conflict(new { ok = false, message = "Too many vCenter matches for this VM name." });
                var matches = new List<(string VmId, string Power, List<SourceNicNetwork> Nics)>();
                foreach (var vm in list.RootElement.EnumerateArray().Take(16))
                {
                    if (!vm.TryGetProperty("name", out var name) ||
                        !string.Equals(name.GetString(), input.Name.Trim(), StringComparison.OrdinalIgnoreCase) ||
                        !vm.TryGetProperty("vm", out var id) || string.IsNullOrWhiteSpace(id.GetString()))
                        continue;
                    var vmId = id.GetString()!;
                    using var detailResponse = await MigrationHttpReadRetry.GetAsync(client,
                        "/api/vcenter/vm/" + Uri.EscapeDataString(vmId),
                        bounded.Token, requestTimeout: readTimeout);
                    if (!detailResponse.IsSuccessStatusCode)
                    {
                        if (input.IncludeStatus)
                            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                                new { ok = false, message = "Could not confirm the matching VM in vCenter." });
                        continue;
                    }
                    using var detail = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync(bounded.Token));
                    if (!detail.RootElement.TryGetProperty("identity", out var identity) ||
                        !identity.TryGetProperty("bios_uuid", out var biosUuid) ||
                        UuidKey(biosUuid.GetString()) != UuidKey(input.BiosUuid))
                        continue;
                    var power = detail.RootElement.TryGetProperty("power_state", out var state) &&
                        state.ValueKind == JsonValueKind.String ? state.GetString() ?? "Unknown" : "Unknown";
                    matches.Add((vmId, power, ReadNicNetworks(detail.RootElement)));
                }
                // Power, Tools and network details must come from the same exact VM.
                if (matches.Count != 1)
                    return Ok(new { ok = false, configured = true, sourceNetworks = Array.Empty<object>(),
                        message = "vCenter did not return one VM matching this name and BIOS UUID." });

                var match = matches[0];
                var networks = ResolveNetworkNamesAsync(client, match.Nics, logger, bounded.Token);
                if (!input.IncludeStatus)
                    return Ok(new { ok = true, configured = true, sourceNetworks = await networks });

                var tools = ReadSourceToolsStatusAsync(client, match.VmId, logger, bounded.Token);
                await Task.WhenAll(networks, tools);
                return Ok(new { ok = true, configured = true, powerStatus = match.Power,
                    vmwareToolsStatus = await tools, sourceNetworks = await networks });
            }
            finally
            {
                await CloseVCenterSessionAsync(client);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return GuestRequestCanceled(logger, "source network lookup");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or
            System.Security.Cryptography.CryptographicException or FormatException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "vCenter source network lookup failed; request {Trace}.", HttpContext.TraceIdentifier);
            return Ok(new { ok = false, configured = true, sourceNetworks = Array.Empty<object>() });
        }
    }

    private static async Task<string> ReadSourceToolsStatusAsync(HttpClient client, string vmId,
        ILogger logger, CancellationToken ct)
    {
        try
        {
            using var response = await MigrationHttpReadRetry.GetAsync(client,
                "/api/vcenter/vm/" + Uri.EscapeDataString(vmId) + "/tools", ct,
                requestTimeout: TimeSpan.FromSeconds(5));
            if (response.IsSuccessStatusCode)
            {
                using var detail = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (detail.RootElement.TryGetProperty("run_state", out var state) &&
                    state.ValueKind == JsonValueKind.String)
                    return state.GetString() ?? "Unknown";
            }
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException ||
            error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogDebug(error, "vCenter source Tools status was unavailable.");
        }
        return "Unknown";
    }

    private IActionResult GuestRequestCanceled(ILogger<MigrationGuestController> logger, string operation)
    {
        logger.LogDebug("Client canceled guest {Operation}; request {Trace}.",
            operation, HttpContext.TraceIdentifier);
        if (!Response.HasStarted)
            return StatusCode(StatusCodes.Status499ClientClosedRequest);

        OperatorAuditTrail.SetOutcome(HttpContext, "Request canceled");
        return new EmptyResult();
    }

    private static async Task CloseVCenterSessionAsync(HttpClient client)
    {
        // Allow only a short cleanup request after the editor disconnects.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { using var logout = await client.DeleteAsync("/api/session", timeout.Token); }
        catch (HttpRequestException) { }
        catch (OperationCanceledException) { }
    }

    private sealed record SourceNicNetwork(string Mac, string Network, string? Type, string? Name);

    private static readonly System.Text.RegularExpressions.Regex NetworkIdPattern =
        new(@"\A[A-Za-z0-9._:-]{1,128}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static string? CleanName(string? value)
    {
        var text = new string((value ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length == 0 ? null : text.Length > 256 ? text[..256] : text;
    }

    // NIC MAC -> backing network ID from the vCenter VM details. vCenter's
    // /api returns nics as an object map; older shapes use key/value arrays.
    private static List<SourceNicNetwork> ReadNicNetworks(JsonElement vm)
    {
        var result = new List<SourceNicNetwork>();
        if (!vm.TryGetProperty("nics", out var nics)) return result;
        var items = nics.ValueKind switch
        {
            JsonValueKind.Object => nics.EnumerateObject().Select(p => p.Value).ToList(),
            JsonValueKind.Array => nics.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("value", out var v) ? v : e).ToList(),
            _ => new List<JsonElement>()
        };
        foreach (var nic in items.Take(32))
        {
            if (nic.ValueKind != JsonValueKind.Object ||
                !nic.TryGetProperty("mac_address", out var mac) || mac.ValueKind != JsonValueKind.String ||
                !nic.TryGetProperty("backing", out var backing) || backing.ValueKind != JsonValueKind.Object ||
                !backing.TryGetProperty("network", out var network) || network.ValueKind != JsonValueKind.String ||
                !NetworkIdPattern.IsMatch(network.GetString() ?? ""))
                continue;
            var type = backing.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var name = backing.TryGetProperty("network_name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            result.Add(new SourceNicNetwork(mac.GetString()!, network.GetString()!, type, CleanName(name)));
        }
        return result;
    }

    // Best effort, read-only, for the source inventory and wizard. Any failure
    // returns what the VM details already named; Verify itself never fails.
    private static async Task<List<object>> ResolveNetworkNamesAsync(HttpClient client,
        List<SourceNicNetwork> nics, ILogger logger, CancellationToken ct)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var ids = nics.Select(x => x.Network).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count > 0)
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var query = string.Join("&", ids.Select(id => "networks=" + Uri.EscapeDataString(id)));
                using var response = await MigrationHttpReadRetry.GetAsync(client,
                    "/api/vcenter/network?" + query, bounded.Token, requestTimeout: TimeSpan.FromSeconds(3));
                if (response.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(bounded.Token),
                        new JsonDocumentOptions { MaxDepth = 8 });
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in doc.RootElement.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object &&
                                item.TryGetProperty("network", out var id) && id.ValueKind == JsonValueKind.String &&
                                item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                                CleanName(name.GetString()) is { } clean)
                                names[id.GetString()!] = clean;
                        }
                    }
                }
                else
                {
                    logger.LogDebug("vCenter network name lookup returned HTTP {Status}.", (int)response.StatusCode);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "vCenter network name lookup failed; source networks stay as read from the VMX.");
            }
        }
        return nics
            .Select(x => (x.Mac, x.Network, x.Type, Name: names.GetValueOrDefault(x.Network) ?? x.Name))
            .Where(x => x.Name is not null)
            .Select(x => (object)new { mac = x.Mac, network = x.Network, type = x.Type, name = x.Name })
            .ToList();
    }
}
