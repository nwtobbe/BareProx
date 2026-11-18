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
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;

namespace BareProx.Services.Migration.Planning;

/// <summary>
/// Dormant append-only journal for an exact native VM-to-batch handback.
/// Not registered with the dispatcher or called by the running worker.
/// Records DATABASE evidence only; it cannot certify ONTAP/VMware/Proxmox
/// state, permit replay, retire a cutover slot or release other leases.
/// </summary>
public sealed class NativeCutoverBatchHandbackJournal
{
    public const string ReceiptStep = "NativeBatchHandbackWitness";

    public sealed record Receipt(
        int QueueItemId,
        Guid AttemptToken,
        Guid BatchRunLeaseToken,
        string BatchOwner,
        string WorkerOwner,
        int TargetVmId,
        int ClusterId,
        DateTime RecordedUtc);

    private readonly IDbContextFactory<MigrationDbContext> _factory;

    public NativeCutoverBatchHandbackJournal(
        IDbContextFactory<MigrationDbContext> factory)
        => _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>
    /// Persist a non-authorizing witness under the exact retained owners.
    /// An absent/duplicate witness or an earlier cancellation prevents
    /// recording. Even a successful insert does NOT permit slot retirement.
    /// Caller must have independently awaited the worker before invocation;
    /// the journal does not represent process-liveness verification.
    /// </summary>
    public async Task<Receipt> RecordAsync(
        int queueItemId, Guid attemptToken, Guid batchToken,
        string batchOwner, string workerOwner, CancellationToken ct)
    {
        if (queueItemId <= 0 || attemptToken == Guid.Empty ||
            batchToken == Guid.Empty ||
            string.IsNullOrWhiteSpace(batchOwner) ||
            string.IsNullOrWhiteSpace(workerOwner) ||
            batchOwner.Length > 128 || workerOwner.Length > 128 ||
            batchOwner.Any(char.IsControl) || workerOwner.Any(char.IsControl) ||
            !workerOwner.EndsWith(":" + attemptToken.ToString("N"),
                StringComparison.Ordinal))
            throw new InvalidDataException(
                "Native handback witness requires exact queue, attempt, batch and worker identities.");

        await using var db = await _factory.CreateDbContextAsync(ct)
            .ConfigureAwait(false);
        if (!db.Database.IsSqlite())
            throw new InvalidOperationException(
                "Native handback witness requires the dedicated migration SQLite database.");

        await using var tx = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, ct).ConfigureAwait(false);

        // Unrelated slots cannot be silently ignored while an original
        // singleton run owns native work. No automatic transaction retries
        // after SQLite BUSY/CONSTRAINT: uncertain state requires inspection.
        var slots = await db.MigrationNativeCutoverLeases.AsNoTracking()
            .OrderBy(x => x.QueueItemId).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (slots.Count != 1)
            throw new InvalidOperationException(
                "Handback evidence requires one and only one retained cutover slot.");

        var slot = slots[0];
        if (slot.QueueItemId != queueItemId ||
            slot.AttemptToken != attemptToken ||
            slot.BatchRunLeaseToken != batchToken ||
            slot.Owner != workerOwner ||
            slot.TargetVmId < 100 || slot.ClusterId <= 0)
            throw new InvalidOperationException(
                "Handback cutover slot does not match the exact original VM ownership.");

        var queue = await db.MigrationQueueItems.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queueItemId, ct)
            .ConfigureAwait(false);
        if (queue is null || queue.Status != "Done" ||
            !queue.NativeQcow2SelectedAtQueue ||
            queue.NativeQcow2Override == false ||
            queue.OutputDiskModeAtQueue is not (null or 2) ||
            queue.VmId != slot.TargetVmId ||
            queue.ClusterIdAtQueue != slot.ClusterId ||
            queue.MigrationSelectionIdAtQueue is null ||
            string.IsNullOrWhiteSpace(queue.VmxPath) ||
            string.IsNullOrWhiteSpace(queue.Uuid))
            throw new InvalidOperationException(
                "Handback requires the exact completed native queue with immutable source and target.");

        var attempt = await db.MigrationNativeAttemptLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueItemId, ct)
            .ConfigureAwait(false);
        if (attempt is null || attempt.Token != attemptToken ||
            attempt.Owner != batchOwner || attempt.State != "Running" ||
            attempt.TargetVmId != slot.TargetVmId ||
            attempt.SourceVmxPath != queue.VmxPath ||
            attempt.SourceBiosUuid !=
                NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid))
            throw new InvalidOperationException(
                "Handback attempt does not match the original VMware source and batch owner.");

        var worker = await db.MigrationNativeExecutionLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queueItemId, ct)
            .ConfigureAwait(false);
        if (worker is null || worker.AttemptToken != attemptToken ||
            worker.RunLeaseToken != batchToken ||
            worker.WorkerOwner != workerOwner ||
            worker.Mode is not ("NativeWindows" or "NativeLinux"))
            throw new InvalidOperationException(
                "Handback execution lease does not match the exact original OS worker.");

        if (!await db.MigrationRunLeases.AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.Token == batchToken &&
                x.Mode == "NativeBatch" && x.Owner == batchOwner, ct)
            .ConfigureAwait(false))
            throw new InvalidOperationException(
                "The original NativeBatch owner was not restored.");

        var logs = await db.MigrationQueueLogs.AsNoTracking()
            .Where(x => x.ItemId == queueItemId)
            .Select(x => new { x.Step, x.Level, x.Utc, x.DataJson })
            .ToListAsync(ct).ConfigureAwait(false);

        // Queue IDs may have older receipts from prior attempts. A new
        // attempt must never reuse those historical proofs. Each receipt
        // considered below must be from this exact reserved attempt's
        // lifetime, not merely carry a familiar step name.
        if (logs.Any(x => IsCurrentAttemptProofStep(x.Step) &&
                (x.Utc < attempt.AcquiredUtc || x.Utc > DateTime.UtcNow)))
            throw new InvalidOperationException(
                "A native route, guest or disk receipt predates the exact reserved VM attempt or has a future timestamp.");

        if (logs.Any(x => x.Step == ReceiptStep))
            throw new InvalidOperationException(
                "Handback witness already exists. Duplicate or replayed writes are forbidden.");

        if (logs.Any(x => x.Step is "NativeFailure" or
                "OperatorPendingCancel" or "OntapSnapshotCleanupBlocked" or
                MigrationDistributedStopWatcher.NativeAttemptRequestStep))
            throw new InvalidOperationException(
                "An earlier native failure, cancellation, stop or cleanup block prevents handback witnessing.");

        var batchStop = MigrationDistributedStopWatcher.LeaseTag(batchToken);
        if (await db.MigrationQueueLogs.AsNoTracking().AnyAsync(x =>
                x.Step == MigrationDistributedStopWatcher.RequestStep &&
                x.DataJson == batchStop, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                "An exact durable batch stop request prevents handback witnessing.");

        var routes = logs.Where(x =>
            x.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep &&
            x.Level == "Info" && !string.IsNullOrWhiteSpace(x.DataJson)).ToArray();
        if (routes.Length != 1 ||
            logs.Count(x =>
                x.Step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep) != 1)
            throw new InvalidOperationException(
                "One immutable successful native route receipt is required.");

        NativeQcow2ExclusiveQueueReservationService.Reservation? route;
        try
        {
            route = JsonSerializer.Deserialize<
                NativeQcow2ExclusiveQueueReservationService.Reservation>(
                    routes[0].DataJson!);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The native route receipt is malformed.", ex);
        }
        var expectedRoute = worker.Mode == "NativeWindows"
            ? NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeWindows
            : NativeQcow2RouteSelectionPolicy.PlannedRoute.NativeLinux;
        if (route is null || route.QueueId != queueItemId ||
            route.AttemptId != attemptToken || route.Route != expectedRoute)
            throw new InvalidOperationException(
                "The original route receipt does not match the OS worker and attempt.");

        // These were created by distinct existing boot, network, and guest
        // verifiers. They remain database reports, not live infrastructure
        // or end-to-end terminal certificates.
        var bootStep = worker.Mode == "NativeWindows"
            ? "Windows first boot" : "Linux first boot";
        foreach (var step in new[] { "Destination boot", bootStep, "Guest network" })
        {
            var matches = logs.Where(x => x.Step == step).ToArray();
            if (matches.Length != 1 || matches[0].Level != "Info" ||
                string.IsNullOrWhiteSpace(matches[0].DataJson) ||
                matches[0].Utc < attempt.AcquiredUtc)
                throw new InvalidOperationException(
                    "An exact current-attempt destination/guest verification receipt is missing: " + step);
            // The existing verifiers write VMID-specific JSON. Validate the
            // payload itself, not only the SQL ItemId/Step: a copied or stale
            // verification receipt is not evidence for this destination.
            RequireExactSavedGuestProof(step, matches[0].DataJson!,
                slot.TargetVmId, attempt.AcquiredUtc);
        }
        var unexpectedBootStep = worker.Mode == "NativeWindows"
            ? "Linux first boot" : "Windows first boot";
        if (logs.Any(x => x.Step == unexpectedBootStep))
            throw new InvalidOperationException(
                "Conflicting guest-OS first-boot receipts prevent exact native handback.");

        var pending = logs.Where(x =>
            x.Step == NativeOntapSnapshotCleanupWorker.PendingStep).ToArray();
        var ready = logs.Where(x =>
            x.Step == NativeOntapSnapshotCleanupWorker.Qcow2ReadyStep).ToArray();
        var snapshotJournal = logs.Where(x =>
            x.Step == "NativeQcow2CleanupCheckpoint").ToArray();
        if (pending.Length != 1 || ready.Length != 1 ||
            snapshotJournal.Length != 2 ||
            pending[0].Level != "Info" || ready[0].Level != "Info" ||
            string.IsNullOrWhiteSpace(pending[0].DataJson) ||
            pending[0].DataJson != ready[0].DataJson)
            throw new InvalidOperationException(
                "Unique matching native snapshot pending and guest-ready cleanup receipts are required.");

        // Deserialize both full checkpoints; never infer a phase from a
        // substring (or an unrelated nested JSON field). The first snapshot
        // must be VmConfigured and the second must be GuestVerified. The
        // canonical journal attempt, disk count and recovery snapshot must
        // agree with the same saved pending/ready receipt.
        NativeQcow2AttemptJournal.Snapshot? configuredSnapshot = null;
        NativeQcow2AttemptJournal.Snapshot? guestVerifiedSnapshot = null;
        foreach (var saved in snapshotJournal)
        {
            if (saved.Level != "Info" ||
                string.IsNullOrWhiteSpace(saved.DataJson))
                throw new InvalidDataException(
                    "A native all-disk checkpoint is missing its successful JSON receipt.");
            NativeQcow2AttemptJournal.Snapshot? checkpoint;
            try
            {
                checkpoint = JsonSerializer.Deserialize<
                    NativeQcow2AttemptJournal.Snapshot>(saved.DataJson!);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    "A native all-disk checkpoint is malformed.", ex);
            }
            if (checkpoint is null ||
                checkpoint.AttemptId != attemptToken.ToString("N") ||
                checkpoint.VmId != slot.TargetVmId ||
                checkpoint.Failure is not null ||
                checkpoint.ExpectedDiskCount is not (>= 1 and <= 256) ||
                checkpoint.PublishedDisks is null ||
                checkpoint.PublishedDisks.Count != checkpoint.ExpectedDiskCount ||
                checkpoint.RecoverySnapshot is null ||
                checkpoint.RecoverySnapshot.Name !=
                    $"bareprox-cutover-{slot.TargetVmId}-{attemptToken:N}" ||
                checkpoint.RecoverySnapshot.SnapshotUuid == Guid.Empty ||
                checkpoint.RecoverySnapshot.VolumeUuid == Guid.Empty)
                throw new InvalidOperationException(
                    "A native checkpoint does not match the exact VM, attempt, recovery snapshot and complete disk count.");

            if (checkpoint.Status == NativeQcow2AttemptJournal.Phase.VmConfigured)
            {
                if (configuredSnapshot is not null)
                    throw new InvalidOperationException(
                        "Duplicate VmConfigured checkpoints cannot prove handback.");
                configuredSnapshot = checkpoint;
            }
            else if (checkpoint.Status == NativeQcow2AttemptJournal.Phase.GuestVerified)
            {
                if (guestVerifiedSnapshot is not null)
                    throw new InvalidOperationException(
                        "Duplicate GuestVerified checkpoints cannot prove handback.");
                guestVerifiedSnapshot = checkpoint;
            }
            else
                throw new InvalidOperationException(
                    "An unexpected native disk checkpoint phase cannot prove handback.");

            // The writer publishes disks in contiguous index order. A saved
            // checkpoint with a repeated/missing index, unmeasured image or
            // unpinned VMware descriptor is not trustworthy handback evidence.
            for (var index = 0; index < checkpoint.PublishedDisks.Count; index++)
            {
                var disk = checkpoint.PublishedDisks[index];
                if (disk is null || disk.Index != index ||
                    disk.Filename != $"vm-{slot.TargetVmId}-disk-{index}.qcow2" ||
                    disk.PublishedFileBytes is not > 0 ||
                    disk.VirtualBytes is not > 0 ||
                    string.IsNullOrWhiteSpace(disk.PublishedSftpPath) ||
                    string.IsNullOrWhiteSpace(disk.ActiveVmdkDescriptor) ||
                    disk.SourceMetadataSha256 is not { Length: 64 } ||
                    disk.SourceMetadataSha256.Any(x => !Uri.IsHexDigit(x)))
                    throw new InvalidOperationException(
                        "The saved native checkpoint contains an incomplete or misidentified published disk.");
            }

            // Compare the serialized recovery receipt to the independently
            // journaled cutover snapshot identity, including volume and UUID.
            NativeOntapCutoverSnapshotService.SnapshotReceipt? receiptSnapshot;
            try
            {
                receiptSnapshot = JsonSerializer.Deserialize<
                    NativeOntapCutoverSnapshotService.SnapshotReceipt>(
                        pending[0].DataJson!);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    "The native cutover snapshot receipt is malformed.", ex);
            }
            if (receiptSnapshot is null ||
                checkpoint.RecoverySnapshot.SnapshotUuid != receiptSnapshot.SnapshotUuid ||
                checkpoint.RecoverySnapshot.VolumeUuid != receiptSnapshot.VolumeUuid ||
                checkpoint.RecoverySnapshot.Name != receiptSnapshot.Name)
                throw new InvalidOperationException(
                    "Native checkpoint and cleanup snapshot receipt identities disagree.");
        }
        if (configuredSnapshot is null || guestVerifiedSnapshot is null ||
            configuredSnapshot.ExpectedDiskCount != guestVerifiedSnapshot.ExpectedDiskCount ||
            !configuredSnapshot.PublishedDisks.SequenceEqual(
                guestVerifiedSnapshot.PublishedDisks))
            throw new InvalidOperationException(
                "VmConfigured and GuestVerified checkpoints must retain the exact same complete disk identities and measurements.");

        var receipt = new Receipt(queueItemId, attemptToken, batchToken,
            batchOwner, workerOwner, slot.TargetVmId, slot.ClusterId, DateTime.UtcNow);
        db.MigrationQueueLogs.Add(new MigrationQueueLog
        {
            ItemId = queueItemId,
            ServerName = queue.Name,
            Utc = receipt.RecordedUtc,
            Level = "Info",
            Step = ReceiptStep,
            Message = "Exact database-only native batch owner handback recorded; external audit and cutover-slot retirement remain required.",
            DataJson = JsonSerializer.Serialize(receipt)
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return receipt;
    }

    // Intentionally restrict the time window only for phase/guest receipts,
    // not historical stop and failure evidence: those stay blockers even
    // when written before the current attempt.
    private static bool IsCurrentAttemptProofStep(string step) =>
        step == NativeQcow2ExclusiveQueueReservationService.ReceiptStep ||
        step == "Destination boot" ||
        step == "Windows first boot" ||
        step == "Linux first boot" ||
        step == "Guest network" ||
        step == NativeOntapSnapshotCleanupWorker.PendingStep ||
        step == NativeOntapSnapshotCleanupWorker.Qcow2ReadyStep ||
        step == "NativeQcow2CleanupCheckpoint";

    private static void RequireExactSavedGuestProof(
        string step, string payload, int expectedVmId, DateTime attemptStartedUtc)
    {
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(payload);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                "The saved native guest verification JSON is malformed: " + step, ex);
        }

        using (json)
        {
            var body = json.RootElement;
            if (body.ValueKind != JsonValueKind.Object ||
                !body.TryGetProperty("VmId", out var vm) ||
                !vm.TryGetInt32(out var vmid) || vmid != expectedVmId)
                throw new InvalidDataException(
                    "Native guest verification receipt has the wrong VMID: " + step);

            static string RequireText(JsonElement root, string property)
            {
                if (!root.TryGetProperty(property, out var value) ||
                    value.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(value.GetString()))
                    throw new InvalidDataException(
                        "Native guest proof lacks required field " + property + ".");
                return value.GetString()!;
            }

            switch (step)
            {
                case "Destination boot":
                    if (!string.Equals(RequireText(body, "VmState"), "running",
                            StringComparison.OrdinalIgnoreCase) ||
                        !body.TryGetProperty("VerifiedAtUtc", out var timestamp) ||
                        !timestamp.TryGetDateTime(out var verified) ||
                        verified < attemptStartedUtc ||
                        !body.TryGetProperty("StartMilliseconds", out var start) ||
                        !start.TryGetDouble(out var startMs) ||
                        startMs < 0 || !double.IsFinite(startMs) ||
                        !body.TryGetProperty("AgentReadyMilliseconds", out var agent) ||
                        !agent.TryGetDouble(out var agentMs) ||
                        agentMs < 0 || !double.IsFinite(agentMs))
                        throw new InvalidDataException(
                            "Destination boot proof does not verify running QEMU-GA for this attempt.");
                    break;

                case "Windows first boot":
                    if (RequireText(body, "StatusMarker") !=
                            "BAREPROX_OK:firstboot-complete;windows-running;qemu-ga-running;task-removed" ||
                        RequireText(body, "WindowsBuildNumber") is not
                            ("14393" or "17763" or "20348" or "26100"))
                        throw new InvalidDataException(
                            "Windows first-boot proof is not the supported completed guest attestation.");
                    break;

                case "Linux first boot":
                    RequireText(body, "OsId");
                    RequireText(body, "OsVersionId");
                    RequireText(body, "OsName");
                    RequireText(body, "KernelRelease");
                    if (!body.TryGetProperty("GuestFileSystemCount", out var mounts) ||
                        !mounts.TryGetInt32(out var count) || count <= 0)
                        throw new InvalidDataException(
                            "Linux first-boot receipt has no verified guest filesystems.");
                    break;

                case "Guest network":
                    if (RequireText(body, "Verification") != "QemuGuestAgentNetwork" ||
                        !body.TryGetProperty("FoundMacAddresses", out var macs) ||
                        macs.ValueKind != JsonValueKind.Array ||
                        macs.GetArrayLength() == 0 ||
                        !body.TryGetProperty("FoundIpAddresses", out var ips) ||
                        ips.ValueKind != JsonValueKind.Array ||
                        ips.GetArrayLength() == 0)
                        throw new InvalidDataException(
                            "Native guest network proof has no verified NIC or IP evidence.");
                    foreach (var mac in macs.EnumerateArray())
                        if (mac.ValueKind != JsonValueKind.String ||
                            string.IsNullOrWhiteSpace(mac.GetString()))
                            throw new InvalidDataException(
                                "Native guest network receipt contains an invalid MAC identity.");
                    foreach (var ip in ips.EnumerateArray())
                        if (ip.ValueKind != JsonValueKind.String ||
                            string.IsNullOrWhiteSpace(ip.GetString()))
                            throw new InvalidDataException(
                                "Native guest network receipt contains an invalid IP address.");
                    break;

                default:
                    throw new InvalidDataException(
                        "Unsupported native guest proof type: " + step);
            }
        }
    }
}
