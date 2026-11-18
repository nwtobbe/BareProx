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
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>Manual powered-off disk preparation. Never prepares a guest, boots it or changes source power.</summary>
public sealed class NativeManualDiskExecutionService(MigrationStoreDbContext store,
    ApplicationDbContext infrastructure,
    IEncryptionService encryption, NativeOntapControllerSessionFactory controllers,
    ManualVmPowerPreflight sourcePower,
    NativeQcow2CutoverService qcow2, NativeAlternativeDiskExecutionService alternative,
    IProxmoxFileScanner scanner)
{
    private DbContext db => store.Db;

    public const string SourceStep = "ManualDiskSourceIdentity";
    public const string StartedStep = "ManualDiskCutoverStarted";
    public const string ReadyStep = "ManualDiskCleanupReady";
    public sealed record SourceReceipt(string SourceName, string VmxPath, string BiosUuid, int SelectionId);

    // Queue admission writes ONE immutable source receipt. Both the shared
    // manual wave and standalone manual conversion must consume that SAME
    // record; producing a second receipt during wave staging makes conversion
    // fail closed with an ambiguous source identity.
    internal static async Task RequireOriginalSourceIdentityAsync(
        DbContext db, MigrationQueueItem item, int selectionId, CancellationToken ct)
    {
        var proofs = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == item.Id && x.Step == SourceStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToListAsync(ct);
        if (proofs.Count != 1 || string.IsNullOrWhiteSpace(proofs[0]))
            throw new InvalidDataException("Exactly one admission source identity receipt is required.");
        SourceReceipt? source;
        try { source = JsonSerializer.Deserialize<SourceReceipt>(proofs[0]!); }
        catch (JsonException error)
        {
            throw new InvalidDataException("Manual admission source receipt is malformed.", error);
        }
        if (source is null || source.SelectionId != selectionId ||
            source.VmxPath != item.VmxPath ||
            NativeVmwarePowerGuard.NormalizeBiosUuid(source.BiosUuid) !=
                NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid))
            throw new InvalidDataException("Manual source identity changed after queue admission.");
    }

    // Clone conversion requires an original admitted common-wave provider.
    // Reference-only VMDK migration does not need a final clone snapshot.
    public async Task ExecuteAsync(MigrationQueueItem item, Guid originalLeaseToken, CancellationToken ct,
        NativeSharedSnapshotProvider? waveSnapshotProvider = null,
        Guid? waveAttemptToken = null)
    {
        if (item.OutputDiskModeAtQueue is 2 or 3 && waveSnapshotProvider is null)
            throw new InvalidOperationException("Manual QCOW2/RAW requires the common ONTAP wave snapshot; per-VM cutover snapshots are retired.");
        if (waveSnapshotProvider is not null &&
            (waveAttemptToken is not Guid pinnedAttempt || pinnedAttempt == Guid.Empty))
            throw new InvalidDataException(
                "Manual shared-wave conversion requires the original pre-admitted immutable attempt.");
        if (waveSnapshotProvider is null && waveAttemptToken is not null)
            throw new InvalidDataException(
                "An independent manual cutover cannot borrow a shared-wave attempt.");
        if (!NativeDiskCutoverOwnership.IsManual(item) || item.Status != "Processing" ||
            item.VmId is not >= 100 || originalLeaseToken == Guid.Empty)
            throw new InvalidOperationException("Manual conversion requires an exact claimed queue and original manual lease.");
        var selection = await MigrationQueuedTargetResolver.ReadAsync(db, item, ct);
        // Manual disk conversion follows the saved VM-wide disk method,
        // not the retired cluster native-feature setting. The same frozen
        // ONTAP volume and live infrastructure checks still apply.
        if (item.SelectedNetappVolumeIdAtQueue is not > 0 ||
            selection.SelectedNetappVolumeId != item.SelectedNetappVolumeIdAtQueue)
            throw new InvalidOperationException("Manual disk conversion requires a pinned ONTAP volume.");
        await RequireOriginalSourceIdentityAsync(db, item, selection.Id, ct);
        async Task AssertOff(CancellationToken token)
        {
            // Standalone manual work owns the singleton Manual lease.
            // A future mixed-wave worker owns a distinct exact "Manual"
            // execution/cutover claim beneath the NativeBatch singleton.
            // Do not accept a batch lease merely because its GUID matches.
            var owns = waveSnapshotProvider is null
                ? await db.Set<MigrationRunLease>().AsNoTracking()
                    .AnyAsync(x => x.Id == 1 && x.Mode == "Manual" &&
                        x.Token == originalLeaseToken, token)
                : await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                    db, item.Id, waveAttemptToken ??
                        throw new InvalidOperationException("Manual shared-wave attempt identity is missing."),
                    originalLeaseToken, token);
            if (!owns)
                throw new InvalidOperationException(
                    "Original manual singleton or exact immutable Manual native-batch worker/cutover owner was lost.");
            // The standalone manual route retains its original power gate.
            // Shared-wave mode is stricter: a vCenter POWERED_OFF response
            // alone cannot attest snapshot-free/unchanged VMX disk attachments.
            // Recheck all three using fresh datastore inventory at EVERY
            // original cutover/source-proof callback before any ONTAP write.
            if (waveSnapshotProvider is null)
                await sourcePower.CheckAsync(item, token);
            else
                await new ManualCloneWaveSourcePreflight(
                    store, sourcePower, scanner)
                    .VerifyRunningAsync(item, token);
        }
        async Task AssertSnapshotFree(CancellationToken token)
        {
            var matches = (await scanner.ScanExactVmxAsync(selection.ClusterId, selection.ProxmoxHostId,
                selection.StorageIdentifier!, item.VmxPath!, token)).Where(x => x.VmxPath == item.VmxPath &&
                NativeVmwarePowerGuard.NormalizeBiosUuid(x.UuidBios) == NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid)).ToArray();
            if (matches.Length != 1 || !matches[0].SnapshotCheckPassed || matches[0].HasVmwareSnapshots)
                throw new InvalidDataException("Manual cutover source is ambiguous or has VMware snapshots.");
        }
        await AssertOff(ct);
        await AssertSnapshotFree(ct);
        var volume = await infrastructure.SelectedNetappVolumes.AsNoTracking().SingleAsync(x => x.Id == item.SelectedNetappVolumeIdAtQueue.Value, ct);
        if (volume.Disabled == true || !Guid.TryParse(volume.Uuid, out var volumeUuid) || volumeUuid == Guid.Empty)
            throw new InvalidDataException("Manual ONTAP volume is unavailable.");
        var host = await infrastructure.ProxmoxHosts.AsNoTracking().SingleAsync(x => x.Id == selection.ProxmoxHostId, ct);
        var cluster = await infrastructure.ProxmoxClusters.AsNoTracking().SingleAsync(x => x.Id == selection.ClusterId, ct);
        if (host.ClusterId != selection.ClusterId || string.IsNullOrWhiteSpace(host.Hostname) || System.Net.IPAddress.TryParse(host.Hostname, out _) ||
            host.Hostname.Length > 253 || host.Hostname.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
            throw new InvalidDataException("Manual native conversion requires the configured Proxmox DNS node identity.");
        string user = (cluster.Username ?? "").Split('@')[0];
        string password = encryption.Decrypt(cluster.PasswordHash);
        using var ssh = new SshClient(host.HostAddress, user, password) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
        using var sftp = new SftpClient(host.HostAddress, user, password) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
        using var ontap = await controllers.OpenAsync(volume.NetappControllerId, ct);
        await NativeOntapControllerSessionFactory.RequireCloneCompatibleVolumeAsync(ontap, volumeUuid, ct);
        await NativeSshConnect.ConnectAsync(ssh, ct); await NativeSshConnect.ConnectAsync(sftp, ct);
        using (var name = ssh.CreateCommand(host.Hostname.Contains('.') ? "/bin/hostname -f" : "/bin/hostname -s"))
        {
            name.CommandTimeout = TimeSpan.FromSeconds(20);
            if (!string.Equals(name.Execute().Trim(), host.Hostname, StringComparison.OrdinalIgnoreCase) || name.ExitStatus != 0)
                throw new InvalidDataException("Actual Proxmox node differs from the pinned host.");
        }
        string mounts = ProxmoxMountInfoFetcher.ReadFromConnectedProxmox(ssh);
        string root = ProxmoxNfsMountEvidenceReader.ResolveMount(ProxmoxNfsMountEvidenceReader.Parse(mounts), item.VmxPath!).MountPoint;
        using var clusterResponse = await ontap.GetAsync("cluster?fields=uuid", ct);
        clusterResponse.EnsureSuccessStatusCode();
        using var clusterJson = JsonDocument.Parse(await clusterResponse.Content.ReadAsStringAsync(ct));
        if (!Guid.TryParse(clusterJson.RootElement.GetProperty("uuid").GetString(), out var clusterUuid) || clusterUuid == Guid.Empty)
            throw new InvalidDataException("ONTAP cluster identity is missing.");
        var attempt = waveAttemptToken ?? Guid.NewGuid();
        NativeSharedSnapshotSource? permittedWave = null;
        NativeSharedSnapshotProvider? verifiedProvider = waveSnapshotProvider is null ? null :
            async (queueId, authenticatedOntap, verifySource, token) =>
            {
                var source = await waveSnapshotProvider(queueId, authenticatedOntap,
                    verifySource, token).ConfigureAwait(false);
                if (!source.BelongsToAttempt(item.Id, item.VmId!.Value, attempt) ||
                    (permittedWave is not null &&
                     !permittedWave.Matches(item.Id, source.Receipt)))
                    throw new InvalidDataException(
                        "Manual shared ONTAP snapshot provider changed the exact VM, attempt or wave.");
                permittedWave = source;
                return source;
            };
        var options = new NativeQcow2CutoverService.Options(host.Hostname, item.VmxPath!, root,
            clusterUuid.ToString("D"), volumeUuid, OntapSubfileCloneClient.FileCloneBlockBytes,
            TimeSpan.FromMinutes(30), 0, // ONTAP-only disk conversion; no SFTP copy fallback
            attempt, UseNativeCloneOperationalProof: true, ManualLeaseToken: originalLeaseToken,
            SharedSnapshotProvider: verifiedProvider);
        if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x => x.ItemId == item.Id && x.Step == StartedStep, ct))
            throw new InvalidOperationException("Manual disk cutover already started; automatic retry is disabled.");
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow, Step = StartedStep, Level = "Info",
            Message = "Manual disk cutover started under the original queue lease; source confirmed powered off. Destination will be prepared without automatic startup.",
            DataJson = JsonSerializer.Serialize(new { AttemptId = attempt, LeaseToken = originalLeaseToken, item.OutputDiskModeAtQueue })
        });
        await db.SaveChangesAsync(ct);
        NativeOntapCutoverSnapshotService.SnapshotReceipt recovery;
        if (item.OutputDiskModeAtQueue == 2)
        {
            await qcow2.ExecuteAsync(item, options, sftp, ssh, ontap, AssertOff,
                (_, _, _) => throw new InvalidOperationException("Manual operational conversion cannot request an unbounded disk scan."), ct);
            await NativeQcow2PreBootGuard.RequireReadyAsync(item, options, sftp, ssh, ontap, AssertOff, ct);
            if (permittedWave is not null)
            {
                await permittedWave.RequireAuthorizedAsync(ct).ConfigureAwait(false);
                recovery = permittedWave.Receipt;
                if (await db.Set<MigrationQueueLog>().AsNoTracking()
                        .AnyAsync(x => x.ItemId == item.Id &&
                            x.Step == NativeOntapSnapshotCleanupWorker.PendingStep, ct))
                    throw new InvalidDataException(
                        "Shared manual QCOW2 snapshot must not be enrolled in per-VM cleanup.");
            }
            else
            {
                var rows = await db.Set<MigrationQueueLog>().AsNoTracking()
                    .Where(x => x.ItemId == item.Id &&
                        x.Step == NativeOntapSnapshotCleanupWorker.PendingStep)
                    .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToListAsync(ct);
                if (rows.Count != 1 || string.IsNullOrWhiteSpace(rows[0]))
                    throw new InvalidDataException("Manual QCOW2 cleanup receipt is missing or ambiguous.");
                recovery = JsonSerializer.Deserialize<
                    NativeOntapCutoverSnapshotService.SnapshotReceipt>(rows[0]!)!;
            }
        }
        else
        {
            var completed = await alternative.ExecuteAsync(item, options, sftp, ssh, ontap, AssertOff,
                Array.Empty<NativeQcow2GuestNetworkVerifier.ExpectedAdapter>(), TimeSpan.FromMinutes(5),
                TimeSpan.FromMinutes(5), ct, prepareOnly: true);
            recovery = completed.ClonedDisks?.RecoverySnapshot ??
                throw new InvalidDataException("Manual disk conversion receipt is missing.");
            if (permittedWave is not null &&
                (completed.ClonedDisks.SharedSnapshotSource is null ||
                 !completed.ClonedDisks.SharedSnapshotSource.Matches(item.Id, recovery)))
                throw new InvalidDataException(
                    "Manual RAW shared-wave conversion did not retain its exact source permit.");
        }
        await AssertSnapshotFree(ct);
        await AssertOff(ct);
        BareProx.Services.Proxmox.Migration.ProxmoxMigrationRegistration.RequireIdentity(ssh, item, ct);
        if (recovery is null || recovery.SnapshotUuid == Guid.Empty ||
            recovery.VolumeUuid != volumeUuid ||
            (permittedWave is null
                ? recovery.Name != $"bareprox-cutover-{item.VmId.Value}-{attempt:N}"
                : !permittedWave.Matches(item.Id, recovery)))
            throw new InvalidDataException("Manual cleanup receipt differs from the exact cutover attempt or wave.");
        if (permittedWave is not null)
            await permittedWave.RequireAuthorizedAsync(ct).ConfigureAwait(false);
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
            ItemId = item.Id, ServerName = item.Name, Utc = DateTime.UtcNow, Step = ReadyStep, Level = "Info",
            Message = permittedWave is null
                ? "Manual disk import and stopped destination configuration verified. No guest boot or OS-health claim; cleanup still requires queue Done."
                : "Manual ONTAP wave disk conversion and stopped destination verified. Shared snapshot cleanup belongs exclusively to the original wave's all-worker journal.",
            DataJson = JsonSerializer.Serialize(recovery)
        });
        await db.SaveChangesAsync(ct);
    }
}
