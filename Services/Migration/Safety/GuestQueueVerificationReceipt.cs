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

using BareProx.Models;
using BareProx.Services.Migration.OntapNative;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BareProx.Services.Migration;

// Dedicated queue receipt fields are never accepted from the browser.
internal static class GuestQueueVerificationReceipt
{
    internal static readonly string[] QueueColumns = MigrationStoreSchemaBootstrap.GuestVerificationColumns;

    internal static string Fingerprint(IConfiguration configuration, string username, string encryptedPassword)
    {
        var key = configuration["Encryption:Key"] ??
            throw new InvalidOperationException("Missing Encryption key in configuration.");
        var derived = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key),
            Encoding.UTF8.GetBytes("BareProx/guest-verification/v1"));
        try
        {
            return Convert.ToHexString(HMACSHA256.HashData(derived,
                JsonSerializer.SerializeToUtf8Bytes(new { username, encryptedPassword })));
        }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }

    // Only thrown by the first, read-only guest operation, before any
    // route reservation, snapshot, guest write or shutdown request.
    internal sealed class CredentialsRejectedException() : InvalidOperationException(
        "Guest credentials no longer accepted. Verify credentials again.") { }

    internal static bool ValidLinuxPrivileges(string username,
        NativeQcow2GuestOsAttestationService.LinuxPrivileges? privileges) =>
        privileges is { RootShellVerified: true } &&
        (username == "root" ? privileges.Mode == "Root" :
            privileges.Mode is "Sudo" or "SudoPassword" &&
            privileges.ShutdownCommandAuthorized == true);

    internal static async Task<NativeQcow2GuestOsAttestationService.Receipt?> TryReuseAsync(
        MigrationQueueItem item, IConfiguration configuration, HttpClient client,
        string settingsFingerprint, string vmId, string biosUuid,
        NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily family,
        string username, string password, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (item.GuestVerifiedUtc is not DateTime verified || verified > now ||
            now - verified >= GuestVerificationStore.GuestVerificationValidity ||
            item.GuestVerifiedFamily != family.ToString() ||
            string.IsNullOrWhiteSpace(item.GuestVerifiedRelease) ||
            item.GuestVerifiedProcessId is not > 0 ||
            item.GuestUsername != username || string.IsNullOrEmpty(item.EncryptedGuestPassword) ||
            string.IsNullOrEmpty(item.GuestVerifiedCredentialFingerprint) ||
            item.GuestVerifiedVcenterVmId != vmId ||
            item.GuestVerifiedBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(biosUuid) ||
            item.GuestVerifiedBiosUuid != NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid) ||
            string.IsNullOrWhiteSpace(item.GuestVerifiedToolsIdentity) ||
            client.BaseAddress is null ||
            !string.Equals(item.GuestVerifiedVcenterAuthority,
                client.BaseAddress.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(item.GuestVerifiedSettingsFingerprint, settingsFingerprint, StringComparison.Ordinal))
            return null;

        var expected = Fingerprint(configuration, username, item.EncryptedGuestPassword);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(item.GuestVerifiedCredentialFingerprint))) return null;

        NativeQcow2GuestOsAttestationService.LinuxPrivileges? privileges = null;
        if (family == NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Linux)
        {
            if (string.IsNullOrWhiteSpace(item.GuestVerifiedPrivilegesJson)) return null;
            try { privileges = JsonSerializer.Deserialize<NativeQcow2GuestOsAttestationService.LinuxPrivileges>(item.GuestVerifiedPrivilegesJson); }
            catch (JsonException) { return null; }
            if (!ValidLinuxPrivileges(username, privileges)) return null;
        }

        // Old receipts without a resolved selector fall back to attestation.
        try
        {
            if (family == NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows)
            {
                if (item.GuestResolvedDriverSet is null ||
                    item.GuestResolvedDriverSet != NativeQcow2WindowsPayloadManifestBuilder.ResolveDriverSet(item.GuestVerifiedRelease!) ||
                    item.GuestResolvedLegacySata != (item.GuestVerifiedRelease == "Windows Server 2012 R2")) return null;
            }
            else if (item.GuestResolvedLinuxBundle is null ||
                item.GuestResolvedLinuxBundle != NativeLinuxOfflineBundleTransfer.ResolveBundle(item.GuestVerifiedRelease!)) return null;
        }
        catch (NotSupportedException) { return null; }

        // A missing/unavailable guest identity is not proof of continuity.
        var liveIdentity = await NativeQcow2GuestOsAttestationService.ReadToolsIdentityAsync(client, vmId, ct);
        if (!string.Equals(liveIdentity, item.GuestVerifiedToolsIdentity, StringComparison.Ordinal))
            return null;

        // A Tools identity GET authenticates vCenter, not the guest. The
        // existing guest filesystem LIST API provides a cheap read-only
        // credential check without creating a guest process. Run it before
        // the first mutation/reservation. Inconclusive results require the
        // original full attestation rather than risking a later snapshot.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var body = new
            {
                credentials = new { type = "USERNAME_PASSWORD", user_name = username,
                    password, interactive_session = false },
                path = family == NativeQcow2RouteSelectionPolicy.VerifiedGuestFamily.Windows ? @"C:\Windows" : "/"
            };
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/api/vcenter/vm/" + Uri.EscapeDataString(vmId) +
                "/guest/filesystem/files?action=list", content, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden ||
                    (await response.Content.ReadAsStringAsync(timeout.Token)).Contains("InvalidGuestLogin", StringComparison.OrdinalIgnoreCase))
                    throw new CredentialsRejectedException();
                return null;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException)
        {
            return null;
        }

        if (DateTime.UtcNow - verified >= GuestVerificationStore.GuestVerificationValidity) return null;
        return new(vmId, item.GuestVerifiedBiosUuid!, family, item.GuestVerifiedRelease!,
            item.GuestVerifiedProcessId.Value, new DateTimeOffset(DateTime.SpecifyKind(verified, DateTimeKind.Utc)),
            privileges, liveIdentity, Reused: true);
    }

    internal static int MinimumCpuTier(string release) => release switch
    {
        "Rocky Linux 10" or "AlmaLinux 10" or "CentOS Stream 10" or "Red Hat Enterprise Linux 10" => 3,
        "Red Hat Enterprise Linux 9" => 2,
        _ => 0
    };

    internal static void ValidateLegacySata(string release, IReadOnlyList<string>? operations, string disksJson)
    {
        if (release != "Windows Server 2012 R2") return;
        if (operations is null || !operations.Contains("InstallGuestAgentAndDrivers", StringComparer.Ordinal))
            throw new InvalidDataException("Server 2012 R2 requires the saved guest tools operation.");
        using var layout = JsonDocument.Parse(disksJson);
        var disks = layout.RootElement.EnumerateArray().ToArray();
        if (disks.Length is < 1 or > 31 ||
            disks.Where((disk, i) =>
                !disk.EnumerateObject().Any(x => x.Name.Equals("bus", StringComparison.OrdinalIgnoreCase) &&
                    x.Value.ValueKind == JsonValueKind.String &&
                    x.Value.GetString() == (i == 0 ? "sata" : "scsi")) ||
                !disk.EnumerateObject().Any(x => x.Name.Equals("index", StringComparison.OrdinalIgnoreCase) &&
                    x.Value.ValueKind == JsonValueKind.Number &&
                    x.Value.TryGetInt32(out var slot) && slot == i)).Any())
            throw new InvalidDataException("Server 2012 R2 requires the boot disk at sata0 and data disks at scsi1 through scsi30.");
    }

    internal static string Describe(NativeQcow2GuestOsAttestationService.Receipt? receipt) =>
        receipt is null ? "Guest verification expired or changed; verifying again" :
        $"Using guest verification from {receipt.VerifiedAtUtc:yyyy-MM-dd HH:mm:ss 'UTC'} (valid until {receipt.VerifiedAtUtc.Add(GuestVerificationStore.GuestVerificationValidity):yyyy-MM-dd HH:mm:ss 'UTC'})";

    internal const string RejectedStep = "GuestCredentialsRejected";
    internal const string RejectedMessage = "Guest credentials no longer accepted. Verify credentials again.";

    internal static void Clear(MigrationQueueItem item)
    {
        item.GuestVerifiedUtc = null;
        item.GuestVerifiedFamily = null;
        item.GuestVerifiedRelease = null;
        item.GuestVerifiedPrivilegesJson = null;
        item.GuestVerifiedCredentialFingerprint = null;
        item.GuestVerifiedVcenterVmId = null;
        item.GuestVerifiedBiosUuid = null;
        item.GuestVerifiedToolsIdentity = null;
        item.GuestVerifiedProcessId = null;
        item.GuestVerifiedVcenterAuthority = null;
        item.GuestVerifiedSettingsFingerprint = null;
        item.GuestResolvedDriverSet = null;
        item.GuestResolvedLinuxBundle = null;
        item.GuestResolvedLegacySata = null;
    }

    internal static void Apply(MigrationQueueItem item, VerifiedGuestProof.VerifiedCredentials proof)
    {
        var evidence = proof.Attestation;
        if (evidence is null || string.IsNullOrWhiteSpace(proof.CredentialFingerprint)) return;
        item.GuestVerifiedUtc = evidence.VerifiedAtUtc.UtcDateTime;
        item.GuestVerifiedFamily = evidence.Family.ToString();
        item.GuestVerifiedRelease = evidence.VerifiedRelease;
        item.GuestVerifiedPrivilegesJson = evidence.Privileges is null ? null : JsonSerializer.Serialize(evidence.Privileges);
        item.GuestVerifiedCredentialFingerprint = proof.CredentialFingerprint;
        item.GuestVerifiedVcenterVmId = evidence.ExactVcenterVmId;
        item.GuestVerifiedBiosUuid = evidence.SourceBiosUuid;
        item.GuestVerifiedToolsIdentity = evidence.ToolsIdentity;
        item.GuestVerifiedProcessId = evidence.GuestProcessId;
        item.GuestVerifiedVcenterAuthority = proof.Context.VcenterAuthority;
        item.GuestVerifiedSettingsFingerprint = proof.Context.SettingsFingerprint;
    }
}
