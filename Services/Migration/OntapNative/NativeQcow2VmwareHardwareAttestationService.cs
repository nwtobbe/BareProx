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
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Read-only, independently observed vCenter hardware admission evidence.
/// The exact VM BIOS UUID and POWERED_ON state, virtual NIC MAC identities
/// and active VMDK backing *filenames* are compared against the frozen
/// queue/VMX expectations BEFORE a native route can be reserved.
///
/// This is NOT a replacement for VMware VMX source-path, VMDK descriptor,
/// CID/parent/delta chain or ONTAP volume validation in native cutover.
/// No guest process, snapshot, storage write or VMware hardware change.
/// </summary>
public sealed class NativeQcow2VmwareHardwareAttestationService
{
    public sealed record Evidence(
        int QueueId,
        string VcenterVmId,
        string SourceBiosUuid,
        string[] SourceMacs,
        string[] ActiveBackingFilenames,
        DateTimeOffset VerifiedAtUtc);

    private readonly DbContext _db;

    public NativeQcow2VmwareHardwareAttestationService(MigrationStoreDbContext store)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
    }

    public async Task<Evidence> VerifyAsync(
        int queueId, HttpClient vcenter, string exactVmId,
        string expectedBiosUuid, IReadOnlyList<string> expectedSourceMacs,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(vcenter);
        ArgumentNullException.ThrowIfNull(expectedSourceMacs);
        if (queueId <= 0 || string.IsNullOrWhiteSpace(exactVmId) ||
            exactVmId.Length > 128 ||
            exactVmId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new InvalidDataException("Hardware evidence needs exact queued vCenter VM identity.");
        var endpoint = vcenter.BaseAddress;
        if (endpoint is null || endpoint.Scheme != Uri.UriSchemeHttps ||
            endpoint.AbsolutePath != "/" || !string.IsNullOrEmpty(endpoint.UserInfo) ||
            endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
            !vcenter.DefaultRequestHeaders.Contains("vmware-api-session-id"))
            throw new InvalidOperationException("Hardware evidence requires authenticated vCenter HTTPS.");
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var bios = NativeVmwarePowerGuard.NormalizeBiosUuid(expectedBiosUuid);
        if (NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid) != bios ||
            queue.Status != "AutomationPending")
            throw new InvalidDataException("Queued VMware BIOS UUID or exclusive admission status changed.");

        var vm = "/api/vcenter/vm/" + Uri.EscapeDataString(exactVmId);
        await RequirePoweredOnAsync(vcenter, vm, bios, ct).ConfigureAwait(false);

        if (expectedSourceMacs.Count is < 1 or > 32)
            throw new InvalidDataException("VMware source network inventory must contain 1-32 adapters.");
        var expectedMacs = expectedSourceMacs.Select(CanonicalMac)
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if (expectedMacs.Distinct(StringComparer.Ordinal).Count() != expectedMacs.Length)
            throw new InvalidDataException("Duplicate expected source VMware MAC address.");

        var nicIds = await ListDeviceIdsAsync(vcenter,
            vm + "/hardware/ethernet", "nic", 32, ct).ConfigureAwait(false);
        if (nicIds.Length != expectedMacs.Length)
            throw new InvalidDataException("Current vCenter NIC count differs from verified VMX network plan.");
        var liveMacs = new List<string>(nicIds.Length);
        foreach (var nic in nicIds)
        {
            using var info = await ReadJsonAsync(vcenter,
                vm + "/hardware/ethernet/" + Uri.EscapeDataString(nic), ct)
                .ConfigureAwait(false);
            var mac = RequiredString(info.RootElement, "mac_address");
            liveMacs.Add(CanonicalMac(mac));
        }
        var sortedLiveMacs = liveMacs.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if (sortedLiveMacs.Distinct(StringComparer.Ordinal).Count() != sortedLiveMacs.Length ||
            !sortedLiveMacs.SequenceEqual(expectedMacs, StringComparer.Ordinal))
            throw new InvalidDataException(
                "vCenter live virtual NIC MACs do not match pinned VMware VMX source NICs.");

        if (string.IsNullOrWhiteSpace(queue.DisksJson))
            throw new InvalidDataException("Queued VMDK disk inventory is missing.");
        using var disks = JsonDocument.Parse(queue.DisksJson);
        if (disks.RootElement.ValueKind != JsonValueKind.Array ||
            disks.RootElement.GetArrayLength() is < 1 or > 256)
            throw new InvalidDataException("Queued source disks are malformed.");
        var expectedBackings = new List<string>();
        foreach (var disk in disks.RootElement.EnumerateArray())
        {
            if (disk.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Queued disk object is malformed.");
            string? source = null;
            foreach (var prop in disk.EnumerateObject())
            {
                if (!prop.Name.Equals("Source", StringComparison.OrdinalIgnoreCase)) continue;
                if (source is not null || prop.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Ambiguous queued VMDK source property.");
                source = prop.Value.GetString();
            }
            expectedBackings.Add(BackingFilename(source));
        }
        var expectedNames = expectedBackings.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if (expectedNames.Distinct(StringComparer.Ordinal).Count() != expectedNames.Length)
            throw new InvalidDataException("Two queued VMDKs share an ambiguous descriptor name.");

        var diskIds = await ListDeviceIdsAsync(vcenter,
            vm + "/hardware/disk", "disk", 256, ct).ConfigureAwait(false);
        if (diskIds.Length != expectedNames.Length)
            throw new InvalidDataException("Current vCenter disk count differs from queued source disks.");
        var observedNames = new List<string>(diskIds.Length);
        foreach (var disk in diskIds)
        {
            using var info = await ReadJsonAsync(vcenter,
                vm + "/hardware/disk/" + Uri.EscapeDataString(disk), ct)
                .ConfigureAwait(false);
            var details = info.RootElement;
            if (details.ValueKind != JsonValueKind.Object ||
                !details.TryGetProperty("backing", out var backing) ||
                backing.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("VMware disk backing could not be read.");
            // vCenter commonly uses '[datastore] directory/VM-000001.vmdk';
            // BareProx's VMX scanner supplies the absolute NFS filename.
            // Filename parity is a secondary cross-check; exact paths and
            // parents remain validated separately at native cutover.
            observedNames.Add(BackingFilename(RequiredString(backing, "vmdk_file")));
        }
        var sortedObserved = observedNames.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if (sortedObserved.Distinct(StringComparer.Ordinal).Count() != sortedObserved.Length ||
            !sortedObserved.SequenceEqual(expectedNames, StringComparer.Ordinal))
            throw new InvalidDataException(
                "Live vCenter disk backing names disagree with queued VMware VMDK source descriptors.");

        await RequirePoweredOnAsync(vcenter, vm, bios, ct).ConfigureAwait(false);
        return new Evidence(queueId, exactVmId, bios,
            sortedLiveMacs, sortedObserved, DateTimeOffset.UtcNow);
    }

    private static async Task<string[]> ListDeviceIdsAsync(
        HttpClient client, string path, string property, int limit, CancellationToken ct)
    {
        using var json = await ReadJsonAsync(client, path, ct).ConfigureAwait(false);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Array ||
            root.GetArrayLength() is < 1 || root.GetArrayLength() > limit)
            throw new InvalidDataException("VMware hardware inventory is empty or exceeds expected limits.");
        var result = new List<string>();
        foreach (var row in root.EnumerateArray())
        {
            var id = RequiredString(row, property);
            if (id.Length > 128 || id.Any(ch =>
                    !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')))
                throw new InvalidDataException("VMware hardware device ID is invalid.");
            result.Add(id);
        }
        if (result.Distinct(StringComparer.Ordinal).Count() != result.Count)
            throw new InvalidDataException("Duplicate vCenter hardware identifier.");
        return result.ToArray();
    }

    private static async Task RequirePoweredOnAsync(
        HttpClient client, string path, string expectedBios, CancellationToken ct)
    {
        using var json = await ReadJsonAsync(client, path, ct).ConfigureAwait(false);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("identity", out var identity) ||
            identity.ValueKind != JsonValueKind.Object ||
            !identity.TryGetProperty("bios_uuid", out var uuid) ||
            uuid.ValueKind != JsonValueKind.String ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(uuid.GetString()) != expectedBios ||
            RequiredString(root, "power_state") != "POWERED_ON")
            throw new InvalidDataException("Exact vCenter VMware source is not POWERED_ON or its BIOS UUID changed.");
    }

    private static async Task<JsonDocument> ReadJsonAsync(
        HttpClient client, string path, CancellationToken ct)
    {
        using var result = await client.GetAsync(path, ct).ConfigureAwait(false);
        result.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await result.Content.ReadAsStringAsync(ct)
            .ConfigureAwait(false));
    }

    private static string RequiredString(JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidDataException("vCenter hardware property " + property + " is missing.");
        return value.GetString()!;
    }

    private static string CanonicalMac(string? source)
    {
        var hex = new string((source ?? "").Where(Uri.IsHexDigit).ToArray());
        if (hex.Length != 12 ||
            (source ?? "").Any(c => !Uri.IsHexDigit(c) && c is not (':' or '-' or ' ')))
            throw new InvalidDataException("VMware hardware MAC address is invalid.");
        hex = hex.ToLowerInvariant();
        return string.Join(":", Enumerable.Range(0, 6)
            .Select(i => hex.Substring(i * 2, 2)));
    }

    private static string BackingFilename(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("Empty VMware disk backing path.");
        var normalized = path.Trim().Replace('\\', '/');
        var last = normalized[(normalized.LastIndexOf('/') + 1)..];
        if (!last.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase) ||
            last.Length is < 6 or > 255)
            throw new InvalidDataException("VMware hardware backing does not specify a valid VMDK descriptor.");
        return last;
    }
}
