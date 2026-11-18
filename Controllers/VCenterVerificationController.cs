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

using Microsoft.AspNetCore.Mvc;
using BareProx.Services;
using BareProx.Services.Migration;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace BareProx.Controllers;

[Route("Migration")]
public sealed class VCenterVerificationController : Controller
{
    private readonly VCenterSettingsStore _settings;
    private readonly IEncryptionService _encryption;
    public VCenterVerificationController(VCenterSettingsStore settings, IEncryptionService encryption)
    {
        _settings = settings;
        _encryption = encryption;
    }

    public sealed record Diagnostic(string Key, string Status, string Message);
    public sealed class VCenterVerifyRequest
    {
        public string? Server { get; set; }
        public string? Username { get; set; }
        public string? Password { get; set; }
        public bool AllowUntrustedCertificate { get; set; }
    }

    [HttpPost("VerifyVCenter")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> VerifyVCenter([FromForm] VCenterVerifyRequest input, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var checks = new List<Diagnostic>();
        void Add(string key, string status, string message) => checks.Add(new(key, status, message));
        IActionResult Result(bool success, string message) => Ok(new { success, message, checks });

        var raw = (input.Server ?? "").Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            Add("Input", "fail", "Enter the vCenter hostname or HTTPS URL.");
            return Result(false, "Invalid vCenter address.");
        }
        if (raw.Contains('\\') || raw.Any(char.IsWhiteSpace) ||
            raw.Contains('@') || raw.Contains('#') || raw.Contains('?') ||
            (raw.Contains("://", StringComparison.Ordinal) && !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            Add("Input", "fail", "Use a hostname/FQDN or https://hostname, without credentials, spaces, query, or path.");
            return Result(false, "Invalid vCenter address.");
        }
        var value = raw.Contains("://", StringComparison.Ordinal) ? raw : "https://" + raw;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(uri.Host) ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || (uri.HostNameType != UriHostNameType.Dns &&
            uri.HostNameType != UriHostNameType.IPv4 && uri.HostNameType != UriHostNameType.IPv6))
        {
            Add("Input", "fail", "Invalid address. Example: vcenter.example.com or https://vcenter.example.com. Do not include /ui or /sdk.");
            return Result(false, "Invalid vCenter address.");
        }

        var host = uri.Host;
        var port = uri.Port;
        var fqdnWarning = uri.HostNameType == UriHostNameType.Dns && !host.Contains('.');
        Add("Input", fqdnWarning ? "warn" : "ok",
            fqdnWarning ? $"'{host}' is a short hostname, not an FQDN. DNS search suffixes might resolve it; prefer the full DNS name."
                        : $"Valid HTTPS endpoint: {host}:{port}.");
        if (port != 443)
            Add("Port configuration", "warn", $"Non-default HTTPS port {port} configured; vCenter normally uses TCP 443.");

        if (string.IsNullOrWhiteSpace(input.Username))
            Add("Credentials", "fail", "Username is missing.");
        if (string.IsNullOrEmpty(input.Password))
        {
            var saved = await _settings.ReadAsync(ct);
            // Never reuse secrets for a changed endpoint or username.
            if (string.Equals(saved.Server?.Trim().TrimEnd('/'), raw.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(saved.Username, input.Username?.Trim(), StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(saved.EncryptedPassword))
                input.Password = _encryption.Decrypt(saved.EncryptedPassword);
            if (string.IsNullOrEmpty(input.Password))
                Add("Credentials", "fail", "Password is missing, or the saved password belongs to another address/username.");
        }
        if (checks.Any(x => x.Key == "Credentials" && x.Status == "fail"))
            return Result(false, "Credentials are incomplete.");

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct).WaitAsync(TimeSpan.FromSeconds(6), ct);
            if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
            Add("DNS", "ok", $"Resolved {host} to {string.Join(", ", addresses.Take(4))}{(addresses.Length > 4 ? " (additional addresses omitted)" : "")}.");
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException)
        {
            Add("DNS", "fail", ex is TimeoutException ? "DNS lookup timed out." : "DNS could not resolve this hostname.");
            return Result(false, "DNS resolution failed. Check the hostname and the BareProx server DNS configuration.");
        }

        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(addresses[0], TimeSpan.FromSeconds(3), Array.Empty<byte>(), new PingOptions(), ct);
            Add("ICMP ping", reply.Status == IPStatus.Success ? "ok" : "warn",
                reply.Status == IPStatus.Success ? $"Reply from {reply.Address} ({reply.RoundtripTime} ms)." :
                $"No ICMP echo reply ({reply.Status}). ICMP may be blocked; HTTPS can still work.");
        }
        catch (Exception ex) when (ex is PingException or SocketException or InvalidOperationException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            Add("ICMP ping", "warn", "ICMP test unavailable or filtered; this does not prove vCenter is offline.");
        }

        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Add("TCP port", "ok", $"TCP connection to {host}:{port} succeeded.");
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or IOException)
        {
            Add("TCP port", "fail", ex is TimeoutException ? $"TCP {port} timed out (firewall, routing, or offline service)." :
                $"TCP {port} could not be reached (connection refused, firewall, or network issue).");
            return Result(false, "vCenter HTTPS port is unreachable.");
        }

        // Authentication is attempted only after the network checks.
        // No password, Basic header, token, or response body is returned.
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (input.AllowUntrustedCertificate)
            handler.ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        var endpoint = new UriBuilder(uri) { Path = "/api/session", Query = "", Fragment = "" }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(input.Username!.Trim() + ":" + input.Password)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            Add("TLS / HTTPS", "ok", input.AllowUntrustedCertificate ?
                "HTTPS connection established. Certificate trust validation was explicitly bypassed." :
                "HTTPS connection established with trusted TLS certificate.");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Add("Authentication", "fail", $"HTTP {(int)response.StatusCode}: credentials rejected or account lacks permission.");
                return Result(false, "vCenter authentication failed.");
            }
            if (!response.IsSuccessStatusCode)
            {
                Add("Authentication", "fail", $"vCenter session endpoint returned HTTP {(int)response.StatusCode}.");
                return Result(false, "vCenter session request failed.");
            }
            string? token = null;
            try { token = JsonSerializer.Deserialize<string>(await response.Content.ReadAsStringAsync(ct)); }
            catch (JsonException) { }
            if (string.IsNullOrWhiteSpace(token))
            {
                Add("Authentication", "fail", "HTTP success, but no valid vCenter session token was returned.");
                return Result(false, "Unexpected vCenter authentication response.");
            }
            Add("Authentication", "ok", "vCenter credentials accepted and session created.");

            // Session creation has already verified the credentials. Closing the
            // temporary session is best-effort and must not turn a successful login
            // into a failed verification if vCenter is slow to respond to DELETE.
            using var logout = new HttpRequestMessage(HttpMethod.Delete, endpoint);
            logout.Headers.TryAddWithoutValidation("vmware-api-session-id", token);
            using var logoutTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            logoutTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                using var logoutResponse = await client.SendAsync(
                    logout, HttpCompletionOption.ResponseHeadersRead, logoutTimeout.Token);
                Add("Session cleanup", logoutResponse.IsSuccessStatusCode ? "ok" : "warn",
                    logoutResponse.IsSuccessStatusCode
                        ? "Temporary vCenter session closed."
                        : $"Session cleanup returned HTTP {(int)logoutResponse.StatusCode}; credentials were accepted.");
            }
            catch (OperationCanceledException)
            {
                Add("Session cleanup", "warn", "Session cleanup timed out or was canceled; credentials were accepted.");
            }
            catch (HttpRequestException)
            {
                Add("Session cleanup", "warn", "Could not close the temporary session; credentials were accepted.");
            }
            return Result(true, "vCenter verification succeeded.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Add("TLS / HTTPS", "fail", "HTTPS request timed out.");
        }
        catch (HttpRequestException ex)
        {
            var tls = ex.InnerException is AuthenticationException;
            Add("TLS / HTTPS", "fail", tls ?
                "TLS certificate validation or protocol negotiation failed. Check certificate name, trust chain, and expiry." :
                "HTTPS request failed. Check TLS, reverse proxies, service availability, and certificate configuration.");
        }
        return Result(false, "vCenter HTTPS verification failed.");
    }
}
