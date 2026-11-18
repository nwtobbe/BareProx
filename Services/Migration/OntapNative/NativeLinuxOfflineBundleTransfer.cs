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
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Stages a read-only operator-provisioned distribution-exact offline Linux
/// QGA bundle into the ORIGINAL guest via authenticated VMware Guest Operations.
/// One-way coordinator intent MUST already be committed before calling this.
/// An uncertain transfer must never be replayed; the coordinator retains claims.
/// No original guest network path, SFTP, redirects or API session-token forwarding.
/// </summary>
internal static class NativeLinuxOfflineBundleTransfer
{
    internal sealed record Staged(string Directory, string ArchiveSha256);
    private const long MaximumBytes = 512L * 1024 * 1024;
    private static readonly Regex PackageName = new(
        @"^[A-Za-z0-9][A-Za-z0-9._+%:~\-]*\.(?:rpm|deb)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ChecksumLine = new(
        @"^([a-fA-F0-9]{64})  ([A-Za-z0-9][A-Za-z0-9._+%:~\-]*\.(?:rpm|deb))$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Use the exact independently attested source OS, never a VMX hint or
    // a destination preference. Minor RPM release is verified in the guest.
    private static (string Distro, string Release)? Profile(string release) => release switch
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
        _ => null
    };

    internal static string? ResolveBundle(string release)
    {
        var profile = Profile(release);
        return profile is null ? null : profile.Value.Distro + "/" + profile.Value.Release;
    }

    internal static async Task<string> RequireAvailableAsync(string webRoot, string verifiedRelease, CancellationToken ct)
    {
        var profile = Profile(verifiedRelease);
        var unavailable = $"No offline package bundle for {verifiedRelease}. Add it under Linux offline packages first.";
        if (profile is null) throw new InvalidDataException(unavailable);
        try
        {
            using var privateBundle = profile.Value.Distro == "rhel"
                ? await RhelOfflineBundleStore.OpenAsync(profile.Value.Release, ct).ConfigureAwait(false) : null;
            if (profile.Value.Distro == "rhel" && privateBundle is null)
                throw new InvalidDataException(unavailable);
            var directory = privateBundle?.DirectoryPath ?? Path.Combine(webRoot, "downloads", "linux",
                profile.Value.Distro, profile.Value.Release, "amd64");
            if (!Directory.Exists(directory)) throw new InvalidDataException(unavailable);
            await ValidateDirectoryAsync(directory, profile.Value, ct).ConfigureAwait(false);
            RequireInstaller(webRoot);
            return profile.Value.Distro + "/" + profile.Value.Release;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidDataException(unavailable, ex);
        }
    }

    private static async Task<Dictionary<string, string>> ValidateDirectoryAsync(
        string directory, (string Distro, string Release) profile, CancellationToken ct)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Linux offline bundle directory is a symlink.");

        var properties = Path.Combine(directory, "bundle.properties");
        var checksums = Path.Combine(directory, "SHA256SUMS");
        if (!File.Exists(properties) || !File.Exists(checksums))
            throw new InvalidDataException("Linux offline bundle metadata is incomplete.");
        var propLines = await File.ReadAllLinesAsync(properties, ct).ConfigureAwait(false);
        var props = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in propLines)
        {
            var equals = line.IndexOf('=');
            if (equals < 1 || !props.TryAdd(line[..equals], line[(equals + 1)..]))
                throw new InvalidDataException("Invalid or duplicated Linux offline bundle property.");
        }
        string Property(string key) =>
            props.TryGetValue(key, out var value) ? value : "";
        var expectedManager = profile.Distro is "ubuntu" or "debian" ? "apt" : "dnf";
        if (Property("format") != "bareprox-linux-offline-v1" ||
            Property("distro") != profile.Distro ||
            Property("release") != profile.Release ||
            Property("architecture") != "x86_64" ||
            Property("manager") != expectedManager)
            throw new InvalidDataException("Linux offline bundle does not match the independently verified source release.");

        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in await File.ReadAllLinesAsync(checksums, ct).ConfigureAwait(false))
        {
            var match = ChecksumLine.Match(line);
            if (!match.Success || !expected.TryAdd(match.Groups[2].Value,
                    match.Groups[1].Value.ToUpperInvariant()))
                throw new InvalidDataException("Linux offline SHA256SUMS is malformed or has duplicate entries.");
        }
        if (expected.Count is < 1 or > 512 ||
            !expected.Keys.Any(name => name.StartsWith("qemu-guest-agent",
                StringComparison.Ordinal)) ||
            expected.Keys.Any(name => !PackageName.IsMatch(name) ||
                (expectedManager == "apt" ? !name.EndsWith(".deb", StringComparison.Ordinal) :
                    !name.EndsWith(".rpm", StringComparison.Ordinal))))
            throw new InvalidDataException("Linux offline package inventory is missing QGA or contains unsafe package names.");

        var files = Directory.EnumerateFiles(directory).ToArray();
        if (files.Count(file => PackageName.IsMatch(Path.GetFileName(file))) != expected.Count ||
            files.Any(file => (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) ||
            (File.GetAttributes(properties) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(checksums) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Linux offline bundle includes unapproved package files or symlinks.");
        long total = 0;
        foreach (var pair in expected)
        {
            var filename = Path.Combine(directory, pair.Key);
            if (!File.Exists(filename))
                throw new InvalidDataException("Linux offline package dependency file is missing.");
            var info = new FileInfo(filename);
            total = checked(total + info.Length);
            if (info.Length <= 0 || total > MaximumBytes)
                throw new InvalidDataException("Linux offline package collection exceeds the bounded transfer limit.");
            await using var data = File.OpenRead(filename);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(data, ct).ConfigureAwait(false));
            if (actual != pair.Value)
                throw new InvalidDataException("Linux offline package SHA-256 differs from the operator-approved manifest.");
        }
        return expected;
    }

    private static string RequireInstaller(string webRoot)
    {
        var installer = Path.Combine(webRoot, "downloads", "LinuxGuestPrep",
            "install-offline-agent.sh");
        if (!File.Exists(installer) ||
            (File.GetAttributes(installer) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Trusted Linux offline installer is unavailable.");
        return installer;
    }

    internal static async Task<Staged?> StageOnceAsync(
        HttpClient vcenter, HttpClientHandler transferHandler,
        object credentials, string exactVmId, string webRoot,
        string verifiedRelease, string nonce, bool allowUntrustedCertificate,
        CancellationToken ct, string? resolvedBundle = null)
    {
        ArgumentNullException.ThrowIfNull(vcenter);
        ArgumentNullException.ThrowIfNull(transferHandler);
        NativeWindowsSignedGuestTransferPolicy.Require(
            transferHandler, allowUntrustedCertificate);
        if (vcenter.BaseAddress is not { Scheme: "https" } origin ||
            origin.AbsolutePath != "/" || origin.UserInfo.Length != 0 ||
            origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
            !vcenter.DefaultRequestHeaders.Contains("vmware-api-session-id") ||
            exactVmId.Length is < 1 or > 128 ||
            exactVmId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
            nonce.Length != 32 || nonce.Any(c => !Uri.IsHexDigit(c)) ||
            string.IsNullOrWhiteSpace(webRoot))
            throw new InvalidDataException("Linux offline staging requires the exact authenticated source and trusted local assets.");

        var profile = Profile(verifiedRelease);
        if (profile is null)
            throw new NotSupportedException("Cannot select an offline bundle without exact source Linux OS evidence.");
        if (resolvedBundle is not null)
        {
            if (resolvedBundle != ResolveBundle(verifiedRelease))
                throw new InvalidDataException("Saved Linux bundle does not match the verified release.");
            var parts = resolvedBundle.Split('/');
            profile = (parts[0], parts[1]);
        }
        // Customer-supplied RHEL assets are never read from the public web root.
        using var privateBundle = profile.Value.Distro == "rhel"
            ? await RhelOfflineBundleStore.OpenAsync(profile.Value.Release, ct).ConfigureAwait(false)
            : null;
        if (profile.Value.Distro == "rhel" && privateBundle is null) return null;
        var directory = privateBundle?.DirectoryPath ?? Path.Combine(webRoot, "downloads", "linux",
            profile.Value.Distro, profile.Value.Release, "amd64");
        // An absent bundle may still permit online guest installation. An
        // existing but invalid bundle MUST fail, never be silently trusted.
        if (!Directory.Exists(directory)) return null;
        var expected = await ValidateDirectoryAsync(directory, profile.Value, ct).ConfigureAwait(false);
        var properties = Path.Combine(directory, "bundle.properties");
        var checksums = Path.Combine(directory, "SHA256SUMS");
        var installer = RequireInstaller(webRoot);

        // Build one bounded, flat archive outside the served web root so a
        // failed or interrupted upload cannot publish a partial asset.
        var temp = Path.GetTempFileName();
        try
        {
            await using (var output = File.Create(temp))
            await using (var compressed = new GZipStream(output, CompressionLevel.Fastest,
                             leaveOpen: false))
            using (var tar = new TarWriter(compressed, TarEntryFormat.Pax, leaveOpen: true))
            {
                foreach (var pair in expected.OrderBy(x => x.Key, StringComparer.Ordinal))
                    tar.WriteEntry(Path.Combine(directory, pair.Key), pair.Key);
                tar.WriteEntry(properties, "bundle.properties");
                tar.WriteEntry(checksums, "SHA256SUMS");
                tar.WriteEntry(installer, "install-offline-agent.sh");
            }
            var fileInfo = new FileInfo(temp);
            if (fileInfo.Length <= 0 || fileInfo.Length > MaximumBytes)
                throw new InvalidDataException("Linux offline transfer archive exceeds the limit.");
            string hash;
            await using (var input = File.OpenRead(temp))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(input, ct)
                    .ConfigureAwait(false)).ToLowerInvariant();

            var root = "/var/tmp/bareprox-offline-" + nonce;
            var guestPath = root + "/bundle.tar.gz";
            var vmPath = "/api/vcenter/vm/" + Uri.EscapeDataString(exactVmId);

            // The Linux preparation coordinator already wrote its original
            // one-way intent. One attempt, one non-overwriting guest directory,
            // one upload, one readback. No replay after any unknown outcome.
            using (var body = new StringContent(JsonSerializer.Serialize(new
            {
                credentials, path = root, create_parents = false
            }), Encoding.UTF8, "application/json"))
            using (var create = await vcenter.PostAsync(
                vmPath + "/guest/filesystem/directories?action=create", body, ct)
                .ConfigureAwait(false))
                create.EnsureSuccessStatusCode();

            using var transfer = new HttpClient(transferHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromMinutes(20)
            };
            async Task<Uri> SignedUrlAsync(bool upload)
            {
                object request = upload
                    ? new { credentials, spec = new {
                        path = guestPath, attributes = new { size = fileInfo.Length, overwrite = false } } }
                    : new { credentials, spec = new { path = guestPath } };
                using var spec = new StringContent(JsonSerializer.Serialize(request),
                    Encoding.UTF8, "application/json");
                using var result = await vcenter.PostAsync(
                    vmPath + "/guest/filesystem?action=create", spec, ct)
                    .ConfigureAwait(false);
                result.EnsureSuccessStatusCode();
                var responseText = await result.Content.ReadAsStringAsync(ct)
                    .ConfigureAwait(false);
                if (responseText.Length > 8192)
                    throw new InvalidDataException("Unsafe signed Linux guest URL response.");
                string? raw;
                try { raw = JsonSerializer.Deserialize<string>(responseText); }
                catch (JsonException ex) {
                    throw new InvalidDataException("Invalid signed Linux guest URL.", ex);
                }
                if (raw?.Contains("https://*/", StringComparison.Ordinal) == true)
                    raw = raw.Replace("https://*/", "https://" + origin.Authority + "/",
                        StringComparison.Ordinal);
                if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) ||
                    url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 ||
                    url.Fragment.Length != 0)
                    throw new InvalidDataException("Unsafe signed Linux guest transfer destination.");
                return url;
            }

            var uploadUrl = await SignedUrlAsync(upload: true).ConfigureAwait(false);
            await using (var contentStream = File.OpenRead(temp))
            using (var uploadData = new StreamContent(contentStream))
            {
                uploadData.Headers.ContentType =
                    new MediaTypeHeaderValue("application/octet-stream");
                using var uploaded = await transfer.PutAsync(uploadUrl, uploadData, ct)
                    .ConfigureAwait(false);
                uploaded.EnsureSuccessStatusCode();
            }
            // Independently read back the exact staged bytes via VMware's
            // signed original-guest download URL, rather than believing PUT.
            var readUrl = await SignedUrlAsync(upload: false).ConfigureAwait(false);
            using (var read = await transfer.GetAsync(readUrl,
                       HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                read.EnsureSuccessStatusCode();
                if (read.Content.Headers.ContentLength is long length &&
                    length != fileInfo.Length)
                    throw new InvalidDataException("Linux offline readback length differs.");
                await using var body = await read.Content.ReadAsStreamAsync(ct)
                    .ConfigureAwait(false);
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[64 * 1024];
                long received = 0;
                while (true)
                {
                    var count = await body.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (count == 0) break;
                    received = checked(received + count);
                    if (received > fileInfo.Length)
                        throw new InvalidDataException("Linux offline readback is oversized.");
                    digest.AppendData(buffer, 0, count);
                }
                if (received != fileInfo.Length ||
                    !CryptographicOperations.FixedTimeEquals(
                        digest.GetHashAndReset(), Convert.FromHexString(hash)))
                    throw new InvalidDataException("Linux offline guest archive readback SHA-256 differs.");
            }
            return new Staged(root, hash);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
