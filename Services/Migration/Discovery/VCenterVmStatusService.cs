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

using System.Collections.Concurrent;
using BareProx.Models;
using BareProx.Services;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;

namespace BareProx.Services.Migration;

/// <summary>
/// Read-only enrichment of SSH/VMX scan results. No guest operations are performed.
/// A matching name is NOT sufficient: BIOS UUID must also match.
/// </summary>
public sealed class VCenterVmStatusService
{
    private readonly VCenterSettingsStore _settings;
    private readonly IEncryptionService _encryption;
    private readonly ILogger<VCenterVmStatusService> _logger;

    public VCenterVmStatusService(VCenterSettingsStore settings, IEncryptionService encryption,
        ILogger<VCenterVmStatusService> logger)
    {
        _settings = settings;
        _encryption = encryption;
        _logger = logger;
    }

    private static string UuidKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        // VMX uuid.bios uses space-separated hexadecimal bytes; vCenter uses dashed UUIDs.
        var digits = new string(value.Where(Uri.IsHexDigit).ToArray());
        return digits.Length == 32 ? digits.ToLowerInvariant() : "";
    }

    // Use fixed guidance and safe error codes, not raw exception messages,
    // response bodies, URLs, Basic headers or session tokens.
    private static string FailureReason(Exception error)
    {
        SocketException? socket = null;
        var tls = false;
        var timeout = error is OperationCanceledException;
        Exception? inner = error;
        for (var depth = 0; inner is not null && depth < 8; depth++, inner = inner.InnerException)
        {
            socket ??= inner as SocketException;
            tls |= inner is AuthenticationException;
            timeout |= inner is TimeoutException;
        }
        if (timeout) return "HTTPS request timed out (configured request limit: 25 seconds). Check vCenter responsiveness, routing and HTTPS connectivity.";
        if (error is HttpRequestException http)
        {
            var reason = http.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "DNS lookup failed. Check the configured vCenter hostname and DNS on the BareProx host.",
                HttpRequestError.SecureConnectionError => "TLS negotiation or certificate validation failed. Check certificate hostname, trust chain, expiry and supported TLS protocols.",
                _ when tls => "TLS negotiation or certificate validation failed. Check certificate hostname, trust chain, expiry and supported TLS protocols.",
                _ when socket?.SocketErrorCode == SocketError.ConnectionRefused => "The HTTPS connection was refused. Check the vCenter HTTPS service and configured port.",
                _ when socket?.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "DNS lookup failed. Check the configured vCenter hostname and DNS on the BareProx host.",
                _ when socket?.SocketErrorCode == SocketError.TimedOut => "The network connection timed out. Check firewall, routing and vCenter availability.",
                _ when socket?.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted => "The connection was interrupted. Check vCenter and any reverse proxy or firewall between it and BareProx.",
                _ => "HTTPS communication failed. Run vCenter connection verification in Migration settings to check DNS, TCP, TLS and authentication."
            };
            return $"{reason} Transport={http.HttpRequestError}; socket={socket?.SocketErrorCode.ToString() ?? "none"}; HTTP={(http.StatusCode.HasValue ? ((int)http.StatusCode.Value).ToString() : "none")}.";
        }
        if (error is JsonException or InvalidOperationException)
            return "Unexpected response format or invalid session data. Check the vCenter API endpoint and any reverse proxy. Error=" + error.GetType().Name + ".";
        return "Saved vCenter credentials could not be decrypted. Save the vCenter credentials again in Migration settings. Error=" + error.GetType().Name + ".";
    }

    private void LogFailure(string server, string operation, string vmId, string reason) =>
        _logger.LogWarning("vCenter VM status failed: server={Server}; operation={Operation}; VM={VmId}. {Reason} Unavailable status fields remain Unknown; previously retrieved status is retained.",
            server, operation, vmId, reason);

    private void LogHttpFailure(string server, string operation, string vmId, HttpResponseMessage response)
    {
        var code = (int)response.StatusCode;
        var reason = code switch
        {
            401 => "Authentication failed or the vCenter session expired. Verify the saved vCenter credentials.",
            403 => "The vCenter account lacks permission for this operation. Check VM inventory and Tools access.",
            404 => "The API endpoint or VM is unavailable. Check vCenter API support or refresh inventory if the VM was removed.",
            408 => "The vCenter API or reverse proxy timed out handling the request. Check vCenter service health and proxy timeouts.",
            >= 300 and < 400 => "vCenter returned a redirect. Check the configured HTTPS endpoint and reverse proxy; redirects are not followed.",
            429 => "vCenter is limiting requests. Wait and refresh the datastore status.",
            >= 500 => "The vCenter API or reverse proxy reported a server error. Check vCenter service health.",
            _ => "The vCenter API rejected the request. Run vCenter connection verification in Migration settings."
        };
        LogFailure(server, operation, vmId, $"HTTP {code}. {reason}");
    }

    public async Task EnrichAsync(IReadOnlyList<VmxItemDto> vms, CancellationToken ct)
    {
        if (vms.Count == 0) return;
        foreach (var vm in vms) { vm.PowerStatus = "Unknown"; vm.VmwareToolsStatus = "Unknown"; }
        var config = await _settings.ReadAsync(ct);
        if (string.IsNullOrWhiteSpace(config.Server) ||
            string.IsNullOrWhiteSpace(config.Username) ||
            string.IsNullOrWhiteSpace(config.EncryptedPassword)) return;

        var serverLabel = "(unvalidated endpoint)";
        var operation = "validate HTTPS endpoint";
        var currentVmId = "none";
        try
        {
            string server = config.Server.Trim();
            if (!server.Contains("://", StringComparison.Ordinal)) server = "https://" + server;
            if (!Uri.TryCreate(server, UriKind.Absolute, out var baseUri) ||
                baseUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(baseUri.UserInfo) ||
                baseUri.AbsolutePath != "/" || baseUri.Query.Length > 0 || baseUri.Fragment.Length > 0)
            {
                LogFailure(serverLabel, operation, currentVmId,
                    "Configure a vCenter HTTPS hostname and optional port without credentials, path, query or fragment.");
                return;
            }
            serverLabel = baseUri.Authority;

            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            if (config.AllowUntrustedCertificate)
                handler.ServerCertificateCustomValidationCallback =
                    HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            using var client = new HttpClient(handler) { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(25) };
            operation = "decrypt saved vCenter password";
            var password = _encryption.Decrypt(config.EncryptedPassword);
            operation = "POST /api/session (login)";
            {
                // A DNS-only failure occurs before the request can reach vCenter.
                // Recreate the request on a bounded retry; never retry auth,
                // TLS, transport ambiguity or an HTTP response.
                using var loginResponse = await MigrationDnsRetry.RunAsync(async token =>
                {
                    using var login = new HttpRequestMessage(HttpMethod.Post, "/api/session");
                    login.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                        Convert.ToBase64String(Encoding.UTF8.GetBytes(config.Username + ":" + password)));
                    return await client.SendAsync(login, token).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                if (!loginResponse.IsSuccessStatusCode) { LogHttpFailure(serverLabel, operation, currentVmId, loginResponse); return; }
                var body = await loginResponse.Content.ReadAsStringAsync(ct);
                string? token = null;
                try { token = JsonSerializer.Deserialize<string>(body); } catch (JsonException) { }
                if (string.IsNullOrWhiteSpace(token))
                {
                    LogFailure(serverLabel, operation, currentVmId, "HTTP login succeeded but did not return a valid session token. Check the vCenter API endpoint and reverse proxy.");
                    return;
                }
                client.DefaultRequestHeaders.TryAddWithoutValidation("vmware-api-session-id", token);
            }

            try
            {
                operation = "GET /api/vcenter/vm (inventory)";
                using var listResponse = await MigrationDnsRetry.RunAsync(token => client.GetAsync("/api/vcenter/vm", token), ct);
                if (!listResponse.IsSuccessStatusCode) { LogHttpFailure(serverLabel, operation, currentVmId, listResponse); return; }
                using var list = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync(ct));
                if (list.RootElement.ValueKind != JsonValueKind.Array)
                {
                    LogFailure(serverLabel, operation, currentVmId, "Expected a JSON VM inventory array. Check the vCenter API endpoint and reverse proxy.");
                    return;
                }
                var byName = list.RootElement.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.Object &&
                        x.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String &&
                        x.TryGetProperty("vm", out var id) && id.ValueKind == JsonValueKind.String)
                    .GroupBy(x => x.GetProperty("name").GetString()!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(x => x.Key, x => x.Select(y => y.GetProperty("vm").GetString() ?? "")
                        .Where(y => y.Length is > 0 and <= 128 && y.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                        .ToArray(), StringComparer.OrdinalIgnoreCase);
                var groups = vms.Where(vm => byName.ContainsKey(vm.Name) && UuidKey(vm.UuidBios).Length == 32)
                    .Select(vm => (Vm: vm, Uuid: UuidKey(vm.UuidBios), Candidates: byName[vm.Name]))
                    .ToArray();
                var options = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct };
                var details = new ConcurrentDictionary<string, (string Uuid, string Power)>(StringComparer.Ordinal);
                await Parallel.ForEachAsync(groups.SelectMany(x => x.Candidates).Distinct(StringComparer.Ordinal),
                    options, async (id, token) =>
                    {
                        using var json = await ReadStatusAsync(id, "", "GET VM details (BIOS UUID and power state)", token);
                        if (json is null || json.RootElement.ValueKind != JsonValueKind.Object) return;
                        var root = json.RootElement;
                        var uuid = root.TryGetProperty("identity", out var identity) &&
                            identity.ValueKind == JsonValueKind.Object &&
                            identity.TryGetProperty("bios_uuid", out var value) && value.ValueKind == JsonValueKind.String
                                ? UuidKey(value.GetString()) : "";
                        if (uuid.Length != 32) return;
                        var power = root.TryGetProperty("power_state", out var state) && state.ValueKind == JsonValueKind.String
                            ? state.GetString() ?? "Unknown" : "Unknown";
                        details[id] = (uuid, power);
                    });

                var matches = new Dictionary<string, List<VmxItemDto>>(StringComparer.Ordinal);
                foreach (var group in groups)
                {
                    if (group.Candidates.Any(id => !details.ContainsKey(id))) continue;
                    var exact = group.Candidates.Where(id => details[id].Uuid == group.Uuid).Take(2).ToArray();
                    if (exact.Length != 1) continue;
                    var id = exact[0];
                    group.Vm.PowerStatus = details[id].Power;
                    if (!matches.TryGetValue(id, out var matchedVms))
                    {
                        matchedVms = new List<VmxItemDto>();
                        matches.Add(id, matchedVms);
                    }
                    matchedVms.Add(group.Vm);
                }

                await Parallel.ForEachAsync(matches, options, async (match, token) =>
                {
                    using var json = await ReadStatusAsync(match.Key, "/tools", "GET VM Tools status", token);
                    if (json is null || json.RootElement.ValueKind != JsonValueKind.Object) return;
                    var run = json.RootElement.TryGetProperty("run_state", out var state) && state.ValueKind == JsonValueKind.String
                        ? state.GetString() : null;
                    var tools = run switch
                    {
                        "RUNNING" => "Running",
                        "NOT_RUNNING" => "Not running",
                        "NOT_INSTALLED" => "Not installed",
                        _ => run ?? "Unknown"
                    };
                    foreach (var vm in match.Value) vm.VmwareToolsStatus = tools;
                });

                async Task<JsonDocument?> ReadStatusAsync(string id, string suffix, string label, CancellationToken token)
                {
                    try
                    {
                        using var response = await MigrationDnsRetry.RunAsync(inner =>
                            client.GetAsync("/api/vcenter/vm/" + Uri.EscapeDataString(id) + suffix, inner), token);
                        if (response.IsSuccessStatusCode)
                            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                        LogHttpFailure(serverLabel, label, id, response);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested &&
                        error is HttpRequestException or JsonException or OperationCanceledException)
                    {
                        LogFailure(serverLabel, label, id, FailureReason(error));
                    }
                    return null;
                }
            }
            finally
            {
                // Cleanup must not overwrite a real lookup failure, or make a
                // successful lookup look like a timeout. Bound it separately.
                using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cleanup.CancelAfter(TimeSpan.FromSeconds(3));
                using var logout = new HttpRequestMessage(HttpMethod.Delete, "/api/session");
                try
                {
                    using var response = await client.SendAsync(logout, cleanup.Token);
                    if (!response.IsSuccessStatusCode)
                        _logger.LogDebug("vCenter status session cleanup: server={Server}; HTTP {Code}. Retrieved status is retained.", serverLabel, (int)response.StatusCode);
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
                {
                    _logger.LogDebug("vCenter status session cleanup did not complete: server={Server}; error={ErrorType}. Retrieved status is retained.", serverLabel, error.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            LogFailure(serverLabel, operation, currentVmId, FailureReason(error));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            LogFailure(serverLabel, operation, currentVmId, FailureReason(ex));
        }
    }
}
