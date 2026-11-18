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

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace BareProx.Services.Migration;

internal sealed class RetainedVmdkSourceDetach(
    ApplicationDbContext infrastructure, IEncryptionService encryption,
    IProxmoxFileScanner scanner, ILogger<RetainedVmdkSourceDetach> logger)
{
    private const string IntentStep = "RetainedVmdkSourceDetachIntent";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal async Task RunAfterCompletionAsync(DbContext db, MigrationQueueItem item,
        Guid leaseToken, string leaseMode, CancellationToken ct)
    {
        if (!item.UnmapSourceVmdksAtQueue || item.OutputDiskModeAtQueue is not (null or 0))
            return;

        string message;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        string stopTag = MigrationDistributedStopWatcher.LeaseTag(leaseToken);

        async Task RequireCompletedOwnerAsync()
        {
            token.ThrowIfCancellationRequested();
            if (!await db.Set<MigrationQueueItem>().AsNoTracking().AnyAsync(q =>
                q.Id == item.Id && q.Status == "Done" && q.Uuid == item.Uuid &&
                q.VmxPath == item.VmxPath && q.DisksJson == item.DisksJson && q.VmId == item.VmId &&
                q.OutputDiskModeAtQueue == item.OutputDiskModeAtQueue &&
                q.UnmapSourceVmdksAtQueue == item.UnmapSourceVmdksAtQueue &&
                q.MigrationSelectionIdAtQueue == item.MigrationSelectionIdAtQueue &&
                q.ClusterIdAtQueue == item.ClusterIdAtQueue &&
                q.ProxmoxHostIdAtQueue == item.ProxmoxHostIdAtQueue &&
                q.StorageIdentifierAtQueue == item.StorageIdentifierAtQueue &&
                q.SelectedNetappVolumeIdAtQueue == item.SelectedNetappVolumeIdAtQueue &&
                db.Set<MigrationRunLease>().Any(lease => lease.Id == 1 &&
                    lease.Token == leaseToken && lease.Mode == leaseMode) &&
                !db.Set<MigrationQueueLog>().Any(log =>
                    log.Step == MigrationDistributedStopWatcher.RequestStep && log.DataJson == stopTag), token))
                throw new InvalidOperationException("Completed migration lost its original batch lease or has a stop request.");
        }

        try
        {
            await RequireCompletedOwnerAsync();
            var target = await MigrationQueuedTargetResolver.ReadAsync(db, item, token);
            var storage = target.StorageIdentifier;
            var path = item.VmxPath;
            if (string.IsNullOrWhiteSpace(storage) || string.IsNullOrWhiteSpace(path))
                throw new InvalidDataException("The original VMware VMX location is missing.");

            // The shell checks locks on the exact NFS path. The scanner supplies
            // the independent VMX identity and snapshot inventory.
            var bios = NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid);
            var inventory = await scanner.ScanExactVmxAsync(
                target.ClusterId, target.ProxmoxHostId, storage, path, token);
            var source = inventory.SingleOrDefault(vm => vm.VmxPath == path);
            if (source is null || NativeVmwarePowerGuard.NormalizeBiosUuid(source.UuidBios) != bios ||
                !source.SnapshotCheckPassed || source.HasVmwareSnapshots)
                throw new InvalidDataException("The original VMware VMX or snapshot state could not be verified.");

            var host = await infrastructure.ProxmoxHosts.AsNoTracking().SingleAsync(
                h => h.Id == target.ProxmoxHostId && h.ClusterId == target.ClusterId, token);
            var cluster = await infrastructure.ProxmoxClusters.AsNoTracking().SingleAsync(
                c => c.Id == target.ClusterId, token);
            var user = (cluster.Username ?? "").Split('@')[0];
            var password = encryption.Decrypt(cluster.PasswordHash);
            if (string.IsNullOrWhiteSpace(host.Hostname) || string.IsNullOrWhiteSpace(host.HostAddress) ||
                string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password))
                throw new InvalidOperationException("Proxmox SSH connection details are incomplete.");

            using var ssh = new SshClient(host.HostAddress, user, password);
            ssh.ConnectionInfo.Timeout = TimeSpan.FromSeconds(20);
            await NativeSshConnect.ConnectAsync(ssh, token);
            string hostnameCommand = host.Hostname.Contains('.') ? "/bin/hostname -f" : "/bin/hostname -s";
            if (!string.Equals(Run(ssh, hostnameCommand, token).Trim(), host.Hostname,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The connected Proxmox node differs from the queued target.");

            string mount = "/mnt/pve/" + storage;
            string arguments = Quote(path) + " " + Quote(mount);
            var original = Convert.FromBase64String(Run(ssh, Script(VerifySource + "\n" + """
                size=$(stat -c %s -- "$vmx") || exit 1
                [ "$size" -gt 0 ] && [ "$size" -le 65536 ] || fail 'Unexpected VMX size'
                base64 -w0 -- "$vmx"
                """, arguments), token));
            var vmx = Utf8.GetString(original);
            var parseText = vmx.Length > 0 && vmx[0] == '\uFEFF' ? vmx[1..] : vmx;
            var biosProperties = Regex.Matches(parseText, @"(?im)^[ \t]*uuid\.bios[ \t]*=[ \t]*""([^""\r\n]+)""[ \t]*\r?$");
            if (biosProperties.Count != 1 ||
                NativeVmwarePowerGuard.NormalizeBiosUuid(biosProperties[0].Groups[1].Value) != bios)
                throw new InvalidDataException("The VMware VMX BIOS UUID changed.");

            var expected = NativeQcow2QueuedDiskSourceParser.Parse(item.DisksJson);
            var disks = VmxActiveDiskReader.Read(parseText, path);
            NativeQcow2QueuedDiskSourceParser.RequireExactSourceSet(expected,
                disks.Select(disk => disk.ActiveDescriptorPath).ToArray());
            var slots = disks.Select(disk => disk.VmxProperty[..^".fileName".Length])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var edited = Regex.Replace(vmx,
                @"^(?<key>(?:\uFEFF)?[ \t]*(?<slot>(?:scsi|sata|ide|nvme)[0-9]+:[0-9]+)\.present[ \t]*=[ \t]*"")TRUE(?=""[ \t]*\r?$)",
                match => slots.Remove(match.Groups["slot"].Value) ? match.Groups["key"].Value + "FALSE" : match.Value,
                RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (slots.Count != 0)
                throw new InvalidDataException("A migrated VMware hard disk did not have an explicit enabled VMX slot.");

            string oldHash = Convert.ToHexString(SHA256.HashData(original)).ToLowerInvariant();
            byte[] replacement = Utf8.GetBytes(edited);
            string newHash = Convert.ToHexString(SHA256.HashData(replacement)).ToLowerInvariant();
            await RequireCompletedOwnerAsync();
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow, Level = "Info",
                Step = IntentStep, Message = $"Disabling {disks.Count} retained disk slot(s) in the VMware source VMX via Proxmox.",
                DataJson = System.Text.Json.JsonSerializer.Serialize(new { OldSha256 = oldHash, NewSha256 = newHash })
            });
            await db.SaveChangesAsync(token);

            // Same-directory staging preserves the original until the edited
            // bytes are verified. Recheck path, locks and original bytes before
            // the single atomic rename. Never replay an uncertain SSH write.
            await RequireCompletedOwnerAsync();
            var result = Run(ssh, Script(VerifySource + "\n" + """
                original_hash=$3
                edited_hash=$4
                content=$5
                check_original() {
                    sum=$(sha256sum < "$vmx") || exit 1
                    [ "${sum%% *}" = "$original_hash" ] || fail 'Source VMX changed during migration finalization'
                }
                check_original
                stage=$(mktemp -- "$directory/.bareprox-vmx-XXXXXXXX") || exit 1
                trap 'rm -f -- "$stage"' EXIT
                cp --preserve=mode,ownership -- "$vmx" "$stage" || exit 1
                printf '%s' "$content" | base64 -d > "$stage" || exit 1
                sum=$(sha256sum < "$stage") || exit 1
                [ "${sum%% *}" = "$edited_hash" ] || fail 'Staged VMX verification failed'
                verify_source
                check_original
                mv -fT -- "$stage" "$vmx" || exit 1
                sha256sum < "$vmx"
                """, arguments + " " + Quote(oldHash) + " " + Quote(newHash) + " " +
                Quote(Convert.ToBase64String(replacement))), token);
            if (!result.StartsWith(newHash + " ", StringComparison.Ordinal))
                throw new IOException("Published VMware VMX verification failed.");

            message = $"Disabled and verified {disks.Count} disk slot(s) in the VMware source VMX. Keep the source off. Proxmox still uses the original VMDK files.";
        }
        catch (Exception error)
        {
            logger.LogDebug(error,
                "Migration queue {QueueId}: VMware source VMX update could not be confirmed.", item.Id);
            return;
        }

        // Destination completion is already durable. A log write failure
        // cannot turn a completed migration into a failed import.
        try
        {
            db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
            {
                ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow, Level = "Info",
                Step = "RetainedVmdkSourceDetach", Message = message
            });
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception error)
        {
            logger.LogWarning("Migration queue {QueueId}: could not record VMware source VMX update result ({ErrorType}).",
                item.Id, error.GetType().Name);
        }
    }

    // Scoreboards can persist after power-off. The completed migration has
    // already run its source power checks. Inspect lock and swap files here.
    private const string VerifySource = """
        vmx=$1
        mount=$2
        directory=${vmx%/*}
        fail() { printf '%s\n' "$1" >&2; exit 1; }
        verify_source() {
            canonical=$(realpath -e -- "$vmx") || exit 1
            [ "$canonical" = "$vmx" ] && [ -f "$vmx" ] || fail 'VMX path is not a canonical regular file'
            mount_info=$(findmnt -rn -o TARGET,FSTYPE -T "$vmx") || exit 1
            case "$mount_info" in
                "$mount nfs"|"$mount nfs4") ;;
                *) fail 'VMX is not on the queued NFS mount' ;;
            esac
            locks=$(find "$directory" -maxdepth 1 \( -name '.lck-*' -o -name '*.lck' -o -name '*.vswp' \) -print -quit) || exit 1
            [ -z "$locks" ] || fail 'VMware source lock artifacts detected'
        }
        verify_source
        """;

    // Raw strings inherit the C# source line endings. Proxmox sh requires LF.
    private static string Script(string body, string arguments) =>
        "/bin/sh -c " + Quote(body.ReplaceLineEndings("\n")) + " bareprox-vmx " + arguments;

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private static string Run(SshClient ssh, string command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var remote = ssh.CreateCommand(command);
        remote.CommandTimeout = TimeSpan.FromSeconds(25);
        string result = remote.Execute();
        if (remote.ExitStatus != 0)
            throw new IOException("Proxmox VMX shell operation failed: " + remote.Error.Trim());
        return result;
    }
}
