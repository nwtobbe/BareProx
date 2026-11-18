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
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BareProx.Services.Security;

public sealed partial class OperatorAuditTrail
{
    private const int DatabaseRetentionDays = 14;
    private const string ArchiveDateFormat = "yyyy-MM-dd";
    private const string ArchivePrefix = "audit-";
    private const string ArchiveSuffix = ".jsonl.gz";

    internal async Task ArchiveAsync(string directory, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        // A shared archive mount can only have one publisher at a time.
        await using var archiveLock = File.Open(Path.Combine(directory, ".archive.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await using var db = new SqliteConnection(connectionString);
        await db.OpenAsync(ct);
        await EnsureSchemaAsync(db, ct);

        var now = DateTimeOffset.UtcNow;
        var cutoff = StartOfUtcDay(now).AddDays(-DatabaseRetentionDays).ToUnixTimeMilliseconds();
        await using var oldest = db.CreateCommand();
        oldest.CommandText = "SELECT MIN(OccurredUtc) FROM OperatorAudit WHERE OccurredUtc < $cutoff;";
        oldest.Parameters.AddWithValue("$cutoff", cutoff);

        while (await oldest.ExecuteScalarAsync(ct) is long occurred)
        {
            var day = StartOfUtcDay(DateTimeOffset.FromUnixTimeMilliseconds(occurred));
            await ArchiveDayAsync(db, directory, day, ct);
        }

        var expiration = now.UtcDateTime.AddYears(-1);
        foreach (var file in Directory.EnumerateFiles(directory, $"{ArchivePrefix}*{ArchiveSuffix}"))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            if (name.StartsWith(ArchivePrefix, StringComparison.Ordinal) &&
                name.EndsWith(ArchiveSuffix, StringComparison.Ordinal) &&
                DateOnly.TryParseExact(name[ArchivePrefix.Length..^ArchiveSuffix.Length],
                    ArchiveDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
                File.GetLastWriteTimeUtc(file) <= expiration)
                File.Delete(file);
        }
    }

    private static DateTimeOffset StartOfUtcDay(DateTimeOffset timestamp) =>
        new(timestamp.UtcDateTime.Date, TimeSpan.Zero);

    private static async Task ArchiveDayAsync(SqliteConnection db, string directory,
        DateTimeOffset day, CancellationToken ct)
    {
        var dayName = day.ToString(ArchiveDateFormat, CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, $"{ArchivePrefix}{dayName}{ArchiveSuffix}");
        var pending = path + ".tmp";
        var start = day.ToUnixTimeMilliseconds();
        var end = day.AddDays(1).ToUnixTimeMilliseconds();

        // The writer reads a WAL snapshot without blocking live audit inserts.
        // Publish the complete archive before removing only the rows it copied.
        long throughId;
        try
        {
            File.Delete(pending);
            throughId = await WriteDailyArchiveAsync(db, path, pending, start, end, ct);
            if (throughId == 0)
                return;
            ct.ThrowIfCancellationRequested();
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }

        await using var prune = db.CreateCommand();
        prune.CommandText = """
            DELETE FROM OperatorAudit
            WHERE OccurredUtc >= $start AND OccurredUtc < $end AND Id <= $throughId;
            """;
        prune.Parameters.AddWithValue("$start", start);
        prune.Parameters.AddWithValue("$end", end);
        prune.Parameters.AddWithValue("$throughId", throughId);
        await prune.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long> WriteDailyArchiveAsync(SqliteConnection db,
        string path, string pending, long start, long end, CancellationToken ct)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        await using var output = new FileStream(pending, options);
        long lastCopiedId;
        await using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        await using (var writer = new StreamWriter(gzip, new UTF8Encoding(false), leaveOpen: true))
        {
            lastCopiedId = await MergeDailyEntriesAsync(db, path, writer, start, end, ct);
        }
        ct.ThrowIfCancellationRequested();
        output.Flush(flushToDisk: true);
        return lastCopiedId;
    }

    private static async Task<long> MergeDailyEntriesAsync(SqliteConnection db,
        string path, StreamWriter writer, long start, long end, CancellationToken ct)
    {
        using var original = OpenPreviousArchive(path);
        using var input = original is null
            ? null
            : new StreamReader(new GZipStream(original, CompressionMode.Decompress, leaveOpen: true));

        await using var query = db.CreateCommand();
        query.CommandText = $"""
            SELECT {EntryColumns} FROM OperatorAudit
            WHERE OccurredUtc >= $start AND OccurredUtc < $end
            ORDER BY OccurredUtc, Id;
            """;
        query.Parameters.AddWithValue("$start", start);
        query.Parameters.AddWithValue("$end", end);
        await using var rows = await query.ExecuteReaderAsync(ct);

        // If the previous run stopped between publication and deletion, merge
        // its archive with the rows still in SQLite and keep each entry once.
        var archived = await ReadArchivedEntryAsync(input, start, end, ct);
        long throughId = 0;
        while (await rows.ReadAsync(ct))
        {
            var row = ReadEntry(rows);
            while (archived is not null && CompareArchiveOrder(archived, row) <= 0)
            {
                if (archived != row)
                    await WriteArchivedEntryAsync(writer, archived, ct);
                archived = await ReadArchivedEntryAsync(input, start, end, ct);
            }
            await WriteArchivedEntryAsync(writer, row, ct);
            throughId = Math.Max(throughId, row.Id);
        }
        while (archived is not null)
        {
            await WriteArchivedEntryAsync(writer, archived, ct);
            archived = await ReadArchivedEntryAsync(input, start, end, ct);
        }
        return throughId;
    }

    private static FileStream? OpenPreviousArchive(string path)
    {
        try { return File.OpenRead(path); }
        catch (FileNotFoundException) { return null; }
    }

    private static async Task<Entry?> ReadArchivedEntryAsync(StreamReader? reader,
        long start, long end, CancellationToken ct)
    {
        if (reader is null || await reader.ReadLineAsync(ct) is not { } line)
            return null;

        var entry = JsonSerializer.Deserialize<Entry>(line, JsonSerializerOptions.Web);
        if (entry is null || entry.Id <= 0 || entry.OccurredUtc.ToUnixTimeMilliseconds() < start ||
            entry.OccurredUtc.ToUnixTimeMilliseconds() >= end)
            throw new InvalidDataException("Audit archive contains an invalid entry for the archived UTC day.");
        return entry;
    }

    private static int CompareArchiveOrder(Entry left, Entry right)
    {
        var order = left.OccurredUtc.CompareTo(right.OccurredUtc);
        if (order != 0) return order;
        order = left.Id.CompareTo(right.Id);
        return order != 0 ? order : StringComparer.Ordinal.Compare(left.RequestId, right.RequestId);
    }

    private static Task WriteArchivedEntryAsync(StreamWriter writer, Entry entry, CancellationToken ct) =>
        writer.WriteLineAsync(JsonSerializer.Serialize(entry, JsonSerializerOptions.Web).AsMemory(), ct);
}

internal sealed class OperatorAuditArchiveWorker(OperatorAuditTrail audit,
    ILogger<OperatorAuditArchiveWorker> logger, string directory) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await audit.ArchiveAsync(directory, stoppingToken);
            }
            catch (Exception error) when (error is SqliteException or IOException or
                UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                logger.LogWarning(error, "Audit archive maintenance failed. BareProx will retry.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
