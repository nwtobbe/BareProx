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

using System.Data.Common;
using System.Runtime.CompilerServices;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Serilog;
using Serilog.Events;

namespace BareProx.Services.Logging;

// Mirror the same VM log entries the operator sees. Explicit transactions
// publish only on commit, so failed retries and rollback never report Done.
internal sealed class MigrationSystemLog : DbTransactionInterceptor
{
    private static readonly ConditionalWeakTable<DbTransaction, List<MigrationQueueLog>> Pending = new();
    private static Serilog.ILogger Logger => Log.ForContext<MigrationSystemLog>()
        .ForContext("LogCategory", "Migration");

    internal static MigrationQueueLog[] Capture(DbContext db) =>
        Logger.IsEnabled(LogEventLevel.Fatal)
            ? db.ChangeTracker.Entries<MigrationQueueLog>()
                .Where(x => x.State == EntityState.Added && x.Entity.Id == 0)
                .Select(x => x.Entity).ToArray()
            : [];

    internal static void Saved(DbContext db, MigrationQueueLog[] entries)
    {
        if (entries.Length == 0) return;
        if (db.Database.CurrentTransaction is { } transaction)
        {
            var buffer = Pending.GetOrCreateValue(transaction.GetDbTransaction());
            lock (buffer) buffer.AddRange(entries);
        }
        else
            Write(entries);
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
        ReportCommitted(transaction);

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ReportCommitted(transaction);
        return Task.CompletedTask;
    }

    private static void ReportCommitted(DbTransaction transaction)
    {
        if (Pending.TryGetValue(transaction, out var entries) && Pending.Remove(transaction))
            Write(entries);
    }

    private static void Write(IEnumerable<MigrationQueueLog> entries)
    {
        var logger = Logger;
        foreach (var row in entries)
        {
            var level = row.Level?.ToUpperInvariant() switch
            {
                "FATAL" or "CRITICAL" => LogEventLevel.Fatal,
                "ERROR" => LogEventLevel.Error,
                "WARN" or "WARNING" => LogEventLevel.Warning,
                "TRACE" or "VERBOSE" or "DEBUG" => LogEventLevel.Debug,
                _ => LogEventLevel.Information
            };
            if (row.ItemId > 0)
                logger.Write(level, "Migration #{QueueId} {VmName} · {Step} · {Detail}",
                    row.ItemId, row.ServerName ?? "", row.Step, row.Message);
            else
                logger.Write(level, "Migration queue · {Step} · {Detail}", row.Step, row.Message);
        }
    }
}
