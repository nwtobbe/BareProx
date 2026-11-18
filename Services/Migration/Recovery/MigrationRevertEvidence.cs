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

// BareProx — consolidated migration configuration and recovery evidence.
// Original declarations and per-file namespaces remain independently scoped.


// ===== MigrationRevertManifest.cs (original declarations) =====
namespace BareProx.Services.Migration.Recovery
{
// Copyright (C) 2025-2026 Tobias Modig. SPDX-License-Identifier: AGPL-3.0-only.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.OntapNative.Contracts;
using BareProx.Services.Migration.OntapNative.Queue;


/// <summary>Validates persisted recovery metadata for review. This is not live authorization to restore.</summary>
internal static class MigrationRevertManifest
{
    private const int MaximumPayloadBytes = 16 * 1024 * 1024;
    private const int MaximumEntries = 20000;

    private sealed record Receipt(int SchemaVersion, string PayloadSha256,
        MigrationSourceManifestService.Manifest Manifest);

    internal static MigrationSourceManifestService.Manifest ReadSnapshotIdentity(
        MigrationQueueItem queue, string? dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson) ||
            dataJson.Length > MaximumPayloadBytes || Encoding.UTF8.GetByteCount(dataJson) > MaximumPayloadBytes)
            throw new InvalidDataException("The safety snapshot file inventory is missing or exceeds its size limit.");

        Receipt? receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<Receipt>(dataJson);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The safety snapshot file inventory is malformed.");
        }

        if (receipt is not { SchemaVersion: 2, Manifest: { SchemaVersion: 2 } manifest } ||
            !string.Equals(receipt.PayloadSha256, Hash(JsonSerializer.Serialize(manifest)), StringComparison.Ordinal))
            throw new InvalidDataException("The safety snapshot file inventory does not match its recorded digest.");
        string bios = NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid);
        if (queue.Id <= 0 || queue.VmId is not >= 100 ||
            manifest.QueueId != queue.Id || manifest.TargetVmid != queue.VmId ||
            bios.Length != 32 || manifest.SourceBiosUuid != bios || manifest.VmxPath != queue.VmxPath ||
            manifest.QueueSha256 != NativeVmdkQueueReceipt.Fingerprint(queue) ||
            manifest.QueuedDisksJson != queue.DisksJson || manifest.QueuedNicsJson != queue.NicsJson ||
            manifest.OutputDiskMode != queue.OutputDiskModeAtQueue ||
            (queue.ClusterIdAtQueue is int clusterId && manifest.ClusterId != clusterId) ||
            (queue.ProxmoxHostIdAtQueue is int hostId && manifest.ProxmoxHostId != hostId))
            throw new InvalidDataException("The recovery inventory belongs to a different VM or queued configuration.");

        if (manifest.ClusterId <= 0 || manifest.ProxmoxHostId <= 0 || manifest.NetappControllerId <= 0 ||
            manifest.VolumeUuid == Guid.Empty || manifest.SnapshotUuid == Guid.Empty ||
            !Guid.TryParse(manifest.OntapClusterUuid, out var ontapCluster) || ontapCluster == Guid.Empty ||
            !IsSnapshotName(manifest.SnapshotName) || manifest.CapturedUtc == default ||
            string.IsNullOrWhiteSpace(manifest.ProxmoxNode) || manifest.ProxmoxNode.Length > 253 ||
            manifest.ProxmoxNode.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-')))
            throw new InvalidDataException("The recovery inventory lacks an exact cluster, node, volume or safety snapshot identity.");

        return manifest;
    }

    internal static MigrationSourceManifestService.Manifest Read(MigrationQueueItem queue, string? dataJson)
    {
        var manifest = ReadSnapshotIdentity(queue, dataJson);
        if (!manifest.Complete || manifest.UnavailableReason is not null)
            throw new InvalidDataException("The safety snapshot file inventory does not certify a complete restore.");
        if (!IsCanonicalPath(manifest.VmxPath, absolute: true) || string.IsNullOrWhiteSpace(manifest.VmxText) ||
            manifest.VmxSha256 != Hash(manifest.VmxText))
            throw new InvalidDataException("The original VMX receipt is missing or its digest does not match.");
        RequireVmxBiosUuid(manifest.VmxText, manifest.SourceBiosUuid);

        if (manifest.Files is not { Count: > 0 and <= MaximumEntries })
            throw new InvalidDataException("The recovery inventory contains no usable file list.");
        var sourcePaths = new HashSet<string>(StringComparer.Ordinal);
        var volumePaths = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in manifest.Files)
        {
            if (entry is null || entry.Kind is not ("File" or "Directory") || entry.Bytes < 0 ||
                (entry.Kind == "Directory" && entry.Bytes != 0) ||
                !IsCanonicalPath(entry.SourcePath, absolute: true) ||
                !IsCanonicalPath(entry.VolumeRelativePath, absolute: false) ||
                entry.SourcePath[(entry.SourcePath.LastIndexOf('/') + 1)..] !=
                    entry.VolumeRelativePath[(entry.VolumeRelativePath.LastIndexOf('/') + 1)..] ||
                entry.SnapshotRelativePath != $"./.snapshot/{manifest.SnapshotName}/{entry.VolumeRelativePath}" ||
                !sourcePaths.Add(entry.SourcePath) || !volumePaths.Add(entry.VolumeRelativePath))
                throw new InvalidDataException("The recovery inventory contains unsafe, duplicate or unbound file paths.");
            if (entry.Kind == "File")
                files.Add(entry.SourcePath);
        }

        if (!files.Contains(manifest.VmxPath))
            throw new InvalidDataException("The recovery inventory does not contain the original VMX file.");
        try
        {
            var disks = NativeQcow2QueuedDiskSourceParser.Parse(queue.DisksJson);
            var originalDisks = VmxActiveDiskReader.Read(manifest.VmxText, manifest.VmxPath);
            NativeQcow2QueuedDiskSourceParser.RequireExactSourceSet(disks,
                originalDisks.Select(disk => disk.ActiveDescriptorPath).ToArray());
            if (!disks.All(files.Contains))
                throw new InvalidDataException("The recovery inventory is missing an original VMDK descriptor.");
        }
        catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("The recovery inventory cannot verify the original disk attachments.");
        }
        return manifest;
    }

    internal static void RequireVmxBiosUuid(string vmx, string biosUuid)
    {
        var entries = Regex.Matches(vmx, @"(?im)^\s*uuid\.bios\s*=\s*""([^""\r\n]+)""\s*$");
        if (entries.Count != 1 ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(entries[0].Groups[1].Value) != biosUuid)
            throw new InvalidDataException("The original VMX BIOS UUID does not uniquely identify the queued VM.");
    }

    internal static bool IsRuntimeFile(MigrationSourceManifestService.SourceFile file)
    {
        if (file.SourcePath.Split('/').Any(segment =>
            segment.StartsWith(".lck-", StringComparison.OrdinalIgnoreCase) ||
            segment.EndsWith(".lck", StringComparison.OrdinalIgnoreCase)))
            return true;

        string name = file.SourcePath[(file.SourcePath.LastIndexOf('/') + 1)..];
        return name.EndsWith(".vswp", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".scoreboard", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".hlog", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(name, @"\Avmware(?:-[0-9]+)?\.log\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool IsCanonicalPath(string? path, bool absolute)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.StartsWith('/') != absolute ||
            path.Contains('\\') || path.Any(char.IsControl))
            return false;
        return (absolute ? path[1..] : path).Split('/').All(segment =>
            segment is not ("" or "." or ".." or ".snapshot"));
    }

    private static bool IsSnapshotName(string? name) =>
        name is { Length: > 0 and <= 255 } && name is not ("." or "..") &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
}

// ===== MigrationRevertPriorAttempt.cs (original declarations) =====
namespace BareProx.Services.Migration.Recovery
{
/* BareProx - Copyright (C) 2025-2026 Tobias Modig
 * SPDX-License-Identifier: AGPL-3.0-only */
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Safety;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// Read-only attestation for a prior Revert that stopped during staging.
/// A prior accepted ONTAP job must have an independently confirmed terminal
/// state. Never assume a missing job, unrecorded POST response or process
/// exit proves that the original VMware files were untouched.
/// </summary>
internal static class MigrationRevertPriorAttempt
{
    internal const string StartStep = "MigrationRevertStarted";
    internal const string OperationStep = "MigrationRevertOperation";
    internal const string FinishedStep = "MigrationRevertFinished";
    internal const string ReconciledRemovalStep = "MigrationRevertRemovalReconciled";
    private const int MaxAttempts = 8;

    internal sealed class CloneJobRunningException(Guid attempt)
        : InvalidOperationException("A prior ONTAP file clone is still running.")
    {
        internal Guid Attempt { get; } = attempt;
    }

    private sealed record Start(int Id, Guid Attempt);
    private sealed record Event(int Id, Guid Attempt, string Operation, string? Path, Guid? Job);

    internal sealed record History(int LatestStartId, int CompletedThroughId)
    {
        internal bool HasUnresolvedAttempt => LatestStartId > CompletedThroughId;
        internal bool HasCompletedAttempt => CompletedThroughId > 0;
    }

    // A successful completion and exact lease release are committed together.
    // A new explicitly confirmed Revert may start after that boundary, but a
    // later unresolved attempt must never be hidden by an older completion.
    internal static async Task<History> ReadHistoryAsync(
        MigrationDbContext db, int queueId, MigrationSourceManifestService.Manifest manifest,
        CancellationToken ct)
    {
        var logs = db.Set<MigrationQueueLog>().AsNoTracking().Where(x => x.ItemId == queueId);
        if (await logs.AnyAsync(x => x.Step == ReconciledRemovalStep, ct))
            throw new InvalidOperationException("The earlier Revert was reconciled for queue removal.");
        int latestStartId = await logs.Where(x => x.Step == StartStep)
            .OrderByDescending(x => x.Id).Select(x => x.Id).FirstOrDefaultAsync(ct);
        var finished = await logs.Where(x => x.Step == FinishedStep)
            .OrderByDescending(x => x.Id).Select(x => new { x.Id, x.DataJson }).FirstOrDefaultAsync(ct);
        if (finished is null) return new History(latestStartId, 0);
        var start = await logs.Where(x => x.Step == StartStep && x.Id < finished.Id)
            .OrderByDescending(x => x.Id).Select(x => new { x.Id, x.DataJson }).FirstOrDefaultAsync(ct);
        if (start is null || await logs.CountAsync(x => x.Step == FinishedStep &&
                x.Id > start.Id && x.Id <= finished.Id, ct) != 1)
            throw new InvalidDataException("The previous Revert completion receipt is ambiguous.");
        using var startJson = JsonDocument.Parse(start.DataJson ?? "");
        using var finishedJson = JsonDocument.Parse(finished.DataJson ?? "");
        var begin = startJson.RootElement;
        var end = finishedJson.RootElement;
        Guid attempt = begin.GetProperty("Attempt").GetGuid();
        int expectedFiles = manifest.Files.Count(f => f.Kind == "File" && !MigrationRevertManifest.IsRuntimeFile(f));
        if (attempt == Guid.Empty || end.GetProperty("Attempt").GetGuid() != attempt ||
            begin.GetProperty("SnapshotUuid").GetGuid() != manifest.SnapshotUuid ||
            end.GetProperty("SnapshotUuid").GetGuid() != manifest.SnapshotUuid ||
            begin.GetProperty("VolumeUuid").GetGuid() != manifest.VolumeUuid ||
            begin.GetProperty("QueueSha256").GetString() != manifest.QueueSha256 ||
            begin.GetProperty("Files").GetInt32() != expectedFiles ||
            end.GetProperty("RestoredFiles").GetInt32() != expectedFiles ||
            expectedFiles <= 0)
            throw new InvalidDataException("The previous Revert completion receipt does not match the original snapshot and attempt.");
        int nextStartId = await logs.Where(x => x.Step == StartStep && x.Id > finished.Id)
            .OrderBy(x => x.Id).Select(x => x.Id).FirstOrDefaultAsync(ct);
        if (await logs.AnyAsync(x => x.Step == OperationStep && x.Id > finished.Id &&
                (nextStartId == 0 || x.Id < nextStartId), ct))
            throw new InvalidDataException("Unexpected operation after a completed Revert.");
        return new History(latestStartId, finished.Id);
    }

    internal static async Task<Guid?> VerifyStageOnlyAsync(
        MigrationDbContext db, MigrationQueueItem item,
        MigrationSourceManifestService.Manifest manifest,
        HttpClient ontap, CancellationToken ct)
    {
        var history = await ReadHistoryAsync(db, item.Id, manifest, ct);
        if (!history.HasUnresolvedAttempt) return null;
        var started = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == item.Id && x.Step == StartStep && x.Id > history.CompletedThroughId)
            .OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.DataJson }).Take(MaxAttempts + 1).ToArrayAsync(ct);
        if (started.Length == 0) return null;
        if (started.Length > MaxAttempts)
            throw new InvalidOperationException("The unresolved Revert retry limit was reached.");

        var starts = new List<Start>();
        foreach (var entry in started)
        {
            using var json = JsonDocument.Parse(entry.DataJson ??
                throw new InvalidDataException("Revert start receipt is empty."));
            var root = json.RootElement;
            Guid attempt = root.GetProperty("Attempt").GetGuid();
            if (attempt == Guid.Empty ||
                root.GetProperty("SnapshotUuid").GetGuid() != manifest.SnapshotUuid ||
                root.GetProperty("VolumeUuid").GetGuid() != manifest.VolumeUuid ||
                root.GetProperty("QueueSha256").GetString() != manifest.QueueSha256 ||
                starts.Any(x => x.Attempt == attempt))
                throw new InvalidDataException("The earlier Revert receipt does not match this immutable source snapshot.");
            starts.Add(new Start(entry.Id, attempt));
        }
        var held = await db.Set<MigrationRunLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        Guid last = starts[^1].Attempt;
        if (held is null || held.Token != last || held.Mode != "Revert" ||
            held.Owner != "revert-" + last.ToString("N"))
            throw new InvalidOperationException("The exact previous Revert recovery lease is missing or has changed.");
        if (await db.Set<MigrationNativeAttemptLease>().AsNoTracking().AnyAsync(ct) ||
            await db.Set<MigrationNativeExecutionLease>().AsNoTracking().AnyAsync(ct) ||
            await db.Set<MigrationNativeCutoverLease>().AsNoTracking().AnyAsync(ct))
            throw new InvalidOperationException("A separate migration execution owner is still retained.");

        var entries = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == item.Id && x.Step == OperationStep && x.Id > history.CompletedThroughId)
            .OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.DataJson }).Take(150001).ToArrayAsync(ct);
        if (entries.Length == 150001)
            throw new InvalidDataException("Previous Revert journal exceeds its bounded review limit.");
        var events = new List<Event>(entries.Length);
        foreach (var entry in entries)
        {
            using var json = JsonDocument.Parse(entry.DataJson ??
                throw new InvalidDataException("Revert operation journal is incomplete."));
            var root = json.RootElement;
            Guid attempt = root.GetProperty("Attempt").GetGuid();
            string operation = root.GetProperty("Operation").GetString() ?? "";
            var pathProperty = root.GetProperty("Path");
            string? path = pathProperty.ValueKind == JsonValueKind.Null
                ? null : pathProperty.GetString();
            var jobProperty = root.GetProperty("Job");
            Guid? job = jobProperty.ValueKind == JsonValueKind.Null
                ? null : jobProperty.GetGuid();
            if (!starts.Any(s => s.Attempt == attempt) ||
                operation is not ("CloneIntent" or "CloneAccepted" or
                    "CloneVerified" or "Stopped") ||
                (operation == "Stopped" && path is not null) ||
                (operation != "Stopped" && string.IsNullOrWhiteSpace(path)))
                throw new InvalidDataException("Previous restore journal has unknown or mutating operations.");
            events.Add(new Event(entry.Id, attempt, operation, path, job));
        }

        var allowedPaths = manifest.Files
            .Where(f => f.Kind == "File" && !MigrationRevertManifest.IsRuntimeFile(f))
            .Select(f => f.SourcePath).ToHashSet(StringComparer.Ordinal);
        if (allowedPaths.Count == 0)
            throw new InvalidDataException("There are no certified source files.");

        if (events.Any(e => e.Id <= starts[0].Id))
            throw new InvalidDataException("Previous Revert operation precedes its start receipt.");
        bool cloneJobRunning = false;
        foreach (var start in starts)
        {
            int upper = starts.FirstOrDefault(s => s.Id > start.Id)?.Id ?? int.MaxValue;
            var scope = events.Where(e => e.Id > start.Id && e.Id < upper).ToArray();
            if (scope.Any(e => e.Attempt != start.Attempt))
                throw new InvalidDataException("Previous Revert operation belongs to another attempt.");
            if (scope.Length == 0 || scope[^1].Operation != "Stopped" ||
                scope.Count(e => e.Operation == "Stopped") != 1)
                throw new InvalidOperationException("The previous Revert worker has no terminal stopped receipt.");

            var intended = scope.Where(e => e.Operation == "CloneIntent").ToArray();
            if (intended.Length == 0 ||
                intended.Any(e => !allowedPaths.Contains(e.Path!)) ||
                intended.Select(e => e.Path).Distinct(StringComparer.Ordinal).Count() != intended.Length)
                throw new InvalidDataException("The previous Revert file intent set is incomplete or duplicated.");

            foreach (var ev in scope.Where(e => e.Operation != "Stopped"))
            {
                if (!allowedPaths.Contains(ev.Path!) ||
                    intended.Count(x => x.Path == ev.Path && x.Id <= ev.Id) != 1)
                    throw new InvalidDataException("A completed clone receipt has no unique prior file intent.");
            }
            foreach (var intent in intended)
            {
                var accepted = scope.Where(e => e.Operation == "CloneAccepted" &&
                    e.Path == intent.Path).ToArray();
                var verified = scope.Where(e => e.Operation == "CloneVerified" &&
                    e.Path == intent.Path).ToArray();
                if (accepted.Length > 1 || verified.Length > 1 ||
                    (accepted.Length == 0 && verified.Length == 0) ||
                    accepted.Any(e => e.Id <= intent.Id ||
                        e.Job is null || e.Job == Guid.Empty) ||
                    verified.Any(e => e.Id <= intent.Id))
                    throw new InvalidOperationException("A clone POST has an unknown outcome; automatic recovery is forbidden.");
                foreach (var job in accepted)
                    cloneJobRunning |= !await IsTerminalJobAsync(ontap, job.Job!.Value, ct);
            }
        }
        if (cloneJobRunning) throw new CloneJobRunningException(last);
        return last;
    }

    private static async Task<bool> IsTerminalJobAsync(HttpClient ontap, Guid job, CancellationToken ct)
    {
        if (job == Guid.Empty)
            throw new InvalidDataException("A clone job receipt has no UUID.");
        using var response = await MigrationHttpReadRetry.GetAsync(ontap,
            "cluster/jobs/" + job.ToString("D") + "?fields=state,code", ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var state = doc.RootElement.GetProperty("state").GetString();
        if (string.Equals(state, "success", StringComparison.OrdinalIgnoreCase))
        {
            if (!doc.RootElement.TryGetProperty("code", out var code) ||
                !((code.ValueKind == JsonValueKind.Number && code.TryGetInt64(out long value) && value == 0) ||
                    (code.ValueKind == JsonValueKind.String && code.GetString() == "0")))
                throw new InvalidDataException("The old ONTAP job did not report a verified zero result.");
            return true;
        }
        if (string.Equals(state, "failure", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(state, "error", StringComparison.OrdinalIgnoreCase))
            return true;
        if (state is "running" or "queued" or "paused") return false;
        throw new InvalidOperationException("A prior ONTAP file clone job has an unknown state.");
    }
}
}
