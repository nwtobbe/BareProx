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
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Claims;
using BareProx.Services.Migration.OntapNative;
using System.Text.Json;
using BareProx.Data;
using BareProx.Models;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// D4 site-target approval boundary. The caller MUST supply an
/// authenticated principal of the original plan owner and exact operator-
/// reviewed bytes. Approval alone never dispatches a guest operation.
/// Targets are approved BEFORE native Windows guest staging and are bound
/// to the original immutable D3 plan+attempt, NOT accepted from a guest.
/// SQLite stores only policy SHA-256, count and original binding metadata.
/// </summary>
internal static class D4SiteTargetPolicy
{
    internal const string PreapprovalStep = "GuestPrepD4SiteTargetPolicyPreapproved";
    private const string ApprovalStep = "GuestPrepD4SiteTargetPolicyApproved";
    private const string StageStep = "NativeWindowsStaging";
    internal const string StagingIntentStep = "NativeWindowsStagingIntent";
    private const int MaxBytes = 8192;
    private const int MaxTargets = 8;

    private sealed record Target(string DestinationMac, string Host, int Port);
    private sealed record Approval(
        int SchemaVersion, int QueueItemId, Guid AttemptToken,
        int Revision, string PlanDigest, string QueueFingerprint,
        int TargetVmId, string SourceBiosUuid, string Actor,
        string PolicySha256, int PolicyByteCount, int TargetCount,
        DateTimeOffset ApprovedUtc);

    internal sealed record StagingIntent(
        int SchemaVersion, int QueueItemId, Guid AttemptToken,
        string QueueSha256, string? ApprovedPolicySha256);

    internal sealed record GuestArtifact(string FileName, byte[] Bytes, string Sha256);

    /// <summary>
    /// Approve exact policy bytes against an untouched immutable queue plan,
    /// before Play/dispatch. The first native claim binds this receipt to its
    /// original attempt atomically; no running worker waits for human input.
    /// </summary>
    internal static async Task<string> PreapproveBeforeDispatchAsync(
        MigrationDbContext db, int queueId,
        ClaimsPrincipal authenticatedOperator, string reviewedPlanDigest,
        byte[] policyBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        // Never use the browser-bound DEBUG discovery actor for target approval.
        ArgumentNullException.ThrowIfNull(authenticatedOperator);
        var authenticatedActor = authenticatedOperator.Identity?.IsAuthenticated == true &&
            authenticatedOperator.FindFirst(ClaimTypes.NameIdentifier) is { Value.Length: > 0 }
                ? VerifiedGuestProof.Actor(authenticatedOperator) : "";
        if (string.IsNullOrWhiteSpace(authenticatedActor))
            throw new InvalidDataException(
                "D4 site approval needs an authenticated original plan owner.");
        var targets = ParseOperatorPolicy(policyBytes);
        var digest = Convert.ToHexString(SHA256.HashData(policyBytes));

        await using var tx = await db.Database
            .BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct)
            .ConfigureAwait(false);
        var queue = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(db, queue, ct)
            .ConfigureAwait(false) ?? throw new InvalidDataException("D4 approval requires an immutable D3 plan.");
        if (!string.Equals(authenticatedActor, plan.Actor, StringComparison.Ordinal) ||
            !string.Equals(reviewedPlanDigest, plan.PlanDigest, StringComparison.Ordinal) ||
            plan.Provider != GuestPrepProvider.Windows.ToString() ||
            !plan.SourceShutdownAuthorized)
            throw new InvalidOperationException(
                "D4 site targets must be approved by the original authenticated Windows plan actor.");

        ValidateOriginalDestinationMacs(plan.NicsJson, targets);
        await RequireUnstartedReviewAsync(db, queue, ct).ConfigureAwait(false);
        if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
            x => x.ItemId == queueId && x.Step == PreapprovalStep, ct).ConfigureAwait(false))
            throw new InvalidOperationException("D4 site policy was already reviewed; it cannot be replaced.");

        var receipt = new Approval(
            1, queueId, Guid.Empty, plan.Revision, plan.PlanDigest,
            plan.QueueFingerprint, plan.TargetVmId, plan.BiosUuid,
            authenticatedActor, digest, policyBytes.Length, targets.Count,
            DateTimeOffset.UtcNow);
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, ServerName = queue.Name,
            Step = PreapprovalStep, Level = "Info", Utc = DateTime.UtcNow,
            DataJson = JsonSerializer.Serialize(receipt),
            Message = "D4 site target digest reviewed before dispatch; exact queue plan frozen. No guest work or network probe authorized."
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return digest;
    }

    // Read-only preview and POST both reject a job already handed to Play.
    // POST repeats this inside its serializable transaction. A concurrent
    // native claim either sees the committed policy or makes review fail.
    internal static async Task RequireUnstartedReviewAsync(
        MigrationDbContext db, MigrationQueueItem queue, CancellationToken ct)
    {
        var playback = MigrationQueuePlayback.ReadState();
        if (queue.Status != "AutomationPending" || !queue.NativeQcow2SelectedAtQueue ||
            (playback.Active && playback.AcceptedIds.Contains(queue.Id)) ||
            await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
                .AnyAsync(x => x.QueueItemId == queue.Id, ct).ConfigureAwait(false) ||
            await db.Set<MigrationNativeExecutionLease>().AsNoTracking()
                .AnyAsync(x => x.QueueItemId == queue.Id, ct).ConfigureAwait(false) ||
            await db.Set<MigrationNativeCutoverLease>().AsNoTracking()
                .AnyAsync(x => x.QueueItemId == queue.Id, ct).ConfigureAwait(false) ||
            await MigrationRecoveryEvidence.QueueIdsRequiringRetention(db)
                .AnyAsync(id => id == queue.Id, ct).ConfigureAwait(false) ||
            await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queue.Id &&
                    (x.Step == NativeParallelOwnership.AdmissionStep ||
                     x.Step == GuestPrepPlanStore.AttemptPinStep ||
                     x.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep ||
                     x.Step == StageStep || x.Step == StagingIntentStep ||
                     x.Step == "NativeWindowsStagingFailed" || x.Step == ApprovalStep), ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "D4 target review must finish on an untouched automatic Windows queue item before Play.");
    }

    internal static async Task<string?> ReadPreapprovedDigestAsync(
        MigrationDbContext db, int queueId, MigrationGuestPrepPlanRevision plan, CancellationToken ct)
    {
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
            x => x.ItemId == queueId && x.Step == PreapprovalStep, ct).ConfigureAwait(false))
            return null;
        return (await RequireOriginalApprovalAsync(db, queueId, Guid.Empty, plan, ct,
            PreapprovalStep).ConfigureAwait(false)).PolicySha256;
    }

    // Called while the original immutable D3 plan and native attempt are
    // pinned in ONE claim transaction. An approval cannot authorize a new
    // plan, another guest/target or a later retry, even after process restart.
    internal static async Task BindPreapprovedWithinClaimAsync(
        MigrationDbContext db, MigrationQueueItem queue, Guid attempt,
        MigrationGuestPrepPlanRevision plan, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null || attempt == Guid.Empty)
            throw new InvalidOperationException("D4 approval binding requires the original native claim transaction.");
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
            x => x.ItemId == queue.Id && x.Step == PreapprovalStep, ct).ConfigureAwait(false))
            return; // No policy: retain the existing complete bundle route.
        var reviewed = await RequireOriginalApprovalAsync(db, queue.Id, Guid.Empty, plan, ct,
            PreapprovalStep).ConfigureAwait(false);
        if (plan.Provider != "Windows" || !plan.SourceShutdownAuthorized ||
            !queue.NativeQcow2SelectedAtQueue ||
            await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queue.Id && (x.Step == ApprovalStep ||
                    x.Step == StagingIntentStep || x.Step == StageStep ||
                    x.Step == "NativeWindowsStagingFailed"), ct).ConfigureAwait(false))
            throw new InvalidOperationException("D4 site approval cannot be rebound or adopted by another route.");
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queue.Id, ServerName = queue.Name, Step = ApprovalStep,
            Level = "Info", Utc = DateTime.UtcNow,
            DataJson = JsonSerializer.Serialize(reviewed with { AttemptToken = attempt }),
            Message = "Previously reviewed exact D4 site policy bound to the first original native attempt; no guest operation authorized."
        });
    }

    // Called INSIDE the same serializable transaction that claims Windows
    // staging and writes StagingIntentStep, before any external guest write.
    // No policy remains a valid historical/full-bundle route.
    internal static async Task<string?> FreezeApprovalWithinStagingAsync(
        DbContext db, MigrationQueueItem queue, Guid attempt, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("D4 policy freeze requires the staging transaction.");
        if (db is not MigrationDbContext migration) return null;
        await GuestPrepPlanStore.RequirePinnedAttemptAsync(db, queue, attempt, ct)
            .ConfigureAwait(false);
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queue.Id && x.Step == ApprovalStep, ct).ConfigureAwait(false))
            return null;
        var (_, plan) = await RequireOriginalPlanAsync(migration, queue.Id, attempt, ct)
            .ConfigureAwait(false);
        return (await RequireOriginalApprovalAsync(migration, queue.Id, attempt, plan, ct)
            .ConfigureAwait(false)).PolicySha256;
    }

    /// <summary>
    /// Deterministically form the guest's nonce-bound target file using the
    /// SAME operator-reviewed source bytes whose digest was previously
    /// registered in the migration DB. Does not upload to any guest.
    /// The D4 network capture nonce must already be persisted separately.
    /// </summary>
    internal static async Task<GuestArtifact> MaterializeForOriginalNonceAsync(
        MigrationDbContext db, int queueId, Guid attempt, string networkNonce,
        byte[] originalPolicyBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!ValidNonce(networkNonce))
            throw new InvalidDataException("D4 original network nonce is invalid.");

        var targets = ParseOperatorPolicy(originalPolicyBytes);
        var (queue, plan) = await RequireOriginalPlanAsync(
            db, queueId, attempt, ct).ConfigureAwait(false);
        ValidateOriginalDestinationMacs(plan.NicsJson, targets);
        var approval = await RequireOriginalApprovalAsync(
            db, queueId, attempt, plan, ct).ConfigureAwait(false);
        // A valid approval alone is insufficient: initial staging must have
        // frozen that exact digest under the original exclusive attempt.
        var stagingRows = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == StagingIntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        if (stagingRows.Length != 1 || string.IsNullOrWhiteSpace(stagingRows[0]))
            throw new InvalidDataException("D4 policy lacks a unique original staging freeze.");
        StagingIntent? staging;
        try { staging = JsonSerializer.Deserialize<StagingIntent>(stagingRows[0]!); }
        catch (JsonException) { throw new InvalidDataException("D4 staging freeze is malformed."); }
        if (staging is null || staging.SchemaVersion != 1 ||
            staging.QueueItemId != queueId || staging.AttemptToken != attempt ||
            staging.ApprovedPolicySha256 != approval.PolicySha256 ||
            string.IsNullOrWhiteSpace(staging.QueueSha256))
            throw new InvalidDataException("D4 staging did not freeze the original approved policy.");
        var digest = SHA256.HashData(originalPolicyBytes);
        if (approval.PolicyByteCount != originalPolicyBytes.Length ||
            approval.TargetCount != targets.Count ||
            !CryptographicOperations.FixedTimeEquals(
                digest, Convert.FromHexString(approval.PolicySha256)))
            throw new InvalidDataException(
                "D4 operator site target policy differs from original approved bytes.");

        // Do not accept an arbitrary caller-provided nonce. The original
        // D4 source-network capture intent already pinned it before this
        // guest artifact can be created.
        var original = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == "GuestPrepSourceNetworkCaptureIntent")
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        if (original.Length != 1 || string.IsNullOrEmpty(original[0]))
            throw new InvalidDataException(
                "D4 site policy materialization requires original capture nonce.");
        using (var doc = JsonDocument.Parse(original[0]!))
        {
            var root = doc.RootElement;
            if (!FieldEquals(root, "Nonce", networkNonce) ||
                !FieldEquals(root, "PlanDigest", plan.PlanDigest) ||
                !FieldEquals(root, "BiosUuid", plan.BiosUuid) ||
                !root.TryGetProperty("AttemptToken", out var token) ||
                token.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(token.GetString(), out var pinned) ||
                pinned != attempt ||
                !root.TryGetProperty("QueueItemId", out var itemId) ||
                !itemId.TryGetInt32(out var sourceQueue) ||
                sourceQueue != queueId ||
                !root.TryGetProperty("Revision", out var revision) ||
                !revision.TryGetInt32(out var sourceRevision) ||
                sourceRevision != plan.Revision ||
                !root.TryGetProperty("ReservedUtc", out var reserved) ||
                reserved.ValueKind != JsonValueKind.String ||
                !DateTimeOffset.TryParse(reserved.GetString(), out var reservedUtc) ||
                reservedUtc.Offset != TimeSpan.Zero ||
                reservedUtc < approval.ApprovedUtc ||
                reservedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
                throw new InvalidDataException(
                    "D4 site policy nonce is not pinned to the original source capture/attempt.");
        }

        var serialized = JsonSerializer.SerializeToUtf8Bytes(new
        {
            SchemaVersion = 1,
            AttemptNonce = networkNonce,
            Targets = targets.Select(t => new
            {
                t.DestinationMac, t.Host, t.Port
            }).ToArray()
        });
        if (serialized.Length is < 64 or > MaxBytes)
            throw new InvalidDataException(
                "Nonce-bound D4 TCP site target file exceeds helper limits.");
        return new GuestArtifact(
            "d4-site-targets-" + networkNonce + ".json",
            serialized, Convert.ToHexString(SHA256.HashData(serialized)));
    }

    private static async Task<Approval> RequireOriginalApprovalAsync(
        MigrationDbContext db, int queueId, Guid attempt,
        MigrationGuestPrepPlanRevision plan, CancellationToken ct, string step = ApprovalStep)
    {
        var rows = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == step)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        if (rows.Length != 1)
            throw new InvalidDataException(
                "D4 site targets lack a unique original operator-approval receipt.");
        Approval? a;
        try { a = JsonSerializer.Deserialize<Approval>(rows[0] ?? ""); }
        catch (JsonException) { throw new InvalidDataException("D4 site approval receipt is invalid."); }
        if (a is null ||
            a.SchemaVersion != 1 || a.QueueItemId != queueId ||
            a.AttemptToken != attempt || a.Revision != plan.Revision ||
            a.PlanDigest != plan.PlanDigest ||
            a.QueueFingerprint != plan.QueueFingerprint ||
            a.TargetVmId != plan.TargetVmId || a.SourceBiosUuid != plan.BiosUuid ||
            a.Actor != plan.Actor ||
            a.PolicySha256 is null || a.PolicySha256.Length != 64 ||
            a.PolicySha256.Any(x => !Uri.IsHexDigit(x) || char.IsLower(x)) ||
            a.PolicyByteCount is < 64 or > MaxBytes ||
            a.TargetCount is < 1 or > MaxTargets ||
            a.ApprovedUtc == default || a.ApprovedUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new InvalidDataException(
                "D4 site target approval is not original-attempt bound.");
        return a;
    }

    private static async Task<(MigrationQueueItem Queue, MigrationGuestPrepPlanRevision Plan)>
        RequireOriginalPlanAsync(MigrationDbContext db, int queueId, Guid attempt,
            CancellationToken ct)
    {
        var queue = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var plan = await GuestPrepPlanStore.ReadValidatedBundledWorkerPlanAsync(
            db, queue, ct).ConfigureAwait(false) ??
            throw new InvalidDataException("D4 site approval needs an immutable D3 plan.");
        await GuestPrepPlanStore.RequirePinnedAttemptAsync(
            db, queue, attempt, ct).ConfigureAwait(false);
        return (queue, plan);
    }

    private static IReadOnlyList<Target> ParseOperatorPolicy(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 64 or > MaxBytes)
            throw new InvalidDataException("D4 operator site target policy exceeds limits.");
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
        {
            AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 8
        });
        var root = doc.RootElement;
        RequireProperties(root, "SchemaVersion", "Targets");
        if (!root.GetProperty("SchemaVersion").TryGetInt32(out var version) ||
            version != 1)
            throw new InvalidDataException("Unsupported D4 site approval schema.");
        var items = root.GetProperty("Targets");
        if (items.ValueKind != JsonValueKind.Array ||
            items.GetArrayLength() is < 1 or > MaxTargets)
            throw new InvalidDataException("D4 operator must approve 1-8 site targets.");
        var targets = new List<Target>();
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.EnumerateArray())
        {
            RequireProperties(item, "DestinationMac", "Host", "Port");
            var mac = ReadString(item, "DestinationMac");
            var host = ReadString(item, "Host");
            if (!ValidMac(mac) || !ValidHost(host) ||
                !item.GetProperty("Port").TryGetInt32(out var port) ||
                port is < 1 or > 65535 ||
                !unique.Add(mac + "|" + host + "|" + port))
                throw new InvalidDataException(
                    "D4 site approval contains an invalid or repeated destination MAC, host or TCP port.");
            targets.Add(new Target(mac, host, port));
        }
        return targets;
    }

    /// <summary>
    /// Independently bind approved destination MACs to the exact original
    /// source-to-destination map downloaded through authenticated signed
    /// vCenter Guest Filesystem read-back. Its SHA must match the ORIGINAL
    /// migration SQLite source/map fingerprint, not a caller-provided hash.
    /// This check MUST complete before uploading any site-policy artifact.
    /// No network addresses or policy details are logged to SQLite.
    /// </summary>
    internal static string VerifyOriginalStagedMacOwnership(
        byte[] approvedOriginalPolicyBytes, string? plannedNicsJson,
        byte[] signedGuestMacMapBytes, string pinnedOriginalMapSha256)
    {
        var targets = ParseOperatorPolicy(approvedOriginalPolicyBytes);
        ValidateOriginalDestinationMacs(plannedNicsJson, targets);
        if (signedGuestMacMapBytes is null ||
            signedGuestMacMapBytes.Length is < 2 or > 65_536 ||
            pinnedOriginalMapSha256 is null ||
            pinnedOriginalMapSha256.Length != 64 ||
            pinnedOriginalMapSha256.Any(c => !Uri.IsHexDigit(c) || char.IsLower(c)))
            throw new InvalidDataException(
                "D4 staged MAC map or original migration SHA-256 is invalid.");

        var actualHash = SHA256.HashData(signedGuestMacMapBytes);
        if (!CryptographicOperations.FixedTimeEquals(
                actualHash, Convert.FromHexString(pinnedOriginalMapSha256)))
            throw new InvalidDataException(
                "D4 signed staged MAC mapping differs from original migration fingerprint.");

        using var doc = JsonDocument.Parse(signedGuestMacMapBytes,
            new JsonDocumentOptions
            {
                MaxDepth = 16, AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow
            });
        if (doc.RootElement.ValueKind != JsonValueKind.Array ||
            doc.RootElement.GetArrayLength() is < 1 or > 32)
            throw new InvalidDataException("D4 original signed NIC mapping is missing.");

        var seenSource = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDestination = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            RequireProperties(row, "SourceMac", "DestinationMac");
            var source = ReadString(row, "SourceMac");
            var destination = ReadString(row, "DestinationMac");
            if (!ValidMac(source) || !ValidMac(destination) ||
                !seenSource.Add(source) || !seenDestination.Add(destination))
                throw new InvalidDataException(
                    "D4 original signed NIC mapping contains an invalid/duplicate MAC.");
        }
        var plannedMacs = ReadPlannedDestinationMacs(plannedNicsJson);
        if (!seenDestination.SetEquals(plannedMacs) ||
            targets.Any(t => !seenDestination.Contains(t.DestinationMac)))
            throw new InvalidDataException(
                "D4 site targets or original planned NICs differ from the signed source-to-destination MAC map.");
        return Convert.ToHexString(actualHash);
    }

    private static void ValidateOriginalDestinationMacs(
        string? nicJson, IReadOnlyList<Target> targets)
    {
        var allowed = ReadPlannedDestinationMacs(nicJson);
        if (targets.Any(t => !allowed.Contains(t.DestinationMac)))
            throw new InvalidDataException(
                "D4 site target MAC must exist in the original planned destination NIC list.");
    }

    private static HashSet<string> ReadPlannedDestinationMacs(string? nicJson)
    {
        if (string.IsNullOrWhiteSpace(nicJson))
            throw new InvalidDataException("D4 original plan has no destination NICs.");
        using var doc = JsonDocument.Parse(nicJson, new JsonDocumentOptions { MaxDepth = 16 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("D4 original planned NIC list is invalid.");
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var nic in doc.RootElement.EnumerateArray())
        {
            if (nic.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(
                    "D4 planned destination NIC entry is malformed.");
            var hasUpper = nic.TryGetProperty("Mac", out var upper);
            var hasLower = nic.TryGetProperty("mac", out var lower);
            if (hasUpper == hasLower ||
                !ValidMacValue(hasUpper ? upper : lower))
                throw new InvalidDataException(
                    "D4 planned destination MAC list is incomplete or ambiguous.");
            var mac = (hasUpper ? upper : lower).GetString()!;
            if (!allowed.Add(mac))
                throw new InvalidDataException(
                    "D4 planned destination MAC list is incomplete or ambiguous.");
        }
        if (allowed.Count is < 1 or > 32)
            throw new InvalidDataException("D4 planned NIC count is unsupported.");
        return allowed;
    }

    private static void RequireProperties(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("D4 site target policy object required.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in obj.EnumerateObject())
            if (!keys.Add(member.Name) || !names.Contains(member.Name))
                throw new InvalidDataException(
                    "D4 site target policy contains duplicate/unknown properties.");
        if (keys.Count != names.Length || names.Any(n => !keys.Contains(n)))
            throw new InvalidDataException(
                "D4 site target policy is missing required fields.");
    }

    private static string ReadString(JsonElement item, string property)
    {
        var value = item.GetProperty(property);
        if (value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidDataException("D4 site target value missing or invalid.");
        return value.GetString()!;
    }

    private static bool ValidMacValue(JsonElement mac) =>
        mac.ValueKind == JsonValueKind.String && ValidMac(mac.GetString());

    private static bool ValidMac(string? mac)
    {
        if (mac?.Length != 17) return false;
        for (var i = 0; i < mac.Length; i++)
            if (i % 3 == 2 ? mac[i] != ':' : !Uri.IsHexDigit(mac[i]))
                return false;
        return true;
    }

    private static bool ValidHost(string text)
    {
        if (IPAddress.TryParse(text, out var ip))
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = ip.GetAddressBytes();
            return b[0] is not (0 or 127 or >= 224) &&
                !(b[0] == 169 && b[1] == 254) &&
                !(b[0] == 100 && b[1] is >= 64 and <= 127) &&
                !(b[0] == 192 && b[1] == 0 && b[2] == 2) &&
                !(b[0] == 198 && b[1] is 18 or 19) &&
                !(b[0] == 198 && b[1] == 51 && b[2] == 100) &&
                !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
        if (text.Length is < 4 or > 253 ||
            text.Any(x => x > 127 || char.IsWhiteSpace(x)) ||
            text.Contains("..", StringComparison.Ordinal) ||
            text.StartsWith(".", StringComparison.Ordinal) ||
            text.EndsWith(".", StringComparison.Ordinal))
            return false;
        var labels = text.Split('.');
        return labels.Length >= 2 && labels.All(x =>
            x.Length is >= 1 and <= 63 &&
            x[0] != '-' && x[^1] != '-' &&
            x.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-'));
    }

    private static bool FieldEquals(JsonElement obj, string field, string value) =>
        obj.TryGetProperty(field, out var entry) &&
        entry.ValueKind == JsonValueKind.String &&
        string.Equals(entry.GetString(), value, StringComparison.Ordinal);

    private static bool ValidNonce(string? nonce) =>
        nonce?.Length == 32 && nonce.All(x => Uri.IsHexDigit(x) && !char.IsUpper(x));
}
