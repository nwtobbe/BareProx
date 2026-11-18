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

using BareProx.Services.Migration.OntapNative;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Read-only, type-distinguished roster planning for future mixed
/// manual/automatic QCOW2+RAW snapshot waves. This is NOT operational
/// authorization: the original local workers, SQLite attempt/lease claims,
/// independently verified source-off/flat-chain proofs, snapshot POST
/// barrier and terminal cleanup receipts must still be checked by the
/// shared-wave coordinator before activation. Existing persisted auto-only
/// Cohort/Member JSON and historical receipts are not changed.
/// </summary>
internal static class NativeMixedWaveSnapshotRoster
{
    internal sealed record Participant(
        NativeSharedCutoverWaveJournal.Member Member,
        bool Manual,
        string WorkerMode);

    internal sealed record VolumeGroup(
        NativeSharedCutoverWaveJournal.Cohort Cohort,
        int[] ManualQueueIds,
        int[] AutomaticQueueIds);

    /// <summary>
    /// A frozen scheduler wave may include manual and automatic machines.
    /// Only clone-backed disks participate, and one snapshot is planned
    /// PER exact ONTAP volume UUID. Manual workers remain explicitly Manual,
    /// never represented as NativeWindows/NativeLinux for easier admission.
    /// Attempt identity and the original worker mode are inputs that an
    /// eventual caller must obtain from the durable SQLite claims.
    /// </summary>
    internal static VolumeGroup[] Freeze(
        Guid waveId, Guid originalBatchToken,
        IReadOnlyList<Participant> candidates)
    {
        if (waveId == Guid.Empty || originalBatchToken == Guid.Empty ||
            candidates is null || candidates.Count is < 1 or > 8)
            throw new InvalidDataException(
                "A mixed cutover wave needs one original batch and 1–8 participants.");
        if (candidates.Any(x => x is null || x.Member is null))
        {
            // A separately checked null input is preferable to accidentally
            // dispatching an incomplete array into a live snapshot planner.
            throw new InvalidDataException("Mixed cutover wave contains a missing participant.");
        }

        foreach (var candidate in candidates)
        {
            var validMode = candidate.Manual
                ? candidate.WorkerMode == "Manual"
                : candidate.WorkerMode is ("NativeWindows" or "NativeLinux");
            if (!validMode || candidate.Member.DiskMode is not (2 or 3))
                throw new InvalidDataException(
                    "Mixed ONTAP wave requires an exact manual or automatic clone worker and QCOW2/RAW disk mode.");
        }

        var members = candidates.Select(x => x.Member).ToArray();
        if (members.Select(x => x.QueueId).Distinct().Count() != members.Length ||
            members.Select(x => x.TargetVmId).Distinct().Count() != members.Length ||
            members.Select(x => x.AttemptToken).Distinct().Count() != members.Length ||
            members.Select(x => x.SourceVmxPath).Distinct(StringComparer.Ordinal).Count() != members.Length ||
            members.Select(x => NativeVmwarePowerGuard.NormalizeBiosUuid(x.SourceBiosUuid))
                .Distinct(StringComparer.Ordinal).Count() != members.Length)
            throw new InvalidDataException(
                "Mixed-wave members cannot duplicate queue IDs, source VM identities, attempts or destination VMIDs.");

        return candidates.GroupBy(x => x.Member.VolumeUuid)
            .OrderBy(x => x.Key)
            .Select(group =>
            {
                var frozen = NativeSharedCutoverWaveJournal.Freeze(
                    waveId, originalBatchToken, group.Select(x => x.Member).ToArray());
                return new VolumeGroup(
                    frozen,
                    group.Where(x => x.Manual).Select(x => x.Member.QueueId).Order().ToArray(),
                    group.Where(x => !x.Manual).Select(x => x.Member.QueueId).Order().ToArray());
            }).ToArray();
    }
}
