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

// BareProx — mechanical consolidation of NFS/ONTAP and native preflight helpers.
// Per-source namespace blocks preserve original using scopes and declarations.


// ===== OntapNfsLifVerifier.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Storage
{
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
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;


/// <summary>
/// Verifies that the NFS mount server is a data LIF for the exact owning SVM.
/// Requires a literal IP address: resolve DNS through an independently trusted
/// resolver before calling this method, never trust arbitrary hostname strings.
/// </summary>
public static class OntapNfsLifVerifier
{
    public static async Task VerifyAsync(
        HttpClient authenticatedOntap,
        string serverIp,
        Guid expectedSvm,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authenticatedOntap);
        if (!IPAddress.TryParse(serverIp, out var parsed) || expectedSvm == Guid.Empty)
            throw new InvalidOperationException("Verified literal NFS IP and SVM UUID required.");
        var address = Uri.EscapeDataString(parsed.ToString());
        using var response = await authenticatedOntap.GetAsync(
            $"network/ip/interfaces?ip.address={address}&svm.uuid={expectedSvm:D}&fields=ip.address,svm.uuid,enabled&max_records=100",
            ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!json.RootElement.TryGetProperty("records", out var records) ||
            records.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("ONTAP network interface response has no records.");

        foreach (var record in records.EnumerateArray())
        {
            var lif = record.GetProperty("ip").GetProperty("address").GetString();
            var svm = record.GetProperty("svm").GetProperty("uuid").GetString();
            if (IPAddress.TryParse(lif, out var actual) &&
                actual.Equals(parsed) && Guid.TryParse(svm, out var owner) &&
                owner == expectedSvm &&
                (!record.TryGetProperty("enabled", out var enabled) ||
                    enabled.ValueKind != JsonValueKind.False))
                return;
        }
        throw new NotSupportedException(
            "NFS server is not a verified data LIF on the expected ONTAP SVM.");
    }
}
}

// ===== OntapNfsMountDiscovery.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Storage
{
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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;


/// <summary>
/// Derives a trusted same-volume path mapping from host mountinfo and ONTAP REST.
/// The mountinfo must come from the actual Proxmox node that accesses both
/// source and destination files. Does not mount NFS on the BareProx server.
/// </summary>
public static class OntapNfsMountDiscovery
{
    public static async Task<VerifiedOntapVolumePathMap> DiscoverAsync(
        HttpClient authenticatedOntap,
        string ontapClusterIdentity,
        Guid expectedVolumeUuid,
        string trustedProxmoxMountInfo,
        string sourceAbsoluteFile,
        string destinationAbsolutePartialFile,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authenticatedOntap);
        if (string.IsNullOrWhiteSpace(ontapClusterIdentity) || expectedVolumeUuid == Guid.Empty)
            throw new ArgumentException("Expected ONTAP cluster and volume identities required.");

        var mounts = ProxmoxNfsMountEvidenceReader.Parse(trustedProxmoxMountInfo);
        var source = ProxmoxNfsMountEvidenceReader.ResolveMount(mounts, sourceAbsoluteFile);
        var destination = ProxmoxNfsMountEvidenceReader.ResolveMount(mounts, destinationAbsolutePartialFile);

        var src = await OntapVolumeJunctionVerifier.VerifyAsync(authenticatedOntap,
            expectedVolumeUuid, source.ExportPath, ct).ConfigureAwait(false);
        var dst = await OntapVolumeJunctionVerifier.VerifyAsync(authenticatedOntap,
            expectedVolumeUuid, destination.ExportPath, ct).ConfigureAwait(false);
        if (src.SvmUuid != dst.SvmUuid || src.VolumeUuid != dst.VolumeUuid)
            throw new NotSupportedException("Source and destination NFS exports are not the same ONTAP volume.");

        await OntapNfsLifVerifier.VerifyAsync(authenticatedOntap,
            source.NfsServer, src.SvmUuid, ct).ConfigureAwait(false);
        if (!string.Equals(source.NfsServer, destination.NfsServer, StringComparison.Ordinal))
            await OntapNfsLifVerifier.VerifyAsync(authenticatedOntap,
                destination.NfsServer, dst.SvmUuid, ct).ConfigureAwait(false);

        return new VerifiedOntapVolumePathMap(
            new VerifiedOntapVolumePathMap.ConfirmedMount(source.MountPoint,
                src.ExportDirectoryWithinVolume, src.VolumeUuid, ontapClusterIdentity),
            new VerifiedOntapVolumePathMap.ConfirmedMount(destination.MountPoint,
                dst.ExportDirectoryWithinVolume, dst.VolumeUuid, ontapClusterIdentity));
    }
}
}

// ===== OntapVolumeJunctionVerifier.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Storage
{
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
using System.Net.Http;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;


/// <summary>
/// Confirms the ONTAP volume UUID and NAS junction for a known exported NFS
/// path. The caller must independently verify that the NFS server address
/// belongs to this SVM/cluster (for example through trusted LIF discovery).
/// </summary>
public static class OntapVolumeJunctionVerifier
{
    public sealed record VerifiedVolume(Guid VolumeUuid, Guid SvmUuid,
        string JunctionPath, string ExportDirectoryWithinVolume);

    public static async Task<VerifiedVolume> VerifyAsync(
        HttpClient authenticatedOntap,
        Guid requestedVolumeUuid,
        string nfsExportPath,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authenticatedOntap);
        if (requestedVolumeUuid == Guid.Empty || string.IsNullOrWhiteSpace(nfsExportPath) ||
            !nfsExportPath.StartsWith('/'))
            throw new ArgumentException("Valid ONTAP volume UUID and absolute NFS export required.");
        using var response = await authenticatedOntap.GetAsync(
            $"storage/volumes/{requestedVolumeUuid:D}?fields=nas.path,svm.uuid", ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = json.RootElement;
        var actual = root.GetProperty("uuid").GetString();
        if (!Guid.TryParse(actual, out var volume) || volume != requestedVolumeUuid)
            throw new InvalidOperationException("ONTAP volume UUID lookup did not match requested identity.");
        var svmText = root.GetProperty("svm").GetProperty("uuid").GetString();
        if (!Guid.TryParse(svmText, out var svm) || svm == Guid.Empty)
            throw new InvalidOperationException("ONTAP returned no reliable owning SVM identity.");
        var junction = root.GetProperty("nas").GetProperty("path").GetString();
        if (string.IsNullOrWhiteSpace(junction) || !junction.StartsWith('/'))
            throw new InvalidOperationException("Volume has no active NAS junction.");
        junction = junction.TrimEnd('/');
        var export = nfsExportPath.TrimEnd('/');
        if (export != junction && !export.StartsWith(junction + "/", StringComparison.Ordinal))
            throw new NotSupportedException("NFS export is not beneath the expected volume junction.");

        var within = export == junction ? "" : export[(junction.Length + 1)..];
        if (within.Split('/').Any(x => x is "." or ".."))
            throw new InvalidOperationException("Untrusted NFS export path segments.");
        return new VerifiedVolume(volume, svm, junction, within);
    }
}
}

// ===== ProxmoxNfsMountEvidenceReader.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Storage
{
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


/// <summary>
/// Parses a Proxmox host's /proc/self/mountinfo text into NFS export evidence.
/// It does not establish ONTAP volume UUID ownership: a separate ONTAP REST
/// lookup MUST correlate the discovered export to the volume before cloning.
/// </summary>
public static class ProxmoxNfsMountEvidenceReader
{
    public sealed record NfsMount(string MountPoint, string NfsServer, string ExportPath,
        string Protocol);

    public static IReadOnlyList<NfsMount> Parse(string procMountInfo)
    {
        ArgumentNullException.ThrowIfNull(procMountInfo);
        var items = new List<NfsMount>();
        foreach (var line in procMountInfo.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var marker = line.IndexOf(" - ", StringComparison.Ordinal);
            if (marker < 0) continue;
            var left = line[..marker].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var right = line[(marker + 3)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (left.Length < 5 || right.Length < 2) continue;
            if (right[0] is not ("nfs" or "nfs4")) continue;
            var mount = Unescape(left[4]);
            var location = right[1];
            var sep = location.IndexOf(":/", StringComparison.Ordinal);
            if (sep < 1)
                throw new InvalidDataException("NFS mount has no exported server path.");
            var server = location[..sep];
            var export = Unescape(location[(sep + 1)..]);
            if (!mount.StartsWith('/') || !export.StartsWith('/') ||
                mount.Split('/').Any(x => x == "..") || export.Split('/').Any(x => x == ".."))
                throw new InvalidDataException("NFS mountinfo path is invalid.");
            items.Add(new NfsMount(mount.TrimEnd('/'), server, export, right[0]));
        }
        return items;
    }

    public static NfsMount ResolveMount(IReadOnlyList<NfsMount> mounts, string filePath)
    {
        ArgumentNullException.ThrowIfNull(mounts);
        if (string.IsNullOrWhiteSpace(filePath) || !filePath.StartsWith('/'))
            throw new ArgumentException("Absolute file path required.", nameof(filePath));
        var matches = mounts.Where(x => filePath.StartsWith(x.MountPoint + "/", StringComparison.Ordinal))
            .OrderByDescending(x => x.MountPoint.Length).ToArray();
        if (matches.Length == 0)
            throw new NotSupportedException("File is not located on an identified NFS mount.");
        return matches[0];
    }

    /// <summary>
    /// Require a disk descriptor on the exact verified NFS mount that owns
    /// the queued VMX. Do not accept a sibling export or nested mount just
    /// because its absolute path shares a prefix.
    /// ONTAP REST volume UUID ownership is checked separately by the caller.
    /// </summary>
    public static void RequireSourceDiskOnSameMount(
        IReadOnlyList<NfsMount> mounts, NfsMount verifiedVmxMount,
        string diskDescriptorPath)
    {
        ArgumentNullException.ThrowIfNull(verifiedVmxMount);
        var diskMount = ResolveMount(mounts, diskDescriptorPath);
        if (!string.Equals(diskMount.MountPoint,
                verifiedVmxMount.MountPoint, StringComparison.Ordinal) ||
            !string.Equals(diskMount.NfsServer,
                verifiedVmxMount.NfsServer, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(diskMount.ExportPath,
                verifiedVmxMount.ExportPath, StringComparison.Ordinal) ||
            !string.Equals(diskMount.Protocol,
                verifiedVmxMount.Protocol, StringComparison.Ordinal))
            throw new NotSupportedException(
                "Native migration requires every queued VMDK on the " +
                "same verified NFS mount/export as its VMware VMX.");
    }

    private static string Unescape(string path) =>
        path.Replace("\\040", " ", StringComparison.Ordinal)
            .Replace("\\011", "\t", StringComparison.Ordinal)
            .Replace("\\012", "\n", StringComparison.Ordinal)
            .Replace("\\134", "\\", StringComparison.Ordinal);
}
}

// ===== ProxmoxMountInfoFetcher.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Storage
{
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
using Renci.SshNet;


/// <summary>
/// Retrieves kernel mount evidence on the selected Proxmox node using the
/// existing SSH.NET dependency. Never attempts to mount/unmount NFS.
/// </summary>
public static class ProxmoxMountInfoFetcher
{
    private const int MaxMountInfoCharacters = 4 * 1024 * 1024;

    public static string ReadFromConnectedProxmox(SshClient connectedSsh)
    {
        ArgumentNullException.ThrowIfNull(connectedSsh);
        if (!connectedSsh.IsConnected)
            throw new InvalidOperationException("Proxmox SSH client is not connected.");
        using var command = connectedSsh.CreateCommand("/bin/cat /proc/self/mountinfo");
        command.CommandTimeout = TimeSpan.FromSeconds(30);
        var text = command.Execute();
        if (command.ExitStatus != 0 || string.IsNullOrWhiteSpace(text) ||
            text.Length > MaxMountInfoCharacters)
            throw new IOException("Could not retrieve bounded NFS mount evidence from Proxmox.");
        if (ProxmoxNfsMountEvidenceReader.Parse(text).Count == 0)
            throw new NotSupportedException("Proxmox reported no NFS mounts suitable for ONTAP cloning.");
        return text;
    }
}
}

// ===== VerifiedOntapVolumePathMap.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Storage
{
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


/// <summary>
/// Fail-closed translation between a Proxmox NFS mount and a confirmed ONTAP
/// volume-relative path. A mount declaration is only trusted after an external
/// discovery step has confirmed its NFS export, ONTAP cluster and volume UUID.
/// Never infer this relation from similar-looking path strings.
/// </summary>
public sealed class VerifiedOntapVolumePathMap
{
    public sealed record ConfirmedMount(
        string ProxmoxMountRoot,
        string OntapVolumeRelativeDirectory,
        Guid OntapVolumeUuid,
        string OntapClusterIdentity);

    private readonly ConfirmedMount _source;
    private readonly ConfirmedMount _destination;

    public VerifiedOntapVolumePathMap(ConfirmedMount source, ConfirmedMount destination)
    {
        _source = Validate(source);
        _destination = Validate(destination);
        if (_source.OntapVolumeUuid != _destination.OntapVolumeUuid ||
            !string.Equals(_source.OntapClusterIdentity, _destination.OntapClusterIdentity,
                StringComparison.Ordinal))
            throw new NotSupportedException(
                "Native ONTAP file-range cloning requires proven source/destination ownership of the same volume.");
    }

    public Guid VolumeUuid => _source.OntapVolumeUuid;

    public string MapSourceFile(string absoluteProxmoxPath) =>
        Map(_source, absoluteProxmoxPath);

    public string MapSourceSnapshotFile(string absoluteProxmoxPath, string snapshotName)
    {
        _ = MapSourceFile(absoluteProxmoxPath);
        if (string.IsNullOrEmpty(snapshotName) || snapshotName.Length > 128 ||
            snapshotName.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')))
            throw new InvalidDataException("Invalid ONTAP readback snapshot name.");

        var root = _source.ProxmoxMountRoot;
        var source = CanonicalAbsolute(absoluteProxmoxPath);
        return root + "/.snapshot/" + snapshotName + source[root.Length..];
    }

    public string MapDestinationFile(string absoluteProxmoxPath) =>
        Map(_destination, absoluteProxmoxPath);

    private static ConfirmedMount Validate(ConfirmedMount? mount)
    {
        if (mount is null || mount.OntapVolumeUuid == Guid.Empty ||
            string.IsNullOrWhiteSpace(mount.OntapClusterIdentity))
            throw new ArgumentException("A discovered ONTAP cluster and volume UUID are required.");
        var root = CanonicalAbsolute(mount.ProxmoxMountRoot);
        if (root == "/")
            throw new ArgumentException("Filesystem root is not a valid trusted mount.");
        var relative = CanonicalRelative(mount.OntapVolumeRelativeDirectory, allowEmpty: true);
        return mount with { ProxmoxMountRoot = root, OntapVolumeRelativeDirectory = relative };
    }

    private static string Map(ConfirmedMount mount, string file)
    {
        var full = CanonicalAbsolute(file);
        if (!full.StartsWith(mount.ProxmoxMountRoot + "/", StringComparison.Ordinal))
            throw new InvalidOperationException("Physical file is outside the verified ONTAP-backed mount.");
        var suffix = full[(mount.ProxmoxMountRoot.Length + 1)..];
        return CanonicalRelative(string.IsNullOrEmpty(mount.OntapVolumeRelativeDirectory)
            ? suffix : mount.OntapVolumeRelativeDirectory + "/" + suffix, allowEmpty: false);
    }

    private static string CanonicalAbsolute(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith('/') ||
            value.Contains('\\') || value.Contains('\0'))
            throw new ArgumentException("An absolute POSIX path is required.");
        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or ".."))
            throw new InvalidDataException("Dot segments are prohibited in trusted file paths.");
        return "/" + string.Join("/", parts);
    }

    private static string CanonicalRelative(string value, bool allowEmpty)
    {
        if (value is null || value.StartsWith('/') || value.Contains('\\') ||
            value.Contains('\0'))
            throw new ArgumentException("A volume-relative path is required.");
        if (value.Length == 0 && allowEmpty) return "";
        var parts = value.Split('/');
        if (parts.Any(p => p is "" or "." or ".."))
            throw new InvalidDataException("Noncanonical ONTAP file path.");
        return string.Join("/", parts);
    }
}
}
