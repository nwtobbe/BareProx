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

using Serilog.Core;
using Serilog.Events;

namespace BareProx.Services.Logging;

internal sealed class ExceptionSummaryEnricher(SystemLogSettings settings) : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        if (logEvent.Exception is not { } error)
            return;

        if (settings.Current.IncludeExceptionStackTraces)
        {
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty(
                "ExceptionSummary", Environment.NewLine + error));
            return;
        }

        var cause = error.GetBaseException();
        var summary = Describe(error);
        if (!ReferenceEquals(cause, error))
            summary += " | Cause: " + Describe(cause);

        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("ExceptionSummary", " | " + summary));
    }

    private static string Describe(Exception error)
    {
        var message = error.Message.AsSpan();
        var lineEnd = message.IndexOfAny('\r', '\n');
        if (lineEnd >= 0)
            message = message[..lineEnd];
        message = message.Trim();

        return message.IsEmpty
            ? error.GetType().Name
            : error.GetType().Name + ": " + message.ToString();
    }
}
