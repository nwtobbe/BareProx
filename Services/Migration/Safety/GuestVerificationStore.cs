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
using BareProx.Services.Migration.Planning;
using BareProx.Services.Migration.OntapNative;
using Microsoft.Extensions.Configuration;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;

namespace BareProx.Services.Migration;

// Scoped to the same routed context as QueueAdd/QueueEdit. No cache, file,
// MainDB fallback or guest process retry. Legacy queued workers remain intact.
public sealed class GuestVerificationStore(MigrationStoreDbContext store, MigrationStoreRoutingState routing, IConfiguration configuration)
{
    public static readonly TimeSpan GuestVerificationValidity = TimeSpan.FromHours(12);
    internal sealed record IssuedProof(string Token, DateTimeOffset ExpiresAtUtc);

    public bool Available => !routing.IsUnavailable && routing.UsesDedicatedDatabase;
    private MigrationDbContext Db => Available && store.Db is MigrationDbContext db ? db :
        throw new InvalidOperationException("Guest Prep requires the dedicated migration database. Existing queued jobs keep their saved route.");

    internal async Task<IssuedProof> IssueAsync(string uuid, string username, string actor,
        string encryptedPassword, VerifiedGuestProof.DiscoveryContext context,
        NativeQcow2GuestOsAttestationService.Receipt attestation, CancellationToken ct)
    {
        var db = Db;
        if (VerifiedGuestProof.Normalize(uuid).Length != 32 || actor.Length == 0 ||
            username.Trim().Length == 0 || encryptedPassword.Length == 0)
            throw new InvalidOperationException("Guest verification binding is incomplete.");
        if (attestation.SourceBiosUuid != VerifiedGuestProof.Normalize(uuid) ||
            attestation.ExactVcenterVmId != context.VcenterVmId ||
            attestation.Family.ToString() != context.Provider.ToString() ||
            attestation.GuestProcessId <= 0 || string.IsNullOrWhiteSpace(attestation.VerifiedRelease))
            throw new InvalidOperationException("Guest OS attestation binding is incomplete.");
        await HousekeepAsync(db, ct);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        if (await CurrentSettingsFingerprintAsync(db, ct) != context.SettingsFingerprint)
            throw new InvalidOperationException("vCenter settings changed during verification; verify again.");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var now = DateTime.UtcNow;
        var expires = now.Add(GuestVerificationValidity);
        db.Add(new MigrationGuestVerificationSession
        {
            ProofHash = VerifiedGuestProof.Hash(token)!, Actor = actor,
            BiosUuid = VerifiedGuestProof.Normalize(uuid), Username = username.Trim(),
            EncryptedPassword = encryptedPassword, VcenterAuthority = context.VcenterAuthority,
            VcenterVmId = context.VcenterVmId, SettingsFingerprint = context.SettingsFingerprint,
            Provider = context.Provider.ToString(), VerifiedUtc = now, ExpiresUtc = expires,
            AttestationJson = JsonSerializer.Serialize(attestation),
            CredentialFingerprint = GuestQueueVerificationReceipt.Fingerprint(configuration, username.Trim(), encryptedPassword)
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(token, new DateTimeOffset(expires));
    }

    private static IQueryable<MigrationGuestVerificationSession> Current(MigrationDbContext db,
        string? hash, string uuid, string actor, DateTime now) => db.Set<MigrationGuestVerificationSession>()
        .Where(s => s.ProofHash == hash && s.Actor == actor && s.BiosUuid == uuid &&
            s.ExpiresUtc > now && s.ConsumedUtc == null && s.RevokedUtc == null && s.EncryptedPassword != "");

    // Must be called inside the EXISTING serializable queue transaction.
    // A failed queue/plan write rolls this conditional consume back as well.
    internal async Task<VerifiedGuestProof.VerifiedCredentials?> ConsumeAsync(string? token, string? uuid,
        string actor, string settingsFingerprint, GuestPrepProvider provider, CancellationToken ct)
    {
        var db = Db;
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Guest proof consumption requires the queue transaction.");
        var hash = VerifiedGuestProof.Hash(token);
        if (hash is null || actor.Length == 0) return null;
        var query = Current(db, hash, VerifiedGuestProof.Normalize(uuid), actor, DateTime.UtcNow)
            .Where(s => s.SettingsFingerprint == settingsFingerprint && s.Provider == provider.ToString());
        var session = await query.AsNoTracking().SingleOrDefaultAsync(ct);
        if (session is null) return null;
        if (await query.ExecuteUpdateAsync(up => up.SetProperty(s => s.ConsumedUtc, (DateTime?)DateTime.UtcNow)
                .SetProperty(s => s.EncryptedPassword, ""), ct) != 1) return null;
        return new(session.Username, session.EncryptedPassword, session.ProofHash,
            new(session.VcenterAuthority, session.VcenterVmId, session.SettingsFingerprint, provider),
            session.AttestationJson is null ? null :
                JsonSerializer.Deserialize<NativeQcow2GuestOsAttestationService.Receipt>(session.AttestationJson),
            session.CredentialFingerprint);
    }

    internal async Task<VerifiedGuestProof.DiscoveryAccess?> BeginDiscoveryAsync(string token,
        string uuid, string actor, CancellationToken ct)
    {
        var db = Db;
        var hash = VerifiedGuestProof.Hash(token);
        if (hash is null || actor.Length == 0) return null;
        await HousekeepAsync(db, ct);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var session = await Current(db, hash, VerifiedGuestProof.Normalize(uuid), actor, DateTime.UtcNow)
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (session is null || !Enum.TryParse<GuestPrepProvider>(session.Provider, out var provider) ||
            provider != GuestPrepProvider.Linux || await db.Set<MigrationGuestDiscoveryRun>().AnyAsync(r => r.SessionHash == hash, ct))
            return null;
        var id = Guid.NewGuid().ToString("N");
        var nonce = Guid.NewGuid().ToString("N");
        var expires = new DateTimeOffset(DateTime.SpecifyKind(session.ExpiresUtc, DateTimeKind.Utc));
        db.Add(new MigrationGuestDiscoveryRun
        {
            Id = id, SessionHash = hash, Provider = session.Provider, SchemaVersion = 1, ProviderVersion = "1",
            Nonce = nonce, StartedUtc = DateTime.UtcNow,
            DeadlineUtc = session.ExpiresUtc < DateTime.UtcNow.AddSeconds(120) ? session.ExpiresUtc : DateTime.UtcNow.AddSeconds(120),
            Status = "Running", OutcomeCode = "Claimed"
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(session.BiosUuid, session.Username, session.EncryptedPassword, expires,
            new(session.VcenterAuthority, session.VcenterVmId, session.SettingsFingerprint, provider), id, nonce);
    }

    internal Task<bool> IsCurrentAsync(string token, string uuid, string actor, CancellationToken ct) =>
        Current(Db, VerifiedGuestProof.Hash(token), VerifiedGuestProof.Normalize(uuid), actor, DateTime.UtcNow).AnyAsync(ct);

    // A durable intent precedes each process submission. Losing the HTTP
    // response or the application never permits automatic process replay.
    internal async Task ProgressAsync(VerifiedGuestProof.DiscoveryAccess access, string stage,
        long? pid, string? directory, CancellationToken ct)
    {
        if (await Db.Set<MigrationGuestDiscoveryRun>().Where(r => r.Id == access.RunId && r.Status == "Running")
            .ExecuteUpdateAsync(up => up.SetProperty(r => r.OutcomeCode, stage)
                .SetProperty(r => r.ProcessId, pid)
                .SetProperty(r => r.TemporaryDirectory, directory), ct) != 1)
            throw new InvalidOperationException("Discovery run is no longer current.");
    }

    internal async Task<GuestDiscoveryOutcome> FinishAsync(VerifiedGuestProof.DiscoveryAccess access,
        string actor, GuestDiscoveryOutcome outcome, CancellationToken ct)
    {
        var db = Db;
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var run = await db.Set<MigrationGuestDiscoveryRun>().SingleAsync(r => r.Id == access.RunId, ct);
        if (run.FinishedUtc is not null) return outcome with { Ok = false, Receipt = null, Code = "DiscoveryAlreadyFinalized" };
        var session = await Current(db, run.SessionHash, access.VmUuid, actor, DateTime.UtcNow).AsNoTracking().SingleOrDefaultAsync(ct);
        var receipt = outcome.Receipt;
        if (receipt is not null && (session is null ||
            await CurrentSettingsFingerprintAsync(db, ct) != access.Context.SettingsFingerprint ||
            receipt.Source.BiosUuid != access.VmUuid ||
            receipt.Provider != access.Context.Provider || receipt.Source.VcenterVmId != access.Context.VcenterVmId ||
            receipt.Source.VcenterAuthority != access.Context.VcenterAuthority))
        { outcome = outcome with { Ok = false, Code = "DiscoveryContextChanged", Receipt = null }; receipt = null; }
        run.Status = outcome.Ok ? "Observed" : outcome.Code == "ProcessOutcomeUnknown" ? "Unknown" : "Failed";
        run.OutcomeCode = outcome.Code;
        run.FailedStage = outcome.FailedStage;
        run.CleanupCode = outcome.CleanupWarning;
        run.TemporaryDirectory = outcome.TemporaryDirectory ?? run.TemporaryDirectory;
        run.FinishedUtc = DateTime.UtcNow;
        if (receipt is not null)
        {
            receipt = receipt with { ReceiptId = run.Id };
            run.ObservedUtc = receipt.ObservedAtUtc.UtcDateTime;
            run.SourceFingerprint = receipt.SourceFingerprint;
            foreach (var section in receipt.Sections)
            {
                db.Add(new MigrationGuestDiscoverySection { RunId = run.Id, SectionId = section.Id,
                    Complete = section.Complete, ReasonCode = section.ReasonCode });
                for (var i = 0; i < section.Facts.Count; i++)
                    db.Add(new MigrationGuestDiscoveryFact { RunId = run.Id, SectionId = section.Id,
                        Ordinal = i, Name = section.Facts[i].Name, Value = section.Facts[i].Value });
            }
            outcome = outcome with { Receipt = receipt };
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return outcome;
    }

    private static async Task<string> CurrentSettingsFingerprintAsync(MigrationDbContext db, CancellationToken ct)
    {
        var settings = await db.Set<MigrationVCenterSettings>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1, ct);
        return VerifiedGuestProof.SettingsFingerprint(settings is null ? new VCenterSettingsStore.StoredSettings() :
            new VCenterSettingsStore.StoredSettings { Server = settings.Server, Username = settings.Username,
                EncryptedPassword = settings.EncryptedPassword, AllowUntrustedCertificate = settings.AllowUntrustedCertificate });
    }

    // Bounds each pass; expiry is enforced at every use even before scrubbing.
    // No evidence rows are deleted. A missed process outcome remains unknown.
    internal static async Task HousekeepAsync(MigrationDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var expired = await db.Set<MigrationGuestVerificationSession>().AsNoTracking()
            .Where(s => s.EncryptedPassword != "" && (s.ExpiresUtc <= now || s.RevokedUtc != null || s.ConsumedUtc != null))
            .OrderBy(s => s.ExpiresUtc).Select(s => s.ProofHash).Take(128).ToArrayAsync(ct);
        if (expired.Length > 0)
            await db.Set<MigrationGuestVerificationSession>().Where(s => expired.Contains(s.ProofHash))
                .ExecuteUpdateAsync(up => up.SetProperty(s => s.EncryptedPassword, ""), ct);
        var abandoned = await db.Set<MigrationGuestDiscoveryRun>().AsNoTracking()
            .Where(r => r.Status == "Running" && r.DeadlineUtc < now.AddSeconds(-30))
            .OrderBy(r => r.DeadlineUtc).Select(r => r.Id).Take(128).ToArrayAsync(ct);
        if (abandoned.Length > 0)
            await db.Set<MigrationGuestDiscoveryRun>().Where(r => abandoned.Contains(r.Id) && r.Status == "Running")
                .ExecuteUpdateAsync(up => up.SetProperty(r => r.Status, "Unknown")
                    .SetProperty(r => r.OutcomeCode, "InterruptedOutcomeUnknown"), ct);
    }
}
