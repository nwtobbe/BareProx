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

using System.Text.Json;
using System.Text.RegularExpressions;
using BareProx.Models;
using BareProx.Services;
using BareProx.Services.Restore;
using BareProx.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;

namespace BareProx.Controllers;

public partial class CleanupController
{
    public sealed record RetainedRestoreRow(int LogId, int JobId, int Vmid, string VmName,
        DateTime CompletedAt, string Path, bool CanRemove);
    private sealed record RetainedLog(int LogId, int ResultId, int JobId, int Vmid,
        string VmName, DateTime CompletedAt, string Message, string? PayloadJson);
    private static readonly SemaphoreSlim RetainedCleanupGate = new(1, 1);

    private async Task<List<RetainedLog>> ReadRetainedLogsAsync(CancellationToken ct)
    {
        var logs = await _context.JobVmLogs.AsNoTracking()
            .Where(l => l.JobVmResult.Job.Type == "Restore" &&
                l.JobVmResult.Job.Status == "Completed" &&
                l.JobVmResult.Status == "Success" &&
                l.JobVmResult.Job.CompletedAt.HasValue &&
                (l.Message.StartsWith(RetainedRestoreCleanupReceipt.Prefix) ||
                 l.Message.StartsWith(RetainedRestoreCleanupReceipt.LegacyPrefix)) &&
                !_context.JobVmLogs.Any(done => done.JobVmResultId == l.JobVmResultId &&
                    done.Message.StartsWith(RetainedRestoreCleanupReceipt.RemovedPrefix)))
            .Select(l => new RetainedLog(l.Id, l.JobVmResultId, l.JobVmResult.JobId,
                l.JobVmResult.VMID, l.JobVmResult.VmName,
                l.JobVmResult.Job.CompletedAt!.Value, l.Message, l.JobVmResult.Job.PayloadJson))
            .ToListAsync(ct);
        return logs.GroupBy(l => l.ResultId)
            .Select(g => g.OrderByDescending(l => l.Message.StartsWith(RetainedRestoreCleanupReceipt.Prefix,
                StringComparison.Ordinal)).ThenByDescending(l => l.LogId).First())
            .OrderByDescending(l => l.CompletedAt).ToList();
    }

    // Historical 42ab25b restores had only a human-readable path receipt.
    // Reconstruct the allowlist from the original server-owned backup record;
    // no backup record / exact volume UUID means no automatic deletion.
    private async Task<RetainedRestoreCleanupReceipt?> ResolveRetainedReceiptAsync(RetainedLog log, CancellationToken ct)
    {
        try
        {
            if (log.Message.StartsWith(RetainedRestoreCleanupReceipt.Prefix, StringComparison.Ordinal))
                return JsonSerializer.Deserialize<RetainedRestoreCleanupReceipt>(
                    log.Message[RetainedRestoreCleanupReceipt.Prefix.Length..]);
            if (!log.Message.StartsWith(RetainedRestoreCleanupReceipt.LegacyPrefix, StringComparison.Ordinal) ||
                !log.Message.EndsWith(RetainedRestoreCleanupReceipt.LegacySuffix, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(log.PayloadJson))
                return null;
            var previous = log.Message[RetainedRestoreCleanupReceipt.LegacyPrefix.Length..
                ^RetainedRestoreCleanupReceipt.LegacySuffix.Length];
            var match = Regex.Match(previous,
                $@"^(?<root>/[^'\r\n]+)/images/(?<stage>\.bareprox-restore-{log.JobId}-[0-9a-f]{{32}})/original\z");
            if (!match.Success) return null;
            var model = JsonSerializer.Deserialize<RestoreFormViewModel>(log.PayloadJson);
            if (model is null || model.RestoreType != RestoreType.ReplaceOriginal ||
                !string.Equals(model.Target, "Primary", StringComparison.OrdinalIgnoreCase))
                return null;
            var backup = await _context.BackupRecords.AsNoTracking()
                .SingleOrDefaultAsync(b => b.Id == model.BackupId, ct);
            if (backup is null || backup.VMID != log.Vmid || backup.ControllerId != model.ControllerId ||
                !Guid.TryParse(backup.VolumeUuid, out var uuid) || uuid == Guid.Empty)
                return null;
            var cluster = await _context.ProxmoxClusters.AsNoTracking().Include(c => c.Hosts)
                .SingleOrDefaultAsync(c => c.Id == model.ClusterId, ct);
            var host = cluster?.Hosts.SingleOrDefault(h => h.HostAddress == model.HostAddress);
            if (host is null) return null;
            var refs = RetainedVmdkBackupLayout.ReadDisks(backup.ConfigurationJson, backup.VMID);
            var storage = refs.Select(d => d.Storage).Distinct(StringComparer.Ordinal).Single();
            var names = refs.Select(d => d.Name).ToList();
            names.AddRange(refs.Where(d => d.Name.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase))
                .Select(d => d.Name[..^5] + ".raw"));
            names.Add("vm.conf");
            var root = match.Groups["root"].Value;
            return new RetainedRestoreCleanupReceipt(log.JobId, model.ClusterId, host.Id,
                model.ControllerId, uuid.ToString("D"), storage, root,
                root + "/images/" + match.Groups["stage"].Value, log.Vmid,
                names.Distinct(StringComparer.Ordinal).ToArray());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Retained restore receipt unavailable for job {JobId}.", log.JobId);
            return null;
        }
    }

    private static bool IsExactReceipt(RetainedRestoreCleanupReceipt? r, RetainedLog log)
    {
        if (r is null || r.JobId != log.JobId || r.Vmid != log.Vmid || r.Vmid < 100 ||
            r.ClusterId <= 0 || r.HostId <= 0 || r.ControllerId <= 0 ||
            !Guid.TryParse(r.VolumeUuid, out var uuid) || uuid == Guid.Empty ||
            string.IsNullOrWhiteSpace(r.Storage) || !Regex.IsMatch(r.Storage, @"^[A-Za-z0-9_.-]+\z") ||
            string.IsNullOrWhiteSpace(r.Root) || !r.Root.StartsWith('/') ||
            r.Root[1..].Split('/').Any(p => p is "" or "." or ".." or ".snapshot" || p.Any(char.IsControl)) ||
            string.IsNullOrWhiteSpace(r.Stage) ||
            !Regex.IsMatch(r.Stage, "^" + Regex.Escape(r.Root) +
                $@"/images/\.bareprox-restore-{r.JobId}-[0-9a-f]{{32}}\z") ||
            r.Files is not { Length: > 1 } || !r.Files.Contains("vm.conf", StringComparer.Ordinal))
            return false;
        return r.Files.All(n => n == "vm.conf" ||
            Regex.IsMatch(n, $@"^(?:[A-Za-z0-9_][A-Za-z0-9_.-]*-)?vm-{r.Vmid}-[A-Za-z0-9_.-]+\z"));
    }

    [HttpGet]
    public async Task<IActionResult> RetainedRestoreLeftovers(CancellationToken ct)
    {
        var rows = new List<RetainedRestoreRow>();
        foreach (var log in await ReadRetainedLogsAsync(ct))
        {
            var receipt = await ResolveRetainedReceiptAsync(log, ct);
            var path = receipt?.Stage;
            if (path is null && log.Message.StartsWith(RetainedRestoreCleanupReceipt.LegacyPrefix, StringComparison.Ordinal) &&
                log.Message.EndsWith(RetainedRestoreCleanupReceipt.LegacySuffix, StringComparison.Ordinal))
                path = log.Message[RetainedRestoreCleanupReceipt.LegacyPrefix.Length..^RetainedRestoreCleanupReceipt.LegacySuffix.Length];
            rows.Add(new RetainedRestoreRow(log.LogId, log.JobId, log.Vmid, log.VmName,
                log.CompletedAt, path ?? "Unverified receipt", IsExactReceipt(receipt, log)));
        }
        return View(rows);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = BareProxPermissions.MigrationRecover)]
    public async Task<IActionResult> RemoveRetainedRestoreLeftovers(int logId, bool confirmRemoval,
        CancellationToken ct)
    {
        if (!confirmRemoval)
        {
            TempData["Error"] = "Confirm removal of the saved pre-restore files.";
            return RedirectToAction(nameof(RetainedRestoreLeftovers));
        }
        await RetainedCleanupGate.WaitAsync(ct);
        try
        {
            var log = (await ReadRetainedLogsAsync(ct)).SingleOrDefault(l => l.LogId == logId);
            if (log is null)
                throw new InvalidOperationException("No completed restore receipt is available for this action.");
            var receipt = await ResolveRetainedReceiptAsync(log, ct);
            if (!IsExactReceipt(receipt, log))
                throw new InvalidOperationException("The saved volume identity or exact file allowlist cannot be verified.");
            var r = receipt!;
            OperatorAuditTrail.SetTarget(HttpContext, $"Restore job {r.JobId} · VMID {r.Vmid} · {r.Stage}");
            var cluster = await _context.ProxmoxClusters.AsNoTracking().Include(c => c.Hosts)
                .SingleAsync(c => c.Id == r.ClusterId, ct);
            var host = cluster.Hosts.Single(h => h.Id == r.HostId);
            var mounts = await _netappVolumeService.GetVolumesWithMountInfoByUuidAsync(
                r.ControllerId, r.VolumeUuid, ct);
            using var ssh = new SshClient(host.HostAddress, cluster.Username.Split('@')[0],
                HttpContext.RequestServices.GetRequiredService<IEncryptionService>().Decrypt(cluster.PasswordHash));
            await ssh.ConnectAsync(ct);
            if (!string.Equals(await RestoreService.RunRestoreCommandAsync(ssh, "hostname -s", ct),
                host.Hostname, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SSH identity does not match the recorded restore host.");
            Func<string, string> q = RestoreService.QuoteRestoreArg;
            // Resolve the original storage definition independently of the
            // saved path, including when the old VM has since been removed.
            var name = r.Files.First(n => n != "vm.conf");
            var path = await RestoreService.RunRestoreCommandAsync(ssh,
                $"pvesm path {q($"{r.Storage}:{r.Vmid}/{name}")}", ct);
            if (path != $"{r.Root}/images/{r.Vmid}/{name}")
                throw new InvalidOperationException("The datastore path has changed since the restore.");
            await RestoreService.RequireRestoreMountAsync(ssh, r.Root, mounts, ct);
            var originals = r.Stage + "/original";
            var allowed = string.Join("|", r.Files.Select(n => q(originals + "/" + n)));
            var exactFiles = string.Join(" ", r.Files.Select(n => q(originals + "/" + n)));
            // Preflight all directory entries before removing any of them.
            // Never recursively remove a directory or follow a symlink.
            var script = $$"""
                set -eu
                stage={{q(r.Stage)}}
                root={{q(r.Root)}}
                fail() { echo "$*" >&2; exit 1; }
                [ ! -L "$stage" ] || fail "Staging directory is a symlink."
                if [ ! -e "$stage" ]; then exit 0; fi
                check_dir() {
                    [ -d "$1" ] && [ ! -L "$1" ] &&
                    [ "$(realpath -e -- "$1")" = "$1" ] &&
                    [ "$(findmnt -n -o TARGET -T "$1")" = "$root" ] ||
                    fail "Unexpected directory or mount: $1"
                }
                check_dir "$stage"
                for entry in "$stage"/* "$stage"/.[!.]* "$stage"/..?*; do
                    [ -e "$entry" ] || [ -L "$entry" ] || continue
                    case "$entry" in
                        "$stage/files"|"$stage/original") check_dir "$entry" ;;
                        *) fail "Unexpected staging entry: $entry" ;;
                    esac
                done
                if [ -d "$stage/files" ]; then
                    [ -z "$(find "$stage/files" -mindepth 1 -maxdepth 1 -print -quit)" ] ||
                    fail "Unpublished restore files remain."
                fi
                if [ -d "$stage/original" ]; then
                    for entry in "$stage/original"/* "$stage/original"/.[!.]* "$stage/original"/..?*; do
                        [ -e "$entry" ] || [ -L "$entry" ] || continue
                        case "$entry" in
                            {{allowed}}) [ -f "$entry" ] && [ ! -L "$entry" ] || fail "Unexpected saved file: $entry" ;;
                            *) fail "Unexpected saved file: $entry" ;;
                        esac
                    done
                fi
                # A live config referencing a recovery path is never a cleanup candidate.
                rc=0
                grep -rF --include='*.conf' -- "$stage" /etc/pve/nodes >/dev/null || rc=$?
                [ "$rc" = 1 ] || fail "A VM configuration references this directory, or config verification failed."
                rm -f -- {{exactFiles}}
                if [ -d "$stage/original" ]; then rmdir -- "$stage/original"; fi
                if [ -d "$stage/files" ]; then rmdir -- "$stage/files"; fi
                rmdir -- "$stage"
                """;
            await RestoreService.RunRestoreCommandAsync(ssh, script, ct);
            _context.JobVmLogs.Add(new JobVmLog
            {
                JobVmResultId = log.ResultId, Level = "Info", TimestampUtc = DateTime.UtcNow,
                Message = RetainedRestoreCleanupReceipt.RemovedPrefix + r.Stage
            });
            await _context.SaveChangesAsync(ct);
            TempData["SuccessMessage"] = "Retained restore leftovers removed.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Retained restore cleanup refused or interrupted for log {LogId}.", logId);
            TempData["Error"] = ex.Message;
        }
        finally { RetainedCleanupGate.Release(); }
        return RedirectToAction(nameof(RetainedRestoreLeftovers));
    }
}
