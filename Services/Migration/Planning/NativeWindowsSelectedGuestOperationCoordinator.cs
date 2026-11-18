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
using System.Data;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// D4 Windows selected-operation execution checkpoint, NOT YET INVOKED by
/// queue dispatch. The old bundled automatic path stays unchanged. Once
/// per-operation admission is implemented, this coordinator can execute ONLY
/// the two operations whose guest binaries and postconditions already exist.
/// Every other selected operation fails closed rather than being ignored.
/// </summary>
internal sealed partial class NativeWindowsSelectedGuestOperationCoordinator
{
    private const string IntentStep = "GuestPrepSelectedWindowsIntent";
    private const string VerifiedStep = "GuestPrepSelectedWindowsVerified";
    private const string NetworkIntentStep = "GuestPrepSourceNetworkCaptureIntent";
    private const string NetworkVerifiedStep = "GuestPrepSourceNetworkCaptureVerified";
    private const string NetworkFingerprintIntentStep = "GuestPrepSourceNetworkFingerprintIntent";
    private const string NetworkFingerprintVerifiedStep = "GuestPrepSourceNetworkFingerprintVerified";
    private const string FirstBootPlanIntentStep = "GuestPrepNetworkFirstBootPlanIntent";
    private const string FirstBootPlanVerifiedStep = "GuestPrepNetworkFirstBootPlanVerified";
    private const string NetworkTaskIntentStep = "GuestPrepNetworkTaskRegisterIntent";
    private const string NetworkTaskVerifiedStep = "GuestPrepNetworkTaskRegisterVerified";
    private const string TargetObservationIntentStep = "GuestPrepD4TargetNetworkObserveIntent";
    private const string TargetObservationStep = "GuestPrepD4TargetStaticIpv4Observed";
    private const string DhcpTargetObservationIntentStep = "GuestPrepD4TargetDhcpIpv4ObserveIntent";
    private const string DhcpTargetObservationStep = "GuestPrepD4TargetDhcpIpv4Observed";
    private const string DhcpPolicyIntentStep = "GuestPrepD4DhcpPolicyObserveIntent";
    private const string DhcpPolicyObservedStep = "GuestPrepD4DhcpPolicyObserved";
    private const string DhcpFinalPolicyIntentStep = "GuestPrepD4DhcpFinalPolicyIntent";
    private const string DhcpFinalPolicyObservedStep = "GuestPrepD4DhcpFinalPolicyObserved";
    private const string SitePolicyStageIntentStep = "GuestPrepD4SitePolicyStageIntent";
    private const string SitePolicyStageVerifiedStep = "GuestPrepD4SitePolicyStageVerified";
    private const string SiteTcpObserveIntentStep = "GuestPrepD4SiteTcpObserveIntent";
    private const string SiteTcpObservedStep = "GuestPrepD4SiteTcpObserved";
    private const string D4TaskRetireIntentStep = "GuestPrepD4NetworkTaskRetireIntent";
    private const string D4TaskRetiredStep = "GuestPrepD4NetworkTaskRetired";

    private sealed record OperationIntent(
        int QueueItemId, Guid AttemptToken, int Revision,
        string PlanDigest, string Operation, string Phase);

    private sealed record OperationProof(
        OperationIntent Intent, string VcenterVmId, string BiosUuid,
        long ProcessId, long VerificationProcessId,
        DateTimeOffset StartedUtc, DateTimeOffset VerifiedUtc);

    // Source-side checkpoint ONLY. PreserveIpAddresses is a two-sided
    // operation; its D3 operation result cannot be Verified until Proxmox
    // first boot independently confirms the destination network identity.
    private sealed record NetworkCaptureIntent(
        int QueueItemId, Guid AttemptToken, int Revision, string PlanDigest,
        string VcenterVmId, string BiosUuid, string Nonce,
        DateTimeOffset ReservedUtc);

    private sealed record NetworkCaptureProof(
        NetworkCaptureIntent Intent, long CapturePid, long VerifyPid,
        DateTimeOffset StartedUtc, DateTimeOffset VerifiedUtc);

    private sealed record SourceNetworkFingerprintIntent(
        NetworkCaptureIntent Capture, DateTimeOffset ReservedUtc);

    private sealed record SourceNetworkFingerprintProof(
        SourceNetworkFingerprintIntent Intent, string Sha256, int ByteCount,
        string MappingSha256, int MappingByteCount, string SourceNicInventorySha256, int SourceNicCount,
        DateTimeOffset VerifiedUtc);

    private sealed record FirstBootNetworkPlanIntent(
        NetworkCaptureIntent Capture, DateTimeOffset ReservedUtc);

    private sealed record FirstBootNetworkPlanProof(
        FirstBootNetworkPlanIntent Intent, long GenerationPid, long VerifyPid,
        DateTimeOffset StartedUtc, DateTimeOffset VerifiedUtc);

    private sealed record NetworkTaskIntent(
        FirstBootNetworkPlanIntent Plan, DateTimeOffset ReservedUtc);

    private sealed record NetworkTaskProof(
        NetworkTaskIntent Intent, long RegistrationPid, long VerifyPid,
        DateTimeOffset StartedUtc, DateTimeOffset VerifiedUtc);

    private sealed record D4TargetObservationIntent(
        NetworkTaskIntent OriginalTask, int TargetVmId,
        DateTimeOffset ReservedUtc);

    private sealed record D4TargetObservationProof(
        D4TargetObservationIntent Intent, long QgaProcessId,
        DateTimeOffset ObservedUtc);

    // Policy observation is a second independent read-only QGA process.
    // It depends on the specific already verified original DHCP QGA receipt.
    private sealed record D4DhcpPolicyIntent(
        D4TargetObservationProof OriginalDhcp, DateTimeOffset ReservedUtc);

    private sealed record D4DhcpPolicyProof(
        D4DhcpPolicyIntent Intent, long QgaProcessId,
        DateTimeOffset ObservedUtc);

    private sealed record D4DhcpFinalPolicyIntent(
        D4DhcpPolicyProof OriginalPolicy, DateTimeOffset ReservedUtc);

    private sealed record D4DhcpFinalPolicyProof(
        D4DhcpFinalPolicyIntent Intent, long QgaProcessId,
        DateTimeOffset ObservedUtc);

    private sealed record D4SitePolicyStageIntent(
        NetworkCaptureIntent Capture, string ApprovedArtifactSha256,
        string PinnedOriginalMacMapSha256, string SourceNicInventorySha256, int SourceNicCount,
        int ByteCount, DateTimeOffset ReservedUtc);

    private sealed record D4SitePolicyStageProof(
        D4SitePolicyStageIntent Intent, string VcenterVmId, string BiosUuid,
        string NetworkNonce, string ArtifactSha256, int ByteCount,
        string SignedOriginalMacMapSha256, DateTimeOffset VerifiedUtc);

    private sealed record D4SiteTcpObserveIntent(
        D4SitePolicyStageProof OriginalSiteStage,
        D4DhcpFinalPolicyProof OriginalFinalPolicy,
        int TargetVmId, DateTimeOffset ReservedUtc);

    private sealed record D4SiteTcpObserveProof(
        D4SiteTcpObserveIntent Intent, long QgaProcessId,
        DateTimeOffset ObservedUtc);

    private sealed record D4TaskRetireIntent(
        D4TargetObservationIntent TargetObservation, DateTimeOffset ReservedUtc);

    private sealed record D4TaskRetiredProof(
        D4TaskRetireIntent Intent, long RemovalPid, long VerificationPid,
        DateTimeOffset VerifiedUtc);

    private readonly MigrationDbContext _db;
    private readonly NativeQcow2WindowsGuestStagingService _staging;
    private readonly NativeQcow2WindowsGuestPrepProcessService _provider;

    internal NativeWindowsSelectedGuestOperationCoordinator(
        MigrationDbContext db,
        NativeQcow2WindowsGuestStagingService staging,
        NativeQcow2WindowsGuestPrepProcessService provider)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _staging = staging ?? throw new ArgumentNullException(nameof(staging));
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    private static bool ValidSha256(string? value) => value is { Length: 64 } &&
        value.All(c => Uri.IsHexDigit(c) && !char.IsLower(c));

    private static bool Supports(GuestPrepOperation operation) =>
        operation is GuestPrepOperation.InjectVirtioScsi or
            GuestPrepOperation.InstallGuestAgentAndDrivers;

    private static string VerifiedReason(GuestPrepOperation operation) => operation switch
    {
        GuestPrepOperation.InjectVirtioScsi =>
            "WindowsScsiBindingIndependentlyVerified",
        GuestPrepOperation.InstallGuestAgentAndDrivers =>
            "WindowsGuestSoftwareRegistrationIndependentlyVerified",
        _ => throw new NotSupportedException(
            "Windows selected operation has no independent verification reason.")
    };

    private async Task<(MigrationQueueItem Queue, MigrationGuestPrepPlanRevision Plan)>
        RequireAuthorizedAsync(
            int queueId, Guid attempt, GuestPrepOperation operation,
            NativeQcow2WindowsGuestPrepProcessService.Request request,
            CancellationToken ct)
    {
        await RequireActiveConfigurationOwnerAsync(queueId, attempt, destination: false, ct).ConfigureAwait(false);
        if (!Supports(operation))
            throw new NotSupportedException(
                "Selected Windows Guest Prep operation has no independently verified provider.");
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(
            _db, queue, ct).ConfigureAwait(false) ??
            throw new InvalidOperationException("A saved D3 Windows Guest Prep plan is required.");
        await GuestPrepPlanStore.RequirePinnedAttemptAsync(
            _db, queue, attempt, ct).ConfigureAwait(false);
        if (plan.Provider != GuestPrepProvider.Windows.ToString() ||
            !string.Equals(plan.VcenterVmId, request.ExactVcenterVmId, StringComparison.Ordinal) ||
            !string.Equals(plan.BiosUuid,
                NativeVmwarePowerGuard.NormalizeBiosUuid(request.ExpectedSourceBiosUuid),
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The selected Windows operation is not bound to the original authenticated VMware source.");
        var operationRow = await _db.Set<MigrationGuestPrepPlanOperation>()
            .AsNoTracking().SingleOrDefaultAsync(x =>
                x.QueueItemId == queueId && x.Revision == plan.Revision &&
                x.Operation == operation.ToString(), ct).ConfigureAwait(false);
        if (operationRow is null || !operationRow.Selected ||
            operationRow.Phase != GuestPrepPhase.BeforeShutdown.ToString())
            throw new InvalidOperationException(
                "The immutable Guest Prep plan did not select this Windows operation before shutdown.");

        if (operation == GuestPrepOperation.InstallGuestAgentAndDrivers)
        {
            // Never silently perform the SCSI action as a hidden dependency.
            // Require one real SCSI verification result for this exact
            // attempt. The legacy bundle verifier or this new coordinator can
            // produce the result, but a plan selection alone never can.
            var predecessor = await _db.Set<MigrationGuestPrepOperationResult>()
                .AsNoTracking().Where(x =>
                    x.QueueItemId == queueId &&
                    x.Revision == plan.Revision &&
                    x.AttemptToken == attempt &&
                    x.Operation == nameof(GuestPrepOperation.InjectVirtioScsi))
                .OrderBy(x => x.QueueItemId).ThenBy(x => x.Revision).ThenBy(x => x.Operation).ThenBy(x => x.AttemptToken).ThenBy(x => x.Sequence).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
            if (predecessor.Length != 1 ||
                predecessor[0].State != GuestPrepExecutionState.Verified.ToString() ||
                predecessor[0].Sequence != 1)
                throw new InvalidOperationException(
                    "Guest software installation requires a verified VirtIO SCSI predecessor for this attempt.");

            // The result row alone does not prove that the SCSI binding was
            // inspected. Accept only one of the two known independently
            // verified origins, and require its corresponding durable proof.
            if (predecessor[0].ReasonCode == "WindowsVirtioScsiBindingVerified")
            {
                await NativeWindowsVirtioScsiEvidence.RequireVerifiedAsync(
                    _db, queueId, attempt, ct).ConfigureAwait(false);
            }
            else if (predecessor[0].ReasonCode == VerifiedReason(
                         GuestPrepOperation.InjectVirtioScsi))
            {
                if (!await HasVerifiedAsync(queueId, attempt, plan,
                        GuestPrepOperation.InjectVirtioScsi, ct).ConfigureAwait(false))
                    throw new InvalidDataException(
                        "Selected VirtIO SCSI result has no verified execution receipt.");
            }
            else
            {
                throw new InvalidDataException(
                    "VirtIO SCSI predecessor does not have a recognized independent proof.");
            }
        }
        return (queue, plan);
    }

    private async Task<OperationIntent?> FindUniqueIntentAsync(
        int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan,
        GuestPrepOperation operation, CancellationToken ct)
    {
        var intentRows = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == IntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(16)
            .ToArrayAsync(ct).ConfigureAwait(false);
        if (intentRows.Length >= 16)
            throw new InvalidDataException("Ambiguous selected-operation intent journal.");
        OperationIntent? match = null;
        foreach (var json in intentRows)
        {
            OperationIntent? intent;
            try { intent = JsonSerializer.Deserialize<OperationIntent>(json ?? ""); }
            catch (JsonException)
            {
                throw new InvalidDataException("Selected-operation intent journal is malformed.");
            }
            if (intent is null || intent.QueueItemId != queueId ||
                intent.AttemptToken != attempt || intent.Revision != plan.Revision ||
                intent.PlanDigest != plan.PlanDigest ||
                intent.Phase != GuestPrepPhase.BeforeShutdown.ToString() ||
                !Enum.TryParse<GuestPrepOperation>(intent.Operation, out var parsed) ||
                !Supports(parsed))
                throw new InvalidDataException("Selected-operation intent does not match the original attempt.");
            if (parsed == operation)
            {
                if (match is not null)
                    throw new InvalidDataException("Duplicate selected-operation intent.");
                match = intent;
            }
        }
        return match;
    }

    private async Task<bool> HasVerifiedAsync(
        int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan,
        GuestPrepOperation operation, CancellationToken ct)
    {
        var records = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == VerifiedStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(16)
            .ToArrayAsync(ct).ConfigureAwait(false);
        if (records.Length >= 16)
            throw new InvalidDataException("Ambiguous selected-operation proof journal.");
        OperationProof? matchingReceipt = null;
        foreach (var json in records)
        {
            OperationProof? receipt;
            try { receipt = JsonSerializer.Deserialize<OperationProof>(json ?? ""); }
            catch (JsonException)
            {
                throw new InvalidDataException("Selected-operation completion receipt is malformed.");
            }
            if (receipt is null || receipt.Intent is null ||
                receipt.Intent.QueueItemId != queueId ||
                receipt.Intent.AttemptToken != attempt ||
                receipt.Intent.Revision != plan.Revision ||
                receipt.Intent.PlanDigest != plan.PlanDigest ||
                receipt.Intent.Phase != GuestPrepPhase.BeforeShutdown.ToString() ||
                !Enum.TryParse<GuestPrepOperation>(receipt.Intent.Operation, out var parsed) ||
                !Supports(parsed) ||
                receipt.ProcessId <= 0 || receipt.VerificationProcessId <= 0 ||
                receipt.ProcessId == receipt.VerificationProcessId ||
                string.IsNullOrWhiteSpace(receipt.VcenterVmId) ||
                receipt.VcenterVmId != plan.VcenterVmId ||
                receipt.BiosUuid != plan.BiosUuid ||
                receipt.StartedUtc == default ||
                receipt.VerifiedUtc < receipt.StartedUtc ||
                receipt.VerifiedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
                throw new InvalidDataException("Selected-operation completion mismatches original claim.");
            if (parsed == operation)
            {
                if (matchingReceipt is not null)
                    throw new InvalidDataException("Duplicate selected-operation completion.");
                // The completion must refer to the single original durable
                // intent, not merely repeat a matching attempt/revision.
                var intent = await FindUniqueIntentAsync(
                    queueId, attempt, plan, operation, ct).ConfigureAwait(false);
                if (intent is null || receipt.Intent != intent)
                    throw new InvalidDataException(
                        "Selected-operation completion has no matching original intent.");
                matchingReceipt = receipt;
            }
        }
        // A verified journal and its operation result are committed together.
        // Neither one may be trusted alone, even when its plan revision and
        // attempt token look valid. Reject conflicting older attempts as well.
        var resultRows = await _db.Set<MigrationGuestPrepOperationResult>()
            .AsNoTracking()
            .Where(x => x.QueueItemId == queueId &&
                x.Operation == operation.ToString())
            .OrderBy(x => x.QueueItemId).ThenBy(x => x.Revision).ThenBy(x => x.Operation).ThenBy(x => x.AttemptToken).ThenBy(x => x.Sequence).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        if (matchingReceipt is not null)
        {
            if (resultRows.Length != 1 ||
                resultRows[0].Revision != plan.Revision ||
                resultRows[0].AttemptToken != attempt ||
                resultRows[0].Sequence != 1 ||
                resultRows[0].State != GuestPrepExecutionState.Verified.ToString() ||
                resultRows[0].ReasonCode != VerifiedReason(operation) ||
                resultRows[0].ObservedUtc != matchingReceipt.VerifiedUtc.UtcDateTime)
                throw new InvalidDataException(
                    "Windows verified result and its independent process receipt disagree.");
        }
        else if (resultRows.Length != 0)
        {
            throw new InvalidDataException(
                "Windows operation result exists without its verified execution receipt.");
        }
        return matchingReceipt is not null;
    }

    // Common immutable D3 plan/attempt/source fence for the two Windows
    // network planning checkpoints; never authorizes target IP restoration.
    private async Task<(MigrationQueueItem Queue, MigrationGuestPrepPlanRevision Plan)>
        RequireBoundNetworkPlanAsync(int queueId, Guid attempt,
            NativeQcow2WindowsGuestPrepProcessService.Request request,
            CancellationToken ct)
    {
        await RequireActiveConfigurationOwnerAsync(queueId, attempt, destination: false, ct).ConfigureAwait(false);
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(
            _db, queue, ct).ConfigureAwait(false) ??
            throw new InvalidOperationException(
                "Source network capture requires the original D3 Windows plan.");
        await GuestPrepPlanStore.RequirePinnedAttemptAsync(
            _db, queue, attempt, ct).ConfigureAwait(false);
        if (plan.Provider != GuestPrepProvider.Windows.ToString() ||
            string.IsNullOrWhiteSpace(plan.VcenterVmId) ||
            plan.VcenterVmId != request.ExactVcenterVmId ||
            plan.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(
                request.ExpectedSourceBiosUuid))
            throw new InvalidOperationException(
                "Source network capture does not belong to the pinned Windows VM.");
        var selected = await _db.Set<MigrationGuestPrepPlanOperation>()
            .AsNoTracking().SingleOrDefaultAsync(x =>
                x.QueueItemId == queueId && x.Revision == plan.Revision &&
                x.Operation == nameof(GuestPrepOperation.PreserveIpAddresses), ct)
            .ConfigureAwait(false);
        if (selected is null || !selected.Selected ||
            selected.Phase != GuestPrepPhase.AfterFirstBoot.ToString())
            throw new InvalidOperationException(
                "The original plan did not select Windows first-boot IP preservation.");
        return (queue, plan);
    }


    // The source capture checkpoint must be independently paired with the
    // original durable intent. A log message saying "verified" is not proof.
    private async Task<NetworkCaptureIntent> RequireVerifiedSourceNetworkAsync(
        int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan,
        CancellationToken ct)
    {
        var intents = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == NetworkIntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        var receipts = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == NetworkVerifiedStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        if (intents.Length != 1 || receipts.Length != 1)
            throw new InvalidDataException(
                "First-boot plan requires exactly one verified source NIC capture.");
        NetworkCaptureIntent? original;
        NetworkCaptureProof? completed;
        try
        {
            original = JsonSerializer.Deserialize<NetworkCaptureIntent>(
                intents[0] ?? "");
            completed = JsonSerializer.Deserialize<NetworkCaptureProof>(
                receipts[0] ?? "");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Source NIC capture intent or proof is malformed.");
        }
        if (original is null || completed?.Intent is null ||
            completed.Intent != original ||
            original.QueueItemId != queueId ||
            original.AttemptToken != attempt ||
            original.Revision != plan.Revision ||
            original.PlanDigest != plan.PlanDigest ||
            original.VcenterVmId != plan.VcenterVmId ||
            original.BiosUuid != plan.BiosUuid ||
            original.Nonce.Length != 32 ||
            original.Nonce.Any(ch => !Uri.IsHexDigit(ch)) ||
            original.Nonce != original.Nonce.ToLowerInvariant() ||
            original.ReservedUtc == default ||
            completed.CapturePid <= 0 || completed.VerifyPid <= 0 ||
            completed.CapturePid == completed.VerifyPid ||
            completed.StartedUtc < original.ReservedUtc ||
            completed.VerifiedUtc < completed.StartedUtc ||
            completed.VerifiedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Source NIC capture is not original-attempt-bound independent evidence.");
        return original;
    }

    /// <summary>
    /// DORMANT source-side D4 site TCP policy upload/read-back. A future
    /// authenticated operator path must first approve the nonce-FREE exact
    /// policy bytes in the migration DB BEFORE initial native guest staging.
    /// This method runs only AFTER original D4 capture+SHA fingerprint, then
    /// records one-way intent BEFORE any signed vCenter guest-file transfer.
    /// No live queue worker invokes it, no destination QGA probe is run, and
    /// it does not retire any task or verify PreserveIpAddresses.
    /// </summary>
    internal async Task<NativeWindowsD4SitePolicyTransfer.Receipt>
        StageApprovedSitePolicyOnceAsync(
            int queueId, Guid attempt, string originalNetworkNonce,
            byte[] originalApprovedPolicyBytes,
            HttpClient authenticatedVcenter,
            HttpClientHandler signedTransferHandler,
            NativeQcow2WindowsGuestPrepProcessService.Request request,
            CancellationToken ct, bool allowUntrustedCertificate = false)
    {
        ArgumentNullException.ThrowIfNull(authenticatedVcenter);
        ArgumentNullException.ThrowIfNull(signedTransferHandler);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(originalApprovedPolicyBytes);
        NativeWindowsSignedGuestTransferPolicy.Require(
            signedTransferHandler, allowUntrustedCertificate);

        // The original guest helper payload and exact mapped VMware VM
        // were already staged and independently verified by the D4 source
        // network capture. No custom replay of staging is permitted here.
        _ = await _staging.RequireStagedAsync(queueId, attempt, request, ct)
            .ConfigureAwait(false);
        var artifact = await D4SiteTargetPolicy.MaterializeForOriginalNonceAsync(
            _db, queueId, attempt, originalNetworkNonce,
            originalApprovedPolicyBytes, ct).ConfigureAwait(false);

        D4SitePolicyStageIntent intent;
        await using (var tx = await _db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(
                queueId, attempt, request, ct).ConfigureAwait(false);
            var capture = await RequireVerifiedSourceNetworkAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var fingerprint = await RequirePinnedSourceFingerprintAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            if (capture.Nonce != originalNetworkNonce ||
                fingerprint.Intent.Capture != capture ||
                await _db.Set<MigrationQueueLog>().AsNoTracking()
                    .AnyAsync(x => x.ItemId == queueId &&
                        (x.Step == SitePolicyStageIntentStep ||
                         x.Step == SitePolicyStageVerifiedStep ||
                         x.Step == D4TaskRetireIntentStep ||
                         x.Step == D4TaskRetiredStep), ct)
                    .ConfigureAwait(false))
                throw new InvalidOperationException(
                    "D4 site policy upload already reserved or original capture/fingerprint changed; never retry an uncertain transfer.");

            // Read-only original approval and nonce authorization are
            // rechecked INSIDE the reservation transaction.
            var verifiedArtifact =
                await D4SiteTargetPolicy.MaterializeForOriginalNonceAsync(
                    _db, queueId, attempt, originalNetworkNonce,
                    originalApprovedPolicyBytes, ct).ConfigureAwait(false);
            if (verifiedArtifact.FileName != artifact.FileName ||
                !string.Equals(verifiedArtifact.Sha256, artifact.Sha256,
                    StringComparison.Ordinal) ||
                !CryptographicOperations.FixedTimeEquals(
                    verifiedArtifact.Bytes, artifact.Bytes))
                throw new InvalidDataException(
                    "D4 original site target artifact bytes changed during reservation.");

            intent = new D4SitePolicyStageIntent(
                capture, artifact.Sha256, fingerprint.MappingSha256,
                fingerprint.SourceNicInventorySha256, fingerprint.SourceNicCount, artifact.Bytes.Length, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name,
                Utc = DateTime.UtcNow, Step = SitePolicyStageIntentStep,
                Level = "Info", DataJson = JsonSerializer.Serialize(intent),
                Message = "Original approved D4 site policy guest upload reserved before signed transfer; no retry after unknown result."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        // Once the intent exists, any failure / disconnect requires an
        // operator investigation. NEVER make a second upload attempt.
        // The approved target policy must match the independently signed
        // staged original source-to-target MAC map, not merely NicsJson.
        // The exact original mapping hash comes from migration SQLite and
        // must be rechecked by the transport BEFORE any site policy upload.
        var originalPlan = (await RequireBoundNetworkPlanAsync(
            queueId, attempt, request, ct).ConfigureAwait(false)).Plan;
        var receipt = await NativeWindowsD4SitePolicyTransfer
            .UploadAndReadbackOnceAsync(authenticatedVcenter,
                signedTransferHandler, request, originalNetworkNonce,
                artifact, intent.PinnedOriginalMacMapSha256,
                (await RequirePinnedSourceFingerprintAsync(queueId, attempt, originalPlan, ct).ConfigureAwait(false)).Sha256,
                intent.SourceNicInventorySha256, intent.SourceNicCount,
                signedMapBytes =>
                {
                    var matchedSha = D4SiteTargetPolicy
                        .VerifyOriginalStagedMacOwnership(
                            originalApprovedPolicyBytes, originalPlan.NicsJson,
                            signedMapBytes, intent.PinnedOriginalMacMapSha256);
                    if (!string.Equals(matchedSha,
                        intent.PinnedOriginalMacMapSha256, StringComparison.Ordinal))
                        throw new InvalidDataException(
                            "Original site-policy MAC ownership fingerprint changed.");
                }, ct, allowUntrustedCertificate).ConfigureAwait(false);

        await using (var tx = await _db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(
                queueId, attempt, request, ct).ConfigureAwait(false);
            var capture = await RequireVerifiedSourceNetworkAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var fingerprint = await RequirePinnedSourceFingerprintAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var rows = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId &&
                    x.Step == SitePolicyStageIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
                .ConfigureAwait(false);
            D4SitePolicyStageIntent? original;
            try
            {
                original = rows.Length == 1
                    ? JsonSerializer.Deserialize<D4SitePolicyStageIntent>(
                        rows[0] ?? "") : null;
            }
            catch (JsonException)
            {
                throw new InvalidDataException(
                    "D4 site policy original upload intent is malformed.");
            }
            if (original is null || original != intent ||
                original.Capture != capture ||
                fingerprint.Intent.Capture != capture ||
                original.ApprovedArtifactSha256 != artifact.Sha256 ||
                original.PinnedOriginalMacMapSha256 != fingerprint.MappingSha256 ||
                original.ByteCount != artifact.Bytes.Length ||
                original.ReservedUtc == default ||
                receipt.VcenterVmId != plan.VcenterVmId ||
                receipt.BiosUuid != plan.BiosUuid ||
                receipt.NetworkNonce != originalNetworkNonce ||
                receipt.ArtifactSha256 != original.ApprovedArtifactSha256 ||
                receipt.ByteCount != original.ByteCount ||
                receipt.OriginalMacMapSha256 != fingerprint.MappingSha256 ||
                original.SourceNicInventorySha256 != fingerprint.SourceNicInventorySha256 ||
                original.SourceNicCount != fingerprint.SourceNicCount ||
                receipt.SourceNicInventorySha256 != fingerprint.SourceNicInventorySha256 ||
                receipt.SourceNicCount != fingerprint.SourceNicCount ||
                receipt.VerifiedUtc < original.ReservedUtc ||
                receipt.VerifiedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId &&
                        x.Step == SitePolicyStageVerifiedStep, ct)
                    .ConfigureAwait(false))
                throw new InvalidDataException(
                    "D4 site policy signed guest read-back differs from original approved upload/attempt.");

            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = SitePolicyStageVerifiedStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(new D4SitePolicyStageProof(
                    intent, receipt.VcenterVmId, receipt.BiosUuid,
                    receipt.NetworkNonce, receipt.ArtifactSha256,
                    receipt.ByteCount, receipt.OriginalMacMapSha256,
                    receipt.VerifiedUtc)),
                Message = "Original Windows D4 site target policy bytes independently verified via vCenter signed read-back; no TCP probe or network completion authorized."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return receipt;
    }

    /// <summary>
    /// Reserve a unique Windows source-network capture, then launch two
    /// read-only, source-bound Guest Operations processes. This method is
    /// dormant and does NOT claim that PreserveIpAddresses succeeded or
    /// create any MigrationGuestPrepOperationResult.
    /// </summary>
    internal async Task<NativeQcow2WindowsGuestPrepProcessService.IndependentOperationReceipt>
        CaptureSourceNetworkAsync(int queueId, Guid attempt,
            HttpClient authenticatedVcenter,
            NativeQcow2WindowsGuestPrepProcessService.Request request,
            CancellationToken ct)
    {
        _ = await _staging.RequireStagedAsync(queueId, attempt, request, ct)
            .ConfigureAwait(false);

        NetworkCaptureIntent intent;
        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(queueId, attempt, request, ct)
                .ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking()
                .AnyAsync(x => x.ItemId == queueId &&
                    (x.Step == NetworkIntentStep || x.Step == NetworkVerifiedStep),
                    ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "Network capture already started; never replay an uncertain guest operation.");

            intent = new NetworkCaptureIntent(
                queueId, attempt, plan.Revision, plan.PlanDigest,
                plan.VcenterVmId!, plan.BiosUuid, Guid.NewGuid().ToString("N"),
                DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = NetworkIntentStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(intent),
                Message = "Independent source network capture reserved; first-boot network restoration has not run."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        // A lost VMware response leaves the durable intent behind, not a
        // retry instruction. The generated artifact name is nonce-bound.
        var observed = await _provider.CaptureSourceNetworkAsync(
            authenticatedVcenter, request, intent.Nonce, ct).ConfigureAwait(false);

        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(queueId, attempt, request, ct)
                .ConfigureAwait(false);
            var originals = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId && x.Step == NetworkIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
                .ConfigureAwait(false);
            NetworkCaptureIntent? original;
            try
            {
                original = originals.Length == 1
                    ? JsonSerializer.Deserialize<NetworkCaptureIntent>(originals[0] ?? "")
                    : null;
            }
            catch (JsonException)
            {
                throw new InvalidDataException("Original source network capture intent is malformed.");
            }
            if (original is null || original != intent ||
                original.Revision != plan.Revision ||
                original.PlanDigest != plan.PlanDigest ||
                observed.Operation != "CaptureSourceNetwork" ||
                observed.VcenterVmId != plan.VcenterVmId ||
                observed.BiosUuid != plan.BiosUuid ||
                observed.ExitCode != 0 ||
                observed.GuestProcessId <= 0 ||
                observed.VerificationGuestProcessId <= 0 ||
                observed.GuestProcessId == observed.VerificationGuestProcessId ||
                observed.StartedUtc < intent.ReservedUtc ||
                observed.CompletedUtc < observed.StartedUtc ||
                observed.VerificationCompletedUtc < observed.CompletedUtc ||
                observed.VerificationCompletedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId && x.Step == NetworkVerifiedStep,
                    ct).ConfigureAwait(false))
                throw new InvalidDataException(
                    "Source network capture/verification does not match the original attempt.");

            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = NetworkVerifiedStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(new NetworkCaptureProof(
                    intent, observed.GuestProcessId,
                    observed.VerificationGuestProcessId,
                    observed.StartedUtc, observed.VerificationCompletedUtc)),
                Message = "Source NIC configuration captured and independently checked against staged MAC identities; first-boot restore still pending."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return observed;
    }

    /// <summary>
    /// Independent D4 capture *content* checkpoint. This is a read-only
    /// source transfer initiated only after the original source capture
    /// and its distinct verification PID succeeded. A one-way intent is
    /// stored before VMware grants a signed HTTPS read URL; actual bytes
    /// are hashed in BareProx and only the fingerprint is persisted.
    /// This method is dormant and never writes guest IP settings.
    /// </summary>
    internal async Task<NativeQcow2WindowsGuestPrepProcessService.SourceNetworkFingerprint>
        FingerprintSourceNetworkAsync(int queueId, Guid attempt,
            HttpClient authenticatedVcenter, HttpClientHandler signedTransferHandler,
            NativeQcow2WindowsGuestPrepProcessService.Request request,
            CancellationToken ct, bool allowUntrustedCertificate = false)
    {
        NativeWindowsSignedGuestTransferPolicy.Require(
            signedTransferHandler, allowUntrustedCertificate);
        _ = await _staging.RequireStagedAsync(queueId, attempt, request, ct)
            .ConfigureAwait(false);
        SourceNetworkFingerprintIntent intent;
        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(
                queueId, attempt, request, ct).ConfigureAwait(false);
            var capture = await RequireVerifiedSourceNetworkAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queueId &&
                    (x.Step == NetworkFingerprintIntentStep ||
                     x.Step == NetworkFingerprintVerifiedStep), ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "Source NIC content read-back previously started; an unknown transfer must not be repeated.");
            intent = new SourceNetworkFingerprintIntent(capture, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name,
                Utc = DateTime.UtcNow, Step = NetworkFingerprintIntentStep,
                Level = "Info", DataJson = JsonSerializer.Serialize(intent),
                Message = "Original Windows NIC capture content read-back reserved, before signed VMware transfer."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var fingerprint = await _provider.ReadSourceNetworkFingerprintAsync(
            authenticatedVcenter, signedTransferHandler, request,
            intent.Capture.Nonce, ct, allowUntrustedCertificate).ConfigureAwait(false);

        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(
                queueId, attempt, request, ct).ConfigureAwait(false);
            var capture = await RequireVerifiedSourceNetworkAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var originalRows = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId &&
                    x.Step == NetworkFingerprintIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
            SourceNetworkFingerprintIntent? original;
            try
            {
                original = originalRows.Length == 1
                    ? JsonSerializer.Deserialize<SourceNetworkFingerprintIntent>(
                        originalRows[0] ?? "")
                    : null;
            }
            catch (JsonException)
            {
                throw new InvalidDataException("Original network content fingerprint intent is malformed.");
            }
            if (original is null || original != intent ||
                original.Capture != capture ||
                fingerprint.Nonce != capture.Nonce ||
                fingerprint.VcenterVmId != plan.VcenterVmId ||
                fingerprint.BiosUuid != plan.BiosUuid ||
                fingerprint.ByteCount is < 64 or > 8_388_608 ||
                fingerprint.MappingByteCount is < 2 or > 65_536 ||
                !ValidSha256(fingerprint.SourceNicInventorySha256) || fingerprint.SourceNicCount is < 1 or > 32 ||
                fingerprint.Sha256.Length != 64 ||
                fingerprint.Sha256.Any(ch => !Uri.IsHexDigit(ch) || char.IsLower(ch)) ||
                fingerprint.MappingSha256.Length != 64 ||
                fingerprint.MappingSha256.Any(ch => !Uri.IsHexDigit(ch) || char.IsLower(ch)) ||
                fingerprint.ObservedUtc < intent.ReservedUtc ||
                fingerprint.ObservedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId &&
                        x.Step == NetworkFingerprintVerifiedStep, ct).ConfigureAwait(false))
                throw new InvalidDataException(
                    "Original source NIC byte fingerprint disagrees with pinned source capture.");
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name,
                Utc = DateTime.UtcNow, Step = NetworkFingerprintVerifiedStep,
                Level = "Info",
                DataJson = JsonSerializer.Serialize(new SourceNetworkFingerprintProof(
                    intent, fingerprint.Sha256, fingerprint.ByteCount,
                    fingerprint.MappingSha256, fingerprint.MappingByteCount,
                    fingerprint.SourceNicInventorySha256, fingerprint.SourceNicCount, fingerprint.ObservedUtc)),
                Message = "Original source NIC capture and MAC mapping SHA-256/byte counts pinned in migration SQLite; NIC data was not logged."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return fingerprint;
    }

    private async Task<SourceNetworkFingerprintProof> RequirePinnedSourceFingerprintAsync(
        int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan,
        CancellationToken ct)
    {
        var capture = await RequireVerifiedSourceNetworkAsync(
            queueId, attempt, plan, ct).ConfigureAwait(false);
        var intents = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == NetworkFingerprintIntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        var receipts = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == NetworkFingerprintVerifiedStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        if (intents.Length != 1 || receipts.Length != 1)
            throw new InvalidDataException(
                "Original source-network bytes must be independently pinned before firstboot network planning.");
        SourceNetworkFingerprintIntent? intent;
        SourceNetworkFingerprintProof? proof;
        try
        {
            intent = JsonSerializer.Deserialize<SourceNetworkFingerprintIntent>(intents[0] ?? "");
            proof = JsonSerializer.Deserialize<SourceNetworkFingerprintProof>(receipts[0] ?? "");
        }
        catch (JsonException)
        {
            throw new InvalidDataException(
                "Pinned original Windows source NIC byte receipt is malformed.");
        }
        if (intent is null || proof?.Intent is null ||
            intent.Capture != capture || proof.Intent != intent ||
            intent.ReservedUtc < capture.ReservedUtc ||
            proof.ByteCount is < 64 or > 8_388_608 ||
            proof.MappingByteCount is < 2 or > 65_536 ||
            !ValidSha256(proof.SourceNicInventorySha256) || proof.SourceNicCount is < 1 or > 32 ||
            proof.Sha256 is null || proof.Sha256.Length != 64 ||
            proof.Sha256.Any(ch => !Uri.IsHexDigit(ch) || char.IsLower(ch)) ||
            proof.MappingSha256 is null || proof.MappingSha256.Length != 64 ||
            proof.MappingSha256.Any(ch => !Uri.IsHexDigit(ch) || char.IsLower(ch)) ||
            proof.VerifiedUtc < intent.ReservedUtc ||
            proof.VerifiedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "Original source-network SHA-256 journal mismatches the pinned attempt.");
        return proof;
    }

    /// <summary>
    /// D4 network-only first-boot script GENERATION. This does not register
    /// a startup task, run a destination guest, perform IP restoration or
    /// write a PreserveIpAddresses operation result. The generated script
    /// is an attempt-nonce-bound temporary transport artifact in the guest.
    /// </summary>
    internal async Task<NativeQcow2WindowsGuestPrepProcessService.IndependentOperationReceipt>
        PrepareNetworkFirstBootPlanAsync(int queueId, Guid attempt,
            HttpClient authenticatedVcenter,
            NativeQcow2WindowsGuestPrepProcessService.Request request,
            CancellationToken ct)
    {
        _ = await _staging.RequireStagedAsync(queueId, attempt, request, ct)
            .ConfigureAwait(false);
        FirstBootNetworkPlanIntent planned;
        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(
                queueId, attempt, request, ct).ConfigureAwait(false);
            var capture = await RequireVerifiedSourceNetworkAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            _ = await RequirePinnedSourceFingerprintAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queueId &&
                    (x.Step == FirstBootPlanIntentStep ||
                     x.Step == FirstBootPlanVerifiedStep), ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "First-boot script planning already started; automatic replay is forbidden.");
            planned = new FirstBootNetworkPlanIntent(capture, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = FirstBootPlanIntentStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(planned),
                Message = "Unregistered first-boot network script generation reserved; no destination changes authorized."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        // The provider never passes --register/--apply/--yes. A lost VMware
        // reply remains UNKNOWN and the durable intent prevents replay.
        var result = await _provider.PrepareNetworkFirstBootPlanAsync(
            authenticatedVcenter, request, planned.Capture.Nonce, ct)
            .ConfigureAwait(false);

        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(
                queueId, attempt, request, ct).ConfigureAwait(false);
            var capture = await RequireVerifiedSourceNetworkAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            _ = await RequirePinnedSourceFingerprintAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var entries = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId && x.Step == FirstBootPlanIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
                .ConfigureAwait(false);
            FirstBootNetworkPlanIntent? original;
            try
            {
                original = entries.Length == 1
                    ? JsonSerializer.Deserialize<FirstBootNetworkPlanIntent>(
                        entries[0] ?? "")
                    : null;
            }
            catch (JsonException)
            {
                throw new InvalidDataException(
                    "Original first-boot network plan intent is malformed.");
            }
            if (original is null || original != planned ||
                original.Capture != capture ||
                result.Operation != "PrepareNetworkFirstBootPlan" ||
                result.VcenterVmId != plan.VcenterVmId ||
                result.BiosUuid != plan.BiosUuid ||
                result.ExitCode != 0 ||
                result.GuestProcessId <= 0 ||
                result.VerificationGuestProcessId <= 0 ||
                result.GuestProcessId == result.VerificationGuestProcessId ||
                result.StartedUtc < original.ReservedUtc ||
                result.CompletedUtc < result.StartedUtc ||
                result.VerificationCompletedUtc < result.CompletedUtc ||
                result.VerificationCompletedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId &&
                        x.Step == FirstBootPlanVerifiedStep, ct).ConfigureAwait(false))
                throw new InvalidDataException(
                    "Generated first-boot script does not match pinned source capture and plan.");

            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = FirstBootPlanVerifiedStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(new FirstBootNetworkPlanProof(
                    planned, result.GuestProcessId,
                    result.VerificationGuestProcessId,
                    result.StartedUtc, result.VerificationCompletedUtc)),
                Message = "Unregistered Windows first-boot network script generated and independently checked; registration and target network restoration remain pending."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return result;
    }

    private async Task<FirstBootNetworkPlanIntent> RequireVerifiedFirstBootPlanAsync(
        int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan,
        CancellationToken ct)
    {
        var capture = await RequireVerifiedSourceNetworkAsync(
            queueId, attempt, plan, ct).ConfigureAwait(false);
        _ = await RequirePinnedSourceFingerprintAsync(
            queueId, attempt, plan, ct).ConfigureAwait(false);
        var intents = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == FirstBootPlanIntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        var proofs = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == FirstBootPlanVerifiedStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        if (intents.Length != 1 || proofs.Length != 1)
            throw new InvalidDataException(
                "First-boot task requires a unique independently verified network-only plan.");
        FirstBootNetworkPlanIntent? original;
        FirstBootNetworkPlanProof? receipt;
        try
        {
            original = JsonSerializer.Deserialize<FirstBootNetworkPlanIntent>(
                intents[0] ?? "");
            receipt = JsonSerializer.Deserialize<FirstBootNetworkPlanProof>(
                proofs[0] ?? "");
        }
        catch (JsonException)
        {
            throw new InvalidDataException(
                "Original D4 first-boot network plan evidence is malformed.");
        }
        if (original is null || original.Capture is null ||
            receipt?.Intent is null || original.Capture != capture ||
            receipt.Intent != original ||
            original.ReservedUtc < capture.ReservedUtc ||
            receipt.GenerationPid <= 0 || receipt.VerifyPid <= 0 ||
            receipt.GenerationPid == receipt.VerifyPid ||
            receipt.StartedUtc < original.ReservedUtc ||
            receipt.VerifiedUtc < receipt.StartedUtc ||
            receipt.VerifiedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "D4 network first-boot script is not verified for the original attempt.");
        return original;
    }

    /// <summary>
    /// D4 only: one-way Windows network first-boot task registration.
    /// This path is DORMANT: no active queue invokes it. It never registers
    /// the legacy full-bundle task, never rewrites an existing task, and
    /// never writes PreserveIpAddresses=Verified before target first boot.
    /// </summary>
    internal async Task<NativeQcow2WindowsGuestPrepProcessService.IndependentOperationReceipt>
        RegisterNetworkFirstBootTaskAsync(int queueId, Guid attempt,
            HttpClient authenticatedVcenter,
            NativeQcow2WindowsGuestPrepProcessService.Request request,
            CancellationToken ct)
    {
        _ = await _staging.RequireStagedAsync(queueId, attempt, request, ct)
            .ConfigureAwait(false);
        NetworkTaskIntent intent;
        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(
                queueId, attempt, request, ct).ConfigureAwait(false);
            var networkPlan = await RequireVerifiedFirstBootPlanAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queueId &&
                    (x.Step == NetworkTaskIntentStep ||
                     x.Step == NetworkTaskVerifiedStep), ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "D4 network task registration previously started; no automatic retry.");
            intent = new NetworkTaskIntent(networkPlan, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = NetworkTaskIntentStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(intent),
                Message = "Isolated network-only first-boot task registration reserved; destination network not yet restored."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        // Guest registration refuses an existing task and independently
        // reads back its exact XML; a second PID independently queries it.
        // A lost VMware response is not authorization to repeat /Create.
        var result = await _provider.RegisterNetworkFirstBootTaskAsync(
            authenticatedVcenter, request, intent.Plan.Capture.Nonce, ct)
            .ConfigureAwait(false);

        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundNetworkPlanAsync(
                queueId, attempt, request, ct).ConfigureAwait(false);
            var originalPlan = await RequireVerifiedFirstBootPlanAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var entries = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId && x.Step == NetworkTaskIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
                .ConfigureAwait(false);
            NetworkTaskIntent? original;
            try
            {
                original = entries.Length == 1
                    ? JsonSerializer.Deserialize<NetworkTaskIntent>(entries[0] ?? "")
                    : null;
            }
            catch (JsonException)
            {
                throw new InvalidDataException(
                    "Original D4 task registration intent is malformed.");
            }
            if (original is null || original != intent ||
                original.Plan != originalPlan ||
                result.Operation != "RegisterNetworkFirstBootTask" ||
                result.VcenterVmId != plan.VcenterVmId ||
                result.BiosUuid != plan.BiosUuid || result.ExitCode != 0 ||
                result.GuestProcessId <= 0 ||
                result.VerificationGuestProcessId <= 0 ||
                result.GuestProcessId == result.VerificationGuestProcessId ||
                result.StartedUtc < intent.ReservedUtc ||
                result.CompletedUtc < result.StartedUtc ||
                result.VerificationCompletedUtc < result.CompletedUtc ||
                result.VerificationCompletedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId && x.Step == NetworkTaskVerifiedStep,
                    ct).ConfigureAwait(false))
                throw new InvalidDataException(
                    "D4 network-only task registration proof mismatches original attempt.");

            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = NetworkTaskVerifiedStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(new NetworkTaskProof(
                    intent, result.GuestProcessId,
                    result.VerificationGuestProcessId,
                    result.StartedUtc, result.VerificationCompletedUtc)),
                Message = "Isolated Windows network first-boot task registered and independently audited; Proxmox network restoration still unverified."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return result;
    }

    private async Task<NetworkTaskIntent> RequireRegisteredNetworkTaskAsync(
        int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan,
        CancellationToken ct)
    {
        var originalPlan = await RequireVerifiedFirstBootPlanAsync(
            queueId, attempt, plan, ct).ConfigureAwait(false);
        var intents = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == NetworkTaskIntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        var receipts = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == NetworkTaskVerifiedStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        if (intents.Length != 1 || receipts.Length != 1)
            throw new InvalidDataException(
                "D4 target observation needs a unique original registered-task proof.");
        NetworkTaskIntent? intent;
        NetworkTaskProof? proof;
        try
        {
            intent = JsonSerializer.Deserialize<NetworkTaskIntent>(intents[0] ?? "");
            proof = JsonSerializer.Deserialize<NetworkTaskProof>(receipts[0] ?? "");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("D4 task registration evidence is malformed.");
        }
        if (intent is null || intent.Plan is null || proof?.Intent is null ||
            intent.Plan != originalPlan || proof.Intent != intent ||
            intent.ReservedUtc < originalPlan.ReservedUtc ||
            proof.RegistrationPid <= 0 || proof.VerifyPid <= 0 ||
            proof.RegistrationPid == proof.VerifyPid ||
            proof.StartedUtc < intent.ReservedUtc ||
            proof.VerifiedUtc < proof.StartedUtc ||
            proof.VerifiedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "D4 task registration is not bound to the unique original migration attempt.");
        return intent;
    }

    /// <summary>
    /// D4 source-only/read-only destination static IPv4 checkpoint. The
    /// original registered task must be backed by a matching capture/plan,
    /// and the exact queued destination VMID is passed to QGA. This does
    /// NOT retire the task, verify IPv6/DHCP/complex routes, or write
    /// PreserveIpAddresses=Verified. No active queue invokes this method.
    /// </summary>
    internal async Task<NativeQcow2WindowsFirstBootVerifier.D4StaticIpv4Observation>
        ObserveDestinationStaticIpv4Async(int queueId, Guid attempt,
            int targetVmId, SshClient connectedProxmoxSsh,
            NativeQcow2WindowsFirstBootVerifier verifier, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        ArgumentNullException.ThrowIfNull(verifier);

        async Task<(MigrationQueueItem Queue, MigrationGuestPrepPlanRevision Plan)>
            RequireBoundTargetAsync()
        {
            var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
            var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(
                _db, queue, ct).ConfigureAwait(false) ??
                throw new InvalidOperationException("D4 target verification requires the pinned D3 plan.");
            await GuestPrepPlanStore.RequirePinnedAttemptAsync(
                _db, queue, attempt, ct).ConfigureAwait(false);
            if (attempt == Guid.Empty || targetVmId <= 0 ||
                queue.VmId != targetVmId || plan.TargetVmId != targetVmId ||
                plan.Provider != GuestPrepProvider.Windows.ToString() ||
                plan.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid))
                throw new InvalidDataException(
                    "Proxmox target VMID is not the original Windows migration destination.");
            return (queue, plan);
        }

        D4TargetObservationIntent intent;
        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundTargetAsync().ConfigureAwait(false);
            var task = await RequireRegisteredNetworkTaskAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            _ = await RequirePinnedSourceFingerprintAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queueId &&
                    (x.Step == TargetObservationIntentStep ||
                     x.Step == TargetObservationStep ||
                     x.Step == DhcpTargetObservationIntentStep ||
                     x.Step == DhcpTargetObservationStep), ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "D4 destination observation already reserved; review any uncertain result before repeating.");
            intent = new D4TargetObservationIntent(
                task, targetVmId, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = TargetObservationIntentStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(intent),
                Message = "Read-only Proxmox static IPv4 observation reserved for the original D4 network task."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var expectedCapture = await RequirePinnedSourceFingerprintAsync(
            queueId, attempt,
            (await RequireBoundTargetAsync().ConfigureAwait(false)).Plan,
            ct).ConfigureAwait(false);
        var observed = await verifier.ObserveD4StaticIpv4Async(
            connectedProxmoxSsh, targetVmId,
            intent.OriginalTask.Plan.Capture.Nonce,
            expectedCapture.Sha256, expectedCapture.MappingSha256, ct).ConfigureAwait(false);

        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundTargetAsync().ConfigureAwait(false);
            var task = await RequireRegisteredNetworkTaskAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            _ = await RequirePinnedSourceFingerprintAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var records = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId && x.Step == TargetObservationIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
            D4TargetObservationIntent? original;
            try
            {
                original = records.Length == 1
                    ? JsonSerializer.Deserialize<D4TargetObservationIntent>(
                        records[0] ?? "")
                    : null;
            }
            catch (JsonException)
            {
                throw new InvalidDataException("D4 destination observation intent is malformed.");
            }
            if (original is null || original != intent ||
                original.OriginalTask != task ||
                observed.VmId != targetVmId ||
                observed.Nonce != intent.OriginalTask.Plan.Capture.Nonce ||
                observed.GuestProcessId <= 0 ||
                observed.ObservedUtc < intent.ReservedUtc ||
                observed.ObservedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId && x.Step == TargetObservationStep,
                    ct).ConfigureAwait(false))
                throw new InvalidDataException(
                    "D4 destination network observation does not match the original task/VMID/attempt.");

            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = TargetObservationStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(new D4TargetObservationProof(
                    intent, observed.GuestProcessId, observed.ObservedUtc)),
                Message = "Destination static IPv4 addresses, DNS and gateways observed through QGA; task retirement and complete network verification remain pending."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return observed;
    }

    /// <summary>
    /// Separate D4 read-only DHCPv4 observer. Proof of an observed DHCP
    /// assignment is NOT proof that the original source IP survived.
    /// This method is dormant and never authorizes D4 task retirement or
    /// PreserveIpAddresses=Verified. It uses dedicated one-way SQLite steps.
    /// </summary>
    internal async Task<NativeQcow2WindowsFirstBootVerifier.D4DhcpIpv4Observation>
        ObserveDestinationDhcpIpv4Async(int queueId, Guid attempt,
            int targetVmId, SshClient connectedProxmoxSsh,
            NativeQcow2WindowsFirstBootVerifier verifier, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        ArgumentNullException.ThrowIfNull(verifier);

        async Task<(MigrationQueueItem Queue, MigrationGuestPrepPlanRevision Plan)>
            RequireBoundTargetAsync()
        {
            var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
            var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(
                _db, queue, ct).ConfigureAwait(false) ??
                throw new InvalidOperationException("D4 target verification requires the pinned D3 plan.");
            await GuestPrepPlanStore.RequirePinnedAttemptAsync(
                _db, queue, attempt, ct).ConfigureAwait(false);
            if (attempt == Guid.Empty || targetVmId <= 0 ||
                queue.VmId != targetVmId || plan.TargetVmId != targetVmId ||
                plan.Provider != GuestPrepProvider.Windows.ToString() ||
                plan.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid))
                throw new InvalidDataException(
                    "Proxmox target VMID is not the original Windows migration destination.");
            return (queue, plan);
        }

        D4TargetObservationIntent intent;
        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundTargetAsync().ConfigureAwait(false);
            var task = await RequireRegisteredNetworkTaskAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            _ = await RequirePinnedSourceFingerprintAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queueId &&
                    (x.Step == DhcpTargetObservationIntentStep ||
                     x.Step == DhcpTargetObservationStep ||
                     x.Step == TargetObservationIntentStep ||
                     x.Step == TargetObservationStep), ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "D4 destination observation already reserved; review any uncertain result before repeating.");
            intent = new D4TargetObservationIntent(
                task, targetVmId, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = DhcpTargetObservationIntentStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(intent),
                Message = "Read-only Proxmox DHCPv4 lease observation reserved for the original D4 network task."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var expectedCapture = await RequirePinnedSourceFingerprintAsync(
            queueId, attempt,
            (await RequireBoundTargetAsync().ConfigureAwait(false)).Plan,
            ct).ConfigureAwait(false);
        var observed = await verifier.ObserveD4DhcpIpv4Async(
            connectedProxmoxSsh, targetVmId,
            intent.OriginalTask.Plan.Capture.Nonce,
            expectedCapture.Sha256, expectedCapture.MappingSha256, ct).ConfigureAwait(false);

        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundTargetAsync().ConfigureAwait(false);
            var task = await RequireRegisteredNetworkTaskAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            _ = await RequirePinnedSourceFingerprintAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var records = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId && x.Step == DhcpTargetObservationIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
            D4TargetObservationIntent? original;
            try
            {
                original = records.Length == 1
                    ? JsonSerializer.Deserialize<D4TargetObservationIntent>(
                        records[0] ?? "")
                    : null;
            }
            catch (JsonException)
            {
                throw new InvalidDataException("D4 destination observation intent is malformed.");
            }
            if (original is null || original != intent ||
                original.OriginalTask != task ||
                observed.VmId != targetVmId ||
                observed.Nonce != intent.OriginalTask.Plan.Capture.Nonce ||
                observed.GuestProcessId <= 0 ||
                observed.ObservedUtc < intent.ReservedUtc ||
                observed.ObservedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId && x.Step == DhcpTargetObservationStep,
                    ct).ConfigureAwait(false))
                throw new InvalidDataException(
                    "D4 destination network observation does not match the original task/VMID/attempt.");

            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = DhcpTargetObservationStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(new D4TargetObservationProof(
                    intent, observed.GuestProcessId, observed.ObservedUtc)),
                Message = "Read-only DHCPv4 mode, address and server facts observed through QGA; dynamic IP identity, DNS/routing completeness and task retirement remain unverified."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return observed;
    }

    private async Task<D4TargetObservationProof> RequireD4DhcpObservedAsync(
        int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan,
        int targetVmId, CancellationToken ct)
    {
        var task = await RequireRegisteredNetworkTaskAsync(
            queueId, attempt, plan, ct).ConfigureAwait(false);
        _ = await RequirePinnedSourceFingerprintAsync(
            queueId, attempt, plan, ct).ConfigureAwait(false);
        var intents = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == DhcpTargetObservationIntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        var receipts = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == DhcpTargetObservationStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        if (intents.Length != 1 || receipts.Length != 1)
            throw new InvalidDataException(
                "D4 policy observation requires one verified original DHCPv4 QGA receipt.");
        D4TargetObservationIntent? intent;
        D4TargetObservationProof? proof;
        try
        {
            intent = JsonSerializer.Deserialize<D4TargetObservationIntent>(intents[0] ?? "");
            proof = JsonSerializer.Deserialize<D4TargetObservationProof>(receipts[0] ?? "");
        }
        catch (JsonException)
        {
            throw new InvalidDataException(
                "D4 original DHCPv4 QGA observation receipt is malformed.");
        }
        if (intent is null || proof?.Intent is null ||
            intent.OriginalTask != task || proof.Intent != intent ||
            intent.TargetVmId != targetVmId ||
            intent.ReservedUtc < task.ReservedUtc ||
            proof.QgaProcessId <= 0 ||
            proof.ObservedUtc < intent.ReservedUtc ||
            proof.ObservedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "D4 original DHCPv4 QGA receipt is not bound to this target/attempt.");
        return proof;
    }

    /// <summary>
    /// Dormant second QGA observation: scoped UDP DNS response and read-only
    /// leased-subnet/default-route feasibility, not an IP-preservation result.
    /// The first DHCP QGA observation must already have a durable unique
    /// verified receipt. Lost second-process responses are never replayed.
    /// Static-only task retirement does NOT consume these DHCP receipts.
    /// </summary>
    internal async Task<NativeQcow2WindowsFirstBootVerifier.D4DhcpPolicyObservation>
        ObserveDestinationDhcpPolicyAsync(int queueId, Guid attempt,
            int targetVmId, SshClient connectedProxmoxSsh,
            NativeQcow2WindowsFirstBootVerifier verifier, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        ArgumentNullException.ThrowIfNull(verifier);
        async Task<(MigrationQueueItem Queue, MigrationGuestPrepPlanRevision Plan)>
            RequireBoundTargetAsync()
        {
            var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
            var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(
                _db, queue, ct).ConfigureAwait(false) ??
                throw new InvalidOperationException(
                    "D4 DHCP policy observation requires an unchanged Windows plan.");
            await GuestPrepPlanStore.RequirePinnedAttemptAsync(
                _db, queue, attempt, ct).ConfigureAwait(false);
            if (attempt == Guid.Empty || targetVmId <= 0 ||
                queue.VmId != targetVmId || plan.TargetVmId != targetVmId ||
                plan.Provider != GuestPrepProvider.Windows.ToString() ||
                plan.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid))
                throw new InvalidDataException(
                    "D4 DHCP policy target does not match the original migration VMID.");
            return (queue, plan);
        }

        D4DhcpPolicyIntent intent;
        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundTargetAsync().ConfigureAwait(false);
            var previous = await RequireD4DhcpObservedAsync(
                queueId, attempt, plan, targetVmId, ct).ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queueId &&
                    (x.Step == DhcpPolicyIntentStep ||
                     x.Step == DhcpPolicyObservedStep ||
                     x.Step == D4TaskRetireIntentStep ||
                     x.Step == D4TaskRetiredStep), ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "D4 DHCP policy observation already reserved or task retirement started.");
            intent = new D4DhcpPolicyIntent(previous, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = DhcpPolicyIntentStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(intent),
                Message = "Read-only DHCP DNS/route policy probe reserved; no network settings will be modified."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var (_, originalPlan) =
            await RequireBoundTargetAsync().ConfigureAwait(false);
        var fingerprint = await RequirePinnedSourceFingerprintAsync(
            queueId, attempt, originalPlan, ct).ConfigureAwait(false);
        var observed = await verifier.ObserveD4DhcpPolicyAsync(
            connectedProxmoxSsh, targetVmId,
            intent.OriginalDhcp.Intent.OriginalTask.Plan.Capture.Nonce,
            fingerprint.Sha256, fingerprint.MappingSha256, ct).ConfigureAwait(false);

        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundTargetAsync().ConfigureAwait(false);
            var previous = await RequireD4DhcpObservedAsync(
                queueId, attempt, plan, targetVmId, ct).ConfigureAwait(false);
            var rows = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId && x.Step == DhcpPolicyIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
            D4DhcpPolicyIntent? original;
            try
            {
                original = rows.Length == 1
                    ? JsonSerializer.Deserialize<D4DhcpPolicyIntent>(rows[0] ?? "")
                    : null;
            }
            catch (JsonException)
            {
                throw new InvalidDataException(
                    "D4 original DHCP policy intent was malformed.");
            }
            if (original is null || original != intent ||
                previous != intent.OriginalDhcp ||
                intent.ReservedUtc < previous.ObservedUtc ||
                observed.VmId != targetVmId ||
                observed.Nonce != intent.OriginalDhcp.Intent.OriginalTask.Plan.Capture.Nonce ||
                observed.GuestProcessId <= 0 ||
                observed.GuestProcessId == previous.QgaProcessId ||
                observed.ObservedUtc < intent.ReservedUtc ||
                observed.ObservedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId &&
                        (x.Step == DhcpPolicyObservedStep ||
                         x.Step == D4TaskRetireIntentStep ||
                         x.Step == D4TaskRetiredStep), ct).ConfigureAwait(false))
                throw new InvalidDataException(
                    "D4 DHCP policy QGA evidence is not bound to the original verified DHCP attempt.");
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = DhcpPolicyObservedStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(new D4DhcpPolicyProof(
                    intent, observed.GuestProcessId, observed.ObservedUtc)),
                Message = "Configured DHCP resolver answered a bounded NIC-bound DNS query; local default route checked. End-to-end connectivity and full network identity remain unverified."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return observed;
    }

    private async Task<D4DhcpPolicyProof> RequireD4DhcpPolicyObservedAsync(
        int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan,
        int targetVmId, CancellationToken ct)
    {
        var originalDhcp = await RequireD4DhcpObservedAsync(
            queueId, attempt, plan, targetVmId, ct).ConfigureAwait(false);
        var intents = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == DhcpPolicyIntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        var receipts = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == DhcpPolicyObservedStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        if (intents.Length != 1 || receipts.Length != 1)
            throw new InvalidDataException(
                "D4 final policy needs one original verified DHCP DNS-policy observation.");
        D4DhcpPolicyIntent? intent;
        D4DhcpPolicyProof? proof;
        try
        {
            intent = JsonSerializer.Deserialize<D4DhcpPolicyIntent>(intents[0] ?? "");
            proof = JsonSerializer.Deserialize<D4DhcpPolicyProof>(receipts[0] ?? "");
        }
        catch (JsonException)
        {
            throw new InvalidDataException(
                "D4 original DHCP policy observation journal is malformed.");
        }
        if (intent is null || proof?.Intent is null ||
            intent.OriginalDhcp != originalDhcp ||
            proof.Intent != intent ||
            intent.ReservedUtc < originalDhcp.ObservedUtc ||
            proof.QgaProcessId <= 0 ||
            proof.QgaProcessId == originalDhcp.QgaProcessId ||
            proof.ObservedUtc < intent.ReservedUtc ||
            proof.ObservedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "D4 DHCP DNS-policy receipt is not bound to the original VM/attempt/process.");
        return proof;
    }

    /// <summary>
    /// Third dormant, independent Windows D4 observation: exact DNS suffix,
    /// NetBIOS/WINS and IPv4 MTU continuity after verified DHCP lease and
    /// bounded DNS-response checks. A success here is NOT a complete network
    /// attestation, full Guest Prep operation result or task-retirement gate.
    /// No guest configuration is mutated by this method.
    /// </summary>
    internal async Task<NativeQcow2WindowsFirstBootVerifier.D4DhcpFinalPolicyObservation>
        ObserveDestinationDhcpFinalPolicyAsync(
            int queueId, Guid attempt, int targetVmId,
            SshClient connectedProxmoxSsh,
            NativeQcow2WindowsFirstBootVerifier verifier, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        ArgumentNullException.ThrowIfNull(verifier);
        async Task<(MigrationQueueItem Queue, MigrationGuestPrepPlanRevision Plan)>
            RequireTargetAsync()
        {
            var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
            var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(
                _db, queue, ct).ConfigureAwait(false) ??
                throw new InvalidOperationException(
                    "D4 final DHCP policy requires the unchanged original Windows plan.");
            await GuestPrepPlanStore.RequirePinnedAttemptAsync(
                _db, queue, attempt, ct).ConfigureAwait(false);
            if (attempt == Guid.Empty || targetVmId <= 0 ||
                queue.VmId != targetVmId || plan.TargetVmId != targetVmId ||
                plan.Provider != GuestPrepProvider.Windows.ToString() ||
                plan.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid))
                throw new InvalidDataException(
                    "D4 final policy target is not the original migration VMID.");
            return (queue, plan);
        }

        D4DhcpFinalPolicyIntent intent;
        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireTargetAsync().ConfigureAwait(false);
            var policy = await RequireD4DhcpPolicyObservedAsync(
                queueId, attempt, plan, targetVmId, ct).ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queueId &&
                    (x.Step == DhcpFinalPolicyIntentStep ||
                     x.Step == DhcpFinalPolicyObservedStep ||
                     x.Step == D4TaskRetireIntentStep ||
                     x.Step == D4TaskRetiredStep), ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "D4 final DHCP policy already reserved or task retirement started; do not replay.");
            intent = new D4DhcpFinalPolicyIntent(policy, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = DhcpFinalPolicyIntentStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(intent),
                Message = "D4 read-only Windows DHCP DNS suffix/WINS/MTU policy observation reserved."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var (_, originalPlan) = await RequireTargetAsync().ConfigureAwait(false);
        var fingerprint = await RequirePinnedSourceFingerprintAsync(
            queueId, attempt, originalPlan, ct).ConfigureAwait(false);
        var observed = await verifier.ObserveD4DhcpFinalPolicyAsync(
            connectedProxmoxSsh, targetVmId,
            intent.OriginalPolicy.Intent.OriginalDhcp.Intent
                .OriginalTask.Plan.Capture.Nonce,
            fingerprint.Sha256, fingerprint.MappingSha256, ct)
            .ConfigureAwait(false);

        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireTargetAsync().ConfigureAwait(false);
            var policy = await RequireD4DhcpPolicyObservedAsync(
                queueId, attempt, plan, targetVmId, ct).ConfigureAwait(false);
            var rows = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId &&
                    x.Step == DhcpFinalPolicyIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
            D4DhcpFinalPolicyIntent? original;
            try
            {
                original = rows.Length == 1
                    ? JsonSerializer.Deserialize<D4DhcpFinalPolicyIntent>(
                        rows[0] ?? "")
                    : null;
            }
            catch (JsonException)
            {
                throw new InvalidDataException(
                    "D4 final DHCP policy original intent is malformed.");
            }
            if (original is null || original != intent ||
                original.OriginalPolicy != policy ||
                intent.ReservedUtc < policy.ObservedUtc ||
                observed.VmId != targetVmId ||
                observed.Nonce != intent.OriginalPolicy.Intent.OriginalDhcp
                    .Intent.OriginalTask.Plan.Capture.Nonce ||
                observed.GuestProcessId <= 0 ||
                observed.GuestProcessId == policy.QgaProcessId ||
                observed.GuestProcessId ==
                    policy.Intent.OriginalDhcp.QgaProcessId ||
                observed.ObservedUtc < intent.ReservedUtc ||
                observed.ObservedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId &&
                        (x.Step == DhcpFinalPolicyObservedStep ||
                         x.Step == D4TaskRetireIntentStep ||
                         x.Step == D4TaskRetiredStep), ct).ConfigureAwait(false))
                throw new InvalidDataException(
                    "D4 final policy QGA process is not bound to the original DHCP network observations.");
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = DhcpFinalPolicyObservedStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(new D4DhcpFinalPolicyProof(
                    intent, observed.GuestProcessId, observed.ObservedUtc)),
                Message = "Windows DHCP DNS suffix, WINS/NetBIOS and IPv4 MTU continuity observed; complete network preservation remains unverified."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return observed;
    }

    private async Task<D4SitePolicyStageProof> RequireD4SiteStageVerifiedAsync(
        int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan,
        CancellationToken ct)
    {
        var capture = await RequireVerifiedSourceNetworkAsync(
            queueId, attempt, plan, ct).ConfigureAwait(false);
        var fingerprint = await RequirePinnedSourceFingerprintAsync(
            queueId, attempt, plan, ct).ConfigureAwait(false);
        var intents = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == SitePolicyStageIntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        var proofs = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == SitePolicyStageVerifiedStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        if (intents.Length != 1 || proofs.Length != 1)
            throw new InvalidDataException(
                "D4 site TCP needs one original independently signed and verified site policy stage.");
        D4SitePolicyStageIntent? intent;
        D4SitePolicyStageProof? proof;
        try
        {
            intent = JsonSerializer.Deserialize<D4SitePolicyStageIntent>(intents[0] ?? "");
            proof = JsonSerializer.Deserialize<D4SitePolicyStageProof>(proofs[0] ?? "");
        }
        catch (JsonException)
        {
            throw new InvalidDataException(
                "D4 original site policy stage evidence is malformed.");
        }
        if (intent is null || proof?.Intent is null ||
            intent.Capture != capture ||
            fingerprint.Intent.Capture != capture ||
            proof.Intent != intent ||
            proof.VcenterVmId != plan.VcenterVmId ||
            proof.BiosUuid != plan.BiosUuid ||
            proof.NetworkNonce != capture.Nonce ||
            proof.ArtifactSha256 != intent.ApprovedArtifactSha256 ||
            proof.ByteCount != intent.ByteCount ||
            proof.SignedOriginalMacMapSha256 != fingerprint.MappingSha256 ||
            proof.Intent.SourceNicInventorySha256 != fingerprint.SourceNicInventorySha256 ||
            proof.Intent.SourceNicCount != fingerprint.SourceNicCount ||
            intent.PinnedOriginalMacMapSha256 != fingerprint.MappingSha256 ||
            intent.ByteCount is < 64 or > 8192 ||
            intent.ApprovedArtifactSha256 is null ||
            intent.ApprovedArtifactSha256.Length != 64 ||
            intent.ApprovedArtifactSha256.Any(ch =>
                !Uri.IsHexDigit(ch) || char.IsLower(ch)) ||
            intent.ReservedUtc < fingerprint.VerifiedUtc ||
            proof.VerifiedUtc < intent.ReservedUtc ||
            proof.VerifiedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "D4 signed site target policy is not bound to original VM, map and D3 attempt.");
        return proof;
    }

    private async Task<D4DhcpFinalPolicyProof> RequireD4DhcpFinalPolicyObservedAsync(
        int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan,
        int targetVmId, CancellationToken ct)
    {
        var original = await RequireD4DhcpPolicyObservedAsync(
            queueId, attempt, plan, targetVmId, ct).ConfigureAwait(false);
        var intents = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == DhcpFinalPolicyIntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        var proofs = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == DhcpFinalPolicyObservedStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        if (intents.Length != 1 || proofs.Length != 1)
            throw new InvalidDataException(
                "D4 site TCP requires one original verified destination DHCP final-policy process.");
        D4DhcpFinalPolicyIntent? intent;
        D4DhcpFinalPolicyProof? proof;
        try
        {
            intent = JsonSerializer.Deserialize<D4DhcpFinalPolicyIntent>(intents[0] ?? "");
            proof = JsonSerializer.Deserialize<D4DhcpFinalPolicyProof>(proofs[0] ?? "");
        }
        catch (JsonException)
        {
            throw new InvalidDataException(
                "D4 original destination DHCP final-policy journal is malformed.");
        }
        if (intent is null || proof?.Intent is null ||
            intent.OriginalPolicy != original || proof.Intent != intent ||
            intent.ReservedUtc < original.ObservedUtc ||
            proof.QgaProcessId <= 0 ||
            proof.QgaProcessId == original.QgaProcessId ||
            proof.QgaProcessId == original.Intent.OriginalDhcp.QgaProcessId ||
            proof.ObservedUtc < intent.ReservedUtc ||
            proof.ObservedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "D4 destination final network policy was not independently observed.");
        return proof;
    }

    /// <summary>
    /// Dormant FOURTH Proxmox QGA process. Requires original signed VMware
    /// site-policy stage byte receipt and all three prior DHCP-network QGA
    /// receipts. The exact site SHA originates from trusted staging SQLite,
    /// never from the caller/target. Reserves BEFORE running any TCP probe,
    /// never retries after unknown output and never authorizes task removal
    /// or PreserveIpAddresses=Verified. No live worker invokes this method.
    /// </summary>
    internal async Task<NativeQcow2WindowsFirstBootVerifier.D4SiteTcpObservation>
        ObserveDestinationSiteTcpAsync(
            int queueId, Guid attempt, int targetVmId,
            SshClient connectedProxmoxSsh,
            NativeQcow2WindowsFirstBootVerifier verifier, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        ArgumentNullException.ThrowIfNull(verifier);
        async Task<(MigrationQueueItem Queue, MigrationGuestPrepPlanRevision Plan)>
            RequireBoundTargetAsync()
        {
            var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
            var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(
                _db, queue, ct).ConfigureAwait(false) ??
                throw new InvalidDataException(
                    "D4 site TCP observation requires an immutable Windows plan.");
            await GuestPrepPlanStore.RequirePinnedAttemptAsync(
                _db, queue, attempt, ct).ConfigureAwait(false);
            if (attempt == Guid.Empty || targetVmId <= 0 ||
                queue.VmId != targetVmId || plan.TargetVmId != targetVmId ||
                plan.Provider != GuestPrepProvider.Windows.ToString() ||
                plan.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid))
                throw new InvalidDataException(
                    "D4 site TCP target VMID differs from original migration attempt.");
            return (queue, plan);
        }

        D4SiteTcpObserveIntent intent;
        await using (var tx = await _db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundTargetAsync()
                .ConfigureAwait(false);
            var task = await RequireRegisteredNetworkTaskAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var siteStage = await RequireD4SiteStageVerifiedAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var finalPolicy = await RequireD4DhcpFinalPolicyObservedAsync(
                queueId, attempt, plan, targetVmId, ct).ConfigureAwait(false);
            if (task.Plan.Capture != siteStage.Intent.Capture ||
                finalPolicy.Intent.OriginalPolicy.Intent.OriginalDhcp
                    .Intent.OriginalTask != task ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId &&
                        (x.Step == SiteTcpObserveIntentStep ||
                         x.Step == SiteTcpObservedStep ||
                         x.Step == D4TaskRetireIntentStep ||
                         x.Step == D4TaskRetiredStep), ct)
                    .ConfigureAwait(false))
                throw new InvalidOperationException(
                    "D4 site TCP observation already reserved, or original task/policy changed.");
            intent = new D4SiteTcpObserveIntent(
                siteStage, finalPolicy, targetVmId, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name,
                Utc = DateTime.UtcNow, Level = "Info",
                Step = SiteTcpObserveIntentStep,
                DataJson = JsonSerializer.Serialize(intent),
                Message = "Original pinned D4 site TCP QGA diagnostic reserved; unknown external outcome cannot be retried."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var (originalQueue, originalPlan) = await RequireBoundTargetAsync()
            .ConfigureAwait(false);
        var fingerprint = await RequirePinnedSourceFingerprintAsync(
            queueId, attempt, originalPlan, ct).ConfigureAwait(false);
        // Only the originally staged read-back proof supplies the approved
        // policy SHA; never accept an API/user/guest command argument here.
        var observed = await verifier.ObserveD4SiteTcpAsync(
            connectedProxmoxSsh, targetVmId,
            intent.OriginalSiteStage.NetworkNonce,
            fingerprint.Sha256, fingerprint.MappingSha256,
            intent.OriginalSiteStage.ArtifactSha256, ct).ConfigureAwait(false);

        await using (var tx = await _db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundTargetAsync()
                .ConfigureAwait(false);
            var task = await RequireRegisteredNetworkTaskAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var stage = await RequireD4SiteStageVerifiedAsync(
                queueId, attempt, plan, ct).ConfigureAwait(false);
            var finalPolicy = await RequireD4DhcpFinalPolicyObservedAsync(
                queueId, attempt, plan, targetVmId, ct).ConfigureAwait(false);
            var rows = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId && x.Step == SiteTcpObserveIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
                .ConfigureAwait(false);
            D4SiteTcpObserveIntent? original;
            try
            {
                original = rows.Length == 1
                    ? JsonSerializer.Deserialize<D4SiteTcpObserveIntent>(rows[0] ?? "")
                    : null;
            }
            catch (JsonException)
            {
                throw new InvalidDataException(
                    "D4 original site TCP QGA reservation is malformed.");
            }
            if (original is null || original != intent ||
                original.OriginalSiteStage != stage ||
                original.OriginalFinalPolicy != finalPolicy ||
                task.Plan.Capture != stage.Intent.Capture ||
                original.TargetVmId != targetVmId ||
                original.ReservedUtc < finalPolicy.ObservedUtc ||
                original.ReservedUtc < stage.VerifiedUtc ||
                observed.VmId != targetVmId ||
                observed.Nonce != stage.NetworkNonce ||
                observed.GuestProcessId <= 0 ||
                observed.GuestProcessId == finalPolicy.QgaProcessId ||
                observed.GuestProcessId ==
                    finalPolicy.Intent.OriginalPolicy.QgaProcessId ||
                observed.GuestProcessId == finalPolicy.Intent
                    .OriginalPolicy.Intent.OriginalDhcp.QgaProcessId ||
                observed.ObservedUtc < intent.ReservedUtc ||
                observed.ObservedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId && 
                        (x.Step == SiteTcpObservedStep ||
                         x.Step == D4TaskRetireIntentStep ||
                         x.Step == D4TaskRetiredStep), ct)
                    .ConfigureAwait(false))
                throw new InvalidDataException(
                    "D4 signed site-target TCP QGA observation does not match original VM/attempt/process.");

            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name,
                Utc = DateTime.UtcNow, Level = "Info",
                Step = SiteTcpObservedStep,
                DataJson = JsonSerializer.Serialize(new D4SiteTcpObserveProof(
                    intent, observed.GuestProcessId, observed.ObservedUtc)),
                Message = "Original approved site TCP endpoint handshake observed from mapped DHCP NIC; application readiness, task retirement and IP preservation remain unverified."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return observed;
    }

    private async Task<D4TargetObservationIntent> RequireD4TargetObservedAsync(
        int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan,
        int targetVmId, CancellationToken ct)
    {
        var task = await RequireRegisteredNetworkTaskAsync(
            queueId, attempt, plan, ct).ConfigureAwait(false);
        var intents = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == TargetObservationIntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        var proofs = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == TargetObservationStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        if (intents.Length != 1 || proofs.Length != 1)
            throw new InvalidDataException(
                "D4 task retirement needs exactly one original target-network observation.");
        D4TargetObservationIntent? intent;
        D4TargetObservationProof? proof;
        try
        {
            intent = JsonSerializer.Deserialize<D4TargetObservationIntent>(intents[0] ?? "");
            proof = JsonSerializer.Deserialize<D4TargetObservationProof>(proofs[0] ?? "");
        }
        catch (JsonException)
        {
            throw new InvalidDataException(
                "D4 target-network observation has malformed original evidence.");
        }
        if (intent is null || intent.OriginalTask is null ||
            proof?.Intent is null || intent.OriginalTask != task ||
            proof.Intent != intent ||
            intent.TargetVmId != targetVmId ||
            intent.ReservedUtc == default ||
            intent.ReservedUtc < task.ReservedUtc ||
            proof.QgaProcessId <= 0 ||
            proof.ObservedUtc < intent.ReservedUtc ||
            proof.ObservedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "D4 original target static IPv4 observation did not match the pinned VM/attempt.");
        return intent;
    }

    /// <summary>
    /// D4 task retirement after a separately persisted target static IPv4
    /// observation. This is DORMANT and never touches the full-bundle task,
    /// marks PreserveIpAddresses complete or enables partial Guest Prep.
    /// Original-attempt intent is committed BEFORE a potentially mutating
    /// QGA task deletion; uncertain outcomes cannot auto-retry.
    /// </summary>
    internal async Task<NativeQcow2WindowsFirstBootVerifier.D4TaskRetirementReceipt>
        RetireD4NetworkTaskAsync(int queueId, Guid attempt, int targetVmId,
            SshClient connectedProxmoxSsh,
            NativeQcow2WindowsFirstBootVerifier verifier, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        ArgumentNullException.ThrowIfNull(verifier);
        async Task<(MigrationQueueItem Queue, MigrationGuestPrepPlanRevision Plan)>
            RequireBoundTargetAsync()
        {
            var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
                .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
            var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(
                _db, queue, ct).ConfigureAwait(false) ??
                throw new InvalidOperationException(
                    "D4 retirement requires the unchanged original Windows D3 plan.");
            await GuestPrepPlanStore.RequirePinnedAttemptAsync(
                _db, queue, attempt, ct).ConfigureAwait(false);
            if (attempt == Guid.Empty || targetVmId <= 0 ||
                queue.VmId != targetVmId || plan.TargetVmId != targetVmId ||
                plan.Provider != GuestPrepProvider.Windows.ToString() ||
                plan.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid))
                throw new InvalidDataException(
                    "D4 task retirement target VMID does not match original migration source/target.");
            return (queue, plan);
        }

        D4TaskRetireIntent intent;
        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundTargetAsync().ConfigureAwait(false);
            var observed = await RequireD4TargetObservedAsync(
                queueId, attempt, plan, targetVmId, ct).ConfigureAwait(false);
            if (await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queueId &&
                    (x.Step == D4TaskRetireIntentStep ||
                     x.Step == D4TaskRetiredStep), ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "D4 task retirement already reserved; a previous uncertain deletion must be inspected, not replayed.");
            intent = new D4TaskRetireIntent(observed, DateTimeOffset.UtcNow);
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = D4TaskRetireIntentStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(intent),
                Message = "D4 isolated Windows network task retirement reserved after verified target static IPv4 observation."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var sourceFingerprint = await RequirePinnedSourceFingerprintAsync(
            queueId, attempt,
            (await RequireBoundTargetAsync().ConfigureAwait(false)).Plan,
            ct).ConfigureAwait(false);
        var result = await verifier.RetireD4NetworkTaskAsync(
            connectedProxmoxSsh, targetVmId,
            intent.TargetObservation.OriginalTask.Plan.Capture.Nonce,
            sourceFingerprint.Sha256, sourceFingerprint.MappingSha256, ct)
            .ConfigureAwait(false);

        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireBoundTargetAsync().ConfigureAwait(false);
            var observed = await RequireD4TargetObservedAsync(
                queueId, attempt, plan, targetVmId, ct).ConfigureAwait(false);
            var entries = await _db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == queueId && x.Step == D4TaskRetireIntentStep)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
            D4TaskRetireIntent? original;
            try
            {
                original = entries.Length == 1
                    ? JsonSerializer.Deserialize<D4TaskRetireIntent>(entries[0] ?? "")
                    : null;
            }
            catch (JsonException)
            {
                throw new InvalidDataException(
                    "Original D4 task-retirement intent is malformed.");
            }
            if (original is null || original != intent ||
                original.TargetObservation != observed ||
                result.VmId != targetVmId ||
                result.Nonce != original.TargetObservation.OriginalTask.Plan.Capture.Nonce ||
                result.RemovalPid <= 0 || result.VerificationPid <= 0 ||
                result.RemovalPid == result.VerificationPid ||
                result.StartedUtc < intent.ReservedUtc ||
                result.VerifiedUtc < result.StartedUtc ||
                result.VerifiedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
                await _db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                    x => x.ItemId == queueId && x.Step == D4TaskRetiredStep,
                    ct).ConfigureAwait(false))
                throw new InvalidDataException(
                    "D4 retired-task evidence differs from the original target observation and intent.");

            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name, Utc = DateTime.UtcNow,
                Step = D4TaskRetiredStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(new D4TaskRetiredProof(
                    intent, result.RemovalPid, result.VerificationPid,
                    result.VerifiedUtc)),
                Message = "Original D4 network-only task retired and absence independently verified on the destination; full IP preservation is not yet certified."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>
    /// Enter a selected operation exactly once. This method is not wired to
    /// the active automatic dispatcher and cannot alter the current bundle.
    /// A lost VMware reply leaves the intent behind; never auto-retry.
    /// </summary>
    internal async Task<NativeQcow2WindowsGuestPrepProcessService.IndependentOperationReceipt>
        ExecuteAsync(int queueId, Guid attempt, GuestPrepOperation operation,
            HttpClient authenticatedVcenter,
            NativeQcow2WindowsGuestPrepProcessService.Request request,
            CancellationToken ct)
    {
        // Confirm a unique staged payload for the original queue attempt
        // BEFORE creating an intent, but repeat plan and source checks in the
        // database claim transaction.
        _ = await _staging.RequireStagedAsync(queueId, attempt, request, ct)
            .ConfigureAwait(false);
        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queued, plan) = await RequireAuthorizedAsync(
                queueId, attempt, operation, request, ct).ConfigureAwait(false);
            var allResults = await _db.Set<MigrationGuestPrepOperationResult>()
                .AsNoTracking().AnyAsync(x =>
                    x.QueueItemId == queueId && x.Operation == operation.ToString(), ct)
                .ConfigureAwait(false);
            var intents = await FindUniqueIntentAsync(
                queueId, attempt, plan, operation, ct).ConfigureAwait(false) is not null;
            // Even an orphaned completion journal must prohibit replay:
            // its external guest action could already have taken effect.
            var completed = await HasVerifiedAsync(
                queueId, attempt, plan, operation, ct).ConfigureAwait(false);
            if (allResults || intents || completed)
                throw new InvalidOperationException(
                    "Selected Windows operation has already been attempted; replay is forbidden.");
            var receipt = new OperationIntent(
                queueId, attempt, plan.Revision, plan.PlanDigest,
                operation.ToString(), GuestPrepPhase.BeforeShutdown.ToString());
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queued.Name,
                Utc = DateTime.UtcNow, Step = IntentStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(receipt),
                Message = "Selected " + operation +
                    " Windows Guest Prep intent recorded before possible guest modification."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var result = operation switch
        {
            GuestPrepOperation.InjectVirtioScsi =>
                await _provider.InjectVirtioScsiAsync(
                    authenticatedVcenter, request, ct).ConfigureAwait(false),
            GuestPrepOperation.InstallGuestAgentAndDrivers =>
                await _provider.InstallGuestAgentAndDriversAsync(
                    authenticatedVcenter, request, ct).ConfigureAwait(false),
            _ => throw new NotSupportedException("Windows selected operation is not implemented.")
        };

        // Persist only after TWO bound processes: the mutating action and a
        // separate read-only postcondition check both returned exit 0.
        await using (var tx = await _db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false))
        {
            var (queue, plan) = await RequireAuthorizedAsync(
                queueId, attempt, operation, request, ct).ConfigureAwait(false);
            var intent = await FindUniqueIntentAsync(
                queueId, attempt, plan, operation, ct).ConfigureAwait(false) ??
                    throw new InvalidOperationException(
                        "Selected-operation execution has no durable prior intent.");
            if (result.Operation != operation.ToString() ||
                result.VcenterVmId != plan.VcenterVmId ||
                !string.Equals(result.BiosUuid, plan.BiosUuid, StringComparison.Ordinal) ||
                result.ExitCode != 0 || result.GuestProcessId <= 0 ||
                result.VerificationGuestProcessId <= 0 ||
                result.VerificationGuestProcessId == result.GuestProcessId ||
                result.StartedUtc == default ||
                result.CompletedUtc < result.StartedUtc ||
                result.VerificationCompletedUtc < result.CompletedUtc ||
                result.VerificationCompletedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
                throw new InvalidDataException(
                    "Windows action or independent postcondition process evidence mismatches the original plan.");
            if (await HasVerifiedAsync(
                    queueId, attempt, plan, operation, ct).ConfigureAwait(false) ||
                await _db.Set<MigrationGuestPrepOperationResult>().AsNoTracking()
                    .AnyAsync(x => x.QueueItemId == queueId &&
                        x.Operation == operation.ToString(), ct).ConfigureAwait(false))
                throw new InvalidOperationException(
                    "Selected Windows operation result is already persisted.");
            _db.Set<MigrationGuestPrepOperationResult>().Add(
                new MigrationGuestPrepOperationResult
                {
                    QueueItemId = queueId,
                    Revision = plan.Revision,
                    Operation = operation.ToString(),
                    AttemptToken = attempt,
                    Sequence = 1,
                    State = GuestPrepExecutionState.Verified.ToString(),
                    ReasonCode = VerifiedReason(operation),
                    ObservedUtc = result.VerificationCompletedUtc.UtcDateTime
                });
            _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = queue.Name,
                Utc = DateTime.UtcNow, Step = VerifiedStep, Level = "Info",
                DataJson = JsonSerializer.Serialize(new OperationProof(
                    intent, result.VcenterVmId, result.BiosUuid,
                    result.GuestProcessId, result.VerificationGuestProcessId,
                    result.StartedUtc, result.VerificationCompletedUtc)),
                Message = "Selected " + operation +
                    " Windows operation verified by a separate guest process; target boot not yet verified."
            });
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return result;
    }
}
