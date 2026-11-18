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

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BareProx.Services.Migration.OntapNative;
using Renci.SshNet;

namespace BareProx.Services.Restore;

/// <summary>
/// Resolve only snapshot-free, single, zero-offset flat VMDKs. A descriptor
/// is never allowed to resolve its absolute VMware path against live storage
/// while restoring. All file reads are confined to the verified backup view.
/// </summary>
internal static class RetainedVmdkBackupLayout
{
    private static readonly Regex DiskKey = new(
        @"^(?:(?:ide|sata|scsi|virtio|efidisk|tpmstate|unused)\d+|vmstate)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SafeName = new(@"^[A-Za-z0-9_][A-Za-z0-9_.-]*\z",
        RegexOptions.CultureInvariant);

    internal sealed record Disk(string Storage, string Name);
    internal sealed record Flat(string Descriptor, string RelativeExtent, long Bytes, string Text);
    internal static bool HasVmdk(string config) =>
        ReadReferences(config).Any(x => x.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase));

    private static string[] ReadReferences(string config)
    {
        using var json = JsonDocument.Parse(config);
        var root = json.RootElement;
        var sections = new List<JsonElement> { root.TryGetProperty("config", out var current)
            ? current : root.GetProperty("data") };
        if (root.TryGetProperty("snapshots", out var snapshots))
            sections.AddRange(snapshots.EnumerateObject().Select(x => x.Value));
        return sections.SelectMany(section => section.EnumerateObject())
            .Where(p => DiskKey.IsMatch(p.Name) && p.Value.ValueKind == JsonValueKind.String)
            .Select(p => p.Value.GetString()!)
            .Where(v => !v.Split(',').Contains("media=cdrom", StringComparer.OrdinalIgnoreCase) ||
                v.Contains("cloudinit", StringComparison.OrdinalIgnoreCase))
            .Select(v => v.Split(',', 2)[0])
            .Select(v => v.StartsWith("file=", StringComparison.Ordinal) ? v[5..] : v)
            .Where(v => v != "none").Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static Disk[] ReadDisks(string config, int vmid)
    {
        return ReadReferences(config).Select(reference =>
        {
            var match = Regex.Match(reference, $@"^([A-Za-z0-9_.-]+):{vmid}/([A-Za-z0-9_][A-Za-z0-9_.-]*)\z",
                RegexOptions.CultureInvariant);
            if (!match.Success)
                throw new InvalidDataException("Retained VMDK backup requires every disk to be a file in the VM image directory.");
            return new Disk(match.Groups[1].Value, match.Groups[2].Value);
        }).ToArray();
    }

    internal static void RequireNoSnapshotSections(string config)
    {
        using var json = JsonDocument.Parse(config);
        var root = json.RootElement;
        var current = root.TryGetProperty("config", out var c) ? c : root.GetProperty("data");
        if (root.TryGetProperty("snapshots", out var snapshots) && snapshots.EnumerateObject().Any() ||
            current.TryGetProperty("args", out _) || current.TryGetProperty("parent", out _))
            throw new NotSupportedException("Retained flat VMDK backup/restore does not support Proxmox snapshot sections, pending configuration or custom QEMU arguments.");
    }

    internal static async Task<long> RequireFileAsync(SshClient ssh, string mount, string path, CancellationToken ct,
        string? snapshotView = null)
    {
        // Callers have already verified the datastore mount against the ONTAP
        // volume. Only InspectAsync supplies a specific, selected snapshot view.
        var view = snapshotView ?? mount;
        var snapshotPrefix = mount + "/.snapshot/";
        string? snapshotName = null;
        if (!string.Equals(view, mount, StringComparison.Ordinal))
        {
            if (!view.StartsWith(snapshotPrefix, StringComparison.Ordinal) ||
                !SafeName.IsMatch(view[snapshotPrefix.Length..]))
                throw new InvalidDataException($"Invalid selected ONTAP snapshot view '{view}'.");
            snapshotName = view[snapshotPrefix.Length..];
        }
        if (!path.StartsWith(view + "/", StringComparison.Ordinal))
            throw new InvalidDataException($"File '{path}' is outside the verified backup view '{view}'.");

        var q = RestoreService.QuoteRestoreArg(path);
        var result = await RestoreService.RunRestoreCommandAsync(ssh,
            $"test -f {q} || {{ echo 'Backup file missing or not a regular file' >&2; exit 1; }}; " +
            $"test ! -L {q} || {{ echo 'Backup file is a symbolic link' >&2; exit 1; }}; " +
            $"test \"$(realpath -e -- {q})\" = {q} || {{ echo 'Backup file canonical path differs from expected path' >&2; exit 1; }}; " +
            $"findmnt -n -o TARGET -T {q} && stat -c %s -- {q}", ct);
        var lines = result.Split('\n', StringSplitOptions.TrimEntries);
        if (lines.Length != 2 ||
            !long.TryParse(lines[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size <= 0)
            throw new InvalidDataException($"Could not verify mount and size of backup file '{path}'.");

        var target = lines[0];
        if (string.Equals(target, mount, StringComparison.Ordinal))
            return size;

        // ONTAP NFS may automount .snapshot/<name> as its own NFS mount.
        // A matching path alone is insufficient: require the same NFS server
        // and exactly the parent export plus /.snapshot/<selected-name>.
        if (snapshotName == null || !string.Equals(target, view, StringComparison.Ordinal))
            throw new InvalidDataException($"Backup file '{path}' is on unexpected mount '{target}' (expected '{mount}' or selected view '{view}').");

        var sources = await RestoreService.RunRestoreCommandAsync(ssh,
            $"findmnt -rn -o FSTYPE,SOURCE --mountpoint {RestoreService.QuoteRestoreArg(mount)} && " +
            $"findmnt -rn -o FSTYPE,SOURCE -T {q}", ct);
        var sourceLines = sources.Split('\n', StringSplitOptions.TrimEntries);
        var parent = sourceLines.Length == 2 ? Regex.Match(sourceLines[0], @"^nfs4? (.+):(/.*)$") : Match.Empty;
        var snapshot = sourceLines.Length == 2 ? Regex.Match(sourceLines[1], @"^nfs4? (.+):(/.*)$") : Match.Empty;
        if (!parent.Success || !snapshot.Success ||
            !string.Equals(parent.Groups[1].Value.Trim('[', ']'), snapshot.Groups[1].Value.Trim('[', ']'),
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(snapshot.Groups[2].Value, parent.Groups[2].Value.TrimEnd('/') + "/.snapshot/" + snapshotName,
                StringComparison.Ordinal))
            throw new InvalidDataException($"Backup file '{path}' is on a snapshot submount whose NFS source does not match the verified datastore and selected snapshot.");

        return size;
    }

    internal static async Task<Flat[]> InspectAsync(SshClient ssh, string mount, string view,
        string originalRoot, string config, int vmid, string storage, CancellationToken ct)
    {
        var disks = ReadDisks(config, vmid);
        if (disks.Length == 0 || disks.Any(d => d.Storage != storage))
            throw new InvalidDataException("Retained VMDK backup requires all configured disks on one verified ONTAP datastore.");
        var imageDir = $"images/{vmid}";
        var flats = new List<Flat>();
        foreach (var disk in disks.Where(d => d.Name.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase)))
        {
            string path = $"{view}/{imageDir}/{disk.Name}";
            long bytes = await RequireFileAsync(ssh, mount, path, ct, view);
            var magic = await RestoreService.RunRestoreCommandAsync(ssh,
                $"head -c 4 -- {RestoreService.QuoteRestoreArg(path)} | od -An -tx1 | tr -d ' \\n'", ct);
            if (magic == "4b444d56") // sparse VMDK container, not a retained text descriptor
            {
                using var info = JsonDocument.Parse(await RestoreService.RunRestoreCommandAsync(ssh,
                    $"qemu-img info -f vmdk --output=json -- {RestoreService.QuoteRestoreArg(path)}", ct));
                var extents = info.RootElement.GetProperty("format-specific").GetProperty("data").GetProperty("extents");
                if (info.RootElement.TryGetProperty("backing-filename", out _) || extents.GetArrayLength() != 1 ||
                    extents[0].GetProperty("filename").GetString() != path)
                    throw new InvalidDataException("VMDK container has external backing files that cannot be certified.");
                continue;
            }
            if (bytes > 65536)
                throw new InvalidDataException("Unsupported VMDK descriptor/container.");
            var text = await RestoreService.RunRestoreCommandAsync(ssh,
                $"cat -- {RestoreService.QuoteRestoreArg(path)}", ct);
            var descriptor = VmdkDescriptorMetadataReader.Parse(text, allowUnpaddedQemuCid: true,
                requireExplicitFlatOffset: true);
            if (!descriptor.CreateType.Equals("monolithicFlat", StringComparison.OrdinalIgnoreCase) ||
                descriptor.ParentCid is not null || descriptor.Extents.Count != 1 ||
                descriptor.Extents[0] is not { Type: "FLAT", FlatOffsetSectors: 0 } extent)
                throw new NotSupportedException("Only parentless, single, zero-offset monolithic flat VMDKs are supported.");
            string relative;
            if (extent.File.StartsWith(originalRoot + "/", StringComparison.Ordinal))
                relative = extent.File[(originalRoot.Length + 1)..];
            else if (!extent.File.StartsWith('/') && !extent.File.Contains('/'))
                relative = imageDir + "/" + extent.File;
            else
                throw new InvalidDataException("The VMDK extent is outside the verified original datastore.");
            if (relative.Split('/').Any(part => part is "" or "." or ".." or ".snapshot" ||
                part.Any(ch => char.IsControl(ch) || ch is '\\' or '"')) ||
                !relative.EndsWith("-flat.vmdk", StringComparison.OrdinalIgnoreCase) ||
                relative == imageDir + "/" + disk.Name ||
                disks.Any(other => relative == imageDir + "/" + other.Name))
                throw new InvalidDataException("The VMDK extent has an unsafe path or is itself a configured disk.");
            if (await RequireFileAsync(ssh, mount, view + "/" + relative, ct, view) != descriptor.VirtualBytes ||
                flats.Any(other => other.RelativeExtent == relative))
                throw new InvalidDataException("The flat extent length differs from the virtual size, or is shared by multiple disks.");
            flats.Add(new Flat(disk.Name, relative, descriptor.VirtualBytes, text));
        }
        if (flats.Count != 0)
        {
            RequireNoSnapshotSections(config);
            foreach (var disk in disks)
            {
                var path = $"{view}/{imageDir}/{disk.Name}";
                await RequireFileAsync(ssh, mount, path, ct, view);
                if (disk.Name.EndsWith(".qcow2", StringComparison.OrdinalIgnoreCase))
                {
                    using var info = JsonDocument.Parse(await RestoreService.RunRestoreCommandAsync(ssh,
                        $"qemu-img info -f qcow2 --output=json -- {RestoreService.QuoteRestoreArg(path)}", ct));
                    if (info.RootElement.TryGetProperty("backing-filename", out _) ||
                        info.RootElement.GetProperty("format-specific").GetProperty("data").TryGetProperty("data-file", out _))
                        throw new InvalidDataException("A retained VMDK VM has another disk with unsupported external backing data.");
                }
            }
        }
        return flats.ToArray();
    }

    internal static string Rewrite(Flat disk, string localFile)
    {
        if (!SafeName.IsMatch(localFile)) throw new InvalidDataException("Unsafe local extent filename.");
        // Parse the exact replacement as well, rather than trusting a regex
        // to have found the one extent declaration in the validated descriptor.
        var text = Regex.Replace(disk.Text, @"(?im)^\s*RW\s+\d+\s+FLAT\s+""[^""]+""\s+0\s*$",
            $"RW {disk.Bytes / 512} FLAT \"{localFile}\" 0");
        var parsed = VmdkDescriptorMetadataReader.Parse(text, allowUnpaddedQemuCid: true,
            requireExplicitFlatOffset: true);
        if (parsed.Extents.Count != 1 || parsed.Extents[0].File != localFile ||
            parsed.VirtualBytes != disk.Bytes || parsed.ParentCid is not null)
            throw new InvalidDataException("The rewritten descriptor does not reference its restored extent.");
        return text + "\n";
    }
}
