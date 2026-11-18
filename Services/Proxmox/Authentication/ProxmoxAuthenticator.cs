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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Proxmox.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Proxmox.Authentication
{
    /// <summary>
    /// Prefers Proxmox API Tokens (Authorization header, no CSRF). If UseApiToken is enabled
    /// but the secret is missing/invalid/expiring, it can create/rotate the token via ticket login.
    /// Falls back to ticket+CSRF when token mode is off.
    /// </summary>
    public class ProxmoxAuthenticator : IProxmoxAuthenticator
    {
        private static readonly ConcurrentDictionary<int, SemaphoreSlim> TokenRefreshGates = new();
        private static readonly ConcurrentDictionary<int, (DateTime Until, bool CanReuse)> RenewalBackoff = new();
        private const string ManagedTokenComment = "BareProx managed token";
        private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IEncryptionService _encryptionService;
        private readonly ILogger<ProxmoxAuthenticator> _logger;
        private readonly IProxmoxHelpersService _proxmoxHelpers;

        public ProxmoxAuthenticator(
            IDbContextFactory<ApplicationDbContext> dbFactory,
            IHttpClientFactory httpClientFactory,
            IEncryptionService encryptionService,
            ILogger<ProxmoxAuthenticator> logger,
            IProxmoxHelpersService proxmoxHelpers)
        {
            _dbFactory = dbFactory;
            _httpClientFactory = httpClientFactory;
            _encryptionService = encryptionService;
            _logger = logger;
            _proxmoxHelpers = proxmoxHelpers;
        }

        private static readonly TimeSpan MaxTicketAge = TimeSpan.FromMinutes(90);

        // ─────────────────────────────────────────────────────────────────────
        // Public API
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// If token mode is enabled and secret missing/expiring, create or rotate token.
        /// Else in ticket mode, obtain a host-scoped ticket.
        /// </summary>
        public async Task<bool> AuthenticateAndStoreTokenCidAsync(int clusterId, CancellationToken ct = default)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var cluster = await db.ProxmoxClusters
                .AsNoTracking()
                .Include(c => c.Hosts)
                .FirstOrDefaultAsync(c => c.Id == clusterId, ct);

            if (cluster is null) return false;

            if (cluster.UseApiToken)
            {
                var result = await ConfigureApiTokenAsync(cluster.Id, null, null,
                    cluster.ApiTokenLifetimeDays ?? 180, cluster.ApiTokenRenewBeforeMinutes,
                    forceRotate: false, ct);
                if (!result.Success)
                    _logger.LogWarning("Proxmox token authentication failed for cluster {ClusterId}: {Reason}", cluster.Id, result.Message);
                return result.Success;
            }

            // Ticket mode
            var hosts = await _proxmoxHelpers.GetQueryableHostsAsync(cluster, ct);
            var ticketHost = hosts.FirstOrDefault() ?? cluster.Hosts?.FirstOrDefault();
            if (ticketHost is null) return false;

            return await RefreshTicketAsync(cluster, ticketHost, ct);
        }

        /// <summary>
        /// Returns an HttpClient with auth attached for the given URL (absolute or relative).
        /// </summary>
        public async Task<HttpClient> GetAuthenticatedClientForUrlAsync(ProxmoxCluster cluster, string url, CancellationToken ct = default)
        {
            // TOKEN MODE
            if (cluster.UseApiToken)
            {
                // Resolve a good host for token work (prefer host that matches the URL; else first online; else any)
                async Task<ProxmoxHost?> PickHostForAsync(string? targetUrl, CancellationToken ct2)
                {
                    var resolved = ResolveHostForUrl(cluster, targetUrl);
                    if (resolved is not null) return resolved;

                    var online = await _proxmoxHelpers.GetQueryableHostsAsync(cluster, ct2);
                    var firstOnline = online.FirstOrDefault();
                    if (firstOnline is not null) return firstOnline;

                    return cluster.Hosts?.FirstOrDefault();
                }

                if (!HasUsableToken(cluster) || IsTokenExpiringSoon(cluster))
                {
                    var hostForToken = await PickHostForAsync(url, ct)
                                      ?? cluster.Hosts?.FirstOrDefault();
                    if (hostForToken is null)
                        throw new InvalidOperationException("No Proxmox hosts available to create/rotate token.");

                    var okCreate = await RefreshApiTokenAsync(cluster, hostForToken, ct);
                    if (!okCreate)
                        throw new InvalidOperationException("Unable to create/rotate Proxmox API token (check privileges).");
                }

                var tokenClient = MakeBareClient();
                ApplyApiToken(tokenClient, cluster);

                return tokenClient;
            }

            // TICKET MODE
            var host =
                ResolveHostForUrl(cluster, url)
                ?? (await _proxmoxHelpers.GetQueryableHostsAsync(cluster, ct)).FirstOrDefault()
                ?? cluster.Hosts?.FirstOrDefault();

            if (host is null)
                throw new InvalidOperationException("No Proxmox hosts available for ticket mode.");

            return await GetAuthenticatedClientForHostAsync(cluster, host, ct);
        }

        /// <summary>
        /// Reuse a token refreshed by another request, or replace the rejected token.
        /// </summary>
        public async Task<bool> TryRecoverApiTokenAsync(ProxmoxCluster cluster, ProxmoxHost host,
            string rejectedAuthorization, CancellationToken ct = default)
        {
            if (!cluster.UseApiToken) return false;

            var ok = await RefreshApiTokenAsync(cluster, host, ct, rejectedAuthorization);
            if (!ok)
                _logger.LogWarning("Token recovery failed for {UserTokenId} on host {Host}.",
                    cluster.ApiTokenId ?? "(null)", host.HostAddress);
            return ok;
        }

        public async Task<bool> TryRecoverTicketAsync(ProxmoxCluster cluster, ProxmoxHost host, CancellationToken ct = default)
        {
            // Ticket recovery: force refresh ticket+CSRF for the specific host that returned 401/403.
            var ok = await RefreshTicketAsync(cluster, host, ct);
            if (!ok)
                _logger.LogWarning("Ticket recovery failed for host {Host} (cluster {ClusterId})", host.HostAddress, cluster.Id);
            return ok;
        }

        // ─────────────────────────────────────────────────────────────────────
        // Internals
        // ─────────────────────────────────────────────────────────────────────

        private async Task<HttpClient> GetAuthenticatedClientForHostAsync(
            ProxmoxCluster cluster,
            ProxmoxHost host,
            CancellationToken ct)
        {
            // TICKET MODE
            var needsRefresh =
                string.IsNullOrWhiteSpace(host.TicketEnc) ||
                string.IsNullOrWhiteSpace(host.CsrfEnc) ||
                host.TicketIssuedUtc == null ||
                (DateTime.UtcNow - host.TicketIssuedUtc.Value > MaxTicketAge);

            if (needsRefresh)
            {
                var ok = await RefreshTicketAsync(cluster, host, ct);
                if (!ok) throw new InvalidOperationException($"Proxmox ticket authentication failed for host {host.HostAddress}.");
            }

            var authedClient = MakeBareClient();
            ApplyHostTicketHeaders(authedClient, host);
            return authedClient;
        }

        private async Task<bool> RefreshApiTokenAsync(ProxmoxCluster cluster, ProxmoxHost host,
            CancellationToken ct, string? rejectedAuthorization = null)
        {
            var gate = TokenRefreshGates.GetOrAdd(cluster.Id, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                // Scheduled backups carry detached snapshots of the cluster configuration.
                // Check what another job saved while we waited before replacing its token.
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var current = await db.ProxmoxClusters.Include(c => c.Hosts)
                    .SingleOrDefaultAsync(c => c.Id == cluster.Id, ct);
                var currentHost = current?.Hosts.FirstOrDefault(h => h.Id == host.Id);
                if (current is null || !current.UseApiToken || currentHost is null)
                    return false;

                bool hasToken = HasUsableToken(current);
                bool rejectedCurrent = hasToken && rejectedAuthorization is not null &&
                    string.Equals(BuildApiTokenAuthorization(current), rejectedAuthorization, StringComparison.Ordinal);
                if (hasToken && rejectedAuthorization is not null && !rejectedCurrent)
                {
                    CopyTokenState(current, cluster);
                    return true;
                }
                bool rotate = IsTokenExpiringSoon(current) || rejectedCurrent;
                if (!hasToken || rotate)
                {
                    if (RenewalBackoff.TryGetValue(current.Id, out var backoff) && backoff.Until > DateTime.UtcNow)
                    {
                        if (rejectedCurrent || !hasToken || !backoff.CanReuse ||
                            current.ApiTokenExpiresUtc <= DateTime.UtcNow) return false;
                        CopyTokenState(current, cluster);
                        return true;
                    }
                    var result = await EnsureApiTokenAsync(db, current, currentHost, ct,
                        current.ApiTokenLifetimeDays ?? 180, current.ApiTokenRenewBeforeMinutes,
                        null, null, rotate);
                    if (!result.Success)
                    {
                        RenewalBackoff[current.Id] = (DateTime.UtcNow.AddMinutes(2), result.OldTokenVerified);
                        _logger.LogWarning("Proxmox token renewal failed for cluster {ClusterId}: {Reason}", current.Id, result.Message);
                        if (rejectedCurrent || !hasToken || !result.OldTokenVerified) return false;
                    }
                    else RenewalBackoff.TryRemove(current.Id, out _);
                }
                CopyTokenState(current, cluster);
                return true;
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task<bool> RefreshTicketAsync(ProxmoxCluster cluster, ProxmoxHost host, CancellationToken ct)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var current = await db.ProxmoxHosts.Include(h => h.Cluster)
                .SingleOrDefaultAsync(h => h.Id == host.Id && h.ClusterId == cluster.Id, ct);
            if (current is null || !await AuthenticateAndStoreTicketForHostAsync(db, current.Cluster, current, ct))
                return false;

            host.TicketEnc = current.TicketEnc;
            host.CsrfEnc = current.CsrfEnc;
            host.TicketIssuedUtc = current.TicketIssuedUtc;
            host.LastChecked = current.LastChecked;
            return true;
        }

        private sealed record TokenInfo(long Expire, bool PrivilegeSeparated, string? Comment);
        private sealed record TokenAttempt(bool Success, string Message, bool OldTokenVerified = false);
        private sealed record TokenAcl(string Path, string Role, bool Propagate);

        private static void CopyTokenState(ProxmoxCluster source, ProxmoxCluster target)
        {
            target.ApiTokenId = source.ApiTokenId;
            target.ApiTokenSecretEnc = source.ApiTokenSecretEnc;
            target.ApiTokenExpiresUtc = source.ApiTokenExpiresUtc;
            target.ApiTokenRenewBeforeMinutes = source.ApiTokenRenewBeforeMinutes;
        }

        private static bool HasStoredToken(ProxmoxCluster cluster) =>
            !string.IsNullOrWhiteSpace(cluster.ApiTokenId) && !string.IsNullOrWhiteSpace(cluster.ApiTokenSecretEnc);

        private static string TokenUrl(string endpoint, string fullId)
        {
            var pieces = fullId.Split('!');
            if (pieces.Length != 2 || string.IsNullOrWhiteSpace(pieces[0]) ||
                !Regex.IsMatch(pieces[1], @"\A[A-Za-z][A-Za-z0-9_.-]*\z"))
                throw new InvalidDataException("Invalid Proxmox API token ID.");
            return $"{endpoint}/access/users/{Uri.EscapeDataString(pieces[0])}/token/{Uri.EscapeDataString(pieces[1])}";
        }

        private static string RequestedTokenId(ProxmoxCluster cluster, string? requested)
        {
            string user = cluster.Username.Trim();
            string fullId;
            if (string.IsNullOrWhiteSpace(requested))
            {
                var (userId, tokenId) = ParseUserAndTokenId(cluster);
                fullId = $"{userId}!{tokenId}";
            }
            else
            {
                var trimmed = requested.Trim();
                fullId = trimmed.Contains('!') ? trimmed : $"{user}!{trimmed}";
            }
            if (!fullId.StartsWith(user + "!", StringComparison.Ordinal))
                throw new InvalidDataException("The API token must belong to the configured Proxmox user.");
            _ = TokenUrl("", fullId);
            return fullId;
        }

        private static async Task<JsonElement> ReadDataAsync(HttpResponseMessage response, CancellationToken ct)
        {
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.GetProperty("data").Clone();
        }

        private static bool ReadFlag(JsonElement value)
        {
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
            return value.ToString().ToLowerInvariant() switch
            {
                "1" or "true" => true,
                "0" or "false" => false,
                _ => throw new InvalidDataException("Invalid boolean in Proxmox token metadata.")
            };
        }

        private static long ReadNumber(JsonElement value)
        {
            if (!long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) || number < 0)
                throw new InvalidDataException("Invalid number in Proxmox token metadata.");
            return number;
        }

        private static async Task<ProxmoxApiTokenPolicy> ReadTokenPolicyAsync(HttpClient client,
            string endpoint, CancellationToken ct)
        {
            using var response = await client.GetAsync(endpoint + "/cluster/options", ct);
            var data = await ReadDataAsync(response, ct);
            if (data.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Proxmox datacenter options could not be verified.");
            // Older versions and clusters without a configured policy omit
            // this property. A failed request never means unrestricted.
            if (!data.TryGetProperty("token-policy", out var raw) || raw.ValueKind == JsonValueKind.Null)
                return new(false, false, null, false, false, false, false);
            var properties = new Dictionary<string, string>(StringComparer.Ordinal);
            if (raw.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in raw.EnumerateObject()) properties.Add(item.Name, item.Value.ToString());
            }
            else if (raw.ValueKind == JsonValueKind.String)
            {
                foreach (var item in (raw.GetString() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var i = item.IndexOf('=');
                    if (i <= 0) throw new InvalidDataException("Invalid Proxmox token policy.");
                    properties.Add(item[..i], item[(i + 1)..]);
                }
            }
            else throw new InvalidDataException("Invalid Proxmox token policy.");
            bool Flag(string key) => !properties.TryGetValue(key, out var value) ? false : value.ToLowerInvariant() switch
            {
                "1" or "true" => true,
                "0" or "false" => false,
                _ => throw new InvalidDataException("Invalid Proxmox token policy flag.")
            };
            long? max = null;
            if (properties.TryGetValue("max-lifetime", out var seconds))
            {
                if (!long.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out long n) || n <= 0)
                    throw new InvalidDataException("Invalid Proxmox maximum token lifetime.");
                max = n;
            }
            return new(true, Flag("require-expiry") || max.HasValue, max,
                Flag("default-to-max-lifetime"), Flag("disallow-expiry-extension"),
                Flag("allow-extension-on-regenerate"), Flag("require-privilege-separation"));
        }

        private static TokenInfo ParseTokenInfo(JsonElement data)
        {
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("privsep", out var sep))
                throw new InvalidDataException("Proxmox token privilege separation could not be verified.");
            return new(data.TryGetProperty("expire", out var exp) && exp.ValueKind != JsonValueKind.Null ? ReadNumber(exp) : 0,
                ReadFlag(sep), data.TryGetProperty("comment", out var comment) && comment.ValueKind == JsonValueKind.String
                    ? comment.GetString() : null);
        }

        private static async Task<TokenInfo> ReadTokenInfoAsync(HttpClient ticket, string endpoint,
            string id, CancellationToken ct)
        {
            using var response = await ticket.GetAsync(TokenUrl(endpoint, id), ct);
            return ParseTokenInfo(await ReadDataAsync(response, ct));
        }

        // Include paths and propagation, not just role names.
        private static async Task<HashSet<(string Path, string Privilege, bool Propagate)>> ReadPermissionsAsync(
            HttpClient client, string endpoint, CancellationToken ct, string? identity = null, string? path = null)
        {
            var query = new List<string>();
            if (identity is not null) query.Add("userid=" + Uri.EscapeDataString(identity));
            if (path is not null) query.Add("path=" + Uri.EscapeDataString(path));
            using var response = await client.GetAsync(endpoint + "/access/permissions" +
                (query.Count == 0 ? "" : "?" + string.Join("&", query)), ct);
            var data = await ReadDataAsync(response, ct);
            if (data.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid effective Proxmox permissions.");
            var result = new HashSet<(string, string, bool)>();
            foreach (var entry in data.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Invalid effective Proxmox permissions.");
                foreach (var privilege in entry.Value.EnumerateObject())
                    result.Add((entry.Name, privilege.Name, ReadFlag(privilege.Value)));
            }
            return result;
        }

        private HttpClient CreateTokenClient(string id, string secret)
        {
            var client = MakeBareClient();
            ProxmoxAuthHeaders.ApplyApiToken(client, id, secret);
            return client;
        }

        private async Task<bool> VerifyStoredTokenAsync(ProxmoxCluster cluster, string endpoint, CancellationToken ct)
        {
            if (!HasStoredToken(cluster)) return false;
            try
            {
                using var client = CreateTokenClient(cluster.ApiTokenId!, _encryptionService.Decrypt(cluster.ApiTokenSecretEnc!));
                return (await ReadPermissionsAsync(client, endpoint, ct)).Count > 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return false; }
        }

        private static async Task<HashSet<TokenAcl>> ReadTokenAclsAsync(HttpClient ticket,
            string endpoint, string tokenId, CancellationToken ct)
        {
            // The ACL endpoint may filter rows for callers lacking audit access.
            var audit = await ReadPermissionsAsync(ticket, endpoint, ct, path: "/access");
            if (!audit.Any(p => p.Path == "/access" && p.Privilege == "Sys.Audit"))
                throw new InvalidDataException("Full ACL audit access is required to rotate a privilege-separated token safely.");
            using var response = await ticket.GetAsync(endpoint + "/access/acl", ct);
            var data = await ReadDataAsync(response, ct);
            if (data.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid Proxmox ACL list.");
            var result = new HashSet<TokenAcl>();
            foreach (var entry in data.EnumerateArray())
            {
                if (entry.GetProperty("type").GetString() != "token" ||
                    entry.GetProperty("ugid").GetString() != tokenId) continue;
                result.Add(new(entry.GetProperty("path").GetString()!, entry.GetProperty("roleid").GetString()!,
                    ReadFlag(entry.GetProperty("propagate"))));
            }
            return result;
        }

        private static async Task CopyTokenAclsAsync(HttpClient ticket, string endpoint,
            string candidateId, HashSet<TokenAcl> acls, CancellationToken ct)
        {
            foreach (var acl in acls.OrderBy(a => a.Path, StringComparer.Ordinal).ThenBy(a => a.Role, StringComparer.Ordinal))
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["path"] = acl.Path, ["roles"] = acl.Role,
                    ["tokens"] = candidateId, ["propagate"] = acl.Propagate ? "1" : "0"
                });
                using var response = await ticket.PutAsync(endpoint + "/access/acl", form, ct);
                response.EnsureSuccessStatusCode();
            }
        }

        private async Task DeleteKnownTokenAsync(HttpClient ticket, string endpoint, string id, CancellationToken ct)
        {
            try
            {
                using var response = await ticket.DeleteAsync(TokenUrl(endpoint, id), ct);
                if (!response.IsSuccessStatusCode)
                    _logger.LogWarning("Proxmox token {TokenId} was not retired (HTTP {Status}). Review it in Proxmox.", id, (int)response.StatusCode);
            }
            catch (Exception error)
            {
                _logger.LogWarning("Retirement of Proxmox token {TokenId} was not verified ({ErrorType}). Review it in Proxmox.", id, error.GetType().Name);
            }
        }

        private static int EffectiveRenewMinutes(int requested, long lifetimeSeconds)
        {
            int ceiling = (int)Math.Max(1L, Math.Min(int.MaxValue, lifetimeSeconds / 120));
            return Math.Clamp(requested > 0 ? requested : 1440, 1, ceiling);
        }

        private static long EffectiveLifetimeSeconds(int days, ProxmoxApiTokenPolicy policy)
        {
            long desired = (long)Math.Clamp(days <= 0 ? 180 : days, 1, 3650) * 86400;
            if (policy.MaxLifetimeSeconds is long max) desired = Math.Min(desired, max);
            if (desired < 180)
                throw new InvalidDataException("The Proxmox maximum token lifetime is too short for safe BareProx renewal (minimum 3 minutes).");
            return desired;
        }

        private static bool TokenConforms(TokenInfo token, ProxmoxApiTokenPolicy policy, long now) =>
            (!policy.RequireExpiry || token.Expire > 0) &&
            (!policy.RequirePrivilegeSeparation || token.PrivilegeSeparated) &&
            (policy.MaxLifetimeSeconds is not long max || (token.Expire > 0 && token.Expire - now <= max));

        private async Task PersistVerifiedTokenAsync(ApplicationDbContext db, ProxmoxCluster cluster,
            string id, string encryptedSecret, TokenInfo info, int requestedDays, int renewMinutes, CancellationToken ct)
        {
            cluster.ApiTokenId = id;
            cluster.ApiTokenSecretEnc = encryptedSecret;
            cluster.ApiTokenExpiresUtc = info.Expire == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(info.Expire).UtcDateTime;
            cluster.ApiTokenLifetimeDays = Math.Clamp(requestedDays <= 0 ? 180 : requestedDays, 1, 3650);
            cluster.ApiTokenRenewBeforeMinutes = renewMinutes;
            cluster.UseApiToken = true;
            await db.SaveChangesAsync(ct);
        }

        // A working token is not deleted or regenerated before a verified
        // successor is durably saved. Privilege-separated successors copy only
        // the original token's exact ACLs; never create broad new permissions.
        private async Task<TokenAttempt> EnsureApiTokenAsync(ApplicationDbContext db, ProxmoxCluster cluster,
            ProxmoxHost host, CancellationToken ct, int requestedDays, int renewBeforeMinutes,
            string? requestedId, string? suppliedSecret, bool forceRotate)
        {
            string endpoint = $"https://{host.HostAddress}:8006/api2/json";
            bool oldVerified = false;
            string? candidateId = null;
            bool candidateCreated = false, persistenceAttempted = false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var token = timeout.Token;
            using var ticket = MakeBareClient();
            try
            {
                var desiredId = RequestedTokenId(cluster, requestedId);
                var oldId = HasStoredToken(cluster) ? cluster.ApiTokenId : null;
                // Do not touch the previous user's token if credentials were edited.
                if (oldId is not null && !oldId.StartsWith(cluster.Username.Trim() + "!", StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(suppliedSecret))
                        return new(false, "The saved token belongs to a different user. Import a token for the configured user.");
                    oldId = null;
                }

                oldVerified = oldId is not null && await VerifyStoredTokenAsync(cluster, endpoint, token);
                // Authentication alone must not depend on the saved password
                // while the existing token is verified and outside its renew window.
                // Explicit changes to lifetime/renewal settings still use the
                // policy-aware configuration path, so edits are not silently lost.
                if (oldVerified && !forceRotate && string.IsNullOrWhiteSpace(suppliedSecret) &&
                    string.Equals(desiredId, oldId, StringComparison.Ordinal) &&
                    !IsTokenExpiringSoon(cluster) &&
                    requestedDays == (cluster.ApiTokenLifetimeDays ?? 180) &&
                    renewBeforeMinutes == cluster.ApiTokenRenewBeforeMinutes)
                {
                    if (!cluster.UseApiToken)
                    {
                        cluster.UseApiToken = true;
                        await db.SaveChangesAsync(token);
                    }
                    return new(true, "API token mode enabled.");
                }
                if (!await AuthenticateAndStoreTicketForHostAsync(db, cluster, host, token))
                    return new(false, "Ticket login for token management failed.", oldVerified);
                ApplyHostTicketHeaders(ticket, host);
                var policy = await ReadTokenPolicyAsync(ticket, endpoint, token);
                var lifetime = EffectiveLifetimeSeconds(requestedDays, policy);
                var renew = EffectiveRenewMinutes(renewBeforeMinutes, lifetime);
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                // Import is an explicit operator action, with no ACL changes
                // or deletion of the previous token.
                if (!string.IsNullOrWhiteSpace(suppliedSecret))
                {
                    using var imported = CreateTokenClient(desiredId, suppliedSecret);
                    var info = await ReadTokenInfoAsync(ticket, endpoint, desiredId, token);
                    if ((info.Expire != 0 && info.Expire <= now) || !TokenConforms(info, policy, now))
                        return new(false, "The supplied token is expired or does not meet the current datacenter token policy.", oldVerified);
                    if ((await ReadPermissionsAsync(imported, endpoint, token)).Count == 0)
                        return new(false, "The supplied token has no effective permissions. Assign its required ACLs in Proxmox.", oldVerified);
                    persistenceAttempted = true;
                    await PersistVerifiedTokenAsync(db, cluster, desiredId, _encryptionService.Encrypt(suppliedSecret),
                        info, requestedDays, info.Expire == 0 ? renew : EffectiveRenewMinutes(renew, Math.Max(1, info.Expire - now)), token);
                    return new(true, "API token verified and saved. Confirm its ACLs cover your BareProx operations.");
                }

                TokenInfo? oldInfo = oldId is null ? null : await ReadTokenInfoAsync(ticket, endpoint, oldId, token);
                bool sameId = string.Equals(desiredId, oldId, StringComparison.Ordinal);
                if (oldVerified && sameId && !forceRotate &&
                    (oldInfo!.Expire == 0 || oldInfo.Expire > now + (long)renew * 60))
                {
                    persistenceAttempted = true;
                    await PersistVerifiedTokenAsync(db, cluster, oldId!, cluster.ApiTokenSecretEnc!, oldInfo, requestedDays, renew, token);
                    return new(true, TokenConforms(oldInfo, policy, now) ? "API token mode enabled." :
                        "Existing token remains valid but does not meet the new policy. Provision a compliant replacement before renewal.");
                }

                bool separated = policy.RequirePrivilegeSeparation || oldInfo?.PrivilegeSeparated == true;
                if (separated && oldInfo?.PrivilegeSeparated != true)
                    return new(false, "The cluster requires privilege separation. Create a privilege-separated token in Proxmox, assign its required ACLs, then enter its token ID and secret here. Existing credentials were not revoked.", oldVerified);

                var expected = await ReadPermissionsAsync(ticket, endpoint, token, identity: oldId ?? cluster.Username.Trim());
                if (expected.Count == 0)
                    return new(false, "The original Proxmox identity has no verifiable effective permissions.", oldVerified);

                // Regeneration immediately invalidates the old secret. Only
                // use it after the actual token expiration is confirmed and
                // the cluster explicitly allows extending on regeneration.
                bool regenerate = oldId is not null && sameId && !oldVerified &&
                    oldInfo!.Expire > 0 && oldInfo.Expire <= now &&
                    policy.AllowExtensionOnRegenerate && oldInfo.Comment == ManagedTokenComment &&
                    oldId.StartsWith($"{cluster.Username.Trim()}!bareprox-{cluster.Id}-", StringComparison.Ordinal) &&
                    Guid.TryParseExact(oldId[(cluster.Username.Trim().Length + $"!bareprox-{cluster.Id}-".Length)..], "N", out _);
                HashSet<TokenAcl>? originalAcls = null;
                if (separated && !regenerate)
                {
                    originalAcls = await ReadTokenAclsAsync(ticket, endpoint, oldId!, token);
                    if (originalAcls.Count == 0)
                        return new(false, "No explicit ACLs were found for the privilege-separated token. Provision a replacement manually.", oldVerified);
                }

                candidateId = regenerate ? oldId! :
                    (oldId is not null && sameId) || (oldId is null && string.IsNullOrWhiteSpace(requestedId))
                    ? $"{cluster.Username.Trim()}!bareprox-{cluster.Id}-{Guid.NewGuid():N}" : desiredId;
                long expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + lifetime - 5;
                using var form = new FormUrlEncodedContent(regenerate
                    ? new Dictionary<string, string> { ["regenerate"] = "1", ["expire"] = expiry.ToString(CultureInfo.InvariantCulture) }
                    : new Dictionary<string, string>
                    {
                        ["privsep"] = separated ? "1" : "0",
                        ["expire"] = expiry.ToString(CultureInfo.InvariantCulture),
                        ["comment"] = ManagedTokenComment
                    });
                using var response = regenerate
                    ? await ticket.PutAsync(TokenUrl(endpoint, candidateId), form, token)
                    : await ticket.PostAsync(TokenUrl(endpoint, candidateId), form, token);
                if (!response.IsSuccessStatusCode)
                    return new(false, $"Proxmox rejected token {(regenerate ? "regeneration" : "creation")} (HTTP {(int)response.StatusCode}). Verify the current token policy, ID and permissions.", oldVerified);
                var data = await ReadDataAsync(response, token);
                if (data.GetProperty("full-tokenid").GetString() != candidateId)
                    throw new InvalidDataException("The token response did not identify the exact requested token.");
                candidateCreated = !regenerate;
                var secret = data.GetProperty("value").GetString();
                if (string.IsNullOrWhiteSpace(secret))
                    throw new InvalidDataException("Proxmox did not return the new token secret.");

                if (originalAcls is not null)
                {
                    await CopyTokenAclsAsync(ticket, endpoint, candidateId, originalAcls, token);
                    if (!originalAcls.SetEquals(await ReadTokenAclsAsync(ticket, endpoint, candidateId, token)) ||
                        !originalAcls.SetEquals(await ReadTokenAclsAsync(ticket, endpoint, oldId!, token)))
                        throw new InvalidDataException("The original and replacement token ACLs could not be verified.");
                }

                var verifiedPolicy = await ReadTokenPolicyAsync(ticket, endpoint, token);
                var actual = await ReadTokenInfoAsync(ticket, endpoint, candidateId, token);
                var verifiedNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (actual.PrivilegeSeparated != separated || actual.Expire <= verifiedNow ||
                    !TokenConforms(actual, verifiedPolicy, verifiedNow))
                    throw new InvalidDataException("The replacement token does not meet the current cluster policy.");
                using var candidate = CreateTokenClient(candidateId, secret);
                if (!expected.SetEquals(await ReadPermissionsAsync(candidate, endpoint, token)) ||
                    !expected.SetEquals(await ReadPermissionsAsync(ticket, endpoint, token, identity: oldId ?? cluster.Username.Trim())))
                    throw new InvalidDataException("The replacement token's effective privileges differ from the original identity.");

                persistenceAttempted = true;
                await PersistVerifiedTokenAsync(db, cluster, candidateId, _encryptionService.Encrypt(secret), actual,
                    requestedDays, EffectiveRenewMinutes(renew, actual.Expire - verifiedNow), token);
                _logger.LogInformation("Stored verified Proxmox token {TokenId} for cluster {ClusterId}, expires {Expiry:u}.",
                    candidateId, cluster.Id, cluster.ApiTokenExpiresUtc);

                // Retire only a uniquely generated managed predecessor after
                // persistence. Legacy/custom IDs may be shared by other
                // BareProx instances; leave those credentials for the operator.
                if (oldId is not null && oldId != candidateId)
                {
                    var prefix = $"{cluster.Username.Trim()}!bareprox-{cluster.Id}-";
                    bool uniquelyManaged = oldInfo?.Comment == ManagedTokenComment &&
                        oldId.StartsWith(prefix, StringComparison.Ordinal) &&
                        Guid.TryParseExact(oldId[prefix.Length..], "N", out _);
                    try
                    {
                        if (uniquelyManaged &&
                            !await db.ProxmoxClusters.AsNoTracking().AnyAsync(c => c.Id != cluster.Id && c.ApiTokenId == oldId, token))
                            await DeleteKnownTokenAsync(ticket, endpoint, oldId, token);
                        else _logger.LogInformation("Previous token {TokenId} retained; review and revoke it manually if no longer used.", oldId);
                    }
                    catch (Exception error)
                    {
                        _logger.LogWarning("Previous token {TokenId} retained; retirement could not be verified ({ErrorType}).", oldId, error.GetType().Name);
                    }
                }
                return new(true, "Verified API token saved.");
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                // No replay of ambiguous creation or persistence, no raw API
                // response bodies or secrets in diagnostics.
                _logger.LogWarning("Proxmox token operation failed for cluster {ClusterId}, candidate {TokenId} ({ErrorType}).",
                    cluster.Id, candidateId ?? "(none)", error.GetType().Name);
                if (candidateCreated && !persistenceAttempted && candidateId is not null)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await DeleteKnownTokenAsync(ticket, endpoint, candidateId, cleanup.Token);
                }
                return new(false, error is InvalidDataException ? error.Message :
                    "Could not verify or store a compliant Proxmox token. Check the system log and token policy.",
                    oldVerified && !persistenceAttempted);
            }
        }

        public async Task<ProxmoxTokenConfigurationResult> ConfigureApiTokenAsync(int clusterId,
            string? tokenId, string? secret, int lifetimeDays, int renewBeforeMinutes, bool forceRotate,
            CancellationToken ct = default)
        {
            var gate = TokenRefreshGates.GetOrAdd(clusterId, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var cluster = await db.ProxmoxClusters.Include(c => c.Hosts).SingleOrDefaultAsync(c => c.Id == clusterId, ct);
                if (cluster is null) return new(false, "Cluster not found.");
                var hosts = await _proxmoxHelpers.GetQueryableHostsAsync(cluster, ct);
                var host = hosts.FirstOrDefault() ?? cluster.Hosts.OrderBy(h => h.Id).FirstOrDefault();
                if (host is null) return new(false, "No Proxmox host is available.");
                var result = await EnsureApiTokenAsync(db, cluster, host, ct, lifetimeDays, renewBeforeMinutes,
                    tokenId, secret, forceRotate);
                if (result.Success)
                {
                    RenewalBackoff.TryRemove(clusterId, out _);
                    if (cluster.ApiTokenRenewBeforeMinutes != renewBeforeMinutes)
                        return new(true, result.Message +
                            $" Renew-before adjusted to {cluster.ApiTokenRenewBeforeMinutes} minutes (limited to half of the permitted token lifetime).");
                }
                return new(result.Success, result.Message);
            }
            finally { gate.Release(); }
        }

        public async Task<ProxmoxTokenConfigurationResult> EditCredentialsAsync(int clusterId, string? username,
            string? password, CancellationToken ct = default)
        {
            var gate = TokenRefreshGates.GetOrAdd(clusterId, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var cluster = await db.ProxmoxClusters.Include(x => x.Hosts)
                    .SingleOrDefaultAsync(x => x.Id == clusterId, ct);
                if (cluster is null) return new(false, "Cluster not found.");
                var user = string.IsNullOrWhiteSpace(username) ? cluster.Username : username.Trim();
                bool userChanged = !string.Equals(user, cluster.Username, StringComparison.Ordinal);
                if (!userChanged && string.IsNullOrWhiteSpace(password))
                    return new(true, "Cluster saved.");

                var plain = string.IsNullOrWhiteSpace(password) ? _encryptionService.Decrypt(cluster.PasswordHash) : password;
                bool verified = false;
                using var http = MakeBareClient();
                foreach (var host in cluster.Hosts.OrderBy(x => x.Id))
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(10));
                    try
                    {
                        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
                        {
                            ["username"] = user, ["password"] = plain
                        });
                        using var response = await http.PostAsync($"https://{host.HostAddress}:8006/api2/json/access/ticket",
                            body, deadline.Token);
                        if (!response.IsSuccessStatusCode) continue;
                        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
                        var data = json.RootElement.GetProperty("data");
                        if (!string.IsNullOrWhiteSpace(data.GetProperty("ticket").GetString()) &&
                            !string.IsNullOrWhiteSpace(data.GetProperty("CSRFPreventionToken").GetString()))
                        {
                            verified = true;
                            break;
                        }
                    }
                    catch (Exception) when (!ct.IsCancellationRequested) { }
                }
                if (!verified) return new(false, "Ticket login failed. Changes were not saved.");

                cluster.Username = user;
                cluster.PasswordHash = _encryptionService.Encrypt(plain);
                foreach (var host in cluster.Hosts)
                {
                    host.TicketEnc = null;
                    host.CsrfEnc = null;
                    host.TicketIssuedUtc = null;
                }
                bool switchMode = userChanged && cluster.UseApiToken;
                if (userChanged)
                {
                    cluster.UseApiToken = false;
                    cluster.ApiTokenId = null;
                    cluster.ApiTokenSecretEnc = null;
                    cluster.ApiTokenExpiresUtc = null;
                }
                await db.SaveChangesAsync(ct);
                RenewalBackoff.TryRemove(clusterId, out _);
                return new(true, switchMode
                    ? "Credentials saved. Switched to ticket mode; configure an API token for the new user."
                    : "Credentials saved.");
            }
            finally { gate.Release(); }
        }

        public async Task<bool> DisableApiTokenAsync(int clusterId, int lifetimeDays, int renewBeforeMinutes,
            CancellationToken ct = default)
        {
            var gate = TokenRefreshGates.GetOrAdd(clusterId, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var cluster = await db.ProxmoxClusters.SingleOrDefaultAsync(c => c.Id == clusterId, ct);
                if (cluster is null) return false;
                cluster.UseApiToken = false;
                cluster.ApiTokenLifetimeDays = Math.Clamp(lifetimeDays, 1, 3650);
                cluster.ApiTokenRenewBeforeMinutes = Math.Clamp(renewBeforeMinutes, 1,
                    cluster.ApiTokenLifetimeDays.Value * 1440 - 1);
                await db.SaveChangesAsync(ct);
                RenewalBackoff.TryRemove(clusterId, out _);
                return true;
            }
            finally { gate.Release(); }
        }

        public async Task<ProxmoxApiTokenPolicyStatus> GetApiTokenPolicyAsync(int clusterId, CancellationToken ct = default,
            bool allowTicketLogin = true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var token = timeout.Token;
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(token);
                var cluster = await db.ProxmoxClusters.Include(c => c.Hosts).SingleOrDefaultAsync(c => c.Id == clusterId, token);
                if (cluster is null) return new(null, null, null, "Cluster not found.");
                var hosts = await _proxmoxHelpers.GetQueryableHostsAsync(cluster, token);
                var host = hosts.FirstOrDefault() ?? cluster.Hosts.OrderBy(h => h.Id).FirstOrDefault();
                if (host is null) return new(null, null, null, "No Proxmox host is available.");
                string endpoint = $"https://{host.HostAddress}:8006/api2/json";
                bool freshTicket = !string.IsNullOrWhiteSpace(host.TicketEnc) &&
                    !string.IsNullOrWhiteSpace(host.CsrfEnc) && host.TicketIssuedUtc is DateTime issued &&
                    DateTime.UtcNow - issued < MaxTicketAge;
                if (!freshTicket && !allowTicketLogin)
                    return new(null, null, null, "Policy not checked yet.");
                if (!freshTicket && !await AuthenticateAndStoreTicketForHostAsync(db, cluster, host, token))
                    return new(null, null, null, "Could not read the token policy using the configured credentials.");
                using var ticket = MakeBareClient();
                ApplyHostTicketHeaders(ticket, host);
                var policy = await ReadTokenPolicyAsync(ticket, endpoint, token);
                if (!HasStoredToken(cluster))
                    return new(policy, null, null, policy.RequirePrivilegeSeparation
                        ? "Privilege separation is required. Provision a token with the required ACLs and enter its ID and secret." : null);
                TokenInfo info;
                try { info = await ReadTokenInfoAsync(ticket, endpoint, cluster.ApiTokenId!, token); }
                catch (Exception) when (!token.IsCancellationRequested)
                { return new(policy, null, null, "The stored token metadata could not be verified."); }
                var expiry = info.Expire == 0 ? (DateTime?)null : DateTimeOffset.FromUnixTimeSeconds(info.Expire).UtcDateTime;
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string? warning = !TokenConforms(info, policy, now)
                    ? "The existing token does not meet the current policy. It may still work until expiration; prepare a compliant replacement."
                    : info.Expire != 0 && info.Expire <= now ? "The saved token has expired." : null;
                if (warning is null && policy.MaxLifetimeSeconds is long maximum &&
                    (long)(cluster.ApiTokenLifetimeDays ?? 180) * 86400 > maximum)
                    warning = "The requested BareProx token lifetime exceeds the datacenter maximum. The next renewal will use the permitted lifetime.";
                return new(policy, expiry, info.PrivilegeSeparated, warning);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug("Proxmox token policy lookup failed for cluster {ClusterId} ({ErrorType}).", clusterId, error.GetType().Name);
                return new(null, null, null, "The live Proxmox API token policy could not be verified.");
            }
        }

        /// <summary>
        /// Build (userId, tokenId). If ApiTokenId already includes "user@realm!tokenid",
        /// it is normalized and reused; otherwise we produce "bareprox-{clusterId}-{localHost}".
        /// </summary>
        private static (string userId, string tokenId) ParseUserAndTokenId(ProxmoxCluster cluster)
        {
            var user = (cluster.Username ?? throw new InvalidOperationException("Cluster.Username is required.")).Trim();

            var configured = cluster.ApiTokenId?.Trim();
            if (!string.IsNullOrWhiteSpace(configured) && configured.Contains('!'))
            {
                // Already full "user@realm!tokenid" — normalize empties only
                var idx = configured.IndexOf('!');
                var userPart = configured[..idx].Trim();
                var tokenPart = configured[(idx + 1)..].Trim();
                if (string.IsNullOrWhiteSpace(userPart)) userPart = user;
                if (string.IsNullOrWhiteSpace(tokenPart)) tokenPart = $"bareprox-{cluster.Id}-{GetLocalInstanceTag()}";
                tokenPart = ClampTokenId(tokenPart);
                return (userPart, tokenPart);
            }

            // Default token id: bareprox-{clusterId}-{localHost}
            var localTag = GetLocalInstanceTag();
            var baseId = string.IsNullOrWhiteSpace(configured)
                ? $"bareprox-{cluster.Id}-{localTag}"
                : $"{configured}-{localTag}";
            baseId = ClampTokenId(baseId);

            return (user, baseId);
        }

        private static string GetLocalInstanceTag()
        {
            var name = Environment.MachineName; // Or: System.Net.Dns.GetHostName()
            return SanitizeTokenIdPart(name);
        }

        private static string ClampTokenId(string s)
        {
            // Proxmox tolerates reasonably long IDs; keep under ~96 chars to be safe in UI/API.
            return s.Length > 96 ? s[..96] : s;
        }

        private static string SanitizeTokenIdPart(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "host";
            // Proxmox token id safe charset: letters, digits, '-', '_', '.'
            Span<char> buf = stackalloc char[s.Length];
            var j = 0;
            foreach (var ch in s)
            {
                if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.')
                    buf[j++] = ch;
                else
                    buf[j++] = '-';
            }
            // Trim leading/trailing dots or dashes to avoid awkward tokens
            var cleaned = new string(buf[..j]).Trim('.', '-');
            return string.IsNullOrWhiteSpace(cleaned) ? "host" : cleaned;
        }

        private static bool HasUsableToken(ProxmoxCluster c)
            => c.UseApiToken
               && !string.IsNullOrWhiteSpace(c.ApiTokenId)
               && !string.IsNullOrWhiteSpace(c.ApiTokenSecretEnc);

        private static bool IsTokenExpiringSoon(ProxmoxCluster c)
        {
            if (!c.UseApiToken || c.ApiTokenExpiresUtc is null) return false;
            var marginMinutes = Math.Max(1, c.ApiTokenRenewBeforeMinutes);
            return DateTime.UtcNow >= c.ApiTokenExpiresUtc.Value.AddMinutes(-marginMinutes);
        }

        /// <summary>
        /// Attaches Authorization header for API token. No CSRF required.
        /// </summary>
        private void ApplyApiToken(HttpClient client, ProxmoxCluster cluster)
        {
            client.DefaultRequestHeaders.Authorization = null;
            client.DefaultRequestHeaders.Remove("Cookie");
            client.DefaultRequestHeaders.Remove("CSRFPreventionToken");

            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", BuildApiTokenAuthorization(cluster));
        }

        private string BuildApiTokenAuthorization(ProxmoxCluster cluster) =>
            $"PVEAPIToken={cluster.ApiTokenId}={_encryptionService.Decrypt(cluster.ApiTokenSecretEnc!)}";

        /// <summary>
        /// Login to a specific host (by IP/hostname) and persist that host's ticket+CSRF.
        /// </summary>
        private async Task<bool> AuthenticateAndStoreTicketForHostAsync(
            ApplicationDbContext db, ProxmoxCluster cluster, ProxmoxHost host, CancellationToken ct)
        {
            // A 10-worker migration wave can hit an overloaded pveproxy and
            // receive HttpIOException(ResponseEnded) during ticket login.
            // Ticket acquisition (unlike migration mutations) may be retried
            // on transient transport / busy responses, with a small bound.
            using var http = MakeBareClient();
            var url = $"https://{host.HostAddress}:8006/api2/json/access/ticket";
            var form = new Dictionary<string, string>
            {
                ["username"] = cluster.Username,
                ["password"] = _encryptionService.Decrypt(cluster.PasswordHash)
            };

            try
            {
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(20));
                        using var content = new FormUrlEncodedContent(form);
                        using var res = await http.PostAsync(url, content, timeout.Token);
                        if (!res.IsSuccessStatusCode)
                        {
                            if (attempt < 3 &&
                                (res.StatusCode is HttpStatusCode.TooManyRequests or
                                    HttpStatusCode.BadGateway or
                                    HttpStatusCode.ServiceUnavailable or
                                    HttpStatusCode.GatewayTimeout))
                            {
                                _logger.LogWarning(
                                    "Proxmox ticket request returned a transient status {Status} " +
                                    "on host {Host} (attempt {Attempt}/3).",
                                    (int)res.StatusCode, host.HostAddress, attempt);
                                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct);
                                continue;
                            }
                            host.LastChecked = DateTime.UtcNow;
                            await db.SaveChangesAsync(ct);
                            return false;
                        }

                        var json = await res.Content.ReadAsStringAsync(timeout.Token);
                        using var doc = JsonDocument.Parse(json);
                        var data = doc.RootElement.GetProperty("data");
                        var ticket = data.GetProperty("ticket").GetString()!;
                        var csrf = data.GetProperty("CSRFPreventionToken").GetString()!;
                        host.TicketEnc = _encryptionService.Encrypt(ticket);
                        host.CsrfEnc = _encryptionService.Encrypt(csrf);
                        host.TicketIssuedUtc = DateTime.UtcNow;
                        host.LastChecked = DateTime.UtcNow;
                        await db.SaveChangesAsync(ct);
                        return true;
                    }
                    catch (HttpRequestException error) when (
                        attempt < 3 && !ct.IsCancellationRequested)
                    {
                        _logger.LogWarning(
                            "Proxmox ticket transport failed on host {Host} " +
                            "(attempt {Attempt}/3, exception {Type}); retrying.",
                            host.HostAddress, attempt, error.GetType().Name);
                        await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct);
                    }
                    catch (OperationCanceledException) when (
                        attempt < 3 && !ct.IsCancellationRequested)
                    {
                        _logger.LogWarning(
                            "Proxmox ticket request timed out on host {Host} " +
                            "(attempt {Attempt}/3); retrying.",
                            host.HostAddress, attempt);
                        await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct);
                    }
                }
                throw new HttpRequestException(
                    "Proxmox ticket acquisition exhausted its bounded transport retries.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                host.LastChecked = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                _logger.LogError(ex,
                    "Ticket auth failed for host {Host} (cluster {ClusterId})",
                    host.HostAddress, cluster.Id);
                return false;
            }
        }

        private void ApplyHostTicketHeaders(HttpClient client, ProxmoxHost host)
        {
            if (string.IsNullOrWhiteSpace(host.TicketEnc) || string.IsNullOrWhiteSpace(host.CsrfEnc))
                throw new InvalidOperationException("Missing ticket/CSRF for host.");

            var ticket = _encryptionService.Decrypt(host.TicketEnc);
            var csrf = _encryptionService.Decrypt(host.CsrfEnc);

            client.DefaultRequestHeaders.Authorization = null;
            client.DefaultRequestHeaders.Remove("Cookie");
            client.DefaultRequestHeaders.Remove("CSRFPreventionToken");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", $"PVEAuthCookie={ticket}");
            client.DefaultRequestHeaders.TryAddWithoutValidation("CSRFPreventionToken", csrf);
        }

        private HttpClient MakeBareClient() => _httpClientFactory.CreateClient("ProxmoxClient");

        private static ProxmoxHost? ResolveHostForUrl(ProxmoxCluster cluster, string urlOrPath)
        {
            if (Uri.TryCreate(urlOrPath, UriKind.Absolute, out var abs))
            {
                var hostName = abs.Host; // IP or DNS
                return cluster.Hosts.FirstOrDefault(h =>
                    string.Equals(h.HostAddress, hostName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(h.Hostname, hostName, StringComparison.OrdinalIgnoreCase));
            }
            return null; // relative; caller picks default
        }
    }
}
