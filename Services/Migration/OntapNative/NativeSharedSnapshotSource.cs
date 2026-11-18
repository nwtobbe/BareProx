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

using BareProx.Services.Migration.Planning;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>Per-VM native cutover callback supplied only by the live, frozen wave owner.</summary>
public delegate Task<NativeSharedSnapshotSource> NativeSharedSnapshotProvider(
    int queueId, HttpClient authenticatedOntap,
    Func<CancellationToken, Task> verifySourceOffAndChain,
    CancellationToken ct);

/// <summary>
/// Explicit, runtime-only authorization to clone ONE VM from a journaled
/// common ONTAP cutover snapshot. External callers cannot manufacture this
/// capability. All linked clone, publication and preboot checkpoints must
/// independently repeat the durable wave membership/stop/owner validation.
/// No source UUID is inferred from a friendly snapshot name.
/// </summary>
public sealed class NativeSharedSnapshotSource
{
    private readonly Func<CancellationToken, Task> _requireCurrentOwnership;
    private readonly NativeSharedCutoverWaveJournal.Cohort _cohort;

    internal NativeSharedSnapshotSource(
        NativeSharedCutoverWaveJournal.Cohort cohort,
        int queueId,
        NativeOntapCutoverSnapshotService.SnapshotReceipt receipt,
        Func<CancellationToken, Task> requireCurrentOwnership)
    {
        ArgumentNullException.ThrowIfNull(requireCurrentOwnership);
        if (!NativeSharedCutoverWaveJournal.IsValid(cohort) ||
            !cohort.Members.Any(x => x.QueueId == queueId) ||
            receipt is null || receipt.VolumeUuid != cohort.VolumeUuid ||
            receipt.SnapshotUuid == Guid.Empty ||
            receipt.Name != cohort.SnapshotName ||
            receipt.VerifiedAtUtc == default)
            throw new InvalidDataException("Shared ONTAP source permit is not bound to the exact wave and snapshot.");
        _cohort = cohort;
        QueueId = queueId;
        Receipt = receipt;
        _requireCurrentOwnership = requireCurrentOwnership;
    }

    public int QueueId { get; }
    // Read-only cohort identity for the original completion verifier.
    internal NativeSharedCutoverWaveJournal.Cohort Cohort => _cohort;
    public NativeOntapCutoverSnapshotService.SnapshotReceipt Receipt { get; }

    public bool Matches(
        int queueId, NativeOntapCutoverSnapshotService.SnapshotReceipt snapshot) =>
        QueueId == queueId && snapshot is not null &&
        Receipt.VolumeUuid == snapshot.VolumeUuid &&
        Receipt.SnapshotUuid == snapshot.SnapshotUuid &&
        Receipt.Name == snapshot.Name &&
        Receipt.VerifiedAtUtc == snapshot.VerifiedAtUtc &&
        NativeSharedCutoverWaveJournal.IsValid(_cohort);

    // A shared receipt alone is not authorization to clone for a different
    // VM in the same wave. Bind the live clone witness only to the original
    // queued member, Proxmox VMID and immutable attempt token.
    internal bool BelongsToAttempt(int queueId, int targetVmId, Guid attempt) =>
        queueId == QueueId && targetVmId >= 100 && attempt != Guid.Empty &&
        Matches(queueId, Receipt) &&
        _cohort.Members.Any(member =>
            member.QueueId == queueId &&
            member.TargetVmId == targetVmId &&
            member.AttemptToken == attempt);

    public async Task RequireAuthorizedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Matches(QueueId, Receipt))
            throw new InvalidDataException("Original native shared snapshot authority is invalid.");
        await _requireCurrentOwnership(ct).ConfigureAwait(false);
    }
}
