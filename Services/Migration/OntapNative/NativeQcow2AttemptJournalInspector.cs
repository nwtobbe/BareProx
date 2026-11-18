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
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Bounded, read-only recovery inspection of a native attempt. Reports
/// discrepancies between journaled completed disks and files actually
/// present on the Proxmox NFS mount. Never resumes or removes an attempt.
/// </summary>
public static class NativeQcow2AttemptJournalInspector
{
    private const int MaximumJournalBytes = 1024 * 1024;

    public sealed record DiskInspection(int Index, string Filename,
        bool PublishedFileExists, long? PublishedFileBytes,
        long? ExpectedPublishedFileBytes, string? PublishedSftpPath,
        string? TargetBus, int? TargetSlot,
        long? ExpectedVirtualBytes);

    public sealed record Inspection(
        NativeQcow2AttemptJournal.Snapshot Journal,
        IReadOnlyList<DiskInspection> Disks,
        bool JournalTemporaryFileExists,
        IReadOnlyList<string> Problems);

    public static Inspection Inspect(
        SftpClient connectedSftp,
        string canonicalVmDirectory,
        int vmid,
        Guid attemptId,
        NativeSharedSnapshotSource? sharedSource = null)
    {
        ArgumentNullException.ThrowIfNull(connectedSftp);
        if (!connectedSftp.IsConnected || vmid <= 0 ||
            attemptId == Guid.Empty || string.IsNullOrWhiteSpace(canonicalVmDirectory) ||
            !canonicalVmDirectory.StartsWith('/') ||
            canonicalVmDirectory.Contains('\0') ||
            canonicalVmDirectory.Split('/').Any(x => x is "." or ".."))
            throw new InvalidOperationException("Invalid native QCOW2 recovery inspection context.");

        var root = canonicalVmDirectory.TrimEnd('/');
        var path = root + "/.bareprox-native-" + attemptId.ToString("N") + ".json";
        if (!connectedSftp.Exists(path))
            throw new FileNotFoundException("Native migration journal was not found.", path);
        using var journalFile = connectedSftp.OpenRead(path);
        if (journalFile.Length <= 0 || journalFile.Length > MaximumJournalBytes)
            throw new InvalidDataException("Native migration journal is empty or oversized.");
        var bytes = new byte[checked((int)journalFile.Length)];
        journalFile.ReadExactly(bytes);
        var snapshot = JsonSerializer.Deserialize<NativeQcow2AttemptJournal.Snapshot>(bytes)
            ?? throw new InvalidDataException("Native migration journal is unreadable.");

        if (!string.Equals(snapshot.AttemptId, attemptId.ToString("N"),
                StringComparison.OrdinalIgnoreCase) ||
            snapshot.VmId != vmid ||
            snapshot.PublishedDisks is null ||
            snapshot.PublishedDisks.Count > 256 ||
            !Enum.IsDefined(snapshot.Status))
            throw new InvalidDataException("Journal has a different VM/attempt identity or an invalid state.");

        var items = new List<DiskInspection>();
        var problems = new List<string>();
        // The expected count must survive a process restart. Older journals
        // remain readable but cannot be accepted as self-contained evidence
        // that all queued VMware disks were actually published.
        if (snapshot.ExpectedDiskCount is null ||
            snapshot.ExpectedDiskCount < 1 ||
            snapshot.ExpectedDiskCount > 256)
            problems.Add("Native journal does not contain a valid expected source disk count.");
        else if (snapshot.PublishedDisks.Count > snapshot.ExpectedDiskCount.Value)
            problems.Add("Native journal records more disks than its original queued inventory.");
        else if ((snapshot.Status is
                  NativeQcow2AttemptJournal.Phase.DisksPublished or
                  NativeQcow2AttemptJournal.Phase.VmConfigured or
                  NativeQcow2AttemptJournal.Phase.GuestVerified or
                NativeQcow2AttemptJournal.Phase.BootConfirmed) &&
                 snapshot.PublishedDisks.Count != snapshot.ExpectedDiskCount.Value)
            problems.Add("Native journal claims completion without all expected disk receipts.");
        var snapshotReceipt = snapshot.RecoverySnapshot;
        if (snapshotReceipt is null)
        {
            // Old attempt journals are readable, but cannot establish that
            // the source recovery point belongs to this final cutover.
            problems.Add("No final ONTAP recovery snapshot identity was recorded in the journal.");
        }
        else if (snapshotReceipt.VolumeUuid == Guid.Empty ||
                 snapshotReceipt.SnapshotUuid == Guid.Empty ||
                 snapshotReceipt.VerifiedAtUtc == default ||
                 (sharedSource is null
                     ? !string.Equals(snapshotReceipt.Name,
                         $"bareprox-cutover-{vmid}-{attemptId:N}", StringComparison.Ordinal)
                     : !snapshotReceipt.Name.StartsWith("bareprox-wave-", StringComparison.Ordinal) ||
                       !sharedSource.Matches(sharedSource.QueueId, snapshotReceipt)))
        {
            problems.Add("Final ONTAP recovery snapshot receipt is malformed or belongs to another attempt.");
        }
        // Snapshot identity is recorded evidence, not a live ONTAP presence
        // check. Deletion status must be reviewed against ONTAP's actual
        // snapshot inventory whenever the process was interrupted.
        if (snapshot.CutoverSnapshotDeleted && !snapshot.CutoverSnapshotDeletionRequested)
            problems.Add("Cutover snapshot deletion was marked complete without a durable deletion intent.");
        if (snapshot.CutoverSnapshotDeletionRequested && !snapshot.CutoverSnapshotDeleted)
            problems.Add("Cutover snapshot DELETE was requested but not confirmed. Inspect ONTAP; do not automatically retry or assume the snapshot still exists.");
        if (snapshot.CutoverSnapshotDeleted &&
            (snapshot.ExpectedDiskCount is null ||
             snapshot.PublishedDisks.Count != snapshot.ExpectedDiskCount.Value ||
             snapshot.Status is NativeQcow2AttemptJournal.Phase.Queued or
                 NativeQcow2AttemptJournal.Phase.Converting or
                 NativeQcow2AttemptJournal.Phase.DisksPublished))
            problems.Add("Cutover snapshot deletion is recorded without a verified all-disk configured state.");
        var filenames = new HashSet<string>(StringComparer.Ordinal);
        var deviceSlots = new HashSet<string>(StringComparer.Ordinal);
        var sourceDescriptors = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < snapshot.PublishedDisks.Count; i++)
        {
            var disk = snapshot.PublishedDisks[i];
            if (disk.Index != i || disk.ClonedBytes < 0 || disk.FallbackBytes < 0 ||
                disk.CloneJobs < 0 || string.IsNullOrWhiteSpace(disk.Filename) ||
                disk.Filename.Contains('/') || disk.Filename.Contains('\\') ||
                disk.Filename.Contains("..", StringComparison.Ordinal) ||
                !disk.Filename.StartsWith($"vm-{vmid}-disk-", StringComparison.Ordinal) ||
                !disk.Filename.EndsWith(".qcow2", StringComparison.OrdinalIgnoreCase) ||
                !filenames.Add(disk.Filename))
                throw new InvalidDataException("Native journal contains invalid or duplicate published disk records.");

            if (string.IsNullOrWhiteSpace(disk.SourceMetadataSha256) ||
                disk.SourceMetadataSha256.Length != 64 ||
                disk.SourceMetadataSha256.Any(x => !Uri.IsHexDigit(x)))
                problems.Add($"Journaled QCOW2 disk {disk.Index} has no valid pinned VMDK chain fingerprint.");
            // Old journals without a descriptor path remain readable but
            // cannot authorize a native first boot. A fingerprint alone
            // cannot identify which VMware disk was converted.
            if (string.IsNullOrWhiteSpace(disk.ActiveVmdkDescriptor) ||
                !disk.ActiveVmdkDescriptor.StartsWith('/') ||
                !disk.ActiveVmdkDescriptor.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase) ||
                disk.ActiveVmdkDescriptor.Any(char.IsControl) ||
                disk.ActiveVmdkDescriptor.Contains('\\') ||
                disk.ActiveVmdkDescriptor.Split('/').Any(p => p is "." or ".."))
                problems.Add($"Journaled QCOW2 disk {disk.Index} lacks an exact canonical active VMDK source descriptor.");

            if (!string.IsNullOrWhiteSpace(disk.ActiveVmdkDescriptor) &&
                !sourceDescriptors.Add(disk.ActiveVmdkDescriptor))
                problems.Add($"Journaled QCOW2 disk {disk.Index} reuses a VMware source descriptor.");

            if (disk.TargetBus is null || disk.TargetSlot is null)
            {
                problems.Add($"Journaled QCOW2 disk {disk.Index} has no verified target bus/slot.");
            }
            else
            {
                try
                {
                    NativeQcow2ProxmoxVmCreator.RequireSupportedDiskSlot(
                        disk.TargetBus, disk.TargetSlot.Value);
                }
                catch (NotSupportedException)
                {
                    problems.Add($"Journaled QCOW2 disk {disk.Index} references an invalid target slot.");
                }
                if (!deviceSlots.Add(disk.TargetBus + disk.TargetSlot.Value))
                    problems.Add($"Journaled QCOW2 disk {disk.Index} has a duplicate target controller slot.");
            }

            // New journals pin each disk to its exact Proxmox storage path.
            // Old journals only had a basename and cannot safely prove that
            // disks on other storages are present; force manual reconciliation.
            var published = root + "/" + disk.Filename;
            if (string.IsNullOrWhiteSpace(disk.PublishedSftpPath))
            {
                problems.Add($"Journaled QCOW2 disk {disk.Index} has no absolute published storage path.");
            }
            else
            {
                string suffix = "/images/" + vmid + "/" + disk.Filename;
                if (!disk.PublishedSftpPath.StartsWith("/mnt/pve/", StringComparison.Ordinal) ||
                    !disk.PublishedSftpPath.EndsWith(suffix, StringComparison.Ordinal))
                    throw new InvalidDataException("Journal contains unsafe QCOW2 published path.");
                string storage = disk.PublishedSftpPath[
                    "/mnt/pve/".Length..^suffix.Length];
                if (!System.Text.RegularExpressions.Regex.IsMatch(
                        storage, "^[A-Za-z][A-Za-z0-9_-]{0,63}$"))
                    throw new InvalidDataException("Journal disk path has an invalid storage name.");
                if (disk.Index == 0 &&
                    !string.Equals(disk.PublishedSftpPath, published,
                        StringComparison.Ordinal))
                    throw new InvalidDataException("Journal first disk is outside the attempt directory.");
                published = disk.PublishedSftpPath;
            }
            bool exists = connectedSftp.Exists(published);
            long? length = exists ? connectedSftp.GetAttributes(published).Size : null;
            if (!exists)
                problems.Add($"Journaled QCOW2 disk {disk.Index} is missing: {disk.Filename}");
            else if (length <= 0)
                problems.Add($"Journaled QCOW2 disk {disk.Index} has no content: {disk.Filename}");
            // Reuse the same bounded standalone QCOW2 v3 header proof as
            // the final preboot gate. A separate implementation can silently
            // diverge and accept a disk that preboot correctly rejects.
            if (disk.VirtualBytes is not > 0)
                problems.Add($"Journaled QCOW2 disk {disk.Index} has no expected virtual size.");
            else if (disk.PublishedFileBytes is > 0 && exists)
            {
                try
                {
                    NativeQcow2PublishedHeaderGuard.RequireStandaloneHeader(
                        connectedSftp, published, disk.PublishedFileBytes.Value,
                        disk.VirtualBytes.Value);
                }
                catch (InvalidDataException error)
                {
                    problems.Add(
                        $"Published QCOW2 disk {disk.Index} failed the native standalone header proof: {error.Message}");
                }
            }
            // A nonempty disk is not evidence that all QCOW2 bytes survived.
            if (disk.PublishedFileBytes is not > 0)
                problems.Add($"Journaled QCOW2 disk {disk.Index} has no recorded expected byte size.");
            else if (exists && length != disk.PublishedFileBytes)
                problems.Add($"Journaled QCOW2 disk {disk.Index} size differs from the published receipt.");
            items.Add(new DiskInspection(disk.Index, disk.Filename, exists,
                length, disk.PublishedFileBytes, disk.PublishedSftpPath,
                disk.TargetBus, disk.TargetSlot, disk.VirtualBytes));
        }

        bool temp = connectedSftp.Exists(path + ".new");
        if (temp) problems.Add("An incomplete journal update remains in a .new file.");
        if (snapshot.Status == NativeQcow2AttemptJournal.Phase.DisksPublished &&
            items.Count == 0)
            problems.Add("Journal claims disks published but records none.");

        return new Inspection(snapshot, items, temp, problems);
    }
}
