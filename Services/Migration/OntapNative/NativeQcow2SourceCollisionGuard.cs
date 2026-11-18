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
/// Pure source-identity collision check shared by the legacy automated
/// admission and dormant native queue reservation.
///
/// A destination VMID is NOT proof that two migrations have different
/// VMware sources. Two plans referring to the same VMX or same 32-hex
/// VMware BIOS UUID must never independently prepare/shutdown a source.
/// No database, vCenter, ONTAP or Proxmox operation occurs here.
/// </summary>
public static class NativeQcow2SourceCollisionGuard
{
    public sealed record Identity(int QueueId, string? BiosUuid, string? AbsoluteVmxPath);

    public static void AssertUncontested(
        IReadOnlyCollection<Identity> planned,
        IReadOnlyCollection<Identity> allNonterminal)
    {
        ArgumentNullException.ThrowIfNull(planned);
        ArgumentNullException.ThrowIfNull(allNonterminal);
        foreach (var candidate in planned)
        {
            if (candidate.QueueId <= 0 ||
                string.IsNullOrWhiteSpace(candidate.AbsoluteVmxPath))
                throw new InvalidDataException("Migration source requires an immutable queue ID and VMX path.");
            var uuid = NormalizeRequired(candidate.BiosUuid);
            foreach (var other in allNonterminal)
            {
                if (other.QueueId == candidate.QueueId) continue;
                var otherPath = other.AbsoluteVmxPath;
                if (!string.IsNullOrWhiteSpace(otherPath) &&
                    string.Equals(candidate.AbsoluteVmxPath, otherPath,
                        StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        "Another active/queued migration owns this VMware VMX source path. Inspect and remove conflicting jobs before starting.");

                var otherUuid = TryNormalize(other.BiosUuid);
                if (otherUuid is not null &&
                    string.Equals(uuid, otherUuid, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        "Another active/queued migration owns this VMware BIOS UUID. Source may not be prepared or shut down twice.");
            }
        }
    }

    /// <summary>
    /// Pre-insert/pre-edit variant of AssertUncontested: a new queue row
    /// has no assigned positive queue ID yet. Existing VMX paths are
    /// compared ordinally because NFS datastore paths can be case-sensitive;
    /// a VMware BIOS UUID is compared after accepting only its standard
    /// hexadecimal separators. Treat an invalid supplied nonblank UUID as
    /// an admission conflict, never as proof of a different VMware guest.
    /// </summary>
    public static bool ConflictsWithExistingSource(
        string? candidateBiosUuid, string? candidateVmxPath,
        IReadOnlyCollection<Identity> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        var normalized = TryNormalize(candidateBiosUuid);
        if (!string.IsNullOrWhiteSpace(candidateBiosUuid) && normalized is null)
            return true;

        foreach (var other in existing)
        {
            if (!string.IsNullOrWhiteSpace(candidateVmxPath) &&
                !string.IsNullOrWhiteSpace(other.AbsoluteVmxPath) &&
                string.Equals(candidateVmxPath, other.AbsoluteVmxPath,
                    StringComparison.Ordinal))
                return true;
            if (normalized is not null &&
                string.Equals(normalized, TryNormalize(other.BiosUuid),
                    StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string NormalizeRequired(string? input) =>
        TryNormalize(input) ??
            throw new InvalidDataException(
                "Migration source lacks a valid full VMware BIOS UUID.");

    private static string? TryNormalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        // Do not strip arbitrary non-hex characters. Only VMware UUID
        // whitespace/hyphens/colon separators are permitted.
        var s = new string(input.Where(c =>
            c is not (' ' or '\t' or '\r' or '\n' or '-' or ':')).ToArray());
        if (s.Length != 32 || !s.All(Uri.IsHexDigit)) return null;
        return s.ToUpperInvariant();
    }
}
