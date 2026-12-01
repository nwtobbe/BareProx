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
using System.Text.RegularExpressions;

namespace BareProx.Services.Logging;

/// <summary>Read-only access to the configured rolling application logs.
/// Audit archives and arbitrary paths are intentionally excluded.</summary>
public sealed class SystemLogFiles(string logFolder)
{
    private static readonly Regex FileNamePattern = new(
        @"\Alog-(?<date>[0-9]{8})(?:_(?<part>[0-9]+))?\.txt(?:\.gz)?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public sealed record Entry(string Name, long SizeBytes, DateTime ModifiedUtc,
        bool Compressed, DateOnly LogDate, int Part);

    private static bool TryName(string? name, out DateOnly date, out int part)
    {
        date = default;
        part = 0;
        if (string.IsNullOrEmpty(name) || name.Length > 80) return false;
        var match = FileNamePattern.Match(name);
        return match.Success &&
            DateOnly.TryParseExact(match.Groups["date"].Value, "yyyyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out date) &&
            (!match.Groups["part"].Success || int.TryParse(match.Groups["part"].Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out part));
    }

    private static bool IsRegularFile(FileInfo file) =>
        file.Exists && (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
        file.LinkTarget == null;

    public IReadOnlyList<Entry> List()
    {
        var entries = new List<Entry>();
        foreach (var path in Directory.EnumerateFiles(logFolder, "log-*.txt*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if (!TryName(name, out var date, out int part)) continue;
            try
            {
                var file = new FileInfo(path);
                if (!IsRegularFile(file)) continue;
                entries.Add(new Entry(name, file.Length, file.LastWriteTimeUtc,
                    name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase), date, part));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A retention/rollover operation may remove the file while listing.
            }
        }
        return entries.OrderByDescending(x => x.LogDate).ThenByDescending(x => x.Part)
            .ThenBy(x => x.Compressed).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
    }

    public FileStream? Open(string? name)
    {
        if (!TryName(name, out _, out _)) return null;
        // The configured directory is trusted; only strict, top-level rolling
        // filenames are accepted. Reject symlinks/reparse points.
        var file = new FileInfo(Path.Combine(logFolder, name!));
        if (!IsRegularFile(file)) return null;
        return new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }
}
