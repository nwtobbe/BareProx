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

using BareProx.Data;
using BareProx.Models;
using BareProx.Services;
using BareProx.Services.Migration;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.OntapNative.Storage;
using BareProx.Services.Migration.Recovery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;

namespace BareProx.Controllers;

public partial class MigrationController
{
    [HttpGet("QueueRevertReview")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> QueueRevertReview(int id, bool availabilityOnly,
        [FromServices] NativeVmwarePowerGuard vmware,
        [FromServices] NativeQcow2AuthenticatedVcenterSessionFactory sessions,
        [FromServices] IMemoryCache cache,
        [FromServices] NativeOntapRestClientFactory ontapFactory,
        CancellationToken ct)
    {
        try
        {
            return await ReadQueueRevertReviewAsync(id, availabilityOnly, vmware, sessions, cache, ontapFactory, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return StatusCode(499);
        }
    }

    private async Task<IActionResult> ReadQueueRevertReviewAsync(int id, bool availabilityOnly,
        NativeVmwarePowerGuard vmware, NativeQcow2AuthenticatedVcenterSessionFactory sessions,
        IMemoryCache cache, NativeOntapRestClientFactory ontapFactory, CancellationToken ct)
    {
        if (_migrationRouting.IsUnavailable || MigrationDb is not MigrationDbContext db)
            return StatusCode(503, new { ok = false, error = "Revert review requires the dedicated migration database." });

        if (await MigrationRevertExecution.IsQueueLockedAsync(db, _runner, ct))
        {
            if (availabilityOnly) return Ok(new { available = false, queueLocked = true });
            return Conflict(new { ok = false, queueLocked = true, error = MigrationRevertExecution.QueueLockedMessage });
        }

        var item = await db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
            return NotFound(new { ok = false, error = "Migration queue entry was not found." });
        if (!MigrationRevertExecution.IsCandidate(item.Status))
            return Conflict(new { ok = false, error = "Revert review requires a Done, Failed, or Canceled migration." });

        if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == id &&
            (x.Step == MigrationSafetySnapshotRemoval.DeferredRevertRemovalStep ||
             x.Step == MigrationQueueRemovalService.DeferredUntilSnapshotCleanupStep), ct))
        {
            if (availabilityOnly) return Ok(new { available = false });
            return Conflict(new { ok = false, snapshotAvailable = false, error = "Removal has already been requested." });
        }

        if (availabilityOnly && !await sessions.CanReadInventoryForRevertAsync(cache, ct))
            return Ok(new { available = false });

        var checks = new List<(string Label, bool Passed, string Message)>();
        async Task CheckAsync(string label, Func<CancellationToken, Task<bool>> verify,
            string passed, string blocked)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(availabilityOnly ? 8 : 45));
            bool verified;
            try
            {
                verified = await verify(deadline.Token) && !deadline.IsCancellationRequested;
            }
            catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Infrastructure errors may contain credentials, URLs or remote paths.
                _logger.LogWarning("Revert review {QueueId}: {Check} unavailable ({ErrorType}).",
                    id, label, error.GetType().Name);
                verified = false;
            }
            checks.Add((label, verified, verified ? passed : blocked));
        }

        MigrationSourceManifestService.Manifest? manifest = null;
        await CheckAsync("Original file inventory", async token =>
        {
            var receipts = await db.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.ItemId == id && x.Step == MigrationSourceManifestService.Step)
                .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(token);
            if (receipts.Length != 1) return false;
            manifest = MigrationRevertManifest.Read(item, receipts[0]);
            return true;
        }, "The complete safety snapshot inventory matches this queue entry.",
            "A single complete safety snapshot inventory bound to this VM could not be verified.");

        await CheckAsync("ONTAP safety snapshot", async token =>
        {
            if (manifest is not { } saved || item.SelectedNetappVolumeIdAtQueue is not > 0)
                return false;
            var volume = await _db.SelectedNetappVolumes.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == item.SelectedNetappVolumeIdAtQueue, token);
            if (volume is null || volume.Disabled == true || volume.NetappControllerId != saved.NetappControllerId ||
                !Guid.TryParse(volume.Uuid, out var volumeUuid) || volumeUuid != saved.VolumeUuid)
                return false;
            var controller = await _db.NetappControllers.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == saved.NetappControllerId, token);
            if (controller is null) return false;
            using var ontap = ontapFactory.Create(controller);
            await MigrationRevertExecution.RequireFlexVolAsync(ontap, saved.VolumeUuid, token);
            using var response = await ontap.GetAsync("cluster?fields=uuid", token);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            if (!Guid.TryParse(body.RootElement.GetProperty("uuid").GetString(), out var liveCluster) ||
                !Guid.TryParse(saved.OntapClusterUuid, out var savedCluster) || liveCluster != savedCluster)
                return false;
            return await MigrationSourceManifestService.FindSnapshotAsync(
                ontap, saved.VolumeUuid, saved.SnapshotName, token) == saved.SnapshotUuid;
        }, "The recorded ONTAP cluster, FlexVol and safety snapshot UUID match live storage.",
            "The original FlexVol and safety snapshot could not be verified. Revert is unavailable for FlexGroup volumes.");

        bool snapshotAvailable = checks[^1].Passed;
        if (availabilityOnly)
            return Ok(new { available = snapshotAvailable });
        if (!snapshotAvailable)
            return Conflict(new { ok = false, snapshotAvailable = false,
                error = "The original FlexVol and safety snapshot could not be verified." });
        bool attemptedBefore = false;
        bool previousCompleted = false;
        int reviewedStartId = 0;

        Guid? previousStageOnlyAttempt = null;
        string? priorRevertReason = null;
        await CheckAsync("Previous Revert", async token =>
        {
            if (manifest is null) return false;
            try
            {
                var history = await MigrationRevertPriorAttempt.ReadHistoryAsync(db, id, manifest, token);
                reviewedStartId = history.LatestStartId;
                attemptedBefore = reviewedStartId > 0;
                previousCompleted = history.HasCompletedAttempt && !history.HasUnresolvedAttempt;
                if (!history.HasUnresolvedAttempt) return true;
                var controller = await _db.NetappControllers.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == manifest.NetappControllerId, token);
                if (controller is null) return false;
                using var ontap = ontapFactory.Create(controller);
                previousStageOnlyAttempt = await MigrationRevertPriorAttempt.VerifyStageOnlyAsync(
                    db, item, manifest, ontap, token);
                return previousStageOnlyAttempt.HasValue;
            }
            catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Never expose arbitrary exception messages from infrastructure.
                // Only fixed, locally generated recovery reasons may enter the UI.
                priorRevertReason = error switch
                {
                    MigrationRevertPriorAttempt.CloneJobRunningException =>
                        "An earlier ONTAP file clone is still running. Wait for it to finish and reopen Review.",
                    OperationCanceledException =>
                        "Previous Revert verification timed out. Reopen Review to check the journal and ONTAP jobs again.",
                    HttpRequestException =>
                        "The state of an earlier ONTAP clone job could not be retrieved. Check ONTAP connectivity and the job history.",
                    _ => error.Message switch
                    {
                        "The unresolved Revert retry limit was reached." =>
                            "The unresolved Revert retry limit was reached. Manual recovery review is required.",
                        "The earlier Revert was reconciled for queue removal." =>
                            "The earlier Revert was reconciled for queue removal. It cannot be restarted.",
                        "The previous Revert completion receipt does not match the original snapshot and attempt." =>
                            "The previous completion receipt does not match the original snapshot and attempt. Manual recovery review is required.",
                        "The exact previous Revert recovery lease is missing or has changed." =>
                            "The previous Revert recovery lease is missing or no longer matches its recorded attempt.",
                        "A separate migration execution owner is still retained." =>
                            "Another migration execution owner is still retained.",
                        "Previous restore journal has unknown or mutating operations." =>
                            "The previous Revert journal includes a directory, publication, preservation or cleanup operation, or an unrecognized receipt. Manual recovery review is required.",
                        "The previous Revert worker has no terminal stopped receipt." =>
                            "The previous Revert has no durable stopped receipt. It may have been interrupted or may still be running.",
                        "The previous Revert file intent set is incomplete or duplicated." =>
                            "The previous Revert journal has an incomplete or duplicate clone intent set.",
                        "A clone POST has an unknown outcome; automatic recovery is forbidden." =>
                            "An earlier clone request has an uncertain outcome. Verify the ONTAP job and staged file before further action.",
                        "The old ONTAP job did not report a verified zero result." =>
                            "An earlier ONTAP clone job did not report a verified successful result.",
                        "A prior ONTAP file clone job has an unknown state." =>
                            "An earlier ONTAP clone job reported an unknown state.",
                        "The earlier Revert receipt does not match this immutable source snapshot." =>
                            "The previous Revert receipt no longer matches this VM and safety snapshot.",
                        "A completed clone receipt has no unique prior file intent." =>
                            "An earlier clone completion has no matching unique clone intent.",
                        _ => "Previous Revert journal or clone-job verification failed. Inspect its recovery journal before further action."
                    }
                };
                _logger.LogWarning("Revert review {QueueId}: previous attempt blocked ({ErrorType}).", id, error.GetType().Name);
                return false;
            }
        }, "Previous Revert history verified.",
            "The earlier Revert cannot be safely restarted: inspect its owner, clone jobs and journal before further action.");
        if (checks[^1].Passed)
            checks[^1] = (checks[^1].Label, true, previousCompleted
                ? "Previous Revert completed successfully. You can revert to the same safety snapshot again."
                : previousStageOnlyAttempt.HasValue
                    ? "The previous staging-only attempt is stopped and all accepted ONTAP clone jobs are terminal."
                    : "No previous Revert attempt exists.");
        else if (priorRevertReason is not null)
            checks[^1] = (checks[^1].Label, false, priorRevertReason);

        await CheckAsync("Migration ownership", async token =>
        {
            var held = await db.Set<MigrationRunLease>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == 1, token);
            return !MigrationStoppedJobReleaseService.LocalBusy(_runner) &&
                (held is null || (previousStageOnlyAttempt.HasValue &&
                    held.Mode == "Revert" && held.Token == previousStageOnlyAttempt.Value)) &&
                !await db.Set<MigrationNativeAttemptLease>().AsNoTracking().AnyAsync(token) &&
                !await db.Set<MigrationNativeExecutionLease>().AsNoTracking().AnyAsync(token) &&
                !await db.Set<MigrationNativeCutoverLease>().AsNoTracking().AnyAsync(token);
        },
            "No current migration worker or saved execution owner was found.",
            "A migration worker or retained execution owner needs review before revert.");

        await CheckAsync("Proxmox VM absence", async token =>
        {
            if (item.VmId is not >= 100 || item.MigrationSelectionIdAtQueue is not > 0)
                return false;
            var target = await MigrationQueuedTargetResolver.ReadAsync(db, item, token);
            var host = await _db.ProxmoxHosts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == target.ProxmoxHostId && x.ClusterId == target.ClusterId, token);
            if (host is null || string.IsNullOrWhiteSpace(host.Hostname) ||
                (manifest is not null && (target.ClusterId != manifest.ClusterId ||
                    target.ProxmoxHostId != manifest.ProxmoxHostId ||
                    !string.Equals(host.Hostname, manifest.ProxmoxNode, StringComparison.OrdinalIgnoreCase))))
                return false;
            return await _migration.IsVmidAbsentAsync(host.Hostname, item.VmId.Value, token,
                expectedClusterId: target.ClusterId);
        }, "The queued VMID was absent from the selected cluster inventory, HA and target node configuration.",
            "The queued VMID could not be confirmed absent on the original Proxmox cluster. Check the VM and its HA resource.");

        bool registrationRequired = false;
        string? reviewedAuthority = null;
        await CheckAsync("VMware source power or inventory absence", async token =>
        {
            if (manifest is null) return false;
            var source = await MigrationRevertExecution.ResolveVmwareSourceAsync(db, item, manifest, sessions, token);
            registrationRequired = source.RegistrationRequired;
            reviewedAuthority = source.Authority;
            if (source.VmId is string registered)
                await vmware.AssertPoweredOffAsync(registered, source.BiosUuid, source.Authority, token);
            return true;
        }, "vCenter verified the source is powered off or absent from the visible inventory.",
            "The original VMware VM power state or inventory absence could not be verified.");


        var lastRevertProgressId = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == id && (x.Step == "MigrationRevertStarted" ||
                x.Step == MigrationRevertExecution.SplitPreflightStep))
            .OrderByDescending(x => x.Id).Select(x => x.Id).FirstOrDefaultAsync(ct);

        return Ok(new
        {
            ok = true,
            lastRevertProgressId,
            registrationRequired,
            reviewedAuthority,
            name = item.Name,
            vmId = item.VmId,
            sourceVmxPath = item.VmxPath,
            snapshotName = manifest?.SnapshotName,
            snapshotUuid = manifest?.SnapshotUuid,
            excludedFiles = manifest?.Files.Where(file => file.Kind == "File" && MigrationRevertManifest.IsRuntimeFile(file))
                .Select(file => file.SourcePath).ToArray(),
            files = manifest?.Files.Where(file => file.Kind == "File" && !MigrationRevertManifest.IsRuntimeFile(file))
                .Select(file => new { sourcePath = file.SourcePath, bytes = file.Bytes }).ToArray(),
            canRevert = checks.Count >= 6 && checks.All(check => check.Passed),
            recoverPrevious = previousStageOnlyAttempt.HasValue,
            previousAttempt = attemptedBefore,
            previousCompleted,
            reviewedStartId,
            checks = checks.Select(check => new { label = check.Label, passed = check.Passed, message = check.Message })
        });
    }
    /// <summary>
    /// Read-only, bounded Revert status from the split preflight and the
    /// durable operation journal. afterStartId excludes older queue entries
    /// while the newly confirmed POST completes its safety checks.
    /// </summary>
    [HttpGet("QueueRevertProgress")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> QueueRevertProgress(int id, long afterStartId = 0,
        CancellationToken ct = default)
    {
        if (id <= 0 || afterStartId < 0)
            return BadRequest(new { ok = false, error = "Invalid Revert status request." });
        if (_migrationRouting.IsUnavailable || MigrationDb is not MigrationDbContext db)
            return StatusCode(503, new { ok = false, error = "Migration recovery status is unavailable." });

        var progress = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == id && x.Id > afterStartId &&
                (x.Step == "MigrationRevertStarted" || x.Step == MigrationRevertExecution.SplitPreflightStep))
            .OrderByDescending(x => x.Step == "MigrationRevertStarted")
            .ThenByDescending(x => x.Id)
            .Select(x => new { x.Id, x.Step, x.Message, x.DataJson })
            .FirstOrDefaultAsync(ct);
        if (progress is null)
            return Ok(new { ok = true, started = false });
        if (progress.Step == MigrationRevertExecution.SplitPreflightStep)
            return Ok(new { ok = true, started = false, splitStatus = progress.Message });

        int totalFiles;
        bool registrationRequired;
        try
        {
            using var data = JsonDocument.Parse(progress.DataJson ?? "");
            if (!data.RootElement.TryGetProperty("Files", out var files) ||
                !files.TryGetInt32(out totalFiles) || totalFiles <= 0)
                throw new JsonException("File count is absent.");
            registrationRequired = data.RootElement.TryGetProperty("RegistrationRequired", out var registration) &&
                registration.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return Conflict(new { ok = false,
                error = "The Revert start receipt is incomplete; inspect the migration recovery journal." });
        }

        var operations = db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == id && x.Id > progress.Id &&
                x.Step == "MigrationRevertOperation");
        var lastOperationData = await operations.OrderByDescending(x => x.Id)
            .Select(x => x.DataJson).FirstOrDefaultAsync(ct);
        string? operation = null;
        if (lastOperationData is not null)
        {
            try
            {
                using var data = JsonDocument.Parse(lastOperationData);
                if (!data.RootElement.TryGetProperty("Operation", out var value) ||
                    value.ValueKind != JsonValueKind.String)
                    throw new JsonException("Operation type is absent.");
                operation = value.GetString();
            }
            catch (JsonException)
            {
                return Conflict(new { ok = false,
                    error = "The latest Revert operation receipt is invalid; inspect the migration recovery journal." });
            }
        }

        // Count only durable receipts from the latest started attempt.
        // These checks never infer that an ONTAP job finished from elapsed time.
        int cloneRequests = await operations.CountAsync(x => x.DataJson != null &&
            x.DataJson.Contains("\"Operation\":\"CloneIntent\""), ct);
        int acceptedJobs = await operations.CountAsync(x => x.DataJson != null &&
            x.DataJson.Contains("\"Operation\":\"CloneAccepted\""), ct);
        int stagedFiles = await operations.CountAsync(x => x.DataJson != null &&
            x.DataJson.Contains("\"Operation\":\"CloneVerified\""), ct);
        int publishedFiles = await operations.CountAsync(x => x.DataJson != null &&
            x.DataJson.Contains("\"Operation\":\"Published\""), ct);
        int removedFiles = await operations.CountAsync(x => x.DataJson != null &&
            x.DataJson.Contains("\"Operation\":\"CleanupFileRemoved\""), ct);
        int removedDirectories = await operations.CountAsync(x => x.DataJson != null &&
            x.DataJson.Contains("\"Operation\":\"CleanupDirectoryRemoved\""), ct);
        bool finished = await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
            x.ItemId == id && x.Id > progress.Id && x.Step == "MigrationRevertFinished", ct);
        bool stopped = operation == "Stopped";
        int nextClone = Math.Min(cloneRequests, totalFiles);
        int nextPublish = Math.Min(publishedFiles + 1, totalFiles);
        string message = finished
            ? (registrationRequired
                ? "Revert completed and verified. Manually register the restored VMX in VMware and verify disk attachments before powering on."
                : "Revert completed and verified. VMware remains powered off. Reload the restored VMX and verify the disk attachments before powering on.")
            : operation switch
            {
                "DirectoryIntent" => "Recreating a missing VMware directory.",
                "DirectoryCreated" => "Missing VMware directory recreated and verified.",
                "CloneIntent" => $"Submitting ONTAP snapshot clone {nextClone} of {totalFiles}.",
                "CloneAccepted" => cloneRequests == totalFiles
                    ? "All clone requests issued. Checking ONTAP jobs and staged files."
                    : $"ONTAP accepted {acceptedJobs} clone jobs; submitting remaining files.",
                "CloneVerified" => stagedFiles == totalFiles
                    ? "All snapshot files are staged and verified. Checking the source before replacement."
                    : $"Staged and verified snapshot file {stagedFiles} of {totalFiles}.",
                "PreserveIntent" => "Preserving the existing original before publishing its replacement.",
                "Preserved" => "Original file preserved. Preparing to publish its restored copy.",
                "PublishIntent" => $"Publishing restored file {nextPublish} of {totalFiles}.",
                "Published" => $"Published and checked restored file {publishedFiles} of {totalFiles}.",
                "Verified" => "Restored VMware VMX verified. Checking files before cleanup.",
                "CleanupStarted" => "Cleaning the verified VMware folder.",
                "CleanupFileIntent" => "Removing an unnecessary file.",
                "CleanupFileRemoved" => $"Removed and checked {removedFiles} unnecessary files.",
                "CleanupDirectoryIntent" => "Removing an unnecessary empty directory.",
                "CleanupDirectoryRemoved" => $"Removed {removedDirectories} unnecessary directories.",
                "CleanupVerified" => "Cleaned VM folder verified. Recording completion.",
                "Stopped" => "Revert stopped. Manual recovery review is required before any further action.",
                null => "Recovery lease acquired. Preparing to clone the safety snapshot files.",
                _ => "Recovery journal updated. Inspect the migration logs for details."
            };

        return Ok(new
        {
            ok = true,
            started = true,
            completed = finished,
            stopped,
            message,
            totalFiles,
            cloneRequests,
            acceptedJobs,
            stagedFiles,
            publishedFiles,
            removedFiles,
            removedDirectories,
            operation
        });
    }

    public sealed record QueueRevertCommand(int Id, string? Confirmation,
        Guid SnapshotUuid, bool RecoverPrevious = false, bool RegistrationRequired = false, string? ReviewedAuthority = null, int ReviewedStartId = 0);

    /// <summary>
    /// Explicit operator action. Review UI is never an authorization: all
    /// source/snapshot/ownership/target proof is independently rechecked here.
    /// Durable one-shot intent is written BEFORE the first ONTAP clone POST.
    /// </summary>
    [HttpPost("QueueRevert")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> QueueRevert(
        [FromBody] QueueRevertCommand? command,
        [FromServices] NativeVmwarePowerGuard vmware,
        [FromServices] NativeQcow2AuthenticatedVcenterSessionFactory sessions,
        [FromServices] NativeOntapRestClientFactory ontapFactory,
        [FromServices] IEncryptionService encryption,
        CancellationToken ct)
    {
        if (command is null || !string.Equals(command.Confirmation, "YES", StringComparison.Ordinal) ||
            command.Id <= 0 || command.SnapshotUuid == Guid.Empty)
            return BadRequest(new { ok = false, error = "Type exactly YES and review the original snapshot before reverting." });
        if (_migrationRouting.IsUnavailable || MigrationDb is not MigrationDbContext db)
            return StatusCode(503, new { ok = false, error = "Revert requires the dedicated migration database." });
        try
        {
            var result = await MigrationRevertExecution.ExecuteAsync(db, _db, _runner, _migration,
                vmware, sessions, ontapFactory, encryption, command.Id, command.SnapshotUuid,
                command.RecoverPrevious, command.RegistrationRequired, command.ReviewedAuthority, command.ReviewedStartId, User?.Identity?.Name, _logger, ct);
            return Ok(new
            {
                ok = true,
                message = result.RegistrationRequired
                    ? "Manually register the restored VMX in VMware and verify disk attachments before powering on."
                    : "The VMware source remains powered off. Reload the restored VMX in VMware and verify disk attachments before powering on.",
                registrationRequired = result.RegistrationRequired,
                attempt = result.Attempt,
                restoredFiles = result.FileCount,
                removedFiles = result.RemovedCount,
                removedDirectories = result.RemovedDirectoryCount
            });
        }
        catch (MigrationRevertExecution.QueueLockedException)
        {
            return Conflict(new { ok = false, queueLocked = true, error = MigrationRevertExecution.QueueLockedMessage });
        }
        catch (MigrationRevertExecution.DirectoryMountException error)
        {
            // Direct mount exceptions escape only before the durable start;
            // failures after acquiring the lease are wrapped by execution.
            _logger.LogWarning(error, "Revert {QueueId} blocked by preflight mount validation.", command.Id);
            return Conflict(new { ok = false, preflightBlocked = true, error = error.Message +
                " No new recovery attempt was started. Correct the mount mapping and reopen Review." });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A clone POST can have reached ONTAP already. The durable
            // intent must be inspected before any new operator action.
            _logger.LogWarning("Revert {QueueId} request was canceled; operator recovery review required.", command.Id);
            return StatusCode(409, new { ok = false,
                error = "Revert was interrupted. Inspect the recovery journal and storage files; do not retry automatically." });
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Revert {QueueId} stopped ({ErrorType}); no automatic retry.",
                command.Id, error.GetType().Name);
            return StatusCode(409, new { ok = false,
                error = "Revert was blocked or stopped. Inspect migration logs and any preserved/staged files before further action." });
        }
    }

}
