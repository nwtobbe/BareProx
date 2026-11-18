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

using System.Globalization;
using System.Text.Json.Serialization;
using BareProx.Services.Security;
using Serilog.Core;
using Serilog.Events;

namespace BareProx.Services.Logging;

public sealed class LiveSystemLog : ILogEventSink
{
    private const int OperationCapacity = 1_000;
    private const int DiagnosticCapacity = 4_000;
    private const int BatchSize = 200;
    private const int MessageLimit = 8_000;

    private readonly object gate = new();
    private readonly Queue<Entry> operations = new(OperationCapacity);
    private readonly Queue<Entry> diagnostics = new(DiagnosticCapacity);
    private readonly Guid instance = Guid.NewGuid();
    private long lastSequence;
    private long lastOperationEvicted;
    private long lastDiagnosticEvicted;

    public sealed record Entry(long Sequence, DateTimeOffset Timestamp,
        [property: JsonIgnore] LogEventLevel Severity, string Source, string Category, string Message)
    {
        public string Level => Severity.ToString();
    }
    public sealed record Batch(Guid Instance, long Cursor, bool Reset, bool HasMore, Entry[] Entries, string[] Sources);

    public void Emit(LogEvent logEvent)
    {
        var source = GetString(logEvent, "SourceContext") ?? "BareProx";
        var category = GetString(logEvent, "LogCategory") ??
            (source == typeof(OperatorAuditTrail).FullName ? "Audit" : "");
        var message = logEvent.RenderMessage(CultureInfo.InvariantCulture) +
            GetString(logEvent, "ExceptionSummary");

        lock (gate)
        {
            var entry = new Entry(++lastSequence, logEvent.Timestamp, logEvent.Level,
                Bound(source, 512), category, Bound(message, MessageLimit));
            if (entry.Severity >= LogEventLevel.Information)
            {
                if (operations.Count == OperationCapacity) lastOperationEvicted = operations.Dequeue().Sequence;
                operations.Enqueue(entry);
            }
            else
            {
                if (diagnostics.Count == DiagnosticCapacity) lastDiagnosticEvicted = diagnostics.Dequeue().Sequence;
                diagnostics.Enqueue(entry);
            }
        }
    }

    internal Batch Read(Guid? clientInstance, long after, LogEventLevel minimumLevel,
        string? source, string? category, string? search)
    {
        bool reset;
        long latest;
        Entry[] recentOperations;
        Entry[] recentDiagnostics;
        bool includeDiagnostics = minimumLevel < LogEventLevel.Information;
        lock (gate)
        {
            latest = lastSequence;
            reset = clientInstance != instance || after > latest || after < lastOperationEvicted ||
                (includeDiagnostics && after < lastDiagnosticEvicted);
            recentOperations = operations.ToArray();
            recentDiagnostics = diagnostics.ToArray();
        }
        // Source choices include captured debug services even when the
        // current severity filter hides their entries.
        var sources = recentOperations.Concat(recentDiagnostics).Select(entry => entry.Source)
            .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        var captured = includeDiagnostics ? recentOperations.Concat(recentDiagnostics) : recentOperations;
        var matching = captured.Where(entry =>
            (reset || entry.Sequence > after) && entry.Severity >= minimumLevel &&
            (string.IsNullOrEmpty(source) || entry.Source == source) &&
            (string.IsNullOrEmpty(category) || entry.Category == category) &&
            (string.IsNullOrEmpty(search) || entry.Message.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                entry.Source.Contains(search, StringComparison.OrdinalIgnoreCase)));
        if (reset)
        {
            var newest = matching.OrderByDescending(entry => entry.Sequence).Take(BatchSize).ToArray();
            Array.Reverse(newest);
            return new Batch(instance, latest, true, false, newest, sources);
        }
        var page = matching.OrderBy(entry => entry.Sequence).Take(BatchSize + 1).ToArray();
        var hasMore = page.Length > BatchSize;
        return new Batch(instance, hasMore ? page[BatchSize - 1].Sequence : latest, false, hasMore,
            hasMore ? page[..BatchSize] : page, sources);
    }

    private static string? GetString(LogEvent logEvent, string key) =>
        logEvent.Properties.TryGetValue(key, out var property) && property is ScalarValue { Value: string value }
            ? value : null;

    private static string Bound(string value, int limit) =>
        value.Length <= limit ? value : value[..limit] + "…";
}
