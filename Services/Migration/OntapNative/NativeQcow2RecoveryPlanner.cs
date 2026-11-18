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
using System.Linq;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Read-only recovery decisions for interrupted native migrations. Never
/// powers on VMware, deletes snapshot layers or silently overwrites QCOW2.
/// Operators may retry using a NEW attempt ID after reviewing these details.
/// </summary>
public static class NativeQcow2RecoveryPlanner
{
    public enum Recommendation
    {
        InspectBeforeRetry,
        RecreateDestinationUsingNewAttempt,
        CompleteDestinationVmConfiguration,
        InspectGuestBoot,
        ReviewCompletedMigration
    }

    public sealed record State(
        int VmId,
        string AttemptId,
        NativeQcow2AttemptJournal.Phase JournalPhase,
        int PublishedDiskCount,
        int ExpectedDiskCount,
        bool ProxmoxConfigurationExists,
        bool ProxmoxVmRunning,
        bool SourceVmwarePoweredOffConfirmed);

    public sealed record Decision(
        Recommendation NextAction,
        bool SafeToAutoRetry,
        bool SafeToAutoPowerOnVmware,
        string Explanation,
        IReadOnlyList<string> RequiredChecks);

    public static Decision Evaluate(State input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.VmId <= 0 || string.IsNullOrWhiteSpace(input.AttemptId) ||
            input.ExpectedDiskCount <= 0 ||
            input.PublishedDiskCount < 0 ||
            input.PublishedDiskCount > input.ExpectedDiskCount)
            throw new ArgumentException("Invalid native migration recovery state.");

        var checks = new List<string> {
            "Confirm VMware source VM identity, power state and snapshot preservation",
            "Confirm Proxmox VMID, disk publication and attempt journal",
            "Do not reuse an existing QCOW2 partial or published filename"
        };
        if (!input.SourceVmwarePoweredOffConfirmed)
            return new Decision(Recommendation.InspectBeforeRetry,
                false, false,
                "VMware source power state is uncertain. No destination writes or automatic failback permitted.",
                checks);

        if (input.ProxmoxVmRunning)
            return new Decision(Recommendation.InspectGuestBoot,
                false, false,
                "Proxmox VM is running; do not start the VMware original or retry storage writes.",
                checks);

        // A terminal failure may have happened at any later stage, including
        // after publication or partial VM configuration. The disk count alone
        // must NEVER make an explicitly failed attempt look recoverable.
        if (input.JournalPhase == NativeQcow2AttemptJournal.Phase.Failed)
            return new Decision(Recommendation.InspectBeforeRetry,
                false, false,
                "The native attempt recorded a failure. Reconcile the ONTAP recovery snapshot, source state, published disks and target configuration before any action.",
                checks);

        if (input.JournalPhase is
            NativeQcow2AttemptJournal.Phase.VmConfigured or
            NativeQcow2AttemptJournal.Phase.GuestVerified or
            NativeQcow2AttemptJournal.Phase.BootConfirmed)
        {
            if (input.ProxmoxConfigurationExists &&
                input.PublishedDiskCount == input.ExpectedDiskCount)
                return new Decision(Recommendation.ReviewCompletedMigration,
                    false, false,
                    input.JournalPhase == NativeQcow2AttemptJournal.Phase.GuestVerified
                        ? "Native guest OS verification was recorded; confirm ongoing guest/application health before closing recovery."
                        : input.JournalPhase == NativeQcow2AttemptJournal.Phase.BootConfirmed
                            ? "Proxmox was confirmed running without selected Windows guest agent; manually verify Windows boot and network."
                            : "The journal records complete VM configuration; verify guest boot and health before declaring migration complete.",
                    checks);

            return new Decision(Recommendation.InspectBeforeRetry,
                false, false,
                "Journal claims configuration completed, but the target configuration or disk inventory is incomplete.",
                checks);
        }

        if (input.JournalPhase == NativeQcow2AttemptJournal.Phase.DisksPublished)
        {
            if (input.PublishedDiskCount == input.ExpectedDiskCount &&
                !input.ProxmoxConfigurationExists)
                return new Decision(Recommendation.CompleteDestinationVmConfiguration,
                    false, false,
                    "Every disk was recorded as published; manual verification is required before configuring a new target VM.",
                    checks);

            return new Decision(Recommendation.InspectBeforeRetry,
                false, false,
                "Disk publication phase disagrees with the VM configuration or expected disk count.",
                checks);
        }

        if (input.JournalPhase == NativeQcow2AttemptJournal.Phase.Converting &&
            input.PublishedDiskCount == 0 &&
            !input.ProxmoxConfigurationExists)
            return new Decision(Recommendation.RecreateDestinationUsingNewAttempt,
                false, false,
                "No disks were recorded as published. Inspect all partials and clone jobs before using a new attempt ID.",
                checks);

        return new Decision(Recommendation.InspectBeforeRetry,
            false, false,
            "Some disks may already exist; manual reconciliation is mandatory before another attempt.",
            checks);
    }
}
