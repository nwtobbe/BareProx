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
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Models;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Fail-closed, best-effort update of an existing native conversion journal
/// after a VM has already been configured and QGA/first-boot/network later
/// fails. Never invent a journal, erase a .new recovery file, change disks,
/// power on VMware or re-enter the conversion pipeline.
/// </summary>
public static class NativeQcow2PostBootJournalRecorder
{
    private const int MaximumJournalBytes = 1024 * 1024;

    public static async Task<bool> MarkFailedIfConfiguredAsync(
        MigrationQueueItem vm,
        NativeQcow2CutoverService.Options options,
        SftpClient connectedSftp,
        SshClient connectedSsh,
        string failureType,
        CancellationToken ct,
        NativeSharedSnapshotSource? sharedSource = null) =>
        await UpdateAsync(vm, options, connectedSftp, connectedSsh,
            NativeQcow2AttemptJournal.Phase.Failed, failureType, ct,
            sharedSource).ConfigureAwait(false) is not null;

    /// <summary>
    /// A positive first-boot receipt is only written after guest OS identity,
    /// Windows GuestPrep or Linux readiness, and any explicitly selected
    /// guest-network verification has passed. QGA alone is insufficient.
    /// </summary>
    public static async Task<bool> MarkGuestVerifiedAsync(
        MigrationQueueItem vm,
        NativeQcow2CutoverService.Options options,
        SftpClient connectedSftp,
        SshClient connectedSsh,
        CancellationToken ct) =>
        await MarkGuestVerifiedWithReceiptAsync(vm, options, connectedSftp,
            connectedSsh, ct).ConfigureAwait(false) is not null;

    /// <summary>
    /// Return the exact durable guest-verified snapshot for SQL cleanup
    /// enrollment, after the existing attempt-owned journal rename succeeds.
    /// This does not request or imply ONTAP snapshot deletion.
    /// </summary>
    public static Task<NativeQcow2AttemptJournal.Snapshot?> MarkGuestVerifiedWithReceiptAsync(
        MigrationQueueItem vm,
        NativeQcow2CutoverService.Options options,
        SftpClient connectedSftp,
        SshClient connectedSsh,
        CancellationToken ct,
        NativeSharedSnapshotSource? sharedSource = null) =>
        UpdateAsync(vm, options, connectedSftp, connectedSsh,
            NativeQcow2AttemptJournal.Phase.GuestVerified, null, ct, sharedSource);

    /// <summary>Boot-only receipt; never attests Windows guest, agent or network health.</summary>
    public static Task<NativeQcow2AttemptJournal.Snapshot?> MarkBootConfirmedWithReceiptAsync(
        MigrationQueueItem vm, NativeQcow2CutoverService.Options options,
        SftpClient connectedSftp, SshClient connectedSsh,
        CancellationToken ct, NativeSharedSnapshotSource? sharedSource = null) =>
        UpdateAsync(vm, options, connectedSftp, connectedSsh,
            NativeQcow2AttemptJournal.Phase.BootConfirmed, null, ct, sharedSource);

    private static async Task<NativeQcow2AttemptJournal.Snapshot?> UpdateAsync(
        MigrationQueueItem vm,
        NativeQcow2CutoverService.Options options,
        SftpClient connectedSftp,
        SshClient connectedSsh,
        NativeQcow2AttemptJournal.Phase next,
        string? failureType,
        CancellationToken ct,
        NativeSharedSnapshotSource? sharedSource = null)
    {
        if (next is not (NativeQcow2AttemptJournal.Phase.Failed or
            NativeQcow2AttemptJournal.Phase.GuestVerified or
            NativeQcow2AttemptJournal.Phase.BootConfirmed) ||
            (next == NativeQcow2AttemptJournal.Phase.Failed &&
             string.IsNullOrWhiteSpace(failureType)))
            throw new InvalidOperationException(
                "Unsupported post-configuration journal transition.");
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(connectedSftp);
        ArgumentNullException.ThrowIfNull(connectedSsh);
        if (next == NativeQcow2AttemptJournal.Phase.GuestVerified &&
            options.VerifyWindowsFirstBoot == options.VerifyLinuxBoot)
            throw new InvalidOperationException(
                "A positive native journal receipt requires exactly one OS-specific first-boot verification mode.");
        if (next == NativeQcow2AttemptJournal.Phase.BootConfirmed &&
            (!options.VerifyWindowsFirstBoot || options.VerifyLinuxBoot))
            throw new InvalidOperationException("Boot-only journal phase requires selected Windows migration.");
        if (!connectedSftp.IsConnected || !connectedSsh.IsConnected ||
            vm.VmId is not > 0 || options.AttemptId == Guid.Empty)
            throw new InvalidOperationException(
                "Post-boot journal update has no verified attempt context.");

        using var diskSettings = JsonDocument.Parse(vm.DisksJson);
        if (diskSettings.RootElement.ValueKind != JsonValueKind.Array ||
            diskSettings.RootElement.GetArrayLength() == 0)
            throw new InvalidDataException("Cannot identify the first native disk journal location.");
        string? storage = null;
        var first = diskSettings.RootElement[0];
        if (first.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("First queued target disk is not an object.");
        foreach (var property in first.EnumerateObject())
        {
            if (!property.Name.Equals("Storage", StringComparison.OrdinalIgnoreCase))
                continue;
            if (storage is not null || property.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Ambiguous first native target storage.");
            storage = property.Value.GetString();
        }
        var paths = NativeQcow2AttemptPaths.Create(
            vm.VmId.Value, 0, storage ?? "", options.AttemptId);
        var root = paths.Published[..paths.Published.LastIndexOf('/')];
        // Early source/VMX failures can occur before the destination VM directory
        // or journal exists. Do not mistake that for a journal-update failure.
        // Existing paths must still pass the strict canonical-path guard.
        if (!connectedSftp.Exists(root))
            return null;

        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
            connectedSsh, root);

        var journal = root + "/.bareprox-native-" +
            options.AttemptId.ToString("N") + ".json";
        if (!connectedSftp.Exists(journal))
            return null; // Failed before the attempt journal was created.
        var temporary = journal + ".new";
        if (connectedSftp.Exists(temporary))
            throw new IOException("Unfinished journal write must be manually reconciled.");

        NativeQcow2AttemptJournal.Snapshot snapshot;
        using (var remote = connectedSftp.OpenRead(journal))
        {
            if (remote.Length <= 0 || remote.Length > MaximumJournalBytes)
                throw new InvalidDataException("Post-boot native journal is empty or oversized.");
            var bytes = new byte[checked((int)remote.Length)];
            remote.ReadExactly(bytes);
            snapshot = JsonSerializer.Deserialize<NativeQcow2AttemptJournal.Snapshot>(bytes)
                ?? throw new InvalidDataException("Post-boot native journal is unreadable.");
        }
        // If conversion failed before the original shared-wave runtime
        // permit was handed back, we may encounter its existing recovery
        // journal but cannot authenticate that shared snapshot in this
        // best-effort reporting path. Preserve its exact bytes untouched;
        // the queue's terminal Failed receipt remains authoritative.
        // Never invent or replay group snapshot authority while reporting
        // a different failure.
        if (next == NativeQcow2AttemptJournal.Phase.Failed &&
            sharedSource is null &&
            options.SharedSnapshotProvider is not null &&
            snapshot.RecoverySnapshot?.Name.StartsWith(
                "bareprox-wave-", StringComparison.Ordinal) == true)
            return null;

        if (snapshot.VmId != vm.VmId.Value ||
            !string.Equals(snapshot.AttemptId, options.AttemptId.ToString("N"),
                StringComparison.OrdinalIgnoreCase) ||
            snapshot.PublishedDisks is null ||
            snapshot.PublishedDisks.Count != diskSettings.RootElement.GetArrayLength() ||
            snapshot.ExpectedDiskCount != diskSettings.RootElement.GetArrayLength() ||
            snapshot.PublishedDisks.Count == 0 ||
            snapshot.PublishedDisks.Any(d =>
                string.IsNullOrWhiteSpace(d.ActiveVmdkDescriptor) ||
                string.IsNullOrWhiteSpace(d.SourceMetadataSha256) ||
                d.SourceMetadataSha256.Length != 64) ||
            snapshot.PublishedDisks[0].PublishedSftpPath != paths.Published ||
            snapshot.RecoverySnapshot is null ||
            snapshot.RecoverySnapshot.VolumeUuid != options.ExpectedOntapVolumeUuid ||
            snapshot.RecoverySnapshot.SnapshotUuid == Guid.Empty ||
            snapshot.RecoverySnapshot.VerifiedAtUtc == default ||
            (sharedSource is null
                ? (next == NativeQcow2AttemptJournal.Phase.GuestVerified ||
                  next == NativeQcow2AttemptJournal.Phase.BootConfirmed ||
                  options.SharedSnapshotProvider is null)
                    ? !string.Equals(snapshot.RecoverySnapshot.Name,
                        $"bareprox-cutover-{vm.VmId.Value}-{options.AttemptId:N}",
                        StringComparison.Ordinal)
                    : !snapshot.RecoverySnapshot.Name.StartsWith(
                        "bareprox-wave-", StringComparison.Ordinal)
                : !snapshot.RecoverySnapshot.Name.StartsWith(
                    "bareprox-wave-", StringComparison.Ordinal) ||
                  !sharedSource.Matches(vm.Id, snapshot.RecoverySnapshot)))
            throw new InvalidDataException(
                "Post-boot journal does not match the original native cutover attempt or authenticated shared wave.");
        if (sharedSource is not null)
            await sharedSource.RequireAuthorizedAsync(ct).ConfigureAwait(false);
        if (snapshot.Status == NativeQcow2AttemptJournal.Phase.Failed ||
            (snapshot.Status == next && next is
                NativeQcow2AttemptJournal.Phase.GuestVerified or
                NativeQcow2AttemptJournal.Phase.BootConfirmed))
            return null;
        if (snapshot.Status != NativeQcow2AttemptJournal.Phase.VmConfigured &&
            !(snapshot.Status is (NativeQcow2AttemptJournal.Phase.GuestVerified or
                NativeQcow2AttemptJournal.Phase.BootConfirmed) &&
              next == NativeQcow2AttemptJournal.Phase.Failed))
            return null; // Importer handles earlier phases.

        // Preserve exact recovery snapshot and disk receipts while updating
        // only a deliberately selected terminal guest-verification outcome.
        string? failure = null;
        if (next == NativeQcow2AttemptJournal.Phase.Failed)
        {
            string safeType = new string((failureType ?? "")
                .Where(char.IsAsciiLetterOrDigit).Take(80).ToArray());
            if (safeType.Length == 0) safeType = "GuestVerification";
            failure = "PostConfigurationGuestVerification:" + safeType;
        }
        var revised = snapshot with
        {
            Status = next,
            UpdatedUtc = DateTime.UtcNow,
            Failure = failure
        };
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(revised));
        if (payload.Length > MaximumJournalBytes)
            throw new InvalidDataException("Failed native journal would exceed the recovery size limit.");

        ct.ThrowIfCancellationRequested();
        using (var output = connectedSftp.Open(
            temporary, FileMode.CreateNew, FileAccess.Write))
        {
            output.Write(payload);
            output.Flush();
        }
        connectedSftp.RenameFile(temporary, journal, true);
        await Task.CompletedTask;
        return revised;
    }
}
