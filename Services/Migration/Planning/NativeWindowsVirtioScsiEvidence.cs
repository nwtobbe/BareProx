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
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// D4 Windows initial SCSI/software outcomes. New full-bundle runs consume GuestPrep's
/// own structured preparation/verification report. Historical independent
/// process receipts remain readable; the normal worker does not run an
/// additional guest verifier after GuestPrep already checked the binding.
/// </summary>
internal static class NativeWindowsVirtioScsiEvidence
{
    private const string IntentStep = "GuestPrepScsiVerifyIntent";
    private const string VerifiedStep = "GuestPrepScsiVerified";
    private const string Reason = "WindowsVirtioScsiBindingVerified";
    private const string Operation = nameof(GuestPrepOperation.InjectVirtioScsi);
    private const string ReportedStep = "GuestPrepScsiReported";
    private const string ReportedReason = "GuestPrepReportedScsiVerified";
    private const string SoftwareOperation = nameof(GuestPrepOperation.InstallGuestAgentAndDrivers);
    private const string SoftwareStep = "GuestPrepSoftwareReported";
    private const string SoftwareReason = "GuestPrepReportedGuestSoftwareInstalled";
    // Version 2 commits BOTH initial operations atomically. Version 1 remains
    // readable for earlier SCSI-only runs; never backfill a historical attempt.
    private const int InitialReportVersion = 2;
    private sealed record Reported(int SchemaVersion, int QueueId, Guid Attempt, int Revision,
        string PlanDigest, long GuestProcessId, string ReportSha256, DateTimeOffset ObservedUtc);

    private sealed record Intent(int QueueItemId, Guid AttemptToken, int Revision,
        string PlanDigest, string Operation);

    private sealed record Completed(Intent Binding, string VcenterVmId,
        string SourceBiosUuid, long GuestProcessId,
        DateTimeOffset StartedUtc, DateTimeOffset CompletedUtc, int ExitCode);

    private static async Task<MigrationGuestPrepPlanRevision?> RequirePlanAsync(
        DbContext db, int queueId, Guid attempt, CancellationToken ct)
    {
        if (queueId <= 0 || attempt == Guid.Empty)
            throw new InvalidDataException("Windows GuestPrep outcome requires an original attempt.");
        if (db is not MigrationDbContext migration)
            return null;
        var queue = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var plan = await GuestPrepPlanStore.ReadHeadAsync(migration, queueId, ct)
            .ConfigureAwait(false);
        if (plan is null) return null;
        await GuestPrepPlanStore.RequirePinnedAttemptAsync(
            db, queue, attempt, ct).ConfigureAwait(false);
        if (plan.Provider != GuestPrepProvider.Windows.ToString() ||
            plan.Mode is not ("LegacyBundleAssessmentOnly" or BareProx.GuestPrep.Contracts.WindowsGuestPrepSelection.Mode) ||
            string.IsNullOrWhiteSpace(plan.VcenterVmId))
            throw new InvalidOperationException(
                "Windows GuestPrep outcome requires the original verified Windows bundle.");
        var selected = await db.Set<MigrationGuestPrepPlanOperation>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueId &&
                x.Revision == plan.Revision && x.Operation == Operation, ct)
            .ConfigureAwait(false);
        if (selected is null || !selected.Selected ||
            selected.Phase != GuestPrepPhase.BeforeShutdown.ToString())
            throw new InvalidOperationException(
                "The original plan did not select Windows VirtIO SCSI preparation.");

        // The initial checkpoint is a required predecessor. FinalCutover uses
        // the same journal step and may already be verified when first boot
        // reads this evidence. Validate both phases without counting the final
        // checkpoint as a second initial proof or as its replacement.
        var previous = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId &&
                x.Step == NativeGuestPrepBundleCheckpointJournal.VerifiedStep)
            .OrderBy(x => x.Id)
            .Select(x => x.DataJson).Take(3).ToArrayAsync(ct)
            .ConfigureAwait(false);
        bool valid = previous.Length is 1 or 2;
        int initialCount = 0, finalCount = 0;
        foreach (var row in previous)
        {
            if (!valid || row is null)
            {
                valid = false;
                break;
            }
            try
            {
                using var json = JsonDocument.Parse(row);
                var root = json.RootElement;
                valid = root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("SchemaVersion", out var schema) &&
                    schema.GetInt32() == GuestPrepPlan.CurrentSchemaVersion &&
                    root.TryGetProperty("QueueItemId", out var recordedQueue) &&
                    recordedQueue.GetInt32() == queueId &&
                    root.TryGetProperty("AttemptToken", out var token) &&
                    token.GetGuid() == attempt &&
                    root.TryGetProperty("Revision", out var rev) &&
                    rev.GetInt32() == plan.Revision &&
                    root.TryGetProperty("PlanDigest", out var digest) &&
                    digest.GetString() == plan.PlanDigest;
                if (valid)
                {
                    if (!root.TryGetProperty("Phase", out var phase)) valid = false;
                    else if (phase.GetString() == GuestPrepPhase.BeforeShutdown.ToString()) initialCount++;
                    else if (phase.GetString() == GuestPrepPhase.FinalCutover.ToString() && initialCount == 1) finalCount++;
                    else valid = false;
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
            {
                valid = false;
            }
        }
        if (!valid || initialCount != 1 || finalCount > 1)
            throw new InvalidOperationException(
                "Windows GuestPrep outcome requires one verified initial checkpoint bound to the original attempt and plan.");
        return plan;
    }

    // GuestPrep already runs prepare-scsi, verify-scsi and prepare-all itself.
    // prepare-all's successful exit includes driver-package/agent installation
    // checks. This does not prove the agent can communicate after target boot.
    internal static async Task RecordGuestPrepResultAsync(DbContext db, int queueId, Guid attempt, CancellationToken ct)
    {
        if (db is not MigrationDbContext) return;
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct).ConfigureAwait(false);
        var plan = await RequirePlanAsync(db, queueId, attempt, ct).ConfigureAwait(false);
        if (plan is null) return;
        var selection = await GuestPrepPlanStore.ReadWindowsSelectionAsync(db,
            await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == queueId, ct), ct);
        bool softwareSelected = selection is null || selection.Contains(SoftwareOperation, StringComparer.Ordinal);
        if (softwareSelected) await RequireSoftwareSelectedAsync(db, queueId, plan, ct).ConfigureAwait(false);
        var output = await ReadReportedContextAsync(db, queueId, attempt, plan, ct).ConfigureAwait(false);
        if (await db.Set<MigrationGuestPrepOperationResult>().AsNoTracking().AnyAsync(x =>
                x.QueueItemId == queueId && (x.Operation == Operation || x.Operation == SoftwareOperation), ct).ConfigureAwait(false) ||
            await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == queueId &&
                (x.Step == ReportedStep || x.Step == SoftwareStep || x.Step == IntentStep || x.Step == VerifiedStep), ct).ConfigureAwait(false))
            throw new InvalidOperationException("Initial GuestPrep outcome already exists; never replace original evidence or repeat GuestPrep.");
        var reported = new Reported(selection is null ? InitialReportVersion : 3, queueId, attempt, plan.Revision,
            plan.PlanDigest, output.GuestProcessId, output.Report.Sha256, output.ProcessCompletedAtUtc);
        void AddOutcome(string operation, string step, string reason, string message)
        {
            db.Set<MigrationGuestPrepOperationResult>().Add(new MigrationGuestPrepOperationResult
            {
                QueueItemId = queueId, Revision = plan.Revision, AttemptToken = attempt, Operation = operation,
                Sequence = 1, State = "Verified", ReasonCode = reason,
                ObservedUtc = output.ProcessCompletedAtUtc.UtcDateTime
            });
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = queueId, ServerName = plan.TargetName, Step = step, Level = "Info", Utc = DateTime.UtcNow,
                DataJson = JsonSerializer.Serialize(reported), Message = message
            });
        }
        AddOutcome(Operation, ReportedStep, ReportedReason,
            "GuestPrep reported its SCSI preparation and built-in verification successful; original run recorded without another guest process.");
        if (softwareSelected) AddOutcome(SoftwareOperation, SoftwareStep, SoftwareReason,
            "GuestPrep reported VirtIO driver package and QEMU Guest Agent installed; destination boot and agent connectivity remain separate checks.");
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task RequireSoftwareSelectedAsync(DbContext db, int queueId,
        MigrationGuestPrepPlanRevision plan, CancellationToken ct)
    {
        var selected = await db.Set<MigrationGuestPrepPlanOperation>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueId && x.Revision == plan.Revision &&
                x.Operation == SoftwareOperation, ct).ConfigureAwait(false);
        if (selected is null || !selected.Selected || selected.Phase != GuestPrepPhase.BeforeShutdown.ToString())
            throw new InvalidOperationException("The original plan did not select Windows guest software installation before shutdown.");
    }

    private static async Task RequireReportedOutcomeAsync(DbContext db, int queueId, Guid attempt,
        MigrationGuestPrepPlanRevision plan, NativeWindowsGuestPrepOutputReader.StoredOutput output,
        Reported recorded, string operation, string reason, CancellationToken ct)
    {
        var results = await db.Set<MigrationGuestPrepOperationResult>().AsNoTracking().Where(x =>
            x.QueueItemId == queueId && x.Operation == operation).OrderBy(x => x.QueueItemId).ThenBy(x => x.Revision).ThenBy(x => x.Operation).ThenBy(x => x.AttemptToken).ThenBy(x => x.Sequence).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        if (recorded.SchemaVersion is not (1 or InitialReportVersion or 3) ||
            recorded != new Reported(recorded.SchemaVersion, queueId, attempt, plan.Revision, plan.PlanDigest,
                output.GuestProcessId, output.Report.Sha256, output.ProcessCompletedAtUtc) ||
            results.Length != 1 || results[0].Revision != plan.Revision || results[0].AttemptToken != attempt ||
            results[0].Sequence != 1 || results[0].State != "Verified" || results[0].ReasonCode != reason ||
            results[0].ObservedUtc != output.ProcessCompletedAtUtc.UtcDateTime)
            throw new InvalidDataException("GuestPrep-reported operation disagrees with its original process report.");
    }

    // Read-only link from a destination first-boot observation back to the
    // exact source GuestPrep report that already passed the original shutdown
    // gate. Historical independent-verifier runs have no such report and
    // remain explicitly unlinked; never retrofit or manufacture one.
    internal sealed record SourceReportReference(
        string ReportSha256, string QueueSha256, long GuestProcessId,
        DateTimeOffset ProcessCompletedAtUtc, string SourceVcenterVmId,
        string SourceBiosUuid,
        NativeWindowsGuestPrepOutputReader.Capture[]? SourceCaptures = null,
        // 1 = original GuestPrep SCSI-only receipt; 2 = both original
        // SCSI and guest-software receipts. This is SOURCE provenance only.
        int InitialReceiptSchemaVersion = 0);

    internal static async Task<SourceReportReference?> ReadOriginalSourceReportAsync(
        DbContext db, int queueId, Guid attempt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db is not MigrationDbContext) return null;
        var plan = await RequirePlanAsync(db, queueId, attempt, ct).ConfigureAwait(false);
        if (plan is null) return null;

        // Before the structured report was introduced, the independent
        // SCSI proof had a different provenance. Do not require or invent
        // the new file-backed report for those original attempts.
        var hasReport = await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
            x => x.ItemId == queueId && x.Step == NativeWindowsGuestPrepOutputReader.LogStep,
            ct).ConfigureAwait(false);
        if (!hasReport) return null;

        // This checks the matching reported operation row(s), original
        // attempt/plan, source process and preparation before exposing a hash.
        // A report without the corresponding outcome receipt is NOT proof.
        await RequireVerifiedAsync(db, queueId, attempt, ct).ConfigureAwait(false);
        if (!await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(
                x => x.ItemId == queueId && x.Step == ReportedStep, ct).ConfigureAwait(false))
            throw new InvalidDataException(
                "Original GuestPrep source report lacks its matching reported operation evidence.");
        var output = await ReadReportedContextAsync(db, queueId, attempt, plan, ct)
            .ConfigureAwait(false);
        // RequireVerifiedAsync above has already checked this exact original
        // report against its attempt/process, result row(s) and receipt(s).
        // Surface only the version of that checked receipt: a historical v1
        // run cannot be upgraded into a v2 software-installation claim.
        var scsiReceipt = await ReadSingleAsync<Reported>(
            db, queueId, ReportedStep, ct).ConfigureAwait(false);
        if (scsiReceipt.SchemaVersion is not (1 or InitialReportVersion or 3) ||
            scsiReceipt.QueueId != queueId ||
            scsiReceipt.Attempt != attempt ||
            scsiReceipt.Revision != plan.Revision ||
            scsiReceipt.PlanDigest != plan.PlanDigest ||
            scsiReceipt.GuestProcessId != output.GuestProcessId ||
            scsiReceipt.ReportSha256 != output.Report.Sha256 ||
            scsiReceipt.ObservedUtc != output.ProcessCompletedAtUtc)
            throw new InvalidDataException(
                "Original GuestPrep source receipt version does not belong to the checked attempt and report.");
        return new SourceReportReference(output.Report.Sha256, output.QueueSha256,
            output.GuestProcessId, output.ProcessCompletedAtUtc,
            output.SourceVcenterVmId, output.SourceBiosUuid,
            output.Report.SourceCaptures, scsiReceipt.SchemaVersion);
    }

    private static bool ValidSourceCaptures(NativeWindowsGuestPrepOutputReader.Output report)
    {
        var captures = report.SourceCaptures;
        if (captures is null) return true; // Historical report; do not backfill.
        var expected = new[] { "network", "storage" }.Where(name =>
            report.Stages.Any(stage => stage.Name == name + "-capture")).ToArray();
        if (captures.Length != expected.Length) return false;
        for (int i = 0; i < captures.Length; i++)
        {
            var capture = captures[i];
            if (capture is null || capture.Name != expected[i] ||
                capture.ByteLength is < 1 or > 8 * 1024 * 1024 ||
                capture.Sha256 is not { Length: 64 } ||
                capture.Sha256.Any(c => !Uri.IsHexDigit(c) || char.IsLower(c)) ||
                (capture.Name == "network" && capture.DiskCount is not null) ||
                (capture.Name == "storage" && capture.DiskCount is not null &&
                    capture.DiskCount is not (>= 1 and <= 4096)))
                return false;
        }
        return true;
    }

    private static async Task<NativeWindowsGuestPrepOutputReader.StoredOutput> ReadReportedContextAsync(
        DbContext db, int queueId, Guid attempt, MigrationGuestPrepPlanRevision plan, CancellationToken ct)
    {
        var output = await ReadSingleAsync<NativeWindowsGuestPrepOutputReader.StoredOutput>(
            db, queueId, NativeWindowsGuestPrepOutputReader.LogStep, ct).ConfigureAwait(false);
        var prepared = await ReadSingleAsync<NativeQcow2WindowsNativeCheckpointService.PreparationEvidence>(
            db, queueId, "NativeWindowsPreparation", ct).ConfigureAwait(false);
        var selection = await GuestPrepPlanStore.ReadWindowsSelectionAsync(db,
            await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == queueId, ct), ct);
        if ((selection is null) != (output.Report.SelectedOperations is null) ||
            selection is not null && !string.Equals(
                BareProx.GuestPrep.Contracts.WindowsGuestPrepSelection.Canonical(selection),
                BareProx.GuestPrep.Contracts.WindowsGuestPrepSelection.Canonical(output.Report.SelectedOperations!), StringComparison.Ordinal))
            throw new InvalidDataException("Original GuestPrep report differs from the pinned operation selection.");
        if (output.SchemaVersion != 1 || output.QueueItemId != queueId || output.AttemptToken != attempt ||
            output.SourceVcenterVmId != plan.VcenterVmId || output.SourceBiosUuid != plan.BiosUuid ||
            output.ExitCode != 0 || output.GuestProcessId <= 0 ||
            !NativeWindowsGuestPrepOutputReader.IsSuccessfulInitial(output.Report) ||
            !ValidSourceCaptures(output.Report) ||
            prepared.AttemptId != attempt || prepared.QueueId != queueId || prepared.VmId != plan.TargetVmId ||
            prepared.VcenterVmId != output.SourceVcenterVmId || prepared.BiosUuid != output.SourceBiosUuid ||
            prepared.GuestProcessId != output.GuestProcessId || prepared.QueueSha256 != output.QueueSha256 ||
            prepared.StartedAtUtc != output.ProcessStartedAtUtc || prepared.CompletedAtUtc != output.ProcessCompletedAtUtc ||
            output.ProcessStartedAtUtc == default || output.ProcessCompletedAtUtc < output.ProcessStartedAtUtc ||
            output.ProcessCompletedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
            output.Report.UpdatedUtc < output.ProcessStartedAtUtc.AddMinutes(-2) ||
            output.Report.UpdatedUtc < output.ProcessCompletedAtUtc.AddMinutes(-2) ||
            output.Report.UpdatedUtc > output.ProcessCompletedAtUtc.AddMinutes(2))
            throw new InvalidDataException("GuestPrep output does not belong to the original prepared source/attempt.");
        return output;
    }
    private static async Task<T> ReadSingleAsync<T>(DbContext db, int queueId, string step, CancellationToken ct) where T : class
    {
        var rows = await db.Set<MigrationQueueLog>().AsNoTracking().Where(x => x.ItemId == queueId && x.Step == step)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        if (rows.Length != 1 || string.IsNullOrWhiteSpace(rows[0]))
            throw new InvalidDataException("Original GuestPrep report/preparation receipt is missing or duplicated.");
        try { return JsonSerializer.Deserialize<T>(rows[0]!) ?? throw new InvalidDataException("GuestPrep receipt is empty."); }
        catch (JsonException) { throw new InvalidDataException("GuestPrep receipt is malformed."); }
    }

    /// <summary>Defensive read-only gate immediately before Windows
    /// irreversible shutdown. Revalidate the actual reported operations;
    /// capture/firstboot registration never imply destination completion.</summary>
    internal static async Task RequireVerifiedAsync(
        DbContext db, int queueId, Guid attempt, CancellationToken ct)
    {
        if (db is not MigrationDbContext) return;
        var plan = await RequirePlanAsync(db, queueId, attempt, ct)
            .ConfigureAwait(false);
        if (plan is null) return;
        if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
            x.ItemId == queueId && x.Step == ReportedStep, ct).ConfigureAwait(false))
        {
            var output = await ReadReportedContextAsync(db, queueId, attempt, plan, ct).ConfigureAwait(false);
            var recorded = await ReadSingleAsync<Reported>(db, queueId, ReportedStep, ct).ConfigureAwait(false);
            await RequireReportedOutcomeAsync(db, queueId, attempt, plan, output,
                recorded, Operation, ReportedReason, ct).ConfigureAwait(false);
            if ((plan.Mode == BareProx.GuestPrep.Contracts.WindowsGuestPrepSelection.Mode) != (recorded.SchemaVersion == 3))
                throw new InvalidDataException("GuestPrep receipt version does not match the original selection policy.");
            if (recorded.SchemaVersion == InitialReportVersion || recorded.SchemaVersion == 3 &&
                output.Report.SelectedOperations!.Contains(SoftwareOperation, StringComparer.Ordinal))
            {
                await RequireSoftwareSelectedAsync(db, queueId, plan, ct).ConfigureAwait(false);
                var software = await ReadSingleAsync<Reported>(db, queueId, SoftwareStep, ct).ConfigureAwait(false);
                if (software != recorded)
                    throw new InvalidDataException("Initial GuestPrep operation reports do not belong to the same original run.");
                await RequireReportedOutcomeAsync(db, queueId, attempt, plan, output,
                    software, SoftwareOperation, SoftwareReason, ct).ConfigureAwait(false);
            }
            return;
        }
        var rows = await db.Set<MigrationGuestPrepOperationResult>().AsNoTracking()
            .Where(x => x.QueueItemId == queueId && x.Revision == plan.Revision &&
                x.AttemptToken == attempt && x.Operation == Operation)
            .OrderBy(x => x.QueueItemId).ThenBy(x => x.Revision).ThenBy(x => x.Operation).ThenBy(x => x.AttemptToken).ThenBy(x => x.Sequence).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        var receipts = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == VerifiedStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        // The original read-only VMware Guest Operations process intent must
        // survive independently of its completion and result row. None of
        // these three records is sufficient evidence on its own.
        var intents = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == IntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        if (rows.Length != 1 || rows[0].Sequence != 1 ||
            rows[0].State != GuestPrepExecutionState.Verified.ToString() ||
            rows[0].ReasonCode != Reason ||
            receipts.Length != 1 || string.IsNullOrWhiteSpace(receipts[0]) ||
            intents.Length != 1 || string.IsNullOrWhiteSpace(intents[0]))
            throw new InvalidOperationException(
                "Windows source shutdown requires an independently verified VirtIO SCSI operation result.");
        Completed? completed;
        Intent? originalIntent;
        try
        {
            completed = JsonSerializer.Deserialize<Completed>(receipts[0]!);
            originalIntent = JsonSerializer.Deserialize<Intent>(intents[0]!);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Stored Windows SCSI intent or verification receipt is malformed.");
        }
        if (completed is null || completed.Binding is null ||
            originalIntent is null || completed.Binding != originalIntent ||
            completed.Binding.QueueItemId != queueId ||
            completed.Binding.AttemptToken != attempt ||
            completed.Binding.Revision != plan.Revision ||
            completed.Binding.PlanDigest != plan.PlanDigest ||
            completed.Binding.Operation != Operation ||
            completed.VcenterVmId != plan.VcenterVmId ||
            !string.Equals(completed.SourceBiosUuid, plan.BiosUuid,
                StringComparison.OrdinalIgnoreCase) ||
            completed.GuestProcessId <= 0 || completed.ExitCode != 0 ||
            completed.StartedUtc == default ||
            completed.CompletedUtc < completed.StartedUtc ||
            completed.CompletedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
            rows[0].ObservedUtc != completed.CompletedUtc.UtcDateTime)
            throw new InvalidDataException(
                "Windows SCSI evidence does not match the original guest, plan or observed result.");
    }

    internal static async Task<bool> BeginAsync(DbContext db, int queueId,
        Guid attempt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db is not MigrationDbContext) return false;
        await using var tx = await db.Database.BeginTransactionAsync(ct)
            .ConfigureAwait(false);
        var plan = await RequirePlanAsync(db, queueId, attempt, ct)
            .ConfigureAwait(false);
        if (plan is null) return false; // No D3 plan: no D4 action adoption.
        if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.ItemId == queueId && (x.Step == IntentStep ||
                    x.Step == VerifiedStep), ct).ConfigureAwait(false) ||
            await db.Set<MigrationGuestPrepOperationResult>().AsNoTracking()
                .AnyAsync(x => x.QueueItemId == queueId &&
                    x.Operation == Operation, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "VirtIO SCSI independent verification previously started; automatic replay is forbidden.");
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, Utc = DateTime.UtcNow, Level = "Info",
            Step = IntentStep,
            DataJson = JsonSerializer.Serialize(new Intent(
                queueId, attempt, plan.Revision, plan.PlanDigest, Operation)),
            Message = "Independent read-only VirtIO SCSI verification reserved before guest process launch."
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    internal static async Task CompleteAsync(DbContext db, int queueId,
        Guid attempt,
        NativeQcow2WindowsGuestPrepProcessService.VirtioScsiVerificationReceipt proof,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(proof);
        if (db is not MigrationDbContext)
            throw new InvalidOperationException("Windows independent verification requires migration DB.");
        await using var tx = await db.Database.BeginTransactionAsync(ct)
            .ConfigureAwait(false);
        var plan = await RequirePlanAsync(db, queueId, attempt, ct)
            .ConfigureAwait(false) ?? throw new InvalidOperationException(
                "Original Guest Prep plan disappeared before independent verification.");
        var entries = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queueId && x.Step == IntentStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct)
            .ConfigureAwait(false);
        if (entries.Length != 1 || string.IsNullOrWhiteSpace(entries[0]))
            throw new InvalidOperationException(
                "Original VirtIO SCSI verification intent missing or ambiguous.");
        Intent? intent;
        try { intent = JsonSerializer.Deserialize<Intent>(entries[0]!); }
        catch (JsonException) { throw new InvalidDataException("Invalid SCSI verification intent evidence."); }
        if (intent is null || intent.QueueItemId != queueId ||
            intent.AttemptToken != attempt || intent.Revision != plan.Revision ||
            intent.PlanDigest != plan.PlanDigest || intent.Operation != Operation ||
            proof.GuestProcessId <= 0 || proof.ExitCode != 0 ||
            proof.VcenterVmId != plan.VcenterVmId ||
            !string.Equals(proof.BiosUuid, plan.BiosUuid, StringComparison.OrdinalIgnoreCase) ||
            proof.CompletedUtc < proof.StartedUtc)
            throw new InvalidDataException(
                "VirtIO SCSI verification result is not bound to the exact original guest/plan/process.");
        if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.ItemId == queueId && x.Step == VerifiedStep, ct)
                .ConfigureAwait(false) ||
            await db.Set<MigrationGuestPrepOperationResult>().AsNoTracking()
                .AnyAsync(x => x.QueueItemId == queueId && x.Revision == plan.Revision &&
                    x.Operation == Operation && x.AttemptToken == attempt, ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "Independent VirtIO SCSI completion was already recorded.");
        // Actual evidence: separate read-only GuestPrep verify-scsi process,
        // independently bound to vCenter VM/BIOS UUID and PID exit 0. Do
        // NOT claim that this command installed or changed the driver.
        db.Set<MigrationGuestPrepOperationResult>().Add(new MigrationGuestPrepOperationResult
        {
            QueueItemId = queueId, Revision = plan.Revision,
            Operation = Operation, AttemptToken = attempt, Sequence = 1,
            State = GuestPrepExecutionState.Verified.ToString(),
            ReasonCode = Reason, ObservedUtc = proof.CompletedUtc.UtcDateTime
        });
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queueId, Utc = DateTime.UtcNow, Level = "Info",
            Step = VerifiedStep,
            DataJson = JsonSerializer.Serialize(new Completed(intent,
                proof.VcenterVmId, proof.BiosUuid, proof.GuestProcessId,
                proof.StartedUtc, proof.CompletedUtc, proof.ExitCode)),
            Message = "Independent VirtIO SCSI boot-critical driver binding verified by guest process; destination boot not yet proven."
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }
}

