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

// BareProx — mechanically consolidated native disk contracts and storage helpers.
// Each original namespace block retains its own using directives.


// ===== NativeRawAttemptPaths.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Filesystem
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System;

public static class NativeRawAttemptPaths
{
    public sealed record Paths(string Partial, string Published);
    public static Paths Create(int vmid, int diskIndex, string storage, Guid attempt)
    {
        // Keep the same VM/storage/attempt validation and directory ownership.
        var qcow = NativeQcow2AttemptPaths.Create(vmid, diskIndex, storage, attempt);
        return new Paths(qcow.Partial[..^6] + ".raw", qcow.Published[..^6] + ".raw");
    }
}
}

// ===== NativeQcow2AttemptPaths.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Filesystem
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
using System.Text.Json;
using Renci.SshNet;


/// <summary>
/// Unique staging names are derived from a stable per-attempt ID. A stale
/// partial is never reused automatically. A retry must use a new attempt ID;
/// preserving the failed partial allows manual postmortem inspection.
/// </summary>
public static class NativeQcow2AttemptPaths
{
    public sealed record Paths(string Partial, string Published, string AttemptId);

    public static Paths Create(int vmid, int diskIndex, string datastoreStorage,
        Guid attemptId)
    {
        if (vmid <= 0 || diskIndex < 0 || diskIndex > 255 ||
            attemptId == Guid.Empty ||
            string.IsNullOrWhiteSpace(datastoreStorage) ||
            datastoreStorage.Length > 64 ||
            !System.Text.RegularExpressions.Regex.IsMatch(datastoreStorage,
                @"\A[A-Za-z][A-Za-z0-9_-]*\z"))
            throw new ArgumentException("Invalid migration attempt identity.");
        var directory = $"/mnt/pve/{datastoreStorage}/images/{vmid}";
        var published = $"{directory}/vm-{vmid}-disk-{diskIndex}.qcow2";
        var partial = $"{directory}/.vm-{vmid}-disk-{diskIndex}.{attemptId:N}.partial.qcow2";
        return new Paths(partial, published, attemptId.ToString("N"));
    }

    /// <summary>
    /// Require the exact, attempt-owned destination naming contract BEFORE
    /// any disk write. Never accept another datastore, VMID, disk index,
    /// filename or an unrecognized/empty attempt ID. Returns the attempt ID
    /// so a multi-disk preflight can require one common batch owner.
    /// </summary>
    public static Guid RequireExpectedPaths(
        int vmid, int diskIndex, string? storage,
        string? partialPath, string? publishedPath)
    {
        if (string.IsNullOrWhiteSpace(storage) ||
            string.IsNullOrWhiteSpace(partialPath) ||
            string.IsNullOrWhiteSpace(publishedPath))
            throw new InvalidDataException("Native QCOW2 destination path is missing.");

        var prefix = $"/mnt/pve/{storage}/images/{vmid}/.vm-{vmid}-disk-{diskIndex}.";
        const string suffix = ".partial.qcow2";
        if (!partialPath.StartsWith(prefix, StringComparison.Ordinal) ||
            !partialPath.EndsWith(suffix, StringComparison.Ordinal) ||
            partialPath.Length != prefix.Length + 32 + suffix.Length)
            throw new InvalidDataException(
                "Native QCOW2 partial path does not match its VM, disk and storage identity.");

        var attemptText = partialPath.Substring(prefix.Length, 32);
        if (!Guid.TryParseExact(attemptText, "N", out var attemptId) ||
            attemptId == Guid.Empty)
            throw new InvalidDataException("Native QCOW2 partial has no valid attempt identity.");

        Paths expected;
        try
        {
            expected = Create(vmid, diskIndex, storage, attemptId);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Native QCOW2 target storage or VM identity is invalid.", ex);
        }
        if (!string.Equals(partialPath, expected.Partial, StringComparison.Ordinal) ||
            !string.Equals(publishedPath, expected.Published, StringComparison.Ordinal))
            throw new InvalidDataException(
                "Native QCOW2 destination paths do not belong to the same verified attempt.");
        return attemptId;
    }

    public static void AssertFresh(SftpClient sftp, Paths paths)
    {
        ArgumentNullException.ThrowIfNull(sftp);
        ArgumentNullException.ThrowIfNull(paths);
        if (!sftp.IsConnected)
            throw new InvalidOperationException("Proxmox SFTP not connected.");
        if (sftp.Exists(paths.Partial))
            throw new IOException("Stale QCOW2 partial exists; use a new attempt ID.");
        if (sftp.Exists(paths.Published))
            throw new IOException("Destination QCOW2 is already published.");
    }
}
}

// ===== Qcow2SftpStagingFile.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Filesystem
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System.IO;
using Renci.SshNet;

/// <summary>Compatibility adapter over the shared native disk publisher.</summary>
public sealed class Qcow2SftpStagingFile
{
    private readonly NativeDiskSftpStagingFile _file;
    public Qcow2SftpStagingFile(SftpClient connectedClient, string partialPath,
        string publishedPath, SshClient? connectedPublishSsh = null)
        => _file = new NativeDiskSftpStagingFile(
            connectedClient, partialPath, publishedPath, connectedPublishSsh);
    public Stream CreateNew() => _file.CreateNew();
    public Stream OpenForValidation() => _file.OpenForValidation();
    public void Publish() => _file.Publish();
}
}

// ===== Qcow2FileConversionStaging.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Filesystem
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
using System.Threading;
using System.Threading.Tasks;


/// <summary>
/// Basic file-backed staging adapter for hosts where the Proxmox NFS volume
/// is already mounted. BareProx does not mount NFS. Never targets an existing
/// published file. Does not replace Proxmox storage ownership verification.
/// </summary>
public sealed class Qcow2FileConversionStaging
{
    private readonly string _partialFile;
    private readonly string _finalFile;

    public Qcow2FileConversionStaging(string partialFile, string finalFile)
    {
        _partialFile = Path.GetFullPath(partialFile);
        _finalFile = Path.GetFullPath(finalFile);
        if (_partialFile == _finalFile ||
            !string.Equals(Path.GetDirectoryName(_partialFile),
                Path.GetDirectoryName(_finalFile), StringComparison.Ordinal))
            throw new ArgumentException("Partial/final QCOW2 must be distinct files in the same directory.");
    }

    public Stream CreateNew()
    {
        return new FileStream(_partialFile, FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.ReadWrite);
    }

    public Stream OpenForValidation() =>
        new FileStream(_partialFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    public async Task PublishAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (File.Exists(_finalFile))
            throw new IOException("The published QCOW2 destination already exists.");
        // Destination is checked again by Move and will never be intentionally replaced.
        File.Move(_partialFile, _finalFile, overwrite: false);
        await Task.CompletedTask;
    }
}
}

// ===== NativeDiskSftpStagingFile.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Filesystem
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
/// Proxmox SFTP staging, using the NFS mount already present on Proxmox.
/// This does not mount any storage on the BareProx application host.
/// </summary>
public sealed class NativeDiskSftpStagingFile
{
    private readonly SftpClient _sftp;
    private readonly SshClient? _publishSsh;
    private readonly string _partial;
    private readonly string _published;

    public NativeDiskSftpStagingFile(SftpClient connectedClient, string partialPath,
        string publishedPath, SshClient? connectedPublishSsh = null)
    {
        _sftp = connectedClient ?? throw new ArgumentNullException(nameof(connectedClient));
        if (!_sftp.IsConnected)
            throw new InvalidOperationException("SFTP client must already be connected.");
        if (string.IsNullOrWhiteSpace(partialPath) || string.IsNullOrWhiteSpace(publishedPath) ||
            !partialPath.StartsWith('/') || !publishedPath.StartsWith('/') ||
            string.Equals(partialPath, publishedPath, StringComparison.Ordinal) ||
            partialPath.Contains("..", StringComparison.Ordinal) ||
            publishedPath.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Invalid partial/final destination path.");
        if (partialPath[..partialPath.LastIndexOf('/')] !=
            publishedPath[..publishedPath.LastIndexOf('/')])
            throw new InvalidOperationException(
                "native disk staging and published image must share a directory for atomic publication.");
        _publishSsh = connectedPublishSsh;
        _partial = partialPath;
        _published = publishedPath;
    }

    public Stream CreateNew()
    {
        if (_sftp.Exists(_partial) || _sftp.Exists(_published))
            throw new IOException("native disk staging or published destination already exists.");
        // SFTP Create() truncates an existing remote file. A second worker
        // could create the same path between Exists() and Create(). Require
        // exclusive remote file creation instead: a collision must abort
        // without modifying another migration attempt's partial image.
        return _sftp.Open(_partial, FileMode.CreateNew, FileAccess.ReadWrite);
    }

    public Stream OpenForValidation() => _sftp.OpenRead(_partial);

    public void Publish()
    {
        // SFTP rename may replace the target on some servers. Checking
        // Exists() first is NOT an atomic no-overwrite guarantee.
        // On the already mounted NFS directory, a hard link atomically
        // fails with EEXIST if another process publishes this name first.
        if (_publishSsh is null || !_publishSsh.IsConnected)
            throw new NotSupportedException(
                "Exclusive native native disk publication requires connected Proxmox SSH.");
        if (_sftp.Exists(_published))
            throw new IOException("Destination native disk already exists.");
        if (!_sftp.Exists(_partial))
            throw new IOException("native disk staging file is missing.");
        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
            _publishSsh, _partial);
        NativeQcow2CanonicalPathGuard.RequireCanonicalParentForNewFile(
            _publishSsh, _published);
        if (_sftp.GetAttributes(_partial).Size <= 0)
            throw new InvalidDataException("Validated native disk partial is empty.");

        static string Quote(string p) =>
            "'" + p.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        using (var command = _publishSsh.CreateCommand(
            "/usr/bin/ln -T -- " + Quote(_partial) + " " + Quote(_published)))
        {
            command.CommandTimeout = TimeSpan.FromSeconds(30);
            command.Execute();
            if (command.ExitStatus != 0)
                throw new IOException(
                    "Atomic native disk publication was rejected (target occupied or NFS hardlinks unsupported). Partial preserved.");
        }

        // Only remove the attempt-owned staging name after the destination
        // link is known to exist. If this unlink fails, keep both names for
        // manual reconciliation; NEVER remove or overwrite the final image.
        _sftp.DeleteFile(_partial);
        if (!_sftp.Exists(_published))
            throw new IOException("native disk destination disappeared after exclusive publication.");
    }
}
}
