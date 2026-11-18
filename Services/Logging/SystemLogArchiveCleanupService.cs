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

namespace BareProx.Services.Logging;

/// <summary>
/// Serilog's file retention tracks rolled .txt files, but archived .txt.gz
/// files are no longer visible to its retention policy. Retain the same
/// 30-day window for those application log archives, including archives
/// created by earlier versions of BareProx.
/// </summary>
internal sealed class SystemLogArchiveCleanupService(
    string logFolder,
    ILogger<SystemLogArchiveCleanupService> logger) : BackgroundService
{
    private const int RetentionDays = 30;
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Prune existing archives immediately on application startup, then
            // continue daily so a long-running BareProx instance stays bounded.
            Cleanup(stoppingToken);
            using var timer = new PeriodicTimer(CleanupInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
                Cleanup(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown.
        }
    }

    private void Cleanup(CancellationToken ct)
    {
        // UTC is used for date-based log filenames, independent of the
        // application's display timezone. Include today's and the previous
        // 30 calendar dates; never remove an archive from the current day.
        var oldestRetainedDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-RetentionDays));
        int deleted = 0;

        try
        {
            foreach (var path in Directory.EnumerateFiles(logFolder, "log-*.txt.gz",
                SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();

                // Strictly target BareProx application logs. Audit archives,
                // unrelated .gz files, and uncompressed active logs are excluded.
                if (!TryArchiveDate(Path.GetFileName(path), out var date) ||
                    date >= oldestRetainedDate)
                    continue;

                try
                {
                    File.Delete(path);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Unable to remove expired application log archive {File}.",
                        Path.GetFileName(path));
                }
            }

            if (deleted > 0)
                logger.LogInformation(
                    "Removed {Count} expired compressed application log archive(s) older than {Cutoff}.",
                    deleted, oldestRetainedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Application log archive cleanup could not enumerate {Folder}.",
                logFolder);
        }
    }

    private static bool TryArchiveDate(string name, out DateOnly date)
    {
        date = default;
        const string prefix = "log-";
        const string suffix = ".txt.gz";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) ||
            !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return false;

        var value = name[prefix.Length..^suffix.Length];
        if (value.Length < 8 ||
            !DateOnly.TryParseExact(value[..8], "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out date))
            return false;

        // Serilog can append _001, _002, etc. when a file hits its size limit.
        // Do not delete any file that merely looks similar to a log archive.
        if (value.Length == 8)
            return true;

        if (value[8] != '_' || value.Length == 9)
            return false;

        for (int i = 9; i < value.Length; i++)
            if (value[i] is < '0' or > '9')
                return false;

        return true;
    }
}
