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

using System.Diagnostics;
using BareProx.Services.Migration;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Serilog;
using Serilog.Events;

namespace BareProx.Services.Logging;

// Observe HttpClient's request/response events, including directly constructed
// clients. Do not subscribe to HttpRequestOut activities or inject headers.
internal sealed class HttpApiLog : IDisposable
{
    private const string RequestEvent = "System.Net.Http.Request";
    private const string ResponseEvent = "System.Net.Http.Response";
    private static readonly string[] ApiPrefixes =
    [
        "/api2/json/", "/api2/extjs/", "/api/vcenter/", "/api/session",
        "/rest/vcenter/", "/rest/com/vmware/", "/api/cluster/", "/api/storage/",
        "/api/network/", "/api/svm/", "/api/snapmirror/", "/api/protocols/",
        "/api/private/cli/", "/api/support/", "/api/security/"
    ];
    private static Serilog.ILogger Logger => Log.ForContext<HttpApiLog>().ForContext("LogCategory", "HttpApi");

    private readonly IDisposable listeners;
    private IDisposable? client;

    internal HttpApiLog()
    {
        listeners = DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(listener =>
        {
            if (listener.Name == "HttpHandlerDiagnosticListener")
                client = listener.Subscribe(
                    new Observer<KeyValuePair<string, object?>>(RecordClientEvent),
                    name => (name is RequestEvent or ResponseEvent) && Logger.IsEnabled(LogEventLevel.Debug));
        }));
    }

    private static void RecordClientEvent(KeyValuePair<string, object?> entry)
    {
        if (entry.Value is not { } data) return;
        var type = data.GetType();
        if (type.GetProperty("LoggingRequestId")?.GetValue(data) is not Guid id || id == Guid.Empty)
            return;
        var logger = Logger;
        var correlation = id.ToString("N")[..12];
        if (entry.Key == RequestEvent &&
            type.GetProperty("Request")?.GetValue(data) is HttpRequestMessage request)
        {
            var queueId = MigrationQueuePlayback.CurrentWorkerQueueId;
            var vm = queueId > 0 ? $" (migration #{queueId})" : "";
            logger.Debug("HTTP out {CallId} · {Method} {Endpoint}{Migration:l}",
                correlation, request.Method.Method, Endpoint(request.RequestUri), vm);
        }
        else if (entry.Key == ResponseEvent)
        {
            var outcome = type.GetProperty("Response")?.GetValue(data) is HttpResponseMessage response
                ? ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : type.GetProperty("RequestTaskStatus")?.GetValue(data)?.ToString() ?? "No response";
            logger.Debug("HTTP out {CallId} · {Outcome:l}", correlation, outcome);
        }
    }

    private static string Endpoint(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true }) return "Unknown endpoint";
        // Uri.Authority omits userinfo. Signed guest-transfer and other
        // unfamiliar paths are omitted as they may contain credentials.
        var path = uri.AbsolutePath;
        if (ApiPrefixes.Any(prefix => prefix.EndsWith('/')
            ? path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                path.Equals(prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            : path.Equals(prefix, StringComparison.OrdinalIgnoreCase)))
            return uri.Authority + path;
        return uri.Authority;
    }

    internal static async Task ObserveIncomingAsync(HttpContext context, RequestDelegate next)
    {
        if (context.GetEndpoint() is not RouteEndpoint endpoint)
        {
            await next(context).ConfigureAwait(false);
            return;
        }
        var controller = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
        var logger = controller?.ControllerTypeInfo.FullName is { } source
            ? Log.ForContext("SourceContext", source).ForContext("LogCategory", "HttpApi")
            : Logger;
        var start = Stopwatch.GetTimestamp();
        var route = endpoint.RoutePattern.RawText ?? "(route)";
        try
        {
            await next(context).ConfigureAwait(false);
            logger.Debug("HTTP in · {Method} {Route} · {StatusCode} in {ElapsedMs:0} ms",
                context.Request.Method, route, context.Response.StatusCode,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        catch (Exception error)
        {
            logger.Debug("HTTP in · {Method} {Route} · {Outcome} in {ElapsedMs:0} ms",
                context.Request.Method, route, error.GetType().Name,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            throw;
        }
    }

    public void Dispose()
    {
        listeners.Dispose();
        client?.Dispose();
    }

    private sealed class Observer<T>(Action<T> receive) : IObserver<T>
    {
        public void OnNext(T value) => receive(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
