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
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Plans pending native and legacy routes for the shared automated queue owner
/// and atomically claims legacy staging jobs only. Native jobs must be
/// separately reserved through their immutable route and exclusive database
/// lease; no parallel independent queue dispatcher is permitted.
///
/// Atomic status transitions prevent stale tracked-entity SaveChanges from
/// overwriting a competing claim. An item already in AutomationStaged
/// retains its existing legacy resume behavior.
/// </summary>
public sealed class NativeQcow2SingleDispatcherAdmissionService
{
    public sealed record Result(int[] QueueIds, int PendingClaimed, int StagedResumed);

    private readonly DbContext _db;

    public NativeQcow2SingleDispatcherAdmissionService(DbContext db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    /// <summary>
    /// Shared, read-only route intent discovery for the ONE automated owner.
    /// This is not authorization to run native work. The committed route
    /// and queued target are immutable; guest family must still come from
    /// independent VMware Guest Operations attestation.
    /// </summary>
    public sealed record QueuedIntent(
        int QueueId, string Status, bool NativeRequested);

    public sealed record DispatchPlan(
        MigrationSelection? Selection,
        IReadOnlyList<QueuedIntent> Candidates, int WaitingOtherSelections = 0,
        int[]? DeferredQueueIds = null)
    {
        public bool HasWork => Candidates.Count != 0;
        public bool HasNativeCandidates => Candidates.Any(x => x.NativeRequested);
        public int[] LegacyQueueIds => Candidates
            .Where(x => !x.NativeRequested).Select(x => x.QueueId).ToArray();
        public int[] NativeQueueIds => Candidates
            .Where(x => x.NativeRequested).Select(x => x.QueueId).ToArray();
    }

    public async Task<DispatchPlan> PlanPendingBatchAsync(CancellationToken ct, int[]? onlyIds = null,
        bool allowMixedNativeSelections = false)
    {
        // Read only; ClaimLegacyBatchAsync performs the final serializable
        // compare-and-swap once this owner has the durable database lease.
        var rows = await MigrationQueuePlayback.Included(_db.Set<MigrationQueueItem>().AsNoTracking())
            .Where(x => onlyIds == null || onlyIds.Contains(x.Id))
            .Where(x => x.Status == "AutomationPending" ||
                x.Status == "AutomationStaged")
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Take(256)
            .ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count == 0)
            return new DispatchPlan(null, Array.Empty<QueuedIntent>());

        // Legacy staging still requires one exact selection; native workers
        // resolve their own pinned source/target and can share a cluster's
        // single slot pool. Historical unpinned work remains isolated.
        var selectionId = rows[0].MigrationSelectionIdAtQueue;
        var selection = selectionId.HasValue
            ? await _db.Set<MigrationSelection>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == selectionId.Value, ct)
                .ConfigureAwait(false)
            : await _db.Set<MigrationSelection>().AsNoTracking()
                .OrderBy(x => x.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (selection is null)
            throw new InvalidOperationException(
                "The queued migration settings are missing; requeue after review.");

        var settingsById = new Dictionary<int, MigrationSelection> { [selection.Id] = selection };
        if (allowMixedNativeSelections && selectionId.HasValue &&
            rows.Any(x => x.MigrationSelectionIdAtQueue == selectionId &&
                (x.NativeQcow2SelectedAtQueue || x.NativeQcow2Override == true)))
        {
            var clusterSettings = await _db.Set<MigrationSelection>().AsNoTracking()
                .Where(x => x.ClusterId == selection.ClusterId).ToListAsync(ct).ConfigureAwait(false);
            settingsById = clusterSettings.ToDictionary(x => x.Id);
        }
        var requestedIds = rows.Select(x => x.Id).ToArray();
        rows = rows.Where(x => x.MigrationSelectionIdAtQueue == selectionId ||
            (allowMixedNativeSelections && selectionId.HasValue &&
             x.MigrationSelectionIdAtQueue is int pinnedId && settingsById.ContainsKey(pinnedId) &&
             x.ClusterIdAtQueue == selection.ClusterId &&
             (x.NativeQcow2SelectedAtQueue || x.NativeQcow2Override == true))).ToList();
        var deferred = requestedIds.Except(rows.Select(x => x.Id)).ToArray();
        int waitingOtherSelections = deferred.Length;

        foreach (var row in rows)
        {
            BareProx.Services.Migration.Planning.Policies.MigrationQueuedFormat.Resolve(
                row.OutputDiskModeAtQueue, row.NativeQcow2SelectedAtQueue, row.OsType == "l26");
            var target = row.MigrationSelectionIdAtQueue is int id ? settingsById[id] : selection;
            BareProx.Services.Migration.Planning.Templates.MigrationTemplateQueueBinding.ValidatePersisted(row, target);
        }

        var intents = rows.Select(x => new QueuedIntent(
            x.Id, x.Status,
            // An explicit opt-in must never silently fall back to
            // Windows legacy even when a stale queue snapshot says false.
            x.NativeQcow2SelectedAtQueue || x.NativeQcow2Override == true))
            .ToArray();
        // Native selected rows must use the exact original saved selection,
        // never a staged legacy row or an invalid inherited fallback.
        // The shared dispatcher uses the saved per-VM route, immutable
        // ownership and source guards. Removed cluster feature flags do not
        // authorize or disable a selected disk method.
        if (intents.Any(x => x.NativeRequested))
        {
            if (intents.Any(x => x.NativeRequested &&
                    x.Status != "AutomationPending"))
                throw new InvalidOperationException(
                    "Native migration requires untouched pending native jobs.");

            // Whole-batch collision screening MUST precede the first VM's
            // Guest Operations preparation. An eventual per-VM serializable
            // reservation repeats the proof, but discovering a later
            // duplicate only after an earlier source is shut down is too late.
            var nativeRows = rows.Where(x =>
                x.NativeQcow2SelectedAtQueue ||
                x.NativeQcow2Override == true).ToArray();
            if (nativeRows.Any(x => x.VmId is not >= 100 ||
                    string.IsNullOrWhiteSpace(x.Uuid) ||
                    string.IsNullOrWhiteSpace(x.VmxPath)))
                throw new InvalidOperationException(
                    "The native batch contains an invalid frozen VMware source or destination VMID.");
            var nativeIds = nativeRows.Select(x => x.Id).ToArray();
            var nativeVmids = nativeRows.Select(x => x.VmId).ToArray();
            if (nativeVmids.Distinct().Count() != nativeVmids.Length)
                throw new InvalidOperationException(
                    "Multiple native queue items would write the same Proxmox VMID.");
            // Failed/canceled attempts with immutable native route/clone
            // receipts can still own their source and VMID. Fence them
            // before GuestPrep or shutdown of a subsequent queued VM.
            var conflictingQueueRows = BareProx.Services.Migration.Recovery
                .MigrationRecoveryEvidence.QueueRowsHoldingSourceOrTarget(_db);
            var competingSources = await conflictingQueueRows
                .Select(x => new { x.Id, x.Uuid, x.VmxPath })
                .ToListAsync(ct).ConfigureAwait(false);
            NativeQcow2SourceCollisionGuard.AssertUncontested(
                nativeRows.Select(x =>
                    new NativeQcow2SourceCollisionGuard.Identity(
                        x.Id, x.Uuid, x.VmxPath)).ToArray(),
                competingSources.Select(x =>
                    new NativeQcow2SourceCollisionGuard.Identity(
                        x.Id, x.Uuid, x.VmxPath)).ToArray());
            var duplicateTarget = await conflictingQueueRows
                .AnyAsync(x => !nativeIds.Contains(x.Id) &&
                    nativeVmids.Contains(x.VmId), ct).ConfigureAwait(false);
            if (duplicateTarget)
                throw new InvalidOperationException(
                    "An unfinished native or legacy queue item already owns a Proxmox VMID in the planned native batch.");
        }

        return new DispatchPlan(selection, intents, waitingOtherSelections, deferred);
    }

    public async Task<Result> ClaimLegacyBatchAsync(
        MigrationSelection settings, CancellationToken ct, int[]? onlyIds = null,
        Guid? expectedLeaseToken = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await using var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct)
            .ConfigureAwait(false);

        if (expectedLeaseToken.HasValue)
        {
            var stopTag = MigrationDistributedStopWatcher.LeaseTag(expectedLeaseToken.Value);
            if (!await _db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(x => x.Id == 1 &&
                    x.Token == expectedLeaseToken.Value && x.Mode == "LegacyWindows" &&
                    !_db.Set<MigrationQueueLog>().Any(l => l.Step == MigrationDistributedStopWatcher.RequestStep && l.DataJson == stopTag), ct))
                throw new InvalidOperationException("Original legacy queue owner was lost or stopped before admission.");
        }
        var items = await MigrationQueuePlayback.Included(_db.Set<MigrationQueueItem>().AsNoTracking())
            .Where(x => onlyIds == null || onlyIds.Contains(x.Id))
            .Where(x => x.Status == "AutomationPending" ||
                x.Status == "AutomationStaged")
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        foreach (var item in items)
            BareProx.Services.Migration.Planning.Policies.MigrationQueuedFormat.Resolve(
                item.OutputDiskModeAtQueue, item.NativeQcow2SelectedAtQueue, item.OsType == "l26");

        foreach (var item in items)
            BareProx.Services.Migration.Planning.Templates.MigrationTemplateQueueBinding.ValidatePersisted(item, settings);

        var error = NativeQcow2LegacyOnlyAdmissionGuard.RejectNativeRequests(items);
        if (error is not null)
            throw new InvalidOperationException(error);

        // Protect the VMware SOURCE identity as well as the Proxmox
        // destination. Distinct VMIDs alone do not make two attempts
        // against the same VMware guest independent.
        var conflictingQueueRows = BareProx.Services.Migration.Recovery
            .MigrationRecoveryEvidence.QueueRowsHoldingSourceOrTarget(_db);
        var liveSources = await conflictingQueueRows
            .Select(x => new { x.Id, x.Uuid, x.VmxPath })
            .ToListAsync(ct).ConfigureAwait(false);
        NativeQcow2SourceCollisionGuard.AssertUncontested(
            items.Select(x => new NativeQcow2SourceCollisionGuard.Identity(
                x.Id, x.Uuid, x.VmxPath)).ToArray(),
            liveSources.Select(x => new NativeQcow2SourceCollisionGuard.Identity(
                x.Id, x.Uuid, x.VmxPath)).ToArray());

        // The legacy importer creates/configures a Proxmox VM by its VMID.
        // Two queued items (native OR legacy) must never be allowed to
        // concurrently target the same VMID. Check all live statuses, not
        // only the subset that this admission call will stage.
        var ids = items.Select(x => x.Id).ToArray();
        var targetIds = items.Select(x => x.VmId).ToArray();
        if (targetIds.Distinct().Count() != targetIds.Length)
            throw new InvalidOperationException(
                "Multiple automated queue items target the same Proxmox VMID.");
        if (targetIds.Length != 0)
        {
            var competing = await conflictingQueueRows
                .AnyAsync(x => !ids.Contains(x.Id) &&
                    targetIds.Contains(x.VmId), ct).ConfigureAwait(false);
            if (competing)
                throw new InvalidOperationException(
                    "Another live migration queue item targets a VMID in the automated batch.");
        }

        int pending = 0, staged = 0;
        foreach (var item in items)
        {
            if (item.VmId is not >= 100 ||
                string.IsNullOrWhiteSpace(item.Uuid) ||
                string.IsNullOrWhiteSpace(item.VmxPath))
                throw new InvalidOperationException(
                    "Automated queue item is missing a pinned VMID/VMware source identity.");

            // New automated queue entries save their destination selection
            // at admission time. Refuse a changed cluster/host/datastore/
            // ONTAP volume rather than silently redirecting the legacy
            // Windows cutover. Old entries lack the snapshot and retain
            // the original legacy compatibility behavior.
            bool anySnapshot = item.MigrationSelectionIdAtQueue.HasValue ||
                item.ClusterIdAtQueue.HasValue ||
                item.ProxmoxHostIdAtQueue.HasValue ||
                item.StorageIdentifierAtQueue is not null ||
                item.SelectedNetappVolumeIdAtQueue.HasValue;
            if (anySnapshot &&
                (item.MigrationSelectionIdAtQueue != settings.Id ||
                 item.ClusterIdAtQueue != settings.ClusterId ||
                 item.ProxmoxHostIdAtQueue != settings.ProxmoxHostId ||
                 item.StorageIdentifierAtQueue != settings.StorageIdentifier ||
                 item.SelectedNetappVolumeIdAtQueue != settings.SelectedNetappVolumeId))
                throw new InvalidOperationException(
                    "Automated VMID " + item.VmId +
                    " targets a different saved Proxmox/ONTAP selection. Remove and requeue before starting.");

            if (item.Status == "AutomationPending")
            {
                int changed = await _db.Set<MigrationQueueItem>().Where(x =>
                        x.Id == item.Id && x.Status == "AutomationPending" &&
                        x.VmId == item.VmId && x.Uuid == item.Uuid &&
                        x.VmxPath == item.VmxPath &&
                        x.DisksJson == item.DisksJson &&
                        x.NicsJson == item.NicsJson &&
                        x.MigrationSelectionIdAtQueue == item.MigrationSelectionIdAtQueue &&
                        x.ClusterIdAtQueue == item.ClusterIdAtQueue &&
                        x.ProxmoxHostIdAtQueue == item.ProxmoxHostIdAtQueue &&
                        x.StorageIdentifierAtQueue == item.StorageIdentifierAtQueue &&
                        x.SelectedNetappVolumeIdAtQueue == item.SelectedNetappVolumeIdAtQueue &&
                        x.TemplateIdAtQueue == item.TemplateIdAtQueue &&
                        x.TemplateVersionAtQueue == item.TemplateVersionAtQueue &&
                        x.TemplatePlanJsonAtQueue == item.TemplatePlanJsonAtQueue &&
                        x.OutputDiskModeAtQueue == item.OutputDiskModeAtQueue &&
                        !x.NativeQcow2SelectedAtQueue &&
                        x.NativeQcow2Override != true)
                    .ExecuteUpdateAsync(u => u.SetProperty(
                        q => q.Status, "AutomationStaging"), ct)
                    .ConfigureAwait(false);
                if (changed != 1)
                    throw new InvalidOperationException(
                        "Automated queue ownership changed during exclusive legacy admission.");
                pending++;
            }
            else
            {
                // Existing staged migrations do not re-run guest upload.
                // They still enter the existing per-VM ONTAP safety snapshot
                // and cutover pipeline; recovery semantics are unchanged.
                staged++;
            }
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = item.Id,
                ServerName = item.Name,
                Utc = DateTime.UtcNow,
                Step = "MigrationSlot",
                Level = "Info",
                // Admission is not execution: the VM still has to acquire
                // one of the operator's full-lifetime migration permits.
                Message = "Waiting for a slot to start"
            });
        }

        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new Result(items.Select(x => x.Id).ToArray(), pending, staged);
    }
}
