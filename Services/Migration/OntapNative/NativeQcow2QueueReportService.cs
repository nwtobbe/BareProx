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
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Persists native conversion outcomes in BareProx's existing migration logs.
/// Never overwrites an existing queue item status or deletes history.
/// </summary>
public sealed class NativeQcow2QueueReportService
{
    internal async Task<bool> ShouldVerifyGuestNetworkAsync(int queueId, CancellationToken ct)
    {
        var queued = await _db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == queueId, ct);
        var selection = await GuestPrepPlanStore.ReadWindowsSelectionAsync(_db, queued, ct);
        return selection is null || selection.Contains(nameof(GuestPrepOperation.PreserveIpAddresses), StringComparer.Ordinal);
    }
    internal async Task<bool> ShouldRequireGuestAgentAsync(int queueId, CancellationToken ct)
    {
        var queued = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var selected = await GuestPrepPlanStore.ReadWindowsSelectionAsync(_db, queued, ct)
            .ConfigureAwait(false);
        // Historical/bundled migrations still require QGA.
        return selected is null || selected.Contains(
            nameof(GuestPrepOperation.InstallGuestAgentAndDrivers), StringComparer.Ordinal);
    }

    private readonly DbContext _db;
    private readonly ApplicationDbContext _infrastructure;
    private readonly ILogger<NativeQcow2QueueReportService> _logger;

    public NativeQcow2QueueReportService(MigrationStoreDbContext store,
        ApplicationDbContext infrastructure,
        ILogger<NativeQcow2QueueReportService> logger)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _infrastructure = infrastructure ?? throw new ArgumentNullException(nameof(infrastructure));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal async Task RecordDestinationStartContextAsync(MigrationQueueItem original,
        Guid attempt, string verifiedNode, string configuration, CancellationToken ct)
    {
        if (original.VmId is not >= 100 || attempt == Guid.Empty ||
            string.IsNullOrWhiteSpace(verifiedNode) || string.IsNullOrWhiteSpace(configuration) ||
            System.Text.Encoding.UTF8.GetByteCount(configuration) > 1024 * 1024)
            throw new InvalidDataException("Destination start context is missing or oversized.");
        // Retain exact boot inputs BEFORE qm start. This is diagnostic evidence,
        // never permission to restart a VM or replace the existing preboot guards.
        await using var tx = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var queued = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == original.Id, ct);
        string queueSha256 = NativeVmdkQueueReceipt.Fingerprint(queued);
        if (queueSha256 != NativeVmdkQueueReceipt.Fingerprint(original))
            throw new InvalidOperationException("Destination start inputs changed from the original queued VM.");
        MigrationGuestPrepPlanRevision? plan = null;
        string[]? selectedOperations = null;
        if (_db is MigrationDbContext migration)
        {
            plan = await GuestPrepPlanStore.ReadHeadAsync(migration, queued.Id, ct);
            if (plan is not null)
            {
                await GuestPrepPlanStore.RequirePinnedAttemptAsync(_db, queued, attempt, ct);
                selectedOperations = await _db.Set<MigrationGuestPrepPlanOperation>().AsNoTracking()
                    .Where(x => x.QueueItemId == queued.Id && x.Revision == plan.Revision && x.Selected)
                    .OrderBy(x => x.Operation).Select(x => x.Operation).ToArrayAsync(ct);
            }
        }
        var configurationSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(configuration)));
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queued.Id, ServerName = queued.Name, Utc = DateTime.UtcNow,
            Step = "DestinationPreBootContext", Level = "Info",
            Message = $"Saved exact Proxmox configuration and preparation selection before first start of VMID {queued.VmId} on {verifiedNode}.",
            DataJson = JsonSerializer.Serialize(new
            {
                SchemaVersion = 1, QueueId = queued.Id, Vmid = queued.VmId.Value,
                AttemptId = attempt, ProxmoxNode = verifiedNode, QueueSha256 = queueSha256,
                ConfigurationSha256 = configurationSha256, Configuration = configuration,
                PreparationPlanRevision = plan?.Revision, PreparationPlanDigest = plan?.PlanDigest,
                SelectedOperations = selectedOperations, CapturedUtc = DateTime.UtcNow
            })
        });
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task RecordCompletedDisksAsync(int queueItemId,
        IReadOnlyList<NativeQcow2AutomatedImportCoordinator.DiskResult> disks,
        CancellationToken ct)
    {
        if (queueItemId <= 0 || disks is null || disks.Count == 0)
            throw new ArgumentException("Valid queue item and completed disk records are required.");

        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        long cloned = 0, fallback = 0;
        int jobs = 0;
        foreach (var disk in disks)
        {
            cloned = checked(cloned + disk.OntapClonedBytes);
            fallback = checked(fallback + disk.SftpFallbackBytes);
            jobs = checked(jobs + disk.OntapCloneJobs);
        }
        var payload = new
        {
            Method = "OntapNativeQcow2",
            Disks = disks.Select((disk, index) => new
            {
                Index = index,
                File = disk.PublishedFilename,
                disk.VirtualBytes,
                disk.DestinationFileBytes,
                disk.OntapClonedBytes,
                disk.SftpFallbackBytes,
                disk.OntapCloneJobs,
                disk.SourceMetadataSha256,
                disk.OperationalProof,
                IntegrityAcceptanceMode = disk.AcceptanceMode.ToString(),
                OntapCloneSource = disk.AcceptanceMode ==
                    NativeQcow2IntegrityAcceptanceMode.RequireFullyNativeCloneOperationalProof
                    ? "RetainedFinalCutoverSnapshot"
                    : "VerifiedPoweredOffActiveVolume",
                DurationMilliseconds = disk.ConversionElapsed.TotalMilliseconds
            }).ToArray(),
            TotalOntapClonedBytes = cloned,
            TotalFallbackBytes = fallback,
            TotalOntapCloneJobs = jobs,
            ReportedAtUtc = DateTime.UtcNow
        };
        var message = $"QCOW2 disk conversion: {disks.Count} disk(s), " +
            $"{cloned} ONTAP-cloned bytes, {fallback} fallback bytes, {jobs} clone jobs.";
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id,
            ServerName = item.Name,
            Utc = DateTime.UtcNow,
            Level = "Info",
            Step = "QCOW2 conversion",
            Message = message,
            DataJson = JsonSerializer.Serialize(payload)
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        _logger.LogInformation("{Message} (item {ItemId})", message, item.Id);
    }

    /// <summary>
    /// Only QEMU guest-agent reachability is proven here; this is not an
    /// operating-system, network or application-health success receipt.
    /// </summary>
    /// <summary>Persist operator-visible progress without changing one-way queue ownership.</summary>
    public Task RecordProgressAsync(int queueItemId, string step, string message,
        CancellationToken ct) => RecordProgressAsync(queueItemId, step, message, ct, warning: false);

    internal async Task RecordProgressAsync(int queueItemId, string step, string message,
        CancellationToken ct, bool warning)
    {
        if (queueItemId <= 0 || string.IsNullOrWhiteSpace(step) ||
            string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("Valid migration progress details are required.");
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id,
            ServerName = item.Name,
            Utc = DateTime.UtcNow,
            Level = warning ? "Warning" : "Info",
            Step = step,
            Message = message
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        // Keep disk/guest polling below Debug. The message is authored by the
        // caller; never copy arbitrary journal messages or serialized proofs.
        if (step == "QCOW2 conversion" && message.Contains(": ONTAP cloned ", StringComparison.Ordinal))
            _logger.LogTrace("Migration queue {QueueId}, VMID {Vmid}: {DiskProgress}", item.Id, item.VmId, message);
        else if (step is ("QCOW2 conversion" or NativeRawQueueReceipt.DiskStartedStep))
            _logger.LogDebug("Migration queue {QueueId}, VMID {Vmid}: {DiskProgress}", item.Id, item.VmId, message);
        else
            _logger.Log(warning || step == "Verification timeout" ? LogLevel.Warning :
                    step is "Destination booting" or "Destination agent verified" or "Destination running"
                        ? LogLevel.Information : LogLevel.Debug,
                "Migration queue {QueueId}, VMID {Vmid}: {Stage}", item.Id, item.VmId, step);
    }

    // Each converter keeps the row ID created for this disk in its own execution.
    internal async Task<int?> RecordCloneProgressAsync(MigrationQueueItem item, string step,
        int disk, int diskCount, long cloned, long expected, int? jobs, int? rowId,
        CancellationToken ct)
    {
        const double gib = 1024d * 1024d * 1024d;
        var percent = expected == 0 ? 100d : 100d * cloned / expected;
        var message = $"Disk {disk}/{diskCount}: ONTAP cloned {cloned / gib:0.##} of " +
            $"{expected / gib:0.##} GiB ({percent:0.#}%)" +
            (jobs.HasValue ? $", completed clone jobs {jobs.Value}." : ".");
        var utc = DateTime.UtcNow;
        var logs = _db.Set<MigrationQueueLog>();
        try
        {
            if (rowId is int id)
            {
                await logs.Where(x => x.Id == id && x.ItemId == item.Id &&
                        x.Step == step && x.Level == "Info" && x.DataJson == null)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Utc, utc)
                        .SetProperty(x => x.Message, message), ct).ConfigureAwait(false);
                return id;
            }

            var row = new MigrationQueueLog
            {
                ItemId = item.Id, ServerName = item.Name, Utc = utc, Level = "Info",
                Step = step, Message = message
            };
            logs.Add(row);
            try { await _db.SaveChangesAsync(ct).ConfigureAwait(false); }
            finally { _db.Entry(row).State = EntityState.Detached; }
            return row.Id;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(error, "Could not record clone progress for migration queue {QueueId}.", item.Id);
            return rowId;
        }
    }

    public async Task RecordDestinationBootVerifiedAsync(
        int queueItemId,
        NativeQcow2ProxmoxBootVerifier.BootResult proof,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(proof);
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        if (item.VmId != proof.VmId ||
            !string.Equals(proof.VmState, "running", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Destination boot receipt does not match the queued VM.");

        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id,
            ServerName = item.Name,
            Utc = DateTime.UtcNow,
            Level = "Info",
            Step = "Destination boot",
            Message = proof.AgentResponded
                ? "Destination running and QEMU guest agent responsive; OS and network health require separate verification."
                : "Proxmox VM confirmed running; QEMU Guest Agent installation was not selected. Windows OS and network health were not verified.",
            DataJson = JsonSerializer.Serialize(new
            {
                proof.VmId,
                proof.VmState,
                StartMilliseconds = proof.StartElapsed.TotalMilliseconds,
                AgentReadyMilliseconds = proof.AgentResponded ? (double?)proof.AgentReadyElapsed.TotalMilliseconds : null,
                proof.AgentResponded,
                VerifiedAtUtc = DateTime.UtcNow
            })
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task RecordLinuxFirstBootVerifiedAsync(
        int queueItemId,
        NativeQcow2LinuxGuestVerifier.Result proof,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(proof);
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        if (item.VmId != proof.VmId)
            throw new InvalidOperationException("Linux boot proof VMID differs from the queued target.");
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id,
            ServerName = item.Name,
            Utc = DateTime.UtcNow,
            Level = "Info",
            Step = "Linux first boot",
            Message = "Linux QEMU guest OS identity and filesystem readiness verified.",
            DataJson = JsonSerializer.Serialize(proof)
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        _logger.LogDebug("Migration queue {QueueId}, VMID {Vmid}: Linux guest identity and filesystem readiness verified.",
            item.Id, proof.VmId);
    }

    public async Task RecordPostBootWarningAsync(int queueItemId, int vmid,
        string stage, string warning, CancellationToken ct)
    {
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        if (item.VmId != vmid || string.IsNullOrWhiteSpace(warning))
            throw new InvalidOperationException("Post-boot warning must match the original target VM.");
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow,
            Step = stage, Level = "Warning", Message = warning
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        _logger.LogWarning("Queue {QueueId} VMID {Vmid}: {Stage}: {Warning}",
            item.Id, vmid, stage, warning);
    }

    public async Task RecordWindowsFirstBootVerifiedAsync(
        int queueItemId, Guid attemptId,
        NativeQcow2WindowsFirstBootVerifier.Result proof,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(proof);
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        if (item.VmId != proof.VmId)
            throw new InvalidOperationException("Windows first-boot proof VMID differs from the queued target.");
        var report = await SerializeWindowsFirstBootReportAsync(item, attemptId, proof, ct).ConfigureAwait(false);
        var evidenceMismatch = HasReportedEvidenceMismatch(report);
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id,
            ServerName = item.Name,
            Utc = DateTime.UtcNow,
            Level = evidenceMismatch ? "Warning" : "Info",
            Step = "Windows first boot",
            Message = "Windows first-boot status, QEMU-GA service and task removal verified. " +
                StageSummary(proof) +
                (evidenceMismatch
                    ? " WARNING: GuestPrep reports a source-input, disk-count or stage-result inconsistency; inspect firstboot audit before treating guest operations as verified."
                    : ""),
            DataJson = report
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (evidenceMismatch)
            _logger.LogWarning("Queue {QueueId}: guest-reported source, disk-count or stage-result inconsistency; destination operation is NOT independently verified.",
                queueItemId);
    }

    /// <summary>
    /// Destination boot and QEMU-GA have been verified, but guest checks
    /// reported an error or could not be observed. Keep available evidence
    /// visible without turning an already completed storage cutover into Failed.
    /// </summary>
    public async Task RecordWindowsFirstBootWarningAsync(
        int queueItemId, Guid attemptId,
        NativeQcow2WindowsFirstBootVerifier.Result proof,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(proof?.Warning))
            throw new ArgumentException("A specific first-boot warning is required.", nameof(proof));
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        if (item.VmId != proof.VmId)
            throw new InvalidOperationException("Windows warning VMID differs from the queued target.");
        var report = await SerializeWindowsFirstBootReportAsync(item, attemptId, proof, ct).ConfigureAwait(false);
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id,
            ServerName = item.Name,
            Utc = DateTime.UtcNow,
            Level = "Warning",
            Step = "Windows first boot",
            Message = proof.Warning + " " + StageSummary(proof) +
                (HasReportedEvidenceMismatch(report)
                    ? " WARNING: GuestPrep reports a source-input, disk-count or stage-result inconsistency."
                    : ""),
            DataJson = report
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        _logger.LogWarning("Queue {QueueId} VMID {Vmid}: {Warning}",
            queueItemId, proof.VmId, proof.Warning);
    }

    // Only fixed server-authored correlation states, never arbitrary guest
    // warning text, can elevate this result to a visible warning log.
    private static bool HasReportedEvidenceMismatch(string reportJson)
    {
        using var doc = JsonDocument.Parse(reportJson);
        var root = doc.RootElement;
        if (root.TryGetProperty("OriginalStagedMappingCorrelation", out var map) &&
            map.ValueKind == JsonValueKind.Object &&
            map.TryGetProperty("State", out var mapState) &&
            mapState.ValueKind == JsonValueKind.String &&
            mapState.GetString() == "guest-reported-map-differs-from-original")
            return true;
        if (root.TryGetProperty("StageMappingCorrelation", out var stageMap) &&
            stageMap.ValueKind == JsonValueKind.Object &&
            stageMap.TryGetProperty("State", out var stageMapState) &&
            stageMapState.ValueKind == JsonValueKind.String &&
            stageMapState.GetString() == "guest-reported-map-differs-from-original")
            return true;
        if (root.TryGetProperty("StageOutputCorrelations", out var outputs) &&
            outputs.ValueKind == JsonValueKind.Array)
        {
            foreach (var output in outputs.EnumerateArray())
                if (output.ValueKind == JsonValueKind.Object &&
                    output.TryGetProperty("State", out var stageOutputState) &&
                    stageOutputState.ValueKind == JsonValueKind.String &&
                    stageOutputState.GetString() is
                        ("guest-reported-stage-result-differs" or "stage-result-file-not-observed"))
                    return true;
        }
        if (root.TryGetProperty("GuestPrepReportedDestinationPostconditions", out var stages) &&
            stages.ValueKind == JsonValueKind.Array)
        {
            foreach (var stage in stages.EnumerateArray())
                if (stage.ValueKind == JsonValueKind.Object &&
                    stage.TryGetProperty("Evidence", out var evidence) &&
                    evidence.ValueKind == JsonValueKind.String &&
                    evidence.GetString() == "GuestPrepVerifiedDiskCountDiffersFromOriginalSourceCapture")
                    return true;
        }
        if (root.TryGetProperty("StageInputCorrelations", out var stageInputs) &&
            stageInputs.ValueKind == JsonValueKind.Array)
        {
            foreach (var stageInput in stageInputs.EnumerateArray())
                if (stageInput.ValueKind == JsonValueKind.Object &&
                    stageInput.TryGetProperty("State", out var stageInputState) &&
                    stageInputState.ValueKind == JsonValueKind.String &&
                    stageInputState.GetString() == "guest-input-differs-from-original")
                    return true;
        }
        if (root.TryGetProperty("OriginalSourceCaptureCorrelations", out var captures) &&
            captures.ValueKind == JsonValueKind.Array)
        {
            foreach (var capture in captures.EnumerateArray())
                if (capture.ValueKind == JsonValueKind.Object &&
                    capture.TryGetProperty("State", out var captureState) &&
                    captureState.ValueKind == JsonValueKind.String &&
                    captureState.GetString() == "guest-input-differs-from-original")
                    return true;
        }
        return false;
    }

    private static string StageSummary(NativeQcow2WindowsFirstBootVerifier.Result proof)
    {
        var guestPrep = proof.ReportedStagePostconditions?
            .Where(x => x is not null && x.Name == "guestprep").Take(2).ToArray();
        var cleanup = guestPrep is { Length: 1 } &&
            guestPrep[0].State is ("passed" or "failed" or "unknown" or "invalid")
            ? guestPrep[0].State : "unknown";
        return $"GuestPrep reports storage={proof.Storage}; network={proof.Network}; " +
            $"VMware cleanup={proof.VmwareCleanup}; GuestPrep phantom cleanup={cleanup}.";
    }

    // Consume the existing QGA reader's stage outcomes. Bind the observation
    // to the original attempt without claiming independent OS attestation or
    // converting unknown/skipped/warning into an operation's Verified result.
    private async Task<string> SerializeWindowsFirstBootReportAsync(MigrationQueueItem item,
        Guid attemptId, NativeQcow2WindowsFirstBootVerifier.Result proof, CancellationToken ct)
    {
        static bool Known(string value) => value is "ok" or "warning" or "pending" or "skipped" or "unknown";
        if (attemptId == Guid.Empty || item.Status != "AutomationNativeCutover" ||
            !Known(proof.Storage) || !Known(proof.Network) || !Known(proof.VmwareCleanup))
            throw new InvalidOperationException("Windows first-boot report requires the original cutover attempt and known stage outcomes.");
        MigrationGuestPrepPlanRevision? plan = null;
        NativeWindowsVirtioScsiEvidence.SourceReportReference? originalSourceReport = null;
        if (_db is MigrationDbContext migration)
        {
            plan = await GuestPrepPlanStore.ReadHeadAsync(migration, item.Id, ct).ConfigureAwait(false);
            await GuestPrepPlanStore.RequirePinnedAttemptAsync(_db, item, attemptId, ct).ConfigureAwait(false);
            if (plan is not null && (plan.Provider != GuestPrepProvider.Windows.ToString() ||
                plan.TargetVmId != proof.VmId || plan.BiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid)))
                throw new InvalidOperationException("Windows first-boot report differs from the original saved VM plan.");
        }
        if (plan is not null)
            originalSourceReport = await NativeWindowsVirtioScsiEvidence.ReadOriginalSourceReportAsync(
                _db, item.Id, attemptId, ct).ConfigureAwait(false);
        var mappingCorrelation = await CompareOriginalStagedMappingAsync(
            item, attemptId, plan, originalSourceReport, proof.SourceInputArtifacts, ct)
            .ConfigureAwait(false);
        var sourceCaptureCorrelation = CompareOriginalSourceCaptureFingerprints(
            originalSourceReport?.SourceCaptures, proof.SourceInputArtifacts);
        var stageInputCorrelations = CompareOriginalSourceCaptureFingerprints(
            originalSourceReport?.SourceCaptures, proof.StageInputArtifacts);
        var stageOutputCorrelations = CompareStageResultFingerprints(
            proof.StageOutputArtifacts, proof.DestinationArtifacts);
        var stageMappingCorrelation = proof.StageInputArtifacts is { Length: > 0 }
            ? await CompareOriginalStagedMappingAsync(item, attemptId, plan,
                originalSourceReport, proof.StageInputArtifacts, ct).ConfigureAwait(false)
            : new StagedMappingCorrelation("stage-mapping-not-observed");
        // The original storage disk count comes from the same authenticated
        // source-capture bytes as the original SHA, not a target assertion.
        // Historical captures without a count remain explicitly unbound.
        var originalSourceDiskCount = originalSourceReport?.SourceCaptures?
            .SingleOrDefault(x => x.Name == "storage")?.DiskCount;
        var stagePostconditionObservations = SummarizeReportedDestinationPostconditions(
            proof.ReportedStagePostconditions, stageOutputCorrelations,
            stageInputCorrelations, stageMappingCorrelation, originalSourceDiskCount, proof);
        var operationAudit = await ReadDestinationOperationAuditAsync(
            item.Id, plan, originalSourceReport, stagePostconditionObservations, ct)
            .ConfigureAwait(false);
        // Keep existing root fields readable by historical Result consumers.
        // Display names and source/destination MAC equality are not identity.
        return JsonSerializer.Serialize(new
        {
            proof.VmId, proof.Elapsed, proof.StatusMarker, proof.WindowsBuildNumber,
            proof.Warning, proof.Storage, proof.Network, proof.VmwareCleanup,
            SchemaVersion = 1, QueueItemId = item.Id, AttemptToken = attemptId,
            PlanRevision = plan?.Revision, PlanDigest = plan?.PlanDigest,
            SourceBiosUuid = NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid),
            SourceVcenterVmId = plan?.VcenterVmId, ObservedUtc = DateTimeOffset.UtcNow,
            Provenance = proof.StatusMarker == "BAREPROX_WARNING:postboot-observation-unavailable"
                ? "ProxmoxRunningAndQgaResponsiveOnly" : "GuestPrepReportedFirstBoot",
            // A verified source report link is NOT destination-stage attestation.
            OriginalSourceGuestPrep = originalSourceReport,
            // SHA256 fingerprints are captured from guest-local files in the
            // existing read-only QGA probe, not server-side attestation or
            // proof that these files were created by the original attempt.
            DestinationArtifacts = proof.DestinationArtifacts,
            DestinationArtifactProvenance = "GuestLocalQgaReadOnlyHashUnattested",
            // The staging manifest pins the MAC map; separate signed VMware
            // file readback after GuestPrep pins the original network/storage
            // captures for new runs. Guest-local destination observations
            // remain untrusted; byte equality is not operation attestation.
            SourceInputsObserved = proof.SourceInputArtifacts,
            OriginalStagedMappingCorrelation = mappingCorrelation,
            OriginalSourceCaptureCorrelations = sourceCaptureCorrelation,
            StageInputsObserved = proof.StageInputArtifacts,
            StageOutputsObserved = proof.StageOutputArtifacts,
            StageInputCorrelations = stageInputCorrelations,
            StageMappingCorrelation = stageMappingCorrelation,
            StageOutputCorrelations = stageOutputCorrelations,
            GuestPrepReportedDestinationPostconditions = stagePostconditionObservations,
            // This read-only projection binds stage names to the saved D3
            // operation selections. No result row or new execution authority.
            GuestPrepDestinationOperationAudit = operationAudit,
            StageEvidenceProvenance = "GuestPrepGuestLocalInvocationAndResultHashesUnattested",
            DestinationStageProvenance = "GuestLocalStatusChecksUnattested"
        });
    }

    private sealed record DestinationOperationAudit(string Operation,
        string PlannedPhase, bool Selected, string EvidenceState,
        string ReasonCode, string[] RequiredStageReports,
        // Separate SOURCE evidence; never imply destination execution.
        string SourceEvidenceState);

    // Advisory projection only. The frozen operation selections are NEVER
    // converted into execution authority or MigrationGuestPrepOperationResult.
    // In particular cleanup-vmware is not a receipt for SOURCE VMware Tools
    // uninstall, and source VirtIO installation is not a target verification.
    private async Task<DestinationOperationAudit[]?> ReadDestinationOperationAuditAsync(
        int queueId, MigrationGuestPrepPlanRevision? plan,
        NativeWindowsVirtioScsiEvidence.SourceReportReference? originalSourceReport,
        DestinationPostconditionObservation[] stageReports, CancellationToken ct)
    {
        if (plan is null || _db is not MigrationDbContext)
            return null; // Historical jobs must not be retrospectively planned.

        var planned = await _db.Set<MigrationGuestPrepPlanOperation>().AsNoTracking()
            .Where(x => x.QueueItemId == queueId && x.Revision == plan.Revision)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var known = GuestPrepPlanStore.OperationNames(plan);
        if (planned.Length != known.Length ||
            planned.Select(p => p.Operation).Distinct(StringComparer.Ordinal).Count() != known.Length ||
            planned.Any(p => !known.Contains(p.Operation, StringComparer.Ordinal)))
            throw new InvalidDataException(
                "Pinned GuestPrep plan has missing or duplicate operation definitions.");
        // Do not derive operation-level history from edited or unsupported
        // selections. The current Windows queue still accepts ONLY the
        // original bundled route, or a manual assessment with none selected.
        if (planned.Any(p => p.Phase != GuestPrepBundledSelection.Phase(
                Enum.Parse<GuestPrepOperation>(p.Operation)).ToString()) ||
            (plan.Mode == "LegacyBundleAssessmentOnly" &&
                !GuestPrepBundledSelection.Matches(
                    planned.Where(p => p.Selected).Select(p => p.Operation).ToArray(),
                    linux: false)) ||
            (plan.Mode == BareProx.GuestPrep.Contracts.WindowsGuestPrepSelection.Mode &&
                BareProx.GuestPrep.Contracts.WindowsGuestPrepSelection.Error(
                    planned.Where(p => p.Selected).Select(p => p.Operation).ToArray()) is not null) ||
            (plan.Mode == "Manual" && planned.Any(p => p.Selected)))
            throw new InvalidDataException(
                "Pinned GuestPrep operation selection or phase is inconsistent with its original mode.");

        string[] Stages(string operation) => operation switch
        {
            nameof(GuestPrepOperation.OnlineDisks) => ["storage"],
            nameof(GuestPrepOperation.PreserveIpAddresses) => ["network"],
            nameof(GuestPrepOperation.RemoveVmci) => ["vmware"],
            nameof(GuestPrepOperation.RemoveVmciAfterFirstBoot) => ["vmware"],
            nameof(GuestPrepOperation.RemoveUnwantedHardware) => ["vmware", "guestprep"],
            // These three are source-side operations. The destination
            // firstboot cleanup JSON does NOT prove they ran as selected.
            _ => []
        };

        var result = new DestinationOperationAudit[known.Length];
        for (int i = 0; i < known.Length; i++)
        {
            var operation = planned.Single(p => p.Operation == known[i]);
            var required = Stages(known[i]);
            // The source GuestPrep receipt was checked against the original
            // process/attempt by ReadOriginalSourceReportAsync. Version 1
            // covered only SCSI; software is not retroactively inferred.
            var sourceState = !operation.Selected ? "not-selected" : known[i] switch
            {
                nameof(GuestPrepOperation.InjectVirtioScsi)
                    when originalSourceReport?.InitialReceiptSchemaVersion is 1 or 2 or 3
                    => "guestprep-reported-source-stage-success",
                nameof(GuestPrepOperation.InstallGuestAgentAndDrivers)
                    when originalSourceReport?.InitialReceiptSchemaVersion is 2 or 3
                    => "guestprep-reported-source-stage-success",
                nameof(GuestPrepOperation.InjectVirtioScsi) or
                    nameof(GuestPrepOperation.InstallGuestAgentAndDrivers) or
                    nameof(GuestPrepOperation.UninstallVmwareTools) or
                    nameof(GuestPrepOperation.RemoveVmci)
                    => "source-operation-not-observed",
                _ => "not-applicable"
            };
            string state;
            string reason;
            if (!operation.Selected)
            {
                state = "not-selected";
                reason = "NotSelectedByPinnedPlan";
            }
            else if (required.Length == 0)
            {
                state = "source-only-or-not-observed";
                reason = "NoSeparateDestinationOperationPostcondition";
            }
            else
            {
                var reported = required.Select(name => stageReports.Single(s => s.Stage == name))
                    .ToArray();
                // RemoveVmci belongs to BEFORE shutdown. Its postboot
                // cleanup-vmware JSON is only a separate target observation.
                // Even a FAILED target cleanup must not be attributed to the
                // source-phase RemoveVmci operation.
                if (operation.Phase != GuestPrepPhase.AfterFirstBoot.ToString())
                {
                    state = "source-phase-evidence-not-established";
                    reason = reported.Any(s => s.State == "reported-failed")
                        ? "DestinationCleanupFailedSourcePhaseUnobserved"
                        : reported.All(s => s.State == "guest-reported-consistent")
                            ? "DestinationCleanupDoesNotProveBeforeShutdownOperation"
                            : "DestinationCleanupUnavailableSourcePhaseUnobserved";
                }
                else if (reported.Any(s => s.State == "reported-failed"))
                {
                    state = "guest-reported-failed";
                    reason = "GuestPrepDestinationStageReportedFailure";
                }
                else if (reported.All(s => s.State == "guest-reported-consistent"))
                {
                    state = "guest-reported-consistent-only";
                    reason = "NoIndependentDestinationOperationAttestation";
                }
                else
                {
                    state = "evidence-unavailable-or-unbound";
                    reason = "GuestPrepDestinationStageEvidenceIncomplete";
                }
            }
            result[i] = new DestinationOperationAudit(known[i],
                operation.Phase, operation.Selected, state, reason, required, sourceState);
        }
        return result;
    }

    // All values here are explicitly GUEST-REPORTED, not independently
    // certified destination operations. Only fixed stage names/states and
    // bounded counts are allowed through the existing QGA read-only probe.
    private sealed record DestinationPostconditionObservation(string Stage,
        string State, int? Count, string Evidence);

    private static DestinationPostconditionObservation[] SummarizeReportedDestinationPostconditions(
        NativeQcow2WindowsFirstBootVerifier.StagePostcondition[]? observations,
        StageOutputCorrelation[] output,
        SourceCaptureCorrelation[] source,
        StagedMappingCorrelation mapping,
        int? originalSourceDiskCount,
        NativeQcow2WindowsFirstBootVerifier.Result proof)
    {
        string[] stages = ["storage", "network", "vmware", "guestprep"];
        string[] fileNames = ["storage", "network", "cleanup-vmware", "cleanup-guestprep"];
        var summary = new DestinationPostconditionObservation[stages.Length];
        for (int i = 0; i < stages.Length; i++)
        {
            var report = observations?.Where(x => x.Name == stages[i]).Take(2).ToArray();
            if (report is null || report.Length == 0)
            {
                summary[i] = new DestinationPostconditionObservation(stages[i],
                    "unavailable", null, "NoGuestPrepStagePostconditionReceipt");
                continue;
            }
            if (report.Length != 1 || report[0].State is not ("passed" or "failed" or "unknown" or "invalid") ||
                report[0].Count is < 0 or > 4096 ||
                (report[0].State == "passed" && report[0].Count is null))
                throw new InvalidDataException("GuestPrep stage postcondition receipt is ambiguous.");
            if (report[0].State is "unknown" or "invalid")
            {
                summary[i] = new DestinationPostconditionObservation(stages[i],
                    "unavailable", null, report[0].State == "invalid"
                        ? "GuestPrepStagePostconditionInvalidOrChanged"
                        : "GuestPrepStagePostconditionUnknown");
                continue;
            }
            if (report[0].State == "failed")
            {
                summary[i] = new DestinationPostconditionObservation(stages[i],
                    "reported-failed", report[0].Count, "GuestLocalStageResultOnly");
                continue;
            }
            var stageOutput = output.Single(x => x.Name == fileNames[i]);
            if (stageOutput.State != "guest-reported-stage-result-unchanged")
            {
                summary[i] = new DestinationPostconditionObservation(stages[i],
                    "reported-passed-unbound", report[0].Count,
                    "GuestLocalStageResultHashMissingOrChanged");
                continue;
            }
            if (i == 2 && proof.VmwareCleanup != "ok")
            {
                summary[i] = new DestinationPostconditionObservation(stages[i],
                    "reported-passed-unbound", report[0].Count,
                    "VmwareCleanupStatusNotConfirmed");
                continue;
            }
            if (i < 2)
            {
                var captured = source.Single(x => x.Name == stages[i]);
                var stageStatus = i == 0 ? proof.Storage : proof.Network;
                if (stageStatus != "ok" ||
                    captured.State != "guest-input-matches-original" ||
                    (i == 1 && mapping.State != "guest-reported-map-matches-original"))
                {
                    summary[i] = new DestinationPostconditionObservation(stages[i],
                        "reported-passed-unbound", report[0].Count,
                        "OriginalSourceOrMappingInputNotCorrelated");
                    continue;
                }
            }
            if (i == 0 && originalSourceDiskCount is null)
            {
                summary[i] = new DestinationPostconditionObservation(stages[i],
                    "reported-passed-unbound", report[0].Count,
                    "OriginalSourceStorageDiskCountUnavailable");
                continue;
            }
            if (i == 0 && report[0].Count != originalSourceDiskCount)
            {
                summary[i] = new DestinationPostconditionObservation(stages[i],
                    "reported-passed-unbound", report[0].Count,
                    "GuestPrepVerifiedDiskCountDiffersFromOriginalSourceCapture");
                continue;
            }
            // Even matching source disk counts, hashes and GuestPrep checks
            // are NOT trusted destination attestation or OperationResult Verified.
            summary[i] = new DestinationPostconditionObservation(stages[i],
                "guest-reported-consistent", report[0].Count,
                "GuestLocalStageChecksAndHashCorrelationOnly");
        }
        return summary;
    }

    private sealed record StageOutputCorrelation(string Name, string State,
        string? ClaimedSha256 = null, string? ObservedSha256 = null);

    // The initial stage result hash is written by the guest's existing
    // GuestPrep runner AFTER its own checks; the current result-file hash is
    // read again using QGA. Matching hashes only show internal guest-local
    // consistency, not server-attested operation completion.
    private static StageOutputCorrelation[] CompareStageResultFingerprints(
        NativeQcow2WindowsFirstBootVerifier.FirstBootArtifact[]? claimed,
        NativeQcow2WindowsFirstBootVerifier.FirstBootArtifact[]? current)
    {
        string[] names = ["storage", "network", "cleanup-vmware", "cleanup-guestprep"];
        var result = new StageOutputCorrelation[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            var original = claimed?.Where(x => x.Name == names[i]).Take(2).ToArray();
            var recent = current?.Where(x => x.Name == names[i]).Take(2).ToArray();
            if ((original?.Length ?? 0) > 1 || (recent?.Length ?? 0) > 1)
                throw new InvalidDataException("GuestPrep stage result fingerprint is duplicated.");
            if (original is null || original.Length == 0)
            {
                result[i] = new StageOutputCorrelation(names[i], "stage-result-receipt-unavailable");
                continue;
            }
            if (original[0].ByteLength is < 1 or > 2097152 ||
                original[0].Sha256 is not { Length: 64 } ||
                original[0].Sha256.Any(c => !Uri.IsHexDigit(c) || char.IsLower(c)))
                throw new InvalidDataException("GuestPrep stage result receipt digest is invalid.");
            if (recent is null || recent.Length == 0)
            {
                result[i] = new StageOutputCorrelation(names[i], "stage-result-file-not-observed",
                    original[0].Sha256);
                continue;
            }
            if (recent[0].ByteLength is < 1 or > 2097152 ||
                recent[0].Sha256 is not { Length: 64 } ||
                recent[0].Sha256.Any(c => !Uri.IsHexDigit(c) || char.IsLower(c)))
                throw new InvalidDataException("Current guest stage result digest is invalid.");
            var matched = original[0].ByteLength == recent[0].ByteLength &&
                string.Equals(original[0].Sha256, recent[0].Sha256,
                    StringComparison.Ordinal);
            result[i] = new StageOutputCorrelation(names[i],
                matched ? "guest-reported-stage-result-unchanged"
                    : "guest-reported-stage-result-differs",
                original[0].Sha256, recent[0].Sha256);
        }
        return result;
    }

    private sealed record SourceCaptureCorrelation(string Name, string State,
        string? OriginalSha256 = null, string? GuestReportedSha256 = null);

    // SOURCE hashes were read before shutdown through the original
    // authenticated vCenter signed-URL transfer; TARGET input hashes were
    // saved later by the generated firstboot task. Compare bytes, but do not
    // claim the target process consumed these bytes or was independently
    // attested by the server. Old original reports have no source hashes.
    private static SourceCaptureCorrelation[] CompareOriginalSourceCaptureFingerprints(
        NativeWindowsGuestPrepOutputReader.Capture[]? source,
        NativeQcow2WindowsFirstBootVerifier.FirstBootArtifact[]? target)
    {
        if (source is null)
            return new[] { "network", "storage" }.Select(name =>
                new SourceCaptureCorrelation(name, "legacy-source-capture-unavailable")).ToArray();

        string[] names = ["network", "storage"];
        // Optional captures are independently gated by the pinned selection.
        // Keep both correlation result slots for historical report consumers,
        // but do not require a nonexistent capture for an unselected operation.
        if (source.Length > names.Length ||
            source.Any(capture => capture is null || !names.Contains(capture.Name, StringComparer.Ordinal)) ||
            source.Select(capture => capture.Name).Distinct(StringComparer.Ordinal).Count() != source.Length)
            throw new InvalidDataException("Original source capture evidence is invalid or ambiguous.");
        var results = new SourceCaptureCorrelation[2];
        for (int i = 0; i < names.Length; i++)
        {
            var original = source.SingleOrDefault(x => x.Name == names[i]);
            if (original is null)
            {
                var unexpected = target?.Any(x => x.Name == names[i]) == true;
                results[i] = new SourceCaptureCorrelation(names[i],
                    unexpected ? "guest-input-differs-from-original" : "source-capture-not-selected");
                continue;
            }
            if (original.ByteLength is < 1 or > 8388608 ||
                original.Sha256 is not { Length: 64 } ||
                original.Sha256.Any(c => !Uri.IsHexDigit(c) || char.IsLower(c)))
                throw new InvalidDataException("Original source capture fingerprint is invalid.");
            var observed = target?.Where(x => x.Name == names[i]).Take(2).ToArray();
            if (observed is null || observed.Length == 0)
            {
                results[i] = new SourceCaptureCorrelation(
                    names[i], "guest-input-not-observed", original.Sha256);
                continue;
            }
            if (observed.Length != 1 || observed[0].ByteLength is < 1 or > 8388608 ||
                observed[0].Sha256 is not { Length: 64 } ||
                observed[0].Sha256.Any(c => !Uri.IsHexDigit(c) || char.IsLower(c)))
                throw new InvalidDataException("Guest-reported source input hash is malformed.");
            var matches = original.ByteLength == observed[0].ByteLength &&
                string.Equals(original.Sha256, observed[0].Sha256, StringComparison.Ordinal);
            results[i] = new SourceCaptureCorrelation(names[i],
                matches ? "guest-input-matches-original" : "guest-input-differs-from-original",
                original.Sha256, observed[0].Sha256);
        }
        return results;
    }

    private sealed record StagedMappingCorrelation(string State,
        string? OriginalSha256 = null, string? GuestReportedSha256 = null);

    // Compare only the original, immutable Windows staged MAC map SHA. The
    // original source network/storage capture files are generated later, so
    // their guest-local hashes are displayed but NOT called source-matched.
    // Guest-local status and hashes are mutable and are not independent
    // attestations of which bytes a destination operation actually consumed.
    private async Task<StagedMappingCorrelation> CompareOriginalStagedMappingAsync(
        MigrationQueueItem item, Guid attemptId, MigrationGuestPrepPlanRevision? plan,
        NativeWindowsVirtioScsiEvidence.SourceReportReference? originalReport,
        NativeQcow2WindowsFirstBootVerifier.FirstBootArtifact[]? inputs,
        CancellationToken ct)
    {
        if (_db is not MigrationDbContext || plan is null || originalReport is null)
            return new StagedMappingCorrelation("legacy-or-original-report-unavailable");

        var records = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == item.Id && x.Step == "NativeWindowsStaging")
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        if (records.Length == 0)
            return new StagedMappingCorrelation("original-staging-receipt-unavailable");
        if (records.Length != 1 || string.IsNullOrWhiteSpace(records[0]))
            throw new InvalidDataException("Original Windows staged-payload evidence is ambiguous.");
        NativeQcow2WindowsGuestStagingService.StageEvidence stage;
        try
        {
            stage = JsonSerializer.Deserialize<NativeQcow2WindowsGuestStagingService.StageEvidence>(
                records[0]!) ?? throw new InvalidDataException("Windows staged-payload evidence is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Original Windows staged-payload evidence is malformed.", ex);
        }
        if (stage.AttemptId != attemptId || stage.QueueId != item.Id ||
            stage.VmId != item.VmId || stage.QueueSha256 != originalReport.QueueSha256 ||
            stage.VcenterVmId != originalReport.SourceVcenterVmId ||
            stage.BiosUuid != originalReport.SourceBiosUuid ||
            stage.StagedAtUtc == default ||
            stage.StagedAtUtc > originalReport.ProcessCompletedAtUtc ||
            stage.GuestSha256Manifest is null)
            throw new InvalidDataException(
                "Original Windows staging manifest does not belong to this source/attempt.");
        _ = NativeQcow2WindowsStagedPayloadGuard.ValidateManifest(stage.GuestSha256Manifest);
        var expected = stage.GuestSha256Manifest["mac-table.json"].ToUpperInvariant();

        var observed = inputs?.Where(x => x.Name == "mapping").Take(2).ToArray();
        if (observed is null || observed.Length == 0)
            return new StagedMappingCorrelation("guest-map-not-observed", expected);
        if (observed.Length != 1 || observed[0].ByteLength is < 1 or > 8388608 ||
            observed[0].Sha256 is not { Length: 64 } ||
            observed[0].Sha256.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("Guest-reported source mapping fingerprint is malformed.");
        var actual = observed[0].Sha256.ToUpperInvariant();
        return new StagedMappingCorrelation(
            string.Equals(actual, expected, StringComparison.Ordinal)
                ? "guest-reported-map-matches-original"
                : "guest-reported-map-differs-from-original",
            expected, actual);
    }

    public async Task RecordSourceCutoverSnapshotAsync(
        int queueItemId,
        NativeOntapCutoverSnapshotService.SnapshotReceipt receipt,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (queueItemId <= 0 || receipt.VolumeUuid == Guid.Empty ||
            receipt.SnapshotUuid == Guid.Empty)
            throw new ArgumentException("A verified native ONTAP cutover snapshot is required.");
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id,
            ServerName = item.Name,
            Utc = DateTime.UtcNow,
            Level = "Info",
            Step = "Storage recovery snapshot",
            Message = "Shared ONTAP wave snapshot verified: " + receipt.Name,
            DataJson = JsonSerializer.Serialize(receipt)
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public Task RecordSnapshotCleanupPendingAsync(int queueItemId,
        NativeQcow2AttemptJournal.Snapshot configured, CancellationToken ct, Guid? manualLeaseToken = null) =>
        RecordSnapshotCleanupCheckpointAsync(queueItemId, configured,
            NativeQcow2AttemptJournal.Phase.VmConfigured,
            NativeOntapSnapshotCleanupWorker.PendingStep,
            "QCOW2 disks and VM configuration journaled; final ONTAP snapshot retained until completion proof.", ct, manualLeaseToken);

    public Task RecordSnapshotCleanupReadyAsync(int queueItemId,
        NativeQcow2AttemptJournal.Snapshot verified, CancellationToken ct)
    {
        if (verified.Status is not (NativeQcow2AttemptJournal.Phase.GuestVerified or
            NativeQcow2AttemptJournal.Phase.BootConfirmed))
            throw new InvalidDataException("QCOW2 cleanup requires a guest or boot completion receipt.");
        return RecordSnapshotCleanupCheckpointAsync(queueItemId, verified, verified.Status,
            NativeOntapSnapshotCleanupWorker.Qcow2ReadyStep,
            verified.Status == NativeQcow2AttemptJournal.Phase.BootConfirmed
                ? "QCOW2 disks and Proxmox running state confirmed without selected guest agent. Windows health unverified; cleanup requires Done and ONTAP ownership."
                : "QCOW2 guest OS and selected network verification journaled; independent snapshot cleanup requires durable Done, exact attempt identity and ONTAP ownership clearance.", ct);
    }

    private async Task RecordSnapshotCleanupCheckpointAsync(int queueItemId,
        NativeQcow2AttemptJournal.Snapshot journal, NativeQcow2AttemptJournal.Phase expectedPhase,
        string step, string message, CancellationToken ct, Guid? manualLeaseToken = null)
    {
        ArgumentNullException.ThrowIfNull(journal);
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        var receipt = journal.RecoverySnapshot;
        bool manual = NativeDiskCutoverOwnership.IsManual(item) && item.Status == "Processing" &&
            item.OutputDiskModeAtQueue == 2 && expectedPhase == NativeQcow2AttemptJournal.Phase.VmConfigured &&
            manualLeaseToken is not null && manualLeaseToken != Guid.Empty;
        if ((!manual && (item.Status != "AutomationNativeCutover" || !item.NativeQcow2SelectedAtQueue)) ||
            item.OutputDiskModeAtQueue is not (null or 2) ||
            item.VmId is not >= 100 || item.SelectedNetappVolumeIdAtQueue is not > 0 ||
            journal.VmId != item.VmId.Value || journal.Status != expectedPhase ||
            journal.Failure is not null || journal.CutoverSnapshotDeletionRequested || journal.CutoverSnapshotDeleted ||
            !Guid.TryParseExact(journal.AttemptId, "N", out var attempt) || attempt == Guid.Empty ||
            receipt is null || receipt.SnapshotUuid == Guid.Empty || receipt.VolumeUuid == Guid.Empty ||
            receipt.VerifiedAtUtc == default || receipt.Name != $"bareprox-cutover-{item.VmId.Value}-{attempt:N}" ||
            journal.PublishedDisks is null || journal.ExpectedDiskCount is not (>= 1 and <= 256) ||
            journal.PublishedDisks.Count != journal.ExpectedDiskCount.Value)
            throw new InvalidDataException("QCOW2 cleanup requires the exact complete journal without a prior deletion intent.");

        var queuedSources = NativeQcow2QueuedDiskSourceParser.Parse(item.DisksJson);
        NativeQcow2QueuedDiskSourceParser.RequireExactSourceSet(queuedSources,
            journal.PublishedDisks.Select(d => d.ActiveVmdkDescriptor ?? "").ToArray());
        for (int i = 0; i < journal.PublishedDisks.Count; i++)
        {
            var disk = journal.PublishedDisks[i];
            if (disk.Index != i || disk.VirtualBytes is not > 0 || disk.PublishedFileBytes is not > 0 ||
                string.IsNullOrWhiteSpace(disk.PublishedSftpPath) ||
                disk.Filename != $"vm-{item.VmId.Value}-disk-{i}.qcow2" ||
                disk.SourceMetadataSha256 is not { Length: 64 } || disk.SourceMetadataSha256.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidDataException("QCOW2 cleanup checkpoint has incomplete ordered disk receipts.");
        }
        var volume = await _infrastructure.SelectedNetappVolumes.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == item.SelectedNetappVolumeIdAtQueue.Value, ct).ConfigureAwait(false);
        if (volume is null || volume.Disabled == true || !Guid.TryParse(volume.Uuid, out var volumeId) ||
            volumeId != receipt.VolumeUuid)
            throw new InvalidDataException("QCOW2 cleanup receipt differs from the frozen ONTAP volume.");
        string machine = Environment.MachineName[..Math.Min(Environment.MachineName.Length, 64)];
        string owner = machine + ":" + Environment.ProcessId + ":" + attempt.ToString("N");
        bool owns = manual
            ? await _db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(x => x.Id == 1 &&
                x.Mode == "Manual" && x.Token == manualLeaseToken, ct).ConfigureAwait(false)
            : await HasNativeCleanupOwnerAsync(item, attempt, owner, ct).ConfigureAwait(false);
        if (!owns)
            throw new InvalidOperationException("QCOW2 cleanup checkpoint lost its exact native attempt owner.");

        string payload = JsonSerializer.Serialize(receipt);
        var existing = await _db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == item.Id && x.Step == NativeOntapSnapshotCleanupWorker.PendingStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if ((expectedPhase == NativeQcow2AttemptJournal.Phase.VmConfigured && existing.Count != 0) ||
            (expectedPhase is (NativeQcow2AttemptJournal.Phase.GuestVerified or
                NativeQcow2AttemptJournal.Phase.BootConfirmed) &&
                (existing.Count != 1 || existing[0] != payload)))
            throw new InvalidDataException("QCOW2 cleanup enrollment is missing, duplicated or belongs to another snapshot.");
        // Save the complete all-disk checkpoint and its shared snapshot receipt
        // together. The remote journal remains conversion/guest evidence; SQL
        // owns later cleanup intent/deletion rather than rewriting that journal.
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow,
            Level = "Info", Step = "NativeQcow2CleanupCheckpoint", Message = message,
            DataJson = JsonSerializer.Serialize(journal)
        });
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow,
            Level = "Info", Step = step, Message = message, DataJson = payload
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> HasNativeCleanupOwnerAsync(
        MigrationQueueItem item, Guid attempt, string owner, CancellationToken ct)
    {
        var lease = await NativeParallelOwnership.ReadOsLeaseAsync(_db, item.Id, attempt, ct);
        return lease is not null && lease.Token != Guid.Empty &&
            lease.Owner == owner && lease.Mode is ("NativeWindows" or "NativeLinux") &&
            await NativeParallelOwnership.OwnsAsync(_db, item.Id, attempt,
                lease.Token, lease.Mode, owner, ct);
    }

    public async Task RecordGuestNetworkVerifiedAsync(
        int queueItemId,
        NativeQcow2GuestNetworkVerifier.NetworkProof proof,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(proof);
        if (queueItemId <= 0 || proof.VmId <= 0)
            throw new ArgumentException("Valid queue and destination guest identities required.");
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        if (item.VmId != proof.VmId)
            throw new InvalidOperationException("Destination VMID differs from queued migration identity.");
        var payload = JsonSerializer.Serialize(new
        {
            Verification = "QemuGuestAgentNetwork",
            proof.VmId,
            proof.FoundMacAddresses,
            proof.FoundIpAddresses,
            VerifiedAtUtc = DateTime.UtcNow
        });
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id,
            ServerName = item.Name,
            Utc = DateTime.UtcNow,
            Level = "Info",
            Step = "Guest network",
            Message = "Proxmox QEMU guest agent network identity verified.",
            DataJson = payload
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        _logger.LogDebug("Migration queue {QueueId}, VMID {Vmid}: guest network identity verified.", item.Id, proof.VmId);
    }

    public async Task RecordFailureAsync(int queueItemId, string stage,
        Exception error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(error);
        var item = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueItemId, ct).ConfigureAwait(false);
        _db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = item.Id,
            ServerName = item.Name,
            Utc = DateTime.UtcNow,
            Level = "Error",
            Step = item.OutputDiskModeAtQueue switch { 0 => "VMDK import", 1 => "VMDK clone", 3 => "RAW conversion", _ => "QCOW2 conversion" },
            Message = ("Conversion failed at " + stage + ": " +
                error.GetType().Name + ": " + error.Message)[..Math.Min(1900,
                ("Conversion failed at " + stage + ": " +
                error.GetType().Name + ": " + error.Message).Length)]
        });
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        _logger.LogError(error, "Conversion failed at {Stage} for queue {ItemId}",
            stage, queueItemId);
    }
}


