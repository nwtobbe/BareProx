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

// BareProx — consolidated QCOW2 queued-workflow preparation and evidence.
// Namespaces and original declarations are preserved; no queue execution changes.


// ===== NativeQcow2QueuedSourceEvidenceService.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Queue
{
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
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// Read-only, queue-bound source evidence for the future ONE native
/// dispatcher. The VMX scanner and the independently authenticated vCenter
/// inventory must both identify the same powered-on source before GuestPrep,
/// migration may be considered. VMware snapshot/delta-bearing sources are
/// rejected before any GuestPrep, snapshot or shutdown; ONTAP recovery
/// snapshots remain independent and are retained.
/// </summary>
public sealed class NativeQcow2QueuedSourceEvidenceService
{
    public sealed record Evidence(
        int QueueId, int Vmid, int MigrationSelectionId,
        string ExactVcenterVmId, string BiosUuid, string VmxPath,
        string[] SourceMacsInVmxOrder,
        NativeQcow2GuestNetworkVerifier.ExpectedAdapter[] DestinationNicsInVmxOrder,
        VmxNicDto[] SourceVmxNicsInOrder,
        string[] ActiveVmdkPaths,
        bool SourceHasVmwareSnapshots,
        DateTimeOffset ObservedAtUtc,
        // Scanner/VMX candidate only. ALWAYS confirm using a live
        // independent VMware Guest Operations OS process before reservation.
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily CandidateFamily);

    private const string NicCountMismatch = "Queued destination NIC count does not match original VMware NIC count.";
    private const string DiskCountMismatch = "Queued destination disk count differs from verified VMware VMX.";
    private const string DiskBackingMismatch = "The VMware VMX active disk backing list changed since this VM was queued.";

    private readonly DbContext _db;
    private readonly IProxmoxFileScanner _scanner;
    private readonly NativeQcow2AuthenticatedVcenterSessionFactory _sessions;
    private readonly MigrationDatastoreInventoryService _inventory;

    public NativeQcow2QueuedSourceEvidenceService(
        MigrationStoreDbContext store, IProxmoxFileScanner scanner,
        NativeQcow2AuthenticatedVcenterSessionFactory sessions, MigrationDatastoreInventoryService inventory)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _inventory = inventory;
    }

    // Only expose reviewed diagnostics from our exact hardware comparisons.
    internal static string? DescribeHardwareChange(Exception error, bool canRequeue = false)
    {
        if (error is not InvalidDataException)
            return null;

        var detail = error.Message switch
        {
            NicCountMismatch => "The network adapter count differs from the saved queue entry.",
            DiskCountMismatch => "The disk count differs from the saved queue entry.",
            DiskBackingMismatch => "The attached VMDK list differs from the saved queue entry.",
            _ => null
        };
        if (detail is null)
            return null;

        var message = "VMware hardware changed since this VM was queued. " + detail;
        if (canRequeue)
            message += " Refresh Source Virtual Machines, review the hardware mappings, and requeue this VM.";
        return message;
    }

    internal async Task<NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily?> ReadInventoryReadinessAsync(
        MigrationQueueItem queued, CancellationToken ct)
    {
        var source = await _inventory.ReadForPlayAsync(queued, ct).ConfigureAwait(false);
        if (source is null) return null;
        var selected = await MigrationQueuedTargetResolver.ReadAsync(_db, queued, ct).ConfigureAwait(false);
        if (selected.Id != queued.MigrationSelectionIdAtQueue ||
            selected.SelectedNetappVolumeId is not > 0 ||
            selected.SelectedNetappVolumeId != queued.SelectedNetappVolumeIdAtQueue ||
            string.IsNullOrWhiteSpace(selected.StorageIdentifier))
            throw new InvalidOperationException("The queued native destination or ONTAP volume is not pinned.");
        var details = ValidateSourceMappings(queued, source);
        // An old negative or unknown power/Tools reading can be superseded
        // by the existing exact live check. A positive reading is sufficient
        // for dispatch; the worker independently verifies its live source.
        if (!string.Equals(source.PowerStatus, "POWERED_ON", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(source.VmwareToolsStatus, "Running", StringComparison.OrdinalIgnoreCase))
            return null;
        return details.Family;
    }

    public Task<Evidence> ObserveAsync(int queueId, CancellationToken ct) =>
        ObserveAsync(queueId, ct, null);

    internal async Task<Evidence> ObserveAsync(int queueId, CancellationToken ct,
        NativeQcow2AuthenticatedVcenterSessionFactory.Session? authenticatedSession)
    {
        var queued = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        if (queued.Id <= 0 ||
            queued.Status != "AutomationPending" ||
            !queued.NativeQcow2SelectedAtQueue ||
            queued.VmId is not >= 100 ||
            queued.MigrationSelectionIdAtQueue is not > 0 ||
            string.IsNullOrWhiteSpace(queued.Name) ||
            string.IsNullOrWhiteSpace(queued.VmxPath))
            throw new InvalidDataException(
                "Read-only native admission requires one untouched, originally selected queue item.");
        var bios = NativeVmwarePowerGuard.NormalizeBiosUuid(queued.Uuid);
        var selected = await MigrationQueuedTargetResolver.ReadAsync(
            _db, queued, ct).ConfigureAwait(false);
        // Native disk mode was selected and frozen when the VM was queued.
        // The retired cluster-level enable switch must not block source
        // evidence; destination and ONTAP identity still must be pinned.
        if (selected.Id != queued.MigrationSelectionIdAtQueue ||
            selected.SelectedNetappVolumeId is not > 0 ||
            selected.SelectedNetappVolumeId != queued.SelectedNetappVolumeIdAtQueue ||
            string.IsNullOrWhiteSpace(selected.StorageIdentifier))
            throw new InvalidOperationException(
                "The queued native destination or ONTAP volume is not pinned.");

        var inventory = await _scanner.ScanExactVmxAsync(
            selected.ClusterId, selected.ProxmoxHostId,
            selected.StorageIdentifier, queued.VmxPath, ct).ConfigureAwait(false);
        var matches = inventory.Where(x =>
                string.Equals(x.VmxPath, queued.VmxPath, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(x.UuidBios) &&
                NativeVmwarePowerGuard.NormalizeBiosUuid(x.UuidBios) == bios)
            .Take(2).ToArray();
        // queued.Name is user-editable and becomes the destination Proxmox
        // VM name. The source must instead match its immutable VMX path and
        // BIOS UUID; changing a display name must not invalidate a source.
        if (matches.Length != 1 || !matches[0].SnapshotCheckPassed)
            throw new InvalidDataException(
                "Queued VMware source path and BIOS UUID cannot be uniquely verified in the selected datastore.");

        var source = matches[0];
        // Fail before reserving the one-way route or touching the guest.
        // The VMX scanner verifies both snapshot inventory and active disk
        // backing; never silently migrate only a base VMDK.
        if (source.HasVmwareSnapshots)
            throw new InvalidOperationException(
                "VMware snapshots/delta disks are not supported for migration. " +
                "Consolidate or remove snapshots in VMware and requeue the VM.");
        var (candidateFamily, sourceMacs, expectedNics, actualPaths) =
            ValidateSourceMappings(queued, source);

        var savedPlan = _db is MigrationDbContext planDb
            ? await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(planDb, queued, ct)
                .ConfigureAwait(false)
            : null;

        // Reuse the workflow's authenticated session when it will immediately
        // operate on this exact resolved VM.
        await using var ownedSession = authenticatedSession is null
            ? await _sessions.OpenAsync(ct).ConfigureAwait(false)
            : null;
        var session = authenticatedSession ?? ownedSession!;
        var exactVm = await session.RequireExactPoweredOnVmAsync(queued, savedPlan, ct)
            .ConfigureAwait(false);
        // Every read-only preflight obtains live Tools state for the exact VM.
        // A reachable vCenter with NOT_RUNNING/NOT_INSTALLED Tools is not
        // sufficient to start any automatic migration.
        await session.RequireRunningToolsAsync(exactVm, ct).ConfigureAwait(false);
        return new Evidence(queued.Id, queued.VmId.Value, selected.Id,
            exactVm, bios, queued.VmxPath!,
            sourceMacs, expectedNics, source.Nics.ToArray(),
            actualPaths, source.HasVmwareSnapshots, DateTimeOffset.UtcNow,
            candidateFamily);
    }

    private static (NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily Family, string[] SourceMacs,
        NativeQcow2GuestNetworkVerifier.ExpectedAdapter[] TargetNics, string[] DiskPaths)
        ValidateSourceMappings(MigrationQueueItem queued, VmxItemDto source)
    {
        var candidateFamily = CandidateFromVmxHint(source.GuestOs);
        if (candidateFamily is not (
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows or
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux))
            throw new NotSupportedException(
                "VMX has no supported Windows Server or Linux family candidate. The dispatcher cannot safely select Guest Operations OS probes.");
        if (source.Nics is null || source.Nics.Count is < 1 or > 32 ||
            source.Disks is null || source.Disks.Count is < 1 or > 256)
            throw new InvalidDataException(
                "Verified native VMware source has an unsupported NIC/disk inventory.");
        var sourceMacs = source.Nics
            .Select(x => CanonicalMac(x.Mac)).ToArray();
        if (sourceMacs.Distinct(StringComparer.Ordinal).Count() != sourceMacs.Length)
            throw new InvalidDataException("VMware VMX contains repeated source MAC addresses.");

        using var nicJson = JsonDocument.Parse(queued.NicsJson);
        if (nicJson.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Queued destination NIC inventory is invalid.");
        if (nicJson.RootElement.GetArrayLength() != sourceMacs.Length)
            throw new InvalidDataException(NicCountMismatch);
        // Validate the SAME normalized target NICs used by the VM writer and
        // preboot reconciliation before any GuestPrep or source shutdown.
        var targetNics = JsonSerializer.Deserialize<List<NativeQcow2ProxmoxVmCreator.Nic>>(
            queued.NicsJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Queued destination NIC inventory is invalid.");
        _ = NativeQcow2ProxmoxVmCreator.BuildNicLines(targetNics);
        var expectedNics = new List<NativeQcow2GuestNetworkVerifier.ExpectedAdapter>();
        foreach (var nic in nicJson.RootElement.EnumerateArray())
        {
            var mac = ReadRequiredString(nic, "Mac");
            expectedNics.Add(new NativeQcow2GuestNetworkVerifier.ExpectedAdapter(
                CanonicalMac(mac), null));
        }
        if (expectedNics.Select(x => x.MacAddress)
                .Distinct(StringComparer.Ordinal).Count() != expectedNics.Count)
            throw new InvalidDataException("Duplicate queued destination NIC MAC identities.");

        var queuedPaths = NativeQcow2QueuedDiskSourceParser.Parse(
            queued.DisksJson);
        if (queuedPaths.Length != source.Disks.Count)
            throw new InvalidDataException(DiskCountMismatch);
        var actualPaths = source.Disks.Select(x => x.Source ??
            throw new InvalidDataException("VMX scanner returned an absent source VMDK path."))
            .ToArray();
        if (queuedPaths.Distinct(StringComparer.Ordinal).Count() != queuedPaths.Length ||
            actualPaths.Distinct(StringComparer.Ordinal).Count() != actualPaths.Length ||
            !queuedPaths.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(
                actualPaths.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidDataException(DiskBackingMismatch);
        return (candidateFamily, sourceMacs, expectedNics.ToArray(), actualPaths);
    }

    /// <summary>
    /// Only selects WHICH non-mutating guest OS probe to attempt. VMware VMX
    /// is configurable by the operator and cannot attest the actual guest
    /// release, supported distro or successful native preparation.
    /// </summary>
    private static NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily
        CandidateFromVmxHint(string? guestLabel)
    {
        var label = guestLabel?.Trim() ?? "";
        if (label is "Windows Server 2012 R2" or "Windows Server 2016" or "Windows Server 2019" or
            "Windows Server 2022" or "Windows Server 2025")
            return NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows;
        if (label is "Ubuntu" or "Debian" or "Rocky Linux" or "AlmaLinux" or "CentOS" or "Red Hat Enterprise Linux" or "Linux")
            return NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux;
        return NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Unknown;
    }

    private static string ReadRequiredString(JsonElement row, string property)
    {
        if (row.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Queued disk/NIC entry is malformed.");
        string? value = null;
        foreach (var field in row.EnumerateObject())
        {
            if (!field.Name.Equals(property, StringComparison.OrdinalIgnoreCase))
                continue;
            if (value is not null || field.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Ambiguous queue source/NIC property.");
            value = field.Value.GetString();
        }
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096)
            throw new InvalidDataException("Required queued disk/NIC identity is absent.");
        return value;
    }

    private static string CanonicalMac(string? value)
    {
        var text = value?.Trim() ?? "";
        // Only ':' and '-' are valid MAC separators; never strip arbitrary
        // characters from potentially corrupted or attacker-supplied IDs.
        if (text.Length is not (12 or 17) ||
            text.Any(c => !(Uri.IsHexDigit(c) || c is ':' or '-')))
            throw new InvalidDataException("MAC address is not six hexadecimal octets.");
        var bytes = text.Replace(":", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal);
        if (bytes.Length != 12 || !bytes.All(Uri.IsHexDigit))
            throw new InvalidDataException("MAC address is not six hexadecimal octets.");
        return string.Join(":", Enumerable.Range(0, 6)
            .Select(i => bytes.Substring(i * 2, 2).ToLowerInvariant()));
    }
}
}

// ===== NativeQcow2QueuedDiskSourceParser.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Queue
{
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
using System.Text.Json;


/// <summary>
/// Shared fail-closed source identity parser for queued VMware VMDKs.
/// It performs NO filesystem reads; callers separately attest VMX backing,
/// NFS mount ownership, and ONTAP volume identity.
/// </summary>
public static class NativeQcow2QueuedDiskSourceParser
{
    public static string[] Parse(string? disksJson)
    {
        if (string.IsNullOrWhiteSpace(disksJson))
            throw new InvalidDataException(
                "Native migration requires a frozen queued disk list.");
        // Refuse unbounded untrusted JSON before allocating a DOM or
        // deserializing the queue. 256 paths at 4096 bytes each plus normal
        // disk metadata fit comfortably inside this ceiling.
        if (disksJson.Length > 2_097_152)
            throw new InvalidDataException(
                "Native queued disk source inventory exceeds the size limit.");
        using var document = JsonDocument.Parse(disksJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array ||
            root.GetArrayLength() is < 1 or > 256)
            throw new InvalidDataException(
                "Native migration requires 1–256 queued disk source entries.");
        var results = new List<string>(root.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var disk in root.EnumerateArray())
        {
            if (disk.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(
                    "Queued disk source entry must be an object.");
            bool found = false;
            string? source = null;
            foreach (var property in disk.EnumerateObject())
            {
                if (!property.Name.Equals("Source", StringComparison.OrdinalIgnoreCase))
                    continue;
                // A second case-variant Source is ambiguous even when the
                // first value is JSON null or an empty string.
                if (found || property.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException(
                        "Queued disk source contains missing or repeated Source identity.");
                found = true;
                source = property.Value.GetString();
            }
            if (!found || string.IsNullOrWhiteSpace(source))
                throw new InvalidDataException(
                    "Native queued VMDK descriptor path is missing.");
            RequireSafeAbsoluteDescriptorPath(source);
            if (!seen.Add(source))
                throw new InvalidDataException(
                    "Native queued VMDK descriptor paths must be distinct.");
            results.Add(source);
        }
        return results.ToArray();
    }

    /// <summary>
    /// The queued source list must be an exact, one-to-one match for the
    /// final powered-off VMX inventory. A matching filename or a different
    /// directory is NOT evidence of source identity. Linux NFS paths are
    /// case-sensitive, so never normalize case or basename here.
    /// </summary>
    public static void RequireExactSourceSet(
        IReadOnlyList<string> queuedSourcePaths,
        IReadOnlyList<string> finalVmxDescriptorPaths)
    {
        ArgumentNullException.ThrowIfNull(queuedSourcePaths);
        ArgumentNullException.ThrowIfNull(finalVmxDescriptorPaths);
        if (queuedSourcePaths.Count is < 1 or > 256 ||
            queuedSourcePaths.Count != finalVmxDescriptorPaths.Count)
            throw new InvalidDataException(
                "Queued source disk count differs from the final powered-off VMX inventory.");

        var unmatched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var active in finalVmxDescriptorPaths)
        {
            RequireSafeAbsoluteDescriptorPath(active);
            if (!unmatched.Add(active))
                throw new InvalidDataException(
                    "Final powered-off VMX attaches the same VMDK more than once.");
        }
        foreach (var queued in queuedSourcePaths)
        {
            RequireSafeAbsoluteDescriptorPath(queued);
            if (!unmatched.Remove(queued))
                throw new InvalidDataException(
                    "Queued VMDK source does not exactly match the final powered-off VMX path.");
        }
        if (unmatched.Count != 0)
            throw new InvalidDataException(
                "Final powered-off VMX contains an unqueued VMDK attachment.");
    }

    private static void RequireSafeAbsoluteDescriptorPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 ||
            !path.StartsWith("/", StringComparison.Ordinal) ||
            path.Contains('\\') ||
            path.Any(char.IsControl) ||
            !path.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase) ||
            path.Split('/').Skip(1).Any(segment =>
                string.IsNullOrEmpty(segment) || segment is "." or ".."))
            throw new InvalidDataException(
                "VMDK descriptor must be a canonical absolute NFS path without traversal.");
    }
}
}

// ===== NativeQcow2QueuedGuestCredentialService.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Queue
{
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
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// The immutable queued guest verification is the only source of Windows
/// or Linux Guest Operations credentials. This service does not log, expose
/// HTTP responses or persist clear-text values.
/// </summary>
public sealed class NativeQcow2QueuedGuestCredentialService
{
    internal sealed class Credentials
    {
        internal Credentials(string username, string password)
        {
            Username = username;
            Password = password;
        }
        public string Username { get; }
        public string Password { get; }
        public override string ToString() => "[native guest credentials redacted]";
    }

    private readonly DbContext _db;
    private readonly IEncryptionService _encryption;

    public NativeQcow2QueuedGuestCredentialService(
        MigrationStoreDbContext store, IEncryptionService encryption)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _encryption = encryption ?? throw new ArgumentNullException(nameof(encryption));
    }

    internal async Task<Credentials> ReadAsync(int queueId, CancellationToken ct)
    {
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        if (queue.Id <= 0 || queue.Status != "AutomationPending" ||
            !queue.NativeQcow2SelectedAtQueue ||
            string.IsNullOrWhiteSpace(queue.GuestUsername) ||
            string.IsNullOrWhiteSpace(queue.EncryptedGuestPassword))
            throw new InvalidDataException(
                "Native Guest Operations require verified credentials frozen to the original pending queue.");
        string password;
        try
        {
            password = _encryption.Decrypt(queue.EncryptedGuestPassword);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Do not propagate cryptographic error text or ciphertext into
            // operator logs or API errors.
            throw new InvalidOperationException(
                "Queued native guest credentials cannot be decrypted.", ex);
        }
        if (string.IsNullOrWhiteSpace(password))
            throw new InvalidDataException("Stored native guest password is unavailable.");
        return new Credentials(queue.GuestUsername, password);
    }

    internal static void RequireMatchingCaller(
        Credentials queued, string? suppliedUser, string? suppliedPassword)
    {
        ArgumentNullException.ThrowIfNull(queued);
        if (!string.Equals(queued.Username, suppliedUser, StringComparison.Ordinal) ||
            suppliedPassword is null)
            throw new InvalidDataException(
                "Guest Operations credentials differ from the queued verified identity.");

        // Avoid ordinary string equality for passwords. No password bytes
        // are retained beyond this bounded, pre-shutdown comparison.
        var actual = Encoding.UTF8.GetBytes(queued.Password);
        var candidate = Encoding.UTF8.GetBytes(suppliedPassword);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(actual, candidate))
                throw new InvalidDataException(
                    "Guest Operations credentials differ from the queued verified identity.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
            CryptographicOperations.ZeroMemory(candidate);
        }
    }
}
}
