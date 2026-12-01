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
using System.Text.Json;
using System.Text.RegularExpressions;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace BareProx.Services.Migration;

/// <summary>Read-only original VM inventory from the retained safety snapshot,
/// committed before guest preparation/import. This is recovery metadata, never
/// authorization to overwrite a VM, restore files, start it or delete a snapshot.</summary>
public sealed class MigrationSourceManifestService(MigrationStoreDbContext store,
    ApplicationDbContext infrastructure, IEncryptionService encryption)
{
    public const string Step = "MigrationSourceManifest";
    private const int MaxEntries = 20000;
    private const int MaxJsonBytes = 16 * 1024 * 1024;
    public sealed record SourceFile(string SourcePath, string VolumeRelativePath,
        string SnapshotRelativePath, string Kind, long Bytes, DateTime ModifiedUtc);
    public sealed record Manifest(int SchemaVersion, int QueueId, int TargetVmid,
        string SourceName, string SourceBiosUuid, string QueueSha256, string QueuedDisksJson,
        string QueuedNicsJson, int? OutputDiskMode, int ClusterId, int ProxmoxHostId,
        string ProxmoxNode, int NetappControllerId, string OntapClusterUuid,
        Guid VolumeUuid, string SnapshotName, Guid SnapshotUuid, string VmxPath,
        string VmxText, string VmxSha256, DateTime CapturedUtc, string Coverage,
        IReadOnlyList<SourceFile> Files, bool Complete, string? UnavailableReason);

    public async Task RecordAsync(MigrationQueueItem queue, int controllerId,
        Guid volumeUuid, string snapshotName, HttpClient ontap, CancellationToken ct)
    {
        if (queue.Id <= 0 || queue.VmId is not >= 100 ||
            string.IsNullOrWhiteSpace(queue.VmxPath) || volumeUuid == Guid.Empty || controllerId <= 0 ||
            string.IsNullOrWhiteSpace(snapshotName) || snapshotName is "." or ".." || snapshotName.Length > 255 ||
            !Regex.IsMatch(snapshotName, "^[A-Za-z0-9_.-]+$"))
            throw new InvalidDataException("Source manifest requires an exact VM, source path and safety snapshot identity.");
        string expectedHash = NativeVmdkQueueReceipt.Fingerprint(queue);
        string sourceBiosUuid = NativeVmwarePowerGuard.NormalizeBiosUuid(queue.Uuid);
        var db = store.Db;
        var target = await MigrationQueuedTargetResolver.ReadAsync(db, queue, ct);
        if (target.SelectedNetappVolumeId.HasValue)
        {
            var selected = await infrastructure.SelectedNetappVolumes.AsNoTracking()
                .SingleAsync(x => x.Id == target.SelectedNetappVolumeId.Value, ct);
            if (selected.Disabled == true || selected.NetappControllerId != controllerId ||
                !Guid.TryParse(selected.Uuid, out var configuredVolume) || configuredVolume != volumeUuid)
                throw new InvalidDataException("Manifest safety snapshot differs from the pinned ONTAP volume.");
        }
        var host = await infrastructure.ProxmoxHosts.AsNoTracking().SingleAsync(x => x.Id == target.ProxmoxHostId, ct);
        var cluster = await infrastructure.ProxmoxClusters.AsNoTracking().SingleAsync(x => x.Id == target.ClusterId, ct);
        // Exact created-snapshot existence is a safety proof, not supplementary
        // inventory. A missing/ambiguous/invalid snapshot remains a hard failure.
        Guid snapshotUuid = await RequireSnapshotAsync(ontap, volumeUuid, snapshotName, ct);
        string observedClusterUuid = "";
        string observedVmx = "";
        async Task<Manifest> CollectAsync()
        {
            if (host.ClusterId != target.ClusterId || string.IsNullOrWhiteSpace(host.HostAddress) ||
                string.IsNullOrWhiteSpace(host.Hostname) || host.Hostname.Length > 253 ||
                host.Hostname.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-')))
                throw new InvalidDataException("Source manifest requires the selected Proxmox node identity.");
            var user = BareProx.Services.ProxmoxSshAccess.Username(cluster);
            string password = encryption.Decrypt(cluster.PasswordHash);
            if (string.IsNullOrWhiteSpace(user) || (!cluster.UseSshKey && string.IsNullOrEmpty(password)))
                throw new InvalidDataException("Source manifest connection credentials are unavailable.");
            using var clusterReply = await ontap.GetAsync("cluster?fields=uuid", ct);
            clusterReply.EnsureSuccessStatusCode();
            using var clusterJson = JsonDocument.Parse(await clusterReply.Content.ReadAsStringAsync(ct));
            string clusterUuid = clusterJson.RootElement.GetProperty("uuid").GetString() ?? "";
            if (!Guid.TryParse(clusterUuid, out var parsedCluster) || parsedCluster == Guid.Empty)
                throw new InvalidDataException("Source manifest has no verified ONTAP cluster UUID.");
            observedClusterUuid = clusterUuid;
            using var ssh = new BareProx.Services.ProxmoxSshClient(host, cluster, encryption);
            ssh.ConnectionInfo.Timeout = TimeSpan.FromSeconds(20);
            ct.ThrowIfCancellationRequested();
            await ssh.ConnectAsync(ct);
            using (var command = ssh.CreateCommand(host.Hostname.Contains('.') ? "/bin/hostname -f" : "/bin/hostname -s"))
            {
                command.CommandTimeout = TimeSpan.FromSeconds(20);
                if (!string.Equals(command.Execute().Trim(), host.Hostname, StringComparison.OrdinalIgnoreCase) || command.ExitStatus != 0)
                    throw new InvalidDataException("Manifest reader connected to a different Proxmox node.");
            }
            using var sftp = new BareProx.Services.ProxmoxSftpClient(host, cluster, encryption);
            sftp.ConnectionInfo.Timeout = TimeSpan.FromSeconds(20);
            sftp.OperationTimeout = TimeSpan.FromSeconds(30);
            await sftp.ConnectAsync(ct);
            string mountInfo = ProxmoxMountInfoFetcher.ReadFromConnectedProxmox(ssh);
            var mounts = ProxmoxNfsMountEvidenceReader.Parse(mountInfo);
            var mount = ProxmoxNfsMountEvidenceReader.ResolveMount(mounts, queue.VmxPath);
            var map = await OntapNfsMountDiscovery.DiscoverAsync(ontap, clusterUuid,
                volumeUuid, mountInfo, queue.VmxPath, queue.VmxPath, ct);
            string snapshotRoot = mount.MountPoint + "/.snapshot/" + snapshotName;
            string SnapshotPath(string source)
            {
                ValidatePath(source);
                ProxmoxNfsMountEvidenceReader.RequireSourceDiskOnSameMount(mounts, mount, source);
                return snapshotRoot + source[mount.MountPoint.Length..];
            }
            string vmxSnapshot = SnapshotPath(queue.VmxPath);
            string vmx = NativeMigrationMetadata.ReadText(sftp, ssh, vmxSnapshot);
            var uuidMatch = Regex.Match(vmx, @"(?im)^\s*uuid\.bios\s*=\s*""([^""\r\n]+)""\s*$");
            string bios = sourceBiosUuid;
            if (!uuidMatch.Success || bios.Length != 32 || NativeVmwarePowerGuard.NormalizeBiosUuid(uuidMatch.Groups[1].Value) != bios)
                throw new InvalidDataException("Safety-snapshot VMX does not match the queued source BIOS UUID.");
            observedVmx = vmx;
            var files = new Dictionary<string, SourceFile>(StringComparer.Ordinal);
            var capturedAt = DateTime.UtcNow;
            void CheckBounds()
            {
                ct.ThrowIfCancellationRequested();
                if (DateTime.UtcNow - capturedAt > TimeSpan.FromMinutes(3) || files.Count >= MaxEntries)
                    throw new InvalidDataException("Source manifest exceeded its time or file-count limit; no partial recovery inventory was recorded.");
            }
            void Add(string source, bool listedRegularEntry = false)
            {
                CheckBounds();
                if (files.ContainsKey(source)) return;
                string physical = SnapshotPath(source);
                if (!listedRegularEntry) NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, physical);
                var attrs = sftp.GetAttributes(physical);
                if (attrs.Size < 0 || (!attrs.IsRegularFile && !attrs.IsDirectory))
                    throw new NotSupportedException("Source manifest cannot follow links or special files.");
                string relative = map.MapSourceFile(source);
                files.Add(source, new(source, relative, "./.snapshot/" + snapshotName + "/" + relative,
                    attrs.IsDirectory ? "Directory" : "File", attrs.IsDirectory ? 0 : attrs.Size, attrs.LastWriteTimeUtc));
            }
            void Walk(string directory, int depth)
            {
                CheckBounds();
                if (depth > 32) throw new InvalidDataException("Source VM directory nesting exceeds the manifest limit.");
                NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(ssh, SnapshotPath(directory));
                foreach (var entry in sftp.ListDirectory(SnapshotPath(directory)))
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.Name is "." or ".." or ".snapshot") continue;
                    if (entry.IsSymbolicLink || (!entry.IsDirectory && !entry.IsRegularFile))
                        throw new NotSupportedException("Source manifest found a symbolic link or special file; refusing an incomplete inventory.");
                    string source = directory + "/" + entry.Name;
                    Add(source, listedRegularEntry: true);
                    if (entry.IsDirectory) Walk(source, depth + 1);
                }
            }
            ValidatePath(queue.VmxPath);
            string directory = queue.VmxPath[..queue.VmxPath.LastIndexOf('/')];
            bool datastoreRoot = directory == mount.MountPoint;
            if (datastoreRoot)
                Add(queue.VmxPath); // Do not walk unrelated VMs at the datastore root.
            else
                Walk(directory, 0);
            var active = VmxActiveDiskReader.Read(vmx, queue.VmxPath);
            NativeQcow2QueuedDiskSourceParser.RequireExactSourceSet(
                NativeQcow2QueuedDiskSourceParser.Parse(queue.DisksJson), active.Select(x => x.ActiveDescriptorPath).ToArray());
            // Include attached disk files outside the VM directory without walking
            // another VM's directory. Only bounded descriptor text is read.
            foreach (var disk in active)
            {
                Add(disk.ActiveDescriptorPath);
                string descriptorText = NativeMigrationMetadata.ReadText(sftp, ssh, SnapshotPath(disk.ActiveDescriptorPath));
                var descriptor = VmdkDescriptorMetadataReader.Parse(descriptorText);
                if (descriptor.ParentCid is not null || !string.IsNullOrWhiteSpace(descriptor.ParentFileNameHint))
                    throw new NotSupportedException("Snapshot/delta VMDKs require a complete parent-chain inventory before revert can be supported.");
                foreach (var extent in descriptor.Extents.Where(x => x.Type != "ZERO"))
                {
                    string reference = extent.File;
                    if (string.IsNullOrWhiteSpace(reference) || reference.Contains('\\') || reference.Contains('\0'))
                        throw new InvalidDataException("VMDK extent reference is invalid.");
                    string path = reference.StartsWith('/') ? reference :
                        disk.ActiveDescriptorPath[..disk.ActiveDescriptorPath.LastIndexOf('/')] + "/" + reference;
                    // Resolve dot segments in-memory, then enforce the exact mount.
                    var parts = new List<string>();
                    foreach (string part in path.Split('/'))
                    {
                        if (part is "" or ".") continue;
                        if (part == "..") { if (parts.Count == 0) throw new InvalidDataException("Extent escapes source root."); parts.RemoveAt(parts.Count - 1); }
                        else parts.Add(part);
                    }
                    Add("/" + string.Join("/", parts));
                }
            }
            if (!files.ContainsKey(queue.VmxPath)) throw new InvalidDataException("Source inventory omitted the VMX file.");
            var collected = new Manifest(2, queue.Id, queue.VmId.Value, queue.Name ?? "", bios, expectedHash,
                queue.DisksJson, queue.NicsJson, queue.OutputDiskModeAtQueue, target.ClusterId, target.ProxmoxHostId,
                host.Hostname, controllerId, clusterUuid, volumeUuid, snapshotName, snapshotUuid, queue.VmxPath,
                vmx, Hash(vmx), DateTime.UtcNow,
                datastoreRoot
                    ? "Bounded immutable safety-snapshot inventory: VMX at datastore root plus attached VMDK descriptors/extents on the same verified volume. Datastore root was not recursively scanned; ancillary files and external ISO/media are not certified."
                    : "Immutable safety snapshot: VM directory recursively, plus attached VMDK descriptors/extents on the same verified volume. External ISO/media excluded. No guest-data file contents read.",
                files.Values.OrderBy(x => x.SourcePath, StringComparer.Ordinal).ToArray(),
                Complete: !datastoreRoot,
                UnavailableReason: datastoreRoot ? "DatastoreRootInventoryBounded" : null);
            string collectedPayload = JsonSerializer.Serialize(collected);
            if (Encoding.UTF8.GetByteCount(collectedPayload) > MaxJsonBytes)
                throw new InvalidDataException("Source manifest exceeds its database payload limit.");
            return collected;
        }
        Manifest manifest;
        try
        {
            manifest = await CollectAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (IsObservationFailure(error))
        {
            // This supplementary read-only inventory must not break the working
            // migration chain. Never claim complete recovery data on a denied
            // .snapshot view, timeout or unsupported inventory. Raw exception
            // messages may contain paths/credentials, so persist a fixed reason.
            manifest = new Manifest(2, queue.Id, queue.VmId.Value, queue.Name ?? "",
                sourceBiosUuid, expectedHash,
                queue.DisksJson, queue.NicsJson, queue.OutputDiskModeAtQueue,
                target.ClusterId, target.ProxmoxHostId, host.Hostname ?? "",
                controllerId, observedClusterUuid, volumeUuid, snapshotName,
                snapshotUuid, queue.VmxPath, observedVmx,
                observedVmx.Length == 0 ? "" : Hash(observedVmx), DateTime.UtcNow,
                "Read-only safety-snapshot inventory unavailable or incomplete. Files are not certified for a future revert.",
                Array.Empty<SourceFile>(), Complete: false,
                UnavailableReason: "ReadOnlyInventoryUnavailable");
        }
        ct.ThrowIfCancellationRequested();
        // Repeat the independent safety proof even when supplementary inventory
        // failed. Snapshot disappearance/identity change must not become a warning
        // that permits subsequent source preparation or import.
        if (await RequireSnapshotAsync(ontap, volumeUuid, snapshotName, ct) != snapshotUuid)
            throw new InvalidDataException("Safety snapshot identity changed during source inventory.");
        string payload = JsonSerializer.Serialize(manifest);
        // Database reads, exact queued identity checks and the transaction remain
        // outside the observation catch. Failure to persist is still fatal.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var current = await db.Set<MigrationQueueItem>().AsNoTracking().SingleAsync(x => x.Id == queue.Id, ct);
        if (NativeVmdkQueueReceipt.Fingerprint(current) != expectedHash || current.Status != queue.Status)
            throw new InvalidOperationException("Queued VM changed while recording its original source manifest.");
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queue.Id, ServerName = queue.Name, Utc = DateTime.UtcNow,
            Step = Step, Level = manifest.Complete ? "Info" : "Warning",
            Message = manifest.Complete
                ? $"Original VMX and {manifest.Files.Count(x => x.Kind == "File")} source files recorded from safety snapshot {snapshotName}; recovery metadata only."
                : manifest.UnavailableReason == "DatastoreRootInventoryBounded"
                    ? $"Original VMX and attached disk inventory recorded from safety snapshot {snapshotName}; datastore-root ancillary file coverage is incomplete. Migration continues with a warning; future full revert is not certified."
                    : $"Original source inventory is unavailable or incomplete for safety snapshot {snapshotName}. Migration continues with a warning; future revert is not certified.",
            DataJson = JsonSerializer.Serialize(new { SchemaVersion = 2, PayloadSha256 = Hash(payload), Manifest = manifest })
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private static bool IsObservationFailure(Exception error) => error is
        IOException or SshException or HttpRequestException or System.Net.Sockets.SocketException or
        JsonException or NotSupportedException or InvalidOperationException or
        ArgumentException or KeyNotFoundException or CryptographicException or
        TimeoutException or OperationCanceledException;

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static void ValidatePath(string path)
    {
        if (!path.StartsWith('/') || path.Length > 4096 || path.Contains('\\') || path.Any(char.IsControl) ||
            path.Split('/').Any(x => x is "." or ".." or ".snapshot"))
            throw new InvalidDataException("Noncanonical source inventory path.");
    }
    private static async Task<Guid> RequireSnapshotAsync(HttpClient ontap, Guid volume, string name, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 15; attempt++)
        {
            if (await FindSnapshotAsync(ontap, volume, name, ct) is Guid uuid)
                return uuid;
            if (attempt < 14)
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
        throw new InvalidDataException("Created safety snapshot is not visible by exact UUID/name; no new snapshot was submitted.");
    }

    internal static async Task<Guid?> FindSnapshotAsync(HttpClient ontap, Guid volume, string name, CancellationToken ct)
    {
        using var reply = await ontap.GetAsync($"storage/volumes/{volume:D}/snapshots?name={Uri.EscapeDataString(name)}&fields=uuid,name,state&max_records=2", ct);
        reply.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(ct));
        var records = json.RootElement.GetProperty("records");
        if (records.ValueKind != JsonValueKind.Array || records.GetArrayLength() > 1 ||
            (json.RootElement.TryGetProperty("_links", out var links) && links.TryGetProperty("next", out var next) && next.ValueKind != JsonValueKind.Null))
            throw new InvalidDataException("Safety snapshot lookup is ambiguous or incomplete.");
        if (records.GetArrayLength() == 1)
        {
            var record = records[0];
            if (record.GetProperty("name").GetString() != name || !Guid.TryParse(record.GetProperty("uuid").GetString(), out var uuid) || uuid == Guid.Empty ||
                (record.TryGetProperty("state", out var state) && state.GetString() is "invalid" or "partial"))
                throw new InvalidDataException("Safety snapshot identity/state cannot be verified.");
            return uuid;
        }
        return null;
    }
}
