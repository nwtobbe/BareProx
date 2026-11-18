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

// BareProx — consolidated native source/boot integrity and ONTAP sessions.
// Individual namespace scopes preserve original imports and declarations.


// ===== NativeOntapRestClientFactory.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Storage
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
using System.Net.Http;
using BareProx.Models;
using BareProx.Services.Netapp;


/// <summary>
/// Creates an isolated authenticated ONTAP REST client using BareProx's
/// existing NetAppClient authentication/certificate configuration. The
/// legacy auth helper returns a separate /api/ URL, so setting BaseAddress
/// is essential for native relative REST endpoints to work.
/// </summary>
public sealed class NativeOntapRestClientFactory
{
    private readonly INetappAuthService _auth;

    public NativeOntapRestClientFactory(INetappAuthService auth)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
    }

    public HttpClient Create(NetappController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        var client = _auth.CreateAuthenticatedClient(controller, out var baseUrl);
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.AbsolutePath.EndsWith("/api/", StringComparison.Ordinal))
        {
            client.Dispose();
            throw new InvalidOperationException("Invalid authenticated ONTAP REST API base address.");
        }
        client.BaseAddress = uri;
        return client;
    }
}
}

// ===== NativeOntapControllerSessionFactory.cs (original declarations) =====
namespace BareProx.Services.Migration.OntapNative.Storage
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
using System.Net.Http;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BareProx.Data;
using BareProx.Models;
using BareProx.Services.Migration.Planning;
using BareProx.Services.Migration.Safety;
using Microsoft.EntityFrameworkCore;


/// <summary>
/// Resolves a configured BareProx NetApp controller and gives the native
/// conversion path the same authenticated REST client as existing NetApp
/// workflows. Requires explicit controller selection; does not guess by IP.
/// </summary>
public sealed class NativeOntapControllerSessionFactory
{
    private readonly ApplicationDbContext _db;
    private readonly MigrationStoreDbContext _migrationStore;
    private readonly NativeOntapRestClientFactory _clients;

    public NativeOntapControllerSessionFactory(
        ApplicationDbContext db, MigrationStoreDbContext migrationStore,
        NativeOntapRestClientFactory clients)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _migrationStore = migrationStore ?? throw new ArgumentNullException(nameof(migrationStore));
        _clients = clients ?? throw new ArgumentNullException(nameof(clients));
    }

    /// <summary>Fail-closed live ONTAP source-volume style gate for clone-based disk conversion.</summary>
    public static async Task RequireCloneCompatibleVolumeAsync(
        HttpClient ontap, Guid volumeUuid, CancellationToken ct, bool retryReads = false)
    {
        if (!await IsCloneCompatibleVolumeAsync(ontap, volumeUuid, ct, retryReads).ConfigureAwait(false))
            throw new InvalidOperationException(
                "QCOW2 and RAW conversion are not supported on ONTAP FlexGroup volumes. Select a FlexVol or use existing VMDKs.");
    }

    // FlexGroup is a normal negative capability result in the dialog, not
    // an infrastructure failure. Execution callers use the strict gate above.
    public static async Task<bool> IsCloneCompatibleVolumeAsync(
        HttpClient ontap, Guid volumeUuid, CancellationToken ct, bool retryReads = false)
    {
        if (volumeUuid == Guid.Empty)
            throw new InvalidDataException("Native conversion requires an exact ONTAP volume UUID.");
        string uri = $"storage/volumes/{volumeUuid:D}?fields=uuid,style";
        using var response = await (retryReads
            ? MigrationHttpReadRetry.GetForSharedSnapshotAsync(ontap, uri, ct)
            : ontap.GetAsync(uri, ct)).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("uuid", out var id) ||
            !Guid.TryParse(id.GetString(), out var returnedUuid) ||
            returnedUuid != volumeUuid ||
            !root.TryGetProperty("style", out var style) ||
            style.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("ONTAP did not return the exact volume UUID and style. QCOW2/RAW conversion is blocked.");
        var value = style.GetString();
        if (string.Equals(value, "flexgroup", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(value, "flexvol", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"ONTAP volume style '{value}' is not verified as FlexVol. QCOW2/RAW conversion is blocked.");
        return true;
    }

    public async Task<HttpClient> OpenAsync(int configuredControllerId, CancellationToken ct)
    {
        if (configuredControllerId <= 0)
            throw new ArgumentOutOfRangeException(nameof(configuredControllerId));
        var controller = await _db.NetappControllers.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == configuredControllerId, ct)
            .ConfigureAwait(false);
        if (controller is null)
            throw new InvalidOperationException(
                $"NetApp controller {configuredControllerId} is not configured in BareProx.");
        return _clients.Create(controller);
    }
    /// <summary>
    /// Native destination authorization. Automatic cutovers use their native
    /// queue selection; a powered-off Manual QCOW2/RAW shared wave must also
    /// prove the exact original running batch and attempt. Never derive the
    /// ONTAP controller from caller preferences alone: re-read the immutable
    /// queued target and selected volume/controller/UUID relationship before
    /// opening an authenticated ONTAP session.
    /// </summary>
    public async Task<HttpClient> OpenForQueuedVolumeAsync(
        int configuredControllerId,
        MigrationQueueItem queued,
        Guid expectedVolumeUuid,
        CancellationToken ct,
        Guid? manualBatchToken = null,
        Guid? manualAttemptToken = null)
    {
        ArgumentNullException.ThrowIfNull(queued);
        // Manual QCOW2/RAW is deliberately NOT selected as an automatic
        // native guest route. Its ONTAP clone verification still requires this
        // exact queued-volume guard, plus the original Manual execution owner.
        // A bare Processing label or caller-provided tokens never suffice.
        bool automatic = queued.NativeQcow2SelectedAtQueue &&
            manualBatchToken is null && manualAttemptToken is null;
        bool manual = !queued.NativeQcow2SelectedAtQueue &&
            queued.OutputDiskModeAtQueue is (2 or 3) &&
            queued.Status == "Processing" &&
            manualBatchToken is Guid batchToken && batchToken != Guid.Empty &&
            manualAttemptToken is Guid attemptToken && attemptToken != Guid.Empty;
        if ((!automatic && !manual) ||
            configuredControllerId <= 0 ||
            queued.MigrationSelectionIdAtQueue is not > 0 ||
            queued.SelectedNetappVolumeIdAtQueue is not > 0 ||
            expectedVolumeUuid == Guid.Empty)
            throw new InvalidOperationException(
                "Native ONTAP connection requires an original automatic or Manual wave owner, queued volume, controller and expected UUID.");
        if (manual && !await NativeMixedManualCloneAdmission.IsOriginalRunningAsync(
                _migrationStore.Db, queued.Id,
                manualAttemptToken!.Value, manualBatchToken!.Value, ct)
                .ConfigureAwait(false))
            throw new InvalidOperationException(
                "Manual ONTAP verification lost its original batch, attempt or immutable source/target ownership.");

        var selected = await _migrationStore.Db.Set<MigrationSelection>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queued.MigrationSelectionIdAtQueue.Value, ct)
            .ConfigureAwait(false) ??
            throw new InvalidOperationException(
                "The original native migration settings no longer exist.");
        if (selected.ClusterId != queued.ClusterIdAtQueue ||
            selected.ProxmoxHostId != queued.ProxmoxHostIdAtQueue ||
            selected.StorageIdentifier != queued.StorageIdentifierAtQueue ||
            selected.SelectedNetappVolumeId != queued.SelectedNetappVolumeIdAtQueue)
            throw new InvalidOperationException(
                "The native queued destination changed after VMware source shutdown.");

        var volume = await _db.SelectedNetappVolumes.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == queued.SelectedNetappVolumeIdAtQueue.Value, ct)
            .ConfigureAwait(false) ??
            throw new InvalidOperationException(
                "The selected ONTAP source volume is no longer configured.");
        if (volume.Disabled == true ||
            volume.NetappControllerId != configuredControllerId ||
            !Guid.TryParse(volume.Uuid, out var actualUuid) ||
            actualUuid == Guid.Empty ||
            actualUuid != expectedVolumeUuid)
            throw new InvalidOperationException(
                "Native source ONTAP volume UUID/controller identity changed. No clone session was opened.");

        var ontap = await OpenAsync(configuredControllerId, ct).ConfigureAwait(false);
        try
        {
            // Automatic guest preparation also uses this authenticated session
            // for mode 0 (existing VMDKs), which performs no file cloning.
            // Keep exact source/target ownership above for every mode, but
            // require FlexVol only for the two clone-based conversions.
            if (queued.OutputDiskModeAtQueue is 2 or 3)
                await RequireCloneCompatibleVolumeAsync(ontap, expectedVolumeUuid, ct).ConfigureAwait(false);
            else if (queued.OutputDiskModeAtQueue != 0)
                throw new InvalidOperationException("The queued disk mode is unsupported.");
            return ontap;
        }
        catch
        {
            ontap.Dispose();
            throw;
        }
    }

}
}
