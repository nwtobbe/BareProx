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
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BareProx.GuestPrep.Contracts;

namespace BareProx.Services.Migration.Planning;

// D3 records intent/assessment; the existing bundled workers are unchanged.
// No result events are manufactured and no custom operation is executable yet.
internal static class GuestPrepPlanStore
{
    internal static async Task<MigrationGuestPrepPlanRevision?> ReadHeadAsync(MigrationDbContext db, int queueId, CancellationToken ct)
    {
        var head = await db.Set<MigrationGuestPrepPlanHead>().AsNoTracking().SingleOrDefaultAsync(h => h.QueueItemId == queueId, ct);
        if (head is null) return null; // Historical job: no implicit backfill.
        var revision = await db.Set<MigrationGuestPrepPlanRevision>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.QueueItemId == queueId && p.Revision == head.Revision, ct);
        if (revision is null || revision.SchemaVersion != GuestPrepPlan.CurrentSchemaVersion ||
            revision.Mode is not ("Manual" or "LegacyBundleAssessmentOnly" or WindowsGuestPrepSelection.Mode))
            throw new InvalidOperationException("Unsupported or incomplete saved Guest Prep plan.");
        return revision;
    }

    // D4 first execution boundary: inspect the committed immutable queue plan
    // before an automatic worker performs Guest Operations. This deliberately
    // authorizes only the historic whole bundle, NEVER arbitrary subsets.
    // Historical jobs without D3 heads retain their existing migration route.
    internal static async Task<MigrationGuestPrepPlanRevision?> ReadValidatedBundledWorkerPlanAsync(
        MigrationDbContext db, MigrationQueueItem queued, CancellationToken ct)
    {
        var plan = await ReadHeadAsync(db, queued.Id, ct);
        if (plan is null) return null;
        if (plan.Mode is not ("LegacyBundleAssessmentOnly" or WindowsGuestPrepSelection.Mode) ||
            !plan.SourceShutdownAuthorized ||
            plan.SchemaVersion != GuestPrepPlan.CurrentSchemaVersion ||
            !string.Equals(plan.QueueFingerprint, QueueFingerprint(queued), StringComparison.Ordinal) ||
            !string.Equals(plan.BiosUuid, VerifiedGuestProof.Normalize(queued.Uuid), StringComparison.Ordinal) ||
            !string.Equals(plan.CanonicalVmxPath, queued.VmxPath, StringComparison.Ordinal) ||
            plan.TargetVmId != queued.VmId)
            throw new InvalidOperationException(
                "Saved Guest Prep plan does not authorize this automatic worker/source/target.");

        bool linux = queued.OsType == "l26";
        var expectedProvider = linux ? "Linux" : "Windows";
        if (!string.Equals(plan.Provider, expectedProvider, StringComparison.Ordinal))
            throw new InvalidOperationException("Guest Prep plan provider no longer matches the queued guest.");

        var operations = await db.Set<MigrationGuestPrepPlanOperation>().AsNoTracking()
            .Where(x => x.QueueItemId == queued.Id && x.Revision == plan.Revision)
            .ToArrayAsync(ct);
        var names = OperationNames(plan);
        if (operations.Length != names.Length ||
            operations.Select(o => o.Operation).Distinct(StringComparer.Ordinal).Count() != names.Length ||
            operations.Any(o => !names.Contains(o.Operation, StringComparer.Ordinal)))
            throw new InvalidOperationException("Guest Prep plan operations are missing or duplicated.");
        var selected = operations.Where(o => o.Selected).Select(o => o.Operation).ToArray();
        if ((plan.Mode == WindowsGuestPrepSelection.Mode
                ? linux || plan.ProviderVersion != "2" || WindowsGuestPrepSelection.Error(selected) is not null
                : !GuestPrepBundledSelection.Matches(selected, linux)) ||
            operations.Any(o => o.Phase != GuestPrepBundledSelection.Phase(
                Enum.Parse<GuestPrepOperation>(o.Operation)).ToString()))
            throw new InvalidOperationException(
                "Guest Prep selections or execution phases differ from the existing safe bundled route.");
        var preconditions = await db.Set<MigrationGuestPrepPlanPrecondition>().AsNoTracking()
            .Where(x => x.QueueItemId == queued.Id && x.Revision == plan.Revision)
            .ToArrayAsync(ct);
        if (preconditions.Length != names.Length * 3 ||
            operations.Any(o => !preconditions.Any(p => p.Operation == o.Operation &&
                p.Kind == "TargetFingerprint" && p.ExpectedValue == plan.TargetFingerprint) ||
                !preconditions.Any(p => p.Operation == o.Operation &&
                p.Kind == "ExecutionPolicy" && p.ExpectedValue == plan.Mode) ||
                !preconditions.Any(p => p.Operation == o.Operation &&
                p.Kind == "FreshSourceAndTargetValidation" &&
                p.ExpectedValue == "RequiredAtExecution")))
            throw new InvalidOperationException("Guest Prep plan preconditions are incomplete.");
        if (plan.Revision <= 0 || plan.PlanDigest.Length != 64 ||
            plan.PlanDigest.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidOperationException("Guest Prep plan digest or revision is invalid.");
        return plan;
    }

    internal static string[] OperationNames(MigrationGuestPrepPlanRevision plan) =>
        plan.Provider == "Linux" && plan.ProviderVersion == "2"
            ? GuestPrepBundledSelection.Windows.Append(nameof(GuestPrepOperation.EnableHa)).ToArray()
            : (plan.Mode == WindowsGuestPrepSelection.Mode ? WindowsGuestPrepSelection.Operations : GuestPrepBundledSelection.Windows).ToArray();

    internal static async Task<string[]?> ReadWindowsSelectionAsync(DbContext db, MigrationQueueItem queued, CancellationToken ct)
    {
        if (db is not MigrationDbContext migration || queued.OsType == "l26") return null;
        var plan = await ReadValidatedBundledWorkerPlanAsync(migration, queued, ct);
        if (plan?.Mode != WindowsGuestPrepSelection.Mode) return null;
        return await db.Set<MigrationGuestPrepPlanOperation>().AsNoTracking()
            .Where(x => x.QueueItemId == queued.Id && x.Revision == plan.Revision && x.Selected)
            .Select(x => x.Operation).ToArrayAsync(ct);
    }


    internal static async Task<bool> HasHaSelectionAsync(DbContext db, MigrationQueueItem item, CancellationToken ct)
    {
        if (item.OsType != "l26")
            return (await ReadWindowsSelectionAsync(db, item, ct))?.Contains(
                nameof(GuestPrepOperation.EnableHa), StringComparer.Ordinal) == true;
        if (db is not MigrationDbContext migration) return false;
        var plan = await ReadValidatedBundledWorkerPlanAsync(migration, item, ct);
        return plan is { ProviderVersion: "2" } && await db.Set<MigrationGuestPrepPlanOperation>()
            .AsNoTracking().AnyAsync(x => x.QueueItemId == item.Id && x.Revision == plan.Revision &&
                x.Operation == nameof(GuestPrepOperation.EnableHa) && x.Selected, ct);
    }

    // D4.1: pin one immutable, previously accepted D3 plan revision to the
    // original native attempt in the SAME serializable claim transaction.
    // The receipt is evidence of authorization, never of action completion.
    internal const string AttemptPinStep = "GuestPrepAttemptPlanPinned";
    internal sealed record AttemptPinReceipt(
        int SchemaVersion, int QueueItemId, Guid AttemptToken, int Revision,
        string PlanDigest, string QueueFingerprint, string SourceBiosUuid,
        string SourceVmxPath, int TargetVmId);

    internal static async Task PinAttemptWithinClaimAsync(
        DbContext db, MigrationQueueItem queued, Guid attempt, CancellationToken ct)
    {
        if (attempt == Guid.Empty || db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Guest Prep attempt pin requires the original database claim transaction.");
        // No D3 feature tables exist in the historical legacy database. Do
        // not invent/backfill a plan or read a different database authority.
        if (db is not MigrationDbContext migration) return;
        var plan = await ReadValidatedBundledWorkerPlanAsync(migration, queued, ct);
        if (plan is null)
        {
            if (await db.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                x.ItemId == queued.Id && x.Step == D4SiteTargetPolicy.PreapprovalStep, ct))
                throw new InvalidOperationException("Reviewed D4 policy lost its immutable queue plan.");
            return; // Historical unplanned job; no D4 feature adoption.
        }
        if (await db.Set<MigrationQueueLog>().AsNoTracking()
            .AnyAsync(x => x.ItemId == queued.Id && x.Step == AttemptPinStep, ct))
            throw new InvalidOperationException("Guest Prep attempt has an earlier plan pin; manual recovery required.");
        var receipt = new AttemptPinReceipt(
            GuestPrepPlan.CurrentSchemaVersion, queued.Id, attempt,
            plan.Revision, plan.PlanDigest, plan.QueueFingerprint,
            plan.BiosUuid, plan.CanonicalVmxPath, plan.TargetVmId);
        db.Set<MigrationQueueLog>().Add(new MigrationQueueLog
        {
            ItemId = queued.Id, ServerName = queued.Name, Utc = DateTime.UtcNow,
            Step = AttemptPinStep, Level = "Info",
            DataJson = JsonSerializer.Serialize(receipt),
            Message = "Guest Prep plan revision pinned to the original migration attempt before guest operations."
        });
        await D4SiteTargetPolicy.BindPreapprovedWithinClaimAsync(
            migration, queued, attempt, plan, ct);
    }

    // Called with the active original claim, and again at the cutover
    // checkpoint. A changed plan head, queue fingerprint, or attempt cannot
    // silently inherit permission to execute Guest Prep.
    internal static async Task RequirePinnedAttemptAsync(
        DbContext db, MigrationQueueItem queued, Guid attempt, CancellationToken ct)
    {
        if (attempt == Guid.Empty)
            throw new InvalidOperationException("Guest Prep requires the original nonempty attempt identity.");
        if (db is not MigrationDbContext migration) return;
        var plan = await ReadValidatedBundledWorkerPlanAsync(migration, queued, ct);
        if (plan is null) return; // No D3 plan: this is not a D4-planned operation.
        var lease = await db.Set<MigrationNativeAttemptLease>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.QueueItemId == queued.Id, ct);
        if (lease is null || lease.Token != attempt ||
            lease.TargetVmId != queued.VmId ||
            !string.Equals(lease.SourceBiosUuid, plan.BiosUuid, StringComparison.Ordinal) ||
            !string.Equals(lease.SourceVmxPath, plan.CanonicalVmxPath, StringComparison.Ordinal))
            throw new InvalidOperationException("Guest Prep original migration attempt lease does not match the plan.");
        var pins = await db.Set<MigrationQueueLog>().AsNoTracking()
            .Where(x => x.ItemId == queued.Id && x.Step == AttemptPinStep)
            .OrderBy(x => x.Id).Select(x => x.DataJson).Take(2).ToArrayAsync(ct);
        if (pins.Length != 1 || string.IsNullOrWhiteSpace(pins[0]))
            throw new InvalidOperationException("Guest Prep original attempt plan pin is missing or ambiguous.");
        AttemptPinReceipt? receipt;
        try { receipt = JsonSerializer.Deserialize<AttemptPinReceipt>(pins[0]!); }
        catch (JsonException) { throw new InvalidOperationException("Guest Prep attempt plan pin is malformed."); }
        if (receipt is null ||
            receipt.SchemaVersion != GuestPrepPlan.CurrentSchemaVersion ||
            receipt.QueueItemId != queued.Id || receipt.AttemptToken != attempt ||
            receipt.Revision != plan.Revision ||
            !string.Equals(receipt.PlanDigest, plan.PlanDigest, StringComparison.Ordinal) ||
            !string.Equals(receipt.QueueFingerprint, plan.QueueFingerprint, StringComparison.Ordinal) ||
            !string.Equals(receipt.SourceBiosUuid, plan.BiosUuid, StringComparison.Ordinal) ||
            !string.Equals(receipt.SourceVmxPath, plan.CanonicalVmxPath, StringComparison.Ordinal) ||
            receipt.TargetVmId != plan.TargetVmId)
            throw new InvalidOperationException("Guest Prep plan changed after original attempt reservation.");
    }

    internal static async Task<int> SaveAsync(MigrationDbContext db, MigrationQueueItem item,
        MigrationSelection target, bool automatic, string actor,
        VerifiedGuestProof.VerifiedCredentials? verification, MigrationGuestPrepPlanRevision? previous, CancellationToken ct,
        IReadOnlyList<string>? requestedOperations = null)
    {
        if (db.Database.CurrentTransaction is null || actor.Length == 0 || item.VmId is null ||
            string.IsNullOrWhiteSpace(item.VmxPath) || VerifiedGuestProof.Normalize(item.Uuid).Length != 32)
            throw new InvalidOperationException("Guest Prep plan requires a bound queue transaction.");
        if (previous is not null && await db.Set<MigrationQueueLog>().AsNoTracking()
            .AnyAsync(x => x.ItemId == item.Id &&
                x.Step == D4SiteTargetPolicy.PreapprovalStep, ct))
            throw new InvalidOperationException(
                "D4 site targets were reviewed for this exact queue plan. Editing would invalidate that approval.");
        var provider = automatic ? (item.OsType == "l26" ? GuestPrepProvider.Linux : GuestPrepProvider.Windows).ToString() : "None";
        bool explicitSelection = requestedOperations is not null;
        // Hardware edits retain the exact earlier operation selection. Never
        // upgrade an old queued bundle or replace a selected plan with defaults.
        if (previous?.Mode == WindowsGuestPrepSelection.Mode && requestedOperations is null)
            requestedOperations = await db.Set<MigrationGuestPrepPlanOperation>().AsNoTracking()
                .Where(x => x.QueueItemId == item.Id && x.Revision == previous.Revision && x.Selected)
                .Select(x => x.Operation).ToArrayAsync(ct);
        bool customWindows = automatic && provider == "Windows" && requestedOperations is not null;
        if (customWindows && WindowsGuestPrepSelection.Error(requestedOperations!, validateNewSelection: explicitSelection) is string selectionError)
            throw new InvalidOperationException(selectionError);
        if (previous is not null && (previous.Mode == "Manual") == automatic)
            throw new InvalidOperationException("Saved Guest Prep route cannot be changed by queue editing.");
        var context = verification?.Context;
        MigrationGuestDiscoveryRun? run = null;
        if (provider == "Linux" && verification is not null)
            run = await db.Set<MigrationGuestDiscoveryRun>().AsNoTracking()
                .SingleOrDefaultAsync(r => r.SessionHash == verification.SessionHash && r.Status == "Observed", ct);
        else if (provider == "Linux" && previous?.DiscoveryRunId is not null)
            run = await db.Set<MigrationGuestDiscoveryRun>().AsNoTracking()
                .SingleOrDefaultAsync(r => r.Id == previous.DiscoveryRunId && r.Status == "Observed", ct);
        bool linuxHa = provider == "Linux" &&
            (requestedOperations?.Contains(nameof(GuestPrepOperation.EnableHa), StringComparer.Ordinal)
                ?? (previous?.ProviderVersion == "2"));
        var plan = new MigrationGuestPrepPlanRevision
        {
            QueueItemId = item.Id, Revision = (previous?.Revision ?? 0) + 1,
            SchemaVersion = 1, Mode = customWindows ? WindowsGuestPrepSelection.Mode : automatic ? "LegacyBundleAssessmentOnly" : "Manual", Provider = provider,
            ProviderVersion = customWindows || linuxHa ? "2" : automatic ? "1" : "", DiscoveryRunId = run?.Id,
            BiosUuid = VerifiedGuestProof.Normalize(item.Uuid), CanonicalVmxPath = item.VmxPath,
            VcenterAuthority = context?.VcenterAuthority ?? previous?.VcenterAuthority,
            VcenterVmId = context?.VcenterVmId ?? previous?.VcenterVmId,
            SettingsFingerprint = context?.SettingsFingerprint ?? previous?.SettingsFingerprint,
            Actor = actor, CreatedUtc = DateTime.UtcNow, SourceShutdownAuthorized = automatic,
            SourceFingerprint = run?.SourceFingerprint, QueueFingerprint = QueueFingerprint(item),
            MigrationSelectionId = target.Id, ClusterId = target.ClusterId, ProxmoxHostId = target.ProxmoxHostId,
            StorageIdentifier = target.StorageIdentifier ?? "", SelectedNetappVolumeId = target.SelectedNetappVolumeId,
            TargetVmId = item.VmId.Value, TargetName = item.Name ?? "", CpuType = item.CpuType, OsType = item.OsType,
            Uefi = item.Uefi, MemoryMiB = item.MemoryMiB, Sockets = item.Sockets, Cores = item.Cores,
            ScsiController = item.ScsiController, OutputDiskMode = item.OutputDiskModeAtQueue,
            PrepareVirtio = item.PrepareVirtio, MountVirtioIso = item.MountVirtioIso, VirtioIsoName = item.VirtioIsoName,
            DisksJson = CanonicalArray(item.DisksJson), NicsJson = CanonicalArray(item.NicsJson)
        };
        plan.TargetFingerprint = Digest(new
        {
            plan.MigrationSelectionId, plan.ClusterId, plan.ProxmoxHostId, plan.StorageIdentifier,
            plan.SelectedNetappVolumeId, plan.TargetVmId, plan.TargetName, plan.CpuType, plan.OsType,
            plan.Uefi, plan.MemoryMiB, plan.Sockets, plan.Cores, plan.ScsiController, plan.OutputDiskMode,
            plan.PrepareVirtio, plan.MountVirtioIso, plan.VirtioIsoName, plan.DisksJson, plan.NicsJson
        }, item.ProxmoxTagsAtQueue);
        var observations = new List<GuestDiscoverySection>();
        if (run is not null)
        {
            var sections = await db.Set<MigrationGuestDiscoverySection>().AsNoTracking().Where(s => s.RunId == run.Id).ToListAsync(ct);
            var facts = await db.Set<MigrationGuestDiscoveryFact>().AsNoTracking().Where(f => f.RunId == run.Id).OrderBy(f => f.Ordinal).ToListAsync(ct);
            observations.AddRange(sections.Select(s => new GuestDiscoverySection(s.SectionId, s.Complete, s.ReasonCode,
                facts.Where(f => f.SectionId == s.SectionId).Select(f => new GuestDiscoveryFact(f.Name, f.Value)).ToArray())));
        }
        var assessments = observations.Count == 6 && automatic
            ? GuestDiscoveryReportReader.Assess(observations, Enum.Parse<GuestPrepProvider>(provider))
            : Array.Empty<GuestDiscoveryAssessment>();
        var selected = customWindows ? requestedOperations! : automatic ? (provider == "Linux" ? GuestPrepBundledSelection.Linux : GuestPrepBundledSelection.Windows) : Array.Empty<string>();
        if (linuxHa) selected = selected.Append(nameof(GuestPrepOperation.EnableHa)).ToArray();
        var operations = OperationNames(plan).Select(Enum.Parse<GuestPrepOperation>).Select(op =>
        {
            var assessment = assessments.SingleOrDefault(a => a.Operation == op);
            return new MigrationGuestPrepPlanOperation
            {
                QueueItemId = item.Id, Revision = plan.Revision, Operation = op.ToString(),
                Selected = selected.Contains(op.ToString(), StringComparer.Ordinal),
                Phase = GuestPrepBundledSelection.Phase(op).ToString(),
                Assessment = (previous is not null ? GuestPrepAssessment.UnknownUnsafe :
                    assessment?.Assessment ?? GuestPrepAssessment.UnknownUnsafe).ToString(),
                ReasonCode = !automatic ? "ManualNoPreparationAuthorized" : previous is not null
                    ? "DestinationEditedReassessmentRequired" : assessment?.ReasonCode ?? "NoCompletedInventoryAtQueue"
            };
        }).ToArray();
        // Preconditions describe outstanding requirements; they do not claim
        // the existing worker evaluates a custom plan or grant permission.
        var preconditions = operations.SelectMany(op => new[]
        {
            new MigrationGuestPrepPlanPrecondition { QueueItemId = item.Id, Revision = plan.Revision,
                Operation = op.Operation, Ordinal = 0, Kind = "ExecutionPolicy", ExpectedValue = plan.Mode },
            new MigrationGuestPrepPlanPrecondition { QueueItemId = item.Id, Revision = plan.Revision,
                Operation = op.Operation, Ordinal = 1, Kind = "TargetFingerprint", ExpectedValue = plan.TargetFingerprint },
            new MigrationGuestPrepPlanPrecondition { QueueItemId = item.Id, Revision = plan.Revision,
                Operation = op.Operation, Ordinal = 2, Kind = "FreshSourceAndTargetValidation", ExpectedValue = "RequiredAtExecution" }
        }).ToArray();
        plan.PlanDigest = Digest(new
        {
            plan.SchemaVersion, plan.Mode, plan.Provider, plan.ProviderVersion, plan.BiosUuid, plan.CanonicalVmxPath,
            plan.VcenterAuthority, plan.VcenterVmId, plan.SettingsFingerprint, plan.DiscoveryRunId,
            plan.Actor, plan.CreatedUtc, plan.SourceShutdownAuthorized, plan.SourceFingerprint,
            plan.TargetFingerprint, plan.QueueFingerprint, operations, preconditions
        });
        db.Add(plan);
        db.AddRange(operations);
        db.AddRange(preconditions);
        await db.SaveChangesAsync(ct);
        if (previous is null)
        {
            if (await db.Set<MigrationGuestPrepPlanHead>().AnyAsync(h => h.QueueItemId == item.Id, ct))
                throw new InvalidOperationException("Guest Prep plan head already exists.");
            db.Add(new MigrationGuestPrepPlanHead { QueueItemId = item.Id, Revision = plan.Revision });
            await db.SaveChangesAsync(ct);
        }
        else if (await db.Set<MigrationGuestPrepPlanHead>()
            .Where(h => h.QueueItemId == item.Id && h.Revision == previous.Revision)
            .ExecuteUpdateAsync(up => up.SetProperty(h => h.Revision, plan.Revision), ct) != 1)
            throw new InvalidOperationException("Guest Prep revision changed; queue edit must be reloaded.");
        return plan.Revision;
    }

    // No password/ciphertext in plan digests or API responses.
    internal static string QueueFingerprint(MigrationQueueItem item) => Digest(new
    {
        item.VmId, item.Name, item.CpuType, item.OsType, item.NativeQcow2Override,
        item.NativeQcow2SelectedAtQueue, item.OutputDiskModeAtQueue, item.TemplateIdAtQueue,
        item.TemplateVersionAtQueue, item.TemplatePlanJsonAtQueue, item.MigrationSelectionIdAtQueue,
        item.ClusterIdAtQueue, item.ProxmoxHostIdAtQueue, item.StorageIdentifierAtQueue,
        item.SelectedNetappVolumeIdAtQueue, item.PrepareVirtio, item.MountVirtioIso, item.VirtioIsoName,
        item.ScsiController, item.VmxPath, uuid = VerifiedGuestProof.Normalize(item.Uuid), item.Uefi,
        item.MemoryMiB, item.Sockets, item.Cores, disks = CanonicalArray(item.DisksJson), nics = CanonicalArray(item.NicsJson)
    }, item.ProxmoxTagsAtQueue);

    private static string CanonicalArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) json = "[]";
        if (json.Length > 65536) throw new InvalidDataException("Guest Prep target mapping exceeds its supported size.");
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Guest Prep disk/NIC mappings must be arrays.");
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) WriteCanonical(writer, doc.RootElement);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (!names.Add(p.Name)) throw new InvalidDataException("Duplicate Guest Prep mapping property.");
                writer.WritePropertyName(p.Name);
                WriteCanonical(writer, p.Value);
            }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var value in element.EnumerateArray()) WriteCanonical(writer, value);
            writer.WriteEndArray();
        }
        else element.WriteTo(writer);
        writer.Flush();
    }
    private static string Digest<T>(T value, string? tags = null)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(value));
        var payload = doc.RootElement;
        if (!string.IsNullOrEmpty(tags))
        {
            // Older jobs and existing reseeds retain the exact untagged digest.
            var fields = payload.EnumerateObject().ToDictionary(x => x.Name, x => x.Value);
            fields.Add(nameof(MigrationQueueItem.ProxmoxTagsAtQueue), JsonSerializer.SerializeToElement(tags));
            payload = JsonSerializer.SerializeToElement(fields);
        }
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) WriteCanonical(writer, payload);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }
}

