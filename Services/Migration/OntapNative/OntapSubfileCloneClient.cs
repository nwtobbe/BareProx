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
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Services.Migration;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// ONTAP file-relative block cloning, not guest-sector cloning.
/// Caller supplies an authenticated HttpClient pointed at the ONTAP REST API,
/// a verified common volume UUID, canonical volume-relative paths, and the
/// confirmed ONTAP file-clone block size (not the VMDK grain size).
/// </summary>
public sealed class OntapSubfileCloneClient
{
    // ONTAP volume-file-clone range units for regular files are fixed 4 KiB
    // blocks, independent of VMDK grain size, NFS I/O size or QCOW2 cluster.
    // CLI file-clone ranges from the active filesystem are limited to 32768
    // blocks per entry (128 MiB); preserve that conservative bound in REST.
    public const int FileCloneBlockBytes = 4096;
    public const int MaximumBlocksPerRange = 32768;
    public const long MaximumBytesPerRange =
        (long)FileCloneBlockBytes * MaximumBlocksPerRange;

    // ONTAP documents an extended per-range block limit for snapshot
    // sources. Keep this intentionally below the documented 64-GiB
    // snapshot maximum (16,777,216 x 4 KiB) until live REST validation.
    // It avoids 128-MiB fragmentation for our immutable cutover snapshots
    // while leaving ordinary active-file clone requests unchanged.
    public const long MaximumCutoverSnapshotBytesPerRange = 1L << 30;

    // All immutable native cutover clone sources use the same conservative
    // snapshot-source limit. A shared-wave name is valid only when both
    // its wave and exact ONTAP volume identifiers are canonical 32-digit
    // GUIDs; do not allow arbitrary names under the .snapshot directory.
    private static bool IsCanonicalSnapshotName(string name)
    {
        if (name.StartsWith("bareprox-cutover-", StringComparison.Ordinal))
            return name.Length <= 128 &&
                name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');
        const string prefix = "bareprox-wave-";
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var identity = name.AsSpan(prefix.Length);
        if (identity.Length != 65 || identity[32] != '-' ||
            !Guid.TryParseExact(identity[..32], "N", out var wave) ||
            !Guid.TryParseExact(identity[33..], "N", out var volume) ||
            wave == Guid.Empty || volume == Guid.Empty)
            return false;
        return name == $"bareprox-wave-{wave:N}-{volume:N}";
    }

    public static long MaximumBytesForSource(string sourcePath)
    {
        const string root = "./.snapshot/";
        if (sourcePath is not null && sourcePath.StartsWith(root, StringComparison.Ordinal))
        {
            var remaining = sourcePath[root.Length..];
            var slash = remaining.IndexOf('/');
            if (slash > 0 && IsCanonicalSnapshotName(remaining[..slash]))
                return MaximumCutoverSnapshotBytesPerRange;
        }
        return MaximumBytesPerRange;
    }

    private readonly HttpClient _http;
    private readonly int _blockBytes;

    public OntapSubfileCloneClient(HttpClient authenticatedClient, int confirmedCloneBlockBytes)
    {
        _http = authenticatedClient ?? throw new ArgumentNullException(nameof(authenticatedClient));
        if (confirmedCloneBlockBytes != FileCloneBlockBytes)
            throw new NotSupportedException(
                "ONTAP sub-file cloning between regular files requires exact 4096-byte block units.");
        _blockBytes = confirmedCloneBlockBytes;
    }

    public sealed record CloneRange(long SourceByteOffset, long DestinationByteOffset, long ByteCount);

    public async Task CloneAndWaitAsync(
        Guid verifiedCommonVolumeUuid,
        string sourceVolumeRelativePath,
        string destinationVolumeRelativePath,
        IReadOnlyList<CloneRange> ranges,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (verifiedCommonVolumeUuid == Guid.Empty)
            throw new ArgumentException("A validated ONTAP volume identity is required.");
        ValidatePath(sourceVolumeRelativePath, allowCutoverSnapshotSource: true);
        ValidatePath(destinationVolumeRelativePath, allowCutoverSnapshotSource: false);
        if (sourceVolumeRelativePath == destinationVolumeRelativePath)
            throw new InvalidOperationException("Source and destination must be separate files.");
        if (ranges is null || ranges.Count == 0)
            throw new ArgumentException("At least one sub-file clone range is required.");
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        // Reject pre-cancelled requests without constructing or submitting
        // an ONTAP mutation. Cancellation after submission is ambiguous and
        // must still be handled by the caller's recovery journal.
        cancellationToken.ThrowIfCancellationRequested();
        // Apply the same verified 32-range REST limit as the QCOW2
        // coordinator to every direct caller, not just migration batching.
        if (ranges.Count > 32)
            throw new NotSupportedException("ONTAP clone batches support at most 32 ranges.");

        // ONTAP rejects overlaps on EITHER side of a sub-file clone batch.
        // Validate all intervals before sending an irreversible storage
        // operation; different clone jobs may deliberately reuse source
        // blocks to materialize distinct guest locations.
        long maximumRangeBytes = MaximumBytesForSource(sourceVolumeRelativePath);
        var sourceRanges = new List<(long Start, long End)>(ranges.Count);
        var destinationRanges = new List<(long Start, long End)>(ranges.Count);
        var requestRanges = new List<string>(ranges.Count);
        foreach (var r in ranges)
        {
            if (r.SourceByteOffset < 0 || r.DestinationByteOffset < 0 || r.ByteCount <= 0 ||
                r.SourceByteOffset % _blockBytes != 0 ||
                r.DestinationByteOffset % _blockBytes != 0 ||
                r.ByteCount % _blockBytes != 0 ||
                r.ByteCount > maximumRangeBytes ||
                r.SourceByteOffset > long.MaxValue - r.ByteCount ||
                r.DestinationByteOffset > long.MaxValue - r.ByteCount)
                throw new InvalidOperationException("Clone range is not aligned, positive and non-overflowing.");
            sourceRanges.Add((r.SourceByteOffset, checked(r.SourceByteOffset + r.ByteCount)));
            destinationRanges.Add((r.DestinationByteOffset,
                checked(r.DestinationByteOffset + r.ByteCount)));
            requestRanges.Add(string.Join(":",
                (r.SourceByteOffset / _blockBytes).ToString(CultureInfo.InvariantCulture),
                (r.DestinationByteOffset / _blockBytes).ToString(CultureInfo.InvariantCulture),
                (r.ByteCount / _blockBytes).ToString(CultureInfo.InvariantCulture)));
        }
        static void RequireDisjoint(
            List<(long Start, long End)> intervals, string endpoint)
        {
            var ordered = intervals.OrderBy(x => x.Start).ToArray();
            for (int i = 1; i < ordered.Length; i++)
                if (ordered[i].Start < ordered[i - 1].End)
                    throw new InvalidOperationException(
                        "ONTAP clone " + endpoint + " ranges overlap within one batch.");
        }
        RequireDisjoint(sourceRanges, "source");
        RequireDisjoint(destinationRanges, "destination");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var wait = MigrationWaitProgress.Start("Waiting for the ONTAP file clone operation",
            timeout, "Stops this clone attempt for review");
        var ct = deadline.Token;
        var body = new
        {
            volume = new { uuid = verifiedCommonVolumeUuid.ToString("D") },
            source_path = sourceVolumeRelativePath,
            destination_path = destinationVolumeRelativePath,
            range = requestRanges,
            overwrite_destination = true
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "storage/file/clone")
        {
            Content = JsonContent.Create(body)
        };
        using var witness = NativeCloneExecutionWitness.Begin(verifiedCommonVolumeUuid,
            sourceVolumeRelativePath, destinationVolumeRelativePath);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var content = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.Accepted or HttpStatusCode.Created))
        {
            // Only definitive rejection proves no background clone was
            // accepted. Transport/5xx/ambiguous responses remain fenced.
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
                witness?.Rejected();
            throw new HttpRequestException($"ONTAP sub-file clone rejected (HTTP {(int)response.StatusCode}): {content}");
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            if (response.StatusCode == HttpStatusCode.Created)
            {
                witness?.Confirm(null);
                return; // Synchronously created; no asynchronous job to poll.
            }
            throw new InvalidOperationException("ONTAP accepted clone without job information.");
        }
        using var json = JsonDocument.Parse(content);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(
                "ONTAP clone response is not a valid operation record.");
        if (json.RootElement.TryGetProperty("job", out var job))
        {
            // A Created response can still identify a background job. If
            // that job field is malformed, treating 201 as completion would
            // falsely attest clone data that ONTAP has not proven finished.
            if (job.ValueKind != JsonValueKind.Object ||
                !job.TryGetProperty("uuid", out var idValue) ||
                idValue.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(idValue.GetString(), out var jobId) ||
                jobId == Guid.Empty)
                throw new InvalidOperationException(
                    "ONTAP clone response contains an invalid asynchronous job identity.");
            // Retain the exact job even if polling fails or is canceled.
            witness?.Submitted(jobId);
            await WaitForJobAsync(jobId, ct).ConfigureAwait(false);
            witness?.Confirm(jobId);
            return;
        }
        if (response.StatusCode == HttpStatusCode.Created)
        {
            // Accept only a truly empty synchronous success payload (handled
            // above). An unexpected nonempty JSON object cannot establish
            // which storage operation completed.
            throw new InvalidOperationException(
                "ONTAP returned Created with unrecognized clone completion evidence.");
        }
        throw new InvalidOperationException(
            "ONTAP accepted asynchronous clone without a valid job ID.");
    }

    private async Task WaitForJobAsync(Guid jobId, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var response = await MigrationHttpReadRetry.GetAsync(
                _http, $"cluster/jobs/{jobId:D}?fields=state,code,message", ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = json.RootElement;
            var state = root.GetProperty("state").GetString() ?? "";
            if (state.Equals("success", StringComparison.OrdinalIgnoreCase))
            {
                // A terminal 'success' without the expected zero result
                // code must never be treated as proof that ONTAP cloned
                // all requested subfile blocks. Older ONTAP versions may
                // omit 'code'; a present code must be a valid zero.
                if (root.TryGetProperty("code", out var code))
                {
                    bool zero = code.ValueKind == JsonValueKind.Number &&
                        code.TryGetInt64(out var numericCode) && numericCode == 0;
                    zero |= code.ValueKind == JsonValueKind.String &&
                        string.Equals(code.GetString(), "0", StringComparison.Ordinal);
                    if (!zero)
                        throw new InvalidOperationException(
                            $"ONTAP clone job {jobId:D} returned a nonzero or invalid terminal result code.");
                }
                return;
            }
            if (state.Equals("failure", StringComparison.OrdinalIgnoreCase) ||
                state.Equals("error", StringComparison.OrdinalIgnoreCase))
            {
                var reason = root.TryGetProperty("message", out var message) ? message.ToString() : "No ONTAP error message.";
                throw new InvalidOperationException($"ONTAP clone job {jobId:D} failed: {reason}");
            }
            if (!state.Equals("running", StringComparison.OrdinalIgnoreCase) &&
                !state.Equals("queued", StringComparison.OrdinalIgnoreCase) &&
                !state.Equals("paused", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unexpected ONTAP clone job state '{state}'.");
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }
    }

    private static void ValidatePath(string path, bool allowCutoverSnapshotSource)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') ||
            path.Contains('\\') || path.Any(char.IsControl))
            throw new ArgumentException("ONTAP file paths must be canonical volume-relative paths.");

        if (path.StartsWith("./.snapshot/", StringComparison.Ordinal))
        {
            if (!allowCutoverSnapshotSource)
                throw new InvalidOperationException(
                    "ONTAP clone destination cannot be located inside a snapshot.");
            var parts = path.Split('/');
            if (parts.Length < 4 || parts[0] != "." ||
                parts[1] != ".snapshot" ||
                !IsCanonicalSnapshotName(parts[2]) ||
                parts.Skip(3).Any(x => x is "" or "." or ".."))
                throw new ArgumentException(
                    "ONTAP snapshot source must reference a validated BareProx cutover snapshot and canonical file path.");
            return;
        }
        if (path.Split('/').Any(x => x is "" or "." or ".."))
            throw new ArgumentException(
                "ONTAP file paths must be canonical volume-relative paths.");
    }
}
