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
using BareProx.Models;

namespace BareProx.Services.Migration;

/// <summary>
/// Per-VM wall-clock execution time: acquisition of the VM's execution slot
/// (not queue insertion/admission) through verified completion. Includes
/// staging, pauses/waits between stages, conversion and first-boot checks.
/// Uses persisted journal entries, so deleted queue rows remain reportable.
/// Snapshot cleanup, deferred removal and other post-Done maintenance must
/// never extend a successfully completed migration's duration.
/// </summary>
public static class MigrationExecutionTime
{
    private const string StartStage = "Execution started: staging";
    private const string EndStage = "Execution finished: staging";
    private const string StartCutover = "Execution started: cutover";
    private const string EndCutover = "Execution finished: cutover";
    private const string NativeStart = "Migration slot acquired; starting preparation.";

    public static bool IsTimingEvent(MigrationQueueLog log) =>
        log.Step == "Timing" && (log.Message == StartStage || log.Message == EndStage ||
        log.Message == StartCutover || log.Message == EndCutover);

    public static (DateTime StartUtc, DateTime EndUtc, TimeSpan Duration) Measure(
        IEnumerable<MigrationQueueLog> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var logs = events.OrderBy(x => x.Utc).ThenBy(x => x.Id).ToList();
        if (logs.Count == 0) return (default, default, TimeSpan.Zero);

        // A queue may be admitted many minutes before receiving its per-VM
        // execution permit. Neither CreatedAtUtc nor "Waiting for a slot"
        // represents actual migration work.
        var start = logs.FirstOrDefault(IsExecutionStart) ??
                    logs.FirstOrDefault(IsHistoricalWorkStart) ??
                    logs.FirstOrDefault(x => !IsMaintenanceOrWaiting(x)) ??
                    logs[0];

        // An exact terminal success takes precedence over every subsequent
        // diagnostic/snapshot-cleanup/removal record. Windows native records
        // Finished, manual records Processing done, and legacy automation
        // records Done/VerifyGuest. Linux native emits Finished in new builds
        // and previously recorded its verified cutover immediately before Done.
        var completed = logs.LastOrDefault(x => x.Utc >= start.Utc && IsFinished(x)) ??
                        logs.LastOrDefault(x => x.Utc >= start.Utc && IsVerifiedCompletion(x));

        // For legacy/incomplete histories with no completion receipt, avoid
        // counting known post-migration maintenance in the report. A failed
        // attempt is not silently presented as successful.
        var end = completed ??
                  logs.LastOrDefault(x => x.Utc >= start.Utc && !IsMaintenanceOrWaiting(x)) ??
                  start;
        var elapsed = end.Utc >= start.Utc ? end.Utc - start.Utc : TimeSpan.Zero;
        return (start.Utc, end.Utc, elapsed);
    }

    /// <summary>
    /// The date a migration reached a recorded terminal status, not the start
    /// of work, a stop request, or later cleanup. Active/queued VMs have no
    /// terminal date. Legacy terminal records without a receipt use their
    /// last identifiable non-maintenance work event.
    /// </summary>
    public static DateTime? TerminalDateUtc(
        IEnumerable<MigrationQueueLog> events, string? queueStatus)
    {
        ArgumentNullException.ThrowIfNull(events);
        var logs = events.OrderBy(x => x.Utc).ThenBy(x => x.Id).ToList();
        if (logs.Count == 0) return null;

        var terminal = IsTerminalStatus(queueStatus);
        // An old Failed/Done receipt is not the current date when this same
        // queue item was requeued and is presently active.
        if (!string.IsNullOrWhiteSpace(queueStatus) && !terminal &&
            !string.Equals(queueStatus, "Archived", StringComparison.OrdinalIgnoreCase))
            return null;

        var receipt = logs.LastOrDefault(IsTerminalReceipt);
        if (receipt is not null) return receipt.Utc;

        if (!terminal && !string.Equals(queueStatus, "Archived", StringComparison.OrdinalIgnoreCase))
            return null;

        return logs.LastOrDefault(x => !IsReportMaintenance(x) && x.Step != "Timing")?.Utc;
    }

    private static bool IsTerminalStatus(string? status) =>
        status is "Done" or "Completed" or "Failed" or "Canceled" or
            "Cancelled" or "AutomationCanceled" or "AutomationCancelled" or
            "Stopped" or "Interrupted" ||
        (status?.EndsWith("Failed", StringComparison.OrdinalIgnoreCase) == true);

    private static bool IsReportMaintenance(MigrationQueueLog log)
    {
        var step = log.Step ?? "";
        return IsMaintenanceOrWaiting(log) ||
            step is "OperatorDistributedStopRequested" or "OperatorNativeAttemptStopRequested" or
                "NativeMixedManualRecoveryRetained" or "StoppedJobsAutomaticallyReleased" ||
            step.StartsWith("MigrationRevert", StringComparison.Ordinal) ||
            step.StartsWith("RetainedVmdkSource", StringComparison.Ordinal);
    }

    private static bool IsTerminalReceipt(MigrationQueueLog log)
    {
        var step = log.Step ?? "";
        var message = log.Message ?? "";
        return (step == "Finished" && message.StartsWith("Migration ", StringComparison.OrdinalIgnoreCase)) ||
            (step == "Done" && message.StartsWith("Migration completed successfully", StringComparison.Ordinal)) ||
            (step == "Item" && (message.StartsWith("Processing done (", StringComparison.Ordinal) ||
                               message.StartsWith("Processing failed (", StringComparison.Ordinal) ||
                               message.StartsWith("Interrupted (", StringComparison.Ordinal))) ||
            step is "NativeFailure" or "OperatorPendingCancel" or
                "NativeMixedManualWorkerDone" or "NativeMixedManualWorkerFailed" or
                "NativeMixedManualWorkerCanceled" ||
            ((step == "Automation" || step == "Snapshot/Stage") &&
                log.Level == "Error" && message.StartsWith("Stopped during ", StringComparison.Ordinal)) ||
            (step == "NativeReadiness" && log.Level == "Error");
    }

    private static bool IsExecutionStart(MigrationQueueLog log) =>
        (log.Step == "MigrationSlot" && log.Message == NativeStart) ||
        (log.Step == "Timing" && (log.Message == StartStage ||
                                  log.Message == StartCutover)) ||
        (log.Step == "Item" &&
            (log.Message ?? "").StartsWith("Processing start (", StringComparison.Ordinal));

    private static bool IsHistoricalWorkStart(MigrationQueueLog log) =>
        (log.Step == "Snapshot" || log.Step == "Stage" || log.Step == "Automation") &&
        !IsMaintenanceOrWaiting(log);

    private static bool IsFinished(MigrationQueueLog log) =>
        (log.Step == "Finished" &&
            log.Message == "Migration completed successfully.") ||
        (log.Step == "Item" && (log.Message ?? "")
            .StartsWith("Processing done (", StringComparison.Ordinal)) ||
        (log.Step == "Done" &&
            (log.Message ?? "").StartsWith("Migration completed successfully",
                StringComparison.Ordinal)) ||
        (log.Step == "VerifyGuest" &&
            (log.Message ?? "").StartsWith("Verified: Windows is running;",
                StringComparison.Ordinal));

    private static bool IsVerifiedCompletion(MigrationQueueLog log) =>
        (log.Step == "Verified" &&
            (log.Message ?? "").StartsWith("Migration verified:",
                StringComparison.Ordinal)) ||
        (log.Step == "NativeLinuxHandoff" &&
            (log.Message ?? "").StartsWith("Linux native cutover verified;",
                StringComparison.Ordinal));

    private static bool IsMaintenanceOrWaiting(MigrationQueueLog log)
    {
        var step = log.Step ?? "";
        var message = log.Message ?? "";
        return step.StartsWith("OntapSnapshotCleanup", StringComparison.Ordinal) ||
            step.StartsWith("OperatorQueueRemove", StringComparison.Ordinal) ||
            step is "Queue removal" or "OperatorQueueHidden" or
                "NativeParallelAdmission" or "NativeParallelPlan" or
                "NativeParallelOwnershipRetired" ||
            (step == "MigrationSlot" && message == "Waiting for a slot to start") ||
            message.StartsWith("Automated migration queued; waiting",
                StringComparison.Ordinal) ||
            message.StartsWith("Already staged; pending", StringComparison.Ordinal);
    }
}
