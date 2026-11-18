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
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// D4 lifecycle checkpoint evidence for the EXISTING Windows/Linux full GuestPrep
/// bundles. A "verified" event means the existing checkpoint returned with its
/// source-bound success proof; it does NOT assert that any individual selected
/// operation succeeded. There is no automatic replay after an uncertain start.
/// </summary>
internal static class NativeGuestPrepBundleCheckpointJournal
{
    internal const string StartedStep = "GuestPrepBundleStarted";
    internal const string VerifiedStep = "GuestPrepBundleVerified";

    private sealed record Receipt(int SchemaVersion, int QueueItemId, Guid AttemptToken,
        int Revision, string PlanDigest, string Phase);

    internal static Task StartAsync(DbContext db, int queueId, Guid attempt,
        GuestPrepPhase phase, CancellationToken ct) =>
        AppendAsync(db, queueId, attempt, phase, verified: false, ct);

    internal static Task VerifyAsync(DbContext db, int queueId, Guid attempt,
        GuestPrepPhase phase, CancellationToken ct) =>
        AppendAsync(db, queueId, attempt, phase, verified: true, ct);

    private static async Task AppendAsync(DbContext db, int queueId, Guid attempt,
        GuestPrepPhase phase, bool verified, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (queueId <= 0 || attempt == Guid.Empty ||
            phase is not (GuestPrepPhase.BeforeShutdown or GuestPrepPhase.FinalCutover))
            throw new InvalidDataException("Unsupported Guest Prep bundle checkpoint identity or phase.");

        // Existing pre-D3 jobs retain their route. D4 evidence is written
        // only to the authoritative dedicated migration database with a plan.
        if (db is not MigrationDbContext migration) return;
        var queued = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct);
        var plan = await GuestPrepPlanStore.ReadHeadAsync(migration, queueId, ct);
        if (plan is null) return;
        await GuestPrepPlanStore.RequirePinnedAttemptAsync(db, queued, attempt, ct);

        // Bound the journal query and reject malformed, duplicate or
        // conflicting prior evidence rather than guessing it is safe to
        // restart a potentially modifying Guest Operations process.
        var rows = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                (x.Step == StartedStep || x.Step == VerifiedStep))
            .OrderBy(x => x.Id)
            .Select(x => new { x.Step, x.DataJson }).Take(5).ToArrayAsync(ct);
        if (rows.Length >= 5)
            throw new InvalidDataException("Ambiguous Guest Prep bundle checkpoint history.");

        Receipt? Read(string step, GuestPrepPhase target)
        {
            Receipt? match = null;
            foreach (var row in rows)
            {
                Receipt? receipt;
                try { receipt = JsonSerializer.Deserialize<Receipt>(row.DataJson ?? ""); }
                catch (JsonException)
                {
                    throw new InvalidDataException("Malformed Guest Prep bundle checkpoint evidence.");
                }
                if (receipt is null ||
                    receipt.SchemaVersion != GuestPrepPlan.CurrentSchemaVersion ||
                    receipt.QueueItemId != queueId || receipt.AttemptToken != attempt ||
                    receipt.Revision != plan.Revision ||
                    !string.Equals(receipt.PlanDigest, plan.PlanDigest, StringComparison.Ordinal) ||
                    !Enum.TryParse<GuestPrepPhase>(receipt.Phase, out var recorded) ||
                    recorded is not (GuestPrepPhase.BeforeShutdown or GuestPrepPhase.FinalCutover))
                    throw new InvalidDataException("Guest Prep bundle checkpoint is not bound to the original plan/attempt.");
                if (row.Step == step && recorded == target)
                {
                    if (match is not null)
                        throw new InvalidDataException("Duplicate Guest Prep bundle checkpoint.");
                    match = receipt;
                }
            }
            return match;
        }

        var phaseName = phase.ToString();
        if (!verified)
        {
            if (Read(StartedStep, phase) is not null || Read(VerifiedStep, phase) is not null)
                throw new InvalidOperationException(
                    "Guest Prep bundle phase was already entered; automatic replay is forbidden.");
            if (phase == GuestPrepPhase.FinalCutover &&
                Read(VerifiedStep, GuestPrepPhase.BeforeShutdown) is null)
                throw new InvalidOperationException(
                    "Final Guest Prep cannot start without verified initial preparation.");
        }
        else
        {
            if (Read(StartedStep, phase) is null ||
                Read(VerifiedStep, phase) is not null)
                throw new InvalidOperationException(
                    "Guest Prep bundle completion has no unique earlier start or was already recorded.");
        }

        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, ServerName = queued.Name, Utc = DateTime.UtcNow,
            Step = verified ? VerifiedStep : StartedStep, Level = "Info",
            DataJson = JsonSerializer.Serialize(new Receipt(
                GuestPrepPlan.CurrentSchemaVersion, queueId, attempt,
                plan.Revision, plan.PlanDigest, phaseName)),
            Message = verified
                ? (phase == GuestPrepPhase.FinalCutover
                    ? "Original Guest Prep final cutover checkpoint verified VMware source powered off."
                    : "Original Guest Prep bundle returned a verified source-bound preparation receipt.")
                : (phase == GuestPrepPhase.FinalCutover
                    ? "Final Guest Prep intent recorded before irreversible shutdown; no automatic retry."
                    : "Guest Prep bundle intent recorded before guest changes; no automatic retry.")
        });
        await db.SaveChangesAsync(ct);
    }
}
