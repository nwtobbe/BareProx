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

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Attempt-bound source OS proof for native Linux migration. Source evidence
/// comes from VMware Guest Operations before GuestPrep; destination identity
/// comes from read-only QEMU Guest Agent get-osinfo after boot.
/// A matching family alone is insufficient.
/// </summary>
public static class NativeQcow2SourceOsContinuityGuard
{
    public const string ReceiptStep = "NativeSourceOsAttestation";

    public sealed record Receipt(
        int QueueId, Guid AttemptId, string VcenterVmId,
        string SourceBiosUuid, string VerifiedRelease,
        long GuestProcessId, DateTimeOffset VerifiedAtUtc);

    public static void RequireSameWindowsRelease(string? source, string? destinationBuild)
    {
        string expected = source?.Trim() switch
        {
            "Windows Server 2016" => "14393",
            "Windows Server 2019" => "17763",
            "Windows Server 2022" => "20348",
            "Windows Server 2025" => "26100",
            _ => throw new InvalidDataException("Source Windows Server build was not independently verified.")
        };
        if (destinationBuild != expected)
            throw new InvalidDataException(
                "Windows destination build differs from its original VMware Server release.");
    }

    public static void RequireSameLinuxRelease(
        string? verifiedSourceRelease, string? destinationId,
        string? destinationVersionId)
    {
        if (string.IsNullOrWhiteSpace(verifiedSourceRelease) ||
            string.IsNullOrWhiteSpace(destinationId) ||
            string.IsNullOrWhiteSpace(destinationVersionId))
            throw new InvalidDataException("Linux native cutover requires source and destination release evidence.");

        var source = verifiedSourceRelease.Trim() switch
        {
            "Ubuntu 22.04 LTS" => ("ubuntu", "22.04"),
            "Ubuntu 24.04 LTS" => ("ubuntu", "24.04"),
            "Ubuntu 26.04 LTS" => ("ubuntu", "26.04"),
            "Debian 12" => ("debian", "12"),
            "Debian 13" => ("debian", "13"),
            "Rocky Linux 8" => ("rocky", "8"),
            "Rocky Linux 9" => ("rocky", "9"),
            "Rocky Linux 10" => ("rocky", "10"),

            "AlmaLinux 9" => ("almalinux", "9"),
            "AlmaLinux 10" => ("almalinux", "10"),
            "CentOS Stream 9" => ("centos", "9"),
            "CentOS Stream 10" => ("centos", "10"),
            "Red Hat Enterprise Linux 8" => ("rhel", "8"),
            "Red Hat Enterprise Linux 9" => ("rhel", "9"),
            "Red Hat Enterprise Linux 10" => ("rhel", "10"),
            _ => throw new InvalidDataException("Source release was not an attested supported Linux release.")
        };
        // Both source attestation and destination QGA permit a numeric minor
        // for RPM-based releases, including CentOS Stream 9 and 10.
        bool numericMinorAllowed = source.Item1 is "rocky" or "almalinux" or "centos" or "rhel";
        var version = destinationVersionId.Trim();
        if (destinationId.Trim() != source.Item1 ||
            !(numericMinorAllowed
                ? (version == source.Item2 ||
                    (version.StartsWith(source.Item2 + ".", StringComparison.Ordinal) &&
                     version[(source.Item2.Length + 1)..].Length > 0 &&
                     System.Linq.Enumerable.All(
                         version[(source.Item2.Length + 1)..], char.IsAsciiDigit)))
                : version == source.Item2))
            throw new InvalidDataException(
                "Destination Linux guest reports a different OS release from the VMware source prepared for this attempt.");
    }
}
