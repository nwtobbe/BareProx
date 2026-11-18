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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BareProx.Models;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Deterministic Windows-native staging input builder. Mirrors the current
/// legacy automated GuestPrep file inventory and its index-preserving
/// source-MAC -> destination-MAC JSON contract, without starting the
/// active legacy worker or uploading/modifying any guest files.
///
/// A future exclusive native staging owner must independently prove exact
/// vCenter VM identity, OS version, snapshot-chain stability and source NIC
/// identity before using this output. This class is not registered or used
/// by the current staging controller.
/// </summary>
public static class NativeQcow2WindowsPayloadManifestBuilder
{
    /// <summary>Folder under wwwroot/downloads with the Server 2012 R2 guest scripts.</summary>
    internal const string Windows2012R2Folder = "windows2012r2";

    public sealed record FileAsset(
        string LocalPath, string GuestRelativePath,
        long FileLengthBytes, string Sha256);

    public sealed record Prepared(
        IReadOnlyList<FileAsset> Files,
        byte[] MacMapJson,
        IReadOnlyDictionary<string, string> GuestSha256Manifest,
        string VerifiedWindowsRelease);

    private sealed record MacMapRow(string SourceMac, string DestinationMac);

    internal static string ResolveDriverSet(string verifiedGuestOsRelease) => verifiedGuestOsRelease.Trim() switch
    {
        "Windows Server 2012 R2" => "2k12R2",
        "Windows Server 2016" => "2k16",
        "Windows Server 2019" => "2k19",
        "Windows Server 2022" => "2k22",
        "Windows Server 2025" => "2k25",
        _ => throw new NotSupportedException(
            "Native automated GuestPrep supports verified Windows Server 2012 R2, 2016, 2019, 2022 and 2025 only.")
    };

    public static Prepared Build(
        string webRootPath, string verifiedGuestOsRelease,
        IReadOnlyList<VmxNicDto> verifiedSourceNics,
        string queuedDestinationNicsJson, string? resolvedDriverSet = null)
    {
        if (string.IsNullOrWhiteSpace(webRootPath) ||
            string.IsNullOrWhiteSpace(verifiedGuestOsRelease))
            throw new InvalidDataException("Windows staging needs a trusted local asset root and verified guest release.");
        ArgumentNullException.ThrowIfNull(verifiedSourceNics);
        if (verifiedSourceNics.Count is < 1 or > 32 ||
            string.IsNullOrWhiteSpace(queuedDestinationNicsJson))
            throw new InvalidDataException("Windows staging needs complete source and destination NIC inventory.");

        // Match the existing legacy automated Windows staging support floor.
        // A VMware guestOS family hint alone is NOT a verified Windows
        // release. The future exclusive dispatcher owns that verification.
        var legacy = verifiedGuestOsRelease.Trim() == "Windows Server 2012 R2";
        var expectedDriver = ResolveDriverSet(verifiedGuestOsRelease);
        if (resolvedDriverSet is not null && resolvedDriverSet != expectedDriver)
            throw new InvalidDataException("Saved Windows driver set does not match the verified release.");
        var driver = resolvedDriverSet ?? expectedDriver;

        using var nics = JsonDocument.Parse(queuedDestinationNicsJson);
        if (nics.RootElement.ValueKind != JsonValueKind.Array ||
            nics.RootElement.GetArrayLength() != verifiedSourceNics.Count)
            throw new InvalidDataException("Windows NIC mapping counts differ.");
        var rows = new List<MacMapRow>(verifiedSourceNics.Count);
        var sourceAddresses = new HashSet<string>(StringComparer.Ordinal);
        var targetAddresses = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < verifiedSourceNics.Count; i++)
        {
            var nic = nics.RootElement[i];
            if (nic.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid queued Windows target NIC object.");
            string? target = null;
            foreach (var property in nic.EnumerateObject())
            {
                if (!property.Name.Equals("Mac", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (target is not null || property.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Duplicate or malformed queued target MAC.");
                target = property.Value.GetString();
            }
            var source = CanonicalMac(verifiedSourceNics[i]?.Mac);
            var destination = CanonicalMac(target);
            if (!sourceAddresses.Add(source) || !targetAddresses.Add(destination))
                throw new InvalidDataException("Duplicate source or target Windows network interface.");
            rows.Add(new MacMapRow(source, destination));
        }

        // The exact JSON property names and ordering match the existing
        // AutomatedGuestStageService output: SourceMac / DestinationMac.
        var mapBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rows));
        if (mapBytes.LongLength is < 2 or > 65536)
            throw new InvalidDataException("Windows GuestPrep MAC map is invalid or too large.");

        var downloads = Path.GetFullPath(Path.Combine(webRootPath, "downloads"));
        var files = new List<FileAsset>(6);
        var manifest = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string relative, string guestRelative)
        {
            var local = Path.GetFullPath(Path.Combine(downloads, relative));
            var baseWithSeparator = downloads.TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!local.StartsWith(baseWithSeparator,
                    OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal))
                throw new InvalidDataException("Native GuestPrep source asset path escapes downloads.");
            var info = new FileInfo(local);
            if (!info.Exists || info.Length <= 0 || info.Length > 2L * 1024 * 1024 * 1024)
                throw new FileNotFoundException("Required Windows GuestPrep asset is missing, empty or oversized.", local);
            using var data = File.OpenRead(local);
            var digest = Convert.ToHexString(SHA256.HashData(data));
            files.Add(new FileAsset(local, guestRelative, info.Length, digest));
            manifest.Add(guestRelative, digest);
        }

        // Server 2012 R2 has its own GuestPrep edition (PowerShell 4.0) under
        // downloads/windows2012r2. It is staged under the same guest name, so
        // every guest path stays the same for both routes.
        foreach (var name in WindowsGuestPrepPayload.ScriptNames)
            Add(legacy ? Path.Combine(Windows2012R2Folder, name) : name, name);
        if (legacy)
            Add(Path.Combine(Windows2012R2Folder, NativeQcow2WindowsStagedPayloadGuard.LegacyScript),
                NativeQcow2WindowsStagedPayloadGuard.LegacyScript);
        if (legacy)
            Add(Path.Combine("virtio-old", "virtio-win-guest-tools.exe"), "virtio-win-guest-tools.exe");
        else
        {
            Add(Path.Combine("virtio", "virtio-win-gt-x64.msi"), "virtio-win-gt-x64.msi");
            Add(Path.Combine("virtio", "guest-agent", "qemu-ga-x86_64.msi"), "qemu-ga-x86_64.msi");
        }
        foreach (var extension in new[] { "inf", "sys", "cat" })
        {
            var name = "vioscsi." + extension;
            Add(Path.Combine("virtio", "vioscsi", driver, "amd64", name),
                @"vioscsi\" + name);
        }
        manifest.Add("mac-table.json", Convert.ToHexString(SHA256.HashData(mapBytes)));
        _ = NativeQcow2WindowsStagedPayloadGuard.ValidateManifest(manifest, legacy);
        return new Prepared(files, mapBytes, manifest, verifiedGuestOsRelease.Trim());
    }

    private static string CanonicalMac(string? input)
    {
        var digits = (input ?? "").Trim()
            .Replace(":", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .ToUpperInvariant();
        if (digits.Length != 12 || !digits.All(Uri.IsHexDigit))
            throw new InvalidDataException("Windows network MAC must have twelve hexadecimal digits.");
        return string.Join(":", Enumerable.Range(0, 6)
            .Select(i => digits.Substring(i * 2, 2)));
    }
}
