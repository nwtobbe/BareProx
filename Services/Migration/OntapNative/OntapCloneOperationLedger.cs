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

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Tracks a successful response from the final ONTAP job for each physical
/// clone range. This is an operation-completion proof, NOT independent
/// byte-by-byte verification of source and destination content.
/// </summary>
public sealed class OntapCloneOperationLedger
{
    private readonly HashSet<RangeKey> _planned;
    private readonly HashSet<RangeKey> _completed = new();

    private readonly record struct RangeKey(
        string Source, long SourceStart, long DestinationStart, long Bytes);

    public OntapCloneOperationLedger(
        IReadOnlyList<Qcow2CloneRangePlanner.CloneTask> planned)
    {
        ArgumentNullException.ThrowIfNull(planned);
        _planned = new HashSet<RangeKey>();
        foreach (var run in planned)
        {
            if (string.IsNullOrWhiteSpace(run.SourcePath) ||
                run.SourceFileOffset < 0 || run.DestinationFileOffset < 0 ||
                run.Length <= 0 ||
                run.SourceFileOffset > long.MaxValue - run.Length ||
                run.DestinationFileOffset > long.MaxValue - run.Length)
                throw new InvalidDataException("Invalid planned ONTAP clone range.");
            if (!_planned.Add(new RangeKey(run.SourcePath, run.SourceFileOffset,
                run.DestinationFileOffset, run.Length)))
                throw new InvalidDataException("Duplicate ONTAP clone range in plan.");
        }
    }

    public void ConfirmCompleted(string sourcePath,
        IReadOnlyList<OntapSubfileCloneClient.CloneRange> completedRanges)
    {
        ArgumentNullException.ThrowIfNull(completedRanges);
        if (string.IsNullOrWhiteSpace(sourcePath) || completedRanges.Count == 0)
            throw new InvalidDataException("Completed ONTAP clone batch has no source or ranges.");

        // Validate the entire reported batch before mutating the durable
        // completion accounting. A malformed later range must never leave a
        // partially confirmed batch that could authorize publication.
        var pending = new HashSet<RangeKey>();
        foreach (var range in completedRanges)
        {
            var key = new RangeKey(sourcePath, range.SourceByteOffset,
                range.DestinationByteOffset, range.ByteCount);
            if (!_planned.Contains(key))
                throw new InvalidDataException("ONTAP reported an unplanned clone range.");
            if (_completed.Contains(key) || !pending.Add(key))
                throw new InvalidDataException("Duplicate completed clone operation.");
        }
        _completed.UnionWith(pending);
    }

    public int CompletedOperations => _completed.Count;
    public bool IsComplete => _completed.SetEquals(_planned);

    public void RequireComplete()
    {
        if (!IsComplete)
            throw new InvalidDataException(
                $"ONTAP clone ledger incomplete: {_completed.Count}/{_planned.Count} ranges.");
    }
}
