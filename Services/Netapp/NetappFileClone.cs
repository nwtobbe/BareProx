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


using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BareProx.Services.Migration;

namespace BareProx.Services.Netapp;

internal static class NetappFileClone
{
    /// <summary>
    /// ONTAP full-file clone: intentionally NO range parameter. A 202 response
    /// must yield a job UUID and verified terminal success/zero code. Any
    /// uncertain POST or polling outcome is final for this one-shot attempt.
    /// </summary>
    internal static async Task CloneWholeFileAsync(HttpClient ontap, Guid volume,
        string source, string destination, Func<Guid, Task> journalAccepted, CancellationToken ct,
        Action<Guid, string, TimeSpan>? reportWaiting = null)
    {
        var job = await SubmitWholeFileAsync(ontap, volume, source, destination, journalAccepted, ct);
        if (job.HasValue)
            await WaitForWholeFileCloneAsync(ontap, job.Value, ct, reportWaiting);
    }

    // Return after the POST and durable acceptance receipt, not after job completion.
    internal static async Task<Guid?> SubmitWholeFileAsync(HttpClient ontap, Guid volume,
        string source, string destination, Func<Guid, Task> journalAccepted, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post, "storage/file/clone")
        {
            Content = JsonContent.Create(new
            {
                volume = new { uuid = volume.ToString("D") },
                source_path = source, destination_path = destination,
                overwrite_destination = false
            })
        };
        using var response = await ontap.SendAsync(request, ct);
        if (response.StatusCode is not (HttpStatusCode.Accepted or HttpStatusCode.Created))
            throw new HttpRequestException("ONTAP rejected the full-file clone request.");
        var payload = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.Created && string.IsNullOrWhiteSpace(payload))
            return null;
        using var json = JsonDocument.Parse(payload);
        if (!json.RootElement.TryGetProperty("job", out var job) ||
            !Guid.TryParse(job.GetProperty("uuid").GetString(), out var jobId) ||
            jobId == Guid.Empty)
            throw new InvalidDataException("ONTAP clone response lacks a valid job UUID.");
        // Record the exact accepted ONTAP job before we begin waiting.
        // If persistence fails, the earlier one-way CloneIntent still
        // prevents any automatic resubmission.
        await journalAccepted(jobId);
        return jobId;
    }

    internal static async Task WaitForWholeFileCloneAsync(HttpClient ontap, Guid jobId,
        CancellationToken ct, Action<Guid, string, TimeSpan>? reportWaiting = null)
    {
        if (jobId == Guid.Empty) throw new ArgumentException("Clone job UUID is missing.", nameof(jobId));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromHours(4));
        var elapsed = Stopwatch.StartNew();
        var nextReport = TimeSpan.FromSeconds(15);
        while (true)
        {
            using var result = await MigrationHttpReadRetry.GetAsync(ontap,
                "cluster/jobs/" + jobId.ToString("D") + "?fields=state,code", deadline.Token);
            result.EnsureSuccessStatusCode();
            using var record = JsonDocument.Parse(await result.Content.ReadAsStringAsync(deadline.Token));
            string state = record.RootElement.GetProperty("state").GetString() ?? "";
            if (state.Equals("success", StringComparison.OrdinalIgnoreCase))
            {
                if (!record.RootElement.TryGetProperty("code", out var code) ||
                    !((code.ValueKind == JsonValueKind.Number && code.TryGetInt64(out long n) && n == 0) ||
                      (code.ValueKind == JsonValueKind.String && code.GetString() == "0")))
                    throw new InvalidDataException("ONTAP clone job lacks an explicit zero result code.");
                return;
            }
            if (state.Equals("failure", StringComparison.OrdinalIgnoreCase) ||
                state.Equals("error", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("ONTAP full-file clone job failed.");
            if (!state.Equals("running", StringComparison.OrdinalIgnoreCase) &&
                !state.Equals("queued", StringComparison.OrdinalIgnoreCase) &&
                !state.Equals("paused", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected ONTAP clone job state.");
            if (reportWaiting is not null && elapsed.Elapsed >= nextReport)
            {
                reportWaiting(jobId, state, elapsed.Elapsed);
                nextReport = elapsed.Elapsed + TimeSpan.FromSeconds(15);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
        }
    }
}
