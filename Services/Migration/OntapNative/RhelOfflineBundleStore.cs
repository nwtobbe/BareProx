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
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.OntapNative;

// Private, instance-wide operator-supplied assets. The /data mount survives
// deployment; no public static-file exposure or reliance on the upload name.
internal static class RhelOfflineBundleStore
{
    internal const long MaxArchiveBytes = 512L * 1024 * 1024;
    private const int MaxMetadataBytes = 128 * 1024;
    private const int MaxPackages = 512;
    private static readonly string Root = Path.Combine("/data", "linux-offline", "rhel");
    private static readonly Regex RpmName = new(
        @"^[A-Za-z0-9][A-Za-z0-9._+%~\-]{0,230}\.(?:x86_64|noarch)\.rpm$",
        RegexOptions.CultureInvariant);
    private static readonly Regex Checksum = new(
        @"^([a-fA-F0-9]{64})  (.+)$", RegexOptions.CultureInvariant);

    internal static string ArchivePath(string release)
    {
        if (release is not ("8" or "9" or "10"))
            throw new InvalidDataException("Select RHEL 8, 9 or 10.");
        return Path.Combine(Root, release + ".zip");
    }

    // Verify-time bundle presence check, not a substitute for validating
    // the ZIP and its RPM inventory again during actual guest preparation.
    internal static bool HasUploadedBundle(string release)
    {
        try
        {
            var file = new FileInfo(ArchivePath(release));
            return file.Exists && file.Length > 0 && file.Length <= MaxArchiveBytes &&
                (File.GetAttributes(Root) & FileAttributes.ReparsePoint) == 0 &&
                (file.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static string? VerifiedRhelMajor(string? release) => release switch
    {
        "Red Hat Enterprise Linux 8" => "8",
        "Red Hat Enterprise Linux 9" => "9",
        "Red Hat Enterprise Linux 10" => "10",
        _ => null
    };

    internal sealed class Extracted(string directoryPath) : IDisposable
    {
        internal string DirectoryPath { get; } = directoryPath;
        public void Dispose()
        {
            try { Directory.Delete(DirectoryPath, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Atomic publication of one validated ZIP. Readers open a stable file
    // handle, so replacing a bundle never changes an in-flight extraction.
    internal static async Task SaveAsync(string release, Stream input, CancellationToken ct,
        Action<long>? copied = null, Action? validating = null)
    {
        var destination = ArchivePath(release);
        Directory.CreateDirectory(Root);
        if ((File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid private bundle storage.");
        var temporary = Path.Combine(Root, "." + Guid.NewGuid().ToString("N") + ".upload");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await CopyBoundedAsync(input, output, MaxArchiveBytes, ct, copied).ConfigureAwait(false);

            validating?.Invoke();

            await using (var archive = File.OpenRead(temporary))
            using (var verified = await ExtractAsync(archive, release, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    // Caller holds the shared acquisition/upload/delete gate. Only this fixed
    // release archive is removed; already opened readers retain their handle.
    internal static bool Remove(string release, long expectedTicks, long expectedBytes)
    {
        string path = ArchivePath(release);
        if (!Directory.Exists(Root)) return false;
        if ((File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid private bundle storage.");
        var file = new FileInfo(path);
        if (!file.Exists) return false;
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0 ||
            file.LastWriteTimeUtc.Ticks != expectedTicks || file.Length != expectedBytes)
            throw new InvalidDataException("Bundle changed. Refresh before removing.");
        File.Delete(path);
        return true;
    }

    internal static async Task<Extracted?> OpenAsync(string release, CancellationToken ct)
    {
        var path = ArchivePath(release);
        if (!File.Exists(path)) return null;
        if ((File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid private bundle storage.");
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        return await ExtractAsync(input, release, ct).ConfigureAwait(false);
    }

    private static async Task<Extracted> ExtractAsync(Stream input, string release, CancellationToken ct)
    {
        _ = ArchivePath(release);
        if (input.Length is <= 0 or > MaxArchiveBytes)
            throw new InvalidDataException("Bundle ZIP exceeds the allowed size or is empty.");
        var folder = Directory.CreateTempSubdirectory("bareprox-rhel-");
        var extracted = new Extracted(folder.FullName);
        try
        {
            using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count is < 3 or > MaxPackages + 2)
                throw new InvalidDataException("Bundle must contain RPMs, bundle.properties and SHA256SUMS.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var name = entry.FullName;
                bool metadata = name is "bundle.properties" or "SHA256SUMS";
                // Only flat, regular files; do not extract caller-supplied paths.
                if ((!metadata && !RpmName.IsMatch(name)) || !names.Add(name) ||
                    entry.Length <= 0 || entry.Length > (metadata ? MaxMetadataBytes : MaxArchiveBytes) ||
                    ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new InvalidDataException("Bundle contains an invalid or duplicate entry.");
                total = checked(total + entry.Length);
                if (total > MaxArchiveBytes)
                    throw new InvalidDataException("Expanded bundle exceeds 512 MiB.");
                await using var source = entry.Open();
                await using var output = new FileStream(Path.Combine(folder.FullName, name),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var copied = await CopyBoundedAsync(source, output, entry.Length, ct).ConfigureAwait(false);
                if (copied != entry.Length)
                    throw new InvalidDataException("Bundle entry length is incorrect.");
            }

            if (!names.Contains("bundle.properties") || !names.Contains("SHA256SUMS"))
                throw new InvalidDataException("Missing bundle metadata.");
            var props = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in await File.ReadAllLinesAsync(Path.Combine(folder.FullName, "bundle.properties"), ct))
            {
                var separator = line.IndexOf('=');
                if (separator <= 0 || !props.TryAdd(line[..separator], line[(separator + 1)..]))
                    throw new InvalidDataException("Invalid bundle properties.");
            }
            bool Is(string key, string value) => props.TryGetValue(key, out var actual) && actual == value;
            if (!Is("format", "bareprox-linux-offline-v1") || !Is("distro", "rhel") ||
                !Is("release", release) || !Is("architecture", "x86_64") || !Is("manager", "dnf"))
                throw new InvalidDataException("Bundle metadata must match the selected RHEL release and architecture.");

            var expected = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in await File.ReadAllLinesAsync(Path.Combine(folder.FullName, "SHA256SUMS"), ct))
            {
                var match = Checksum.Match(line);
                if (!match.Success || !RpmName.IsMatch(match.Groups[2].Value) ||
                    !expected.TryAdd(match.Groups[2].Value, match.Groups[1].Value.ToUpperInvariant()))
                    throw new InvalidDataException("Invalid SHA256SUMS entry.");
            }
            var actualFiles = Directory.EnumerateFiles(folder.FullName)
                .Select(p => Path.GetFileName(p)!).Where(n => RpmName.IsMatch(n))
                .ToHashSet(StringComparer.Ordinal);
            if (expected.Count is < 1 or > MaxPackages || !actualFiles.SetEquals(expected.Keys) ||
                !expected.Keys.Any(n => n.StartsWith("qemu-guest-agent-", StringComparison.Ordinal) &&
                    n.EndsWith(".x86_64.rpm", StringComparison.Ordinal)))
                throw new InvalidDataException("Bundle RPM inventory does not match SHA256SUMS or lacks QEMU Guest Agent.");

            foreach (var (name, hash) in expected)
            {
                await using var rpm = File.OpenRead(Path.Combine(folder.FullName, name));
                var magic = new byte[4];
                await rpm.ReadExactlyAsync(magic, ct).ConfigureAwait(false);
                if (!magic.AsSpan().SequenceEqual(new byte[] { 0xed, 0xab, 0xee, 0xdb }))
                    throw new InvalidDataException("Bundle contains a file without an RPM header.");
                rpm.Position = 0;
                if (Convert.ToHexString(await SHA256.HashDataAsync(rpm, ct).ConfigureAwait(false)) != hash)
                    throw new InvalidDataException("RPM checksum verification failed.");
            }
            return extracted;
        }
        catch
        {
            extracted.Dispose();
            throw;
        }
    }

    private static async Task<long> CopyBoundedAsync(Stream source, Stream destination, long maximum,
        CancellationToken ct, Action<long>? copied = null)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            int count = await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (count == 0) return total;
            total = checked(total + count);
            if (total > maximum) throw new InvalidDataException("Bundle exceeds its size limit.");
            await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            copied?.Invoke(total);
        }
    }
}
