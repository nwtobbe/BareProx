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
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services;
using BareProx.Services.Proxmox.Migration;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Read-only source and target preflight to be invoked repeatedly by the
/// FUTURE exclusive native dispatcher: after queue claim, after guest
/// preparation, and immediately before requesting guest shutdown.
///
/// It does not change VMware, Proxmox, ONTAP or queue statuses. VMX-level
/// inspection is not a substitute for the complete powered-off VMDK
/// chain/CID and ONTAP snapshot verification performed during cutover.
/// </summary>
public sealed class NativeQcow2ExclusivePreShutdownGuard
{
    public sealed record Evidence(
        int QueueId, Guid AttemptId, int ProxmoxVmId,
        string VcenterVmId, string SourceBiosUuid,
        string ProxmoxNode, string QueueSha256,
        int MigrationSelectionId, int ClusterId, int ProxmoxHostId,
        string StorageIdentifier, int? SelectedNetappVolumeId,
        string[] SourceMacAddresses, string[] DestinationMacAddresses,
        int ActiveVmxDiskCount, DateTimeOffset ObservedAtUtc);

    private readonly DbContext _db;
    private readonly ApplicationDbContext _infrastructure;
    private readonly IProxmoxFileScanner _scanner;
    private readonly IProxmoxMigration _proxmox;
    private readonly NativeQcow2ExclusiveQueueReservationService _reservation;

    public NativeQcow2ExclusivePreShutdownGuard(
        MigrationStoreDbContext migrationStore, ApplicationDbContext infrastructure,
        IProxmoxFileScanner scanner,
        IProxmoxMigration proxmox,
        NativeQcow2ExclusiveQueueReservationService reservation)
    {
        _db = (migrationStore ?? throw new ArgumentNullException(nameof(migrationStore))).Db;
        _infrastructure = infrastructure ?? throw new ArgumentNullException(nameof(infrastructure));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _proxmox = proxmox ?? throw new ArgumentNullException(nameof(proxmox));
        _reservation = reservation ?? throw new ArgumentNullException(nameof(reservation));
    }

    public async Task<Evidence> AssertSafeAsync(
        int queueId, Guid attemptId,
        NativeQcow2RouteSelectionPolicy.PlannedRoute expectedRoute,
        HttpClient authenticatedVcenter,
        string exactVcenterVmId, string expectedBiosUuid,
        IReadOnlyList<string> independentlyVerifiedSourceMacs,
        IReadOnlyList<NativeQcow2GuestNetworkVerifier.ExpectedAdapter> expectedTargetNics,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authenticatedVcenter);
        ArgumentNullException.ThrowIfNull(independentlyVerifiedSourceMacs);
        ArgumentNullException.ThrowIfNull(expectedTargetNics);
        if (expectedRoute is not (
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows or
                NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux))
            throw new InvalidOperationException("Only exclusively routed native guests can use this guard.");
        var session = authenticatedVcenter.BaseAddress;
        if (session is null || session.Scheme != Uri.UriSchemeHttps ||
            session.AbsolutePath != "/" || !string.IsNullOrEmpty(session.UserInfo) ||
            session.Query.Length != 0 || session.Fragment.Length != 0 ||
            !authenticatedVcenter.DefaultRequestHeaders.Contains("vmware-api-session-id"))
            throw new InvalidOperationException("Preflight requires an authenticated HTTPS vCenter session.");
        if (string.IsNullOrWhiteSpace(exactVcenterVmId) ||
            exactVcenterVmId.Length > 128 ||
            exactVcenterVmId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new InvalidDataException("An exact vCenter VM identifier is required.");

        var claim = await _reservation.RequireReservationAsync(
            queueId, attemptId, expectedRoute, ct).ConfigureAwait(false);
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var expectedUuid = NativeVmwarePowerGuard.NormalizeBiosUuid(expectedBiosUuid);
        if (queue.VmId != claim.Vmid || queue.VmId is not >= 100 ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid) != expectedUuid ||
            string.IsNullOrWhiteSpace(queue.VmxPath) ||
            string.IsNullOrWhiteSpace(queue.Name))
            throw new InvalidDataException("Native pre-shutdown queue identity changed.");

        var targetMacs = NativeQcow2LinuxAutomationHandoffService
            .RequireMatchingNics(queue.NicsJson, expectedTargetNics);
        // Native target identity was frozen at queue admission. Selecting
        // the first configured cluster is not authoritative if BareProx has
        // multiple migration settings rows.
        if (queue.MigrationSelectionIdAtQueue is not > 0)
            throw new InvalidOperationException(
                "Native queue lacks its original selected migration-settings ID.");
        var selection = await _db.Set<MigrationSelection>().AsNoTracking()
            .SingleOrDefaultAsync(x =>
                x.Id == queue.MigrationSelectionIdAtQueue.Value, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "Native queue's saved migration-settings record no longer exists.");
        if (queue.MigrationSelectionIdAtQueue != selection.Id ||
            queue.ClusterIdAtQueue != selection.ClusterId ||
            queue.ProxmoxHostIdAtQueue != selection.ProxmoxHostId ||
            queue.StorageIdentifierAtQueue != selection.StorageIdentifier ||
            queue.SelectedNetappVolumeIdAtQueue != selection.SelectedNetappVolumeId)
            throw new InvalidOperationException(
                "Native queue target cluster/host/datastore/ONTAP selection differs from original queued plan.");

        var targetHost = await _infrastructure.ProxmoxHosts.AsNoTracking()
            .SingleAsync(x => x.Id == selection.ProxmoxHostId && x.ClusterId == selection.ClusterId, ct)
            .ConfigureAwait(false);
        var node = string.IsNullOrWhiteSpace(targetHost.Hostname)
            ? targetHost.HostAddress : targetHost.Hostname;
        if (string.IsNullOrWhiteSpace(node) ||
            !await _proxmox.IsVmidAvailableAsync(
                node, queue.VmId.Value, ct, selection.ClusterId).ConfigureAwait(false))
            throw new InvalidOperationException("Destination Proxmox VMID is not available.");

        var scan = await _scanner.ScanExactVmxAsync(selection.ClusterId, selection.ProxmoxHostId,
            selection.StorageIdentifier ?? "", queue.VmxPath, ct).ConfigureAwait(false);
        var sources = scan.Where(x =>
            string.Equals(x.VmxPath, queue.VmxPath, StringComparison.Ordinal) &&
            x.UuidBios is not null &&
            NativeVmwarePowerGuard.NormalizeBiosUuid(x.UuidBios) == expectedUuid)
            .Take(2).ToArray();
        if (sources.Length != 1)
            throw new InvalidDataException(
                "Pre-shutdown VMX check: expected exactly one matching VMX path and BIOS UUID; observed " +
                sources.Length + ". Source VM identity or backing may have changed.");
        if (!sources[0].SnapshotCheckPassed || sources[0].HasVmwareSnapshots)
            throw new InvalidDataException(
                "Pre-shutdown VMX check: source snapshot inventory is unknown " +
                "or VMware snapshot/delta disks exist. Consolidate in VMware " +
                "before migrating; GuestPrep/shutdown is blocked.");
        // queue.Name is the requested Proxmox destination display name.
        // Source identity is the unique VMX path + normalized BIOS UUID
        // matched above, then the authenticated vCenter ID below. Renaming
        // the destination must not require renaming the VMware source.

        var source = sources[0];
        if (source.Nics is null || source.Nics.Count != independentlyVerifiedSourceMacs.Count ||
            source.Nics.Count != expectedTargetNics.Count)
            throw new InvalidDataException("Source and destination network interface counts differ.");

        var sourceMacs = new List<string>();
        var uniqueSource = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < source.Nics.Count; i++)
        {
            var fromVmx = CanonicalMac(source.Nics[i].Mac);
            var attested = CanonicalMac(independentlyVerifiedSourceMacs[i]);
            if (fromVmx != attested || !uniqueSource.Add(fromVmx))
                throw new InvalidDataException(
                    "VMware source NIC mapping was reordered or its MAC identity changed.");
            sourceMacs.Add(fromVmx);
        }
        if (source.Disks is null || source.Disks.Count is < 1 or > 256)
            throw new InvalidDataException("VMware VMX has no verifiable active disks.");
        // A matching disk COUNT is not enough. A different VMDK backing
        // or snapshot child with the same cardinality is a different
        // source VM state and must not survive pre-shutdown approval.
        using (var queuedDisks = JsonDocument.Parse(queue.DisksJson))
        {
            if (queuedDisks.RootElement.ValueKind != JsonValueKind.Array ||
                queuedDisks.RootElement.GetArrayLength() != source.Disks.Count)
                throw new InvalidDataException(
                    "Queued disk count differs from currently scanned VMware VMX.");
            var planned = new List<string>();
            foreach (var disk in queuedDisks.RootElement.EnumerateArray())
            {
                if (disk.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Malformed queued VMDK identity.");
                string? path = null;
                foreach (var property in disk.EnumerateObject())
                {
                    if (!property.Name.Equals("Source", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (path is not null ||
                        property.Value.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("Ambiguous queued VMDK backing path.");
                    path = property.Value.GetString();
                }
                if (string.IsNullOrWhiteSpace(path))
                    throw new InvalidDataException("Queued VMDK backing path missing.");
                planned.Add(path);
            }
            var observedDisks = source.Disks
                .Select(d => d.Source ??
                    throw new InvalidDataException("Observed VMDK backing path missing."))
                .ToArray();
            if (observedDisks.Any(string.IsNullOrWhiteSpace) ||
                planned.Distinct(StringComparer.Ordinal).Count() != planned.Count ||
                observedDisks.Distinct(StringComparer.Ordinal).Count() != observedDisks.Length)
                throw new InvalidDataException(
                    "Active VMware VMDK backing inventory is invalid or contains duplicate disk paths.");

            // No VMware safety-snapshot exception: any VMX backing change
            // means the original queued disk identities are no longer valid.
            if (!planned.OrderBy(x => x, StringComparer.Ordinal)
                    .SequenceEqual(observedDisks.OrderBy(x => x, StringComparer.Ordinal),
                        StringComparer.Ordinal))
                throw new InvalidDataException(
                    "Active VMware VMDK backing changed since queue admission. " +
                    "Snapshot-free migration requires an unchanged source.");
        }

        using var response = await authenticatedVcenter.GetAsync(
            "/api/vcenter/vm/" + Uri.EscapeDataString(exactVcenterVmId), ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("identity", out var identity) ||
            identity.ValueKind != JsonValueKind.Object ||
            !identity.TryGetProperty("bios_uuid", out var uuid) ||
            uuid.ValueKind != JsonValueKind.String ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(uuid.GetString()) != expectedUuid ||
            !root.TryGetProperty("power_state", out var power) ||
            power.ValueKind != JsonValueKind.String ||
            power.GetString() != "POWERED_ON")
            throw new InvalidOperationException(
                "Exact VMware source identity is missing or the VM is not POWERED_ON.");

        return new Evidence(queueId, attemptId, queue.VmId.Value,
            exactVcenterVmId, expectedUuid, node, claim.QueueSha256,
            selection.Id, selection.ClusterId, selection.ProxmoxHostId,
            selection.StorageIdentifier ?? "", selection.SelectedNetappVolumeId,
            sourceMacs.ToArray(), targetMacs, source.Disks.Count,
            DateTimeOffset.UtcNow);
    }

    private static string CanonicalMac(string? text)
    {
        var hex = (text ?? "").Trim()
            .Replace(":", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .ToLowerInvariant();
        if (hex.Length != 12 || !hex.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid VMware source MAC.");
        return string.Join(":", Enumerable.Range(0, 6)
            .Select(i => hex.Substring(i * 2, 2)));
    }
}
