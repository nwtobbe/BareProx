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
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using BareProx.Services;
using BareProx.Services.Migration;
using Microsoft.Extensions.Caching.Memory;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// DORMANT session source for exclusive native dispatch. It never runs
/// GuestPrep, changes VMware snapshots, or touches Proxmox/ONTAP.
/// </summary>
public sealed class NativeQcow2AuthenticatedVcenterSessionFactory
{
    private static readonly SemaphoreSlim RevertInventoryProbeGate = new(1, 1);
    private readonly VCenterSettingsStore _settings;
    private readonly IEncryptionService _encryption;
    public NativeQcow2AuthenticatedVcenterSessionFactory(
        VCenterSettingsStore settings, IEncryptionService encryption)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _encryption = encryption ?? throw new ArgumentNullException(nameof(encryption));
    }

    public sealed class Session : IAsyncDisposable
    {
        private readonly HttpClient _http;
        private readonly HttpClientHandler _handler;
        private readonly string _settingsFingerprint;
        private bool _disposed;

        internal Session(HttpClient http, HttpClientHandler handler, string settingsFingerprint)
        {
            _http = http;
            _handler = handler;
            _settingsFingerprint = settingsFingerprint;
        }
        internal string SettingsFingerprint => _settingsFingerprint;
        public HttpClient Client => !_disposed ? _http :
            throw new ObjectDisposedException(nameof(Session));

        public Task<string> RequireExactPoweredOnVmAsync(MigrationQueueItem queued, CancellationToken ct) =>
            RequireExactPoweredOnVmAsync(queued, savedPlan: null, ct);

        internal Task<string> RequireExactPoweredOnVmAsync(
            MigrationQueueItem queued, MigrationGuestPrepPlanRevision? savedPlan, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(queued);
            return RequireExactVmAsync(queued, queued.Name ?? "", true, ct, savedPlan: savedPlan);
        }

        public Task<string> RequireExactPoweredOffVmAsync(MigrationQueueItem queued,
            string pinnedSourceName, CancellationToken ct) => RequireExactVmAsync(queued, pinnedSourceName, false, ct);

        /// <summary>Read-only VMware Tools status for the exact resolved vCenter VM.</summary>
        public async Task RequireRunningToolsAsync(string exactVmId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(exactVmId) ||
                exactVmId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                throw new InvalidDataException("VMware Tools check requires an exact vCenter VM ID.");
            using var response = await MigrationHttpReadRetry.GetAsync(
                Client, "/api/vcenter/vm/" + Uri.EscapeDataString(exactVmId) + "/tools",
                ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("run_state", out var state) ||
                state.ValueKind != JsonValueKind.String ||
                state.GetString() != "RUNNING")
                throw new InvalidOperationException(
                    "Automatic migration requires VMware Tools to be RUNNING and accessible.");
        }

        // Revert validates the sealed manifest and Manual plan separately.
        // Only the independently verified BIOS UUID enters inventory lookup.
        internal Task<string> ResolvePoweredOffRevertVmAsync(string biosUuid, CancellationToken ct) =>
            ResolveExactVmAsync(NativeVmwarePowerGuard.NormalizeBiosUuid(biosUuid), poweredOn: false, ct);

        // Only Revert may accept inventory absence; errors are never absence.
        internal async Task<string?> ResolveRevertInventoryAsync(string biosUuid, string? savedVmId, CancellationToken ct)
        {
            var expected = NativeVmwarePowerGuard.NormalizeBiosUuid(biosUuid);
            if (!string.IsNullOrWhiteSpace(savedVmId))
            {
                if (!IsValidVmId(savedVmId))
                    throw new InvalidDataException("Saved VMware identity is invalid.");
                using var response = await MigrationHttpReadRetry.GetAsync(Client,
                    "/api/vcenter/vm/" + Uri.EscapeDataString(savedVmId), ct);
                if (response.StatusCode != HttpStatusCode.NotFound)
                {
                    response.EnsureSuccessStatusCode();
                    using var detail = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    var root = detail.RootElement;
                    if (NativeVmwarePowerGuard.NormalizeBiosUuid(root.GetProperty("identity").GetProperty("bios_uuid").GetString()) != expected)
                        throw new InvalidDataException("Saved VMware VM ID belongs to another BIOS UUID.");
                    RequirePowerState(root, false);
                    return savedVmId;
                }
            }
            using var inventory = await ReadVmInventoryAsync(ct);
            if (inventory.RootElement.GetArrayLength() >= 4000)
                throw new InvalidDataException("VMware inventory is too large to establish absence.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? match = null;
            foreach (var vm in inventory.RootElement.EnumerateArray())
            {
                var id = vm.GetProperty("vm").GetString();
                if (id is null || !IsValidVmId(id) || !seen.Add(id))
                    throw new InvalidDataException("VMware inventory contains an invalid or duplicate identity.");
                using var response = await MigrationHttpReadRetry.GetAsync(Client,
                    "/api/vcenter/vm/" + Uri.EscapeDataString(id), ct);
                response.EnsureSuccessStatusCode();
                using var detail = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var root = detail.RootElement;
                if (NativeVmwarePowerGuard.NormalizeBiosUuid(root.GetProperty("identity").GetProperty("bios_uuid").GetString()) != expected)
                    continue;
                if (match is not null)
                    throw new InvalidDataException("Multiple VMware VMs match the source BIOS UUID.");
                RequirePowerState(root, false);
                match = id;
            }
            return match;
        }

        private async Task<string> RequireExactVmAsync(
            MigrationQueueItem queued, string sourceName, bool poweredOn, CancellationToken ct,
            MigrationGuestPrepPlanRevision? savedPlan = null)
        {
            ArgumentNullException.ThrowIfNull(queued);
            if ((poweredOn
                    ? !((queued.Status == "AutomationPending" && queued.NativeQcow2SelectedAtQueue) ||
                        (queued.Status is "AutomationStaging" or "AutomationStaged" &&
                         !queued.NativeQcow2SelectedAtQueue))
                    : queued.Status is not ("Processing" or "Queued") ||
                      queued.NativeQcow2SelectedAtQueue) ||
                string.IsNullOrWhiteSpace(queued.VmxPath))
                throw new InvalidDataException(
                    "Native vCenter selection requires an untouched, native-selected queued source.");
            var expected = NativeVmwarePowerGuard.NormalizeBiosUuid(queued.Uuid);
            var savedVmId = await TryResolveSavedVmAsync(savedPlan, expected, poweredOn, ct)
                .ConfigureAwait(false);
            return savedVmId ?? await ResolveExactVmAsync(expected, poweredOn, ct).ConfigureAwait(false);
        }

        private async Task<string?> TryResolveSavedVmAsync(
            MigrationGuestPrepPlanRevision? plan, string expected, bool poweredOn, CancellationToken ct)
        {
            if (plan is null || plan.VcenterVmId is not { } vmId || !IsValidVmId(vmId) ||
                !string.Equals(plan.VcenterAuthority, Client.BaseAddress!.GetLeftPart(UriPartial.Authority),
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(plan.SettingsFingerprint, _settingsFingerprint, StringComparison.Ordinal))
                return null;

            // Guest verification pinned this object ID on this vCenter. Confirm
            // its current identity and power before using it for guest operations.
            using var response = await MigrationHttpReadRetry.GetAsync(
                Client, "/api/vcenter/vm/" + Uri.EscapeDataString(vmId), ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            response.EnsureSuccessStatusCode();
            using var detail = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = detail.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("identity", out var identity) || identity.ValueKind != JsonValueKind.Object ||
                !identity.TryGetProperty("bios_uuid", out var uuid) || uuid.ValueKind != JsonValueKind.String ||
                VerifiedGuestProof.Normalize(uuid.GetString()) != expected)
                return null;

            RequirePowerState(root, poweredOn);
            return vmId;
        }

        internal async Task<JsonDocument> ReadVmInventoryAsync(CancellationToken ct)
        {
            using var response = await MigrationHttpReadRetry.GetAsync(
                Client, "/api/vcenter/vm", ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var list = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (list.RootElement.ValueKind == JsonValueKind.Array) return list;
            list.Dispose();
            throw new InvalidDataException("vCenter VM inventory is not an array.");
        }

        private async Task<string> ResolveExactVmAsync(string expected, bool poweredOn, CancellationToken ct)
        {
            using var list = await ReadVmInventoryAsync(ct).ConfigureAwait(false);
            var matched = new List<string>();
            foreach (var vm in list.RootElement.EnumerateArray())
            {
                if (vm.ValueKind != JsonValueKind.Object ||
                    // Display names are mutable and may differ from the
                    // user-selected Proxmox destination name. The pinned BIOS
                    // UUID must match exactly one VM in vCenter instead.
                    !vm.TryGetProperty("vm", out var id) ||
                    id.ValueKind != JsonValueKind.String)
                    continue;
                var vmId = id.GetString();
                if (vmId is null || !IsValidVmId(vmId))
                    continue;
                using var detailResponse = await MigrationHttpReadRetry.GetAsync(
                    Client, "/api/vcenter/vm/" + Uri.EscapeDataString(vmId), ct)
                    .ConfigureAwait(false);
                detailResponse.EnsureSuccessStatusCode();
                using var detail = JsonDocument.Parse(
                    await detailResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                var root = detail.RootElement;
                if (!root.TryGetProperty("identity", out var identity) ||
                    !identity.TryGetProperty("bios_uuid", out var uuid) ||
                    uuid.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("vCenter source BIOS UUID unavailable.");
                if (NativeVmwarePowerGuard.NormalizeBiosUuid(uuid.GetString()) != expected)
                    continue;
                RequirePowerState(root, poweredOn);
                matched.Add(vmId);
            }
            if (matched.Count != 1)
                throw new InvalidDataException(
                    "Pinned VMware BIOS UUID must resolve to exactly one vCenter VM in the required power state.");
            return matched[0];
        }

        private static bool IsValidVmId(string vmId) =>
            vmId.Length is > 0 and <= 128 &&
            vmId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

        private static void RequirePowerState(JsonElement vm, bool poweredOn)
        {
            if (!vm.TryGetProperty("power_state", out var power) ||
                power.ValueKind != JsonValueKind.String ||
                power.GetString() != (poweredOn ? "POWERED_ON" : "POWERED_OFF"))
                throw new InvalidOperationException(
                    "The matching VMware source does not have the required power state.");
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/session");
                using var response = await _http.SendAsync(
                    request, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or
                TaskCanceledException or InvalidOperationException)
            {
                // Never disclose bearer session tokens, signed URLs or passwords.
            }
            finally
            {
                _http.Dispose();
                _handler.Dispose();
            }
        }
    }

    internal async Task<bool> CanReadInventoryForRevertAsync(IMemoryCache cache, CancellationToken ct)
    {
        var cfg = await _settings.ReadAsync(ct).ConfigureAwait(false);
        if (!HasLoginSettings(cfg)) return false;

        // A queue can refresh several Revert candidates concurrently. Share
        // one short-lived probe per credential and TLS configuration.
        var key = (nameof(CanReadInventoryForRevertAsync), VerifiedGuestProof.SettingsFingerprint(cfg));
        if (cache.TryGetValue(key, out bool available)) return available;
        await RevertInventoryProbeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (cache.TryGetValue(key, out available)) return available;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await using var session = await OpenAsync(cfg, deadline.Token).ConfigureAwait(false);
                using var inventory = await session.ReadVmInventoryAsync(deadline.Token).ConfigureAwait(false);
                available = true;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                available = false;
            }
            ct.ThrowIfCancellationRequested();
            cache.Set(key, available, TimeSpan.FromSeconds(15));
            return available;
        }
        finally { RevertInventoryProbeGate.Release(); }
    }

    private static bool HasLoginSettings(VCenterSettingsStore.StoredSettings cfg) =>
        !string.IsNullOrWhiteSpace(cfg.Server) && !string.IsNullOrWhiteSpace(cfg.Username) &&
        !string.IsNullOrWhiteSpace(cfg.EncryptedPassword);

    public async Task<Session> OpenAsync(CancellationToken ct) =>
        await OpenAsync(await _settings.ReadAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    internal async Task<Session> OpenAsync(VCenterSettingsStore.StoredSettings cfg, CancellationToken ct)
    {
        if (!HasLoginSettings(cfg))
            throw new InvalidOperationException("Native vCenter credentials are not configured.");
        var raw = cfg.Server.Contains("://", StringComparison.Ordinal)
            ? cfg.Server : "https://" + cfg.Server;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(uri.UserInfo) || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0)
            throw new InvalidDataException("Invalid configured vCenter HTTPS endpoint.");
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false,
            UseDefaultCredentials = false, PreAuthenticate = false
        };
        if (cfg.AllowUntrustedCertificate)
            handler.ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        var http = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = uri, Timeout = TimeSpan.FromSeconds(50)
        };
        try
        {
            var password = _encryption.Decrypt(cfg.EncryptedPassword);
            if (string.IsNullOrEmpty(password))
                throw new InvalidOperationException("vCenter password cannot be decrypted.");
            // Session creation is a POST: retry ONLY a proven pre-connect
            // DNS failure, never a lost response or HTTP 429/5xx. Each retry
            // must construct a new request instance.
            var authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(
                    Encoding.UTF8.GetBytes(cfg.Username + ":" + password)));
            using var response = await MigrationDnsRetry.RunAsync(
                async token =>
                {
                    using var login = new HttpRequestMessage(HttpMethod.Post, "/api/session");
                    login.Headers.Authorization = authorization;
                    return await http.SendAsync(login, token).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var token = JsonSerializer.Deserialize<string>(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidDataException("vCenter session token was empty.");
            http.DefaultRequestHeaders.TryAddWithoutValidation(
                "vmware-api-session-id", token);
            return new Session(http, handler, VerifiedGuestProof.SettingsFingerprint(cfg));
        }
        catch
        {
            http.Dispose();
            handler.Dispose();
            throw;
        }
    }
}

