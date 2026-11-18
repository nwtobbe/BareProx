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
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Services.Migration;
using BareProx.Services.Migration.Safety;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Creates and verifies common wave snapshots after all sources are powered off.
/// Per-VM cutover snapshot creation is retired. Historical exact-identity cleanup
/// remains available for existing receipts; it never creates or adopts a snapshot.
/// </summary>
public sealed class NativeOntapCutoverSnapshotService
{
    public sealed record SnapshotReceipt(
        Guid VolumeUuid, Guid SnapshotUuid, string Name,
        DateTime VerifiedAtUtc);

    /// <summary>
    /// ONTAP explicitly refused a snapshot DELETE due to snapshot-backed
    /// clones. A rejected HTTP response is NOT an accepted/uncertain delete.
    /// Only this narrow, verified rejection may be durably journaled to allow
    /// a later independently guarded cleanup attempt.
    /// </summary>
    public sealed class SnapshotDeleteCloneBusyRejectedException(string message)
        : InvalidOperationException(message) { }
    private static readonly TimeSpan SharedSnapshotRecoveryWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SharedSnapshotRecoveryPollInterval = TimeSpan.FromSeconds(5);
    private sealed class SnapshotSubmissionUnconfirmedException(string message, Exception? inner = null)
        : IOException(message, inner) { }

    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    public NativeOntapCutoverSnapshotService() : this((delay, ct) => Task.Delay(delay, ct)) { }
    internal NativeOntapCutoverSnapshotService(Func<TimeSpan, CancellationToken, Task> wait) =>
        _wait = wait ?? throw new ArgumentNullException(nameof(wait));

    private static bool IsSnapshotCloneBusy(string message) =>
        message.Contains("Snapshot operation not allowed due to clones backed by snapshots", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("Volume has clones backed by snapshots", StringComparison.OrdinalIgnoreCase) ||
        // SIS Clone must be explicitly described as a snapshot dependency
        // or busy denial. Merely mentioning SIS Clone in an unrelated 409
        // cannot certify a DELETE as definitively rejected.
        (message.Contains("SIS Clone", StringComparison.OrdinalIgnoreCase) &&
         (message.Contains("depend", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("busy", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("in use", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("not allowed", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Requires the wave dispatcher's authenticated ALL-source-off barrier,
    /// persisted exact member roster and shared reference-counted cleanup.
    /// If the create response is lost, reconcile only the snapshot carrying
    /// this submission's unique comment on the exact volume. Never replay
    /// an uncertain POST or adopt a snapshot from a previous worker.
    /// </summary>
    internal async Task<SnapshotReceipt> CreateVerifiedSharedWaveAsync(
        HttpClient authenticatedOntap,
        BareProx.Services.Migration.Planning.NativeSharedCutoverWaveJournal.Cohort cohort,
        Func<CancellationToken, Task> requireDurableWaveAndOwners,
        Func<CancellationToken, Task> verifyAllSourcesPoweredOffAndPinned,
        TimeSpan timeout, CancellationToken ct,
        Func<NativeMigrationSnapshotService.WaitStatus, CancellationToken, Task>? reportOntapWait = null,
        Func<CancellationToken, Task>? priorWave = null,
        Action<string>? stage = null,
        Func<string, CancellationToken, Task>? reportRecovery = null)
    {
        ArgumentNullException.ThrowIfNull(authenticatedOntap);
        ArgumentNullException.ThrowIfNull(requireDurableWaveAndOwners);
        ArgumentNullException.ThrowIfNull(verifyAllSourcesPoweredOffAndPinned);
        if (!BareProx.Services.Migration.Planning.NativeSharedCutoverWaveJournal.IsValid(cohort) ||
            timeout <= TimeSpan.Zero)
            throw new InvalidDataException("Shared cutover snapshot requires an immutable verified wave/volume identity.");

        string route = $"storage/volumes/{cohort.VolumeUuid:D}/snapshots";
        return await new NativeMigrationSnapshotService(_wait).CreateAsync(
            authenticatedOntap, cohort.VolumeUuid, async token =>
            {
                stage?.Invoke("Checking the shared snapshot name");
                if (await LookupByNameAsync(authenticatedOntap, route, cohort.SnapshotName, token,
                        sharedRead: true).ConfigureAwait(false) is not null)
                    throw new IOException("Shared cutover snapshot name already exists. No reuse or retry is permitted.");

                // A name lookup may retry. Verify every source and its durable
                // owner after waiting, immediately before the single submission.
                stage?.Invoke("Verifying powered-off sources before snapshot");
                await verifyAllSourcesPoweredOffAndPinned(token).ConfigureAwait(false);
                await requireDurableWaveAndOwners(token).ConfigureAwait(false);
                // A different nonce is generated only after a definitive clone-busy rejection.
                string comment = $"BareProx shared wave {cohort.WaveId:N}, volume {cohort.VolumeUuid:N}, submission {Guid.NewGuid():N}";
                Guid? recovered = null;
                try
                {
                    stage?.Invoke("Requesting shared snapshot from ONTAP");
                    Guid jobId = await SubmitSharedSnapshotAsync(authenticatedOntap, route, cohort.SnapshotName,
                        comment, token).ConfigureAwait(false);
                    if (jobId != Guid.Empty)
                    {
                        stage?.Invoke("Waiting for ONTAP snapshot job");
                        await WaitJobAsync(authenticatedOntap, jobId, token, creatingSnapshot: true)
                            .ConfigureAwait(false);
                    }
                }
                catch (NativeOntapSnapshotCloneBusyRejectedException busy)
                {
                    stage?.Invoke("Checking for a snapshot after ONTAP reported clone dependencies");
                    if (await LookupByNameAsync(authenticatedOntap, route, cohort.SnapshotName, token,
                            sharedRead: true).ConfigureAwait(false) is not null)
                        throw new IOException("ONTAP reports clone-busy but the shared snapshot exists; manual review required.", busy);
                    throw;
                }
                catch (SnapshotSubmissionUnconfirmedException error)
                {
                    stage?.Invoke("Checking whether ONTAP created the snapshot");
                    if (reportRecovery is not null)
                        await reportRecovery($"{error.Message} Checking for the exact snapshot for up to two minutes.", token)
                            .ConfigureAwait(false);
                    recovered = await ReconcileSubmissionAsync(authenticatedOntap, route,
                        cohort.SnapshotName, comment, error, token).ConfigureAwait(false);
                }

                stage?.Invoke("Confirming the shared snapshot in ONTAP");
                await requireDurableWaveAndOwners(token).ConfigureAwait(false);
                var found = await LookupByNameAsync(authenticatedOntap, route, cohort.SnapshotName, token,
                    expectedComment: recovered.HasValue ? comment : null, sharedRead: true).ConfigureAwait(false);
                if (found is null || (recovered.HasValue && recovered != found))
                    throw new InvalidDataException("ONTAP shared snapshot creation completed without a matching exact snapshot UUID.");
                if (recovered.HasValue && reportRecovery is not null)
                    await reportRecovery($"Recovered the original shared snapshot {cohort.SnapshotName} ({found.Value:D}).", token)
                        .ConfigureAwait(false);
                return new SnapshotReceipt(cohort.VolumeUuid, found.Value, cohort.SnapshotName, DateTime.UtcNow);
            }, (status, token) => reportOntapWait is null ? Task.CompletedTask :
                reportOntapWait(status, token), ct, timeout, priorWave, stage, retryReads: true,
            queueIds: cohort.Members.Select(x => x.QueueId).ToArray()).ConfigureAwait(false);
    }

    private static async Task<Guid> SubmitSharedSnapshotAsync(HttpClient authenticatedOntap, string route,
        string name, string comment, CancellationToken token)
    {
        HttpResponseMessage response;
        try
        {
            response = await authenticatedOntap.PostAsJsonAsync(route, new
            {
                name,
                comment,
                snapmirror_label = "Migration"
            }, token).ConfigureAwait(false);
        }
        catch (HttpRequestException error) when (MigrationHttpReadRetry.IsTransientTransport(error))
        {
            throw new SnapshotSubmissionUnconfirmedException("The ONTAP snapshot POST response was lost.", error);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new SnapshotSubmissionUnconfirmedException("The ONTAP snapshot POST timed out.", error);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (response.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.Accepted))
            {
                if (MigrationHttpReadRetry.IsTransientStatus(response.StatusCode))
                    throw new SnapshotSubmissionUnconfirmedException(
                        $"The ONTAP snapshot POST returned HTTP {(int)response.StatusCode}.");
                if (IsSnapshotCloneBusy(body))
                    throw new NativeOntapSnapshotCloneBusyRejectedException(
                        $"ONTAP rejected final migration recovery snapshot ({(int)response.StatusCode}): {body}");
                throw new HttpRequestException(
                    $"ONTAP rejected final migration recovery snapshot ({(int)response.StatusCode}): {body}",
                    null, response.StatusCode);
            }

            Guid jobId = Guid.Empty;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    using var json = JsonDocument.Parse(body);
                    if (json.RootElement.ValueKind != JsonValueKind.Object)
                        throw new JsonException("The snapshot submission response is not an object.");
                    if (json.RootElement.TryGetProperty("job", out var job) &&
                        (job.ValueKind != JsonValueKind.Object ||
                         !job.TryGetProperty("uuid", out var jobUuid) ||
                         jobUuid.ValueKind != JsonValueKind.String ||
                         !Guid.TryParse(jobUuid.GetString(), out jobId) || jobId == Guid.Empty))
                        throw new JsonException("The snapshot submission response contains an invalid job UUID.");
                }
                catch (JsonException error)
                {
                    throw new SnapshotSubmissionUnconfirmedException(
                        "ONTAP accepted the shared snapshot request but its response was unreadable.", error);
                }
            }
            if (jobId == Guid.Empty && response.StatusCode == HttpStatusCode.Accepted)
                throw new SnapshotSubmissionUnconfirmedException(
                    "ONTAP accepted the shared snapshot request without a valid job UUID.");
            return jobId;
        }
    }

    private async Task<Guid> ReconcileSubmissionAsync(HttpClient ontap, string route,
        string name, string comment, SnapshotSubmissionUnconfirmedException submissionError, CancellationToken ct)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(SharedSnapshotRecoveryWindow);
        Exception lastError = submissionError;
        try
        {
            while (true)
            {
                try
                {
                    var found = await LookupByNameAsync(ontap, route, name, window.Token,
                        expectedComment: comment, sharedRead: true).ConfigureAwait(false);
                    if (found.HasValue) return found.Value;
                }
                catch (HttpRequestException error) when (MigrationHttpReadRetry.IsTransientTransport(error) ||
                    (error.StatusCode.HasValue && MigrationHttpReadRetry.IsTransientStatus(error.StatusCode.Value)))
                {
                    lastError = error;
                }
                catch (OperationCanceledException error) when (!window.IsCancellationRequested)
                {
                    lastError = error;
                }
                await _wait(SharedSnapshotRecoveryPollInterval, window.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && window.IsCancellationRequested)
        {
            throw new IOException(
                $"{submissionError.Message} Could not confirm the exact shared snapshot {name} within two minutes. Manual recovery is required.",
                lastError);
        }
    }

    public async Task RequireStillPresentAsync(
        HttpClient authenticatedOntap,
        SnapshotReceipt receipt,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authenticatedOntap);
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.VolumeUuid == Guid.Empty ||
            receipt.SnapshotUuid == Guid.Empty ||
            string.IsNullOrWhiteSpace(receipt.Name))
            throw new InvalidDataException("Recovery snapshot receipt is invalid.");
        var current = await LookupByNameAsync(authenticatedOntap,
            $"storage/volumes/{receipt.VolumeUuid:D}/snapshots",
            receipt.Name, ct).ConfigureAwait(false);
        if (current != receipt.SnapshotUuid)
            throw new InvalidOperationException(
                "Final ONTAP source recovery snapshot is missing or has changed identity.");
    }

    /// <summary>
    /// Remove only the exact attempt-owned cutover snapshot after migration
    /// completion. Never remove a safety snapshot or a mismatched receipt.
    /// </summary>
    public async Task DeleteVerifiedAsync(HttpClient authenticatedOntap,
        SnapshotReceipt receipt, int vmid, Guid attemptId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authenticatedOntap);
        ArgumentNullException.ThrowIfNull(receipt);
        if (vmid <= 0 || attemptId == Guid.Empty ||
            receipt.VolumeUuid == Guid.Empty || receipt.SnapshotUuid == Guid.Empty ||
            receipt.Name != $"bareprox-cutover-{vmid}-{attemptId:N}")
            throw new InvalidDataException("Snapshot deletion requires the exact cutover attempt identity.");

        await DeleteVerifiedIdentifiedAsync(authenticatedOntap, receipt, ct);
    }

    /// <summary>
    /// Delete a common snapshot ONLY after the independent group cleanup
    /// worker has committed a unique, exact group-wide durable DELETE intent.
    /// This service checks structural group/volume identity and never
    /// creates a new snapshot, changes VMware or retries uncertain DELETE.
    /// </summary>
    internal Task DeleteVerifiedSharedAsync(HttpClient authenticatedOntap,
        SnapshotReceipt receipt,
        BareProx.Services.Migration.Planning.NativeSharedCutoverWaveJournal.Cohort group,
        Func<CancellationToken, Task> requireExactCommittedGroupDeleteIntent,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authenticatedOntap);
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(requireExactCommittedGroupDeleteIntent);
        if (!BareProx.Services.Migration.Planning.NativeSharedCutoverWaveJournal.IsValid(group) ||
            receipt.VolumeUuid != group.VolumeUuid ||
            receipt.SnapshotUuid == Guid.Empty ||
            receipt.Name != group.SnapshotName)
            throw new InvalidDataException("Shared snapshot DELETE requires an exact frozen ONTAP group and UUID.");
        return DeleteVerifiedIdentifiedAsync(authenticatedOntap, receipt, ct,
            requireExactCommittedGroupDeleteIntent);
    }

    internal Task DeleteVerifiedSafetyAsync(HttpClient authenticatedOntap, SnapshotReceipt receipt, int vmid,
        Func<CancellationToken, Task> requireCommittedDeleteIntent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requireCommittedDeleteIntent);
        if (!MigrationSafetySnapshotRemoval.IsSafetySnapshotName(receipt.Name, vmid))
            throw new InvalidDataException("Expected a VM-owned migration safety snapshot.");

        return DeleteVerifiedIdentifiedAsync(authenticatedOntap, receipt, ct, requireCommittedDeleteIntent);
    }

    private async Task DeleteVerifiedIdentifiedAsync(
        HttpClient authenticatedOntap, SnapshotReceipt receipt, CancellationToken ct,
        Func<CancellationToken, Task>? verifyExactDeleteIntent = null)
    {
        await RequireStillPresentAsync(authenticatedOntap, receipt, ct)
            .ConfigureAwait(false);
        // The durable cleanup owner must still validate the exact committed DELETE intent
        // AFTER the final live snapshot read and BEFORE issuing DELETE.
        if (verifyExactDeleteIntent is not null)
            await verifyExactDeleteIntent(ct).ConfigureAwait(false);
        var route = $"storage/volumes/{receipt.VolumeUuid:D}/snapshots/{receipt.SnapshotUuid:D}";
        using var response = await authenticatedOntap.DeleteAsync(route, ct)
            .ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent
            or HttpStatusCode.Accepted))
        {
            // Retry ONLY definitive server-side rejection of this exact
            // DELETE, never timeout, transport errors or a job that ONTAP
            // accepted. Do not treat arbitrary 4xx/5xx as proof of rejection.
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                var rejectedBody = await response.Content.ReadAsStringAsync(ct)
                    .ConfigureAwait(false);
                if (IsSnapshotCloneBusy(rejectedBody))
                {
                    // Before allowing a durable explicit-rejection receipt
                    // (and therefore a later retry), independently confirm
                    // that the SAME snapshot UUID still exists on ONTAP.
                    await RequireStillPresentAsync(authenticatedOntap, receipt, ct)
                        .ConfigureAwait(false);
                    throw new SnapshotDeleteCloneBusyRejectedException(
                        "ONTAP explicitly rejected cutover snapshot deletion because SIS Clone or snapshot-backed clones still depend on it.");
                }
            }
            throw new HttpRequestException(
                $"ONTAP snapshot deletion returned HTTP {(int)response.StatusCode}.");
        }

        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var json = JsonDocument.Parse(body);
            if (!json.RootElement.TryGetProperty("job", out var job) ||
                !job.TryGetProperty("uuid", out var uuid) ||
                !Guid.TryParse(uuid.GetString(), out var jobId))
                throw new InvalidDataException("Snapshot delete was accepted without a verifiable ONTAP job.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            try
            {
                await WaitJobAsync(authenticatedOntap, jobId, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (SnapshotDeleteCloneBusyRejectedException)
            {
                // A terminal FAILED job with the exact clone-busy reason is
                // a definitive refusal, not an unknown in-flight DELETE.
                // Verify that the same UUID still exists before authorizing
                // the durable rejection receipt and a future guarded retry.
                // Lost/ambiguous verification stays fenced by the intent.
                await RequireStillPresentAsync(authenticatedOntap, receipt, ct)
                    .ConfigureAwait(false);
                throw;
            }
        }

        var remaining = await LookupByNameAsync(authenticatedOntap,
            $"storage/volumes/{receipt.VolumeUuid:D}/snapshots",
            receipt.Name, ct).ConfigureAwait(false);
        if (remaining is not null)
            throw new InvalidOperationException(
                "ONTAP still reports the cutover snapshot after deletion.");
    }

    private static async Task<Guid?> LookupByNameAsync(
        HttpClient client, string route, string name, CancellationToken ct,
        string? expectedComment = null, bool sharedRead = false)
    {
        string fields = expectedComment is null ? "uuid,name,state" : "uuid,name,state,comment";
        var url = route + "?name=" + Uri.EscapeDataString(name) +
            $"&fields={fields}&max_records=2";
        using var response = await (sharedRead
            ? MigrationHttpReadRetry.GetForSharedSnapshotAsync(client, url, ct, reconciling: expectedComment is not null)
            : MigrationHttpReadRetry.GetAsync(client, url, ct)).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!json.RootElement.TryGetProperty("records", out var records) ||
            records.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("ONTAP snapshot lookup returned no record array.");
        Guid? selected = null;
        bool pending = false;
        if (expectedComment is not null &&
            ((json.RootElement.TryGetProperty("_links", out var links) &&
              links.ValueKind == JsonValueKind.Object && links.TryGetProperty("next", out _)) ||
             (json.RootElement.TryGetProperty("errors", out var errors) &&
              errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)))
            throw new InvalidDataException("ONTAP returned an incomplete shared snapshot lookup.");
        foreach (var record in records.EnumerateArray())
        {
            if (!record.TryGetProperty("name", out var label) ||
                !string.Equals(label.GetString(), name, StringComparison.Ordinal))
                continue;
            if (!record.TryGetProperty("uuid", out var uuidValue) ||
                uuidValue.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(uuidValue.GetString(), out var uuid) || uuid == Guid.Empty)
                throw new InvalidDataException("ONTAP recovery snapshot has no valid UUID.");
            var state = record.TryGetProperty("state", out var stateValue) &&
                stateValue.ValueKind == JsonValueKind.String ? stateValue.GetString() : null;
            if (state is "invalid" or "partial")
                throw new InvalidDataException("ONTAP recovery snapshot is incomplete or invalid.");
            if (selected is not null)
                throw new InvalidDataException("Duplicate ONTAP recovery snapshots were returned.");
            if (expectedComment is not null)
            {
                if (!record.TryGetProperty("comment", out var actual) ||
                    actual.ValueKind != JsonValueKind.String || actual.GetString() != expectedComment)
                    throw new InvalidDataException("The existing shared snapshot does not match the original creation request.");
                // FlexVol responses can omit state. If it is reported, only
                // a valid snapshot can be used. An unknown state can settle.
                if (stateValue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
                    state is not ("valid" or "unknown"))
                    throw new InvalidDataException("The existing shared snapshot did not report a usable state.");
                pending = state == "unknown";
            }
            selected = uuid;
        }
        return pending ? null : selected;
    }

    private static async Task WaitJobAsync(
        HttpClient client, Guid id, CancellationToken ct, bool creatingSnapshot = false)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string uri = $"cluster/jobs/{id:D}?fields=state,message,code";
            using var response = await (creatingSnapshot
                ? MigrationHttpReadRetry.GetForSharedSnapshotAsync(client, uri, ct)
                : MigrationHttpReadRetry.GetAsync(client, uri, ct)).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var state = json.RootElement.GetProperty("state").GetString();
            if (string.Equals(state, "success", StringComparison.OrdinalIgnoreCase))
                return;
            if (state is "failure" or "error")
            {
                var reason = json.RootElement.TryGetProperty("message", out var msg) ? msg.ToString() : "Unknown failure.";
                var message = $"ONTAP recovery snapshot job {id:D} failed: " + reason;
                if (IsSnapshotCloneBusy(reason))
                {
                    if (creatingSnapshot)
                        throw new NativeOntapSnapshotCloneBusyRejectedException(message);
                    // Only the exact, terminal ONTAP failure qualifies. The
                    // caller independently rechecks unchanged snapshot UUID.
                    throw new SnapshotDeleteCloneBusyRejectedException(message);
                }
                throw new InvalidOperationException(message);
            }
            if (state is not ("running" or "queued" or "paused"))
                throw new InvalidOperationException(
                    "Unexpected ONTAP snapshot job state: " + state);
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
    }
}
