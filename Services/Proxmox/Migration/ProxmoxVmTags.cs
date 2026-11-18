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
using System.Text.RegularExpressions;

namespace BareProx.Services.Proxmox.Migration;

internal static class ProxmoxVmTags
{
    public const int MaxLength = 4096;
    private static readonly Regex Tag = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.+\-]*\z",
        RegexOptions.CultureInvariant);

    public static bool IsValid(string tag) => tag.Length <= MaxLength && Tag.IsMatch(tag);

    public static string? Normalize(string? value)
    {
        if (value is null) return null;
        if (value.Length > MaxLength)
            throw new InvalidDataException("Proxmox tags exceed 4096 characters.");
        if (string.IsNullOrWhiteSpace(value)) return null;
        var tags = value.Split(';', StringSplitOptions.TrimEntries);
        if (tags.Any(tag => !IsValid(tag)))
            throw new InvalidDataException("Proxmox tags must start with a letter, digit or underscore and use only letters, digits, underscores, hyphens, plus signs or dots.");
        return string.Join(';', tags.Distinct(StringComparer.Ordinal));
    }
}

public sealed record ProxmoxTagColor(string Background, string? Foreground);

/// <summary>Effective tag choices for the configured Proxmox API identity.</summary>
public sealed record ProxmoxTagPolicy(
    string Mode, bool CanCreate, bool CaseSensitive, bool Alphabetical,
    string[] Tags, string[] RegisteredTags,
    System.Collections.Generic.Dictionary<string, ProxmoxTagColor> Colors)
{
    public string? Validate(string? value)
    {
        var normalized = ProxmoxVmTags.Normalize(value);
        if (normalized is null) return null;
        if (Mode == "none")
            throw new InvalidDataException("Tags are disabled by the destination cluster's user tag policy.");
        var comparer = CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var tags = new System.Collections.Generic.List<string>();
        foreach (var tag in normalized.Split(';').Distinct(comparer))
        {
            if (RegisteredTags.Contains(tag, comparer))
                throw new InvalidDataException($"Proxmox tag '{tag}' is registered for administrator use and is not allowed by BareProx user tag policy.");
            // Permission checks use the exact catalog spelling, before PVE
            // lowercases and deduplicates tags in case-insensitive mode.
            var allowed = Tags.FirstOrDefault(t => StringComparer.Ordinal.Equals(t, tag))
                ?? Tags.FirstOrDefault(t => comparer.Equals(t, tag));
            if ((Mode != "free" || !CanCreate) && allowed is null)
                throw new InvalidDataException($"Proxmox tag '{tag}' is not allowed by the destination cluster's tag policy.");
            tags.Add(allowed ?? (CaseSensitive ? tag : tag.ToLowerInvariant()));
        }
        if (Alphabetical) tags.Sort(comparer);
        return string.Join(';', tags);
    }
}
