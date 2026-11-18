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
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Durable, non-secret progress journal stored next to VM QCOW2 files on the
/// already mounted Proxmox NFS datastore. Never resumes a partial disk
/// automatically. Writes each update through a temporary file then renames it.
/// A journal is for safe reporting and operator recovery, not data integrity.
/// </summary>
public sealed class NativeQcow2AttemptJournal
{
    // Append states, never renumber historical JSON numeric phase values.
    // GuestVerified requires explicit OS first-boot proof and selected network checks.
    // BootConfirmed is distinct: Proxmox running without selected Windows QGA.
    // Never equate BootConfirmed with Windows OS or application-health proof.
    public enum Phase { Queued, Converting, DisksPublished, VmConfigured, Failed, GuestVerified, BootConfirmed }
    // Null only when deserializing a legacy journal. The recovery inspector
    // refuses to treat an unmeasured legacy disk as complete.
    public sealed record DiskState(int Index, string Filename, long ClonedBytes,
        long FallbackBytes, int CloneJobs, string? SourceMetadataSha256 = null,
        long? PublishedFileBytes = null, string? PublishedSftpPath = null,
        string? TargetBus = null, int? TargetSlot = null,
        long? VirtualBytes = null,
        string? ActiveVmdkDescriptor = null);
    public sealed record Snapshot(string AttemptId, int VmId, Phase Status,
        DateTime UpdatedUtc, IReadOnlyList<DiskState> PublishedDisks,
        string? Failure,
        NativeOntapCutoverSnapshotService.SnapshotReceipt? RecoverySnapshot = null,
        int? ExpectedDiskCount = null,
        bool CutoverSnapshotDeleted = false,
        bool CutoverSnapshotDeletionRequested = false);

    private readonly SftpClient _sftp;
    private readonly string _path;
    private readonly Guid _attempt;
    private readonly int _vmId;
    private readonly int _expectedDiskCount;
    private readonly NativeOntapCutoverSnapshotService.SnapshotReceipt? _recoverySnapshot;
    private readonly List<DiskState> _disks = new();
    private Phase _phase = Phase.Queued;
    private bool _journalCreated;
    private bool _cutoverSnapshotDeleted;
    private bool _cutoverSnapshotDeletionRequested;

    public NativeQcow2AttemptJournal(SftpClient connectedSftp, int vmId,
        string verifiedVmDirectory, Guid attemptId,
        NativeOntapCutoverSnapshotService.SnapshotReceipt recoverySnapshot,
        int expectedDiskCount,
        NativeSharedSnapshotSource? sharedSnapshotSource = null)
    {
        _sftp = connectedSftp ?? throw new ArgumentNullException(nameof(connectedSftp));
        if (!_sftp.IsConnected || vmId <= 0 || attemptId == Guid.Empty ||
            expectedDiskCount is < 1 or > 256)
            throw new InvalidOperationException(
                "Connected SFTP, VMID, attempt ID and exact expected disk count are required.");
        ArgumentNullException.ThrowIfNull(recoverySnapshot);
        _expectedDiskCount = expectedDiskCount;
        if (string.IsNullOrWhiteSpace(verifiedVmDirectory) ||
            !verifiedVmDirectory.StartsWith('/') ||
            verifiedVmDirectory.Split('/').Any(x => x is "." or ".."))
            throw new ArgumentException("VM directory must be a canonical absolute path.");
        if (recoverySnapshot is not null &&
            (recoverySnapshot.VolumeUuid == Guid.Empty ||
             recoverySnapshot.SnapshotUuid == Guid.Empty ||
             recoverySnapshot.VerifiedAtUtc == default ||
             (sharedSnapshotSource is null
                 ? !string.Equals(recoverySnapshot.Name,
                     $"bareprox-cutover-{vmId}-{attemptId:N}", StringComparison.Ordinal)
                 : !recoverySnapshot.Name.StartsWith("bareprox-wave-", StringComparison.Ordinal) ||
                   !sharedSnapshotSource.Matches(sharedSnapshotSource.QueueId, recoverySnapshot))))
            throw new InvalidDataException("Cutover recovery snapshot is not bound to this VM attempt or its journaled shared wave.");
        _recoverySnapshot = recoverySnapshot;
        _vmId = vmId;
        _attempt = attemptId;
        _path = verifiedVmDirectory.TrimEnd('/') + "/.bareprox-native-" + attemptId.ToString("N") + ".json";
    }

    public Snapshot Current => new(_attempt.ToString("N"), _vmId, _phase,
        DateTime.UtcNow, _disks.ToArray(), null, _recoverySnapshot,
        _expectedDiskCount, _cutoverSnapshotDeleted,
        _cutoverSnapshotDeletionRequested);

    public Task StartAsync(CancellationToken ct)
    {
        if (_journalCreated || _phase != Phase.Queued)
            throw new InvalidOperationException("A native migration attempt cannot be started twice.");
        return SaveAsync(Phase.Converting, null, ct);
    }

    public async Task RecordDiskAsync(int index, string filename, long clonedBytes,
        long fallbackBytes, int cloneJobs, CancellationToken ct,
        string? sourceMetadataSha256 = null, long? publishedFileBytes = null,
        string? publishedSftpPath = null,
        string? targetBus = null, int? targetSlot = null,
        long? virtualBytes = null,
        string? activeVmdkDescriptor = null)
    {
        if (string.IsNullOrWhiteSpace(activeVmdkDescriptor) ||
            !activeVmdkDescriptor.StartsWith('/') ||
            !activeVmdkDescriptor.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase) ||
            activeVmdkDescriptor.Any(char.IsControl) ||
            activeVmdkDescriptor.Contains('\\') ||
            activeVmdkDescriptor.Split('/').Any(p => p is "." or ".."))
            throw new InvalidDataException(
                "Native disk journal requires the exact canonical active VMware VMDK descriptor.");
        if (_disks.Any(d => string.Equals(d.ActiveVmdkDescriptor,
                activeVmdkDescriptor, StringComparison.Ordinal)))
            throw new InvalidDataException(
                "Native disk journal contains a repeated active VMware source descriptor.");
        // Full path is necessary for read-only recovery when disks from one
        // VM are placed on different selected Proxmox NFS storages.
        string expectedSuffix = "/images/" + _vmId + "/" + filename;
        if (string.IsNullOrWhiteSpace(publishedSftpPath) ||
            !publishedSftpPath.StartsWith("/mnt/pve/", StringComparison.Ordinal) ||
            !publishedSftpPath.EndsWith(expectedSuffix, StringComparison.Ordinal))
            throw new InvalidOperationException("Journal disk lacks its canonical published Proxmox path.");
        var storage = publishedSftpPath[
            "/mnt/pve/".Length..^expectedSuffix.Length];
        if (!System.Text.RegularExpressions.Regex.IsMatch(
                storage, "^[A-Za-z][A-Za-z0-9_-]{0,63}$"))
            throw new InvalidOperationException("Journal published path has an invalid Proxmox storage ID.");
        if (targetBus is null || targetSlot is null)
            throw new InvalidOperationException("Published QCOW2 journal requires a pinned target bus and slot.");
        NativeQcow2ProxmoxVmCreator.RequireSupportedDiskSlot(targetBus, targetSlot.Value);
        if (_disks.Any(x => x.TargetBus == targetBus && x.TargetSlot == targetSlot))
            throw new InvalidOperationException("Native journal contains a duplicate target disk controller slot.");
        if (_phase != Phase.Converting || index != _disks.Count ||
            index >= _expectedDiskCount ||
            publishedFileBytes is not > 0 || virtualBytes is not > 0 ||
            filename != $"vm-{_vmId}-disk-{index}.qcow2" ||
            string.IsNullOrWhiteSpace(filename) || clonedBytes < 0 ||
            fallbackBytes < 0 || cloneJobs < 0 ||
            (sourceMetadataSha256 is null ||
             sourceMetadataSha256.Length != 64 ||
             sourceMetadataSha256.Any(x => !Uri.IsHexDigit(x))))
            throw new InvalidOperationException("Invalid ordered disk completion checkpoint.");
        _disks.Add(new DiskState(index, filename, clonedBytes, fallbackBytes,
            cloneJobs, sourceMetadataSha256, publishedFileBytes,
            publishedSftpPath, targetBus, targetSlot, virtualBytes,
            activeVmdkDescriptor));
        try
        {
            await SaveAsync(Phase.Converting, null, ct).ConfigureAwait(false);
        }
        catch
        {
            // Never expose a completed in-memory disk checkpoint when its
            // durable journal update could not be confirmed. Files remain
            // untouched for manual recovery and are never auto-reused.
            _disks.RemoveAt(_disks.Count - 1);
            throw;
        }
    }

    public Task DisksPublishedAsync(CancellationToken ct) =>
        SaveAsync(Phase.DisksPublished, null, ct);

    public Task VmConfiguredAsync(CancellationToken ct) =>
        SaveAsync(Phase.VmConfigured, null, ct);

    public Task FailedAsync(string reason, CancellationToken ct) =>
        SaveAsync(Phase.Failed, reason, ct);

    /// <summary>
    /// Write a durable delete-intent receipt before sending any ONTAP DELETE.
    /// If BareProx crashes after ONTAP accepted deletion but before the
    /// confirmed-deletion receipt, the operator can distinguish uncertainty
    /// from an attempt that never requested deletion.
    /// </summary>
    public async Task CutoverSnapshotDeletionStartedAsync(CancellationToken ct)
    {
        if (_phase != Phase.VmConfigured || !_journalCreated ||
            _disks.Count != _expectedDiskCount ||
            _cutoverSnapshotDeletionRequested || _cutoverSnapshotDeleted)
            throw new InvalidOperationException(
                "Cutover deletion requires a completed attempt without prior deletion intent.");

        _cutoverSnapshotDeletionRequested = true;
        try
        {
            await SaveAsync(Phase.VmConfigured, null, ct,
                snapshotCleanupCheckpoint: true).ConfigureAwait(false);
        }
        catch
        {
            _cutoverSnapshotDeletionRequested = false;
            throw;
        }
    }

    /// <summary>
    /// Persist a confirmed deletion of this attempt's temporary ONTAP cutover
    /// snapshot. All expected QCOW2 images must already be durably published
    /// and the target VM configured. The initial safety snapshot is separate.
    /// </summary>
    public async Task CutoverSnapshotDeletedAsync(CancellationToken ct)
    {
        if (_phase != Phase.VmConfigured || !_journalCreated ||
            _disks.Count != _expectedDiskCount || !_cutoverSnapshotDeletionRequested ||
            _cutoverSnapshotDeleted)
            throw new InvalidOperationException(
                "Cutover snapshot cleanup requires all disk receipts and configured VM.");
        _cutoverSnapshotDeleted = true;
        try
        {
            await SaveAsync(Phase.VmConfigured, null, ct, snapshotCleanupCheckpoint: true)
                .ConfigureAwait(false);
        }
        catch
        {
            _cutoverSnapshotDeleted = false;
            throw;
        }
    }

    private async Task SaveAsync(Phase next, string? failure, CancellationToken ct,
        bool snapshotCleanupCheckpoint = false)
    {
        ct.ThrowIfCancellationRequested();
        if (_phase == Phase.Failed ||
            (_phase == Phase.VmConfigured &&
             !(snapshotCleanupCheckpoint && next == Phase.VmConfigured &&
               _cutoverSnapshotDeletionRequested &&
               _disks.Count == _expectedDiskCount)))
            throw new InvalidOperationException("Attempt has already reached a terminal state.");
        if (next == Phase.DisksPublished &&
            (_phase != Phase.Converting || _disks.Count != _expectedDiskCount))
            throw new InvalidOperationException(
                "All expected QCOW2 disks must have durable publication receipts first.");
        if (next == Phase.VmConfigured &&
            ((_phase != Phase.DisksPublished &&
              !(snapshotCleanupCheckpoint && _phase == Phase.VmConfigured)) ||
             _disks.Count != _expectedDiskCount))
            throw new InvalidOperationException(
                "Proxmox configuration requires the exact expected published disk count.");

        var snapshot = new Snapshot(_attempt.ToString("N"), _vmId, next,
            DateTime.UtcNow, _disks.ToArray(), failure, _recoverySnapshot,
            _expectedDiskCount, _cutoverSnapshotDeleted,
            _cutoverSnapshotDeletionRequested);
        var json = JsonSerializer.Serialize(snapshot);
        var bytes = Encoding.UTF8.GetBytes(json);
        var temporary = _path + ".new";
        if (!_journalCreated && _sftp.Exists(_path))
            throw new IOException("Native migration attempt ID already has a journal. Use a new attempt ID.");
        if (_sftp.Exists(temporary))
            throw new IOException("Unresolved native migration journal temporary file exists.");
        // Exclusive creation is essential: the preflight Exists check alone
        // cannot prevent another worker from racing into this .new journal.
        // Never truncate the other worker's recovery evidence.
        using (var stream = _sftp.Open(temporary, FileMode.CreateNew,
                   FileAccess.Write))
        {
            stream.Write(bytes);
            stream.Flush();
        }
        ct.ThrowIfCancellationRequested();
        // Only the attempt-owned journal is overwritten. Any interrupted rename
        // leaves the prior journal and the .new file for operator inspection.
        _sftp.RenameFile(temporary, _path, _journalCreated);
        _journalCreated = true;
        _phase = next;
        await Task.CompletedTask;
    }
}
