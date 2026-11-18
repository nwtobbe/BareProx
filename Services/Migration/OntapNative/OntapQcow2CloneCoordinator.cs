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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// High-level storage-first orchestrator. The caller must supply a verified and
/// stable source chain and a unique, initially empty staging file on the same
/// ONTAP volume. This component does not change VMware snapshots or source files.
/// The staging file remains unpublished after failure.
/// </summary>
public sealed class OntapQcow2CloneCoordinator
{
    private readonly OntapSubfileCloneClient _clone;
    private const int MaximumCloneRangesPerRequest = 32;
    private readonly int _ontapBlockBytes;

    public OntapQcow2CloneCoordinator(OntapSubfileCloneClient clone, int confirmedBlockBytes)
    {
        _clone = clone ?? throw new ArgumentNullException(nameof(clone));
        if (confirmedBlockBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(confirmedBlockBytes));
        _ontapBlockBytes = confirmedBlockBytes;
    }

    public sealed record Result(
        long VirtualBytes, long ImageBytes, long ClonedBytes,
        long ExplicitFallbackBytes, int CloneCalls, string? SourceMetadataSha256 = null,
        NativeQcow2OperationalProof.Receipt? OperationalProof = null);

    /// <param name="openStaging">Open a unique empty QCOW2 partial file for create/write.
    /// ONTAP must see exactly this same file at its volume-relative path.</param>
    /// <param name="resolvePhysicalOntapPath">Must validate physical source file
    /// ownership and ensure the same ONTAP volume, not just rewrite strings.</param>
    /// <param name="assertSourceUnchanged">Must verify powered-off VM and pinned chain.</param>
    /// <param name="applyFallback">Writes physically incompatible guest ranges to
    /// the allocated QCOW2 *data* offsets only, without modifying metadata.</param>
    /// <param name="verify">Validate QCOW2 image and source-equivalent contents before publication.</param>
    /// <param name="publish">Atomically expose the completed QCOW2 without overwriting another VM.</param>
    public async Task<Result> ConvertAsync(
        IReadOnlyList<VmdkLayerMetadata> baseToActiveChain,
        Func<Stream> openStaging,
        Guid commonOntapVolumeUuid,
        string destinationVolumeRelativePath,
        Func<string, string> resolvePhysicalOntapPath,
        Func<CancellationToken, Task> assertSourceUnchanged,
        Func<IReadOnlyList<Qcow2CloneRangePlanner.PlacedExtent>, CancellationToken, Task>? applyFallback,
        Func<Qcow2StandaloneMetadataWriter.Layout, NativeQcow2OperationalProof.Receipt, CancellationToken, Task> verify,
        Func<CancellationToken, Task> publish,
        Func<CancellationToken, Task> checkSourcePowerAndVmx,
        TimeSpan cloneTimeout,
        CancellationToken ct,
        Func<long, long, int, CancellationToken, Task>? onCloneProgress = null)
    {
        ArgumentNullException.ThrowIfNull(openStaging);
        ArgumentNullException.ThrowIfNull(resolvePhysicalOntapPath);
        ArgumentNullException.ThrowIfNull(assertSourceUnchanged);
        ArgumentNullException.ThrowIfNull(checkSourcePowerAndVmx);
        ArgumentNullException.ThrowIfNull(verify);
        ArgumentNullException.ThrowIfNull(publish);
        if (applyFallback is not null)
            throw new NotSupportedException("SFTP disk-data fallback callbacks are not supported.");
        if (commonOntapVolumeUuid == Guid.Empty || string.IsNullOrWhiteSpace(destinationVolumeRelativePath))
            throw new ArgumentException("Validated common ONTAP destination identity required.");
        if (cloneTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(cloneTimeout),
                "ONTAP clone timeout must be positive.");
        ct.ThrowIfCancellationRequested();
        // Whole-conversion time includes source recheck and large metadata
        // mapping/layout work, not only ONTAP jobs and SFTP fallback.
        var conversionWatch = Stopwatch.StartNew();
        await assertSourceUnchanged(ct).ConfigureAwait(false);
        var metadataWatch = Stopwatch.StartNew();

        var resolved = VmdkFlatExtentResolver.Resolve(baseToActiveChain);
        var virtualSize = baseToActiveChain[0].VirtualSizeBytes;
        var clusters = Qcow2PhysicalPlacementService.SelectDataClusters(resolved, virtualSize);
        // A bad physical source map should fail before creating a potentially
        // huge QCOW2 staging inode or making any storage API request.
        foreach (var extent in resolved)
        {
            if (extent.Kind != ResolvedExtentKind.Data)
                continue;
            if (extent.GuestOffset < 0 || extent.SourceFileOffset < 0 ||
                extent.Length <= 0 || string.IsNullOrWhiteSpace(extent.SourceFilePath) ||
                extent.SourceFileOffset > long.MaxValue - extent.Length)
                throw new InvalidDataException(
                    "Resolved VMware disk contains an invalid physical source interval.");
        }

        Qcow2StandaloneMetadataWriter.Layout layout;
        using (var target = openStaging())
        {
            if (target.Length != 0)
                throw new InvalidOperationException("QCOW2 partial file is not new and empty.");
            layout = Qcow2StandaloneMetadataWriter.Create(target, virtualSize, clusters);
        }

        var placements = Qcow2PhysicalPlacementService.BuildPlacements(
            resolved, layout, resolvePhysicalOntapPath);
        var plan = Qcow2CloneRangePlanner.Build(placements, _ontapBlockBytes);
        Qcow2CloneCoverageLedger.Validate(placements, plan);
        if (plan.FallbackBytes != 0)
            throw new NotSupportedException(
                $"ONTAP cannot clone {plan.FallbackBytes:N0} bytes of the requested QCOW2 data. SFTP fallback is disabled.");
        await assertSourceUnchanged(ct).ConfigureAwait(false);

        metadataWatch.Stop();
        Trace.TraceInformation(
            "Native QCOW2 metadata and physical range planning complete: " +
            "elapsed={0}, guest clusters={1}, placement runs={2}, " +
            "ONTAP clone ranges={3}, fallback runs={4}.",
            metadataWatch.Elapsed, layout.DataClusters.Count,
            placements.Count, plan.Clonable.Count, plan.RequiresExplicitFallback.Count);

        // Report physical *mapped bytes*, not apparent sparse QCOW2 size.
        // These estimates use the complete provenance-checked clone plan.
        var phaseWatch = Stopwatch.StartNew();
        long confirmedCloneBytes = 0;
        Trace.TraceInformation(
            "Native QCOW2 conversion: plan virtual={0:N0} bytes, clone={1:N0} bytes ({2:P1}), fallback={3:N0} bytes, clone ranges={4}, fallback runs={5}.",
            virtualSize, plan.ClonableBytes,
            (double)plan.ClonableBytes / Math.Max(1L, checked(plan.ClonableBytes + plan.FallbackBytes)),
            plan.FallbackBytes, plan.Clonable.Count, plan.RequiresExplicitFallback.Count);

        // Group by source file and submit only non-overlapping source ranges
        // in each bounded API request. Repeated source grains are isolated.
        var cloneLedger = new OntapCloneOperationLedger(plan.Clonable);
        int cloneCalls = 0;
        foreach (var source in plan.Clonable.GroupBy(x => x.SourcePath, StringComparer.Ordinal))
        {
            // ONTAP rejects overlapping source ranges inside ONE request.
            // ONTAP limits each sub-file clone operation to 32 block ranges.
            var bySource = source.OrderBy(x => x.SourceFileOffset).ToArray();
            var batch = new List<OntapSubfileCloneClient.CloneRange>(MaximumCloneRangesPerRequest);
            long sourceEnd = -1;
            async Task FlushAsync()
            {
                if (batch.Count == 0) return;
                // Only quick live VM power and VMX attachment check here.
                // Full grain/CID reread at the boundaries below.
                await checkSourcePowerAndVmx(ct).ConfigureAwait(false);
                var submitted = batch.ToArray();
                await _clone.CloneAndWaitAsync(commonOntapVolumeUuid,
                    source.Key, destinationVolumeRelativePath,
                    submitted, cloneTimeout, ct).ConfigureAwait(false);
                cloneLedger.ConfirmCompleted(source.Key, submitted);
                confirmedCloneBytes = checked(confirmedCloneBytes +
                    submitted.Sum(item => item.ByteCount));
                cloneCalls++;
                if (cloneCalls == 1 || cloneCalls % 16 == 0 ||
                    confirmedCloneBytes == plan.ClonableBytes)
                {
                    Trace.TraceInformation(
                        "Native QCOW2 ONTAP progress: confirmed={0:N0}/{1:N0} bytes, jobs={2}, elapsed={3}.",
                        confirmedCloneBytes, plan.ClonableBytes,
                        cloneCalls, conversionWatch.Elapsed);
                    // Report ONLY verified-complete ONTAP clone jobs, never
                    // submitted/queued work. Bound reporting to avoid filling
                    // migration logs or delaying every ONTAP clone request.
                    if (onCloneProgress is not null)
                        await onCloneProgress(
                            confirmedCloneBytes, plan.ClonableBytes,
                            cloneCalls, ct).ConfigureAwait(false);
                }
                batch.Clear();
                sourceEnd = -1;
            }
            foreach (var range in bySource)
            {
                ct.ThrowIfCancellationRequested();
                if (batch.Count == MaximumCloneRangesPerRequest || range.SourceFileOffset < sourceEnd)
                    await FlushAsync().ConfigureAwait(false);
                batch.Add(new OntapSubfileCloneClient.CloneRange(
                    range.SourceFileOffset, range.DestinationFileOffset, range.Length));
                sourceEnd = checked(range.SourceFileOffset + range.Length);
            }
            await FlushAsync().ConfigureAwait(false);
        }

        cloneLedger.RequireComplete();
        Trace.TraceInformation(
            "Native QCOW2 ONTAP clone phase finished: bytes={0:N0}, jobs={1}, elapsed={2}.",
            confirmedCloneBytes, cloneCalls, phaseWatch.Elapsed);
        phaseWatch.Restart();
        phaseWatch.Restart();
        var proof = NativeQcow2OperationalProof.Verify(
            resolved, layout, placements, plan, cloneLedger);
        await assertSourceUnchanged(ct).ConfigureAwait(false);
        await verify(layout, proof, ct).ConfigureAwait(false);
        await assertSourceUnchanged(ct).ConfigureAwait(false);
        // Cancellation after completed storage clones is still a recovery
        // situation. Never publish a staged image after a cancellation.
        ct.ThrowIfCancellationRequested();
        Trace.TraceInformation(
            "Native QCOW2 structural/source verification complete: elapsed={0}.",
            phaseWatch.Elapsed);
        await publish(ct).ConfigureAwait(false);
        Trace.TraceInformation(
            "Native QCOW2 completed with ONTAP cloning only: elapsed={0}, ONTAP bytes={1:N0}, jobs={2}.",
            conversionWatch.Elapsed, confirmedCloneBytes, cloneCalls);
        return new Result(virtualSize, layout.FileLength, plan.ClonableBytes,
            plan.FallbackBytes, cloneCalls, OperationalProof: proof);
    }
}
