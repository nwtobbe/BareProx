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

using System.Net.Http;
using System.Net.Sockets;
using Serilog.Core;
using Serilog.Events;

namespace BareProx.Services.Logging;

internal sealed class ExceptionSummaryEnricher(SystemLogSettings settings) : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        if (logEvent.Exception is not { } error)
            return;

        var summary = Summarize(error);
        // Always start with the concise explanation; append the original
        // exception only when the operator explicitly enables stack traces.
        if (settings.Current.IncludeExceptionStackTraces)
            summary += Environment.NewLine + error;

        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("ExceptionSummary", " | " + summary));
    }

    private static string Summarize(Exception error)
    {
        if (error is HttpRequestException http &&
            (http.HttpRequestError == HttpRequestError.NameResolutionError ||
                http.GetBaseException() is SocketException socket && IsDnsError(socket)))
        {
            // HttpClient appends the requested host and port to its message.
            // Retain the endpoint without repeating the socket error or stack.
            string message = FirstLine(http.Message);
            int start = message.LastIndexOf(" (", StringComparison.Ordinal);
            if (start >= 0 && message.EndsWith(')'))
            {
                string endpoint = message[(start + 2)..^1];
                if (Uri.TryCreate("http://" + endpoint, UriKind.Absolute, out var uri) &&
                    uri.Host.Length > 0 && uri.HostNameType != UriHostNameType.Unknown &&
                    uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" &&
                    uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
                    endpoint.Contains(':') && !endpoint.Any(char.IsWhiteSpace))
                    return "DNS lookup failed: unable to resolve " + endpoint + ".";
            }
            return "DNS lookup failed" + (message.Length == 0 ? "." : ": " + message);
        }

        if (error is SocketException directSocket && IsDnsError(directSocket))
            return "DNS lookup failed: " + FirstLine(directSocket.Message);

        var cause = error.GetBaseException();
        var summary = Describe(error);
        if (!ReferenceEquals(cause, error))
        {
            string causeMessage = FirstLine(cause.Message);
            // An outer exception often repeats the innermost message.
            if (causeMessage.Length == 0 ||
                !FirstLine(error.Message).Contains(causeMessage, StringComparison.OrdinalIgnoreCase))
                summary += " | Cause: " + Describe(cause);
        }
        return summary;
    }

    private static bool IsDnsError(SocketException error) =>
        error.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData;

    private static string Describe(Exception error)
    {
        string message = FirstLine(error.Message);
        return message.Length == 0 ? error.GetType().Name : error.GetType().Name + ": " + message;
    }

    private static string FirstLine(string value)
    {
        var message = value.AsSpan();
        var lineEnd = message.IndexOfAny('\r', '\n');
        if (lineEnd >= 0)
            message = message[..lineEnd];
        return message.Trim().ToString();
    }
}
