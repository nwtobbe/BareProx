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

using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Proxmox.Migration;
using Microsoft.EntityFrameworkCore;
using System.Data;
using System.Text.Json;

namespace BareProx.Services.Migration.Planning;

internal static class GuestPrepHaCompletion
{
    internal const string PendingStatus = "AutomationNativeFinalizing";
    internal const string Intent = "GuestPrepHaRegistrationStarted";
    internal const string Verified = "GuestPrepHaRegistrationVerified";

    // Called only by a successful automatic completion path, immediately
    // before Done. A failed/warning migration never grants HA ownership.
    internal static async Task<string?> CompleteAsync(DbContext db, ApplicationDbContext infrastructure,
        IProxmoxMigration pve, MigrationQueueItem item, bool hasWarning, CancellationToken ct, Guid? attempt = null)
    {
        if (!await GuestPrepPlanStore.HasHaSelectionAsync(db, item, ct)) return null;
        async Task Log(string step, string level, string message, object? receipt = null)
        {
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog { ItemId = item.Id, ServerName = item.Name,
                Utc = DateTime.UtcNow, Step = step, Level = level, Message = message,
                DataJson = receipt is null ? null : JsonSerializer.Serialize(receipt) });
            await db.SaveChangesAsync(ct);
        }
        if (hasWarning || await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
            x.ItemId == item.Id && (x.Level == "Error" ||
                ((x.Level == "Warning" || x.Level == "Warn") &&
                    !NativeVerificationTimeoutPause.TimeoutActivitySteps.Contains(x.Step))), ct))
        {
            await Log("GuestPrepHaSkipped", "Info", "HA registration skipped: migration has warnings. Enable HA manually after resolving them.");
            return null;
        }
        var target = await MigrationQueuedTargetResolver.ReadAsync(db, item, ct);
        var host = await infrastructure.ProxmoxHosts.AsNoTracking().SingleAsync(x => x.Id == target.ProxmoxHostId, ct);
        var node = string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname;
        // A durable one-shot intent is required before the only HA write.
        // Never automatically retry an uncertain registration after restart.
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            if (attempt.HasValue) await GuestPrepPlanStore.RequirePinnedAttemptAsync(db, item, attempt.Value, ct);
            if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == item.Id && x.Step == Intent, ct))
                throw new InvalidOperationException("HA registration already entered; inspect original result before recovery.");
            var plan = await GuestPrepPlanStore.ReadHeadAsync((MigrationDbContext)db, item.Id, ct);
            await Log(Intent, "Info", "Final migration step: registering the verified VM with Proxmox HA.",
                new { item.Id, item.VmId, target.ClusterId, target.ProxmoxHostId, Attempt = attempt,
                    plan!.Revision, plan.PlanDigest });
            await tx.CommitAsync(ct);
        }
        try
        {
            await pve.EnableHaAsync(node!, target.ClusterId, item.VmId!.Value, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            const string warning = "HA registration could not be verified. Inspect Proxmox HA before manual recovery; no automatic retry will run.";
            await Log("GuestPrepHaWarning", "Warning", warning);
            return warning;
        }
        // A database failure remains fatal; it must not be downgraded into
        // a guest/HA warning or cause the external HA write to be repeated.
        await Log(Verified, "Info", "Proxmox HA registration verified; requested state is started.");
        return null;
    }
}
