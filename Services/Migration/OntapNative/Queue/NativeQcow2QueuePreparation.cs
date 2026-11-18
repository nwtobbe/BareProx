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

// BareProx — consolidated QCOW2 queued-workflow preparation and evidence.
// Namespaces and original declarations are preserved; no queue execution changes.


// ===== NativeQcow2QueueRequestBuilder.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Queue
{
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
using BareProx.Models;


public static class NativeQcow2QueueRequestBuilder
{
    private sealed record QueueDisk(string? Source, string? Storage, string? Bus, int? Index);
    private sealed record QueueNic(string? Model, string? Mac, string? Bridge, int? Vlan);
    public sealed record Prepared(
        IReadOnlyList<NativeQcow2AutomatedImportCoordinator.DiskRequest> Disks,
        IReadOnlyList<NativeQcow2ProxmoxVmCreator.Nic> Nics);

    /// <summary>
    /// Materializes native inputs from the existing queue JSON, using the
    /// FINAL powered-off VMX disk list as source. Source/destination ownership
    /// is supplied by an already verified ONTAP volume map, never guessed.
    /// </summary>
    public static Prepared Build(
        MigrationQueueItem queue,
        IReadOnlyList<VmxActiveDiskReader.ActiveDisk> poweredOffActiveDisks,
        string verifiedSourceDatastoreRoot,
        VerifiedOntapVolumePathMap verifiedVolumePaths,
        int confirmedOntapCloneBlockBytes,
        TimeSpan cloneJobTimeout,
        long maximumFallbackBytesPerDisk,
        Guid attemptId,
        Func<string, VerifiedOntapVolumePathMap>? verifiedStorageMap = null)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(poweredOffActiveDisks);
        ArgumentNullException.ThrowIfNull(verifiedVolumePaths);
        if (queue.VmId is null or <= 0 || attemptId == Guid.Empty ||
            maximumFallbackBytesPerDisk != 0)
            throw new InvalidDataException("Queue VMID or native clone eligibility invalid.");

        var serializer = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var disks = JsonSerializer.Deserialize<List<QueueDisk>>(queue.DisksJson, serializer) ??
            throw new InvalidDataException("Queue disk list missing.");
        var nics = JsonSerializer.Deserialize<List<QueueNic>>(queue.NicsJson, serializer) ??
            new List<QueueNic>();
        // Parse Source fields without the case-insensitive JSON deserializer's
        // ambiguity: repeated Source/source keys must be rejected.
        var queuedSourcePaths = NativeQcow2QueuedDiskSourceParser.Parse(queue.DisksJson);
        if (disks.Count != queuedSourcePaths.Length)
            throw new InvalidDataException("Queued disk source inventory is inconsistent.");
        NativeQcow2QueuedDiskSourceParser.RequireExactSourceSet(
            queuedSourcePaths,
            poweredOffActiveDisks.Select(x => x.ActiveDescriptorPath).ToArray());

        var activeByIdentity = poweredOffActiveDisks.ToDictionary(
            x => x.ActiveDescriptorPath, StringComparer.Ordinal);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<NativeQcow2AutomatedImportCoordinator.DiskRequest>();
        for (int index = 0; index < disks.Count; index++)
        {
            var q = disks[index];
            var diskId = queuedSourcePaths[index];
            if (!activeByIdentity.TryGetValue(diskId, out var active) ||
                !selected.Add(diskId))
                throw new InvalidDataException(
                    "Queued VMDK source path is not identical to the final VMware VMX disk.");
            var bus = (q.Bus ?? "").ToLowerInvariant();
            if (bus is not ("scsi" or "sata" or "virtio" or "ide") ||
                q.Index is null || string.IsNullOrWhiteSpace(q.Storage))
                throw new InvalidDataException("Unsupported queued target disk mapping.");
            NativeQcow2ProxmoxVmCreator.RequireSupportedDiskSlot(bus, q.Index.Value);
            var diskMap = verifiedStorageMap is null
                ? verifiedVolumePaths : verifiedStorageMap(q.Storage);
            if (diskMap is null || diskMap.VolumeUuid != verifiedVolumePaths.VolumeUuid)
                throw new InvalidDataException(
                    "Destination storage is not independently verified on the expected ONTAP volume.");
            _ = diskMap.MapSourceFile(active.ActiveDescriptorPath);

            var paths = NativeQcow2AttemptPaths.Create(queue.VmId.Value,
                index, q.Storage, attemptId);
            var descriptor = new NativeQcow2MigrationPipeline.Input(
                verifiedSourceDatastoreRoot, active.ActiveDescriptorPath,
                diskMap.VolumeUuid,
                diskMap.MapDestinationFile(paths.Partial),
                paths.Partial, paths.Published,
                confirmedOntapCloneBlockBytes, cloneJobTimeout);
            var publishedFilename = paths.Published[(paths.Published.LastIndexOf('/') + 1)..];
            result.Add(new NativeQcow2AutomatedImportCoordinator.DiskRequest(
                descriptor, new NativeQcow2ProxmoxVmCreator.ConvertedDisk(
                    q.Storage, publishedFilename, bus, q.Index.Value),
                maximumFallbackBytesPerDisk));
        }
        if (selected.Count != poweredOffActiveDisks.Count)
            throw new InvalidDataException("An active VMware disk was not mapped.");
        return new Prepared(result,
            nics.Select(n => new NativeQcow2ProxmoxVmCreator.Nic(
                n.Model ?? "virtio", n.Mac, n.Bridge, n.Vlan)).ToArray());
    }
    // Full, case-sensitive descriptor paths are authoritative. Never
    // collapse source identity to a filename or remove a delta suffix.
}
}

// ===== NativeQcow2QueuedWorkflowRequestFactory.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Queue
{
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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// Materializes fully queue-bound Windows/Linux native workflow inputs.
/// Never guesses VMware disk/NIC identity or ONTAP volume ownership from
/// caller strings. Uses independently authenticated VMware, ONTAP and
/// read-only Proxmox NFS mount evidence. No VMware shutdown, GuestPrep,
/// snapshot, clone, new destination file or NFS mount is performed here.
/// Native execution requires the persisted feature selection, exclusive
/// queue route and independently verified source, guest and storage proofs.
/// </summary>
public sealed class NativeQcow2QueuedWorkflowRequestFactory
{
    public sealed class WindowsRequest : IDisposable
    {
        public WindowsRequest(NativeQcow2ExclusiveNativeWorkflow.Windows workflow,
            HttpClientHandler signedUploadHandler)
        {
            Workflow = workflow;
            _signedUploadHandler = signedUploadHandler;
        }
        private readonly HttpClientHandler _signedUploadHandler;
        public NativeQcow2ExclusiveNativeWorkflow.Windows Workflow { get; }
        public void Dispose() => _signedUploadHandler.Dispose();
    }

    public sealed class LinuxRequest : IDisposable
    {
        public LinuxRequest(NativeQcow2ExclusiveNativeWorkflow.Linux workflow,
            HttpClientHandler signedTransferHandler)
        {
            Workflow = workflow;
            _signedTransferHandler = signedTransferHandler;
        }

        private readonly HttpClientHandler _signedTransferHandler;
        public NativeQcow2ExclusiveNativeWorkflow.Linux Workflow { get; }
        public void Dispose() => _signedTransferHandler.Dispose();
    }

    private readonly DbContext _db;
    private readonly NativeQcow2QueuedSourceEvidenceService _sources;
    private readonly NativeQcow2QueuedTargetEvidenceService _targets;
    private readonly NativeQcow2QueuedMountEvidenceService _mounts;
    private readonly NativeQcow2QueuedGuestCredentialService _credentials;
    private readonly VCenterSettingsStore _vcenter;
    private readonly IWebHostEnvironment _environment;

    public NativeQcow2QueuedWorkflowRequestFactory(
        MigrationStoreDbContext store,
        NativeQcow2QueuedSourceEvidenceService sources,
        NativeQcow2QueuedTargetEvidenceService targets,
        NativeQcow2QueuedMountEvidenceService mounts,
        NativeQcow2QueuedGuestCredentialService credentials,
        VCenterSettingsStore vcenter,
        IWebHostEnvironment environment)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
        _mounts = mounts ?? throw new ArgumentNullException(nameof(mounts));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _vcenter = vcenter ?? throw new ArgumentNullException(nameof(vcenter));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
    }

    private sealed record Prepared(
        NativeQcow2ExclusiveNativeWorkflow.Common Common,
        NativeQcow2QueuedSourceEvidenceService.Evidence Source,
        MigrationSelection Settings,
        string GuestUsername, string GuestPassword);

    private async Task<Prepared> PrepareAsync(
        int queueId, Guid attemptId, bool windows, CancellationToken ct)
    {
        if (queueId <= 0 || attemptId == Guid.Empty)
            throw new InvalidDataException("A unique native dispatch attempt is required.");

        var queued = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        if (queued.Status != "AutomationPending" ||
            !queued.NativeQcow2SelectedAtQueue ||
            queued.MigrationSelectionIdAtQueue is not > 0)
            throw new InvalidDataException(
                "Native source request must refer to an untouched native-selected queue.");

        var source = await _sources.ObserveAsync(queueId, ct).ConfigureAwait(false);
        var target = await _targets.VerifyAsync(queueId, ct).ConfigureAwait(false);
        var mount = await _mounts.VerifyAsync(queueId, attemptId, ct)
            .ConfigureAwait(false);
        var credentials = await _credentials.ReadAsync(queueId, ct)
            .ConfigureAwait(false);
        var settings = await _db.Set<MigrationSelection>().AsNoTracking()
            .SingleAsync(x => x.Id == queued.MigrationSelectionIdAtQueue.Value, ct)
            .ConfigureAwait(false);

        if (source.QueueId != queueId ||
            target.QueueId != queueId ||
            mount.QueueId != queueId || mount.AttemptId != attemptId ||
            source.MigrationSelectionId != settings.Id ||
            target.MigrationSelectionId != settings.Id ||
            source.Vmid != target.Vmid || queued.VmId != target.Vmid ||
            target.ClusterId != settings.ClusterId ||
            target.ProxmoxHostId != settings.ProxmoxHostId ||
            target.SelectedVolumeId != settings.SelectedNetappVolumeId ||
            target.OntapVolumeUuid != mount.VolumeUuid ||
            !string.Equals(source.VmxPath, queued.VmxPath, StringComparison.Ordinal) ||
            !string.Equals(mount.ActualProxmoxNode,
                target.ConfiguredProxmoxNode, StringComparison.Ordinal) ||
            source.SourceMacsInVmxOrder.Length !=
                source.DestinationNicsInVmxOrder.Length ||
            source.ActiveVmdkPaths.Length == 0)
            throw new InvalidDataException(
                "Native request's queued source, observed VMware/ONTAP target and NFS mapping disagree.");
        if (settings.GuestPrepTimeoutMinutes is < 2 or > 120 ||
            settings.VmwareShutdownTimeoutMinutes is < 2 or > 120 ||
            settings.GuestAgentStartupTimeoutMinutes is < 5 or > 180 ||
            settings.GuestVerificationTimeoutMinutes is < 5 or > 180)
            throw new InvalidDataException(
                "Native migration timeout settings are not valid for a bounded guest cutover.");

        // NFS mount paths originate in the actual Proxmox kernel mountinfo.
        // The selected volume and cluster UUIDs came from authenticated
        // ONTAP REST, never from browser or a storage name heuristic.
        var options = new NativeQcow2CutoverService.Options(
            VerifiedProxmoxNode: mount.ActualProxmoxNode,
            AbsoluteVmxPathOnProxmox: source.VmxPath,
            SourceDatastoreRoot: mount.SourceDatastoreRoot,
            OntapClusterIdentity: target.OntapClusterUuid.ToString("D"),
            ExpectedOntapVolumeUuid: target.OntapVolumeUuid,
            CloneBlockBytes: OntapSubfileCloneClient.FileCloneBlockBytes,
            PerCloneJobTimeout: TimeSpan.FromMinutes(30),
            MaximumFallbackBytesPerDisk: 0,
            AttemptId: attemptId,
            UseNativeCloneOperationalProof: true,
            VerifyWindowsFirstBoot: windows,
            VerifyLinuxBoot: !windows);

        var common = new NativeQcow2ExclusiveNativeWorkflow.Common(
            QueueId: queueId,
            AttemptId: attemptId,
            ConfiguredOntapControllerId: target.OntapControllerId,
            ExactVcenterVmId: source.ExactVcenterVmId,
            ExpectedSourceBiosUuid: source.BiosUuid,
            IndependentlyVerifiedSourceMacs: source.SourceMacsInVmxOrder,
            ExpectedTargetNics: source.DestinationNicsInVmxOrder,
            NativeOptions: options,
            GuestAgentStartupTimeout: TimeSpan.FromMinutes(
                settings.GuestAgentStartupTimeoutMinutes),
            NetworkVerificationTimeout: TimeSpan.FromMinutes(
                settings.GuestVerificationTimeoutMinutes));

        return new Prepared(common, source, settings,
            credentials.Username, credentials.Password);
    }

    public async Task<WindowsRequest> PrepareWindowsAsync(
        int queueId, Guid attemptId, CancellationToken ct)
    {
        var prepared = await PrepareAsync(queueId, attemptId, windows: true, ct)
            .ConfigureAwait(false);
        var webroot = _environment.WebRootPath;
        if (string.IsNullOrWhiteSpace(webroot) ||
            !Path.IsPathFullyQualified(webroot))
            throw new InvalidOperationException(
                "Native Windows GuestPrep requires a configured absolute BareProx wwwroot.");
        var config = await _vcenter.ReadAsync(ct).ConfigureAwait(false);
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false,
            PreAuthenticate = false
        };
        // This is the only supported opt-out of certificate validation:
        // an existing explicit administrator vCenter setting, not a
        // browser-supplied arbitrary handler or host-scoped exception.
        if (config.AllowUntrustedCertificate)
            handler.ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        try
        {
            var input = new NativeQcow2ExclusiveNativeWorkflow.Windows(
                Source: prepared.Common,
                SignedTransferHandler: handler,
                GuestUsername: prepared.GuestUsername,
                GuestPassword: prepared.GuestPassword,
                TrustedWebRootPath: webroot,
                // The workflow obtains the definitive build and VMX
                // NICs through live independent attestation itself.
                IndependentlyVerifiedWindowsRelease: "",
                VerifiedSourceVmxNics: prepared.Source.SourceVmxNicsInOrder,
                GuestPrepTimeout: TimeSpan.FromMinutes(
                    prepared.Settings.GuestPrepTimeoutMinutes),
                VmwareShutdownTimeout: TimeSpan.FromMinutes(
                    prepared.Settings.VmwareShutdownTimeoutMinutes));
            return new WindowsRequest(input, handler);
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }

    public async Task<LinuxRequest> PrepareLinuxAsync(
        int queueId, Guid attemptId, CancellationToken ct)
    {
        var prepared = await PrepareAsync(queueId, attemptId, windows: false, ct)
            .ConfigureAwait(false);
        // Linux privilege eligibility is independently attested in the
        // native workflow and rechecked before Guest Prep and shutdown.
        // The queued identity may be root or an authorized sudo account.
        if (!NativeLinuxGuestSudoPolicy.IsValidUsername(prepared.GuestUsername))
            throw new InvalidDataException(
                "Native Linux preparation requires a valid queued Linux account.");
        var source = prepared.Source;
        var guestPrep = new NativeQcow2LinuxGuestPreparationService.Request(
            source.ExactVcenterVmId, source.BiosUuid,
            prepared.GuestUsername, prepared.GuestPassword,
            source.DestinationNicsInVmxOrder.Select(x =>
                new NativeQcow2LinuxGuestPreparationService.ExpectedNic(x.MacAddress))
                .ToArray(),
            TimeSpan.FromMinutes(prepared.Settings.GuestPrepTimeoutMinutes),
            source.SourceMacsInVmxOrder.Select(x =>
                new NativeQcow2LinuxGuestPreparationService.ExpectedNic(x))
                .ToArray());
        var webroot = _environment.WebRootPath;
        if (string.IsNullOrWhiteSpace(webroot) ||
            !Path.IsPathFullyQualified(webroot))
            throw new InvalidOperationException(
                "Native Linux offline GuestPrep requires a configured absolute BareProx wwwroot.");

        // Keep signed VMware Guest Operations URLs isolated from vCenter's
        // authenticated HTTP session. The only TLS opt-out is the explicit
        // administrator-controlled vCenter setting.
        var config = await _vcenter.ReadAsync(ct).ConfigureAwait(false);
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false,
            PreAuthenticate = false
        };
        try
        {
            if (config.AllowUntrustedCertificate)
                handler.ServerCertificateCustomValidationCallback =
                    HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            NativeWindowsSignedGuestTransferPolicy.Require(
                handler, config.AllowUntrustedCertificate);

            var input = new NativeQcow2ExclusiveNativeWorkflow.Linux(
                Source: prepared.Common,
                GuestPreparation: guestPrep,
                ShutdownGuestUsername: prepared.GuestUsername,
                ShutdownGuestPassword: prepared.GuestPassword,
                VmwareShutdownTimeout: TimeSpan.FromMinutes(
                    prepared.Settings.VmwareShutdownTimeoutMinutes),
                SignedTransferHandler: handler,
                TrustedWebRootPath: webroot,
                AllowUntrustedCertificate: config.AllowUntrustedCertificate);
            return new LinuxRequest(input, handler);
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }
}
}

// ===== NativeQcow2QueuedWorkflowInputsFactory.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Queue
{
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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// Assemble native worker inputs from the saved credentials and independently
/// verified VMware/ONTAP identity. The execution workflow attests the guest OS
/// on its own session. The caller disposes the prepared transfer transport.
/// </summary>
public sealed class NativeQcow2QueuedWorkflowInputsFactory
{
    public sealed class Prepared : IAsyncDisposable
    {
        private readonly HttpClientHandler _transfer;

        internal Prepared(
            HttpClientHandler transfer,
            NativeQcow2ExclusiveNativeWorkflow.Windows? windows,
            NativeQcow2ExclusiveNativeWorkflow.Linux? linux)
        {
            _transfer = transfer;
            Windows = windows;
            Linux = linux;
        }

        public NativeQcow2ExclusiveNativeWorkflow.Windows? Windows { get; }
        public NativeQcow2ExclusiveNativeWorkflow.Linux? Linux { get; }

        public ValueTask DisposeAsync()
        {
            _transfer.Dispose();
            return ValueTask.CompletedTask;
        }

        public override string ToString() =>
            "[queue-bound native workflow inputs; credentials redacted]";
    }

    private readonly DbContext _db;
    private readonly NativeQcow2QueuedNativeOptionsFactory _options;
    private readonly NativeQcow2QueuedGuestCredentialService _credentials;
    private readonly VCenterSettingsStore _vcenterSettings;
    private readonly IWebHostEnvironment _host;

    public NativeQcow2QueuedWorkflowInputsFactory(
        MigrationStoreDbContext store,
        NativeQcow2QueuedNativeOptionsFactory options,
        NativeQcow2QueuedGuestCredentialService credentials,
        VCenterSettingsStore vcenterSettings,
        IWebHostEnvironment host)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _vcenterSettings = vcenterSettings ??
            throw new ArgumentNullException(nameof(vcenterSettings));
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public Task<Prepared> BuildWindowsAsync(
        int queueId, Guid attemptId, CancellationToken ct) =>
        BuildAsync(queueId, attemptId,
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows, ct);

    internal Task<Prepared> BuildWindowsAsync(
        int queueId, Guid attemptId, CancellationToken ct,
        NativeQcow2QueuedSourceEvidenceService.Evidence observedSource) =>
        BuildAsync(queueId, attemptId,
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows, ct, observedSource);

    public Task<Prepared> BuildLinuxAsync(
        int queueId, Guid attemptId, CancellationToken ct) =>
        BuildAsync(queueId, attemptId,
            NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux, ct);

    private async Task<Prepared> BuildAsync(
        int queueId, Guid attemptId,
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily candidate,
        CancellationToken ct,
        NativeQcow2QueuedSourceEvidenceService.Evidence? observedSource = null)
    {
        var request = await _options.BuildAsync(queueId, attemptId, candidate, ct, observedSource)
            .ConfigureAwait(false);
        var guest = await _credentials.ReadAsync(queueId, ct).ConfigureAwait(false);
        // Keep the original queued guest identity. Linux OS attestation
        // independently verifies root or existing non-interactive sudo
        // (including password-required sudo) before a native reservation.
        if (candidate == NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux &&
            !NativeLinuxGuestSudoPolicy.IsValidUsername(guest.Username))
            throw new InvalidDataException(
                "Linux-native Guest Operations require a valid queued Linux account.");

        var selected = await _db.Set<MigrationSelection>().AsNoTracking()
            .SingleAsync(x => x.Id == request.Source.MigrationSelectionId, ct)
            .ConfigureAwait(false);
        HttpClientHandler? transfer = null;
        try
        {
            var shutdown = TimeSpan.FromMinutes(
                Math.Clamp(selected.VmwareShutdownTimeoutMinutes, 2, 120));
            if (candidate == NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows)
            {
                if (string.IsNullOrWhiteSpace(_host.WebRootPath) ||
                    request.Source.SourceVmxNicsInOrder.Length == 0)
                    throw new InvalidOperationException(
                        "Native Windows GuestPrep payload or VMX NIC inventory is unavailable.");

                // The configured vCenter certificate preference also covers
                // signed VMware Guest Operations URLs. Keep this a separate
                // client with NO vCenter session header/cookies/credentials or
                // automatic redirects, regardless of the TLS preference.
                var vcenter = await _vcenterSettings.ReadAsync(ct)
                    .ConfigureAwait(false);
                transfer = new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    PreAuthenticate = false,
                    UseDefaultCredentials = false
                };
                if (vcenter.AllowUntrustedCertificate)
                    transfer.ServerCertificateCustomValidationCallback =
                        HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
                NativeWindowsSignedGuestTransferPolicy.Require(
                    transfer, vcenter.AllowUntrustedCertificate);
                var windows = new NativeQcow2ExclusiveNativeWorkflow.Windows(
                    request.Common, transfer,
                    guest.Username, guest.Password, _host.WebRootPath,
                    IndependentlyVerifiedWindowsRelease: "",
                    VerifiedSourceVmxNics: request.Source.SourceVmxNicsInOrder,
                    GuestPrepTimeout: TimeSpan.FromMinutes(Math.Clamp(selected.GuestPrepTimeoutMinutes, 5, 120)),
                    VmwareShutdownTimeout: shutdown, AllowUntrustedCertificate: vcenter.AllowUntrustedCertificate);
                return new Prepared(transfer, windows, null);
            }

            if (string.IsNullOrWhiteSpace(_host.WebRootPath))
                throw new InvalidOperationException(
                    "Native Linux offline GuestPrep needs the trusted local wwwroot path.");
            // Offline QGA bundles must travel through the independently isolated
            // signed VMware Guest Operations transport; no guest Internet needed.
            var linuxVcenter = await _vcenterSettings.ReadAsync(ct).ConfigureAwait(false);
            transfer = new HttpClientHandler
            {
                AllowAutoRedirect = false, UseCookies = false,
                PreAuthenticate = false, UseDefaultCredentials = false
            };
            if (linuxVcenter.AllowUntrustedCertificate)
                transfer.ServerCertificateCustomValidationCallback =
                    HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            NativeWindowsSignedGuestTransferPolicy.Require(
                transfer, linuxVcenter.AllowUntrustedCertificate);

            var linuxGuest = new NativeQcow2LinuxGuestPreparationService.Request(
                request.Common.ExactVcenterVmId, request.Common.ExpectedSourceBiosUuid,
                guest.Username, guest.Password,
                request.Common.ExpectedTargetNics.Select(x =>
                    new NativeQcow2LinuxGuestPreparationService.ExpectedNic(x.MacAddress))
                    .ToArray(),
                TimeSpan.FromMinutes(Math.Clamp(selected.GuestPrepTimeoutMinutes, 5, 120)),
                request.Common.IndependentlyVerifiedSourceMacs.Select(x =>
                    new NativeQcow2LinuxGuestPreparationService.ExpectedNic(x))
                    .ToArray());
            var linux = new NativeQcow2ExclusiveNativeWorkflow.Linux(
                request.Common, linuxGuest,
                guest.Username, guest.Password, shutdown,
                transfer, _host.WebRootPath, linuxVcenter.AllowUntrustedCertificate);
            return new Prepared(transfer, null, linux);
        }
        catch
        {
            transfer?.Dispose();
            throw;
        }
    }
}
}

// ===== NativeQcow2QueuedNativeOptionsFactory.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Queue
{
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
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// Builds the native OS-neutral workflow request exclusively from the
/// originally pinned queue target and current read-only VMware, ONTAP and
/// Proxmox NFS evidence. Guest OS family is an UNTRUSTED candidate until
/// NativeQcow2GuestOsAttestationService executes an independent read-only
/// guest probe before durable reservation. Does not perform cutover.
/// </summary>
public sealed class NativeQcow2QueuedNativeOptionsFactory
{
    public sealed record Prepared(
        NativeQcow2ExclusiveNativeWorkflow.Common Common,
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily CandidateFamily,
        NativeQcow2QueuedSourceEvidenceService.Evidence Source,
        NativeQcow2QueuedTargetEvidenceService.Evidence Target,
        NativeQcow2QueuedMountEvidenceService.Evidence Mount);

    private readonly DbContext _db;
    private readonly NativeQcow2QueuedSourceEvidenceService _sources;
    private readonly NativeQcow2QueuedTargetEvidenceService _targets;
    private readonly NativeQcow2QueuedMountEvidenceService _mounts;

    public NativeQcow2QueuedNativeOptionsFactory(
        MigrationStoreDbContext store,
        NativeQcow2QueuedSourceEvidenceService sources,
        NativeQcow2QueuedTargetEvidenceService targets,
        NativeQcow2QueuedMountEvidenceService mounts)
    {
        _db = (store ?? throw new ArgumentNullException(nameof(store))).Db;
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
        _mounts = mounts ?? throw new ArgumentNullException(nameof(mounts));
    }

    public Task<Prepared> BuildAsync(
        int queueId, Guid attemptId,
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily candidateFamily,
        CancellationToken ct) =>
        BuildAsync(queueId, attemptId, candidateFamily, ct, null);

    internal async Task<Prepared> BuildAsync(
        int queueId, Guid attemptId,
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily candidateFamily,
        CancellationToken ct, NativeQcow2QueuedSourceEvidenceService.Evidence? observedSource)
    {
        if (queueId <= 0 || attemptId == Guid.Empty ||
            candidateFamily is not (
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows or
                NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux))
            throw new InvalidDataException(
                "Native attempt needs an exact queue, unique attempt and an OS candidate.");

        // The Windows worker can pass the inventory it just verified. Its
        // workflow revalidates the source before attesting the guest build.
        var source = observedSource ??
            await _sources.ObserveAsync(queueId, ct).ConfigureAwait(false);
        if (source.QueueId != queueId || source.CandidateFamily != candidateFamily)
            throw new InvalidDataException(
                "Native guest-family candidate differs from the verified source VMware VMX inventory.");
        var target = await _targets.VerifyAsync(queueId, ct).ConfigureAwait(false);
        var mounts = await _mounts.VerifyAsync(queueId, attemptId, ct).ConfigureAwait(false);
        var queue = await _db.Set<MigrationQueueItem>().AsNoTracking()
            .SingleAsync(x => x.Id == queueId, ct).ConfigureAwait(false);
        var settings = await _db.Set<MigrationSelection>().AsNoTracking()
            .SingleAsync(x => x.Id == source.MigrationSelectionId, ct)
            .ConfigureAwait(false);
        if (queue.Status != "AutomationPending" ||
            !queue.NativeQcow2SelectedAtQueue ||
            queue.VmId != source.Vmid || queue.VmId != target.Vmid ||
            queue.Id != mounts.QueueId ||
            mounts.AttemptId != attemptId ||
            source.QueueId != target.QueueId ||
            source.MigrationSelectionId != settings.Id ||
            target.MigrationSelectionId != settings.Id ||
            queue.MigrationSelectionIdAtQueue != settings.Id ||
            queue.ClusterIdAtQueue != target.ClusterId ||
            queue.ProxmoxHostIdAtQueue != target.ProxmoxHostId ||
            queue.StorageIdentifierAtQueue != target.StorageIdentifier ||
            queue.SelectedNetappVolumeIdAtQueue != target.SelectedVolumeId ||
            source.ActiveVmdkPaths.Length == 0 ||
            source.SourceMacsInVmxOrder.Length == 0 ||
            source.SourceMacsInVmxOrder.Length !=
                source.DestinationNicsInVmxOrder.Length ||
            mounts.VolumeUuid != target.OntapVolumeUuid ||
            !string.Equals(mounts.ActualProxmoxNode,
                target.ConfiguredProxmoxNode, StringComparison.Ordinal) ||
            !string.Equals(queue.VmxPath, source.VmxPath,
                StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(mounts.SourceDatastoreRoot))
            throw new InvalidDataException(
                "Queued source/target identity changed during native input attestation.");

        var options = new NativeQcow2CutoverService.Options(
            VerifiedProxmoxNode: target.ConfiguredProxmoxNode,
            AbsoluteVmxPathOnProxmox: source.VmxPath,
            SourceDatastoreRoot: mounts.SourceDatastoreRoot,
            OntapClusterIdentity: target.OntapClusterUuid.ToString("D"),
            ExpectedOntapVolumeUuid: target.OntapVolumeUuid,
            CloneBlockBytes: OntapSubfileCloneClient.FileCloneBlockBytes,
            PerCloneJobTimeout: TimeSpan.FromMinutes(30),
            MaximumFallbackBytesPerDisk: 0,
            AttemptId: attemptId,
            UseNativeCloneOperationalProof: true,
            VerifyWindowsFirstBoot:
                candidateFamily == NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows,
            VerifyLinuxBoot:
                candidateFamily == NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux,
            // Parallel native batches reserve MaxParallelCutovers for whole
            // VMs and process each VM's disks serially. Preserve the existing
            // per-disk setting for the sequential compatibility path.
            MaximumParallelDiskConversions: await _db.Set<MigrationQueueLog>().AnyAsync(x =>
                x.ItemId == queueId && x.Step == NativeParallelOwnership.AdmissionStep, ct)
                ? 1 : Math.Clamp(settings.MaxParallelCutovers, 1, 8));

        var common = new NativeQcow2ExclusiveNativeWorkflow.Common(
            QueueId: queue.Id,
            AttemptId: attemptId,
            ConfiguredOntapControllerId: target.OntapControllerId,
            ExactVcenterVmId: source.ExactVcenterVmId,
            ExpectedSourceBiosUuid: source.BiosUuid,
            IndependentlyVerifiedSourceMacs: source.SourceMacsInVmxOrder,
            ExpectedTargetNics: source.DestinationNicsInVmxOrder,
            NativeOptions: options,
            GuestAgentStartupTimeout:
                TimeSpan.FromMinutes(Math.Clamp(settings.GuestAgentStartupTimeoutMinutes, 5, 180)),
            NetworkVerificationTimeout:
                TimeSpan.FromMinutes(Math.Clamp(settings.GuestVerificationTimeoutMinutes, 5, 180)));

        // Returning this in-memory, read-only snapshot is not a reservation.
        // The exclusive workflow still requires a fresh Guest Operations OS
        // attestation, durable route receipt and its one-way shutdown owner.
        return new Prepared(common, candidateFamily, source, target, mounts);
    }
}
}

// ===== NativeQcow2QueuedWorkflowRequestService.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Queue
{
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
using System.Threading;
using System.Threading.Tasks;


/// <summary>
/// The eventual single automated dispatcher calls only this owner-bound
/// adapter. It delegates guest credential, current hardware, ONTAP/NFS,
/// destination NIC and live OS attestation to the canonical input factory.
/// OS candidates are not accepted as proof: guest process attestation occurs
/// before the native workflow's irreversible route reservation.
/// Neither this service nor its factory creates another queue runner.
/// </summary>
public sealed class NativeQcow2QueuedWorkflowRequestService
{
    private readonly NativeQcow2QueuedWorkflowInputsFactory _inputs;
    private readonly NativeQcow2ExclusiveNativeWorkflow _workflow;

    public NativeQcow2QueuedWorkflowRequestService(
        NativeQcow2QueuedWorkflowInputsFactory inputs,
        NativeQcow2ExclusiveNativeWorkflow workflow)
    {
        _inputs = inputs ?? throw new ArgumentNullException(nameof(inputs));
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
    }

    public async Task<NativeQcow2MigrationExecutionFlow.Completed> ExecuteQueuedAsync(
        int queueId, Guid attemptId,
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily candidateFamily,
        CancellationToken ct)
    {
        if (queueId <= 0 || attemptId == Guid.Empty)
            throw new InvalidDataException(
                "A unique native queued migration attempt is required.");

        switch (candidateFamily)
        {
            case NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows:
            {
                // Keep the signed-upload transport through the final stage.
                // The workflow performs the live Windows build check.
                await using var prepared = await _inputs.BuildWindowsAsync(
                    queueId, attemptId, ct).ConfigureAwait(false);
                var windows = prepared.Windows ?? throw new InvalidDataException(
                    "Native Windows inputs are unavailable.");
                return await _workflow.ExecuteWindowsAsync(windows, ct)
                    .ConfigureAwait(false);
            }
            case NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux:
            {
                await using var prepared = await _inputs.BuildLinuxAsync(
                    queueId, attemptId, ct).ConfigureAwait(false);
                var linux = prepared.Linux ?? throw new InvalidDataException(
                    "Native Linux inputs were not attested.");
                return await _workflow.ExecuteLinuxAsync(linux, ct)
                    .ConfigureAwait(false);
            }
            default:
                throw new NotSupportedException(
                    "Only native Windows/Linux with verified guest OS proof are supported.");
        }
    }
}
}
