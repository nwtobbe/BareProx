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
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Limits concurrent vCenter guest process API calls across native migration
/// workers in this BareProx process. One-shot process creation is globally
/// serialized and paced, in addition to the shared HTTP concurrency limit.
/// Only the narrowly validated, read-only process status action may be
/// repeated after an explicit transient HTTP response. No transport-error
/// retry or automatic replay of a guest process, GuestPrep or shutdown.
/// </summary>
internal static class NativeVcenterGuestProcessHttp
{
    private const int MaximumInFlight = 4;
    private const int MaximumStatusAttempts = 4;
    // Request concurrency alone does not prevent bursts of dozens of VMware
    // guest process starts. The gate holds until each one-shot HTTP response,
    // and spaces subsequent starts without touching the original guest PID.
    private static readonly TimeSpan MinimumCreateStartSpacing = TimeSpan.FromSeconds(2);
    private static readonly SemaphoreSlim InFlight = new(MaximumInFlight, MaximumInFlight);
    private static readonly SemaphoreSlim CreateGate = new(1, 1);
    private static DateTimeOffset NextCreateStartUtc;
    private static readonly Regex CreatePath = new(
        @"^/api/vcenter/vm/[A-Za-z0-9_-]{1,128}/guest/processes\?action=create$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex StatusPath = new(
        @"^/api/vcenter/vm/[A-Za-z0-9_-]{1,128}/guest/processes/[1-9][0-9]{0,18}\?action=get$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static async Task<HttpResponseMessage> PostCreateOnceAsync(
        HttpClient client, string path, HttpContent content, CancellationToken ct,
        Action<bool>? onThrottleWait = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(content);
        if (!CreatePath.IsMatch(path))
            throw new InvalidOperationException("Invalid one-shot vCenter guest process creation path.");
        // Never retry: even a 503 or lost response may follow a launch.
        return await SendOneShotPacedAsync(
            token => client.PostAsync(path, content, token), ct, onThrottleWait).ConfigureAwait(false);
    }

    internal static async Task<HttpResponseMessage> SendCreateOnceAsync(
        HttpClient client, HttpRequestMessage request, CancellationToken ct,
        Action<bool>? onThrottleWait = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Method != HttpMethod.Post ||
            request.RequestUri is null ||
            !CreatePath.IsMatch(request.RequestUri.OriginalString))
            throw new InvalidOperationException("Invalid one-shot vCenter guest process creation request.");
        // Preserve the original headers-only completion contract.
        return await SendOneShotPacedAsync(
            token => client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, token), ct, onThrottleWait)
            .ConfigureAwait(false);
    }

    // Serialize all process-create requests in this BareProx instance, not
    // their full guest-process lifetime. This does not retry a mutating POST,
    // cancel an already-started guest process or assert that a 503 means no
    // process started. Cancellation while waiting prevents a new POST.
    private static async Task<HttpResponseMessage> SendOneShotPacedAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> send,
        CancellationToken ct, Action<bool>? onThrottleWait = null)
    {
        bool createHeld = false, inFlightHeld = false;
        try
        {
            using (var wait = MigrationWaitProgress.Start("Waiting for vCenter guest-process start slot"))
            {
                onThrottleWait?.Invoke(true);
                try
                {
                    await CreateGate.WaitAsync(ct).ConfigureAwait(false);
                    createHeld = true;
                    var pause = NextCreateStartUtc - DateTimeOffset.UtcNow;
                    if (pause > TimeSpan.Zero)
                        await Task.Delay(pause, ct).ConfigureAwait(false);
                    await InFlight.WaitAsync(ct).ConfigureAwait(false);
                    inFlightHeld = true;
                }
                finally { onThrottleWait?.Invoke(false); }
            }
            {
                ct.ThrowIfCancellationRequested();
                // Reserve this start before sending. A rejected response or
                // ambiguous transport error still consumes the start slot.
                NextCreateStartUtc = DateTimeOffset.UtcNow + MinimumCreateStartSpacing;
                return await send(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (inFlightHeld) InFlight.Release();
            if (createHeld) CreateGate.Release();
        }
    }

    internal static async Task<HttpResponseMessage> PostStatusAsync(
        HttpClient client, string path, object credentials, CancellationToken ct,
        Action<bool>? onThrottleWait = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(credentials);
        if (!StatusPath.IsMatch(path))
            throw new InvalidOperationException("Only the read-only vCenter guest process status action may be retried.");

        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // Fresh request and body on every attempt. Never reuse the HTTP
            // content of a previous request, or retry action=create.
            using var content = new StringContent(
                JsonSerializer.Serialize(new { credentials }),
                Encoding.UTF8, "application/json");
            HttpResponseMessage response;
            bool held = false;
            try
            {
                using (var wait = MigrationWaitProgress.Start("Waiting for vCenter guest-process status slot"))
                {
                    onThrottleWait?.Invoke(true);
                    try
                    {
                        await InFlight.WaitAsync(ct).ConfigureAwait(false);
                        held = true;
                    }
                    finally { onThrottleWait?.Invoke(false); }
                }
                ct.ThrowIfCancellationRequested();
                response = await client.PostAsync(path, content, ct).ConfigureAwait(false);
            }
            finally
            {
                if (held) InFlight.Release();
            }

            if (attempt >= MaximumStatusAttempts || !IsTransientStatus(response.StatusCode))
                return response;

            var delay = Backoff(attempt, response.Headers.RetryAfter);
            response.Dispose();
            // The caller's preparation/verification deadline remains the
            // authority. A cancellation never becomes a successful receipt.
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private static bool IsTransientStatus(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout;

    private static TimeSpan Backoff(
        int attempt, System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter)
    {
        double seconds = attempt * 2;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            seconds = Math.Max(seconds, delta.TotalSeconds);
        else if (retryAfter?.Date is { } date)
            seconds = Math.Max(seconds, (date - DateTimeOffset.UtcNow).TotalSeconds);
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 2, 8));
    }
}


/// <summary>Sequential inspection budget. Only our own semaphore/pacing
/// waits are excluded; HTTP, guest polling, backoff and other work count.
/// A separate wall-clock cap and the original caller token always apply.
/// A timer racing with a pause may cancel, but is never reset after expiry.</summary>
internal sealed class NativeGuestInspectionDeadline : IDisposable
{
    internal static readonly TimeSpan MaximumThrottleAllowance = TimeSpan.FromMinutes(10);
    private readonly CancellationTokenSource _wall;
    private readonly CancellationTokenSource _active;
    private TimeSpan _remaining;
    private long _started;
    private bool _paused;
    private bool _operatorPaused;

    internal NativeGuestInspectionDeadline(CancellationToken caller, TimeSpan budget)
    {
        _remaining = budget;
        _wall = CancellationTokenSource.CreateLinkedTokenSource(caller);
        _wall.CancelAfter(budget + MaximumThrottleAllowance);
        _active = CancellationTokenSource.CreateLinkedTokenSource(_wall.Token);
        _started = Stopwatch.GetTimestamp();
        _active.CancelAfter(budget);
    }

    internal CancellationToken Token => _active.Token;
    internal bool WallExpired => _wall.IsCancellationRequested;
    internal TimeSpan Remaining
    {
        get
        {
            var value = _paused ? _remaining : _remaining - Stopwatch.GetElapsedTime(_started);
            return value > TimeSpan.Zero ? value : TimeSpan.Zero;
        }
    }

    internal void SetThrottled(bool waiting)
    {
        if (_operatorPaused || waiting == _paused || _active.IsCancellationRequested) return;
        if (waiting)
        {
            _remaining = Remaining;
            _paused = true;
            if (_remaining <= TimeSpan.Zero) _active.Cancel();
            else _active.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        else
        {
            _paused = false;
            _started = Stopwatch.GetTimestamp();
            if (_remaining <= TimeSpan.Zero) _active.Cancel();
            else _active.CancelAfter(_remaining);
        }
    }

    // Only the explicit pre-mutation APT Resume checkpoint may suspend the
    // wall cap. Caller cancellation remains linked throughout the pause.
    internal void SuspendForOperatorResume()
    {
        Token.ThrowIfCancellationRequested();
        if (_paused || _operatorPaused)
            throw new InvalidOperationException("Cannot suspend an already paused guest deadline.");
        _remaining = Remaining;
        _paused = true;
        _operatorPaused = true;
        _active.CancelAfter(Timeout.InfiniteTimeSpan);
        _wall.CancelAfter(Timeout.InfiniteTimeSpan);
        Token.ThrowIfCancellationRequested();
    }

    internal void RestartAfterOperatorResume(TimeSpan budget)
    {
        Token.ThrowIfCancellationRequested();
        if (!_operatorPaused)
            throw new InvalidOperationException("Guest deadline is not awaiting operator Resume.");
        _remaining = budget;
        _started = Stopwatch.GetTimestamp();
        _operatorPaused = false;
        _paused = false;
        _wall.CancelAfter(budget + MaximumThrottleAllowance);
        _active.CancelAfter(budget);
        Token.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        _active.Dispose();
        _wall.Dispose();
    }
}

// Messages are fixed internal inspection stages, not remote response text.
internal sealed class NativeGuestInspectionTimeoutException(string message, Exception inner)
    : TimeoutException(message, inner) { }
