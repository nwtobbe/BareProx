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
using System.Collections.Immutable;
using System.IO;
using System.Linq;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Dormant, structural contract for future version-2 phase/operation evidence.
/// This class has NO queue caller, database writes, guest commands or promotion
/// to GuestPrepExecutionState.Verified. A structurally valid observation is NOT
/// evidence of an independently verified migration operation.
/// </summary>
internal static class GuestPrepPhaseEvidenceV2
{
    internal const int SchemaVersion = 2;

    internal enum EvidenceOrigin
    {
        OriginalSourceProcessExit,
        SourceGuestReceipt,
        DestinationGuestReport,
        DestinationExternalClaim
    }

    internal sealed record SourceIdentity(
        string VcenterAuthority, string VcenterVmId, string InstanceUuid,
        string BiosUuid, string CanonicalVmxPath, string? SourceDisplayName);

    internal sealed record DestinationIdentity(int ProxmoxVmId, string? DestinationDisplayName);

    // Source and destination MAC addresses are distinct, POSITIONAL identities.
    // Neither MAC nor VM display name equality is required across hypervisors.
    internal sealed record NicPair(string SourceMac, string DestinationMac);

    internal sealed record Binding(
        int SchemaVersion, int QueueItemId, Guid AttemptToken, int PlanRevision,
        string PlanDigest, string QueueFingerprint, SourceIdentity Source,
        DestinationIdentity Destination, ImmutableArray<NicPair> OrderedNicPairs);

    // ArtifactSha256 identifies the bytes of an observation, not its truth.
    // No field in this envelope authorizes a guest mutation or a Verified row.
    internal sealed record Observation(
        Binding Binding, GuestPrepProvider Provider, GuestPrepOperation Operation,
        GuestPrepPhase Phase, EvidenceOrigin Origin, Guid OperationAttemptToken,
        string ArtifactSha256,
        DateTimeOffset ObservedAtUtc, long? OriginalProcessId = null,
        int? OriginalProcessExitCode = null, int? ObservedTargetVmId = null,
        DateTimeOffset? OriginalProcessStartedAtUtc = null,
        DateTimeOffset? OriginalProcessFinishedAtUtc = null);

    // Candidate only: constructing this record does not durably reserve a guest
    // mutation, prove original vCenter authority, or authorize a retry.
    internal sealed record CandidateOperationIntent(
        Binding Binding, GuestPrepProvider Provider, GuestPrepOperation Operation,
        GuestPrepPhase Phase, Guid OperationAttemptToken, DateTimeOffset ReservedAtUtc);

    internal static void RequireBinding(Binding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.SchemaVersion != SchemaVersion || binding.QueueItemId <= 0 ||
            binding.AttemptToken == Guid.Empty || binding.PlanRevision <= 0 ||
            !IsSha256(binding.PlanDigest) || !IsSha256(binding.QueueFingerprint) ||
            binding.Source is null || binding.Destination is null)
            throw new InvalidDataException("Invalid versioned Guest Prep evidence binding.");

        var source = binding.Source;
        if (!Uri.TryCreate(source.VcenterAuthority, UriKind.Absolute, out var authority) ||
            authority.Scheme != Uri.UriSchemeHttps || authority.AbsolutePath != "/" ||
            authority.Query.Length != 0 || authority.Fragment.Length != 0 ||
            authority.UserInfo.Length != 0 ||
            string.IsNullOrWhiteSpace(source.VcenterVmId) ||
            source.VcenterVmId.Length > 128 ||
            source.VcenterVmId.Any(c => !IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            !Guid.TryParseExact(source.InstanceUuid, "D", out var instanceUuid) ||
            instanceUuid == Guid.Empty ||
            source.BiosUuid is not { Length: 32 } ||
            source.BiosUuid.Any(c => !Uri.IsHexDigit(c)) ||
            source.BiosUuid.All(c => c == '0') ||
            !IsBoundedText(source.CanonicalVmxPath, 4096, required: true) ||
            !IsBoundedText(source.SourceDisplayName, 256, required: false) ||
            binding.Destination.ProxmoxVmId <= 0 ||
            !IsBoundedText(binding.Destination.DestinationDisplayName, 256, required: false))
            throw new InvalidDataException(
                "Guest Prep source/target identity is missing, ambiguous or noncanonical.");

        if (binding.OrderedNicPairs.IsDefault || binding.OrderedNicPairs.Length > 32)
            throw new InvalidDataException("Guest Prep NIC mapping exceeds its supported size.");

        var sourceMacs = new HashSet<string>(StringComparer.Ordinal);
        var targetMacs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in binding.OrderedNicPairs)
        {
            if (pair is null || !IsCanonicalUnicastMac(pair.SourceMac) ||
                !IsCanonicalUnicastMac(pair.DestinationMac) ||
                !sourceMacs.Add(pair.SourceMac) || !targetMacs.Add(pair.DestinationMac))
                throw new InvalidDataException(
                    "Guest Prep requires a unique ordered source-to-destination NIC mapping.");
        }
    }

    /// <summary>
    /// Only validates shape and exact original identity/plan binding.
    /// A positive return (no exception) NEVER promotes any operation to Verified.
    /// External source identity authority, phase postconditions, signatures,
    /// process history and independent destination proof remain separate gates.
    /// </summary>
    internal static void RequireStructurallyBoundObservation(
        Observation observation, Binding pinned)
    {
        ArgumentNullException.ThrowIfNull(observation);
        RequireBinding(pinned);
        RequireBinding(observation.Binding);

        if (!SameBinding(observation.Binding, pinned) ||
            !Enum.IsDefined(typeof(GuestPrepProvider), observation.Provider) ||
            !Enum.IsDefined(typeof(GuestPrepOperation), observation.Operation) ||
            !Enum.IsDefined(typeof(GuestPrepPhase), observation.Phase) ||
            !Enum.IsDefined(typeof(EvidenceOrigin), observation.Origin) ||
            observation.OperationAttemptToken == Guid.Empty ||
            !IsSha256(observation.ArtifactSha256) ||
            observation.ObservedAtUtc == default ||
            observation.ObservedAtUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException(
                "Guest Prep observation is not bound to the original versioned attempt.");

        if (observation.Operation == GuestPrepOperation.PreserveIpAddresses &&
            pinned.OrderedNicPairs.Length == 0)
            throw new InvalidDataException(
                "Network evidence requires an explicit ordered source/target NIC mapping.");

        var source = observation.Origin is EvidenceOrigin.OriginalSourceProcessExit or
            EvidenceOrigin.SourceGuestReceipt;
        if (source)
        {
            if (observation.Phase == GuestPrepPhase.AfterFirstBoot ||
                observation.ObservedTargetVmId is not null)
                throw new InvalidDataException(
                    "Source Guest Prep evidence cannot claim a destination observation.");
        }
        else if (observation.Phase != GuestPrepPhase.AfterFirstBoot ||
                 observation.ObservedTargetVmId != pinned.Destination.ProxmoxVmId)
        {
            throw new InvalidDataException(
                "Destination evidence must identify the original Proxmox VM and first-boot phase.");
        }

        if (observation.Origin == EvidenceOrigin.OriginalSourceProcessExit)
        {
            // Nonzero exits are valid FAILURE observations, not success.
            if (observation.OriginalProcessId is not > 0 ||
                observation.OriginalProcessExitCode is null or -1 ||
                observation.OriginalProcessStartedAtUtc is null ||
                observation.OriginalProcessFinishedAtUtc is null)
                throw new InvalidDataException(
                    "Original source process exit evidence requires its PID, exit code and time pair.");
            var started = observation.OriginalProcessStartedAtUtc.Value;
            var finished = observation.OriginalProcessFinishedAtUtc.Value;
            if (started == default || finished == default ||
                started.Offset != TimeSpan.Zero || finished.Offset != TimeSpan.Zero ||
                finished < started || observation.ObservedAtUtc < finished)
                throw new InvalidDataException(
                    "Original source process timestamps are missing, reversed or inconsistent.");
        }
        else if (observation.OriginalProcessId is not null ||
                 observation.OriginalProcessExitCode is not null ||
                 observation.OriginalProcessStartedAtUtc is not null ||
                 observation.OriginalProcessFinishedAtUtc is not null)
        {
            throw new InvalidDataException(
                "A guest receipt or destination observation cannot impersonate the original source PID.");
        }
    }

    /// <summary>
    /// Rejects duplicate/conflicting provenance for one candidate evidence set.
    /// This does not require a complete chain and cannot authorize a replay,
    /// operation result or phase transition. Unknown/missing evidence stays unknown.
    /// </summary>
    internal static void RequireNonConflictingObservations(
        IReadOnlyList<Observation> observations, Binding pinned)
    {
        ArgumentNullException.ThrowIfNull(observations);
        RequireBinding(pinned);
        if (observations.Count is < 1 or > 128)
            throw new InvalidDataException("Guest Prep evidence set is empty or exceeds its supported size.");

        var seen = new HashSet<(GuestPrepProvider, GuestPrepOperation,
            GuestPrepPhase, EvidenceOrigin)>();
        var failedSourceProcesses = new HashSet<(GuestPrepProvider,
            GuestPrepOperation, GuestPrepPhase)>();
        var sourceReceipts = new HashSet<(GuestPrepProvider,
            GuestPrepOperation, GuestPrepPhase)>();
        var sourceFinishes = new Dictionary<(GuestPrepProvider,
            GuestPrepOperation, GuestPrepPhase), DateTimeOffset>();
        var receiptObservedAt = new Dictionary<(GuestPrepProvider,
            GuestPrepOperation, GuestPrepPhase), DateTimeOffset>();
        var attemptTokens = new Dictionary<(GuestPrepProvider,
            GuestPrepOperation, GuestPrepPhase), Guid>();
        var tokenOwners = new Dictionary<Guid, (GuestPrepProvider,
            GuestPrepOperation, GuestPrepPhase)>();

        foreach (var observation in observations)
        {
            RequireStructurallyBoundObservation(observation, pinned);
            var key = (observation.Provider, observation.Operation,
                observation.Phase, observation.Origin);
            if (!seen.Add(key))
                throw new InvalidDataException(
                    "Duplicate Guest Prep operation/phase provenance is ambiguous.");

            var operationKey = (observation.Provider, observation.Operation,
                observation.Phase);
            if (attemptTokens.TryGetValue(operationKey, out var originalToken))
            {
                if (originalToken != observation.OperationAttemptToken)
                    throw new InvalidDataException(
                        "Guest Prep evidence mixes operation attempts for the same phase.");
            }
            else
            {
                attemptTokens.Add(operationKey, observation.OperationAttemptToken);
            }
            if (tokenOwners.TryGetValue(observation.OperationAttemptToken, out var owner))
            {
                if (owner != operationKey)
                    throw new InvalidDataException(
                        "One Guest Prep operation attempt token cannot identify multiple operations.");
            }
            else
            {
                tokenOwners.Add(observation.OperationAttemptToken, operationKey);
            }
            if (observation.Origin == EvidenceOrigin.OriginalSourceProcessExit)
            {
                sourceFinishes.Add(operationKey, observation.OriginalProcessFinishedAtUtc!.Value);
                if (observation.OriginalProcessExitCode != 0)
                    failedSourceProcesses.Add(operationKey);
            }
            if (observation.Origin == EvidenceOrigin.SourceGuestReceipt)
            {
                sourceReceipts.Add(operationKey);
                receiptObservedAt.Add(operationKey, observation.ObservedAtUtc);
            }
        }

        if (failedSourceProcesses.Overlaps(sourceReceipts))
            throw new InvalidDataException(
                "A failed original source process cannot support a successful guest receipt.");

        // A read-only completion receipt cannot predate the original mutating
        // process finishing. This is only candidate chronology: caller-supplied
        // timestamps are not independent proof of execution or guest state.
        foreach (var receipt in receiptObservedAt)
        {
            if (sourceFinishes.TryGetValue(receipt.Key, out var finished) &&
                receipt.Value < finished)
                throw new InvalidDataException(
                    "Guest Prep source receipt predates original process completion.");
        }
    }

    /// <summary>
    /// Validates the shape of an untrusted, candidate operation intent.
    /// It is NOT proof that an intent was durably written before mutation.
    /// </summary>
    internal static void RequireCandidateIntent(CandidateOperationIntent intent, Binding pinned)
    {
        ArgumentNullException.ThrowIfNull(intent);
        RequireBinding(pinned);
        RequireBinding(intent.Binding);
        if (!SameBinding(intent.Binding, pinned) ||
            !Enum.IsDefined(typeof(GuestPrepProvider), intent.Provider) ||
            !Enum.IsDefined(typeof(GuestPrepOperation), intent.Operation) ||
            !Enum.IsDefined(typeof(GuestPrepPhase), intent.Phase) ||
            intent.OperationAttemptToken == Guid.Empty ||
            intent.ReservedAtUtc == default ||
            intent.ReservedAtUtc.Offset != TimeSpan.Zero ||
            (intent.Operation == GuestPrepOperation.PreserveIpAddresses &&
             pinned.OrderedNicPairs.Length == 0))
            throw new InvalidDataException(
                "Candidate Guest Prep operation intent does not match the pinned attempt.");
    }

    /// <summary>
    /// Rejects observations lacking an exact candidate operation intent, or
    /// referring to a different attempt or an earlier reservation time.
    /// A matching caller-supplied intent is NOT a durable pre-mutation journal,
    /// a complete evidence chain, an authorization to replay, or Verified.
    /// Missing observations remain unknown and require supervised handling.
    /// </summary>
    internal static void RequireObservationsAgainstCandidateIntents(
        IReadOnlyList<Observation> observations,
        IReadOnlyList<CandidateOperationIntent> intents, Binding pinned)
    {
        ArgumentNullException.ThrowIfNull(intents);
        RequireNonConflictingObservations(observations, pinned);
        if (intents.Count is < 1 or > 128)
            throw new InvalidDataException(
                "Guest Prep candidate operation intent set is empty or too large.");

        var byOperation = new Dictionary<(GuestPrepProvider, GuestPrepOperation,
            GuestPrepPhase), CandidateOperationIntent>();
        var reservedTokens = new HashSet<Guid>();
        foreach (var intent in intents)
        {
            RequireCandidateIntent(intent, pinned);
            var key = (intent.Provider, intent.Operation, intent.Phase);
            if (!reservedTokens.Add(intent.OperationAttemptToken))
                throw new InvalidDataException(
                    "One Guest Prep operation attempt token cannot reserve multiple operations.");
            if (!byOperation.TryAdd(key, intent))
                throw new InvalidDataException(
                    "Multiple candidate intents for one Guest Prep operation and phase are ambiguous.");
        }

        foreach (var observation in observations)
        {
            var key = (observation.Provider, observation.Operation, observation.Phase);
            if (!byOperation.TryGetValue(key, out var intent) ||
                intent.OperationAttemptToken != observation.OperationAttemptToken ||
                observation.ObservedAtUtc < intent.ReservedAtUtc ||
                (observation.Origin == EvidenceOrigin.OriginalSourceProcessExit &&
                 observation.OriginalProcessStartedAtUtc!.Value < intent.ReservedAtUtc))
                throw new InvalidDataException(
                    "Guest Prep observation has no matching prior candidate operation intent.");
        }
    }

    // This deliberately has no success/Verified/Resume/Retry state. It is a
    // conservative view of caller-supplied candidate evidence for a human
    // investigation, NOT an operation result or a recovery authorization.
    internal enum CandidateReviewState
    {
        MissingEvidence,
        OriginalProcessOutcomeUnknown,
        OriginalProcessFailed,
        OriginalProcessExitedWithoutReceipt,
        SourceReportedOnly,
        DestinationClaimOnly
    }

    internal sealed record CandidateReview(
        GuestPrepProvider Provider, GuestPrepOperation Operation,
        GuestPrepPhase Phase, Guid OperationAttemptToken,
        CandidateReviewState State);

    /// <summary>
    /// Classifies incomplete, untrusted candidate evidence without mutating
    /// anything or inferring independent source/target success. An entirely
    /// empty observation set is explicitly MissingEvidence for every intent,
    /// unlike the nonempty structural observation validator. Every returned
    /// state still requires operator investigation before any recovery.
    /// </summary>
    internal static IReadOnlyList<CandidateReview> SummarizeCandidatesForManualReview(
        IReadOnlyList<Observation> observations,
        IReadOnlyList<CandidateOperationIntent> intents, Binding pinned)
    {
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(intents);
        RequireBinding(pinned);
        if (intents.Count is < 1 or > 128)
            throw new InvalidDataException("Guest Prep candidate intent set is empty or too large.");

        var keys = new HashSet<(GuestPrepProvider, GuestPrepOperation, GuestPrepPhase)>();
        var tokens = new HashSet<Guid>();
        foreach (var intent in intents)
        {
            RequireCandidateIntent(intent, pinned);
            if (!keys.Add((intent.Provider, intent.Operation, intent.Phase)) ||
                !tokens.Add(intent.OperationAttemptToken))
                throw new InvalidDataException(
                    "Guest Prep manual review requires unique operation intents and tokens.");
        }

        // Do not weaken the existing nonempty structural validation: all
        // observed records must match the pinned intent and provenance.
        if (observations.Count != 0)
            RequireObservationsAgainstCandidateIntents(observations, intents, pinned);

        var reviews = new List<CandidateReview>(intents.Count);
        foreach (var intent in intents)
        {
            var matches = observations.Where(o =>
                o.Provider == intent.Provider && o.Operation == intent.Operation &&
                o.Phase == intent.Phase).ToArray();
            var originalExit = matches.FirstOrDefault(o =>
                o.Origin == EvidenceOrigin.OriginalSourceProcessExit);
            var hasReceipt = matches.Any(o => o.Origin == EvidenceOrigin.SourceGuestReceipt);

            var state = matches.Length == 0
                ? CandidateReviewState.MissingEvidence
                : intent.Phase == GuestPrepPhase.AfterFirstBoot
                    ? CandidateReviewState.DestinationClaimOnly
                    : originalExit is null
                        ? CandidateReviewState.OriginalProcessOutcomeUnknown
                        : originalExit.OriginalProcessExitCode != 0
                            ? CandidateReviewState.OriginalProcessFailed
                            : hasReceipt
                                ? CandidateReviewState.SourceReportedOnly
                                : CandidateReviewState.OriginalProcessExitedWithoutReceipt;

            reviews.Add(new CandidateReview(intent.Provider, intent.Operation,
                intent.Phase, intent.OperationAttemptToken, state));
        }
        return reviews.AsReadOnly();
    }

    private static bool SameBinding(Binding left, Binding right) =>
        left.SchemaVersion == right.SchemaVersion &&
        left.QueueItemId == right.QueueItemId &&
        left.AttemptToken == right.AttemptToken &&
        left.PlanRevision == right.PlanRevision &&
        string.Equals(left.PlanDigest, right.PlanDigest, StringComparison.Ordinal) &&
        string.Equals(left.QueueFingerprint, right.QueueFingerprint, StringComparison.Ordinal) &&
        left.Source == right.Source && left.Destination == right.Destination &&
        left.OrderedNicPairs.SequenceEqual(right.OrderedNicPairs);

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit) &&
        value.Any(c => c != '0');

    private static bool IsAsciiLetterOrDigit(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    private static bool IsBoundedText(string? value, int maximum, bool required) =>
        value is null ? !required :
        value.Length <= maximum && (!required || !string.IsNullOrWhiteSpace(value)) &&
        value.All(c => !char.IsControl(c));

    private static bool IsCanonicalUnicastMac(string? value)
    {
        if (value is not { Length: 17 })
            return false;
        for (var i = 0; i < value.Length; i++)
        {
            if (i % 3 == 2 ? value[i] != ':' :
                !(value[i] is >= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }
        return (Convert.ToByte(value[..2], 16) & 1) == 0 &&
            value != "00:00:00:00:00:00";
    }
}
