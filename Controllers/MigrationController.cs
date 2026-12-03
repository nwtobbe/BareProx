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

using Microsoft.Extensions.Caching.Memory;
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
using BareProx.Services.Migration;         // IProxmoxFileScanner
using BareProx.Services.Migration.OntapNative;
using BareProx.Services.Migration.OntapNative.Contracts;
using BareProx.Services.Migration.OntapNative.Storage;
using BareProx.Services.Migration.Planning;
using BareProx.Services.Migration.Recovery;
using BareProx.GuestPrep.Contracts;
using BareProx.Services.Proxmox;
using BareProx.Services.Security;
using BareProx.Services.Proxmox.Migration; // IProxmoxMigration
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Mime;
using System.Text.Json;

namespace BareProx.Controllers
{
    // Add a controller-level route prefix so all endpoints live under /Migration/...

    [Route("[controller]")]
    [Authorize]
    public partial class MigrationController : Controller
    {
        private readonly ILogger<MigrationController> _logger;
        private readonly VCenterSettingsStore _vcenterSettings;
        private readonly ApplicationDbContext _db;
        private readonly MigrationStoreDbContext _migrationStore;
        private readonly MigrationStoreRoutingState _migrationRouting;
        private readonly GuestVerificationStore _guestProofs;
        private DbContext MigrationDb => _migrationStore.Db;
        private readonly QueryDbContext _qdb;
        private readonly ProxmoxService _proxmoxService;
        private readonly IProxmoxFileScanner _scanner;
        private readonly VCenterVmStatusService _vmStatus;
        private readonly MigrationDatastoreInventoryService _datastoreInventory;
        private readonly MigrationCapabilityInventory _capabilities;
        private readonly IMigrationQueueRunner _runner;
        private readonly IWebHostEnvironment _environment;
        private readonly IProxmoxMigration _migration; // replaces ProxmoxService for capability lookups

        public MigrationController(
            ILogger<MigrationController> logger,
            ApplicationDbContext db,
            MigrationStoreDbContext migrationStore,
            MigrationStoreRoutingState migrationRouting,
            GuestVerificationStore guestProofs,
            QueryDbContext qdb,
            ProxmoxService proxmoxService,
            IProxmoxFileScanner scanner,
            VCenterVmStatusService vmStatus,
            MigrationDatastoreInventoryService datastoreInventory,
            MigrationCapabilityInventory capabilities,
            IMigrationQueueRunner runner,
            IProxmoxMigration migration, 
            VCenterSettingsStore vcenterSettings, IWebHostEnvironment environment)
        {
            _logger = logger;
            _db = db;
            _migrationStore = migrationStore;
            _migrationRouting = migrationRouting;
            _guestProofs = guestProofs;
            _qdb = qdb;
            _proxmoxService = proxmoxService;
            _scanner = scanner;
            _vmStatus = vmStatus;
            _datastoreInventory = datastoreInventory;
            _capabilities = capabilities;
            _runner = runner;
            _migration = migration;
            _vcenterSettings = vcenterSettings;
            _environment = environment;
        }

        // =====================================================================
        // Views (MVC)
        // =====================================================================

        /// <summary>
        /// Migration run page (displays scan table and queue).
        /// </summary>
        [HttpGet("Migrate")]
        public async Task<IActionResult> Migrate(CancellationToken ct = default)
        {
            // Database startup may have failed before this request. Do not
            // resolve the guarded migration context or render the queue UI:
            // that page starts read/poll requests which cannot succeed.
            // A fail-closed store is not permission to use retired MainDB rows.
            if (_migrationRouting.IsUnavailable)
            {
                Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return View("MigrationUnavailable",
                    _migrationRouting.FailureStage ?? "migration database startup");
            }

            var selectedDatastores = await MigrationDb.Set<MigrationSelection>()
                .AsNoTracking().OrderBy(x => x.Id).ToListAsync(ct);
            var sel = selectedDatastores.FirstOrDefault();

            string? clusterName = null, hostName = null, storageName = null;

            if (sel != null)
            {
                clusterName = await _db.ProxmoxClusters
                    .Where(c => c.Id == sel.ClusterId)
                    .Select(c => c.Name)
                    .FirstOrDefaultAsync(ct);

                hostName = await _db.ProxmoxHosts
                    .Where(h => h.Id == sel.ProxmoxHostId)
                    .Select(h => string.IsNullOrEmpty(h.Hostname) ? h.HostAddress : h.Hostname)
                    .FirstOrDefaultAsync(ct);

                storageName = await _db.SelectedStorages
                    .Where(s => s.ClusterId == sel.ClusterId && s.StorageIdentifier == sel.StorageIdentifier)
                    .Select(s => s.StorageIdentifier)
                    .FirstOrDefaultAsync(ct);
            }

            if (selectedDatastores.Count > 1)
            {
                clusterName = selectedDatastores.Select(x => x.ClusterId).Distinct().Count() > 1
                    ? "Multiple clusters" : clusterName;
                hostName = selectedDatastores.Select(x => x.ProxmoxHostId).Distinct().Count() > 1
                    ? "Multiple hosts" : hostName;
                storageName = $"{selectedDatastores.Count} configured";
            }

            ViewData["VCenterConfigured"] = (await _vcenterSettings.ReadAsync(ct)).IsConfigured;
            ViewData["MigrationSelectionId"] = sel?.Id;
            ViewData["MigrationDatastores"] = selectedDatastores
                .Where(x => !string.IsNullOrWhiteSpace(x.StorageIdentifier))
                .OrderBy(x => x.StorageIdentifier, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Id).ToList();
            var vm = new MigratePageViewModel
            {
                ClusterName = clusterName,
                HostName = hostName,
                StorageName = storageName,
                DatastoreCount = selectedDatastores.Count,
                MaxParallelMigrations = sel?.MaxParallelMigrations
            };

            return View(vm);
        }

        /// <summary>
        /// Help page.
        /// </summary>
        [HttpGet("Help")]
        public IActionResult Help() => View();

        // =====================================================================
        // Settings (cluster/host/datastore selection)
        // =====================================================================
        /// <summary>
        /// Native queue choice belongs to the exact original source VM and
        /// selected migration datastore. Client-side preferences are never
        /// authoritative. A read-only scan must uniquely match BOTH VMX
        /// path and BIOS UUID before revealing that cluster's native mode.
        /// </summary>
        [HttpGet("NativeQueuePreference")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> NativeQueuePreference(
            [FromQuery] string? vmxPath,
            [FromQuery] string? biosUuid,
            CancellationToken ct)
        {
            try
            {
                return await ReadNativeQueuePreferenceAsync(vmxPath, biosUuid, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested ||
                HttpContext?.RequestAborted.IsCancellationRequested == true)
            {
                // The browser may time out or leave this source-selection lookup.
                // Stop its reads normally; a canceled lookup is not migration failure
                // or positive eligibility evidence. No response body is required.
                return StatusCode(499);
            }
        }

        private async Task<IActionResult> ReadNativeQueuePreferenceAsync(
            string? vmxPath, string? biosUuid, CancellationToken ct)
        {
            var uuid = new string((biosUuid ?? "").Where(Uri.IsHexDigit).ToArray());
            if (uuid.Length != 32 || string.IsNullOrWhiteSpace(vmxPath) ||
                vmxPath.Length > 4096 || !vmxPath.StartsWith('/') ||
                !vmxPath.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase) ||
                vmxPath.Contains('\\') || vmxPath.Any(char.IsControl) ||
                vmxPath.Split('/').Skip(1).Any(part => part is "" or "." or ".." or ".snapshot"))
                return BadRequest(new { nativeAvailable = false,
                    error = "Unique VMware VMX path and BIOS UUID are required." });

            var selections = await MigrationDb.Set<MigrationSelection>().AsNoTracking()
                .OrderBy(x => x.Id).ToListAsync(ct);
            MigrationSelection? match = null;
            foreach (var selected in selections)
            {
                var storage = selected.StorageIdentifier ?? "";
                if (string.IsNullOrWhiteSpace(storage) || storage is "." or ".." ||
                    storage.Contains('/') || storage.Contains('\\') || storage.Any(char.IsControl) ||
                    !vmxPath.StartsWith("/mnt/pve/" + storage + "/", StringComparison.Ordinal))
                    continue;
                var inventory = await _datastoreInventory.ReadSourceAsync(
                    selected.ClusterId, selected.ProxmoxHostId, storage, vmxPath, ct);
                IReadOnlyList<VmxItemDto> items = inventory.Vm is { } scanned ? [scanned] : [];
                if (inventory.Vm is null && !inventory.ListingComplete)
                {
                    try
                    {
                        items = await _scanner.ScanExactVmxAsync(
                            selected.ClusterId, selected.ProxmoxHostId, storage, vmxPath, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        _logger.LogWarning("Native preference lookup unavailable for cluster {ClusterId} ({ErrorType}).",
                            selected.ClusterId, error.GetType().Name);
                        return Conflict(new { nativeAvailable = false,
                            error = "Source inventory unavailable; native route cannot be chosen." });
                    }
                }
                foreach (var item in items)
                {
                    if (!string.Equals(item.VmxPath, vmxPath, StringComparison.Ordinal))
                        continue;
                    var observed = new string((item.UuidBios ?? "")
                        .Where(Uri.IsHexDigit).ToArray());
                    if (observed.Length != 32 ||
                        !string.Equals(observed, uuid,
                            StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (match is not null)
                        return Conflict(new { nativeAvailable = false,
                            error = "VMware source identity is duplicated across configured datastores." });
                    match = selected;
                }
            }

            if (match is null)
                return NotFound(new { nativeAvailable = false,
                    error = "The VMware source could not be uniquely identified." });
            bool available = false;
            string conversionMessage = "QCOW2/RAW requires a verified FlexVol migration volume.";
            if (match.SelectedNetappVolumeId is > 0)
            {
                var volume = await _db.SelectedNetappVolumes.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == match.SelectedNetappVolumeId.Value, ct);
                if (volume is not null && volume.Disabled != true &&
                    Guid.TryParse(volume.Uuid, out var volumeUuid) && volumeUuid != Guid.Empty)
                {
                    try
                    {
                        available = await _capabilities.GetOntapCloneSupportAsync(
                            volume.NetappControllerId, volumeUuid, ct);
                        conversionMessage = available
                            ? "QCOW2/RAW conversion is available on the verified FlexVol."
                            : "QCOW2/RAW is unavailable on FlexGroup. Use existing VMDKs.";
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("Migration disk choices could not verify the FlexVol ({ErrorType}).",
                            ex.GetType().Name);
                        conversionMessage = "QCOW2/RAW is unavailable: the migration volume must be a verified FlexVol. FlexGroup is not supported.";
                    }
                }
            }
            return Ok(new {
                nativeAvailable = available,
                selectionId = match.Id,
                defaultNative = false,
                explicitOverrideSupported = available,
                message = conversionMessage
            });
        }

        [HttpGet("Settings")]
        public async Task<IActionResult> Settings(int? clusterId = null, string? pane = null, CancellationToken ct = default)
        {
            var authorization = HttpContext.RequestServices.GetRequiredService<IAuthorizationService>();
            if (string.IsNullOrEmpty(pane))
            {
                foreach (var candidate in BareProxPermissions.MigrationSettingsPanes)
                {
                    if (!(await authorization.AuthorizeAsync(User, null,
                        BareProxPermissions.MigrationPanePermission(candidate, false)!)).Succeeded) continue;
                    pane = candidate;
                    break;
                }
            }
            var permission = BareProxPermissions.MigrationPanePermission(pane, false);
            if (permission is null || !(await authorization.AuthorizeAsync(User, null, permission)).Succeeded)
                return Forbid();
            if (pane == "linuxpackages")
                return RedirectToAction(nameof(LinuxPackages), new { clusterId });
            ViewData["MigrationSettingsPane"] = pane;
            // 1) Decide which cluster to show
            var clusterIdToUse = clusterId ?? 0;

            // If not explicitly chosen, try to reuse the last saved selection's cluster
            if (clusterIdToUse == 0)
            {
                var lastSelClusterId = await MigrationDb.Set<MigrationSelection>()
                    .AsNoTracking()
                    .OrderByDescending(x => x.UpdatedAt)
                    .Select(x => x.ClusterId)
                    .FirstOrDefaultAsync(ct);

                if (lastSelClusterId > 0)
                    clusterIdToUse = lastSelClusterId;
            }

            var vm = new MigrationSettingsViewModel
            {
                SelectedClusterId = clusterIdToUse,
                SupportsDiskVerificationSettings = MigrationDb is MigrationDbContext,
                // Defaults for a cluster that has not yet been configured.
                // Saved values are loaded below without being overwritten.
                MaxParallelMigrations = 10,
                NativeQcow2RuntimeAvailable =
                    true
            };

            // 2) Hydrate dropdowns (this may set SelectedClusterId if still 0)
            await HydrateOptionsAsync(vm, ct);

            // If there are no clusters at all, we can't load or save anything
            if (vm.SelectedClusterId == 0)
            {
                vm.HasSavedConfigForCluster = false;
                await LoadVCenterSettingsAsync(vm, ct);
                return View(vm);
            }

            vm.DiskVerificationHundredths = await MigrationDiskVerificationSettings
                .ReadAsync(MigrationDb, vm.SelectedClusterId, ct);

            vm.StartingVmId = await MigrationDb.Set<MigrationVmIdPreference>()
                .AsNoTracking()
                .Where(x => x.ClusterId == vm.SelectedClusterId)
                .Select(x => (int?)x.StartingVmId)
                .SingleOrDefaultAsync(ct) ?? 300;

            // 3) Load any saved config for the *actual* selected cluster
            var savedConfigs = await MigrationDb.Set<MigrationSelection>()
                .AsNoTracking()
                .Where(x => x.ClusterId == vm.SelectedClusterId)
                .OrderBy(x => x.Id).ToListAsync(ct);
            var saved = savedConfigs.FirstOrDefault();

            if (saved != null)
            {
                vm.HasSavedConfigForCluster = true;
                vm.SelectedHostId = saved.ProxmoxHostId;
                vm.SelectedStorageIdentifier = saved.StorageIdentifier;
                // This optional per-cluster preference lives exclusively in
                // dedicated migration SQLite; missing rows use the default.

                vm.MaxParallelMigrations = saved.MaxParallelMigrations;
                vm.NativeQcow2RuntimeAvailable =
                    true;
                vm.GuestPrepTimeoutMinutes = saved.GuestPrepTimeoutMinutes;
                vm.VmwareShutdownTimeoutMinutes = saved.VmwareShutdownTimeoutMinutes;
                vm.GuestAgentStartupTimeoutMinutes = saved.GuestAgentStartupTimeoutMinutes;
                vm.GuestVerificationTimeoutMinutes = saved.GuestVerificationTimeoutMinutes;

                // Optional safety: if the saved host/storage no longer exists in options,
                // you can decide to mark as not configured or just show the raw values.

                // If the host is not in the list anymore, keep the ID but you might show
                // a warning in the view if you want.
                if (!vm.HostOptions.Any(o => o.Value == vm.SelectedHostId.ToString()))
                {
                    // Host removed or cluster changed; you could:
                    // vm.HasSavedConfigForCluster = false;
                }

                if (!vm.StorageOptions.Any(o => o.Value == vm.SelectedStorageIdentifier))
                {
                    // Storage no longer in intersection; again, you might:
                    // vm.HasSavedConfigForCluster = false;
                }
            }
            else
            {
                // 4) No saved config yet for this cluster → reasonable defaults
                vm.HasSavedConfigForCluster = false;
                vm.MaxParallelMigrations = 10;

                if (vm.HostOptions.Any() && vm.SelectedHostId == 0)
                {
                    if (int.TryParse(vm.HostOptions.First().Value, out var hostId))
                        vm.SelectedHostId = hostId;
                }

                if (vm.StorageOptions.Any() && string.IsNullOrWhiteSpace(vm.SelectedStorageIdentifier))
                {
                    vm.SelectedStorageIdentifier = vm.StorageOptions.First().Value;
                }
            }
            // Each configured datastore retains its own durable selection ID.
            // First selection remains the historical queue compatibility fallback.
            var defaultHost = vm.SelectedHostId > 0 ? vm.SelectedHostId :
                int.TryParse(vm.HostOptions.FirstOrDefault()?.Value, out var initialHost)
                    ? initialHost : 0;
            var savedSelectionIds = savedConfigs.Select(x => x.Id).ToArray();
            var pinnedSelectionIds = (await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                .Where(q => q.MigrationSelectionIdAtQueue.HasValue &&
                    savedSelectionIds.Contains(q.MigrationSelectionIdAtQueue.Value))
                .Select(q => q.MigrationSelectionIdAtQueue!.Value).Distinct().ToListAsync(ct)).ToHashSet();
            bool legacyQueue = await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                .AnyAsync(q => !q.MigrationSelectionIdAtQueue.HasValue && q.Status != "Archived", ct);
            vm.Datastores = vm.StorageOptions
                .Select(option =>
                {
                    var configured = savedConfigs.FirstOrDefault(row =>
                        string.Equals(row.StorageIdentifier, option.Value, StringComparison.Ordinal));
                    return new MigrationDatastoreChoice
                    {
                        StorageIdentifier = option.Value,
                        Enabled = configured is not null,
                        IsLocked = configured is not null &&
                            (pinnedSelectionIds.Contains(configured.Id) || legacyQueue && configured == savedConfigs.FirstOrDefault()),
                        ProxmoxHostId = configured?.ProxmoxHostId ?? defaultHost
                    };
                }).ToList();
            await LoadVCenterSettingsAsync(vm, ct);
            return View(vm);
        }



        [HttpPost("Settings")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Settings(MigrationSettingsViewModel vm, string? saveSection, CancellationToken ct = default)
        {
            if (saveSection is not ("datastores" or "vmid" or "vcenter" or "concurrency" or "verification" or "timeouts"))
                return BadRequest("Select a migration settings section.");
            var permission = BareProxPermissions.MigrationPanePermission(saveSection, true)!;
            var authorization = HttpContext.RequestServices.GetRequiredService<IAuthorizationService>();
            if (!(await authorization.AuthorizeAsync(User, null, permission)).Succeeded)
                return Forbid();
            ViewData["MigrationSettingsPane"] = saveSection;
            bool saveDatastores = saveSection == "datastores";
            bool saveVCenter = saveSection == "vcenter";
            bool saveVmid = saveSection == "vmid";
            bool saveConcurrency = saveSection == "concurrency";
            bool saveVerification = saveSection == "verification";
            bool saveTimeouts = saveSection == "timeouts";
            var requestedClusterId = vm.SelectedClusterId;
            await HydrateOptionsAsync(vm, ct);
            vm.NativeQcow2RuntimeAvailable =
                true;
            vm.SupportsDiskVerificationSettings = MigrationDb is MigrationDbContext;
            if (saveVerification && !vm.SupportsDiskVerificationSettings && vm.DiskVerificationHundredths.HasValue)
                ModelState.AddModelError(nameof(vm.DiskVerificationHundredths),
                    "Custom disk verification requires the dedicated migration database.");
            vm.VCenterPasswordSaved = !string.IsNullOrEmpty((await _vcenterSettings.ReadAsync(ct)).EncryptedPassword);
            // vCenter is optional; when configured require a complete endpoint and identity.
            if (saveVCenter)
            {
            if (string.IsNullOrWhiteSpace(vm.VCenterServer) != string.IsNullOrWhiteSpace(vm.VCenterUsername))
                ModelState.AddModelError(nameof(vm.VCenterServer), "Provide both vCenter server and username, or leave both empty.");
            if (!string.IsNullOrWhiteSpace(vm.VCenterServer))
            {
                var raw = vm.VCenterServer.Trim();
                if (!raw.Contains("://", StringComparison.Ordinal)) raw = "https://" + raw;
                if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                string.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length > 0 ||
                uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
                    ModelState.AddModelError(nameof(vm.VCenterServer), "Enter a valid HTTPS vCenter hostname without a path.");
            }

            var priorVcenter = await _vcenterSettings.ReadAsync(ct);
            if (!string.IsNullOrWhiteSpace(vm.VCenterServer) &&
                string.IsNullOrEmpty(vm.VCenterPassword) &&
                (string.IsNullOrEmpty(priorVcenter.EncryptedPassword) ||
                 !string.Equals(priorVcenter.Server, vm.VCenterServer.Trim(), StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(priorVcenter.Username, vm.VCenterUsername?.Trim(), StringComparison.Ordinal)))
                ModelState.AddModelError(nameof(vm.VCenterPassword), "Enter the vCenter password for this server and username.");

            }
            if (requestedClusterId <= 0 || !vm.ClusterOptions.Any(x => x.Value == requestedClusterId.ToString()))
                ModelState.AddModelError(nameof(vm.SelectedClusterId), "Select a valid cluster.");

            // Reject missing or tampered selection lists. A partial form post
            // must never disable migration sources without operator intent.
            var selectedDatastores = new List<MigrationDatastoreChoice>();
            if (saveDatastores)
            {
            var validStorages = vm.StorageOptions.Select(o => o.Value).ToHashSet(StringComparer.Ordinal);
            if (vm.Datastores is null || vm.Datastores.Count != validStorages.Count ||
                vm.Datastores.Any(x => !validStorages.Contains(x.StorageIdentifier)) ||
                vm.Datastores.GroupBy(x => x.StorageIdentifier, StringComparer.Ordinal).Any(g => g.Count() != 1))
                ModelState.AddModelError(nameof(vm.Datastores),
                    "The datastore list changed. Reload Migration Settings before saving.");
            selectedDatastores = vm.Datastores?.Where(x => x.Enabled).ToList() ??
                new List<MigrationDatastoreChoice>();
            if (selectedDatastores.Count == 0)
                ModelState.AddModelError(nameof(vm.Datastores),
                    "Enable at least one migration datastore.");
            foreach (var datastore in selectedDatastores)
                if (!vm.HostOptions.Any(o => o.Value == datastore.ProxmoxHostId.ToString()))
                    ModelState.AddModelError(nameof(vm.Datastores),
                        $"Select a valid Proxmox host for {datastore.StorageIdentifier}.");
            var primaryDatastore = selectedDatastores.FirstOrDefault();
            vm.SelectedHostId = primaryDatastore?.ProxmoxHostId ?? 0;
            vm.SelectedStorageIdentifier = primaryDatastore?.StorageIdentifier;
            }

            if (saveVmid && vm.StartingVmId is < 100 or > 999999999)
                ModelState.AddModelError(nameof(vm.StartingVmId),
                    "Starting VMID must be between 100 and 999999999.");

            if (saveConcurrency && vm.MaxParallelMigrations is < 1 or > 50)
                ModelState.AddModelError(nameof(vm.MaxParallelMigrations), "Select between 1 and 50 parallel migrations.");

            if (saveTimeouts && vm.GuestPrepTimeoutMinutes is < 5 or > 120)
                ModelState.AddModelError(nameof(vm.GuestPrepTimeoutMinutes), "Select between 5 and 120 minutes.");
            if (saveTimeouts && vm.VmwareShutdownTimeoutMinutes is < 1 or > 120)
                ModelState.AddModelError(nameof(vm.VmwareShutdownTimeoutMinutes), "Select between 1 and 120 minutes.");
            if (saveTimeouts && vm.GuestAgentStartupTimeoutMinutes is < 5 or > 180)
                ModelState.AddModelError(nameof(vm.GuestAgentStartupTimeoutMinutes), "Select between 5 and 180 minutes.");
            if (saveTimeouts && vm.GuestVerificationTimeoutMinutes is < 5 or > 180)
                ModelState.AddModelError(nameof(vm.GuestVerificationTimeoutMinutes), "Select between 5 and 180 minutes.");

            if (!ModelState.IsValid)
            {
                TempData["ErrorMessage"] = "Please fix the validation errors.";
                return View(vm);
            }

            // ---------------------------------------------------------------------
            // Local helpers – used only with in-memory LINQ, not EF expression trees
            // ---------------------------------------------------------------------
            static string NormalizePath(string? path)
            {
                if (string.IsNullOrWhiteSpace(path)) return string.Empty;
                var p = path.Trim();
                if (p.EndsWith("/"))
                    p = p.TrimEnd('/');
                return p;
            }

            static bool IpMatches(string? nfsIps, string? serverIp)
            {
                if (string.IsNullOrWhiteSpace(nfsIps) || string.IsNullOrWhiteSpace(serverIp))
                    return false;

                var ip = serverIp.Trim();
                var candidates = nfsIps
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                return candidates.Any(c => string.Equals(c, ip, StringComparison.OrdinalIgnoreCase));
            }

            // Resolve the exact ONTAP volume independently for each enabled
            // Proxmox source datastore. Never reuse another datastore's UUID.
            var volumeIdsByStorage = new Dictionary<string, int?>(StringComparer.Ordinal);
            foreach (var datastore in selectedDatastores)
            {
                int? selectedNetappVolumeId = null;
    
                // 1) Inventory storage for this cluster + PVE storage id (pure EF → OK)
                var invStorage = await _qdb.InventoryStorages
                    .AsNoTracking()
                    .FirstOrDefaultAsync(i =>
                        i.ClusterId == vm.SelectedClusterId &&
                        i.StorageId == datastore.StorageIdentifier,
                        ct);
    
                if (invStorage != null)
                {
                    var serverIp = invStorage.Server;
                    var export = NormalizePath(invStorage.Export);
    
                    if (!string.IsNullOrWhiteSpace(serverIp) && !string.IsNullOrWhiteSpace(export))
                    {
                        // 2) Load all inventory NetApp volumes into memory
                        var invNetappVolumes = await _qdb.InventoryNetappVolumes
                            .AsNoTracking()
                            .ToListAsync(ct);
    
                        // 3) Now use helpers in LINQ-to-objects (NOT EF)
                        var invVol = invNetappVolumes.FirstOrDefault(v =>
                            IpMatches(v.NfsIps, serverIp) &&
                            string.Equals(NormalizePath(v.JunctionPath), export, StringComparison.OrdinalIgnoreCase));
    
                        if (invVol != null)
                        {
                            // 4) Find enabled SelectedNetappVolumes row by UUID (simple EF predicate → OK)
                            var selVol = await _db.SelectedNetappVolumes
                                .AsNoTracking()
                                .FirstOrDefaultAsync(v =>
                                    v.Disabled != true &&
                                    v.Uuid == invVol.VolumeUuid,
                                    ct);
    
                            if (selVol != null)
                            {
                                selectedNetappVolumeId = selVol.Id;
                            }
                            else
                            {
                                _logger.LogWarning(
                                    "Migration Settings: no enabled SelectedNetappVolume found for UUID {Uuid} (cluster {ClusterId}, storage {StorageId})",
                                    invVol.VolumeUuid, vm.SelectedClusterId, datastore.StorageIdentifier);
                            }
                        }
                        else
                        {
                            _logger.LogWarning(
                                "Migration Settings: no InventoryNetappVolume match for server {Server} export {Export} " +
                                "(cluster {ClusterId}, storage {StorageId})",
                                serverIp, export, vm.SelectedClusterId, datastore.StorageIdentifier);
                        }
                    }
                }
                else
                {
                    _logger.LogWarning(
                        "Migration Settings: InventoryStorage not found for cluster {ClusterId}, storage {StorageId}",
                        vm.SelectedClusterId, datastore.StorageIdentifier);
                }
    
                // Optional fallback: old name-based mapping
                if (selectedNetappVolumeId == null)
                {
                    var fallbackId = await _db.SelectedNetappVolumes
                        .AsNoTracking()
                        .Where(v => v.Disabled != true &&
                                    v.VolumeName == datastore.StorageIdentifier)
                        .Select(v => (int?)v.Id)
                        .FirstOrDefaultAsync(ct);
    
                    if (fallbackId != null)
                    {
                        _logger.LogInformation(
                            "Migration Settings: falling back to name-based SelectedNetappVolume match for storage {StorageId}",
                            datastore.StorageIdentifier);
                        selectedNetappVolumeId = fallbackId;
                    }
                }
                volumeIdsByStorage.Add(datastore.StorageIdentifier, selectedNetappVolumeId);
            }

            // Storage pinning is enforced by each queued disk method when
            // applicable. The removed native-feature switch must not reject
            // unrelated migration Settings edits.

            // The migration selection, NetApp volume and vCenter secrets
            // cannot change under an active or retained migration owner.
            // Use the SAME process admission gate and SERIALIZABLE database
            // transaction as the durable lease record, so another BareProx
            // instance cannot acquire its singleton lease midway through
            // this Settings update.
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                if (_runner.IsRunning ||
                    MigrationAutomationQueueStageController.IsRunning ||
                    MigrationAutomationQueueStageController.IsNativeDispatchScheduled ||
                    MigrationQueueControlGate.NativeRunning)
                {
                    ModelState.AddModelError(nameof(vm.SelectedClusterId),
                        "Migration settings are locked during an active migration.");
                    return View(vm);
                }
                await using var transaction = await MigrationDb.Database
                    .BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
                if (await MigrationDb.Set<MigrationRunLease>().AsNoTracking()
                        .AnyAsync(x => x.Id == 1, ct))
                {
                    ModelState.AddModelError(nameof(vm.SelectedClusterId),
                        "Another migration owns or retains the global lease. Reconcile its VMware/ONTAP/Proxmox state before changing migration settings.");
                    TempData["ErrorMessage"] = "Migration settings cannot change while a global migration lease is held.";
                    return View(vm);
                }
                // Orphaned native claims can survive without the singleton
                // lease after interruption. Do not change destination,
                // source credentials or worker capacity while durable
                // native VM or OS execution ownership remains unresolved.
                if (await MigrationDb.Set<MigrationNativeAttemptLease>()
                        .AsNoTracking().AnyAsync(ct) ||
                    await MigrationDb.Set<MigrationNativeExecutionLease>()
                        .AsNoTracking().AnyAsync(ct))
                {
                    ModelState.AddModelError(nameof(vm.SelectedClusterId),
                        "Native VM or OS execution ownership is retained even though the global lease may be missing. Review Recovery before changing migration settings.");
                    TempData["ErrorMessage"] = "Migration settings are locked until native ownership is reconciled.";
                    return View(vm);
                }

            // ---------------------------------------------------------------------
            // Save all datastore selections for this cluster.
            // Preserve existing IDs: queued plans pin the selected row, and
            // rewriting its host/storage/volume would invalidate that evidence.
            // ---------------------------------------------------------------------
            // Revalidate the actual infrastructure selections under the same
            // queue gate used by infrastructure removal and migration reset.
            // A form loaded before a storage/controller change cannot recreate
            // a dangling migration target.
            if (!await _db.FeatureToggles.AsNoTracking().AnyAsync(x =>
                    x.Key == "ExperimentalExtra" && x.Enabled, ct) ||
                await _db.FeatureToggles.AsNoTracking().AnyAsync(x =>
                    x.Key == "MigrationResetPending" && x.Enabled, ct) ||
                !await _db.ProxmoxClusters.AsNoTracking().AnyAsync(x => x.Id == vm.SelectedClusterId, ct))
            {
                TempData["ErrorMessage"] = "Migration or its Proxmox cluster is no longer available. Reload settings.";
                return RedirectToAction(nameof(Settings), new { pane = saveSection });
            }

            foreach (var datastore in selectedDatastores)
            {
                var volumeId = volumeIdsByStorage[datastore.StorageIdentifier];
                if (!await _db.SelectedStorages.AsNoTracking().AnyAsync(x =>
                        x.ClusterId == vm.SelectedClusterId && x.StorageIdentifier == datastore.StorageIdentifier, ct) ||
                    !await _db.ProxmoxHosts.AsNoTracking().AnyAsync(x =>
                        x.ClusterId == vm.SelectedClusterId && x.Id == datastore.ProxmoxHostId, ct) ||
                    !volumeId.HasValue ||
                    !await _db.SelectedNetappVolumes.AsNoTracking().AnyAsync(x =>
                        x.Id == volumeId.Value && x.Disabled != true, ct))
                {
                    TempData["ErrorMessage"] = "Storage or host selection changed for " + datastore.StorageIdentifier +
                        ". Reload Migration Settings and review the mapping.";
                    return RedirectToAction(nameof(Settings), new { clusterId = vm.SelectedClusterId, pane = saveSection });
                }
            }

            var storedDatastores = await MigrationDb.Set<MigrationSelection>()
                .Where(x => x.ClusterId == vm.SelectedClusterId)
                .OrderBy(x => x.Id).ToListAsync(ct);

            // Only settings represented by the selected section may be changed.
            // New datastore rows inherit the current canonical cluster limits.
            var canonical = storedDatastores.FirstOrDefault();
            if ((saveConcurrency || saveTimeouts) && canonical is null)
            {
                ModelState.AddModelError("", "Save at least one migration datastore for this cluster first.");
                return View(vm);
            }
            if (saveDatastores)
            {
            if (storedDatastores.GroupBy(x => x.StorageIdentifier, StringComparer.Ordinal)
                .Any(g => g.Count() > 1))
            {
                ModelState.AddModelError(nameof(vm.Datastores),
                    "Duplicate migration datastore configuration exists. Resolve it before editing.");
                return View(vm);
            }

            var storedIds = storedDatastores.Select(x => x.Id).ToArray();
            var pinnedIds = (await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                .Where(q => q.MigrationSelectionIdAtQueue.HasValue &&
                    storedIds.Contains(q.MigrationSelectionIdAtQueue.Value))
                .Select(q => q.MigrationSelectionIdAtQueue!.Value).Distinct().ToListAsync(ct))
                .ToHashSet();

            // Older queues did not pin their source selection. Preserve the
            // original first row while they exist so legacy jobs cannot drift.
            bool hasLegacyQueue = await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                .AnyAsync(q => !q.MigrationSelectionIdAtQueue.HasValue &&
                    q.Status != "Archived", ct);

            foreach (var stored in storedDatastores)
            {
                var selected = selectedDatastores.FirstOrDefault(x =>
                    string.Equals(x.StorageIdentifier, stored.StorageIdentifier, StringComparison.Ordinal));
                var changed = selected is null ||
                    selected.ProxmoxHostId != stored.ProxmoxHostId ||
                    volumeIdsByStorage[selected.StorageIdentifier] != stored.SelectedNetappVolumeId;
                var isLegacyDefault = hasLegacyQueue && stored == storedDatastores[0];
                if (changed && (pinnedIds.Contains(stored.Id) || isLegacyDefault))
                {
                    ModelState.AddModelError(nameof(vm.Datastores),
                        $"Datastore {stored.StorageIdentifier} is referenced by queued or retained migration history. " +
                        "Keep its host and ONTAP volume unchanged until those queue records are safely removed.");
                    TempData["ErrorMessage"] = "Migration datastore changes would invalidate existing queue bindings.";
                    return View(vm);
                }

                if (selected is null)
                {
                    MigrationDb.Set<MigrationSelection>().Remove(stored);
                    continue;
                }

                stored.ProxmoxHostId = selected.ProxmoxHostId;
                stored.SelectedNetappVolumeId = volumeIdsByStorage[selected.StorageIdentifier];
                stored.UpdatedAt = DateTime.UtcNow;
            }

            foreach (var selected in selectedDatastores.Where(option =>
                storedDatastores.All(stored =>
                    !string.Equals(stored.StorageIdentifier, option.StorageIdentifier, StringComparison.Ordinal))))
            {
                MigrationDb.Set<MigrationSelection>().Add(new MigrationSelection
                {
                    ClusterId = vm.SelectedClusterId,
                    ProxmoxHostId = selected.ProxmoxHostId,
                    StorageIdentifier = selected.StorageIdentifier,
                    SelectedNetappVolumeId = volumeIdsByStorage[selected.StorageIdentifier],
                    MaxParallelMigrations = canonical?.MaxParallelMigrations ?? 10,
                    GuestPrepTimeoutMinutes = canonical?.GuestPrepTimeoutMinutes ?? 35,
                    VmwareShutdownTimeoutMinutes = canonical?.VmwareShutdownTimeoutMinutes ?? 15,
                    GuestAgentStartupTimeoutMinutes = canonical?.GuestAgentStartupTimeoutMinutes ?? 20,
                    GuestVerificationTimeoutMinutes = canonical?.GuestVerificationTimeoutMinutes ?? 20,
                    UpdatedAt = DateTime.UtcNow
                });
            }

            }
            if (saveConcurrency || saveTimeouts)
            {
                foreach (var stored in storedDatastores)
                {
                    if (saveConcurrency) stored.MaxParallelMigrations = vm.MaxParallelMigrations;
                    if (saveTimeouts)
                    {
                        stored.GuestPrepTimeoutMinutes = vm.GuestPrepTimeoutMinutes;
                        stored.VmwareShutdownTimeoutMinutes = vm.VmwareShutdownTimeoutMinutes;
                        stored.GuestAgentStartupTimeoutMinutes = vm.GuestAgentStartupTimeoutMinutes;
                        stored.GuestVerificationTimeoutMinutes = vm.GuestVerificationTimeoutMinutes;
                    }
                    stored.UpdatedAt = DateTime.UtcNow;
                }
            }

            // Keep the preference separate from MigrationSelections so a
            // first-run or upgraded dedicated SQLite store never rewrites
            // historical queue configuration or legacy MainDB records.
            if (saveVmid)
            {
            var vmidPreference = await MigrationDb.Set<MigrationVmIdPreference>()
                .SingleOrDefaultAsync(x => x.ClusterId == vm.SelectedClusterId, ct);
            if (vmidPreference is null)
                MigrationDb.Set<MigrationVmIdPreference>().Add(new MigrationVmIdPreference
                {
                    ClusterId = vm.SelectedClusterId,
                    StartingVmId = vm.StartingVmId
                });
            else
                vmidPreference.StartingVmId = vm.StartingVmId;
            }

            if (saveVerification && vm.SupportsDiskVerificationSettings)
            {
                var preferences = MigrationDb.Set<MigrationDiskVerificationPreference>();
                var diskVerification = await preferences.SingleOrDefaultAsync(
                    x => x.ClusterId == vm.SelectedClusterId, ct);
                if (vm.DiskVerificationHundredths is int hundredths)
                {
                    // Older releases read whole percentages. Round up so a
                    // downgrade preserves at least the selected coverage.
                    var wholePercent = (hundredths + 99) / 100;
                    if (diskVerification is null)
                        preferences.Add(new MigrationDiskVerificationPreference
                        {
                            ClusterId = vm.SelectedClusterId,
                            Percent = wholePercent,
                            PercentHundredths = hundredths
                        });
                    else
                    {
                        diskVerification.Percent = wholePercent;
                        diskVerification.PercentHundredths = hundredths;
                    }
                }
                else if (diskVerification is not null)
                    preferences.Remove(diskVerification);
            }

            // A blank password keeps the current encrypted secret only if the endpoint and username match.
            if (saveVCenter)
            {
            try
            {
                await _vcenterSettings.SetAsync(vm.VCenterServer, vm.VCenterUsername,
                    vm.VCenterPassword, vm.VCenterAllowUntrustedCertificate, ct);
            }
            catch (InvalidOperationException ex)
            {
                ModelState.AddModelError(nameof(vm.VCenterPassword), ex.Message);
                TempData["ErrorMessage"] = "Please fix the validation errors.";
                return View(vm);
            }
            }
            await MigrationDb.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                TempData["MigrationSettingsSuccessMessage"] = "Settings saved.";
                return RedirectToAction(nameof(Settings), new { clusterId = vm.SelectedClusterId, pane = saveSection });
            }
            finally
            {
                MigrationQueueControlGate.Sync.Release();
            }
        }



        private async Task LoadVCenterSettingsAsync(MigrationSettingsViewModel vm, CancellationToken ct)
        {
            var vc = await _vcenterSettings.ReadAsync(ct);
            vm.VCenterServer = vc.Server;
            vm.VCenterUsername = vc.Username;
            vm.VCenterAllowUntrustedCertificate = vc.AllowUntrustedCertificate;
            vm.VCenterPasswordSaved = !string.IsNullOrEmpty(vc.EncryptedPassword);
        }

        /// <summary>
        /// Fills dropdowns for the Settings view (clusters/hosts/storages).
        /// </summary>
        private async Task HydrateOptionsAsync(MigrationSettingsViewModel vm, CancellationToken ct)
        {
            var clusters = await _db.ProxmoxClusters
                .AsNoTracking()
                .OrderBy(c => c.Name)
                .ToListAsync(ct);

            vm.ClusterOptions = clusters.Select(c => new SelectListItem
            {
                Value = c.Id.ToString(),
                Text = c.Name
            }).ToList();

            if (vm.SelectedClusterId == 0 && vm.ClusterOptions.Any())
                vm.SelectedClusterId = int.Parse(vm.ClusterOptions.First().Value);

            var hosts = await _db.ProxmoxHosts.AsNoTracking()
                .Where(h => h.ClusterId == vm.SelectedClusterId)
                .OrderBy(h => h.Hostname ?? h.HostAddress)
                .ToListAsync(ct);

            vm.HostOptions = hosts.Select(h => new SelectListItem
            {
                Value = h.Id.ToString(),
                Text = string.IsNullOrWhiteSpace(h.Hostname) ? h.HostAddress : h.Hostname!
            }).ToList();

            // ---------------------------------------------------------------------
            // Storage options
            // ---------------------------------------------------------------------
            static string NormalizePath(string? path)
            {
                if (string.IsNullOrWhiteSpace(path)) return string.Empty;
                var p = path.Trim();
                if (p.EndsWith("/"))
                    p = p.TrimEnd('/');
                return p;
            }

            static bool IpMatches(string? nfsIps, string? serverIp)
            {
                if (string.IsNullOrWhiteSpace(nfsIps) || string.IsNullOrWhiteSpace(serverIp))
                    return false;

                var ip = serverIp.Trim();
                var candidates = nfsIps
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                return candidates.Any(c => string.Equals(c, ip, StringComparison.OrdinalIgnoreCase));
            }

            // Proxmox-selected storages for this cluster (main DB)
            var selectedStorages = await _db.SelectedStorages
                .AsNoTracking()
                .Where(s => s.ClusterId == vm.SelectedClusterId)
                .ToListAsync(ct);

            // Inventory storages for this cluster (Query DB)
            var invStorages = await _qdb.InventoryStorages
                .AsNoTracking()
                .Where(i => i.ClusterId == vm.SelectedClusterId)
                .ToListAsync(ct);

            // All inventory NetApp volumes (Query DB)
            var invNetappVolumes = await _qdb.InventoryNetappVolumes
                .AsNoTracking()
                .ToListAsync(ct);

            // All *enabled* NetApp volumes that the user has selected (main DB)
            var selectedNetappVolumes = await _db.SelectedNetappVolumes
                .AsNoTracking()
                .Where(v => v.Disabled != true)   // instead of !v.Disabled
                .ToListAsync(ct);

            var storageOptions = new List<SelectListItem>();

            foreach (var s in selectedStorages)
            {
                if (string.IsNullOrWhiteSpace(s.StorageIdentifier))
                    continue;

                // 1) Match SelectedStorage -> InventoryStorage on (ClusterId, StorageId)
                var inv = invStorages.FirstOrDefault(i =>
                    string.Equals(i.StorageId, s.StorageIdentifier, StringComparison.OrdinalIgnoreCase));

                if (inv == null)
                    continue; // storage not discovered in QueryDB → skip

                var serverIp = inv.Server;
                var exportPath = NormalizePath(inv.Export);

                if (string.IsNullOrWhiteSpace(serverIp) || string.IsNullOrWhiteSpace(exportPath))
                    continue;

                // 2) Match InventoryStorage(Server, Export) -> InventoryNetappVolumes(NfsIps, JunctionPath)
                var invVol = invNetappVolumes.FirstOrDefault(v =>
                    IpMatches(v.NfsIps, serverIp) &&
                    string.Equals(NormalizePath(v.JunctionPath), exportPath, StringComparison.OrdinalIgnoreCase));

                if (invVol == null)
                    continue; // no matching NetApp volume in inventory → skip

                // 3) Check that the volume exists in SelectedNetappVolumes and is NOT disabled
                var selVol = selectedNetappVolumes.FirstOrDefault(v =>
                    string.Equals(v.Uuid, invVol.VolumeUuid, StringComparison.OrdinalIgnoreCase));

                if (selVol == null)
                    continue; // not selected on NetApp side (or disabled) → skip

                // 4) Build display label
                var pveName = s.StorageIdentifier;
                var netappName = selVol.VolumeName;

                string label;
                if (string.Equals(pveName, netappName, StringComparison.OrdinalIgnoreCase))
                    label = pveName; // same name on both sides
                else
                    label = $"{pveName} ↔ {netappName}"; // show mapping when names differ

                storageOptions.Add(new SelectListItem
                {
                    Value = pveName, // what the wizard will send back in vm.SelectedStorageIdentifier
                    Text = label
                });
            }

            // Sort by label for nicer UX
            vm.StorageOptions = storageOptions
                .DistinctBy(x => x.Value, StringComparer.Ordinal)
                .OrderBy(x => x.Text, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }



        // =====================================================================
        // Capabilities (node bridges, SDN, VirtIO ISOs, catalogs)
        // =====================================================================

        /// <summary>
        /// Returns capability lists used to populate the wizard (CPU types, SCSI, NICs, bridges/VLANs, VirtIO ISOs).
        /// </summary>
        [HttpGet("Capabilities")]
        [Produces(MediaTypeNames.Application.Json)]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> Capabilities(CancellationToken ct, int? selectionId = null,
            bool isosOnly = false, bool refresh = false)
        {
            try
            {
                if (_migrationRouting.IsUnavailable)
                    return StatusCode(503, new { error = "Migration database is unavailable." });
                return await LoadCapabilitiesAsync(ct, selectionId, isosOnly, refresh);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Navigation can cancel a capability read or an on-demand refresh.
                _logger.LogDebug("Client canceled the Migration Capabilities request.");
                return new EmptyResult();
            }
        }

        [HttpGet("VmTags")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> VmTags(CancellationToken ct, int? selectionId = null, int? clusterId = null)
        {
            if (_migrationRouting.IsUnavailable)
                return StatusCode(503, new { error = "Migration database is unavailable." });
            if (selectionId.HasValue && clusterId.HasValue)
                return BadRequest(new { error = "Choose either a migration selection or a cluster." });
            var selections = MigrationDb.Set<MigrationSelection>().AsNoTracking();
            // The tag catalog is cluster-wide. For cluster browsing, use
            // a configured host in that cluster, independent of datastore.
            if (clusterId.HasValue && !await selections.AnyAsync(x => x.ClusterId == clusterId.Value, ct))
                return NotFound(new { error = "The Proxmox migration cluster is unavailable." });
            var selection = clusterId.HasValue ? null : selectionId.HasValue
                ? await selections.SingleOrDefaultAsync(x => x.Id == selectionId.Value, ct)
                : await selections.OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
            var targetClusterId = clusterId ?? selection?.ClusterId;
            if (!targetClusterId.HasValue) return NotFound(new { error = "Set a Proxmox migration target to browse its tags." });
            var hosts = _db.ProxmoxHosts.AsNoTracking().Where(h => h.ClusterId == targetClusterId.Value);
            // The browser has a 15-second deadline. Keep the existing
            // 12-second server budget so there is time to return the result.
            if (clusterId.HasValue)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var budget = TimeSpan.FromSeconds(12);
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                deadline.CancelAfter(budget);
                try
                {
                    var candidates = await hosts.OrderBy(h => h.Id).ToListAsync(deadline.Token);
                    for (int i = 0; i < candidates.Count; i++)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        var remaining = budget - System.Diagnostics.Stopwatch.GetElapsedTime(started);
                        if (remaining <= TimeSpan.Zero) break;
                        // Reserve a share of the remaining budget for each
                        // other host, even if the first one is unreachable.
                        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                        attempt.CancelAfter(TimeSpan.FromTicks(Math.Max(1L, remaining.Ticks / (candidates.Count - i))));
                        var candidate = candidates[i];
                        try
                        {
                            var node = string.IsNullOrWhiteSpace(candidate.Hostname) ? candidate.HostAddress : candidate.Hostname;
                            var policy = await _migration.GetVmTagPolicyAsync(node, targetClusterId.Value, attempt.Token);
                            deadline.Token.ThrowIfCancellationRequested();
                            attempt.Token.ThrowIfCancellationRequested();
                            return Ok(policy);
                        }
                        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { throw; }
                        catch (Exception error)
                        {
                            _logger.LogDebug("Proxmox migration tags unavailable on cluster {ClusterId}, host {HostId} ({ErrorType}).",
                                targetClusterId.Value, candidate.Id, error.GetType().Name);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new EmptyResult(); }
                catch (Exception error)
                {
                    _logger.LogDebug("Proxmox migration cluster tags unavailable ({ErrorType}).", error.GetType().Name);
                }
                return StatusCode(503, new { error = "Proxmox tags could not be loaded." });
            }

            // An individual migration remains pinned to its selected host.
            var host = await hosts.SingleOrDefaultAsync(h => h.Id == selection!.ProxmoxHostId, ct);
            if (host is null) return NotFound(new { error = "The Proxmox migration host is unavailable." });

            using var selectedDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            selectedDeadline.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                var node = string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname;
                return Ok(await _migration.GetVmTagPolicyAsync(node, targetClusterId.Value, selectedDeadline.Token));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new EmptyResult(); }
            catch (Exception error)
            {
                _logger.LogDebug("Proxmox migration tags unavailable ({ErrorType}).", error.GetType().Name);
                return StatusCode(503, new { error = "Proxmox tags could not be loaded." });
            }
        }

        private async Task<IActionResult> LoadCapabilitiesAsync(CancellationToken ct, int? selectionId,
            bool isosOnly, bool refresh)
        {
            var selections = MigrationDb.Set<MigrationSelection>().AsNoTracking();
            var selection = selectionId.HasValue
                ? await selections.SingleOrDefaultAsync(x => x.Id == selectionId.Value, ct)
                : await selections.OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
            if (selection is null)
                return selectionId.HasValue ? NotFound(new { error = "Migration selection no longer exists." }) :
                    Ok(new MigrationCapabilities { RefreshIncomplete = refresh });
            var host = await _db.ProxmoxHosts.AsNoTracking()
                .SingleOrDefaultAsync(h => h.Id == selection.ProxmoxHostId && h.ClusterId == selection.ClusterId, ct);
            if (host is null) return Ok(new MigrationCapabilities { RefreshIncomplete = refresh });

            var node = string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname;
            var caps = await _migration.GetMigrationCapabilitiesAsync(node, selection.ClusterId, isosOnly, refresh, ct);
            if (refresh && !isosOnly && selection.SelectedNetappVolumeId is > 0)
            {
                var volume = await _db.SelectedNetappVolumes.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == selection.SelectedNetappVolumeId && x.Disabled != true, ct);
                if (volume is not null && Guid.TryParse(volume.Uuid, out var uuid) && uuid != Guid.Empty)
                {
                    try { await _capabilities.GetOntapCloneSupportAsync(volume.NetappControllerId, uuid, ct, refresh: true); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        caps.RefreshIncomplete = true;
                        _logger.LogDebug("ONTAP migration capability refresh unavailable ({ErrorType}).", error.GetType().Name);
                    }
                }
            }
            return Ok(caps);
        }

        // =====================================================================
        // Datastore inventory — server refreshes; browsers read QueryDB
        // =====================================================================

        /// <summary>
        /// Legacy array response for readers of /Migration/Scan. It is now a
        /// read-only view of the server-owned inventory, NOT a live SSH scan.
        /// Queue admission and cutover retain independent live source checks.
        /// </summary>
        /// <summary>
        /// Combine independent, server-maintained inventories from every
        /// configured source datastore. No HTTP request launches a live scan.
        /// Each item carries its original MigrationSelection ID, preserving
        /// unambiguous source-specific capability and VMID resolution.
        /// </summary>
        private async Task<MigrationDatastoreInventoryService.InventoryView> ReadCombinedMigrationInventoryAsync(
            CancellationToken ct)
        {
            var selections = await MigrationDb.Set<MigrationSelection>().AsNoTracking()
                .Where(x => x.ClusterId > 0 && x.ProxmoxHostId > 0 &&
                    !string.IsNullOrWhiteSpace(x.StorageIdentifier))
                .OrderBy(x => x.Id).ToListAsync(ct);
            if (selections.Count == 0)
                return await _datastoreInventory.ReadAsync(null, ct);

            var views = new List<(MigrationSelection Selection,
                MigrationDatastoreInventoryService.InventoryView Inventory)>(selections.Count);
            foreach (var selection in selections)
            {
                var inventory = await _datastoreInventory.ReadAsync(selection, ct);
                foreach (var item in inventory.Items)
                {
                    item.MigrationSelectionId = selection.Id;
                    item.MigrationDatastore = selection.StorageIdentifier;
                }
                views.Add((selection, inventory));
            }

            if (views.Count == 1)
                return views[0].Inventory;

            var errors = views
                .Where(x => !string.IsNullOrWhiteSpace(x.Inventory.Error))
                .Select(x => x.Selection.StorageIdentifier + ": " + x.Inventory.Error)
                .Distinct(StringComparer.Ordinal).ToArray();
            var complete = views.All(x => x.Inventory.LastSuccessUtc.HasValue);
            return new MigrationDatastoreInventoryService.InventoryView(
                Items: views.SelectMany(x => x.Inventory.Items)
                    .OrderBy(x => x.MigrationDatastore, StringComparer.Ordinal)
                    .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
                LastSuccessUtc: complete
                    ? views.Min(x => x.Inventory.LastSuccessUtc) : null,
                RefreshRunning: views.Any(x => x.Inventory.RefreshRunning),
                RefreshPending: views.Any(x => x.Inventory.RefreshPending),
                LastAttemptUtc: views.Max(x => x.Inventory.LastAttemptUtc),
                Error: errors.Length == 0 ? null : string.Join("; ", errors),
                Revision: string.Join(";", views.Select(x =>
                    x.Selection.Id + ":" + (x.Inventory.Revision ?? "pending"))),
                // Keep per-datastore clone split status visible; a single
                // percentage across unrelated volumes would be misleading.
                CloneSplit: null,
                DatastoreSplits: views.Select(x =>
                    new MigrationDatastoreInventoryService.DatastoreCloneSplitStatus(
                        x.Selection.Id, x.Selection.StorageIdentifier,
                        x.Inventory.CloneSplit)).ToArray());
        }

        [HttpGet("Scan")]
        [Produces(MediaTypeNames.Application.Json)]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> Scan(CancellationToken ct)
        {
            var inventory = await ReadCombinedMigrationInventoryAsync(ct);
            return Ok(inventory.Items);
        }

        [HttpGet("ScanInventory")]
        [Produces(MediaTypeNames.Application.Json)]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> ScanInventory(CancellationToken ct)
        {
            return Ok(await ReadCombinedMigrationInventoryAsync(ct));
        }

        [HttpPost("ScanRefresh")]
        [ValidateAntiForgeryToken]
        [Produces(MediaTypeNames.Application.Json)]
        public async Task<IActionResult> ScanRefresh(CancellationToken ct)
        {
            bool configured = await MigrationDb.Set<MigrationSelection>().AsNoTracking()
                .AnyAsync(x => x.ClusterId > 0 && x.ProxmoxHostId > 0 &&
                    !string.IsNullOrWhiteSpace(x.StorageIdentifier), ct);
            if (!configured)
                return BadRequest(new { error = "Configure a migration datastore first." });
            return Accepted(new { state = _datastoreInventory.RequestRefresh() });
        }

        // =====================================================================
        // Queue (list/add/edit/remove + logs)
        // =====================================================================

        /// <summary>
        /// Starts the queue runner. (JSON; no CSRF token.)
        /// </summary>
        // Explicit runner state for the Migration page. Never infer activity from queue rows.
        [HttpGet("QueueState")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        [Produces(MediaTypeNames.Application.Json)]
        public async Task<IActionResult> QueueState(CancellationToken ct)
        {
            var manualRunning = _runner.IsRunning;
            var automatedRunning = MigrationAutomationQueueStageController.IsRunning;
            var nativeRunning = MigrationQueueControlGate.NativeRunning;
            var nativeDispatchScheduled =
                MigrationAutomationQueueStageController.IsNativeDispatchScheduled;
            // A held persistent lease can belong to a different BareProx
            // instance or to an interrupted run. Neither is proof that
            // workers are currently alive, but both must block Run Queue.
            string? stoppedOwnershipReason = null;
            if (!manualRunning && !automatedRunning && !nativeRunning && !nativeDispatchScheduled)
            {
                await MigrationQueueControlGate.Sync.WaitAsync(ct);
                try
                {
                    var result = await MigrationStoppedJobReleaseService.ReconcileAsync(MigrationDb, _runner, ct);
                    stoppedOwnershipReason = result.Reason;
                }
                finally { MigrationQueueControlGate.Sync.Release(); }
                await TryReleaseTerminalLocalQueueLeaseAsync(ct);
            }
            var currentLeaseToken = await MigrationDb.Set<MigrationRunLease>().AsNoTracking()
                .Where(x => x.Id == 1).Select(x => (Guid?)x.Token).SingleOrDefaultAsync(ct);
            var databaseLeaseHeld = currentLeaseToken.HasValue;
            var currentLeaseTag = currentLeaseToken.HasValue
                ? MigrationDistributedStopWatcher.LeaseTag(currentLeaseToken.Value) : null;
            var durableStopRequested = currentLeaseTag is not null &&
                await MigrationDb.Set<MigrationQueueLog>().AsNoTracking().AnyAsync(x =>
                    x.Step == MigrationDistributedStopWatcher.RequestStep && x.DataJson == currentLeaseTag, ct);
            // The singleton row may have been lost during interrupted
            // recovery while an independent native source/OS execution
            // claim survives. Database lease admission already blocks this;
            // expose the same invariant so the queue UI cannot advertise
            // Run queue as available in an orphaned-claim state.
            var nativeAttemptClaimsHeld = await MigrationDb.Set<MigrationNativeAttemptLease>()
                .AsNoTracking().AnyAsync(ct);
            var nativeExecutionLeasesHeld = await MigrationDb.Set<MigrationNativeExecutionLease>()
                .AsNoTracking().AnyAsync(ct);
            var nativeCutoverLeasesHeld = await MigrationRecoveryEvidence
                .HasRetainedCutoverSlotsAsync(MigrationDb, ct);
            var nativeOwnersHeld = nativeAttemptClaimsHeld ||
                nativeExecutionLeasesHeld || nativeCutoverLeasesHeld;
            // Retained exited failures still protect their exact source
            // and VMID, but should not hide Run queue for OTHER native VMs.
            // The server-side native lease acquisition and batch admission
            // independently repeat the full failed-owner verification.
            var nativeRetainedFailuresSafeToAdmit = nativeOwnersHeld &&
                await BareProx.Services.Migration.Planning.NativeParallelOwnership
                    .OnlyExitedFailedOwnersRemainAsync(MigrationDb, ct) &&
                await MigrationDb.Set<MigrationQueueItem>().AsNoTracking().AnyAsync(x =>
                    x.Status == "AutomationPending" &&
                    x.NativeQcow2SelectedAtQueue && x.NativeQcow2Override != false, ct);
            var playback = MigrationQueuePlayback.ReadState();
            var runnableIds = await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.Status == "Queued" || x.Status == "AutomationPending" || x.Status == "AutomationStaged")
                .Select(x => x.Id).ToArrayAsync(ct);
            var additionalQueued = runnableIds.Count(id => !playback.AcceptedIds.Contains(id));
            var stopped = MigrationAutomationQueueStageController.OperatorStopRequested || durableStopRequested;
            var running = manualRunning || automatedRunning ||
                nativeRunning || nativeDispatchScheduled || playback.Active;
            return Ok(new {
                running, manualRunning, automatedRunning, nativeRunning,
                nativeDispatchScheduled,
                databaseLeaseHeld,
                nativeAttemptClaimsHeld,
                nativeExecutionLeasesHeld,
                nativeCutoverLeasesHeld,
                nativeRetainedFailuresSafeToAdmit,
                durableStopRequested,
                playBlockedReason = !running && runnableIds.Length > 0 && databaseLeaseHeld
                    ? stoppedOwnershipReason ?? "Stopped execution ownership is being checked automatically."
                    : !running && runnableIds.Length > 0 && stopped
                    ? stoppedOwnershipReason ?? "Canceled workers are draining before Play becomes available."
                    : !running && runnableIds.Length > 0 && nativeOwnersHeld && !nativeRetainedFailuresSafeToAdmit
                    ? stoppedOwnershipReason ?? "Retained execution ownership needs verification. See the job Recovery details."
                    : "",
                playbackActive = playback.Active,
                pauseRequested = playback.PauseRequested,
                paused = playback.Paused,
                pausedWorkers = playback.PausedWorkers,
                activeWorkers = playback.ActiveWorkers,
                additionalQueued,
                canPauseQueue = playback.Active && !playback.PauseRequested && !stopped,
                canPlayQueue = !stopped && (playback.Active
                    ? playback.PauseRequested || additionalQueued > 0
                    : !running && !databaseLeaseHeld && runnableIds.Length > 0 &&
                        (!nativeOwnersHeld || nativeRetainedFailuresSafeToAdmit)),
                canStartQueue = !stopped && !running && !databaseLeaseHeld && runnableIds.Length > 0 &&
                    (!nativeOwnersHeld || nativeRetainedFailuresSafeToAdmit)
            });
        }

        // Reconcile a local terminal batch at the queue admission boundary.
        // Never treat terminal UI rows alone as proof that an unknown owner
        // or unfinished infrastructure cutover can be unlocked.
        private async Task TryReleaseTerminalLocalQueueLeaseAsync(CancellationToken ct)
        {
            if (MigrationDb.Database.ProviderName != "Microsoft.EntityFrameworkCore.Sqlite")
                return;
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                if (_runner.IsRunning || MigrationAutomationQueueStageController.IsRunning ||
                    MigrationQueueControlGate.NativeRunning ||
                    MigrationAutomationQueueStageController.IsNativeDispatchScheduled)
                    return;

                await using var tx = await MigrationDb.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, ct);
                var lease = await MigrationDb.Set<MigrationRunLease>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == 1, ct);
                if (lease is null || lease.Token == Guid.Empty ||
                    string.IsNullOrWhiteSpace(lease.Owner) ||
                    lease.Mode is not ("LegacyWindows" or "NativeWindows" or
                        "NativeLinux" or "NativeBatch" or "Manual" or "LegacyResume"))
                    return;

                // The NativeWindows/Linux singleton identifies a worker
                // that was handed an irreversible guest/storage cutover.
                // Only the exact verified Done workflow may transfer it
                // back to NativeBatch. A stopped BareProx process plus a
                // terminal queue status is NOT proof remote accepted work
                // ended. Never auto-release a retained OS-mode owner from
                // a GET or ordinary queue removal; use supervised Recovery.
                if (lease.Mode is "NativeWindows" or "NativeLinux")
                    return;

                // Only a provably local, no-longer-running owner can be
                // reconciled. An opaque handoff or remote owner stays held.
                int pid;
                var legacyPrefix = "auto-" + Environment.MachineName + "-";
                var machinePrefix = Environment.MachineName[..Math.Min(Environment.MachineName.Length, 64)] + ":";
                if (lease.Owner.StartsWith(legacyPrefix, StringComparison.Ordinal))
                {
                    var rest = lease.Owner[legacyPrefix.Length..];
                    var separator = rest.IndexOf('-');
                    if (separator < 1 || !int.TryParse(rest[..separator], out pid) ||
                        !Guid.TryParseExact(rest[(separator + 1)..], "N", out _))
                        return;
                }
                else if (lease.Owner.StartsWith(machinePrefix, StringComparison.Ordinal))
                {
                    var rest = lease.Owner[machinePrefix.Length..];
                    var separator = rest.IndexOf(':');
                    if (separator < 1 || !int.TryParse(rest[..separator], out pid))
                        return;
                }
                else return;

                // A current-process owner may have deliberately retained its
                // lease after a failed or canceled operation. A queue GET must
                // never substitute for the worker's exact verified release.
                // A recycled PID equal to this process is also ambiguous.
                if (pid <= 0 || pid == Environment.ProcessId) return;
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById(pid);
                    if (!process.HasExited && process.StartTime.ToUniversalTime() <= lease.AcquiredUtc)
                        return;
                }
                catch (ArgumentException) { /* Old process has exited. */ }
                catch (InvalidOperationException) { /* Old process has exited. */ }
                catch (System.ComponentModel.Win32Exception) { return; }

                var states = await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                    .Select(x => new { x.Id, x.Status }).ToListAsync(ct);
                // Automatic GET/removal reconciliation is allowed only for a
                // nonempty batch of clean Done/Completed rows. Failed or
                // canceled work can retain remote effects without a native
                // route receipt, including a legacy shutdown or manual stop.
                // The original worker owns successful/verified release; any
                // uncertain terminal batch requires supervised Recovery.
                if (!states.Any(item => item.Status is "Done" or "Completed") ||
                    states.Any(item => item.Status is not ("Done" or "Completed" or "Archived")))
                    return;

                // A canceled *native* row without the matching
                // unstarted operator-cancel journal is not proof of a
                // clean canceled batch member. A native OS cancellation
                // after GuestPrep must instead retain its route/claim and
                // be reconciled; never auto-unlock the batch from status.
                if (await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                    .AnyAsync(job =>
                        job.NativeQcow2SelectedAtQueue &&
                        (job.Status == "Canceled" || job.Status == "Cancelled" ||
                         job.Status == "AutomationCanceled" ||
                         job.Status == "AutomationCancelled") &&
                        !MigrationDb.Set<MigrationQueueLog>().Any(log =>
                            log.ItemId == job.Id &&
                            log.Step == "OperatorPendingCancel"), ct))
                    return;

                // Unfinished native/conversion attempts still have recovery
                // ownership even after their visible state becomes Failed.
                var retention = await MigrationRecoveryEvidence.QueueIdsRequiringRetention(MigrationDb)
                    .Distinct().ToListAsync(ct);
                if (states.Any(item => retention.Contains(item.Id) &&
                    !string.Equals(item.Status, "Done", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(item.Status, "Completed", StringComparison.OrdinalIgnoreCase)))
                    return;

                // A native VM claim survives an uncertain attempt. Even a
                // terminal queue status cannot authorize auto-unlocking it.
                if (await MigrationDb.Set<MigrationNativeAttemptLease>().AsNoTracking()
                    .AnyAsync(ct) ||
                    await MigrationDb.Set<MigrationNativeExecutionLease>().AsNoTracking()
                    .AnyAsync(ct) ||
                    await MigrationRecoveryEvidence
                        .HasRetainedCutoverSlotsAsync(MigrationDb, ct))
                    return;

                // A first startup may have marked an interrupted migration
                // Failed and written a durable Startup recovery receipt.
                // Subsequent startup (or this QueueState GET) must not
                // reinterpret the now-terminal label as proof that its
                // VMware/ONTAP/Proxmox work completed. Preserve the owner
                // until supervised recovery, including any pending exact
                // ONTAP cutover-snapshot cleanup. Recheck inside DELETE.
                // Build the composable retention query outside the EF
                // expression tree; EF must translate Contains as a SQL
                // subquery, not an arbitrary CLR method invocation.
                var retainedForRecovery =
                    MigrationRecoveryEvidence.QueueIdsRequiringRetention(MigrationDb);
                var unresolvedRows = MigrationDb.Set<MigrationQueueItem>()
                    .AsNoTracking().Where(job => job.Status != "Archived" &&
                        ((job.Status.EndsWith("Failed") &&
                          MigrationDb.Set<MigrationQueueLog>().Any(log =>
                              log.ItemId == job.Id && log.Step == "Startup recovery")) ||
                         (job.Status != "Done" && job.Status != "Completed" &&
                          retainedForRecovery.Contains(job.Id)) ||
                         MigrationDb.Set<MigrationQueueLog>().Any(p =>
                             p.ItemId == job.Id &&
                             p.Step == NativeOntapSnapshotCleanupWorker.PendingStep &&
                             p.DataJson != null &&
                             !MigrationDb.Set<MigrationQueueLog>().Any(d =>
                                 d.ItemId == p.ItemId &&
                                 d.Step == NativeOntapSnapshotCleanupWorker.DeletedStep &&
                                 d.DataJson == p.DataJson))));
                if (await unresolvedRows.AnyAsync(ct))
                    return;

                var stopTag = MigrationDistributedStopWatcher.LeaseTag(lease.Token);
                var released = await MigrationDb.Set<MigrationRunLease>()
                    .Where(x => x.Id == 1 && x.Token == lease.Token &&
                        x.Owner == lease.Owner && x.Mode == lease.Mode &&
                        !MigrationDb.Set<MigrationNativeAttemptLease>().Any() &&
                        !MigrationDb.Set<MigrationNativeExecutionLease>().Any() &&
                        !unresolvedRows.Any() &&
                        // Repeat clean-success-only proof in the atomic
                        // DELETE. A concurrent Failed/Canceled/pending row
                        // must prevent an otherwise valid stale lease release.
                        MigrationDb.Set<MigrationQueueItem>().Any(job =>
                            job.Status == "Done" || job.Status == "Completed") &&
                        !MigrationDb.Set<MigrationQueueItem>().Any(job =>
                            job.Status != "Archived" &&
                            job.Status != "Done" && job.Status != "Completed") &&
                        !MigrationDb.Set<MigrationQueueItem>().Any(job =>
                            job.NativeQcow2SelectedAtQueue &&
                            (job.Status == "Canceled" || job.Status == "Cancelled" ||
                             job.Status == "AutomationCanceled" ||
                             job.Status == "AutomationCancelled") &&
                            !MigrationDb.Set<MigrationQueueLog>().Any(log =>
                                log.ItemId == job.Id &&
                                log.Step == "OperatorPendingCancel")) &&
                        !MigrationDb.Set<MigrationQueueLog>().Any(log =>
                            log.Step == MigrationDistributedStopWatcher.RequestStep &&
                            log.DataJson == stopTag))
                    .ExecuteDeleteAsync(ct);
                if (released != 1) return;
                MigrationDb.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = 0, Utc = DateTime.UtcNow, Step = "Recovery",
                    Level = "Info",
                    Message = "Terminal local migration batch has no active workers or outstanding queue recovery evidence. Exact database lease released; infrastructure snapshots and attempt journals retained."
                });
                await MigrationDb.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger.LogInformation("Released terminal local migration queue lease {Mode}", lease.Mode);
            }
            finally
            {
                MigrationQueueControlGate.Sync.Release();
            }
        }

        [HttpPost("RunQueue")]
        [ValidateAntiForgeryToken]
        [Produces(MediaTypeNames.Application.Json)]
        public async Task<IActionResult> RunQueue(
            [FromServices] IServiceScopeFactory scopes,
            [FromServices] IHostApplicationLifetime lifetime, CancellationToken ct,
            [FromQuery] int? queueId = null)
        {
            // A malformed or empty individual ID must never become Play All.
            if (!ModelState.IsValid || (Request.Query.ContainsKey("queueId") && queueId is not > 0))
                return BadRequest(new { ok = false, error = "A valid migration queue item ID is required." });
            try
            {
                if (queueId.HasValue)
                    OperatorAuditTrail.SetTarget(HttpContext, "Migration queue item " + queueId.Value);
                return Ok(await MigrationQueuePlayback.PlayAsync(scopes, lifetime, _logger, ct, queueId));
            }
            catch (InvalidOperationException error)
            {
                return Conflict(new { ok = false, error = error.Message });
            }
        }

        [HttpPost("PauseQueue")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> PauseQueue(CancellationToken ct)
        {
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                if (MigrationAutomationQueueStageController.OperatorStopRequested || !await MigrationQueuePlayback.PauseAsync())
                    return Conflict(new { ok = false, error = "No local queue is available to pause." });
                return Ok(new { ok = true, message = "Pause requested for all migrations. In-flight operations finish at the next checkpoint. Press Play to resume." });
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        [HttpPost("Queue/{id:int}/Pause")]
        [ValidateAntiForgeryToken]
        public IActionResult PauseVm(int id) => SetVmPause(id, true);

        [HttpPost("Queue/{id:int}/Resume")]
        [ValidateAntiForgeryToken]
        public IActionResult ResumeVm(int id) => SetVmPause(id, false);

        private IActionResult SetVmPause(int id, bool pause)
        {
            if (MigrationAutomationQueueStageController.OperatorStopRequested ||
                !MigrationQueuePlayback.SetVmPause(id, pause))
                return Conflict(new { ok = false, error = "This VM has no matching live worker checkpoint. Refresh the queue." });
            return Ok(new { ok = true, message = pause
                ? "VM pause requested. An open wave can continue while this VM reaches a safe checkpoint."
                : "VM pause released. The original migration will continue when it has a slot." });
        }

        private static string ToJsonStringOrEmpty(object? obj, string? already)
        {
            if (!string.IsNullOrWhiteSpace(already)) return already!;
            if (obj == null) return "[]";
            try { return JsonSerializer.Serialize(obj); }
            catch { return "[]"; }
        }

        /// <summary>
        /// List queued items (newest first).
        /// </summary>
        [HttpGet("Queue")]
        [Produces(MediaTypeNames.Application.Json)]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> QueueList(CancellationToken ct)
        {
            try
            {
                return await ReadQueueListAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // A browser leaving the Migration page can cancel its in-flight queue poll.
                return StatusCode(499);
            }
        }

        private async Task<IActionResult> ReadQueueListAsync(CancellationToken ct)
        {
            var items = await MigrationDb.Set<MigrationQueueItem>()
                .AsNoTracking()
                // Archived native successes are retained in the database for
                // migration reports and recovery audits, but not shown in the
                // active migration queue.
                .Where(x => x.Status != "Archived")
                .OrderByDescending(x => x.CreatedAtUtc)
                .ToListAsync(ct);

            var nicSourceMappings = await QueueNicSourceMapping.ReadAsync(MigrationDb, items, ct);

            // The original in-process Windows shutdown-pause owner is
            // required for safe Continue. Merely persisting a Paused queue
            // state does not prove that a restarted BareProx process can
            // resume the prior cutover or skip completed GuestPrep.
            var currentQueueLease = await MigrationDb.Set<MigrationRunLease>()
                .AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
            var pausedOwnerIsOriginal = currentQueueLease is not null &&
                currentQueueLease.Mode == "LegacyWindows" &&
                !MigrationAutomationQueueStageController.IsRunning &&
                !_runner.IsRunning;

            // UI hints only; every mutation rechecks durable SQLite
            // ownership within its own transaction. Never expose the
            // attempt/lease secret tokens or hashed stop receipt.
            var queueIds = items.Select(x => x.Id).ToArray();
            var rejectedGuestIds = (await RejectedGuestCredentialQueueIds(MigrationDb)
                .Where(id => queueIds.Contains(id)).ToListAsync(ct)).ToHashSet();
            var nativeClaims = await MigrationDb.Set<MigrationNativeAttemptLease>()
                .AsNoTracking().Where(x => queueIds.Contains(x.QueueItemId))
                .Select(x => new { x.QueueItemId, x.Token, x.State, x.TargetVmId, x.SourceVmxPath, x.SourceBiosUuid, x.Owner, x.AcquiredUtc })
                .ToListAsync(ct);
            var executionRows = await MigrationDb.Set<MigrationNativeExecutionLease>()
                .AsNoTracking().Where(x => queueIds.Contains(x.QueueItemId))
                .Select(x => new { x.QueueItemId, x.RunLeaseToken, x.Mode, x.WorkerOwner, x.AcquiredUtc })
                .ToListAsync(ct);
            var activeExecution = executionRows.Select(x => x.QueueItemId).ToHashSet();
            var matchingRunningNativeOsOwner = currentQueueLease is not null &&
                currentQueueLease.Mode is ("NativeWindows" or "NativeLinux") &&
                executionRows.Any(ex =>
                    ex.RunLeaseToken == currentQueueLease.Token &&
                    ex.WorkerOwner == currentQueueLease.Owner &&
                    ex.Mode == currentQueueLease.Mode);
            var stopReceipts = await MigrationDb.Set<MigrationQueueLog>()
                .AsNoTracking().Where(x => queueIds.Contains(x.ItemId) &&
                    x.Step == MigrationDistributedStopWatcher.NativeAttemptRequestStep)
                .Select(x => new { x.ItemId, x.DataJson }).ToListAsync(ct);
            var stopPairs = stopReceipts.Where(x => x.DataJson is not null)
                .Select(x => (x.ItemId, x.DataJson!)).ToHashSet();
            var claimByQueue = nativeClaims.ToDictionary(x => x.QueueItemId);
            // A completed VM may still be needed by deferred ONTAP cutover
            // snapshot cleanup. Surface that as a non-secret queue hint
            // instead of presenting an enabled Remove button that fails.
            var pendingCleanupIds = (await MigrationDb.Set<MigrationQueueLog>()
                .AsNoTracking().Where(p => queueIds.Contains(p.ItemId) &&
                    p.Step == NativeOntapSnapshotCleanupWorker.PendingStep &&
                    p.DataJson != null &&
                    !MigrationDb.Set<MigrationQueueLog>().Any(d =>
                        d.ItemId == p.ItemId &&
                        d.Step == NativeOntapSnapshotCleanupWorker.DeletedStep &&
                        d.DataJson == p.DataJson))
                .Select(p => p.ItemId).Distinct().ToListAsync(ct)).ToHashSet();
            var recoveryReceiptIds = (await MigrationRecoveryEvidence
                .QueueIdsRequiringRetention(MigrationDb)
                .Where(id => queueIds.Contains(id))
                .Distinct().ToListAsync(ct)).ToHashSet();
            // Only the dedicated migration database maps cutover slots.
            // Expose the retained owner even for a terminal Done row; it is
            // not evidence that the remote cutover has completed.
            var cutoverOwners = new List<MigrationNativeCutoverLease>();
            if (MigrationDb is MigrationDbContext)
                cutoverOwners = await MigrationDb.Set<MigrationNativeCutoverLease>()
                    .AsNoTracking().Where(x => queueIds.Contains(x.QueueItemId)).ToListAsync(ct);
            var cutoverIds = cutoverOwners.Select(x => x.QueueItemId).ToHashSet();
            var blockedCleanupIds = (await MigrationDb.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => queueIds.Contains(x.ItemId) && x.Step == NativeOntapSnapshotCleanupWorker.BlockedStep)
                .Select(x => x.ItemId).Distinct().ToArrayAsync(ct)).ToHashSet();
            var deferredRemovalIds = (await MigrationDb.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => queueIds.Contains(x.ItemId) &&
                    (x.Step == MigrationQueueRemovalService.DeferredUntilSnapshotCleanupStep ||
                     x.Step == MigrationSafetySnapshotRemoval.DeferredRevertRemovalStep))
                .Select(x => x.ItemId).Distinct().ToArrayAsync(ct)).ToHashSet();
            var localWorkerActive = _runner.IsRunning ||
                MigrationAutomationQueueStageController.IsRunning ||
                MigrationAutomationQueueStageController.IsNativeDispatchScheduled ||
                MigrationQueueControlGate.NativeRunning;
            var anyRetainedNativeOwner = await MigrationDb.Set<MigrationNativeAttemptLease>().AnyAsync(ct) ||
                await MigrationDb.Set<MigrationNativeExecutionLease>().AnyAsync(ct) ||
                await MigrationRecoveryEvidence.HasRetainedCutoverSlotsAsync(MigrationDb, ct);
            var playbackQueue = MigrationQueuePlayback.ReadState();
            var revertQueueLocked = playbackQueue.Active ||
                MigrationRevertExecution.IsQueueLocked(_runner, currentQueueLease, anyRetainedNativeOwner);
            // The DELETE handler repeats the owner and run membership checks
            // under SERIALIZABLE SQLite.
            var completedRemovalOwnerStopped =
                await MigrationQueueRemovalEvidence.CanReleaseBatchAsync(
                    MigrationDb, currentQueueLease, ct);
            var completedOutsideManualRun = !completedRemovalOwnerStopped &&
                currentQueueLease is { Mode: "Manual" } && currentQueueLease.Token != Guid.Empty
                ? (await MigrationQueueRemovalEvidence.CompletedIdsOutsideManualRun(
                    MigrationDb, currentQueueLease).ToArrayAsync(ct)).ToHashSet()
                : new HashSet<int>();
            var admittedIds = (await MigrationDb.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => queueIds.Contains(x.ItemId) && x.Step == "NativeParallelAdmission")
                .Select(x => x.ItemId).Distinct().ToArrayAsync(ct)).ToHashSet();
            // Play acceptance is not a native-wave admission. Only a receipt
            // belonging to the CURRENT NativeBatch lease proves that this
            // VM is waiting for an actual migration slot. Retained receipts
            // from an older batch must not produce a misleading UI status.
            var currentBatchAdmittedIds = new HashSet<int>();
            if (currentQueueLease?.Mode == "NativeBatch")
            {
                var tag = MigrationDistributedStopWatcher.LeaseTag(currentQueueLease.Token);
                var currentAdmissions = await MigrationDb.Set<MigrationQueueLog>()
                    .AsNoTracking()
                    .Where(x => queueIds.Contains(x.ItemId) &&
                        ((x.Step == "NativeParallelAdmission" && x.DataJson == tag) ||
                         (x.Step == "NativeMixedManualAdmission" &&
                          x.DataJson != null && x.DataJson.StartsWith(tag + "|"))))
                    .Select(x => x.ItemId).Distinct().ToArrayAsync(ct);
                currentBatchAdmittedIds.UnionWith(currentAdmissions);
            }
            // A pending same-volume ONTAP wait is more specific than the
            // scheduler's "waiting for migration slot" hint. Before any
            // worker has acquired a slot, other Play-accepted VMs on that
            // volume have no per-VM ONTAP log of their own. Reflect the
            // CURRENT native batch's actual read-only preflight observation
            // without changing capacity, queue status or migration claims.
            // Never inherit a historical wait from an earlier batch.
            var activeOntapWaitByVolume = new Dictionary<int, string>();
            if (currentQueueLease?.Mode == "NativeBatch" && playbackQueue.Active &&
                currentBatchAdmittedIds.Count > 0)
            {
                var volumeSources = items.Where(x =>
                        x.SelectedNetappVolumeIdAtQueue is > 0 &&
                        currentBatchAdmittedIds.Contains(x.Id))
                    .ToDictionary(x => x.Id,
                        x => x.SelectedNetappVolumeIdAtQueue!.Value);
                if (volumeSources.Count > 0)
                {
                    var recentCutoff = DateTime.UtcNow.AddMinutes(-3);
                    var since = currentQueueLease.AcquiredUtc > recentCutoff
                        ? currentQueueLease.AcquiredUtc : recentCutoff;
                    var currentOntapLogs = await MigrationDb.Set<MigrationQueueLog>()
                        .AsNoTracking()
                        .Where(x => volumeSources.Keys.Contains(x.ItemId) &&
                            x.Utc >= since &&
                            (x.Step == "NativeOntapSnapshotWaiting" ||
                             x.Step == "NativeOntapPriorWaveWaiting" ||
                             x.Step == "NativeOntapSnapshotReady"))
                        .OrderByDescending(x => x.Id)
                        .Select(x => new { x.ItemId, x.Step, x.Message })
                        .Take(512).ToListAsync(ct);
                    // One latest ONTAP observation per source VM: a Ready
                    // event clears that VM's prior Waiting event. A blocked
                    // VM continues to block only its own exact volume.
                    foreach (var newest in currentOntapLogs
                        .GroupBy(x => x.ItemId).Select(x => x.First()))
                    {
                        if (newest.Step == "NativeOntapSnapshotReady" ||
                            !volumeSources.TryGetValue(newest.ItemId, out int volumeId))
                            continue;
                        if (!activeOntapWaitByVolume.ContainsKey(volumeId))
                            activeOntapWaitByVolume.Add(volumeId, newest.Message);
                    }
                }
            }
            // Historical manual-wave admission receipts remain recovery
            // evidence; never silently treat an old admitted attempt as an
            // untouched entry simply because its queue status is Queued.
            // First-boot maintenance can report a verified boot WITH
            // unresolved storage/network cleanup warnings. Keep the queue's
            // durable status Done, but surface the exact latest guest report
            // after refresh/restart; never infer a warning from a generic
            // snapshot cleanup or an older failed migration attempt.
            // The latest independent Windows first-boot receipt supplies
            // per-stage statuses. Never treat Done or QGA reachability as
            // storage/NIC/VMware-cleanup success. Older receipts may omit
            // these properties; the UI must display Unknown, not green.
            var firstBootReports = (await MigrationDb.Set<MigrationQueueLog>()
                .AsNoTracking()
                .Where(x => queueIds.Contains(x.ItemId) &&
                    x.Step == "Windows first boot" &&
                    (x.Level == "Info" || x.Level == "Warning" || x.Level == "Error"))
                .OrderByDescending(x => x.Utc).ThenByDescending(x => x.Id)
                .Select(x => new { x.ItemId, x.Level, x.Message, x.DataJson })
                .ToListAsync(ct))
                .GroupBy(x => x.ItemId)
                .ToDictionary(x => x.Key, x => x.First());
            // Only the most recent terminal Finished receipt describes this
            // queue entry's warning outcome. Older receipts and cleanup
            // warnings must not relabel a later verified completion.
            // This is a read-only display hint; Status remains Done so all
            // existing completion, cleanup and recovery gates stay unchanged.
            var latestFinishedLevels = (await MigrationDb.Set<MigrationQueueLog>()
                .AsNoTracking()
                .Where(x => queueIds.Contains(x.ItemId) &&
                    x.Step == "Finished" &&
                    (x.Level == "Info" || x.Level == "Warning"))
                .OrderByDescending(x => x.Id)
                .Select(x => new { x.ItemId, x.Level })
                .ToListAsync(ct))
                .GroupBy(x => x.ItemId)
                .ToDictionary(x => x.Key, x => x.First().Level);
            var initialPowerStateWarnings = (await MigrationDb.Set<MigrationQueueLog>()
                .AsNoTracking()
                .Where(x => queueIds.Contains(x.ItemId) &&
                    (x.Step == "NativeInitialPowerStateDeferred" ||
                     x.Step == "ManualInitialPowerStateDeferred"))
                .Select(x => x.ItemId).Distinct().ToArrayAsync(ct)).ToHashSet();
            var manualAdmittedIds = (await MigrationDb.Set<MigrationQueueLog>()
                .AsNoTracking()
                .Where(x => queueIds.Contains(x.ItemId) &&
                    x.Step == NativeMixedManualVmdkWorker.AdmissionStep)
                .Select(x => x.ItemId).Distinct().ToArrayAsync(ct)).ToHashSet();
            var manualMutationIds = (await MigrationDb.Set<MigrationQueueLog>()
                .AsNoTracking()
                .Where(x => queueIds.Contains(x.ItemId) &&
                    (x.Step == "NativeMixedManualSafetySnapshotIntent" ||
                     x.Step == NativeMixedManualVmdkWorker.DoneStep ||
                     x.Step == NativeMixedManualVmdkWorker.FailedStep ||
                     x.Step == NativeMixedManualVmdkWorker.RecoveryStep))
                .Select(x => x.ItemId).Distinct().ToArrayAsync(ct)).ToHashSet();
            var guestPrepHeads = MigrationDb is MigrationDbContext guestPrepDb
                ? await guestPrepDb.Set<MigrationGuestPrepPlanHead>().AsNoTracking()
                    .Where(h => queueIds.Contains(h.QueueItemId)).ToDictionaryAsync(h => h.QueueItemId, h => h.Revision, ct)
                : new Dictionary<int, int>();
            var safetyManifestIds = (await MigrationDb.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => queueIds.Contains(x.ItemId) && x.Step == MigrationSourceManifestService.Step)
                .Select(x => x.ItemId).Distinct().ToListAsync(ct)).ToHashSet();
            var waveReadiness = await ReadWaveQueueReadinessAsync(items, currentQueueLease, ct);
            var d4ReviewedIds = (await MigrationDb.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => queueIds.Contains(x.ItemId) &&
                    x.Step == BareProx.Services.Migration.Planning.D4SiteTargetPolicy.PreapprovalStep)
                .Select(x => x.ItemId).Distinct().ToArrayAsync(ct)).ToHashSet();
            var diskVerification = NativeDiskVerificationProgress.ReadQueue();
            return Ok(items.Select(item =>
            {
                var state = (item.Status ?? "").Trim().ToLowerInvariant();
                var untouched = state is "queued" or "automationpending";
                var paused = state == "automationshutdownpaused";
                var success = state is "done" or "completed";
                var terminal = success || state.EndsWith("failed", StringComparison.Ordinal) ||
                    state is "canceled" or "cancelled" or "automationcanceled" or "automationcancelled";
                var hasClaim = claimByQueue.TryGetValue(item.Id, out var claim);
                var hasOwnership = hasClaim || activeExecution.Contains(item.Id) || cutoverIds.Contains(item.Id);
                var pendingCleanup = pendingCleanupIds.Contains(item.Id);
                var recoveryIntent = recoveryReceiptIds.Contains(item.Id);
                var rejectedCredentials = state == "failed" && !hasOwnership && !recoveryIntent &&
                    rejectedGuestIds.Contains(item.Id);
                // Old batch admission/plan receipts cannot be retired while their
                // dispatcher is still alive. Ordinary untouched edits stay independent.
                var canReverifyCredentials = rejectedCredentials && MigrationDb is MigrationDbContext &&
                    currentQueueLease is null && !localWorkerActive && !playbackQueue.Active;
                var stopRequested = hasClaim && stopPairs.Contains((item.Id,
                    MigrationDistributedStopWatcher.NativeAttemptTag(claim!.Token)));
                var canContinue = paused && pausedOwnerIsOriginal &&
                    MigrationAutomationQueueStageController.CanContinuePausedWithLease(
                        item.Id, currentQueueLease!.Token, currentQueueLease.Owner);
                var cancelFutureNative = item.Status == "AutomationPending" &&
                    item.NativeQcow2SelectedAtQueue && currentQueueLease is not null &&
                    (currentQueueLease.Mode == "NativeBatch" || matchingRunningNativeOsOwner) &&
                    !hasOwnership && !pendingCleanup && !recoveryIntent;
                // Manual Queued entries have no independent worker while the
                // NativeBatch singleton owns migration. An untouched manual
                // job may be canceled without stopping other VMs. An already
                // admitted manual VMDK job is also safe ONLY before its
                // Queued -> Processing claim and if its receipt belongs to
                // THIS batch. Older/manual recovery attempts remain fenced.
                var cancelFutureManual = item.Status == "Queued" &&
                    !item.NativeQcow2SelectedAtQueue &&
                    currentQueueLease?.Mode == "NativeBatch" &&
                    !admittedIds.Contains(item.Id) &&
                    !manualMutationIds.Contains(item.Id) &&
                    (!manualAdmittedIds.Contains(item.Id) ||
                        currentBatchAdmittedIds.Contains(item.Id));
                var canCancelPending = untouched && !hasOwnership && !pendingCleanup && !recoveryIntent &&
                    ((!localWorkerActive && currentQueueLease is null) ||
                     cancelFutureNative || cancelFutureManual);
                // Successful Remove deletes the row/reservations. A draining
                // worker must keep its row visible until deletion is safe.
                var unstartedRemovable = untouched && !hasOwnership && !pendingCleanup && !recoveryIntent &&
                    !admittedIds.Contains(item.Id) &&
                    !(playbackQueue.Active && playbackQueue.AcceptedIds.Contains(item.Id));
                // A retained Manual lock must not block older completed rows
                // outside its run. The removal service preserves the lock and
                // defers deletion for any pending ONTAP cutover cleanup.
                var removeScheduled = deferredRemovalIds.Contains(item.Id);
                var completedRemovable = success && !localWorkerActive && !playbackQueue.Active &&
                    (completedRemovalOwnerStopped || completedOutsideManualRun.Contains(item.Id)) &&
                    !hasOwnership && !removeScheduled;
                var canRemove = (terminal && !success && !localWorkerActive && !playbackQueue.Active && !removeScheduled) ||
                    unstartedRemovable || completedRemovable ||
                    // A stopped staging-only Revert may be removed after an
                    // independent ONTAP job/journal audit by the DELETE handler.
                    // The per-row hint is advisory; unknown writers still
                    // block the authoritative action.
                    (terminal && currentQueueLease?.Mode == "Revert" &&
                        !localWorkerActive && !playbackQueue.Active && !removeScheduled);
                // A normal active reservation or deferred successful cleanup
                // needs no Recovery button. Retained failed/interrupted owners,
                // blocked cleanup and orphaned shutdown pauses do need diagnosis.
                var recoveryRequired = (pendingCleanup && blockedCleanupIds.Contains(item.Id)) ||
                    (terminal && !success && (hasOwnership || recoveryIntent || pendingCleanup ||
                        (currentQueueLease is not null && !localWorkerActive))) ||
                    (success && hasOwnership && !localWorkerActive) ||
                    (paused && !canContinue) ||
                    (untouched && !localWorkerActive && (hasOwnership || recoveryIntent || pendingCleanup)) ||
                    (!untouched && !terminal && !paused && state != "automationstaged" && !localWorkerActive);
                var canRequestNativeStop = hasClaim && claim!.State is ("Reserved" or "Running") &&
                    item.NativeQcow2SelectedAtQueue && !terminal && !stopRequested &&
                    item.VmId == claim.TargetVmId && item.VmxPath == claim.SourceVmxPath &&
                    NativeVmwarePowerGuard.NormalizeBiosUuid(item.Uuid) == claim.SourceBiosUuid;
                // A Play-accepted queue entry remains durably Queued /
                // AutomationPending until the original runner actually owns
                // the VM. Display Waiting only as a read-only session hint.
                var waitingForRunner = untouched && playbackQueue.Active &&
                    playbackQueue.AcceptedIds.Contains(item.Id) && !hasOwnership;
                // An accepted manual VM is NOT part of a running native
                // conversion wave. It is eligible for the Manual runner only
                // after the NativeBatch singleton has been settled. Expose the
                // actual scheduling reason instead of implying a disk slot
                // will become available within the native wave.
                // UI availability is advisory. Every action endpoint still
                // rechecks current status and durable ownership transactionally.
                return new
                {
                // UI-only proof that the operator's Play session
                // already accepted this queue item. A Play-accepted VM
                // must never be prompted to press Play again, even before
                // its background worker changes the durable status.
                PlayAccepted = playbackQueue.Active &&
                    playbackQueue.AcceptedIds.Contains(item.Id),
                // A warning is advisory, not a new persisted status.
                // Suppress the old warning after a NEW explicit Play has
                // accepted this VM for a fresh, read-only power check.
                // The original guest evidence is in the migration log.
                // Queue status does not encode warnings, and remains Done
                // once verified. A detailed, escaped summary is shown in
                // the row and the full entry is accessible through Logs.
                RevertQueueLocked = revertQueueLocked,
                HasSafetySnapshotReceipt = terminal && safetyManifestIds.Contains(item.Id),
                FinishedWithWarnings = success &&
                    latestFinishedLevels.TryGetValue(item.Id, out var finishedLevel) &&
                    finishedLevel == "Warning",
                FirstBootWarning = success && firstBootReports.TryGetValue(
                    item.Id, out var firstBootWarning) &&
                    firstBootWarning.Level is ("Warning" or "Error")
                        ? firstBootWarning.Message : null,
                FirstBootReport = success && firstBootReports.TryGetValue(
                    item.Id, out var firstBootReport)
                        ? new { firstBootReport.Level, firstBootReport.DataJson }
                        : null,
                InitialPowerStateWarning = item.Status is ("AutomationPending" or "Queued") &&
                    initialPowerStateWarnings.Contains(item.Id) &&
                    !(playbackQueue.Active && playbackQueue.AcceptedIds.Contains(item.Id)),
                // Status-only hint for *unclaimed* accepted VMs, backed by
                // an active same-volume ONTAP wait in this exact batch.
                // No historical snapshots or unrelated storage are merged.
                OntapWaitMessage = waitingForRunner &&
                    item.SelectedNetappVolumeIdAtQueue is int waitingVolume &&
                    activeOntapWaitByVolume.TryGetValue(waitingVolume, out var waitMessage)
                        ? waitMessage : null,
                    QueuePaused = !terminal && playbackQueue.PausedQueueIds.Contains(item.Id),
                    CanPauseVm = !terminal && playbackQueue.LiveVmIds.Contains(item.Id),
                    VmPauseRequested = !terminal && playbackQueue.VmPauseRequestedIds.Contains(item.Id),
                    VmPaused = !terminal && playbackQueue.VmPausedIds.Contains(item.Id),
                    VmWaitingForSlot = !terminal && playbackQueue.VmWaitingForSlotIds.Contains(item.Id),
                    WaitingForRunner = waitingForRunner,
                WaitingForMigrationSlot = waitingForRunner &&
                    currentBatchAdmittedIds.Contains(item.Id),
                WaitingForNextDispatch = (waitingForRunner || state == "automationstaged") &&
                    playbackQueue.Active && playbackQueue.DeferredQueueIds.Contains(item.Id) &&
                    !currentBatchAdmittedIds.Contains(item.Id) && !hasOwnership,
                // All three current manual disk methods can be admitted
                // to the running NativeBatch. Existing VMDKs use their own
                // manual import worker, never the common clone snapshot.
                // This is a display-only hint, not an admission receipt.
                WaitingForNativeBatch = waitingForRunner &&
                    item.Status == "Queued" &&
                    item.OutputDiskModeAtQueue is (0 or 2 or 3) &&
                    currentQueueLease?.Mode == "NativeBatch",
                CanContinuePaused = canContinue,
                CanCancelPaused = paused && !localWorkerActive,
                CanCancelPending = canCancelPending && localWorkerActive,
                // Editing a newly added, unaccepted VM is safe while other
                // workers are active. Only this VM's own Play acceptance,
                // claims and migration/recovery receipts can lock its plan.
                HasD4SitePolicyPreapproval = d4ReviewedIds.Contains(item.Id),
                CanEdit = (untouched || canReverifyCredentials) && !d4ReviewedIds.Contains(item.Id) &&
                    !(playbackQueue.Active && playbackQueue.AcceptedIds.Contains(item.Id)) &&
                    !hasOwnership && !recoveryIntent && !pendingCleanup &&
                    (!admittedIds.Contains(item.Id) || canReverifyCredentials) && !manualAdmittedIds.Contains(item.Id) &&
                     !manualMutationIds.Contains(item.Id) && (canReverifyCredentials || item.Status == "Queued" ||
                         (!string.IsNullOrWhiteSpace(item.GuestUsername) && !string.IsNullOrWhiteSpace(item.EncryptedGuestPassword))),
                CanRequestNativeStop = canRequestNativeStop,
                CanRemove = canRemove,
                RemovalScheduled = removeScheduled,
                RecoveryRequired = recoveryRequired,
                GuestCredentialsRejected = rejectedCredentials,
                // Recovery receipts remain historical logs after explicit
                // stopped-job removal. Completed jobs still wait for verified
                // deferred ONTAP snapshot cleanup before deletion.
                HasUnresolvedRecoveryEvidence =
                    ((item.Status ?? "").EndsWith("Failed", StringComparison.OrdinalIgnoreCase) ||
                     item.Status is "Canceled" or "Cancelled" or
                        "AutomationCanceled" or "AutomationCancelled") &&
                    recoveryReceiptIds.Contains(item.Id),
                HasPendingSnapshotCleanup = pendingCleanupIds.Contains(item.Id),
                // The ordinary CancelPending and Remove endpoints refuse
                // an allegedly pending VM with ANY irreversible route/
                // cutover/clone intent, not just terminal failed jobs.
                HasRecoveryIntent = recoveryReceiptIds.Contains(item.Id),
                // An unclaimed native VM or untouched manual VM may be
                // canceled without stopping another running batch member.
                // This is only a UI hint; the POST transaction repeats
                // the exact lease, status and recovery-ownership proof.
                CanCancelPendingDuringNativeBatch = cancelFutureNative || cancelFutureManual,
                HasNativeAttemptClaim = claimByQueue.ContainsKey(item.Id),
                HasNativeExecutionLease = activeExecution.Contains(item.Id),
                HasNativeCutoverLease = cutoverIds.Contains(item.Id),
                WaveReadiness = waveReadiness.GetValueOrDefault(item.Id),
                DiskVerification = state is "processing" or "automationnativecutover" or "automationimporting"
                    ? diskVerification.GetValueOrDefault(item.Id)
                    : null,
                NativeStopRequested = stopRequested,
                GuestPrepRevision = guestPrepHeads.TryGetValue(item.Id, out var revision) ? (int?)revision : null,
                item.Id, item.VmId, item.Name, item.CpuType, item.OsType,
                item.PrepareVirtio, item.MountVirtioIso, item.VirtioIsoName,
                item.ScsiController, item.VmxPath, item.Uuid, item.Uefi,
                item.MemoryMiB, item.Sockets, item.Cores, item.DisksJson,
                item.NicsJson, item.Status, item.CreatedAtUtc,
                NicSourceMappings = nicSourceMappings.TryGetValue(item.Id, out var nicMappings)
                    ? nicMappings : Array.Empty<QueueNicSourceMapping.Pair>(),
                item.NativeQcow2Override, item.NativeQcow2SelectedAtQueue,
                item.OutputDiskModeAtQueue, item.UnmapSourceVmdksAtQueue, item.ProxmoxTagsAtQueue,
                item.TemplateIdAtQueue, item.TemplateVersionAtQueue,
                item.MigrationSelectionIdAtQueue, item.ClusterIdAtQueue,
                item.ProxmoxHostIdAtQueue, item.StorageIdentifierAtQueue,
                item.SelectedNetappVolumeIdAtQueue,
                item.GuestVerifiedRelease, item.GuestResolvedDriverSet, item.GuestResolvedLinuxBundle,
                HasVerifiedGuestCredentials = !string.IsNullOrWhiteSpace(item.GuestUsername) &&
                    !string.IsNullOrWhiteSpace(item.EncryptedGuestPassword)
                };
            }));
        }

        private sealed record WaveQueueReadiness(int PoweredOff, int Total, string? Step, string? Message);

        private async Task<Dictionary<int, WaveQueueReadiness>> ReadWaveQueueReadinessAsync(
            IReadOnlyList<MigrationQueueItem> items, MigrationRunLease? lease, CancellationToken ct)
        {
            var result = new Dictionary<int, WaveQueueReadiness>();
            if (lease is not { Mode: "NativeBatch" }) return result;

            var groups = NativeParallelQueueRunner.ReadSharedWaveDisplay(lease.Token);
            var plannedIds = groups.SelectMany(group => group.QueueIds).ToHashSet();
            var roster = NativeParallelQueueRunner.ReadWaveDisplayRoster(lease.Token);
            var stagedManual = roster?.StagedManualCloneIds.ToHashSet() ?? new HashSet<int>();

            static bool IsPoweredOff(MigrationQueueItem item, HashSet<int> manual) =>
                item.Status is "AutomationNativeReady" or "AutomationNativeCutover" ||
                (item.Status == "Processing" && manual.Contains(item.Id));

            static bool CanShowWave(MigrationQueueItem item) =>
                item.Status is "AutomationNativeReady" or "AutomationNativeCutover" or "Processing";

            if (roster is not null)
            {
                var members = roster.QueueIds.ToHashSet();
                foreach (var volume in items.Where(item => members.Contains(item.Id) &&
                    !plannedIds.Contains(item.Id) && item.SelectedNetappVolumeIdAtQueue is > 0 &&
                    !item.Status.EndsWith("Failed", StringComparison.OrdinalIgnoreCase) &&
                    item.Status is not ("Canceled" or "Cancelled" or "AutomationCanceled" or "AutomationCancelled"))
                    .GroupBy(item => new { item.MigrationSelectionIdAtQueue, item.SelectedNetappVolumeIdAtQueue }))
                {
                    var poweredOff = volume.Where(item => IsPoweredOff(item, stagedManual)).ToArray();
                    var count = new WaveQueueReadiness(poweredOff.Length, volume.Count(), null, null);
                    foreach (var item in poweredOff)
                        result[item.Id] = count;
                }
            }

            var verifiedGroups = groups.Where(group => group.SnapshotVerifiedAtUtc.HasValue).ToArray();
            var diskStarts = new Dictionary<int, DateTime>();
            if (verifiedGroups.Length != 0)
            {
                var ids = verifiedGroups.SelectMany(group => group.QueueIds).ToArray();
                var since = verifiedGroups.Min(group => group.SnapshotVerifiedAtUtc!.Value);
                diskStarts = await MigrationDb.Set<MigrationQueueLog>().AsNoTracking()
                    .Where(log => ids.Contains(log.ItemId) && log.Utc >= since &&
                        (log.Step == NativeRawQueueReceipt.DiskStartedStep ||
                         log.Step == NativeRawQueueReceipt.DiskStep ||
                         (log.Step == "QCOW2 conversion" && log.Message != null &&
                          log.Message.StartsWith("Disk ")) ||
                         log.Step == "Destination importing" ||
                         log.Step == NativeParallelOwnership.DisksReadyStep ||
                         log.Step == NativeManualDiskExecutionService.ReadyStep))
                    .GroupBy(log => log.ItemId)
                    .Select(logs => new { Id = logs.Key, Utc = logs.Max(log => log.Utc) })
                    .ToDictionaryAsync(log => log.Id, log => log.Utc, ct);
            }

            foreach (var group in groups)
            {
                var members = group.QueueIds.ToHashSet();
                var arrived = group.ArrivedIds.ToHashSet();
                var poweredOff = items.Where(item => members.Contains(item.Id) &&
                    (arrived.Contains(item.Id) || IsPoweredOff(item, members))).ToArray();
                var step = group.SnapshotVerifiedAtUtc.HasValue ? "NativeSharedWaveSnapshot" :
                    group.Step ?? (group.Started ? "NativeSharedWavePlan" : null);
                var display = new WaveQueueReadiness(
                    Math.Min(group.QueueIds.Length, poweredOff.Length), group.QueueIds.Length, step, group.Message);
                foreach (var item in poweredOff)
                {
                    if (!CanShowWave(item)) continue;
                    if (group.SnapshotVerifiedAtUtc is DateTime verified &&
                        diskStarts.TryGetValue(item.Id, out var started) && started >= verified)
                        continue;
                    result[item.Id] = display;
                }
            }
            return result;
        }

        // Read the immutable saved intent without exposing credentials/session hashes.
        [HttpGet("Queue/{id:int}/GuestPrepPlan")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> QueuedGuestPrepPlan(int id, CancellationToken ct)
        {
            if (MigrationDb is not MigrationDbContext db)
                return StatusCode(503, new { ok = false, error = "Dedicated migration database unavailable." });
            if (!await db.Set<MigrationQueueItem>().AnyAsync(q => q.Id == id, ct)) return NotFound();
            var plan = await BareProx.Services.Migration.Planning.GuestPrepPlanStore.ReadHeadAsync(db, id, ct);
            if (plan is null) return Ok(new { ok = true, hasPlan = false });
            var operations = await db.Set<MigrationGuestPrepPlanOperation>().AsNoTracking()
                .Where(p => p.QueueItemId == id && p.Revision == plan.Revision).OrderBy(p => p.Operation)
                .Select(p => new { p.Operation, p.Selected, p.Phase, p.Assessment, p.ReasonCode }).ToArrayAsync(ct);
            // Return evidence-bound operation results. ReasonCode distinguishes
            // GuestPrep-reported outcomes from historical independent probes;
            // bundle completion alone never becomes per-operation success.
            var results = await db.Set<MigrationGuestPrepOperationResult>().AsNoTracking()
                .Where(x => x.QueueItemId == id && x.Revision == plan.Revision)
                .OrderBy(x => x.Operation).ThenBy(x => x.Sequence)
                .Select(x => new { x.Operation, x.State, x.ReasonCode, x.ObservedUtc })
                .Take(64).ToArrayAsync(ct);
            return Ok(new { ok = true, hasPlan = true, plan.Revision, plan.SchemaVersion,
                plan.Mode, plan.Provider, plan.ProviderVersion, plan.CreatedUtc, plan.SourceShutdownAuthorized,
                plan.BiosUuid, plan.CanonicalVmxPath, plan.VcenterAuthority, plan.VcenterVmId, plan.DiscoveryRunId,
                plan.MigrationSelectionId, plan.ClusterId, plan.ProxmoxHostId, plan.StorageIdentifier,
                plan.SelectedNetappVolumeId, plan.TargetVmId, plan.TargetName, plan.TargetFingerprint, plan.PlanDigest,
                plan.OutputDiskMode, plan.ScsiController, plan.DisksJson, plan.NicsJson,
                operations, results });
        }

        private async Task<string?> ValidateNoVmwareSnapshotsAsync(QueueItemDto dto, int? selectionId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(dto.VmxPath))
                return "VMX source path is required to verify VMware snapshots.";
            var selections = MigrationDb.Set<MigrationSelection>().AsNoTracking();
            var selection = selectionId.HasValue
                ? await selections.SingleOrDefaultAsync(x => x.Id == selectionId.Value, ct)
                : await selections.OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
            if (selection == null) return "Migration datastore is not configured.";
            try
            {
                var scanned = await _scanner.ScanExactVmxAsync(selection.ClusterId, selection.ProxmoxHostId,
                    selection.StorageIdentifier ?? "", dto.VmxPath, ct);
                var vm = scanned.SingleOrDefault(x => string.Equals(x.VmxPath, dto.VmxPath,
                    StringComparison.Ordinal));
                if (vm == null) return "Source VM could not be verified on the datastore.";
                if (!vm.SnapshotCheckPassed) return vm.SnapshotWarning ?? "VMware snapshot check could not be completed.";
                if (vm.HasVmwareSnapshots) return vm.SnapshotWarning ?? "VMware snapshot detected; queueing blocked.";
                return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "VMware snapshot validation failed before queueing.");
                return "Could not verify VMware snapshots. Queueing is blocked until the datastore scan succeeds.";
            }
        }

        /// <summary>
        /// Add a queued item.
        /// </summary>
        [HttpPost("Queue")]
        [Consumes(MediaTypeNames.Application.Json)]
        [IgnoreAntiforgeryToken] // same-site fetch JSON; no form token
        [Produces(MediaTypeNames.Application.Json)]
        public async Task<IActionResult> QueueAdd([FromBody] QueueItemDto dto, CancellationToken ct)
        {
            return await SaveQueuedItemAsync(dto, null, ct);
        }

        private const string GuestCredentialsReverifiedStep = "GuestCredentialsReverified";

        // A rejection is eligible only until a later successful re-verification.
        // Retention includes all three native per-VM leases as well as irreversible
        // route/stop/cleanup receipts. Never infer eligibility from Failed alone.
        internal static IQueryable<int> RejectedGuestCredentialQueueIds(DbContext db)
        {
            var logs = db.Set<MigrationQueueLog>().AsNoTracking();
            var retained = MigrationRecoveryEvidence.QueueIdsRequiringRetention(db);
            return db.Set<MigrationQueueItem>().AsNoTracking()
                .Where(item => item.Status == "Failed" && !retained.Contains(item.Id) &&
                    logs.Any(log => log.ItemId == item.Id &&
                        log.Step == GuestQueueVerificationReceipt.RejectedStep &&
                        !logs.Any(later => later.ItemId == item.Id && later.Id > log.Id &&
                            later.Step == GuestCredentialsReverifiedStep)) &&
                    !logs.Any(log => log.ItemId == item.Id &&
                        (log.Step == MigrationSourceManifestService.Step ||
                         log.Step == D4SiteTargetPolicy.PreapprovalStep ||
                         log.Step == "OperatorPendingCancel" ||
                         log.Step == "NativeFailure" ||
                         log.Step == "NativeReadiness" ||
                         log.Step == NativeMixedManualVmdkWorker.AdmissionStep ||
                         log.Step == "NativeMixedManualSafetySnapshotIntent" ||
                         log.Step == NativeMixedManualVmdkWorker.DoneStep ||
                         log.Step == NativeMixedManualVmdkWorker.FailedStep ||
                         log.Step == NativeMixedManualVmdkWorker.RecoveryStep ||
                         log.Step == MigrationQueueRemovalService.DeferredUntilSnapshotCleanupStep ||
                         log.Step == MigrationSafetySnapshotRemoval.DeferredRevertRemovalStep)))
                .Select(item => item.Id);
        }

        internal static async Task<bool> CanReverifyRejectedCredentialsAsync(DbContext db, int id, CancellationToken ct)
        {
            // Do not change original batch journals while any dispatcher can
            // still consult them. A fresh Play creates a new immutable attempt.
            return db is MigrationDbContext &&
                !MigrationQueuePlayback.ReadState().Active &&
                !MigrationAutomationQueueStageController.IsRunning &&
                !MigrationAutomationQueueStageController.IsNativeDispatchScheduled &&
                !MigrationQueueControlGate.NativeRunning &&
                !await db.Set<MigrationRunLease>().AsNoTracking().AnyAsync(ct) &&
                await RejectedGuestCredentialQueueIds(db).AnyAsync(queueId => queueId == id, ct);
        }

        private async Task<IActionResult> SaveQueuedItemAsync(QueueItemDto dto,
            MigrationQueueItem? existing, CancellationToken ct,
            BulkTemplateTarget? bulkTarget = null, string? admissionActor = null)
        {
            if (dto == null)
                return BadRequest(new { ok = false, error = "Empty payload" });
            bool reverifyRejected = existing?.Status == "Failed";
            if (reverifyRejected && (!dto.Automated || string.IsNullOrWhiteSpace(dto.GuestVerificationToken) ||
                dto.GuestPrepOperations is { Count: 0 }))
                return BadRequest(new { ok = false, error = "Verify guest credentials again before returning this automatic migration to the queue." });
            string? proxmoxTags = null;
            string? tagWarning = null;
            try { proxmoxTags = ProxmoxVmTags.Normalize(dto.ProxmoxTags ?? existing?.ProxmoxTagsAtQueue); }
            catch (InvalidDataException error) { tagWarning = "Tags skipped: " + error.Message + " Migration can continue."; }
            var dedicated = MigrationDb as MigrationDbContext;
            var savedPlan = dedicated is not null && existing is not null
                ? await BareProx.Services.Migration.Planning.GuestPrepPlanStore.ReadHeadAsync(dedicated, existing.Id, ct) : null;
            bool persistPlan = dedicated is not null && (existing is null || savedPlan is not null);
            var actor = admissionActor ?? VerifiedGuestProof.Actor(User, HttpContext);
            if (persistPlan && actor.Length == 0) return Forbid();
            if (savedPlan is not null && dto.ExpectedGuestPrepRevision != savedPlan.Revision)
                return Conflict(new { ok = false, error = "The Guest Prep plan changed. Reload the queue before editing." });
            if (savedPlan is null && dto.ExpectedGuestPrepRevision is not null)
                return Conflict(new { ok = false, error = "The expected Guest Prep plan does not exist. Reload the queue." });
            if (existing is not null && dto.GuestPrepOperations is not null &&
                (savedPlan is null || (existing.Status != "AutomationPending" && !reverifyRejected) || existing.OsType == "l26" ||
                 dto.GuestPrepOperations.Count == 0))
                return BadRequest(new { ok = false, error =
                    "Guest Prep choices can be edited for an unstarted automatic Windows job with a saved plan. Install QEMU Guest Agent and drivers is required; requeue to change the migration route." });
            if (dto.GuestPrepOperations is { Count: 0 })
            {
                // Explicitly selecting no preparation means manual execution,
                // even if a new client still sends an automatic route flag.
                dto.Automated = false;
                dto.GuestVerificationToken = null;
                dto.NativeQcow2Override = null;
            }
            bool verifyCredentials = dto.Automated && (existing is null || dto.GuestVerificationToken is not null);
            if (verifyCredentials && !_guestProofs.Available)
                return StatusCode(503, new { ok = false, error = existing is null
                    ? "New automatic migrations require the dedicated migration database."
                    : "Changing guest credentials requires the dedicated migration database." });
            if (dto.GuestPrepOperations is { Count: > 0 })
            {
                var selectionError = !dto.Automated ? "Guest Prep operations require automatic migration." :
                    dto.OsType == "l26" ? (GuestPrepBundledSelection.Matches(dto.GuestPrepOperations, true)
                        ? null : "The supported Linux preparation bundle must be selected.") :
                    WindowsGuestPrepSelection.Error(dto.GuestPrepOperations, validateNewSelection: true);
                if (selectionError is not null) return BadRequest(new { ok = false, error = selectionError });
            }
            if (dto.OutputDiskMode.HasValue)
            {
                if (dto.OutputDiskMode is not (0 or 2 or 3))
                    return BadRequest(new { ok = false, error = "Unsupported disk method." });
            }
            // Manual wizard retains its existing snapshot check. For an
            // automated migration, resolve the actual source and chosen
            // Proxmox/ONTAP settings together below. A first-row settings
            // lookup could validate the wrong datastore in multi-cluster
            // installations.
            bool manualConversion = !dto.Automated && dto.OutputDiskMode is (2 or 3);
            if (manualConversion && (dto.VmId is null or < 100 ||
                !System.Text.RegularExpressions.Regex.IsMatch(dto.Name?.Trim() ?? "", @"^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$")))
                return BadRequest(new { ok = false, error = "Manual conversion requires a valid VMID and Proxmox VM name." });
            if (existing is not null && !dto.Automated && !manualConversion && !persistPlan)
            {
                var manualSnapshotError = await ValidateNoVmwareSnapshotsAsync(dto, existing.MigrationSelectionIdAtQueue, ct);
                if (manualSnapshotError != null)
                    return BadRequest(new { ok = false, error = manualSnapshotError });
            }

            BareProx.Services.Migration.Planning.Templates.MigrationTemplatePlan? selectedTemplate = null;
            string? frozenTemplateJson = null;
            if (dto.TemplateId.HasValue || dto.TemplateVersion.HasValue)
            {
                if (!dto.Automated || dto.TemplateId is null || dto.TemplateId == Guid.Empty ||
                    dto.TemplateVersion is null or < 1)
                    return BadRequest(new { ok = false, error = "An automated template requires an exact ID and version." });
                if (existing is not null)
                {
                    // A queue edit uses its original frozen preferences even
                    // after the reusable template has been deleted.
                    if (dto.TemplateId != existing.TemplateIdAtQueue ||
                        dto.TemplateVersion != existing.TemplateVersionAtQueue ||
                        string.IsNullOrWhiteSpace(existing.TemplatePlanJsonAtQueue))
                        return BadRequest(new { ok = false, error = "The queued template snapshot is incomplete or changed." });
                    try
                    {
                        selectedTemplate = BareProx.Services.Migration.Planning.Templates.MigrationTemplateJson
                            .Deserialize(existing.TemplatePlanJsonAtQueue);
                    }
                    catch (System.IO.InvalidDataException)
                    {
                        return BadRequest(new { ok = false, error = "The saved queue template snapshot is invalid." });
                    }
                    if (selectedTemplate.Version != dto.TemplateVersion.Value)
                        return BadRequest(new { ok = false, error = "The queued template revision does not match its saved snapshot." });
                }
                else
                    selectedTemplate = await new BareProx.Services.Migration.Planning.Templates.MigrationTemplateStore(_migrationStore)
                        .ReadAsync(dto.TemplateId.Value, dto.TemplateVersion.Value, ct);
                if (selectedTemplate is null)
                    return BadRequest(new { ok = false, error = "The selected template version does not exist." });
            }
            bool nativeSelectedAtQueue = false;
            MigrationSelection? automatedSelectedTarget = null;
            VmxItemDto? manualSource = null;
            VmxItemDto? verifiedNicSource = null;
            // The browser's Automated flag is untrusted. Re-resolve the VMware source VM
            // and enforce supported guest-OS candidates before accepting automatic queue items.
            // New DB plans also bind manual source/target identity. Historical
            // jobs without plans retain their original validation route.
            if (existing is null || persistPlan || dto.Automated || manualConversion || existing?.MigrationSelectionIdAtQueue is > 0 ||
                bulkTarget is not null)
            {
                // Distinguish configured cluster/datastore contexts by the
                // actual source VMX path AND VMware BIOS UUID. Only a unique
                // match may determine where this automated VM is queued.
                // Never silently bind source storage to first settings row.
                var configured = await MigrationDb.Set<MigrationSelection>().AsNoTracking()
                    .OrderBy(x => x.Id).ToListAsync(ct);
                if (configured.Count == 0)
                    return BadRequest(new { ok = false, error =
                        "Migration datastore is not configured." });
                var queuedUuid = new string((dto.Uuid ?? "")
                    .Where(Uri.IsHexDigit).ToArray());
                if (queuedUuid.Length != 32 || string.IsNullOrWhiteSpace(dto.VmxPath))
                    return BadRequest(new { ok = false, error =
                        "Automated queue source must have an exact VMX path and BIOS UUID." });

                var matchingDatastores = configured.Where(candidate =>
                    !string.IsNullOrWhiteSpace(candidate.StorageIdentifier) &&
                    dto.VmxPath.StartsWith("/mnt/pve/" + candidate.StorageIdentifier + "/", StringComparison.Ordinal))
                    .ToArray();
                MigrationSelection? selection = null;
                VmxItemDto? sourceVm = null;
                bool incompleteInventory = false;
                foreach (var candidate in matchingDatastores)
                {
                    IReadOnlyList<VmxItemDto> scanned;
                    try
                    {
                        var storage = candidate.StorageIdentifier!;
                        if (existing is null)
                        {
                            var source = await _datastoreInventory.ReadSourceAsync(candidate.ClusterId,
                                candidate.ProxmoxHostId, storage, dto.VmxPath, ct);
                            incompleteInventory |= source.Vm is null && !source.ListingComplete;
                            scanned = source.Vm is { } cachedVm ? [cachedVm] : [];
                        }
                        else
                        {
                            scanned = await _scanner.ScanExactVmxAsync(candidate.ClusterId,
                                candidate.ProxmoxHostId, storage, dto.VmxPath, ct);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Could not complete authoritative automated source scan for cluster {ClusterId}.",
                            candidate.ClusterId);
                        return BadRequest(new { ok = false, error =
                            "The configured VMware source inventory could not be read. Queue admission requires an unambiguous source." });
                    }
                    foreach (var observed in scanned)
                    {
                        if (!string.Equals(observed.VmxPath, dto.VmxPath,
                                StringComparison.Ordinal))
                            continue;
                        var observedUuid = new string((observed.UuidBios ?? "")
                            .Where(Uri.IsHexDigit).ToArray());
                        if (observedUuid.Length != 32 ||
                            !string.Equals(observedUuid, queuedUuid,
                                StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (selection != null)
                            return Conflict(new { ok = false, error =
                                "VMX path and BIOS UUID appear in multiple configured migration datastores. Select a unique source before queuing." });
                        selection = candidate;
                        sourceVm = observed;
                    }
                }
                if (incompleteInventory && (sourceVm is null || matchingDatastores.Length > 1))
                    return StatusCode(503, new { ok = false, error =
                        "The source inventory is still being refreshed. Try again when the datastore scan reaches this VM." });
                if (selection == null || sourceVm == null)
                    return BadRequest(new { ok = false, error =
                        "The VMware source was not found in the datastore inventory. Refresh the source list before adding it." });
                // All migration routes now require snapshot-free VMware
                // backing before GuestPrep and shutdown.
                if (!sourceVm.SnapshotCheckPassed)
                    return BadRequest(new { ok = false, error =
                        sourceVm.SnapshotWarning ??
                        "VMware snapshot inventory could not be verified." });
                if (sourceVm.HasVmwareSnapshots)
                    return BadRequest(new { ok = false, error =
                        "Existing VMware snapshots block migration. Remove or consolidate snapshots in VMware before queueing." });
                if (bulkTarget is not null)
                {
                    if (!bulkTarget.Matches(selection))
                        return Conflict(new { ok = false, error = "The migration target changed. Reload the bulk template page." });
                    if (!BulkMappingStillMatchesSource(sourceVm, dto))
                        return Conflict(new { ok = false, error = "The source disk or NIC inventory changed. Reload and review the mappings." });
                }
                automatedSelectedTarget = selection;
                verifiedNicSource = sourceVm;
                if (manualConversion) manualSource = sourceVm;
                if (dto.Automated && dto.OutputDiskMode.HasValue)
                {
                    // One native OS owner participates in the concurrency
                    // limit for all three disk methods.
                    // The actual guest family is independently attested before
                    // preparation, not trusted from this target OS hint.
                    bool needsNativeOwner = true;
                    if (dto.NativeQcow2Override.HasValue && dto.NativeQcow2Override.Value != needsNativeOwner)
                        return BadRequest(new { ok = false, error = "Disk method conflicts with the requested guest workflow." });
                    dto.NativeQcow2Override = needsNativeOwner;
                }
                // Disk mode is the operator's explicit choice; obsolete cluster
                // feature toggles must not determine method availability.
                // Storage eligibility is validated independently below.
                if (dto.OutputDiskMode is (2 or 3) && selection.SelectedNetappVolumeId is not > 0)
                    return BadRequest(new { ok = false, error =
                        "A configured ONTAP volume is required for disk cloning or conversion." });
                nativeSelectedAtQueue = dto.Automated && (dto.OutputDiskMode.HasValue ||
                    dto.OsType == "l26" || existing?.NativeQcow2SelectedAtQueue == true);

                if (selectedTemplate is not null)
                {
                    try
                    {
                        frozenTemplateJson = BareProx.Services.Migration.Planning.Templates.MigrationTemplateQueueBinding.Freeze(
                            selectedTemplate, selection, sourceVm, dto, nativeSelectedAtQueue);
                    }
                    catch (System.IO.InvalidDataException ex)
                    {
                        return BadRequest(new { ok = false, error = ex.Message });
                    }
                }

                // Release-specific checks use the consumed guest attestation below.
            }

            var destinationInventory = existing is null && automatedSelectedTarget?.StorageIdentifier is { } queuedStorage
                ? await _datastoreInventory.ReadDestinationAsync(automatedSelectedTarget.ClusterId,
                    automatedSelectedTarget.ProxmoxHostId, queuedStorage, ct)
                : null;

            // Clone and cutover workflows still verify live volume identity and style.
            // Queue admission reads the independently discovered ONTAP capability.
            int? selectedMode = dto.OutputDiskMode ?? existing?.OutputDiskModeAtQueue ??
                (dto.Automated && nativeSelectedAtQueue ? 2 : 0);
            if (dto.UnmapSourceVmdks && selectedMode != 0)
                return BadRequest(new { ok = false, error =
                    "VMware source VMDK unmapping is available only with Use existing VMDKs." });
            if (selectedMode is 2 or 3)
            {
                var targetSelection = automatedSelectedTarget ??
                    await MigrationDb.Set<MigrationSelection>().AsNoTracking()
                        .OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
                if (targetSelection?.SelectedNetappVolumeId is not > 0)
                    return BadRequest(new { ok = false, error =
                        "QCOW2/RAW requires a configured ONTAP source volume." });
                var selectedVolume = await _db.SelectedNetappVolumes.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == targetSelection.SelectedNetappVolumeId.Value, ct);
                if (selectedVolume is null || selectedVolume.Disabled == true ||
                    !Guid.TryParse(selectedVolume.Uuid, out var exactVolumeUuid) ||
                    exactVolumeUuid == Guid.Empty)
                    return BadRequest(new { ok = false, error =
                        "QCOW2/RAW requires an enabled ONTAP volume with an exact UUID." });
                try
                {
                    if (existing is null &&
                        (destinationInventory is null ||
                         destinationInventory.SelectedVolumeId != targetSelection.SelectedNetappVolumeId ||
                         destinationInventory.CloneVolumeUuid != exactVolumeUuid ||
                         destinationInventory.CloneControllerId != selectedVolume.NetappControllerId ||
                         destinationInventory.CloneSupported is null))
                        return StatusCode(503, new { ok = false, error =
                            "ONTAP capability inventory is waiting for a refresh. Try again after the datastore refresh." +
                            await _datastoreInventory.DescribeDestinationRefreshFailureAsync(targetSelection.ClusterId,
                                targetSelection.ProxmoxHostId, targetSelection.StorageIdentifier!, ct) });
                    var supported = existing is null ? destinationInventory!.CloneSupported == true :
                        await _capabilities.GetOntapCloneSupportAsync(
                            selectedVolume.NetappControllerId, exactVolumeUuid, ct);
                    if (!supported)
                        return BadRequest(new { ok = false, error =
                            "QCOW2/RAW requires an ONTAP FlexVol. Use existing VMDKs on FlexGroup." });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "QCOW2/RAW ONTAP volume-style preflight rejected VM {VmId}.", dto.VmId);
                    return BadRequest(new { ok = false, error =
                        "QCOW2/RAW volume check failed: " + ex.Message });
                }
            }

            if (existing is null || existing.VmId != dto.VmId)
            {
                if (dto.VmId is null or < 100 or > 999999999)
                    return BadRequest(new { ok = false, error = "Proxmox VMID must be between 100 and 999999999." });
                var target = automatedSelectedTarget ?? await MigrationDb.Set<MigrationSelection>()
                    .AsNoTracking().OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
                if (target is null || string.IsNullOrWhiteSpace(target.StorageIdentifier))
                    return BadRequest(new { ok = false, error =
                        "Migration target storage is not configured; VMID reuse cannot be verified." });
                var targetHost = await _db.ProxmoxHosts.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.Id == target.ProxmoxHostId && x.ClusterId == target.ClusterId, ct);
                var node = !string.IsNullOrWhiteSpace(targetHost?.Hostname) ? targetHost.Hostname : targetHost?.HostAddress;
                if (string.IsNullOrWhiteSpace(node))
                    return BadRequest(new { ok = false, error = "Migration target node is missing." });
                try
                {
                    if (existing is null && destinationInventory is null)
                        return StatusCode(503, new { ok = false, error =
                            "Proxmox destination inventory is waiting for a refresh. Try again after the datastore refresh." +
                            await _datastoreInventory.DescribeDestinationRefreshFailureAsync(target.ClusterId,
                                target.ProxmoxHostId, target.StorageIdentifier!, ct) });
                    if (existing is null && destinationInventory!.VmidPolicy?.PermitsExplicit(dto.VmId.Value) == false)
                        return Conflict(new { ok = false, error =
                            "This VMID violates the destination cluster's enforced guest ID range or uniqueness policy. Request the next available VMID." });
                    var available = existing is null
                        ? !destinationInventory!.OccupiedVmids.Contains(dto.VmId.Value)
                        : await _migration.IsVmidAvailableAsync(node, dto.VmId.Value, ct,
                            target.ClusterId, target.StorageIdentifier);
                    if (!available)
                        return Conflict(new { ok = false, error =
                            "This VMID is occupied by Proxmox or an existing images/VMID directory on the selected datastore. Request the next available VMID." });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    _logger.LogWarning(error, "Cannot verify queued Proxmox VMID availability.");
                    return StatusCode(503, new { ok = false, error = "Unable to verify this VMID in Proxmox. Queue entry was not saved." });
                }
            }

            // Tag policy is advisory at admission. Keep valid requested tags
            // for a fresh permission check at final assignment; never fall
            // back to a different destination for an unpinned item.
            if (proxmoxTags is not null)
            {
                var tagTarget = automatedSelectedTarget;
                if (tagTarget is null && existing?.MigrationSelectionIdAtQueue is int pinnedTagSelection)
                    tagTarget = await MigrationDb.Set<MigrationSelection>().AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == pinnedTagSelection, ct);
                if (tagTarget is null || dto.VmId is not >= 100)
                {
                    tagWarning = "Tags skipped: no pinned Proxmox destination or valid VMID. Migration can continue.";
                    proxmoxTags = null;
                }
                else
                {
                    var tagHost = await _db.ProxmoxHosts.AsNoTracking().SingleOrDefaultAsync(x =>
                        x.Id == tagTarget.ProxmoxHostId && x.ClusterId == tagTarget.ClusterId, ct);
                    if (tagHost is null)
                        tagWarning = "Proxmox tag validation host unavailable. Tags will be checked again during migration.";
                    else
                    {
                        try
                        {
                            proxmoxTags = await _migration.ValidateVmTagsAsync(
                                string.IsNullOrWhiteSpace(tagHost.Hostname) ? tagHost.HostAddress : tagHost.Hostname,
                                tagTarget.ClusterId, dto.VmId.Value, proxmoxTags, ct);
                        }
                        catch (InvalidDataException error)
                        {
                            tagWarning = "Proxmox tag warning: " + error.Message + " Migration can continue; tags will be checked again.";
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception error)
                        {
                            _logger.LogWarning("Cannot verify destination Proxmox tag policy for VMID {VmId} ({ErrorType}).",
                                dto.VmId, error.GetType().Name);
                            tagWarning = "Proxmox tag policy could not be verified. Migration can continue; tags will be checked again.";
                        }
                    }
                }
            }

            if (dto.GuestPrepOperations?.Contains(nameof(GuestPrepOperation.EnableHa), StringComparer.Ordinal) == true)
            {
                if (automatedSelectedTarget is null)
                    return BadRequest(new { ok = false, error = "Select a migration target for HA." });
                var haHost = await _db.ProxmoxHosts.AsNoTracking().SingleOrDefaultAsync(
                    x => x.Id == automatedSelectedTarget.ProxmoxHostId && x.ClusterId == automatedSelectedTarget.ClusterId, ct);
                try
                {
                    if (existing is null && destinationInventory?.HaAvailable is null)
                        return StatusCode(503, new { ok = false, error =
                            "Proxmox HA inventory is waiting for a refresh." +
                            await _datastoreInventory.DescribeDestinationRefreshFailureAsync(automatedSelectedTarget.ClusterId,
                                automatedSelectedTarget.ProxmoxHostId, automatedSelectedTarget.StorageIdentifier!, ct) });
                    var haAvailable = existing is null ? destinationInventory!.HaAvailable == true :
                        haHost is not null && await _migration.HasHaAsync(
                            string.IsNullOrWhiteSpace(haHost.Hostname) ? haHost.HostAddress : haHost.Hostname,
                            automatedSelectedTarget.ClusterId, ct);
                    if (!haAvailable)
                        return BadRequest(new { ok = false, error = "HA is unavailable on the selected Proxmox cluster." });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    _logger.LogWarning("Queue HA capability could not be verified ({ErrorType}).", error.GetType().Name);
                    return StatusCode(503, new { ok = false, error = "HA capability could not be verified. Try again." });
                }
            }

            VerifiedGuestProof.VerifiedCredentials? verifiedCredentials = null;
            if (dto.Automated && existing is null)
            {
                // Consume only inside the queue transaction after all preflight validation.
                if (dto.VmId is null or < 100 || string.IsNullOrWhiteSpace(dto.Name))
                    return BadRequest(new { ok = false, error = "VM name and valid VMID are required." });
            }

            if (dto.Automated && (dto.VmId is null or < 100 ||
                    !System.Text.RegularExpressions.Regex.IsMatch(dto.Name?.Trim() ?? "", @"^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$")))
                return BadRequest(new { ok = false, error = "A valid Proxmox destination name and VMID are required." });
            if (existing?.MigrationSelectionIdAtQueue is not null &&
                (automatedSelectedTarget is null || automatedSelectedTarget.Id != existing.MigrationSelectionIdAtQueue ||
                 automatedSelectedTarget.ClusterId != existing.ClusterIdAtQueue ||
                 automatedSelectedTarget.ProxmoxHostId != existing.ProxmoxHostIdAtQueue ||
                 automatedSelectedTarget.StorageIdentifier != existing.StorageIdentifierAtQueue ||
                 automatedSelectedTarget.SelectedNetappVolumeId != existing.SelectedNetappVolumeIdAtQueue))
                return Conflict(new { ok = false, error = "The original source/target datastore settings changed. The saved job was not edited." });

            var entity = new MigrationQueueItem
            {
                VmId = dto.VmId,
                Name = dto.Name?.Trim(),
                CpuType = dto.CpuType?.Trim(),
                OsType = dto.OsType?.Trim(),
                // Future native preference is immutable after queueing;
                // no active worker reads it as authorization to migrate.
                NativeQcow2Override = dto.Automated ? dto.NativeQcow2Override : null,
                NativeQcow2SelectedAtQueue = dto.Automated && nativeSelectedAtQueue,
                OutputDiskModeAtQueue = dto.Automated
                    ? dto.OutputDiskMode ?? (int)(nativeSelectedAtQueue
                        ? BareProx.Services.Migration.Planning.Policies.MigrationDiskMode.Qcow2
                        : BareProx.Services.Migration.Planning.Policies.MigrationDiskMode.UseVmdks)
                    : dto.OutputDiskMode,
                UnmapSourceVmdksAtQueue = dto.UnmapSourceVmdks,
                ProxmoxTagsAtQueue = proxmoxTags,
                TemplateIdAtQueue = dto.TemplateId,
                TemplateVersionAtQueue = selectedTemplate?.Version,
                TemplatePlanJsonAtQueue = frozenTemplateJson,
                MigrationSelectionIdAtQueue = automatedSelectedTarget?.Id,
                ClusterIdAtQueue = automatedSelectedTarget?.ClusterId,
                ProxmoxHostIdAtQueue = automatedSelectedTarget?.ProxmoxHostId,
                StorageIdentifierAtQueue = automatedSelectedTarget?.StorageIdentifier,
                SelectedNetappVolumeIdAtQueue = automatedSelectedTarget?.SelectedNetappVolumeId,
                PrepareVirtio = dto.PrepareVirtio,
                MountVirtioIso = dto.MountVirtioIso,
                VirtioIsoName = dto.VirtioIsoName?.Trim(),
                ScsiController = dto.ScsiController?.Trim(),
                VmxPath = dto.VmxPath?.Trim(),
                Uuid = dto.Uuid?.Trim(),
                Uefi = dto.Uefi,
                MemoryMiB = dto.MemoryMiB,
                Sockets = dto.Sockets,
                Cores = dto.Cores,
                DisksJson = ToJsonStringOrEmpty(dto.Disks, dto.DisksJson),
                NicsJson = ToJsonStringOrEmpty(dto.Nics, dto.NicsJson),
                GuestUsername = existing?.GuestUsername ?? verifiedCredentials?.Username,
                EncryptedGuestPassword = existing?.EncryptedGuestPassword ?? verifiedCredentials?.EncryptedPassword,
                Status = dto.Automated ? "AutomationPending" : "Queued",
                CreatedAtUtc = existing?.CreatedAtUtc ?? DateTime.UtcNow
            };

            try
            {
                // Serialize admission with this process's Run queue and
                // cancel/remove gates. SQLite SERIALIZABLE remains the
                // cross-instance authority.
                await MigrationQueueControlGate.Sync.WaitAsync(ct);
                try
                {
                // Queue insertion is planning only. A held/active migration
                // owner must not prevent adding an independent future job.
                // Editing an unaccepted VM is planning-only and must not be
                // blocked by unrelated active workers. Per-item ownership,
                // admission and retention checks remain transactional.
                await using var addTx = await MigrationDb.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, ct);
                if (reverifyRejected && !await CanReverifyRejectedCredentialsAsync(MigrationDb, existing!.Id, ct))
                    return Conflict(new { ok = false, error = "This failed migration no longer qualifies for credential re-verification. Reload the queue and inspect its ownership." });
                var autoMacIndexes = dto.AutoNicMacIndexes ?? [];
                string[] allocatedMacs = [];
                if (autoMacIndexes.Length != 0 &&
                    (dedicated is null || entity.ClusterIdAtQueue is not > 0 || verifiedNicSource is null))
                    return Conflict(new { ok = false, error =
                        "Automatic MAC allocation requires the dedicated migration store and a verified Proxmox target and VMware source." });
                if (dedicated is not null && entity.ClusterIdAtQueue is > 0)
                {
                    try
                    {
                        allocatedMacs = await MigrationMacAddresses.PrepareQueueMacsAsync(dedicated,
                            entity.ClusterIdAtQueue.Value, entity, existing?.Id, autoMacIndexes, dto.SourceNicMacs,
                            verifiedNicSource?.Nics.Select(nic => nic.Mac), ct);
                    }
                    catch (InvalidDataException error)
                    {
                        return Conflict(new { ok = false, error = error.Message });
                    }
                }
                if (verifyCredentials)
                {
                    var config = await _vcenterSettings.ReadAsync(ct);
                    verifiedCredentials = await _guestProofs.ConsumeAsync(dto.GuestVerificationToken, existing?.Uuid ?? dto.Uuid,
                        actor, VerifiedGuestProof.SettingsFingerprint(config),
                        dto.OsType == "l26" ? BareProx.Services.Migration.Planning.GuestPrepProvider.Linux
                            : BareProx.Services.Migration.Planning.GuestPrepProvider.Windows, ct);
                    if (verifiedCredentials is null)
                        return BadRequest(new { ok = false, error = existing is null
                            ? "Verify this source guest again before adding automatic migration to the queue."
                            : "Verify the new guest credentials before saving changes." });
                    var context = verifiedCredentials.Context;
                    if (savedPlan?.VcenterVmId is { Length: > 0 } pinnedVmId &&
                        string.Equals(savedPlan.VcenterAuthority, context.VcenterAuthority, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(pinnedVmId, context.VcenterVmId, StringComparison.Ordinal))
                        return Conflict(new { ok = false, error =
                            "The new credentials were verified on a different vCenter VM. Requeue the original source if its vCenter identity changed." });
                    entity.GuestUsername = verifiedCredentials.Username;
                    entity.EncryptedGuestPassword = verifiedCredentials.EncryptedPassword;
                    GuestQueueVerificationReceipt.Apply(entity, verifiedCredentials);
                    if (verifiedCredentials.Attestation is null)
                        return BadRequest(new { ok = false, error = "Verify this source guest again to obtain its actual OS release." });
                    if (reverifyRejected)
                    {
                        var rejectedUtc = await MigrationDb.Set<MigrationQueueLog>().AsNoTracking()
                            .Where(log => log.ItemId == existing!.Id && log.Step == GuestQueueVerificationReceipt.RejectedStep)
                            .OrderByDescending(log => log.Id).Select(log => log.Utc).FirstAsync(ct);
                        if (entity.GuestVerifiedUtc is not DateTime verifiedUtc || verifiedUtc <= rejectedUtc)
                            return BadRequest(new { ok = false, error = "Verify credentials again after the guest login rejection before saving." });
                    }
                }
                if (dto.Automated && (verifiedCredentials is not null || !string.IsNullOrWhiteSpace(existing?.GuestVerifiedRelease)))
                {
                    var release = verifiedCredentials?.Attestation?.VerifiedRelease ?? existing!.GuestVerifiedRelease!;
                    try
                    {
                        if (dto.OsType == "l26")
                        {
                            var privileges = verifiedCredentials?.Attestation?.Privileges ??
                                (existing?.GuestVerifiedPrivilegesJson is string json
                                    ? JsonSerializer.Deserialize<NativeQcow2GuestOsAttestationService.LinuxPrivileges>(json) : null);
                            if (!GuestQueueVerificationReceipt.ValidLinuxPrivileges(entity.GuestUsername!, privileges))
                                return BadRequest(new { ok = false, error = "Native Linux Guest Operations require verified root-shell and shutdown privileges for the queued account." });
                            var webRoot = _environment.WebRootPath ?? Path.Combine(_environment.ContentRootPath, "wwwroot");
                            entity.GuestResolvedLinuxBundle = await NativeLinuxOfflineBundleTransfer.RequireAvailableAsync(webRoot, release, ct);
                            var minimum = GuestQueueVerificationReceipt.MinimumCpuTier(release);
                            if (minimum > 0)
                            {
                                var target = automatedSelectedTarget!;
                                var host = await _db.ProxmoxHosts.AsNoTracking().SingleOrDefaultAsync(x =>
                                    x.Id == target.ProxmoxHostId && x.ClusterId == target.ClusterId, ct);
                                if (host is null) return BadRequest(new { ok = false, error = "The pinned destination host is unavailable." });
                                var cpu = await _migration.GetClusterCpuRecommendationAsync(
                                    string.IsNullOrWhiteSpace(host.Hostname) ? host.HostAddress : host.Hostname,
                                    target.ClusterId, ct);
                                var selectedTier = MigrationCapabilityInventory.CpuTier(entity.CpuType);
                                if (!cpu.Verified || selectedTier < minimum || selectedTier > MigrationCapabilityInventory.CpuTier(cpu.CpuType))
                                    return BadRequest(new { ok = false, error = $"{release} requires a selected x86-64-v{minimum} or newer CPU supported by the destination cluster. " + cpu.Note });
                            }
                        }
                        else
                        {
                            entity.GuestResolvedDriverSet = NativeQcow2WindowsPayloadManifestBuilder.ResolveDriverSet(release);
                            entity.GuestResolvedLegacySata = release == "Windows Server 2012 R2";
                            if (entity.GuestResolvedLegacySata == true && !nativeSelectedAtQueue)
                                return BadRequest(new { ok = false, error = "Automatic Server 2012 R2 migration requires the native Windows workflow. Select a disk method and save the queue entry again." });
                            IReadOnlyList<string>? operations = dto.GuestPrepOperations;
                            if (operations is null && existing is not null)
                                operations = await GuestPrepPlanStore.ReadWindowsSelectionAsync(MigrationDb, existing, ct);
                            GuestQueueVerificationReceipt.ValidateLegacySata(release, operations, entity.DisksJson);
                        }
                    }
                    catch (Exception error) when (error is InvalidDataException or NotSupportedException or JsonException)
                    {
                        return BadRequest(new { ok = false, error = error is JsonException ? "Saved guest verification or disk layout is invalid." : error.Message });
                    }
                }
                if (persistPlan || bulkTarget is not null)
                {
                    // Re-read settings under the SAME writer transaction. A concurrent
                    // settings editor cannot bind this plan to a stale datastore target.
                    var liveTarget = await MigrationDb.Set<MigrationSelection>().AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == automatedSelectedTarget!.Id, ct);
                    if (liveTarget is null || liveTarget.ClusterId != automatedSelectedTarget!.ClusterId ||
                        liveTarget.ProxmoxHostId != automatedSelectedTarget.ProxmoxHostId ||
                        liveTarget.StorageIdentifier != automatedSelectedTarget.StorageIdentifier ||
                        liveTarget.SelectedNetappVolumeId != automatedSelectedTarget.SelectedNetappVolumeId)
                        return Conflict(new { ok = false, error = "Migration source/target settings changed. Reload before saving." });
                    if (existing is not null)
                    {
                        var livePlan = await BareProx.Services.Migration.Planning.GuestPrepPlanStore.ReadHeadAsync(dedicated!, existing.Id, ct);
                        if (livePlan is null || livePlan.Revision != dto.ExpectedGuestPrepRevision ||
                            livePlan.QueueFingerprint != BareProx.Services.Migration.Planning.GuestPrepPlanStore.QueueFingerprint(existing))
                            return Conflict(new { ok = false, error = "The saved queue or Guest Prep revision changed. Reload before editing." });
                        savedPlan = livePlan;
                    }
                }
                if (existing is not null)
                {
                    // A Play-accepted VM is frozen even before a worker changes
                    // its durable Queued/AutomationPending status.
                    var playback = MigrationQueuePlayback.ReadState();
                    if (playback.Active && playback.AcceptedIds.Contains(existing.Id))
                        return Conflict(new { ok = false, error =
                            "This VM has already been accepted by Play; editing is locked." });

                    // Other VMs may own the global lease. The edited VM must
                    // have NO admission, execution, cutover or recovery intent.
                    if (await MigrationDb.Set<MigrationNativeAttemptLease>()
                            .AsNoTracking().AnyAsync(x => x.QueueItemId == existing.Id, ct) ||
                        await MigrationDb.Set<MigrationNativeExecutionLease>()
                            .AsNoTracking().AnyAsync(x => x.QueueItemId == existing.Id, ct) ||
                        (MigrationDb is MigrationDbContext &&
                         await MigrationDb.Set<MigrationNativeCutoverLease>()
                            .AsNoTracking().AnyAsync(x => x.QueueItemId == existing.Id, ct)) ||
                        await MigrationRecoveryEvidence.QueueIdsRequiringRetention(MigrationDb)
                            .AnyAsync(itemId => itemId == existing.Id, ct) ||
                        await MigrationDb.Set<MigrationQueueLog>().AsNoTracking()
                            .AnyAsync(log => log.ItemId == existing.Id &&
                                ((!reverifyRejected && log.Step == "NativeParallelAdmission") ||
                                 log.Step == NativeMixedManualVmdkWorker.AdmissionStep ||
                                 log.Step == "NativeMixedManualSafetySnapshotIntent" ||
                                 log.Step == NativeMixedManualVmdkWorker.DoneStep ||
                                 log.Step == NativeMixedManualVmdkWorker.FailedStep ||
                                 log.Step == NativeMixedManualVmdkWorker.RecoveryStep), ct))
                        return Conflict(new { ok = false, error =
                            "This VM has migration admission, ownership or recovery evidence. Editing is locked." });

                }

                // Check every nonterminal queue entry, plus Failed/Canceled
                // attempts retaining irreversible route, clone or cleanup
                // evidence. A terminal label alone must not permit the same
                // VMware source or Proxmox VMID to be queued a second time.
                // Keep this SQL query and the insert in one transaction.
                var competing = MigrationRecoveryEvidence
                    .QueueRowsHoldingSourceOrTarget(MigrationDb);
                if (existing is not null) competing = competing.Where(x => x.Id != existing.Id);
                var targetVmid = entity.VmId;
                var editingId = existing?.Id ?? 0;
                // A completed row still visible in the queue also prevents
                // a second entry for the same VMware source. The existing
                // recovery guards below additionally protect retained claims.
                var visibleSources = await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                    .Where(x => x.Status != "Archived" && x.Id != editingId)
                    .Select(x => new NativeQcow2SourceCollisionGuard.Identity(x.Id, x.Uuid, x.VmxPath))
                    .ToArrayAsync(ct);
                if (NativeQcow2SourceCollisionGuard.ConflictsWithExistingSource(entity.Uuid, entity.VmxPath, visibleSources))
                    return Conflict(new { ok = false, error = "Already in queue. Remove the existing queue entry before adding this VM again." });
                if (targetVmid.HasValue &&
                    (await competing.AnyAsync(x => x.VmId == targetVmid, ct) ||
                     await MigrationDb.Set<MigrationNativeAttemptLease>().AnyAsync(x => x.TargetVmId == targetVmid &&
                         (editingId == 0 || x.QueueItemId != editingId), ct) ||
                     (MigrationDb is MigrationDbContext && await MigrationDb.Set<MigrationNativeCutoverLease>().AnyAsync(x =>
                         x.TargetVmId == targetVmid && (editingId == 0 || x.QueueItemId != editingId), ct))))
                    return Conflict(new { ok = false, error =
                        "A queued or unreconciled migration already owns the Proxmox VMID. Inspect its Recovery details before adding another attempt." });

                // BIOS UUID separators/case must never defeat source
                // collision screening. SQL equality on raw UUID strings
                // does not detect equivalent VMware UUID representations.
                // Read only source identities while holding the same SQLite
                // admission transaction as the destination check and INSERT.
                var sourceRows = await competing
                    .Where(x => x.VmxPath != null || x.Uuid != null)
                    .Select(x => new { x.Id, x.Uuid, x.VmxPath })
                    .ToListAsync(ct);
                var sourceClaims = await MigrationDb.Set<MigrationNativeAttemptLease>().AsNoTracking()
                    .Where(x => editingId == 0 || x.QueueItemId != editingId)
                    .Select(x => new NativeQcow2SourceCollisionGuard.Identity(x.QueueItemId, x.SourceBiosUuid, x.SourceVmxPath))
                    .ToListAsync(ct);
                if (NativeQcow2SourceCollisionGuard.ConflictsWithExistingSource(
                    entity.Uuid, entity.VmxPath,
                    sourceRows.Select(x => new NativeQcow2SourceCollisionGuard
                        .Identity(x.Id, x.Uuid, x.VmxPath)).Concat(sourceClaims).ToArray()))
                    return Conflict(new { ok = false, error =
                        "A queued or unreconciled migration owns this VMware source identity, or its BIOS UUID is invalid. Inspect Recovery before adding a duplicate attempt." });

                if (existing is null)
                {
                    MigrationDb.Set<MigrationQueueItem>().Add(entity);
                    await MigrationDb.SaveChangesAsync(ct);
                }
                else
                {
                    if (await MigrationRecoveryEvidence.QueueIdsRequiringRetention(MigrationDb)
                            .AnyAsync(id => id == existing.Id, ct) ||
                        await MigrationDb.Set<MigrationQueueLog>().AnyAsync(log => log.ItemId == existing.Id &&
                            !reverifyRejected && log.Step == "NativeParallelAdmission", ct))
                        return Conflict(new { ok = false, error = "This job already has execution or recovery evidence and cannot be edited." });
                    var updated = await MigrationDb.Set<MigrationQueueItem>()
                    .Where(x => x.Id == existing.Id && x.Status == existing.Status &&
                        x.VmId == existing.VmId &&
                        x.Name == existing.Name &&
                        x.CpuType == existing.CpuType &&
                        x.OsType == existing.OsType &&
                        x.PrepareVirtio == existing.PrepareVirtio &&
                        x.MountVirtioIso == existing.MountVirtioIso &&
                        x.VirtioIsoName == existing.VirtioIsoName &&
                        x.ScsiController == existing.ScsiController &&
                        x.VmxPath == existing.VmxPath &&
                        x.Uuid == existing.Uuid &&
                        x.Uefi == existing.Uefi &&
                        x.MemoryMiB == existing.MemoryMiB &&
                        x.Sockets == existing.Sockets &&
                        x.Cores == existing.Cores &&
                        x.DisksJson == existing.DisksJson &&
                        x.NicsJson == existing.NicsJson &&
                        x.TemplateIdAtQueue == existing.TemplateIdAtQueue &&
                        x.TemplateVersionAtQueue == existing.TemplateVersionAtQueue &&
                        x.TemplatePlanJsonAtQueue == existing.TemplatePlanJsonAtQueue &&
                        x.OutputDiskModeAtQueue == existing.OutputDiskModeAtQueue &&
                        x.UnmapSourceVmdksAtQueue == existing.UnmapSourceVmdksAtQueue &&
                        x.ProxmoxTagsAtQueue == existing.ProxmoxTagsAtQueue &&
                        x.NativeQcow2SelectedAtQueue == existing.NativeQcow2SelectedAtQueue &&
                        x.NativeQcow2Override == existing.NativeQcow2Override &&
                        x.MigrationSelectionIdAtQueue == existing.MigrationSelectionIdAtQueue &&
                        x.ClusterIdAtQueue == existing.ClusterIdAtQueue &&
                        x.ProxmoxHostIdAtQueue == existing.ProxmoxHostIdAtQueue &&
                        x.StorageIdentifierAtQueue == existing.StorageIdentifierAtQueue &&
                        x.SelectedNetappVolumeIdAtQueue == existing.SelectedNetappVolumeIdAtQueue &&
                        x.GuestUsername == existing.GuestUsername &&
                        x.EncryptedGuestPassword == existing.EncryptedGuestPassword)
                    .ExecuteUpdateAsync(up => up
                        .SetProperty(x => x.Status, entity.Status)
                        .SetProperty(x => x.VmId, dto.VmId)
                        .SetProperty(x => x.Name, dto.Name == null ? null : dto.Name.Trim())
                        .SetProperty(x => x.CpuType, dto.CpuType == null ? null : dto.CpuType.Trim())
                        .SetProperty(x => x.OsType, dto.OsType == null ? null : dto.OsType.Trim())
                        .SetProperty(x => x.PrepareVirtio, dto.PrepareVirtio)
                        .SetProperty(x => x.MountVirtioIso, dto.MountVirtioIso)
                        .SetProperty(x => x.VirtioIsoName, dto.VirtioIsoName == null ? null : dto.VirtioIsoName.Trim())
                        .SetProperty(x => x.ScsiController, dto.ScsiController == null ? null : dto.ScsiController.Trim())
                        .SetProperty(x => x.VmxPath, dto.VmxPath == null ? null : dto.VmxPath.Trim())
                        .SetProperty(x => x.Uuid, dto.Uuid == null ? null : dto.Uuid.Trim())
                        .SetProperty(x => x.Uefi, dto.Uefi)
                        .SetProperty(x => x.MemoryMiB, dto.MemoryMiB)
                        .SetProperty(x => x.Sockets, dto.Sockets)
                        .SetProperty(x => x.Cores, dto.Cores)
                        .SetProperty(x => x.DisksJson, entity.DisksJson)
                        .SetProperty(x => x.NicsJson, entity.NicsJson)
                        .SetProperty(x => x.OutputDiskModeAtQueue, entity.OutputDiskModeAtQueue)
                        .SetProperty(x => x.UnmapSourceVmdksAtQueue, entity.UnmapSourceVmdksAtQueue)
                        .SetProperty(x => x.ProxmoxTagsAtQueue, entity.ProxmoxTagsAtQueue)
                        .SetProperty(x => x.NativeQcow2SelectedAtQueue, entity.NativeQcow2SelectedAtQueue)
                        .SetProperty(x => x.NativeQcow2Override, entity.NativeQcow2Override)
                        .SetProperty(x => x.TemplateIdAtQueue, entity.TemplateIdAtQueue)
                        .SetProperty(x => x.TemplateVersionAtQueue, entity.TemplateVersionAtQueue)
                        .SetProperty(x => x.TemplatePlanJsonAtQueue, entity.TemplatePlanJsonAtQueue)
                        .SetProperty(x => x.GuestUsername, entity.GuestUsername)
                        .SetProperty(x => x.EncryptedGuestPassword, entity.EncryptedGuestPassword)
                        .SetProperty(x => x.MigrationSelectionIdAtQueue, entity.MigrationSelectionIdAtQueue)
                        .SetProperty(x => x.ClusterIdAtQueue, entity.ClusterIdAtQueue)
                        .SetProperty(x => x.ProxmoxHostIdAtQueue, entity.ProxmoxHostIdAtQueue)
                        .SetProperty(x => x.StorageIdentifierAtQueue, entity.StorageIdentifierAtQueue)
                        .SetProperty(x => x.SelectedNetappVolumeIdAtQueue, entity.SelectedNetappVolumeIdAtQueue), ct);
                    if (updated != 1)
                        return Conflict(new { ok = false, error = "The queued job changed or started while editing. Reload it; no changes were saved." });
                    entity.Id = existing.Id;
                    if (verifiedCredentials is not null && MigrationDb is MigrationDbContext)
                    {
                        // The credential-change trigger has already invalidated
                        // the old receipt. Install the newly consumed evidence
                        // only inside this same serializable queue transaction.
                        if (await MigrationDb.Set<MigrationQueueItem>().Where(x => x.Id == entity.Id)
                            .ExecuteUpdateAsync(up => up
                                .SetProperty(x => x.GuestVerifiedUtc, entity.GuestVerifiedUtc)
                                .SetProperty(x => x.GuestVerifiedFamily, entity.GuestVerifiedFamily)
                                .SetProperty(x => x.GuestVerifiedRelease, entity.GuestVerifiedRelease)
                                .SetProperty(x => x.GuestVerifiedPrivilegesJson, entity.GuestVerifiedPrivilegesJson)
                                .SetProperty(x => x.GuestVerifiedCredentialFingerprint, entity.GuestVerifiedCredentialFingerprint)
                                .SetProperty(x => x.GuestVerifiedVcenterVmId, entity.GuestVerifiedVcenterVmId)
                                .SetProperty(x => x.GuestVerifiedBiosUuid, entity.GuestVerifiedBiosUuid)
                                .SetProperty(x => x.GuestVerifiedToolsIdentity, entity.GuestVerifiedToolsIdentity)
                                .SetProperty(x => x.GuestVerifiedProcessId, entity.GuestVerifiedProcessId)
                                .SetProperty(x => x.GuestVerifiedVcenterAuthority, entity.GuestVerifiedVcenterAuthority)
                                .SetProperty(x => x.GuestVerifiedSettingsFingerprint, entity.GuestVerifiedSettingsFingerprint)
                                .SetProperty(x => x.GuestResolvedDriverSet, entity.GuestResolvedDriverSet)
                                .SetProperty(x => x.GuestResolvedLinuxBundle, entity.GuestResolvedLinuxBundle)
                                .SetProperty(x => x.GuestResolvedLegacySata, entity.GuestResolvedLegacySata), ct) != 1)
                            throw new InvalidOperationException("The guest verification receipt could not be saved.");
                    }
                    if (reverifyRejected)
                    {
                        // Only the proven pre-route rejection can retire these
                        // planning-only records. Preserve IDs, payloads, dates
                        // and messages for audit; a new Play must not reuse them.
                        await MigrationDb.Set<MigrationQueueLog>()
                            .Where(log => log.ItemId == existing.Id &&
                                (log.Step == NativeParallelOwnership.AdmissionStep ||
                                 log.Step == NativeParallelOwnership.PlanStep ||
                                 log.Step == GuestPrepPlanStore.AttemptPinStep))
                            .ExecuteUpdateAsync(up => up.SetProperty(log => log.Step,
                                log => "Previous rejected attempt: " + log.Step), ct);
                    }
                    MigrationDb.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                        ItemId = existing.Id, ServerName = entity.Name, Utc = DateTime.UtcNow,
                        Step = reverifyRejected ? GuestCredentialsReverifiedStep : "Queue edit", Level = "Info",
                        Message = reverifyRejected ? "Credentials re-verified; item returned to queue" :
                            verifiedCredentials is not null ? "Updated the unstarted destination configuration; new guest credentials verified." :
                            "Updated the unstarted destination configuration; saved source authentication was preserved."
                    });
                    await MigrationDb.SaveChangesAsync(ct);
                }
                if (allocatedMacs.Length != 0)
                {
                    MigrationDb.Set<MigrationMacReservation>().AddRange(allocatedMacs.Select(mac =>
                        new MigrationMacReservation { ClusterId = entity.ClusterIdAtQueue!.Value, Mac = mac, QueueItemId = entity.Id }));
                    await MigrationDb.SaveChangesAsync(ct);
                }
                if (manualConversion && manualSource is not null &&
                    !await MigrationDb.Set<MigrationQueueLog>().AnyAsync(log => log.ItemId == entity.Id &&
                        log.Step == BareProx.Services.Migration.OntapNative.NativeManualDiskExecutionService.SourceStep, ct))
                {
                    MigrationDb.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                        ItemId = entity.Id, ServerName = entity.Name, Utc = DateTime.UtcNow,
                        Step = BareProx.Services.Migration.OntapNative.NativeManualDiskExecutionService.SourceStep,
                        Level = "Info", Message = "Manual disk method pinned to the independently scanned VMware source and destination.",
                        DataJson = JsonSerializer.Serialize(new BareProx.Services.Migration.OntapNative.NativeManualDiskExecutionService.SourceReceipt(
                            manualSource.Name, entity.VmxPath!, entity.Uuid!, automatedSelectedTarget!.Id))
                    });
                    await MigrationDb.SaveChangesAsync(ct);
                }
                // Display-only source MAC history is stored separately from
                // executable NIC JSON and its existing queue/plan fingerprints.
                var nicHistory = QueueNicSourceMapping.Create(entity, verifiedNicSource);
                if (nicHistory is not null)
                {
                    MigrationDb.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                        ItemId = entity.Id, ServerName = entity.Name, Utc = DateTime.UtcNow,
                        Step = QueueNicSourceMapping.Step, Level = "Info",
                        Message = nicHistory.Available
                            ? "Saved original VMware-to-destination MAC correspondence for queue Details."
                            : "Original MAC correspondence is unavailable for queue Details; no source address was inferred.",
                        DataJson = JsonSerializer.Serialize(nicHistory)
                    });
                    await MigrationDb.SaveChangesAsync(ct);
                }
                if (tagWarning is not null)
                {
                    MigrationDb.Set<MigrationQueueLog>().Add(new MigrationQueueLog {
                        ItemId = entity.Id, ServerName = entity.Name, Utc = DateTime.UtcNow,
                        Step = "Proxmox tags", Level = "Warning", Message = tagWarning
                    });
                    await MigrationDb.SaveChangesAsync(ct);
                    _logger.LogWarning("Migration queue {QueueId}: {TagWarning}", entity.Id, tagWarning);
                }
                int? guestPrepRevision = null;
                if (persistPlan)
                    guestPrepRevision = await BareProx.Services.Migration.Planning.GuestPrepPlanStore.SaveAsync(
                        dedicated!, entity, automatedSelectedTarget!, dto.Automated, actor,
                        verifiedCredentials, savedPlan, ct, dto.GuestPrepOperations);
                await addTx.CommitAsync(ct);
                // QueueAdd only persists the untouched VM. It MUST NOT
                // silently opt it into a running Play session. The operator
                // must press Play again to accept newly queued IDs; Play
                // recalculates only pending/future waves, never frozen ones.
                // The existing QueueControlGate serializes Add and Play.
                _logger.LogInformation("Queued migration {QueueId} saved for destination {DestinationName}.", entity.Id, entity.Name);
                if (admissionActor is null)
                {
                    OperatorAuditTrail.SetTarget(HttpContext, $"Queue {entity.Id} · VMID {entity.VmId}");
                    OperatorAuditTrail.SetOutcome(HttpContext, "Completed");
                }
                return Ok(new { ok = true, id = entity.Id, guestPrepRevision, tagWarning,
                    queueReplanned = false, queuePlan = (object?)null,
                    requiresPlay = existing is null || reverifyRejected });
                }
                finally { MigrationQueueControlGate.Sync.Release(); }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "QueueAdd failed");
                return StatusCode(500, new { ok = false, error = ex.Message });
            }
        }

        /// <summary>
        /// Edit a queued item.
        /// </summary>
        [HttpPut("Queue/{id:int}")]
        [Consumes(MediaTypeNames.Application.Json)]
        [ValidateAntiForgeryToken]
        [Produces(MediaTypeNames.Application.Json)]
        public async Task<IActionResult> QueueEdit(int id, [FromBody] QueueItemDto dto, CancellationToken ct)
        {
            if (dto is null) return BadRequest(new { ok = false, error = "Empty payload" });
            var existing = await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == id, ct);
            if (existing is null) return NotFound(new { ok = false, error = "Queue item not found." });
            bool reverifyRejected = existing.Status == "Failed" &&
                await CanReverifyRejectedCredentialsAsync(MigrationDb, existing.Id, ct);
            if (existing.Status is not ("Queued" or "AutomationPending") && !reverifyRejected)
                return Conflict(new { ok = false, error = "Only an unstarted migration or an unowned guest credential rejection can be edited." });
            if (reverifyRejected && string.IsNullOrWhiteSpace(dto.GuestVerificationToken))
                return BadRequest(new { ok = false, error = "Verify guest credentials again before saving this failed migration." });
            // Stored guest credentials are bound to this VMware source, never
            // to a mutable Proxmox destination name/VMID/hardware plan.
            if (dto.Automated != (existing.Status == "AutomationPending" || reverifyRejected) ||
                dto.VmxPath?.Trim() != existing.VmxPath ||
                NativeVmwarePowerGuard.NormalizeBiosUuid(dto.Uuid) != NativeVmwarePowerGuard.NormalizeBiosUuid(existing.Uuid) ||
                ((dto.OsType == "l26") != (existing.OsType == "l26")))
                return BadRequest(new { ok = false, error = "The source VM and guest OS family cannot be changed while reusing its saved authentication." });
            if (!dto.Automated && dto.GuestVerificationToken is not null)
                return BadRequest(new { ok = false, error = "Guest credentials can only be changed for an automatic migration." });
            if (dto.Automated && dto.GuestVerificationToken is null &&
                (string.IsNullOrWhiteSpace(existing.GuestUsername) ||
                 string.IsNullOrWhiteSpace(existing.EncryptedGuestPassword)))
                return Conflict(new { ok = false, error = "This automated job has no saved verified guest authentication. Verify and queue the source again." });
            dto.TemplateId = existing.TemplateIdAtQueue;
            dto.TemplateVersion = existing.TemplateVersionAtQueue;
            return await SaveQueuedItemAsync(dto, existing, ct);
        }

        // Persistent ONTAP cutover snapshot cleanup ledger (read-only).
        [HttpGet("SnapshotCleanup")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        [Produces(MediaTypeNames.Application.Json)]
        public async Task<IActionResult> SnapshotCleanup(CancellationToken ct)
        {
            const string pending = BareProx.Services.Migration.OntapNative.NativeOntapSnapshotCleanupWorker.PendingStep;
            const string deleted = BareProx.Services.Migration.OntapNative.NativeOntapSnapshotCleanupWorker.DeletedStep;
            const string intent = BareProx.Services.Migration.OntapNative.NativeOntapSnapshotCleanupWorker.DeleteIntentStep;
            const string check = BareProx.Services.Migration.OntapNative.NativeOntapSnapshotCleanupWorker.CheckStep;
            const string blocked = BareProx.Services.Migration.OntapNative.NativeOntapSnapshotCleanupWorker.BlockedStep;
            // Resolve and deduplicate in SQL before bounding the response. A
            // large completed history must not hide old pending snapshots.
            var records = await MigrationDb.Set<MigrationQueueLog>().AsNoTracking()
                .Where(x => x.Step == pending && x.DataJson != null &&
                    !MigrationDb.Set<MigrationQueueLog>().Any(done => done.ItemId == x.ItemId &&
                        done.Step == deleted && done.DataJson == x.DataJson) &&
                    !MigrationDb.Set<MigrationQueueLog>().Any(earlier => earlier.ItemId == x.ItemId &&
                        earlier.Step == pending && earlier.DataJson == x.DataJson && earlier.Id < x.Id))
                .OrderBy(x => x.Id).Take(200)
                .Select(x => new {
                    x.ItemId, x.ServerName, x.Utc, x.DataJson,
                    HasDeleteIntent = MigrationDb.Set<MigrationQueueLog>().Any(log => log.ItemId == x.ItemId &&
                        log.DataJson == x.DataJson && (log.Step == intent || log.Step == blocked)),
                    HasBlockedReceipt = MigrationDb.Set<MigrationQueueLog>().Any(log => log.ItemId == x.ItemId &&
                        log.DataJson == x.DataJson && log.Step == blocked),
                    Reason = MigrationDb.Set<MigrationQueueLog>().Where(log => log.ItemId == x.ItemId &&
                        log.DataJson == x.DataJson && (log.Step == check || log.Step == blocked))
                        .OrderByDescending(log => log.Id).Select(log => log.Message).FirstOrDefault(),
                    LastUpdatedUtc = MigrationDb.Set<MigrationQueueLog>().Where(log => log.ItemId == x.ItemId &&
                        log.DataJson == x.DataJson && (log.Step == check || log.Step == blocked || log.Step == intent))
                        .OrderByDescending(log => log.Id).Select(log => (DateTime?)log.Utc).FirstOrDefault()
                })
                .ToListAsync(ct);
            var result = new List<object>();
            foreach (var record in records)
            {
                if (string.IsNullOrWhiteSpace(record.DataJson)) continue;
                BareProx.Services.Migration.OntapNative.NativeOntapCutoverSnapshotService.SnapshotReceipt? receipt;
                try
                {
                    receipt = System.Text.Json.JsonSerializer.Deserialize<
                        BareProx.Services.Migration.OntapNative.NativeOntapCutoverSnapshotService.SnapshotReceipt>(
                            record.DataJson);
                }
                catch (System.Text.Json.JsonException) { continue; }
                if (receipt is null || receipt.VolumeUuid == Guid.Empty || receipt.SnapshotUuid == Guid.Empty) continue;
                result.Add(new {
                    queueId = record.ItemId, serverName = record.ServerName,
                    snapshot = receipt.Name, volumeUuid = receipt.VolumeUuid,
                    snapshotUuid = receipt.SnapshotUuid,
                    pendingSinceUtc = record.Utc,
                    lastUpdatedUtc = record.LastUpdatedUtc,
                    status = record.HasBlockedReceipt ? "Cleanup blocked" :
                        record.HasDeleteIntent ? "Cleanup awaiting confirmation" : "Cleanup pending",
                    reason = record.HasBlockedReceipt
                        ? "Previous deletion intent has no confirmed absence. Manual reconciliation required if the snapshot remains."
                        : record.HasDeleteIntent
                            ? "Deletion intent recorded; awaiting confirmed ONTAP absence. DELETE will not be repeated automatically."
                            : record.Reason ?? "Awaiting the background scan and an available migration lease."
                });
            }
            return Ok(result);
        }

        /// <summary>
        /// Cancel one untouched pending migration. This is NOT a remote
        /// VM shutdown or the interruption of a running ONTAP clone. A
        /// locked migration batch and any durable source, execution or
        /// recovery intent prohibit cancellation until inspected.
        /// </summary>
        [HttpPost("Queue/{id:int}/CancelPending")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CancelPending(int id, CancellationToken ct)
        {
            if (id <= 0)
                return BadRequest(new { ok = false, error = "A valid migration ID is required." });

            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                await using var tx = await MigrationDb.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, ct);
                var item = await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == id, ct);
                if (item is null)
                    return NotFound(new { ok = false, error = "Migration job not found." });
                if (item.Status is not ("Queued" or "AutomationPending"))
                    return Conflict(new { ok = false, error =
                        "Only a migration that has not started can be canceled this way. Use Request stop or Recovery for an active/interrupted job." });

                var lease = await MigrationDb.Set<MigrationRunLease>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == 1, ct);
                // Cancel one untouched future native VM even while another
                // VM in its native batch owns the singleton OS lease. The
                // current VM MUST remain unclaimed and without immutable
                // route/cutover intents; the dispatcher skips this exact
                // Canceled row before issuing any GuestPrep or clone. Never
                // extend this exception to manual/legacy active queues.
                var matchingOtherNativeOsOwner = lease is not null &&
                    lease.Mode is ("NativeWindows" or "NativeLinux") &&
                    await MigrationDb.Set<MigrationNativeExecutionLease>().AsNoTracking()
                        .AnyAsync(ex => ex.QueueItemId != id &&
                            ex.RunLeaseToken == lease.Token &&
                            ex.WorkerOwner == lease.Owner &&
                            ex.Mode == lease.Mode, ct);
                var cancelFutureNative = item.Status == "AutomationPending" &&
                    item.NativeQcow2SelectedAtQueue &&
                    lease is not null &&
                    (lease.Mode == "NativeBatch" || matchingOtherNativeOsOwner);
                // A manual Queued item has not acquired its importer yet.
                // It may coexist with this NativeBatch while awaiting the
                // next wave or the later standalone manual dispatcher.
                // If previously admitted to a native manual-VMDK wave,
                // require its ONE admission receipt to match this exact
                // batch, and require NO external snapshot/import intent.
                var batchTag = lease is null ? "" :
                    MigrationDistributedStopWatcher.LeaseTag(lease.Token);
                var manualAdmissions = await MigrationDb.Set<MigrationQueueLog>()
                    .AsNoTracking()
                    .Where(log => log.ItemId == id &&
                        log.Step == NativeMixedManualVmdkWorker.AdmissionStep)
                    .Select(log => log.DataJson).ToListAsync(ct);
                var priorNativeAdmission = await MigrationDb.Set<MigrationQueueLog>()
                    .AsNoTracking().AnyAsync(log => log.ItemId == id &&
                        log.Step == NativeParallelOwnership.AdmissionStep, ct);
                var manualMutatingIntent = await MigrationDb.Set<MigrationQueueLog>()
                    .AsNoTracking().AnyAsync(log => log.ItemId == id &&
                        (log.Step == "NativeMixedManualSafetySnapshotIntent" ||
                         log.Step == NativeMixedManualVmdkWorker.DoneStep ||
                         log.Step == NativeMixedManualVmdkWorker.FailedStep ||
                         log.Step == NativeMixedManualVmdkWorker.RecoveryStep), ct);
                var cancelFutureManual = item.Status == "Queued" &&
                    !item.NativeQcow2SelectedAtQueue &&
                    lease?.Mode == "NativeBatch" &&
                    !priorNativeAdmission && !manualMutatingIntent &&
                    (manualAdmissions.Count == 0 ||
                     manualAdmissions.Count == 1 &&
                     manualAdmissions[0]?.StartsWith(batchTag + "|", StringComparison.Ordinal) == true);
                var anyLocalWorker = _runner.IsRunning ||
                    MigrationAutomationQueueStageController.IsRunning ||
                    MigrationAutomationQueueStageController.IsNativeDispatchScheduled ||
                    MigrationQueueControlGate.NativeRunning;
                if (anyLocalWorker && !cancelFutureNative && !cancelFutureManual)
                    return Conflict(new { ok = false, error =
                        "Another migration or dispatcher is active. This job cannot be proven untouched in the current batch." });
                if (lease is not null && !cancelFutureNative && !cancelFutureManual)
                    return Conflict(new { ok = false, error =
                        "A migration database lease is held; this queued item has an admission or recovery intent that prevents safe cancellation." });

                // The lease identity, status, source claim, OS execution
                // owner and recovery receipts are rechecked atomically in
                // the same SQLite transaction as the status change. Never
                // rely on a UI button or merely a previously read status.
                var retainedAttemptIds =
                    MigrationRecoveryEvidence.QueueIdsRequiringRetention(MigrationDb);
                var activeLeaseToken = lease?.Token ?? Guid.Empty;
                var activeLeaseOwner = lease?.Owner;
                var activeLeaseMode = lease?.Mode;
                var canceled = await MigrationDb.Set<MigrationQueueItem>()
                    .Where(x => x.Id == id && x.Status == item.Status &&
                        (!MigrationDb.Set<MigrationRunLease>().Any() ||
                            ((cancelFutureNative || cancelFutureManual) &&
                             MigrationDb.Set<MigrationRunLease>().Any(run =>
                                 run.Id == 1 && run.Token == activeLeaseToken &&
                                 run.Mode == activeLeaseMode &&
                                 run.Owner == activeLeaseOwner))) &&
                        !MigrationDb.Set<MigrationNativeAttemptLease>().Any(c => c.QueueItemId == id) &&
                        !MigrationDb.Set<MigrationNativeExecutionLease>().Any(c => c.QueueItemId == id) &&
                        !MigrationDb.Set<MigrationNativeCutoverLease>().Any(c => c.QueueItemId == id) &&
                        !MigrationDb.Set<MigrationQueueLog>().Any(log =>
                            log.ItemId == id && (log.Step == "NativeMixedManualSafetySnapshotIntent" ||
                                log.Step == NativeMixedManualVmdkWorker.DoneStep ||
                                log.Step == NativeMixedManualVmdkWorker.FailedStep ||
                                log.Step == NativeMixedManualVmdkWorker.RecoveryStep)) &&
                        !retainedAttemptIds.Contains(id))
                    .ExecuteUpdateAsync(x => x.SetProperty(job => job.Status, "Canceled"), ct);
                if (canceled != 1)
                    return Conflict(new { ok = false, error =
                        "Job ownership or recovery state changed. Cancellation was refused and all recovery data was preserved." });
                MigrationDb.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                {
                    ItemId = id, ServerName = item.Name, Utc = DateTime.UtcNow,
                    Step = "OperatorPendingCancel", Level = "Info",
                    // Admit/skip evidence for an existing-VMDK manual member
                    // is bound to the SAME active NativeBatch token.
                    DataJson = cancelFutureManual ? batchTag : null,
                    Message = cancelFutureNative
                        ? "Operator canceled one untouched future native VM. Other VMs and their leases were not stopped. No VMware, ONTAP or Proxmox operation began for this queue item."
                        : cancelFutureManual
                            ? "Operator canceled one untouched manual VM during the active native batch. A previously admitted manual worker, if any, must acknowledge this exact batch cancellation before the owner is released. No VMware, ONTAP or Proxmox operation began for this queue item."
                            : "Operator canceled an untouched pending queue item. No VMware, ONTAP or Proxmox operation was started or undone."
                });
                await MigrationDb.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return Ok(new { ok = true, id, status = "Canceled",
                    message = "Pending job canceled. No infrastructure was changed; history remains available." });
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        /// <summary>
        /// Remove every visible queue item, atomically, after proving the
        /// entire queue is idle and eligible for ordinary removal.
        /// Archived successes and all migration logs are kept for reports.
        /// Existing ownership and recovery checks apply to the entire queue.
        /// </summary>
        [HttpPost("Queue/Clear")]
        [ValidateAntiForgeryToken]
        [Produces(MediaTypeNames.Application.Json)]
        public async Task<IActionResult> QueueClear(CancellationToken ct)
        {
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                if (_runner.IsRunning ||
                    MigrationAutomationQueueStageController.IsRunning ||
                    MigrationAutomationQueueStageController.IsNativeDispatchScheduled ||
                    MigrationQueueControlGate.NativeRunning)
                    return Conflict(new { ok = false,
                        error = "The queue is active; stop and verify all migrations before clearing." });

                await using var tx = await MigrationDb.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, ct);
                if (await MigrationDb.Set<MigrationRunLease>().AsNoTracking()
                        .AnyAsync(ct) ||
                    await MigrationDb.Set<MigrationNativeAttemptLease>().AsNoTracking()
                        .AnyAsync(ct) ||
                    await MigrationDb.Set<MigrationNativeExecutionLease>().AsNoTracking()
                        .AnyAsync(ct) ||
                    await MigrationRecoveryEvidence
                        .HasRetainedCutoverSlotsAsync(MigrationDb, ct))
                    return Conflict(new { ok = false,
                        error = "A migration, native VM or cutover slot retains database ownership. Inspect Recovery before clearing." });

                // Archived successes are deliberately hidden from the
                // active queue and must remain for migration reports.
                var rows = await MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                    .Where(x => x.Status != "Archived")
                    .OrderBy(x => x.Id)
                    .Select(x => new { x.Id, x.Name, x.Status })
                    .ToListAsync(ct);
                if (rows.Count == 0)
                {
                    await MigrationGuestPrepQueueCleanup.DeleteOrphansAfterQueueRemovalAsync(MigrationDb, Array.Empty<int>(), ct);
                    await tx.CommitAsync(ct);
                    return Ok(new { ok = true, removed = 0,
                        message = "The active migration queue is already empty. Unreferenced Guest Prep records were cleaned; logs and archived history were preserved." });
                }

                var blocked = rows.Where(x =>
                {
                    var state = (x.Status ?? "").Trim().ToLowerInvariant();
                    return state is not ("queued" or "automationpending" or
                        "done" or "completed" or "canceled" or
                        "cancelled" or "automationcanceled" or
                        "automationcancelled") &&
                        !state.EndsWith("failed", StringComparison.Ordinal);
                }).Select(x => x.Id).Take(20).ToArray();
                if (blocked.Length != 0)
                    return Conflict(new { ok = false,
                        error = "Some queue items have started or have unknown states. No items were removed.",
                        queueIds = blocked });

                var ids = rows.Select(x => x.Id).ToArray();
                var retention = MigrationRecoveryEvidence
                    .QueueIdsRequiringRetention(MigrationDb);
                var unreconciled = await MigrationDb.Set<MigrationQueueItem>()
                    .AsNoTracking().Where(x => ids.Contains(x.Id) &&
                        x.Status != "Done" && x.Status != "Completed" &&
                        retention.Contains(x.Id))
                    .OrderBy(x => x.Id).Select(x => x.Id)
                    .Take(20).ToArrayAsync(ct);
                if (unreconciled.Length != 0)
                    return Conflict(new { ok = false,
                        error = "A queued, failed or canceled VM retains cutover/clone/ONTAP recovery evidence. Clear refused for all items.",
                        queueIds = unreconciled });

                var pendingCleanup = await MigrationDb.Set<MigrationQueueLog>()
                    .AsNoTracking()
                    .Where(p => ids.Contains(p.ItemId) &&
                        p.Step == NativeOntapSnapshotCleanupWorker.PendingStep &&
                        p.DataJson != null &&
                        !MigrationDb.Set<MigrationQueueLog>().Any(d =>
                            d.ItemId == p.ItemId &&
                            d.Step == NativeOntapSnapshotCleanupWorker.DeletedStep &&
                            d.DataJson == p.DataJson))
                    .Select(p => p.ItemId)
                    .Distinct().OrderBy(id => id).Take(20).ToArrayAsync(ct);
                if (pendingCleanup.Length != 0)
                    return Conflict(new { ok = false,
                        error = "ONTAP cutover snapshot cleanup is still pending. Clear refused for all items.",
                        queueIds = pendingCleanup });

                foreach (var item in rows)
                    MigrationDb.Set<MigrationQueueLog>().Add(new MigrationQueueLog
                    {
                        ItemId = item.Id, ServerName = item.Name,
                        Utc = DateTime.UtcNow,
                        Step = "Queue removal", Level = "Info",
                        Message = "Operator cleared this safe queue entry. Migration logs, archived report history and external infrastructure were preserved."
                    });
                await MigrationDb.SaveChangesAsync(ct);

                // Repeat all owner, receipt and eligible-status checks
                // in the final DELETE rather than assuming preflight
                // reads or browser button state remained true.
                var removed = await MigrationDb.Set<MigrationQueueItem>()
                    .Where(x => ids.Contains(x.Id) &&
                        (x.Status == "Queued" ||
                         x.Status == "AutomationPending" ||
                         x.Status == "Done" || x.Status == "Completed" ||
                         x.Status == "Canceled" || x.Status == "Cancelled" ||
                         x.Status == "AutomationCanceled" ||
                         x.Status == "AutomationCancelled" ||
                         x.Status.EndsWith("Failed")) &&
                        (x.Status == "Done" || x.Status == "Completed" ||
                         !retention.Contains(x.Id)) &&
                        !MigrationDb.Set<MigrationRunLease>().Any() &&
                        !MigrationDb.Set<MigrationNativeAttemptLease>().Any() &&
                        !MigrationDb.Set<MigrationNativeExecutionLease>().Any() &&
                        !MigrationDb.Set<MigrationQueueLog>().Any(p =>
                            p.ItemId == x.Id &&
                            p.Step == NativeOntapSnapshotCleanupWorker.PendingStep &&
                            p.DataJson != null &&
                            !MigrationDb.Set<MigrationQueueLog>().Any(d =>
                                d.ItemId == p.ItemId &&
                                d.Step == NativeOntapSnapshotCleanupWorker.DeletedStep &&
                                d.DataJson == p.DataJson)))
                    .ExecuteDeleteAsync(ct);
                if (removed != rows.Count)
                    return Conflict(new { ok = false,
                        error = "The queue or its recovery ownership changed. Clear was rolled back; reload the queue." });

                await MigrationGuestPrepQueueCleanup.DeleteOrphansAfterQueueRemovalAsync(MigrationDb, ids, ct);
                await tx.CommitAsync(ct);
                _logger.LogInformation("QueueClear removed {Count} idle queue entries and unreferenced Guest Prep records; archived results and logs retained.", removed);
                return Ok(new { ok = true, removed,
                    message = "Removed " + removed + " safe queue entries. Migration logs and archived report history were preserved." });
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        [HttpGet("Queue/{id:int}/RemoveOptions")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> QueueRemoveOptions(int id,
            [FromServices] NativeOntapRestClientFactory ontapFactory,
            [FromServices] IAuthorizationService authorization, CancellationToken ct)
        {
            try
            {
                return await ReadQueueRemoveOptionsAsync(id, ontapFactory, authorization, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return StatusCode(499);
            }
        }

        private async Task<IActionResult> ReadQueueRemoveOptionsAsync(int id,
            NativeOntapRestClientFactory ontapFactory, IAuthorizationService authorization, CancellationToken ct)
        {
            if (!(await authorization.AuthorizeAsync(User, resource: null,
                policyName: BareProx.Services.Security.BareProxPermissions.MigrationRecover)).Succeeded ||
                MigrationDb is not MigrationDbContext db)
                return Ok(new { snapshot = (object?)null });

            var item = await db.Set<MigrationQueueItem>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (item is null) return NotFound(new { ok = false, error = "Queue item not found." });
            var snapshot = await MigrationSafetySnapshotRemoval.ReadAsync(db, item, ct);
            if (snapshot is null) return Ok(new { snapshot = (object?)null });

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                using var ontap = await MigrationSafetySnapshotRemoval.OpenVerifiedClusterAsync(
                    _db, ontapFactory, snapshot, timeout.Token);
                if (await MigrationSourceManifestService.FindSnapshotAsync(
                    ontap, snapshot.VolumeUuid, snapshot.Name, timeout.Token) != snapshot.SnapshotUuid)
                    return Ok(new { snapshot = (object?)null });
            }
            catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning("Queue {QueueId} safety snapshot check unavailable ({ErrorType}).",
                    id, error.GetType().Name);
                return Ok(new { snapshot = (object?)null, unavailable = true });
            }

            var status = (item.Status ?? "").Trim().ToLowerInvariant();
            var logs = db.Set<MigrationQueueLog>().AsNoTracking().Where(x => x.ItemId == id);
            var finished = await logs.Where(x => x.Step == "Finished" ||
                x.Step == NativeMixedManualVmdkWorker.DoneStep ||
                (x.Step == "Item" && x.Message.StartsWith("Processing done (run ")))
                .OrderByDescending(x => x.Id)
                .Select(x => new { x.Id, x.Level }).FirstOrDefaultAsync(ct);
            bool cleanCompletion = (status is "done" or "completed") && finished is { Level: "Info" } &&
                !await logs.AnyAsync(x =>
                    ((x.Id <= finished.Id || x.Step == "Windows first boot") &&
                    (x.Level == "Warning" || x.Level == "Error")), ct);
            return Ok(new { snapshot = new { uuid = snapshot.SnapshotUuid, name = snapshot.Name },
                deleteByDefault = cleanCompletion });
        }

        /// <summary>Remove an eligible queued item.</summary>
        [HttpDelete("Queue/{id:int}")]
        [ValidateAntiForgeryToken]
        [Produces(MediaTypeNames.Application.Json)]
        public async Task<IActionResult> QueueRemove(int id,
            [FromServices] NativeOntapRestClientFactory ontapFactory,
            [FromServices] IAuthorizationService authorization,
            [FromQuery] bool legacyManualReviewed, [FromQuery] Guid? deleteSafetySnapshotUuid, CancellationToken ct)
        {
            if (!ModelState.IsValid || deleteSafetySnapshotUuid == Guid.Empty)
                return BadRequest(new { ok = false, error = "Invalid safety snapshot choice." });
            if (deleteSafetySnapshotUuid.HasValue && !(await authorization.AuthorizeAsync(User, resource: null,
                policyName: BareProx.Services.Security.BareProxPermissions.MigrationRecover)).Succeeded)
                return Forbid();
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                // Only a fully attested, stopped STAGING-ONLY Revert can have
                // its held lease released for explicit queue removal. Any
                // original-file Preserve/Publish intent or uncertain ONTAP
                // job leaves the recovery lease and the queue row untouched.
                if (MigrationDb is MigrationDbContext migrationDb)
                {
                    try
                    {
                        await MigrationRevertExecution.ReconcileStageOnlyForRemovalAsync(
                            migrationDb, _db, _runner, id, ontapFactory, ct);
                    }
                    catch (MigrationRevertPriorAttempt.CloneJobRunningException waiting)
                    {
                        await MigrationSafetySnapshotRemoval.ScheduleAfterRevertCloneAsync(
                            migrationDb, id, waiting.Attempt, deleteSafetySnapshotUuid, ct);
                        return Ok(new { ok = true, removed = 0, scheduled = true, message = "Remove scheduled." });
                    }
                }
                var result = await MigrationQueueRemovalService.RemoveAsync(
                    MigrationDb, _runner, id, ct, legacyManualReviewed, deleteSafetySnapshotUuid);
                if (!result.Found) return NotFound(new { ok = false, error = result.Message });
                if (result.Scheduled)
                    return Ok(new { ok = true, removed = 0, scheduled = true, message = result.Message });
                if (!result.Removed) return Conflict(new { ok = false, error = result.Message,
                    requiresLegacyManualReview = result.RequiresLegacyManualReview });
                return Ok(new { ok = true, removed = 1, message = result.Message });
            }
            catch (InvalidOperationException error)
            {
                return Conflict(new { ok = false, error = error.Message });
            }
            catch (Exception error) when (error is InvalidDataException or
                System.Text.Json.JsonException or HttpRequestException or System.Net.Sockets.SocketException)
            {
                _logger.LogWarning(error, "QueueRemove recovery preflight blocked Id={Id}", id);
                return Conflict(new { ok = false,
                    error = "Remove is blocked until the previous Revert's ONTAP jobs and original-file journal are independently verified. Check Recovery logs; no queue data was deleted." });
            }
            catch (Exception error)
            {
                _logger.LogError(error, "QueueRemove failed Id={Id}", id);
                return StatusCode(500, new { ok = false, error = error.Message });
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        /// <summary>
        /// Per-item logs (for the "Logs" modal). Newest first if <paramref name="newestFirst"/> is true.
        /// </summary>
        [HttpGet("QueueLogs")]
        [Produces(MediaTypeNames.Application.Json)]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> QueueLogs(long id, int take = 200, bool newestFirst = false,
            CancellationToken ct = default, bool includeWait = false)
        {
            take = Math.Clamp(take, 1, 1000);

            var query = MigrationDb.Set<MigrationQueueLog>()
                .AsNoTracking()
                // Older versions persisted transient wave and readback progress.
                .Where(x => x.ItemId == id && x.Step != "NativeWavePreparationWaiting" &&
                    (x.Level != "Info" || (x.Step != "Disk verification" && x.Step != "NativeSharedWaveBarrierWaiting")));

            // Always select the most recent bounded window, not the first
            // historical rows. A long-running migration must still display
            // its latest progress and failure evidence after 200+ receipts.
            // Id makes equal-UTC ordering deterministic across refreshes.
            var logs = await query
                .OrderByDescending(x => x.Utc)
                .ThenByDescending(x => x.Id)
                .Take(take)
                .Select(x => new
                {
                    utc = x.Utc.ToString("u"),
                    level = x.Level,   // "Info" | "Warning" | "Error"
                    step = x.Step,
                    message = x.Message
                })
                .ToListAsync(ct);

            // Preserve the existing oldest-first response contract for the
            // log modal, but within the newest bounded window.
            if (!newestFirst)
                logs.Reverse();

            return includeWait
                ? Ok(new { logs, wait = NativeParallelQueueRunner.ReadSharedWaveBarrierWait(id) ??
                    MigrationWaitProgress.Current(id) })
                : Ok(logs);
        }

        /// <summary>Suggest VMIDs from the latest destination and queue inventory.</summary>
        [HttpGet("NextVmId")]
        [Produces(MediaTypeNames.Application.Json)]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> NextVmId(int? selectionId = null, CancellationToken ct = default,
            int count = 1)
        {
            if (count is < 1 or > 100)
                return BadRequest(new { ok = false, error = "Request between 1 and 100 VMIDs." });
            try
            {
                var chosenSelectionId = selectionId ?? 0;
                var selections = await MigrationDb.Set<MigrationSelection>().AsNoTracking()
                    .Where(x => chosenSelectionId == 0 || x.Id == chosenSelectionId)
                    .OrderBy(x => x.Id).Take(2).ToListAsync(ct);
                if (selections.Count != 1)
                    return BadRequest(new { ok = false, error = "Select one configured migration target before requesting a VMID." });
                var sel = selections[0];
                var host = await _db.ProxmoxHosts.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.Id == sel.ProxmoxHostId && x.ClusterId == sel.ClusterId, ct);
                var node = !string.IsNullOrWhiteSpace(host?.Hostname) ? host.Hostname : host?.HostAddress;
                if (string.IsNullOrWhiteSpace(node))
                    return BadRequest(new { ok = false, error = "The selected Proxmox cluster/host is unavailable." });
                var storage = sel.StorageIdentifier;
                if (string.IsNullOrWhiteSpace(storage))
                    return BadRequest(new { ok = false, error =
                        "The destination datastore is not configured; no VMID can be verified." });

                // Use the SAME ownership query as QueueAdd, including hidden
                // failed/canceled rows with retained recovery evidence. Also
                // exclude orphaned durable target reservations without a row.
                var reserved = MigrationRecoveryEvidence.QueueRowsHoldingSourceOrTarget(MigrationDb)
                    .Where(x => x.VmId.HasValue).Select(x => x.VmId!.Value)
                    .Union(MigrationDb.Set<MigrationNativeAttemptLease>().AsNoTracking().Select(x => x.TargetVmId));
                if (MigrationDb is MigrationDbContext)
                    reserved = reserved.Union(MigrationDb.Set<MigrationNativeCutoverLease>().AsNoTracking().Select(x => x.TargetVmId));
                var migratedVmids = MigrationDb.Set<MigrationQueueItem>().AsNoTracking()
                    .Where(x => x.VmId.HasValue &&
                        (x.Status == "Done" || x.Status == "Completed" || x.Status == "Archived") &&
                        (x.ClusterIdAtQueue == sel.ClusterId || (x.ClusterIdAtQueue == null &&
                            (x.MigrationSelectionIdAtQueue == sel.Id || x.MigrationSelectionIdAtQueue == null))))
                    .Select(x => x.VmId!.Value);
                var used = (await reserved.Union(migratedVmids).ToArrayAsync(ct)).ToHashSet();
                used.UnionWith(await _qdb.InventoryVms.AsNoTracking()
                    .Where(x => x.ClusterId == sel.ClusterId).Select(x => x.VmId).ToArrayAsync(ct));

                var destination = await _datastoreInventory.ReadDestinationAsync(
                    sel.ClusterId, sel.ProxmoxHostId, storage, ct);
                if (destination is null)
                {
                    _datastoreInventory.RequestRefresh();
                    return StatusCode(503, new { ok = false, refreshPending = true, error =
                        "Proxmox destination inventory is waiting for a refresh." +
                        await _datastoreInventory.DescribeDestinationRefreshFailureAsync(sel.ClusterId, sel.ProxmoxHostId, storage, ct) });
                }
                used.UnionWith(destination.OccupiedVmids);

                var preference = await MigrationDb.Set<MigrationVmIdPreference>()
                    .AsNoTracking()
                    .Where(x => x.ClusterId == sel.ClusterId)
                    .Select(x => (int?)x.StartingVmId)
                    .SingleOrDefaultAsync(ct);
                var startingVmid = preference ?? 300;
                if (startingVmid is < 100 or > 999999999)
                    return Conflict(new { ok = false, error = "Configured Starting VMID is outside the Proxmox VMID range." });

                var policy = destination.VmidPolicy!;
                var verified = new List<int>(count);
                for (int candidate = policy.NextSuggested(startingVmid);
                    candidate < policy.Upper && verified.Count < count;
                    candidate = policy.NextSuggested(candidate + 1))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!used.Contains(candidate)) verified.Add(candidate);
                }

                // Suggestions hold no reservation. Skip any ID that another
                // request claimed while calculating suggestions.
                var newlyReserved = verified.Count == 0 ? Array.Empty<int>() :
                    await reserved.Where(vmid => verified.Contains(vmid)).ToArrayAsync(ct);
                var freeVmids = verified.Except(newlyReserved).ToArray();
                if (freeVmids.Length == 0)
                    return Conflict(new { ok = false, error = policy.Supported
                        ? "No available VMID was verified in the Proxmox guest ID range. Check Starting VMID and the datacenter Next Free Guest ID settings."
                        : "No available VMID was verified. Choose another VMID or refresh the lookup." });
                return Ok(new { vmId = freeVmids[0], vmIds = freeVmids, source = "inventory+queue+recovery",
                    proxmoxVerified = true, queueVerified = true, storageVerified = true, selectionId = sel.Id });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The browser cancels stale lookups when switching VMs or editing a VMID.
                // Keep HA and availability checks cancelable; do not escalate an
                // abandoned suggestion to the developer exception page.
                return new EmptyResult();
            }
            catch (Exception error)
            {
                _logger.LogWarning(error, "Migration VMID suggestion could not be verified.");
                return StatusCode(503, new { ok = false, error = "Unable to verify a free VMID against Proxmox, migration ownership and the selected storage directory. No VMID was suggested." });
            }
        }

    }
}

