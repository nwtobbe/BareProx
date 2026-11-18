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

using System.Text.Json;
using BareProx.Services.Security;
using Serilog.Events;

namespace BareProx.Services.Logging;

public sealed record SystemLogOptions(string MinimumLevel, bool IncludeExceptionStackTraces)
{
    public string OutputMinimumLevel { get; init; } = nameof(LogEventLevel.Information);
}

public sealed class SystemLogSettings
{
    internal const string LifecycleSource = "BareProx.SystemLifecycle";

    private readonly string path;
    private readonly object gate = new();
    private SystemLogOptions current;
    private volatile LogEventLevel outputMinimumLevel = LogEventLevel.Information;

    public SystemLogSettings(string path, bool includeStackTracesByDefault)
    {
        this.path = path;
        current = new SystemLogOptions(nameof(LogEventLevel.Information), includeStackTracesByDefault);

        try
        {
            using var input = File.OpenRead(path);
            var saved = JsonSerializer.Deserialize<SystemLogOptions>(input);
            if (saved is not null && TryParseLevel(saved.MinimumLevel, out var level) &&
                TryParseLevel(saved.OutputMinimumLevel, out var outputLevel))
            {
                current = saved with { MinimumLevel = level.ToString(), OutputMinimumLevel = outputLevel.ToString() };
                outputMinimumLevel = outputLevel;
            }
            else
                ReadError = true;
        }
        catch (FileNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ReadError = true;
        }
    }

    internal bool ReadError { get; }
    public SystemLogOptions Current => Volatile.Read(ref current);

    internal static bool TryParseLevel(string? value, out LogEventLevel level) =>
        Enum.TryParse(value, ignoreCase: true, out level) && Enum.IsDefined(level) &&
        string.Equals(value, level.ToString(), StringComparison.OrdinalIgnoreCase);

    internal bool ShouldWriteOutput(LogEvent entry) =>
        entry.Level >= outputMinimumLevel ||
        (entry.Level >= LogEventLevel.Information &&
         entry.Properties.TryGetValue("SourceContext", out var source) &&
         source is ScalarValue { Value: string sourceName } &&
         (sourceName == LifecycleSource || sourceName == typeof(OperatorAuditTrail).FullName));

    internal void Save(LogEventLevel level, bool includeExceptionStackTraces, LogEventLevel? outputLevel = null)
    {
        lock (gate)
        {
            var nextOutputLevel = outputLevel ?? outputMinimumLevel;
            var options = new SystemLogOptions(level.ToString(), includeExceptionStackTraces)
            {
                OutputMinimumLevel = nextOutputLevel.ToString()
            };
            // Publish the defaults only after the complete replacement is persisted.
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary,
                    JsonSerializer.Serialize(options, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            outputMinimumLevel = nextOutputLevel;
            Volatile.Write(ref current, options);
        }
    }
}
