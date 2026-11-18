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

// BareProx — consolidated migration-support helpers, source-only organization.
// Each original file retains a separate namespace block to isolate using scopes.


// ===== MigrationDnsRetry.cs (original declarations) =====
namespace BareProx.Services.Migration.Safety
{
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
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;


/// <summary>
/// Short, cancellation-aware retries for migration HTTP requests that are
/// known to have failed during DNS resolution (before connection).
/// Call ONLY for read-only operations or an explicitly proven pre-delivery
/// request such as vCenter session login with a NameResolutionError.
/// Never retry an ONTAP snapshot/clone create, delete, or an uncertain write.
/// </summary>
internal static class MigrationDnsRetry
{
    public static async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await request(ct).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (
                attempt < 2 && !ct.IsCancellationRequested && IsNameResolutionFailure(error))
            {
                // 1 s, then 2 s; do not change caller/client timeouts
                // or hide a sustained DNS failure from existing diagnostics.
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct)
                    .ConfigureAwait(false);
            }
        }
    }

    private static bool IsNameResolutionFailure(HttpRequestException error)
    {
        if (error.HttpRequestError == HttpRequestError.NameResolutionError)
            return true;

        for (Exception? inner = error.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is SocketException socket)
                return socket.SocketErrorCode is
                    SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain;
        }
        return false;
    }
}
}

// ===== MigrationHttpReadRetry.cs (original declarations) =====
namespace BareProx.Services.Migration.Safety
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;


/// <summary>
/// Bounded retries for read-only migration HTTP GET requests. The HTTP verb
/// is fixed here: callers cannot accidentally resubmit a snapshot DELETE,
/// clone/create POST, guest action or session mutation after a lost reply.
/// No retry on authentication, invalid TLS, bad requests or unknown outcomes
/// of state-changing requests. A final HTTP response is returned unchanged.
/// </summary>
internal static class MigrationHttpReadRetry
{
    private const int MaximumAttempts = 3;
    private static readonly TimeSpan SharedSnapshotRequestTimeout = TimeSpan.FromSeconds(10);

    internal static Task<HttpResponseMessage> GetForSharedSnapshotAsync(
        HttpClient client, string uri, CancellationToken ct, bool reconciling = false) =>
        GetAsync(client, uri, ct, requestTimeout: SharedSnapshotRequestTimeout,
            maximumAttempts: reconciling ? MaximumAttempts : 6);

    internal static async Task<HttpResponseMessage> GetAsync(
        HttpClient client, string relativeOrAbsoluteUri, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? wait = null, TimeSpan? requestTimeout = null,
        int maximumAttempts = MaximumAttempts)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeOrAbsoluteUri);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumAttempts, 1);
        wait ??= Task.Delay;

        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = requestTimeout.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
            request?.CancelAfter(requestTimeout.GetValueOrDefault());
            try
            {
                // Default GetAsync buffers the response so transient failures
                // while receiving small REST payloads are also retryable.
                var response = await client.GetAsync(relativeOrAbsoluteUri, request?.Token ?? ct)
                    .ConfigureAwait(false);
                if (attempt >= maximumAttempts || !IsTransientStatus(response.StatusCode))
                    return response;

                var delay = RetryDelay(attempt, response.Headers.RetryAfter);
                response.Dispose();
                await wait(delay, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (
                attempt < maximumAttempts && !ct.IsCancellationRequested &&
                IsTransientTransport(error))
            {
                await wait(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                attempt < maximumAttempts && !ct.IsCancellationRequested)
            {
                // Only a per-request timeout, not the caller's cancellation,
                // can be retried. A cancelled migration stops immediately.
                await wait(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    internal static bool IsTransientStatus(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or
            HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout;

    private static TimeSpan RetryDelay(
        int attempt, System.Net.Http.Headers.RetryConditionHeaderValue? header)
    {
        // Never accept an unbounded Retry-After value from an endpoint.
        var seconds = (double)attempt;
        if (header?.Delta is { } delta && delta > TimeSpan.Zero)
            seconds = Math.Max(seconds, delta.TotalSeconds);
        else if (header?.Date is { } date)
            seconds = Math.Max(seconds, (date - DateTimeOffset.UtcNow).TotalSeconds);
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 5));
    }

    internal static bool IsTransientTransport(HttpRequestException error)
    {
        // Do not retry certificate, authentication, protocol or malformed
        // responses. A GET with a connection reset can safely be replayed.
        if (error.HttpRequestError is HttpRequestError.NameResolutionError or
            HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded)
            return true;

        if (error.HttpRequestError != HttpRequestError.Unknown)
            return false;

        for (Exception? inner = error.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is SocketException socket)
                return socket.SocketErrorCode is
                    SocketError.HostNotFound or SocketError.NoData or
                    SocketError.TryAgain or SocketError.TimedOut or
                    SocketError.ConnectionReset or SocketError.ConnectionAborted or
                    SocketError.ConnectionRefused or SocketError.HostUnreachable or
                    SocketError.NetworkUnreachable;
        }
        return false;
    }
}
}

// ===== MigrationSnapshotHttpClient.cs (original declarations) =====
namespace BareProx.Services.Migration.Safety
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;


/// <summary>
/// Migration safety-snapshot transport only. Three DNS retries after the
/// first attempt, never retries an accepted or uncertain snapshot request.
/// Redirects MUST be disabled: a DNS error after following a POST redirect
/// would not prove that the original server never received the request.
/// </summary>
internal sealed class MigrationSnapshotHttpClient : IDisposable
{
    private readonly HttpClient _client;
    private readonly ILogger _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;

    public MigrationSnapshotHttpClient(HttpClient authenticatedClient, ILogger logger)
        : this(CreateHandler(), logger, Task.Delay)
    {
        ArgumentNullException.ThrowIfNull(authenticatedClient);
        _client.Timeout = authenticatedClient.Timeout;
        _client.DefaultRequestHeaders.Authorization =
            authenticatedClient.DefaultRequestHeaders.Authorization;
    }

    // Isolated fixtures inject a synthetic handler; production always uses
    // CreateHandler so a redirect cannot turn a later DNS error into replay.
    internal MigrationSnapshotHttpClient(HttpMessageHandler handler, ILogger logger,
        Func<TimeSpan, CancellationToken, Task> wait)
    {
        _client = new HttpClient(handler);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _wait = wait ?? throw new ArgumentNullException(nameof(wait));
    }

    internal static HttpClientHandler CreateHandler() => new()
    {
        // Match the existing NetappClient certificate policy in app Program.cs,
        // but isolate no-redirect/no-cookie behavior to migration snapshots.
        // Backup/restore continues to use its original named client unchanged.
        AllowAutoRedirect = false,
        UseCookies = false,
        ServerCertificateCustomValidationCallback =
            HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
    };

    public Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);

    public Task<HttpResponseMessage> PostAsync(string url, string json, CancellationToken ct) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }, ct);

    private async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> createRequest, CancellationToken ct)
    {
        for (int retry = 0; ; retry++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Fresh message/content, same pinned URL and snapshot body.
                using var request = createRequest();
                return await _client.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (
                retry < 3 && !ct.IsCancellationRequested &&
                error.HttpRequestError == HttpRequestError.NameResolutionError)
            {
                // Typed DNS failure with redirects disabled means no HTTP
                // request reached ONTAP. Do not broaden this to socket errors,
                // response loss, timeouts, TLS failures or HTTP status codes.
                int delay = retry + 1;
                _logger.LogWarning(
                    "Migration ONTAP DNS lookup failed before connection; retry {Retry}/3 in {Delay} seconds.",
                    retry + 1, delay);
                await _wait(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
            }
        }
    }

    public void Dispose() => _client.Dispose();
}
}
