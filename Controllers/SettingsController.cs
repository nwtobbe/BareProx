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
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using System.Security.Claims;
using BareProx.Models;
using BareProx.Services;
using BareProx.Services.Background;
using BareProx.Services.Features;
using BareProx.Services.Migration;
using BareProx.Services.Netapp;
using BareProx.Services.Notifications;
using BareProx.Services.Proxmox;
using BareProx.Services.Proxmox.Authentication;
using BareProx.Services.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using Renci.SshNet;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TimeZoneConverter;
using IOPath = System.IO.Path;
using IODirectory = System.IO.Directory;

namespace BareProx.Controllers
{
    [Authorize]
    public class SettingsController : Controller
    {
        private const string FF_Experimental = "ExperimentalExtra";

        private const string AppearanceClaimType = "BareProx.Appearance.Theme";
        private readonly UserManager<IdentityUser> _appearanceUsers;
        private readonly IMemoryCache _layoutCache;
        private readonly IFeatureService _features;
        private readonly ApplicationDbContext _context;
        private readonly ProxmoxService _proxmoxService;
        private readonly IEncryptionService _encryptionService;
        private readonly string _configFile;
        private readonly CertificateService _certService;
        private readonly IHostApplicationLifetime _appLifetime;
        private readonly INetappVolumeService _netappVolumeService;
        private readonly IProxmoxAuthenticator _proxmoxAuthenticator;
        private readonly INetappAuthService _netappAuthService;
        private readonly IEmailSender _email;
        private readonly IDataProtector _protector;
        private readonly IOptionsMonitor<CertificateOptions> _certOptions;
        private readonly IConfiguration _configuration;
        private readonly IProxmoxClusterDiscoveryService _clusterDiscovery;
        private readonly ICollectionService _collector;
        private readonly IQueryDbFactory _qdb;
        private readonly ILogger<SettingsController> _logger;

        // Live Proxmox discovery states (for wizard log polling)
        private static readonly ConcurrentDictionary<Guid, ProxmoxDiscoveryState> _proxmoxDiscoveryStates
            = new();

        #region Nested types (discovery DTOs)

        private class ProxmoxDiscoveryState
        {
            public List<string> Logs { get; } = new();
            public bool Completed { get; set; }
            public bool Success { get; set; }
            public string? Error { get; set; }
            public ProxmoxDiscoveryResult? Result { get; set; }
        }

        private record ProxmoxDiscoveryNode(
            string NodeName,
            string Ip,
            string? ReverseName,
            bool SshOk
        );

        private record ProxmoxDiscoveryResult(
            string ClusterName,
            List<ProxmoxDiscoveryNode> Nodes
        );

        public record StartProxmoxDiscoveryRequest(
            string SeedHost,
            string Username,
            string Password
        );

        public record CreateClusterFromDiscoveryRequest(
            string ClusterName,
            string Username,
            string Password,
            List<DiscoveryNodeDto> Nodes,
            string? SshMode = null,
            string? SshPrivateKey = null,
            string? SshPassphrase = null,
            string? SshSourceAddress = null
        );

        public record DiscoveryNodeDto(
            string NodeName,
            string Ip,
            string HostAddress
        );

        #endregion

        public SettingsController(
            ApplicationDbContext context,
            UserManager<IdentityUser> appearanceUsers,
            IMemoryCache layoutCache,
            IFeatureService features,
            ProxmoxService proxmoxService,
            IEncryptionService encryptionService,
            CertificateService certService,
            IHostApplicationLifetime appLifetime,
            INetappVolumeService netappVolumeService,
            IProxmoxAuthenticator proxmoxAuthenticator,
            INetappAuthService netappAuthService,
            IEmailSender email,
            IDataProtectionProvider dataProtectionProvider,
            IOptionsMonitor<CertificateOptions> certOptions,
            IConfiguration configuration,
            IProxmoxClusterDiscoveryService clusterDiscovery,
            ICollectionService collector,
            IQueryDbFactory qdb,
            ILogger<SettingsController> logger
        )
        {
            _context = context;
            _appearanceUsers = appearanceUsers;
            _layoutCache = layoutCache;
            _features = features;
            _proxmoxService = proxmoxService;
            _encryptionService = encryptionService;
            _configFile = IOPath.Combine("/config", "appsettings.json");
            _certService = certService;
            _appLifetime = appLifetime;
            _netappVolumeService = netappVolumeService;
            _proxmoxAuthenticator = proxmoxAuthenticator;
            _netappAuthService = netappAuthService;
            _email = email;
            _protector = dataProtectionProvider.CreateProtector("BareProx.EmailSettings.Password.v1");
            _clusterDiscovery = clusterDiscovery;
            _certOptions = certOptions;
            _configuration = configuration;
            _collector = collector;
            _qdb = qdb;
            _logger = logger;
        }

        // User-specific appearance stored using ASP.NET Identity's existing claims table.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SaveAppearance([FromForm] string? theme, CancellationToken ct)
        {
            if (theme is not ("dark" or "light" or "system"))
                return BadRequest(new { ok = false, code = "invalid-theme", message = "Choose Dark, Follow system or Light." });

            var user = await _appearanceUsers.GetUserAsync(User);
            if (user == null)
                return Unauthorized(new { ok = false, code = "not-authenticated", message = "Session expired. Sign in again." });

            try
            {
                var claims = (await _appearanceUsers.GetClaimsAsync(user))
                    .Where(c => c.Type == AppearanceClaimType).ToList();
                // Idempotent save, avoiding unnecessary delete/insert database writes.
                if (claims.Count == 1 && claims[0].Value == theme)
                {
                    InvalidateAppearanceLayoutCache(user.Id);
                    return Ok(new { ok = true, theme, savedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                }

                // A transaction prevents the old preference from being lost if insertion fails.
                await using var transaction = await _context.Database.BeginTransactionAsync(ct);
                if (claims.Count > 0)
                {
                    var removed = await _appearanceUsers.RemoveClaimsAsync(user, claims);
                    if (!removed.Succeeded)
                        return StatusCode(500, new { ok = false, code = "remove-failed", message = "Could not update the saved theme." });
                }
                var added = await _appearanceUsers.AddClaimAsync(user, new Claim(AppearanceClaimType, theme));
                if (!added.Succeeded)
                    return StatusCode(500, new { ok = false, code = "insert-failed", message = "Could not store the theme in the identity database." });
                await transaction.CommitAsync(ct);
                InvalidateAppearanceLayoutCache(user.Id);
                return Ok(new { ok = true, theme, savedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            }
            catch (DbUpdateException)
            {
                return StatusCode(500, new { ok = false, code = "database-failed", message = "Identity database could not save the theme." });
            }
        }

        private void InvalidateAppearanceLayoutCache(string userId)
        {
            // This cache includes the Identity theme claim. Fresh server pages
            // must not render an earlier value for the next 15 seconds.
            _layoutCache.Remove("BareProx.Layout.Menu." + userId + ".ready");
            _layoutCache.Remove("BareProx.Layout.Menu." + userId + ".enrollment");
        }

        // =====================================================================
        // CONFIG PAGE
        // =====================================================================

        [HttpGet]
        public async Task<IActionResult> Config(CancellationToken ct)
        {
            JObject cfg = System.IO.File.Exists(_configFile)
                ? JObject.Parse(System.IO.File.ReadAllText(_configFile))
                : new JObject();

            var storedWindows = (string?)cfg["ConfigSettings"]?["TimeZoneWindows"];
            var storedIana = (string?)cfg["ConfigSettings"]?["TimeZoneIana"];

            string selectedWindowsId;
            if (!string.IsNullOrWhiteSpace(storedWindows))
            {
                selectedWindowsId = storedWindows.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(storedIana))
            {
                try { selectedWindowsId = TZConvert.IanaToWindows(storedIana.Trim()); }
                catch { selectedWindowsId = GetLocalWindowsId(); }
            }
            else
            {
                selectedWindowsId = GetLocalWindowsId();
            }

            var cert = _certService.CurrentCertificate;

            var vm = new SettingsPageViewModel
            {
                Config = new ConfigSettingsViewModel
                {
                    TimeZoneWindows = selectedWindowsId,
                    TimeZoneIana = storedIana ?? ""
                },
                Regenerate = new RegenerateCertViewModel
                {
                    CurrentSubject = cert?.Subject,
                    CurrentNotBefore = cert?.NotBefore,
                    CurrentNotAfter = cert?.NotAfter,
                    CurrentThumbprint = cert?.Thumbprint,
                    RegenSubjectName = cert?.Subject ?? (_certOptions.CurrentValue?.SubjectName ?? "CN=localhost"),
                    RegenValidDays = _certOptions.CurrentValue?.ValidDays > 0
                        ? _certOptions.CurrentValue.ValidDays
                        : 365,
                    RegenSANs = "localhost"
                },
                Updates = new UpdateSettingsViewModel
                {
                    Enabled = (bool?)cfg["Updates"]?["Enabled"] ?? false,
                    FrequencyMinutes = (int?)cfg["Updates"]?["FrequencyMinutes"] ?? 360
                },
                BackupThrottles = cfg["BackupThrottles"]?.ToObject<BackupThrottlesOptions>()
                   ?? new BackupThrottlesOptions(),
                Security = new IdentitySecuritySettingsViewModel
                {
                    RequiredLength = (int?)cfg["IdentitySecurity"]?["RequiredLength"] ??
                        _appearanceUsers.Options.Password.RequiredLength,
                    RequiredUniqueChars = (int?)cfg["IdentitySecurity"]?["RequiredUniqueChars"] ??
                        _appearanceUsers.Options.Password.RequiredUniqueChars,
                    RequireDigit = (bool?)cfg["IdentitySecurity"]?["RequireDigit"] ??
                        _appearanceUsers.Options.Password.RequireDigit,
                    RequireLowercase = (bool?)cfg["IdentitySecurity"]?["RequireLowercase"] ??
                        _appearanceUsers.Options.Password.RequireLowercase,
                    RequireUppercase = (bool?)cfg["IdentitySecurity"]?["RequireUppercase"] ??
                        _appearanceUsers.Options.Password.RequireUppercase,
                    RequireNonAlphanumeric = (bool?)cfg["IdentitySecurity"]?["RequireNonAlphanumeric"] ??
                        _appearanceUsers.Options.Password.RequireNonAlphanumeric,
                    MaxFailedAccessAttempts = (int?)cfg["IdentitySecurity"]?["MaxFailedAccessAttempts"] ??
                        _appearanceUsers.Options.Lockout.MaxFailedAccessAttempts,
                    DefaultLockoutMinutes = (int?)cfg["IdentitySecurity"]?["DefaultLockoutMinutes"] ??
                        (int)_appearanceUsers.Options.Lockout.DefaultLockoutTimeSpan.TotalMinutes,
                    GuiIdleTimeoutMinutes = GuiSessionActivity.ReadConfiguredTimeoutMinutes(_configuration)
                }
            };

            // Ensure EmailSettings row exists
            var es = await _context.EmailSettings.AsNoTracking().FirstOrDefaultAsync(e => e.Id == 1, ct);
            if (es == null)
            {
                es = new EmailSettings
                {
                    Id = 1,
                    Enabled = false,
                    SmtpPort = 587,
                    SecurityMode = "StartTls",
                    MinSeverity = "Info"
                };
                _context.EmailSettings.Add(es);
                await _context.SaveChangesAsync(ct);
            }

            vm.Email.Enabled = es.Enabled;
            vm.Email.SmtpHost = es.SmtpHost;
            vm.Email.SmtpPort = es.SmtpPort;
            vm.Email.SecurityMode = es.SecurityMode ?? "StartTls";
            vm.Email.Username = es.Username;
            vm.Email.From = es.From;
            vm.Email.DefaultRecipients = es.DefaultRecipients;
            vm.Email.OnBackupSuccess = es.OnBackupSuccess;
            vm.Email.BackupNotificationSeverity = BackupNotificationSeverity.Resolve(es.BackupNotificationSeverity, es.OnBackupFailure);
            vm.Email.OnRestoreSuccess = es.OnRestoreSuccess;
            vm.Email.OnRestoreFailure = es.OnRestoreFailure;
            vm.Email.OnWarnings = es.OnWarnings;
            vm.Email.AlertTopics = SystemAlertTopics.Read(es.AlertTopics).ToList();
            vm.Email.MinSeverity = es.MinSeverity ?? "Info";

            vm.TimeZones = BuildTimeZoneSelectList(selectedWindowsId);
            ViewBag.ExperimentalExtra = await _features.IsEnabledAsync(FF_Experimental, ct);
            ViewBag.MigrationResetPending = await _features.IsEnabledAsync(FeatureService.MigrationResetPendingKey, ct);

            return View("Config", vm);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ToggleExperimental(CancellationToken ct)
        {
            var enabled = Request.Form.ContainsKey(FF_Experimental);
            var ajax = Request.Headers["X-Requested-With"] == "XMLHttpRequest";

            IActionResult Failure(int status, string message, bool? current)
            {
                if (ajax) return StatusCode(status, new { ok = false, enabled = current, message });
                TempData["Error"] = message;
                return RedirectToAction(nameof(Config));
            }

            try
            {
                await _features.SetAsync(FF_Experimental, enabled, ct);
            }
            catch (MigrationResetBlockedException error)
            {
                return Failure(409, error.Message, await _features.IsEnabledAsync(FF_Experimental, ct));
            }
            catch (Exception error) when (!enabled && error is not OperationCanceledException)
            {
                _logger.LogError(error, "Could not finish clearing the migration database.");
                bool? current = null;
                try { current = await _features.IsEnabledAsync(FF_Experimental, ct); }
                catch (Exception readError) when (readError is not OperationCanceledException)
                {
                    _logger.LogWarning(readError, "Could not read the migration switch after the reset failed.");
                }
                return Failure(500, "Could not finish clearing migration data. Retry the change.", current);
            }

            var message = enabled ? "Migration enabled." : "Migration disabled and all migration data cleared.";
            if (ajax) return Ok(new { ok = true, enabled, message });
            TempData["Success"] = message;
            return RedirectToAction(nameof(Config));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Config([Bind(Prefix = "Config")] ConfigSettingsViewModel configVm)
        {
            if (!ModelState.IsValid)
            {
                var pageVm = BuildSettingsPageViewModel();
                pageVm.Config = configVm;
                pageVm.TimeZones = BuildTimeZoneSelectList(configVm.TimeZoneWindows);
                return View("Config", pageVm);
            }

            string ianaId;
            try { ianaId = TZConvert.WindowsToIana(configVm.TimeZoneWindows.Trim()); }
            catch { ianaId = configVm.TimeZoneWindows.Trim(); }

            JObject cfg = System.IO.File.Exists(_configFile)
                ? JObject.Parse(System.IO.File.ReadAllText(_configFile))
                : new JObject();

            if (cfg["ConfigSettings"] == null || cfg["ConfigSettings"]!.Type != JTokenType.Object)
                cfg["ConfigSettings"] = new JObject();

            var section = (JObject)cfg["ConfigSettings"]!;
            section["TimeZoneWindows"] = configVm.TimeZoneWindows.Trim();
            section["TimeZoneIana"] = ianaId;

            System.IO.File.WriteAllText(_configFile, cfg.ToString());
            TempData["Success"] = $"Default time zone “{configVm.TimeZoneWindows}” saved.";
            return RedirectToAction(nameof(Config));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SaveSecuritySettings(
            [Bind(Prefix = "Security")] IdentitySecuritySettingsViewModel vm)
        {
            if (!ModelState.IsValid || vm.RequiredUniqueChars > vm.RequiredLength)
            {
                TempData["Error"] = "Use a password length of 6–128, distinct characters no greater than the password length, failed attempts of 1–50, and lockout and GUI inactivity durations of 1–1440 minutes.";
                return RedirectToAction(nameof(Config), new { pane = "account-security" });
            }
            // Use the existing persistent settings file. ASP.NET Identity
            // uses cached IdentityOptions, so a restart is deliberately
            // required; do not claim the new policy is already enforced.
            var cfg = System.IO.File.Exists(_configFile)
                ? JObject.Parse(System.IO.File.ReadAllText(_configFile))
                : new JObject();
            var security = cfg["IdentitySecurity"] as JObject ?? new JObject();
            security.Merge(new JObject
            {
                ["RequiredLength"] = vm.RequiredLength,
                ["RequiredUniqueChars"] = vm.RequiredUniqueChars,
                ["RequireDigit"] = vm.RequireDigit,
                ["RequireLowercase"] = vm.RequireLowercase,
                ["RequireUppercase"] = vm.RequireUppercase,
                ["RequireNonAlphanumeric"] = vm.RequireNonAlphanumeric,
                ["MaxFailedAccessAttempts"] = vm.MaxFailedAccessAttempts,
                ["DefaultLockoutMinutes"] = vm.DefaultLockoutMinutes
            });
            if (vm.GuiIdleTimeoutMinutes is int idleMinutes)
                security["GuiIdleTimeoutMinutes"] = idleMinutes;
            cfg["IdentitySecurity"] = security;
            var temporary = _configFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                System.IO.File.WriteAllText(temporary, cfg.ToString());
                System.IO.File.Move(temporary, _configFile, overwrite: true);
            }
            finally
            {
                if (System.IO.File.Exists(temporary))
                    System.IO.File.Delete(temporary);
            }
            TempData["Success"] = "Account security settings saved.";
            TempData["RestartRequired"] = "Account security changes take effect after restarting BareProx.";
            return RedirectToAction(nameof(Config), new { pane = "account-security" });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SaveUpdateSettings([Bind(Prefix = "Updates")] UpdateSettingsViewModel vm)
        {
            var allowed = new HashSet<int> { 1440, 2880, 10080 };
            if (!allowed.Contains(vm.FrequencyMinutes))
                vm.FrequencyMinutes = 10080;

            JObject cfg = System.IO.File.Exists(_configFile)
                ? JObject.Parse(System.IO.File.ReadAllText(_configFile))
                : new JObject();

            if (cfg["Updates"] == null || cfg["Updates"]!.Type != JTokenType.Object)
                cfg["Updates"] = new JObject();

            var upd = (JObject)cfg["Updates"]!;
            upd["Enabled"] = vm.Enabled;
            upd["FrequencyMinutes"] = vm.FrequencyMinutes;

            System.IO.File.WriteAllText(_configFile, cfg.ToString());
            if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
                return Ok(new { ok = true, enabled = vm.Enabled, frequencyMinutes = vm.FrequencyMinutes });
            TempData["Success"] = "Update checker settings saved.";
            return RedirectToAction(nameof(Config));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UploadPfx(IFormFile? pfxFile, string? pfxPassword, CancellationToken ct)
        {
            if (pfxFile is null || pfxFile.Length == 0)
            {
                TempData["Error"] = "Please choose a .pfx file.";
                return RedirectToAction(nameof(Config), new { pane = "certificates" });
            }

            byte[] pfxBytes;
            using (var ms = new MemoryStream())
            {
                await pfxFile.CopyToAsync(ms, ct);
                pfxBytes = ms.ToArray();
            }

            var plainPwd = string.IsNullOrWhiteSpace(pfxPassword) ? null : pfxPassword.Trim();
            try
            {
                _ = string.IsNullOrEmpty(plainPwd)
                    ? X509CertificateLoader.LoadPkcs12(pfxBytes, null)
                    : X509CertificateLoader.LoadPkcs12(pfxBytes, plainPwd);
            }
            catch (Exception ex)
            {
                TempData["Error"] =
                    $"The uploaded PFX could not be opened ({ex.GetType().Name}). Check the password and try again.";
                return RedirectToAction(nameof(Config), new { pane = "certificates" });
            }

            var configCertsDir = IOPath.Combine("/config", "Certs");
            IODirectory.CreateDirectory(configCertsDir);
            var targetPath = IOPath.Combine(configCertsDir, "https.pfx");

            if (System.IO.File.Exists(targetPath))
            {
                var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                var baseName = $"https.pfx.{stamp}";
                var backupPath = IOPath.Combine(configCertsDir, $"{baseName}.old");

                // Try the plain stamped name first, then add a short counter if that exists too
                const int maxAttempts = 10;
                var attempt = 0;

                while (true)
                {
                    try
                    {
                        System.IO.File.Move(targetPath, backupPath, overwrite: false);
                        break; // moved successfully
                    }
                    catch (IOException) when (attempt < maxAttempts)
                    {
                        // Likely name collision; try another variant
                        attempt++;
                        backupPath = IOPath.Combine(configCertsDir, $"{baseName}-{attempt:D2}.old");
                        continue;
                    }
                    catch
                    {
                        // Re-throw anything that's not a simple collision or after too many attempts
                        throw;
                    }
                }
            }

            await System.IO.File.WriteAllBytesAsync(targetPath, pfxBytes, ct);

            JObject cfg = System.IO.File.Exists(_configFile)
                ? JObject.Parse(System.IO.File.ReadAllText(_configFile))
                : new JObject();

            if (cfg["CertificateOptions"] == null || cfg["CertificateOptions"]!.Type != JTokenType.Object)
                cfg["CertificateOptions"] = new JObject();

            var certNode = (JObject)cfg["CertificateOptions"]!;
            certNode["OutputFolder"] = configCertsDir.Replace('\\', '/');
            certNode["PfxFileName"] = "https.pfx";

            string? encPwd = string.IsNullOrWhiteSpace(plainPwd) ? null : _encryptionService.Encrypt(plainPwd);
            certNode["PfxPasswordEnc"] = encPwd;
            certNode.Remove("PfxPassword");

            if (certNode["SubjectName"] == null) certNode["SubjectName"] = "CN=localhost";
            if (certNode["ValidDays"] == null) certNode["ValidDays"] = 365;

            System.IO.File.WriteAllText(_configFile, cfg.ToString());

            TempData["Success"] = "Certificate installed. Please restart to apply.";
            TempData["RestartRequired"] = true;
            return RedirectToAction(nameof(Config), new { pane = "certificates" });
        }

        private SettingsPageViewModel BuildSettingsPageViewModel()
        {
            JObject cfg = System.IO.File.Exists(_configFile)
                ? JObject.Parse(System.IO.File.ReadAllText(_configFile))
                : new JObject();

            var storedWindows = (string?)cfg["ConfigSettings"]?["TimeZoneWindows"];
            var storedIana = (string?)cfg["ConfigSettings"]?["TimeZoneIana"];

            string selectedWindowsId;
            if (!string.IsNullOrWhiteSpace(storedWindows))
            {
                selectedWindowsId = storedWindows.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(storedIana))
            {
                try { selectedWindowsId = TZConvert.IanaToWindows(storedIana.Trim()); }
                catch { selectedWindowsId = GetLocalWindowsId(); }
            }
            else
            {
                selectedWindowsId = GetLocalWindowsId();
            }

            var cert = _certService.CurrentCertificate;

            var vm = new SettingsPageViewModel
            {
                Config = new ConfigSettingsViewModel
                {
                    TimeZoneWindows = selectedWindowsId,
                    TimeZoneIana = storedIana ?? ""
                },
                Regenerate = new RegenerateCertViewModel
                {
                    CurrentSubject = cert?.Subject,
                    CurrentNotBefore = cert?.NotBefore,
                    CurrentNotAfter = cert?.NotAfter,
                    CurrentThumbprint = cert?.Thumbprint,
                    RegenSubjectName = cert?.Subject ?? (_certOptions.CurrentValue?.SubjectName ?? "CN=localhost"),
                    RegenValidDays = _certOptions.CurrentValue?.ValidDays > 0
                        ? _certOptions.CurrentValue.ValidDays
                        : 365,
                    RegenSANs = "localhost"
                },
                Updates = new UpdateSettingsViewModel
                {
                    Enabled = (bool?)cfg["Updates"]?["Enabled"] ?? false,
                    FrequencyMinutes = (int?)cfg["Updates"]?["FrequencyMinutes"] ?? 360
                }
            };

            try
            {
                var es = _context.EmailSettings.AsNoTracking().FirstOrDefault(e => e.Id == 1);
                if (es != null)
                {
                    vm.Email.Enabled = es.Enabled;
                    vm.Email.SmtpHost = es.SmtpHost;
                    vm.Email.SmtpPort = es.SmtpPort;
                    vm.Email.SecurityMode = es.SecurityMode ?? "StartTls";
                    vm.Email.Username = es.Username;
                    vm.Email.From = es.From;
                    vm.Email.DefaultRecipients = es.DefaultRecipients;
                    vm.Email.OnBackupSuccess = es.OnBackupSuccess;
                    vm.Email.BackupNotificationSeverity = BackupNotificationSeverity.Resolve(es.BackupNotificationSeverity, es.OnBackupFailure);
                    vm.Email.OnRestoreSuccess = es.OnRestoreSuccess;
                    vm.Email.OnRestoreFailure = es.OnRestoreFailure;
                    vm.Email.OnWarnings = es.OnWarnings;
                    vm.Email.AlertTopics = SystemAlertTopics.Read(es.AlertTopics).ToList();
                    vm.Email.MinSeverity = es.MinSeverity ?? "Info";
                }
            }
            catch
            {
                // ignore, keep view rendering
            }

            vm.TimeZones = BuildTimeZoneSelectList(selectedWindowsId);
            return vm;
        }

        private IEnumerable<SelectListItem> BuildTimeZoneSelectList(string selectedWindowsId)
        {
            var allZones = TimeZoneInfo.GetSystemTimeZones();
            var items = allZones.Select(tzInfo =>
            {
                string windowsId;
                string ianaId;

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    windowsId = tzInfo.Id;
                    ianaId = TZConvert.WindowsToIana(tzInfo.Id);
                }
                else
                {
                    ianaId = tzInfo.Id;
                    try { windowsId = TZConvert.IanaToWindows(tzInfo.Id); }
                    catch { windowsId = tzInfo.Id; }
                }

                var display = $"{tzInfo.DisplayName}  [{ianaId}]";
                return new SelectListItem
                {
                    Text = display,
                    Value = windowsId,
                    Selected = string.Equals(windowsId, selectedWindowsId, StringComparison.OrdinalIgnoreCase)
                };
            })
            .OrderBy(x => x.Text)
            .ToList();

            return items;
        }

        private string GetLocalWindowsId()
        {
            var local = TimeZoneInfo.Local.Id;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return local;

            try { return TZConvert.IanaToWindows(local); }
            catch { return local; }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult RegenerateCert([Bind(Prefix = "Regenerate")] RegenerateCertViewModel regenVm)
        {
            ModelState.Remove("Regenerate.CurrentSubject");
            ModelState.Remove("Regenerate.CurrentNotBefore");
            ModelState.Remove("Regenerate.CurrentNotAfter");
            ModelState.Remove("Regenerate.CurrentThumbprint");

            if (!ModelState.IsValid)
            {
                var pageVm = BuildSettingsPageViewModel();
                pageVm.Regenerate.RegenSubjectName = regenVm.RegenSubjectName;
                pageVm.Regenerate.RegenValidDays = regenVm.RegenValidDays;
                pageVm.Regenerate.RegenSANs = regenVm.RegenSANs;
                return View("Config", pageVm);
            }

            var sansList = Array.Empty<string>();
            if (!string.IsNullOrWhiteSpace(regenVm.RegenSANs))
            {
                sansList = regenVm.RegenSANs
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToArray();
            }

            _certService.Regenerate(
                subjectName: regenVm.RegenSubjectName,
                validDays: regenVm.RegenValidDays,
                sanDnsNames: sansList
            );

            TempData["Success"] = "Certificate regenerated successfully.";
            TempData["RestartRequired"] = true;
            return RedirectToAction(nameof(Config), new { pane = "certificates" });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult RestartApp()
        {
            HttpContext.Response.Headers.Add("Refresh", "3");
            _appLifetime.StopApplication();
            return Content("Application is restarting...");
        }

        // =====================================================================
        // PROXMOX: CLUSTERS + WIZARD
        // =====================================================================

        [HttpGet]
        public async Task<IActionResult> ProxmoxHub(int? selectedId = null, CancellationToken ct = default, string? tab = null)
        {
            var clusters = await _context.ProxmoxClusters
                .Include(c => c.Hosts)
                .ToListAsync(ct);

            // NEW: pull statuses from Query DB
            var statusMap = new Dictionary<int, InventoryClusterStatus>();
            await using (var q = await _qdb.CreateAsync(ct))
            {
                var ids = clusters.Select(c => c.Id).ToList();
                var rows = await q.InventoryClusterStatuses
                                  .Where(s => ids.Contains(s.ClusterId))
                                  .ToListAsync(ct);
                foreach (var r in rows)
                    statusMap[r.ClusterId] = r;
            }

            ProxmoxCluster? selected = null;
            SelectStorageViewModel? storageView = null;

            if (selectedId.HasValue)
            {
                selected = clusters.FirstOrDefault(c => c.Id == selectedId.Value);
                // The Edit & Hosts page must not wait for live storage discovery.
                if (selected != null && tab == "storage")
                    storageView = await BuildStorageViewAsync(selected.Id, ct);
            }

            var vm = new ProxmoxHubViewModel
            {
                Clusters = clusters,
                SelectedCluster = selected,
                ClusterDeletionBlockReason = selected == null ? null : await GetClusterDeletionBlockReasonAsync(selected.Id, ct),
                StorageView = storageView,
                SelectedId = selectedId,
                Message = TempData["Message"] as string,
                ClusterStatuses = statusMap            // NEW
            };

            if (selected != null)
                foreach (var host in selected.Hosts)
                {
                    var reason = await GetHostDeletionBlockReasonAsync(host, ct);
                    if (reason != null) vm.HostDeletionBlockReasons[host.Id] = reason;
                }

            return View(vm);
        }


        [HttpGet]
        [Authorize(Policy = BareProxPermissions.InfrastructureView)]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> ApiTokenPolicy(int clusterId, bool checkNow, CancellationToken ct)
        {
            if (checkNow && !(await HttpContext.RequestServices
                .GetRequiredService<IAuthorizationService>()
                .AuthorizeAsync(User, null, BareProxPermissions.InfrastructureManage)).Succeeded)
                return StatusCode(StatusCodes.Status403Forbidden);
            if (!await _context.ProxmoxClusters.AsNoTracking().AnyAsync(x => x.Id == clusterId, ct))
                return NotFound();
            return Json(await _proxmoxAuthenticator.GetApiTokenPolicyAsync(clusterId, ct,
                allowTicketLogin: checkNow));
        }

        private async Task<string> VerifyPasswordSshPinsAsync(int clusterId, CancellationToken ct)
        {
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                _context.ChangeTracker.Clear();
                var cluster = await _context.ProxmoxClusters.Include(c => c.Hosts)
                    .SingleOrDefaultAsync(c => c.Id == clusterId, ct);
                if (cluster == null || cluster.UseSshKey) return "";
                if (!ProxmoxSshEnrollment.IsRootApiLogin(cluster.Username))
                    return " Warning: SSH is unavailable until a pre-authorized root key is imported and verified. " +
                        ProxmoxSshEnrollment.GenerationRequiresRootHint;
                if (cluster.Hosts.Count == 0) return "";
                return " " + await ProxmoxSshEnrollment.ConfigureAsync(_context, cluster,
                    _encryptionService, "verify-password", null, null, ct);
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AuthenticateCluster(int id, CancellationToken ct)
        {
            var success = await _proxmoxAuthenticator.AuthenticateAndStoreTokenCidAsync(id, ct);

            if (success)
            {
                // Only run collection if this cluster already has hosts
                var hasHosts = await _context.ProxmoxHosts
                    .AnyAsync(h => h.ClusterId == id, ct);

                if (hasHosts)
                    await _collector.RunProxmoxClusterStatusCheckAsync(ct);
            }

            TempData["Message"] = success
                ? "Authentication successful." + await VerifyPasswordSshPinsAsync(id, ct)
                : "Authentication failed.";
            return RedirectToAction(nameof(ProxmoxHub), new { selectedId = id, tab = "edit" });
        }


        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddCluster(string name, string username, string password, CancellationToken ct,
            string? sshMode = null, string? sshSourceAddress = null,
            string? sshPrivateKey = null, string? sshPassphrase = null)
        {
            // Single-cluster guard (your UI is single-cluster mode)
            var existingCount = await _context.ProxmoxClusters.CountAsync(ct);
            if (existingCount > 0)
            {
                TempData["Message"] = "A cluster is already configured. Only one Proxmox cluster is supported.";
                return RedirectToAction(nameof(ProxmoxHub));
            }

            // Normalize inputs
            var clusterName = (name ?? "").Trim();
            if (string.IsNullOrWhiteSpace(clusterName))
                clusterName = "ProxmoxCluster";

            var userTrim = string.IsNullOrWhiteSpace(username) ? "root@pam" : username.Trim();
            var pwd = password ?? string.Empty;
            bool rootLogin = ProxmoxSshEnrollment.IsRootApiLogin(userTrim);
            string requestedMode = sshMode ?? (rootLogin ? "generate" : "import");
            if (!rootLogin && (requestedMode is "generate" or "password"))
            {
                TempData["Message"] = ProxmoxSshEnrollment.GenerationRequiresRootHint;
                return RedirectToAction(nameof(ProxmoxHub));
            }
            if (requestedMode is not ("generate" or "password" or "import"))
            {
                TempData["Message"] = "Select a valid SSH authentication method.";
                return RedirectToAction(nameof(ProxmoxHub));
            }
            bool generate = rootLogin && requestedMode == "generate";
            string? firstHostSource = null;
            if (generate)
            {
                try { firstHostSource = ProxmoxSshAccess.NormalizeSourceAddress(sshSourceAddress); }
                catch (InvalidOperationException ex)
                {
                    TempData["Message"] = ex.Message;
                    return RedirectToAction(nameof(ProxmoxHub));
                }
            }

            ProxmoxSshAccess.Credential? importedKey = null;
            if (requestedMode == "import")
            {
                if (string.IsNullOrWhiteSpace(sshPrivateKey))
                {
                    TempData["Message"] = "Enter the pre-authorized root SSH private key.";
                    return RedirectToAction(nameof(ProxmoxHub));
                }
                try { importedKey = ProxmoxSshAccess.Prepare(sshPrivateKey, sshPassphrase); }
                catch (Exception)
                {
                    TempData["Message"] = "Invalid SSH private key or passphrase.";
                    return RedirectToAction(nameof(ProxmoxHub));
                }
            }

            // Token defaults
            var lifetimeDays = 180;                           // ~6 months
            var renewBeforeMinutes = 10080;                   // 7 days
            var lifetimeMinutes = checked(lifetimeDays * 24 * 60);
            if (renewBeforeMinutes >= lifetimeMinutes)
                renewBeforeMinutes = Math.Max(1, lifetimeMinutes - 1); // guard

            // Ensure token id has user!token format
            var tokenId = $"{userTrim}!bareprox";

            var cluster = new ProxmoxCluster
            {
                Name = clusterName,
                Username = userTrim,
                PasswordHash = _encryptionService.Encrypt(pwd),
                GenerateSshKeyOnFirstHost = generate,
                SshFirstHostSourceAddress = firstHostSource,

                // removed: LastStatus / LastChecked
                UseApiToken = true,
                ApiTokenId = tokenId,
                ApiTokenLifetimeDays = lifetimeDays,
                ApiTokenRenewBeforeMinutes = renewBeforeMinutes
            };

            // Persist the cluster and staged import together; the first host
            // must verify the imported key before it becomes active.
            await using (var setupTx = await _context.Database.BeginTransactionAsync(ct))
            {
                _context.ProxmoxClusters.Add(cluster);
                await _context.SaveChangesAsync(ct);
                if (importedKey != null)
                {
                    cluster.SshPendingCredentialEnc = ProxmoxSshAccess.Protect(cluster, importedKey, _encryptionService);
                    await _context.SaveChangesAsync(ct);
                }
                await setupTx.CommitAsync(ct);
            }

            // Write initial status to Query DB
            await UpsertClusterStatusAsync(
                cluster.Id,
                cluster.Name,
                lastStatus: "configured",
                lastStatusMessage: null,
                utcNow: DateTime.UtcNow,
                ct);

            var success = await _proxmoxAuthenticator.AuthenticateAndStoreTokenCidAsync(cluster.Id, ct);

            TempData["Message"] = (success
                ? $"Cluster \"{cluster.Name}\" added and authenticated. Now add hosts to complete configuration."
                : $"Cluster \"{cluster.Name}\" added, but authentication failed. Please verify credentials.")
                + (importedKey == null ? "" : " Imported root key is staged securely. Add a host to verify and activate it.");

            return RedirectToAction(nameof(ProxmoxHub), new { selectedId = cluster.Id, tab = "storage" });
        }




        private async Task<string?> GetClusterDeletionBlockReasonAsync(int clusterId, CancellationToken ct)
        {
            if (await _features.IsEnabledAsync(FF_Experimental, ct) ||
                await _features.IsEnabledAsync(FeatureService.MigrationResetPendingKey, ct))
                return "Cannot delete the cluster while Migration is enabled or its reset is incomplete. Turn Migration off first.";

            var dependencies = new List<string>();

            // BackupRecord has no cluster ID, and BareProx supports one Proxmox cluster.
            // Conservatively protect all remaining backups, including orphaned records.
            if (await _context.BackupRecords.AnyAsync(ct))
                dependencies.Add("backup records");

            if (await _context.SelectedStorages.AnyAsync(s => s.ClusterId == clusterId, ct))
                dependencies.Add("configured storage");

            if (await _context.BackupSchedules.AnyAsync(s => s.ClusterId == clusterId, ct))
                dependencies.Add("backup schedules");

            return dependencies.Count == 0 ? null
                : "Cannot delete the cluster while " + string.Join(", ", dependencies) +
                  " remain. Remove these dependencies before deleting the cluster.";
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteCluster(int id, CancellationToken ct)
        {
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);

                var cluster = await _context.ProxmoxClusters.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
                if (cluster == null) return RedirectToAction(nameof(ProxmoxHub));

                var blocked = await GetClusterDeletionBlockReasonAsync(id, ct);
                if (blocked != null)
                {
                    TempData["Message"] = blocked;
                    return RedirectToAction(nameof(ProxmoxHub), new { selectedId = id, tab = "edit" });
                }

                var hosts = await _context.ProxmoxHosts.Where(h => h.ClusterId == id).ToListAsync(ct);
                _context.ProxmoxHosts.RemoveRange(hosts);

                var trackedCluster = _context.ProxmoxClusters.Attach(cluster).Entity;
                _context.ProxmoxClusters.Remove(trackedCluster);

                await _context.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                await RemoveClusterStatusAsync(id, ct);

                TempData["Message"] = $"Cluster \"{cluster.Name}\" and related data were deleted.";
                return RedirectToAction(nameof(ProxmoxHub));
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> EditCluster(ProxmoxCluster cluster, CancellationToken ct)
        {
            if (!await _context.ProxmoxClusters.AnyAsync(x => x.Id == cluster.Id, ct)) return NotFound();
            var result = await _proxmoxAuthenticator.EditCredentialsAsync(cluster.Id, cluster.Username, cluster.PasswordHash, ct);
            TempData["Message"] = result.Message +
                (result.Success ? await VerifyPasswordSshPinsAsync(cluster.Id, ct) : "");
            return RedirectToAction(nameof(ProxmoxHub), new { selectedId = cluster.Id, tab = "edit" });
        }


        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> EditClusterAuth(
      ProxmoxClusterAuthOptionsVm vm,
      string? action,
      CancellationToken ct)
        {
            var c = await _context.ProxmoxClusters
                .Include(x => x.Hosts)
                .FirstOrDefaultAsync(x => x.Id == vm.Id, ct);
            if (c == null) return NotFound();

            var lifetimeDays = vm.ApiTokenLifetimeDays ?? c.ApiTokenLifetimeDays ?? 180;
            if (lifetimeDays is < 1 or > 3650)
            {
                TempData["Message"] = "Token lifetime must be between 1 and 3650 days.";
                return RedirectToAction(nameof(ProxmoxHub), new { selectedId = c.Id, tab = "edit" });
            }
            var lifetimeMinutes = checked(lifetimeDays * 24 * 60);
            var renewBefore = vm.ApiTokenRenewBeforeMinutes > 0 ? vm.ApiTokenRenewBeforeMinutes : 1440;
            if (vm.UseApiToken && renewBefore >= lifetimeMinutes)
            {
                TempData["Message"] = $"Renew-before must be lower than the lifetime ({lifetimeMinutes} minutes).";
                return RedirectToAction(nameof(ProxmoxHub), new { selectedId = c.Id, tab = "edit" });
            }

            // Switching to ticket mode is an explicit operator action only.
            if (!vm.UseApiToken)
            {
                if (!await _proxmoxAuthenticator.DisableApiTokenAsync(c.Id, lifetimeDays, renewBefore, ct))
                    return NotFound();
                TempData["Message"] = "API token mode disabled. Using ticket/CSRF.";
                return RedirectToAction(nameof(ProxmoxHub), new { selectedId = c.Id, tab = "edit" });
            }

            // Do not change the active ID or falsify expiry before verification.
            var result = await _proxmoxAuthenticator.ConfigureApiTokenAsync(c.Id,
                vm.ApiTokenId, vm.ApiTokenSecret, lifetimeDays, renewBefore,
                string.Equals(action, "RotateTokenNow", StringComparison.OrdinalIgnoreCase), ct);
            TempData["Message"] = result.Success ? result.Message :
                "API token configuration failed. " + result.Message;
            if (!result.Success)
            {
                TempData["AttemptedApiTokenClusterId"] = c.Id;
                TempData["AttemptedApiTokenId"] = vm.ApiTokenId ?? "";
            }
            return RedirectToAction(nameof(ProxmoxHub), new { selectedId = c.Id, tab = "edit" });
        }



        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Policy = BareProxPermissions.InfrastructureManage)]
        public async Task<IActionResult> ConfigureClusterSsh(int clusterId, string mode,
            string? privateKey, string? passphrase, CancellationToken ct, string? sourceAddress = null)
        {
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                var cluster = await _context.ProxmoxClusters.Include(c => c.Hosts)
                    .SingleOrDefaultAsync(c => c.Id == clusterId, ct);
                if (cluster == null) return NotFound();
                TempData["Message"] = await ProxmoxSshEnrollment.ConfigureAsync(_context, cluster,
                    _encryptionService, mode, privateKey, passphrase, ct, sourceAddress);
                return RedirectToAction(nameof(ProxmoxHub), new { selectedId = clusterId, tab = "edit" });
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        private sealed record SshPinConfirmation(int HostId, int ClusterId, string Address,
            string? Node, string? OldPin, string NewPin, string UserId, bool KeyMode,
            string? KeyFingerprint, string CredentialRevision, DateTimeOffset Expires);

        private static string SshCredentialRevision(ProxmoxCluster cluster) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    cluster.UseSshKey, cluster.Username, cluster.PasswordHash, cluster.SshCredentialEnc
                }))));

        private IDataProtector SshPinProtector() => HttpContext.RequestServices
            .GetRequiredService<IDataProtectionProvider>().CreateProtector("BareProx.SshPinConfirmation.v1");

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Policy = BareProxPermissions.InfrastructureManage)]
        public async Task<IActionResult> RecheckSshHostKey(int hostId, CancellationToken ct)
        {
            var host = await _context.ProxmoxHosts.AsNoTracking().Include(h => h.Cluster)
                .SingleOrDefaultAsync(h => h.Id == hostId, ct);
            if (host == null) return NotFound();
            var actor = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(actor)) return Forbid();
            OperatorAuditTrail.SetTarget(HttpContext, $"Proxmox SSH host {host.Hostname} ({host.HostAddress})");
            try
            {
                string offered = await ProxmoxSshAccess.ProbeFingerprintAsync(host, ct);
                var proof = new SshPinConfirmation(host.Id, host.ClusterId, host.HostAddress,
                    host.Hostname, host.SshHostFingerprint, offered, actor,
                    host.Cluster.UseSshKey, host.Cluster.SshKeyFingerprint,
                    SshCredentialRevision(host.Cluster), DateTimeOffset.UtcNow.AddMinutes(5));
                OperatorAuditTrail.SetOutcome(HttpContext, "Fingerprint preview only; no pin changed");
                return Json(new { oldFingerprint = host.SshHostFingerprint, newFingerprint = offered,
                    host = host.Hostname, address = host.HostAddress,
                    token = SshPinProtector().Protect(JsonSerializer.Serialize(proof)) });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                return BadRequest(new { error = "Could not read the SSH host key. No pin was changed." });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Policy = BareProxPermissions.InfrastructureManage)]
        public async Task<IActionResult> ConfirmSshHostKey(int hostId, string token, bool confirmed, CancellationToken ct)
        {
            if (!confirmed || string.IsNullOrWhiteSpace(token) || token.Length > 8192)
                return BadRequest(new { error = "Explicit SSH fingerprint confirmation is required." });
            SshPinConfirmation? proof;
            try { proof = JsonSerializer.Deserialize<SshPinConfirmation>(SshPinProtector().Unprotect(token)); }
            catch { return BadRequest(new { error = "Fingerprint confirmation expired or is invalid. Re-check the host." }); }
            var actor = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (proof is null || string.IsNullOrEmpty(actor) || proof.UserId != actor ||
                proof.HostId != hostId || proof.Expires <= DateTimeOffset.UtcNow)
                return BadRequest(new { error = "Fingerprint confirmation expired or is invalid. Re-check the host." });

            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                var host = await _context.ProxmoxHosts.Include(h => h.Cluster)
                    .SingleOrDefaultAsync(h => h.Id == hostId, ct);
                if (host == null) return NotFound();
                var cluster = host.Cluster;
                if (host.ClusterId != proof.ClusterId || host.HostAddress != proof.Address ||
                    host.Hostname != proof.Node || host.SshHostFingerprint != proof.OldPin ||
                    cluster.UseSshKey != proof.KeyMode || cluster.SshKeyFingerprint != proof.KeyFingerprint ||
                    SshCredentialRevision(cluster) != proof.CredentialRevision)
                    return Conflict(new { error = "The host or authentication configuration changed. Re-check the fingerprint." });
                OperatorAuditTrail.SetTarget(HttpContext,
                    $"Proxmox SSH host {host.Hostname} ({host.HostAddress}): {proof.OldPin ?? "(not pinned)"} -> {proof.NewPin}");
                try
                {
                    string verified = await ProxmoxSshEnrollment.VerifyNodeAsync(host,
                        ProxmoxSshAccess.ForConfirmedFingerprint(host, cluster, _encryptionService, proof.NewPin),
                        ct, requireRoot: cluster.UseSshKey);
                    if (!string.Equals(verified, proof.NewPin, StringComparison.Ordinal))
                        return BadRequest(new { error = "SSH fingerprint changed again. No pin was saved." });
                    host.SshHostFingerprint = verified;
                    await _context.SaveChangesAsync(ct);
                    OperatorAuditTrail.SetOutcome(HttpContext, "SSH host fingerprint verified and saved");
                    _logger.LogInformation("Proxmox SSH host {Host} re-pinned from {OldFingerprint} to {NewFingerprint} by {User}",
                        host.Hostname, proof.OldPin ?? "(not pinned)", verified, User.Identity?.Name ?? actor);
                    return Json(new { success = true, fingerprint = verified });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception)
                {
                    _context.ChangeTracker.Clear();
                    OperatorAuditTrail.SetOutcome(HttpContext, "SSH fingerprint verification failed; pin not saved");
                    return BadRequest(new { error = "SSH login or node identity verification failed. No new pin was saved." });
                }
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Policy = BareProxPermissions.InfrastructureManage)]
        public async Task<IActionResult> RevokePreviousSshKeys(int clusterId, string revision, bool confirmed, CancellationToken ct)
        {
            IActionResult Back(string message)
            {
                TempData["Message"] = message;
                return RedirectToAction(nameof(ProxmoxHub), new { selectedId = clusterId, tab = "edit" });
            }
            if (!confirmed) return Back("Explicit revocation confirmation is required.");
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                var cluster = await _context.ProxmoxClusters.Include(c => c.Hosts)
                    .SingleOrDefaultAsync(c => c.Id == clusterId, ct);
                if (cluster == null) return NotFound();
                OperatorAuditTrail.SetTarget(HttpContext, $"Proxmox cluster {cluster.Name} ({cluster.Id}) previous SSH keys");
                if (!string.Equals(revision, ProxmoxSshEnrollment.PreviousKeysRevision(cluster), StringComparison.Ordinal))
                    return Back("The SSH key list changed. Review it again before revoking.");
                if (string.IsNullOrWhiteSpace(cluster.SshPreviousPublicKeys))
                    return Back("No previous SSH keys to revoke.");
                if (BareProx.Services.Restore.RestoreService.HasActiveRestores ||
                    BareProx.Services.Backup.BackupService.HasActiveBackups ||
                    MigrationQueueControlGate.NativeRunning ||
                    MigrationAutomationQueueStageController.IsRunning ||
                    MigrationAutomationQueueStageController.IsNativeDispatchScheduled)
                    return Back("Wait for active jobs to finish before revoking previous SSH keys.");
                var routing = HttpContext.RequestServices.GetRequiredService<MigrationStoreRoutingState>();
                if (routing.IsUnavailable ||
                    await HttpContext.RequestServices.GetRequiredService<MigrationStoreDbContext>().Db
                        .Set<MigrationRunLease>().AnyAsync(ct))
                    return Back("Migration work is active or cannot be verified. No keys were revoked.");
                try
                {
                    int removed = await ProxmoxSshEnrollment.RevokePreviousAsync(_context, cluster, _encryptionService, ct);
                    OperatorAuditTrail.SetOutcome(HttpContext, $"Revoked {removed} authorized SSH key line(s)");
                    _logger.LogInformation("Proxmox cluster {Cluster}: {Count} previous SSH key lines revoked by {User}",
                        cluster.Name, removed, User.Identity?.Name);
                    return Back($"Revoked {removed} previous SSH key line(s). Unmatched entries are retained.");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception)
                {
                    _context.ChangeTracker.Clear();
                    OperatorAuditTrail.SetOutcome(HttpContext, "SSH revocation failed or could not be verified");
                    return Back("SSH revocation failed or could not be verified. Review the shared authorized_keys file; unconfirmed entries remain recorded.");
                }
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddHost(int clusterId, string hostAddress, string hostname, CancellationToken ct)
        {
            hostAddress = (hostAddress ?? "").Trim();
            hostname = (hostname ?? "").Trim();
            IActionResult Reject(string message)
            {
                TempData["Message"] = message;
                return RedirectToAction(nameof(ProxmoxHub), new { selectedId = clusterId, tab = "edit" });
            }

            if (string.IsNullOrWhiteSpace(hostAddress) || string.IsNullOrWhiteSpace(hostname))
                return Reject("Enter a host address and Proxmox node name.");
            var cluster = await _context.ProxmoxClusters.AsNoTracking().Include(c => c.Hosts)
                .FirstOrDefaultAsync(c => c.Id == clusterId, ct);
            if (cluster == null) return NotFound();

            // Bootstrap an empty cluster through the proposed host; otherwise use
            // the existing cluster connection to verify its node list.
            if (cluster.Hosts.Count == 0)
                cluster.Hosts.Add(new ProxmoxHost { HostAddress = hostAddress, Hostname = hostname, ClusterId = clusterId });
            var status = await _proxmoxService.GetClusterStatusAsync(cluster, ct);
            var names = status.HostStates.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (names.Length == 0)
                return Reject("Could not verify the Proxmox node list.");
            if (!names.Contains(hostname, StringComparer.Ordinal))
                return Reject("Unknown node name. Valid names: " + string.Join(", ", names));

            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                var currentCluster = await _context.ProxmoxClusters.Include(c => c.Hosts)
                    .SingleOrDefaultAsync(x => x.Id == clusterId, ct);
                if (currentCluster == null) return NotFound();
                var newHost = new ProxmoxHost
                {
                    HostAddress = hostAddress, Hostname = hostname, ClusterId = clusterId
                };
                ProxmoxSshAccess.Credential? firstHostImport = null;
                if (!currentCluster.UseSshKey && currentCluster.Hosts.Count == 0 &&
                    !string.IsNullOrWhiteSpace(currentCluster.SshPendingCredentialEnc))
                {
                    try
                    {
                        var pending = ProxmoxSshAccess.Read(currentCluster,
                            currentCluster.SshPendingCredentialEnc, _encryptionService);
                        if (!pending.Generated) firstHostImport = pending;
                    }
                    catch (Exception)
                    {
                        return Reject("The pending SSH key is invalid. Discard it and import a valid key.");
                    }
                }
                if (!currentCluster.UseSshKey && firstHostImport == null &&
                    !ProxmoxSshEnrollment.IsRootApiLogin(currentCluster.Username))
                    return Reject(ProxmoxSshEnrollment.GenerationRequiresRootHint);

                if (currentCluster.UseSshKey || firstHostImport != null)
                {
                    try
                    {
                        var key = firstHostImport ?? ProxmoxSshAccess.Read(currentCluster, currentCluster.SshCredentialEnc, _encryptionService);
                        newHost.SshHostFingerprint = await ProxmoxSshEnrollment.VerifyNodeAsync(newHost,
                            ProxmoxSshAccess.Key(hostAddress, key, null), ct, requireRoot: true);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception)
                    {
                        return Reject("The shared root SSH key could not verify the new host. Host not added.");
                    }
                }
                else
                {
                    try
                    {
                        newHost.SshHostFingerprint = await ProxmoxSshEnrollment.VerifyNodeAsync(newHost,
                            ProxmoxSshAccess.Password(hostAddress, ProxmoxSshAccess.PasswordUsername(currentCluster),
                                _encryptionService.Decrypt(currentCluster.PasswordHash), null), ct, requireRoot: true);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception)
                    {
                        return Reject("Password SSH login could not verify the new host. Host not added.");
                    }
                }
                await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
                var hosts = await _context.ProxmoxHosts.AsNoTracking()
                    .Where(x => x.ClusterId == clusterId).ToListAsync(ct);
                if (hosts.Any(x => string.Equals(x.HostAddress, hostAddress, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(x.Hostname, hostname, StringComparison.OrdinalIgnoreCase)))
                    return Reject("A host with this address or node name already exists.");

                _context.ProxmoxHosts.Add(newHost);
                if (firstHostImport != null)
                    ProxmoxSshEnrollment.ActivateVerifiedKey(currentCluster, firstHostImport, _encryptionService);
                await _context.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                string message = $"Host \"{hostname}\" added.";
                if (firstHostImport != null)
                    message += " Imported root SSH key verified and activated.";
                if (currentCluster.GenerateSshKeyOnFirstHost && !currentCluster.UseSshKey)
                {
                    string mode = string.IsNullOrEmpty(currentCluster.SshPendingCredentialEnc) ? "generate" : "retry";
                    message += " " + await ProxmoxSshEnrollment.ConfigureAsync(_context, currentCluster,
                        _encryptionService, mode, null, null, ct, currentCluster.SshFirstHostSourceAddress);
                }
                return Reject(message);
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        private async Task<string?> GetHostDeletionBlockReasonAsync(ProxmoxHost host, CancellationToken ct)
        {
            if (await _context.ProxmoxHosts.CountAsync(x => x.ClusterId == host.ClusterId, ct) <= 1)
                return "The cluster must have at least one host.";

            if (BareProx.Services.Restore.RestoreService.HasActiveRestores ||
                BareProx.Services.Backup.BackupService.HasActiveBackups)
                return "Wait for active jobs to finish before removing a host.";

            var routing = HttpContext.RequestServices.GetRequiredService<MigrationStoreRoutingState>();
            if (routing.IsUnavailable)
                return "Migration database is unavailable; host references cannot be verified.";
            var migrationDb = HttpContext.RequestServices.GetRequiredService<MigrationStoreDbContext>().Db;
            if (await migrationDb.Set<MigrationSelection>().AnyAsync(x => x.ProxmoxHostId == host.Id, ct) ||
                await migrationDb.Set<MigrationQueueItem>().AnyAsync(x => x.ProxmoxHostIdAtQueue == host.Id, ct) ||
                (migrationDb is MigrationDbContext &&
                    await migrationDb.Set<MigrationGuestPrepPlanRevision>().AnyAsync(x => x.ProxmoxHostId == host.Id, ct)))
                return "Host is referenced by migration settings, queue or recovery plans.";

            return null;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteHost(int id, CancellationToken ct)
        {
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
                var host = await _context.ProxmoxHosts.FindAsync(id, ct);
                if (host == null) return NotFound();

                var clusterId = host.ClusterId;
                var reason = await GetHostDeletionBlockReasonAsync(host, ct);
                if (reason != null)
                {
                    TempData["Message"] = reason;
                    return RedirectToAction(nameof(ProxmoxHub), new { selectedId = clusterId, tab = "edit" });
                }
                _context.ProxmoxHosts.Remove(host);
                await _context.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);

                TempData["Message"] = "Host removed.";
                return RedirectToAction(nameof(ProxmoxHub), new { selectedId = clusterId, tab = "edit" });
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        // ---------- Live discovery: start ----------

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> StartProxmoxDiscovery(
     [FromBody] StartProxmoxDiscoveryRequest req,
     CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(req.SeedHost) ||
                string.IsNullOrWhiteSpace(req.Username) ||
                string.IsNullOrWhiteSpace(req.Password))
            {
                return BadRequest(new
                {
                    success = false,
                    error = "Missing seed host / username / password."
                });
            }

            var existingCount = await _context.ProxmoxClusters.CountAsync(ct);
            if (existingCount > 0)
            {
                return BadRequest(new
                {
                    success = false,
                    error = "A cluster is already configured."
                });
            }

            var id = Guid.NewGuid();
            var state = new ProxmoxDiscoveryState();
            _proxmoxDiscoveryStates[id] = state;

            // Run discovery in background; UI will poll a /status endpoint using this id.
            _ = Task.Run(async () =>
            {
                void LogToState(string msg)
                {
                    lock (state.Logs)
                    {
                        state.Logs.Add(msg);
                    }
                }

                try
                {
                    LogToState($"Starting Proxmox API discovery using seed host '{req.SeedHost}' and user '{req.Username}' ...");

                    // Use API-based discovery with live log callback.
                    var result = await _clusterDiscovery.DiscoverAsync(
                        req.SeedHost,
                        req.Username,
                        req.Password,
                        LogToState,
                        CancellationToken.None); // don't bind to HTTP request lifetime

                    if (!result.Success)
                    {
                        state.Error = result.Error ?? "Discovery failed.";
                        state.Success = false;
                        state.Completed = true;
                        LogToState("ERROR: " + state.Error);
                        return;
                    }

                    // Map service result -> wizard DTOs.
                    var nodes = result.Nodes
                        .OrderBy(n => n.NodeName, StringComparer.OrdinalIgnoreCase)
                        .Select(n => new ProxmoxDiscoveryNode(
                            n.NodeName,
                            n.IpAddress,
                            n.ReverseName,
                            n.SshOk // here: "API reachable"
                        ))
                        .ToList();

                    state.Result = new ProxmoxDiscoveryResult(
                        result.ClusterName ?? "ProxmoxCluster",
                        nodes);

                    state.Success = true;
                    state.Completed = true;
                    LogToState("Discovery completed successfully.");
                }
                catch (Exception ex)
                {
                    state.Error = ex.Message;
                    state.Success = false;
                    state.Completed = true;
                    LogToState("ERROR: " + ex.Message);
                }
            }, CancellationToken.None);

            // Return the discovery id immediately; frontend will poll using this id.
            return Ok(new { success = true, id });
        }


        // ---------- Live discovery: poll status ----------

        [HttpGet]
        public IActionResult GetProxmoxDiscoveryStatus(Guid id)
        {
            if (!_proxmoxDiscoveryStates.TryGetValue(id, out var state))
                return NotFound();

            List<string> logs;
            lock (state.Logs)
            {
                logs = state.Logs.ToList();
            }

            return Ok(new
            {
                success = state.Success,
                completed = state.Completed,
                error = state.Error,
                logs,
                result = state.Result == null
                    ? null
                    : new
                    {
                        clusterName = state.Result.ClusterName,
                        nodes = state.Result.Nodes.Select(n => new
                        {
                            nodeName = n.NodeName,
                            ip = n.Ip,
                            reverseName = n.ReverseName,
                            sshOk = n.SshOk
                        }).ToList()
                    }
            });
        }

        // ---------- Create cluster from discovery result ----------

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateClusterFromDiscovery(
     [FromBody] CreateClusterFromDiscoveryRequest req,
     CancellationToken ct)
        {
            // Basic payload validation
            if (string.IsNullOrWhiteSpace(req.ClusterName) ||
                string.IsNullOrWhiteSpace(req.Password) ||
                req.Nodes is null || req.Nodes.Count == 0)
            {
                return BadRequest("Invalid payload.");
            }

            // Normalize username before choosing the SSH default.
            var userTrim = string.IsNullOrWhiteSpace(req.Username) ? "root@pam" : req.Username.Trim();
            bool rootLogin = ProxmoxSshEnrollment.IsRootApiLogin(userTrim);
            string sshMode = req.SshMode ?? (rootLogin ? "generate" : "import");
            if (!rootLogin && (sshMode is "generate" or "password"))
                return BadRequest(ProxmoxSshEnrollment.GenerationRequiresRootHint);
            if (sshMode is not ("generate" or "import" or "password") ||
                (sshMode == "import" && string.IsNullOrWhiteSpace(req.SshPrivateKey)))
                return BadRequest("Select an SSH authentication method and provide a private key when importing.");

            string? sourceAddress = null;
            if (sshMode == "generate")
            {
                try { sourceAddress = ProxmoxSshAccess.NormalizeSourceAddress(req.SshSourceAddress); }
                catch (InvalidOperationException ex) { return BadRequest(ex.Message); }
            }

            // Enforce single-cluster mode
            var existingCount = await _context.ProxmoxClusters.CountAsync(ct);
            if (existingCount > 0)
                return BadRequest("A cluster is already configured.");

            // Pick a seed host and verify credentials before persisting anything
            var firstNode = req.Nodes.First();
            var seedHost = !string.IsNullOrWhiteSpace(firstNode.HostAddress)
                ? firstNode.HostAddress
                : firstNode.Ip;

            var verify = await _clusterDiscovery.VerifyAsync(
                seedHost,
                userTrim,
                req.Password,
                log: null,
                ct: ct);

            if (!verify.Success)
            {
                return BadRequest("Verification against seed node failed: " +
                                  (verify.Error ?? "Unknown error"));
            }

            // Create cluster with API token defaults enabled
            var cluster = new ProxmoxCluster
            {
                Name = req.ClusterName.Trim(),
                Username = userTrim,
                PasswordHash = _encryptionService.Encrypt(req.Password),

                // removed: LastStatus / LastChecked
                UseApiToken = true,
                ApiTokenId = $"{userTrim}!bareprox",
                ApiTokenLifetimeDays = 180,
                ApiTokenRenewBeforeMinutes = 10080
            };

            // Build the selected host list before persisting the cluster.
            var hosts = req.Nodes
                .Where(n => !string.IsNullOrWhiteSpace(n.Ip))
                .Select(n => new ProxmoxHost
                {
                    ClusterId = cluster.Id,
                    Hostname = string.IsNullOrWhiteSpace(n.NodeName)
                        ? (string.IsNullOrWhiteSpace(n.HostAddress) ? n.Ip : n.HostAddress)
                        : n.NodeName,
                    HostAddress = string.IsNullOrWhiteSpace(n.HostAddress) ? n.Ip : n.HostAddress
                })
                .ToList();

            if (hosts.Count == 0)
                return BadRequest("No usable nodes after validation.");

            ProxmoxSshAccess.Credential? importedKey = null;
            if (sshMode == "import")
            {
                try
                {
                    importedKey = ProxmoxSshAccess.Prepare(req.SshPrivateKey, req.SshPassphrase);
                    foreach (var host in hosts)
                        host.SshHostFingerprint = await ProxmoxSshEnrollment.VerifyNodeAsync(host,
                            ProxmoxSshAccess.Key(host.HostAddress, importedKey, null), ct, requireRoot: true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception)
                {
                    return BadRequest("The imported root SSH key could not verify every selected host. No cluster was saved.");
                }
            }

            await using (var tx = await _context.Database.BeginTransactionAsync(ct))
            {
                _context.ProxmoxClusters.Add(cluster);
                await _context.SaveChangesAsync(ct);
                foreach (var host in hosts) host.ClusterId = cluster.Id;
                if (importedKey != null)
                    ProxmoxSshEnrollment.ActivateVerifiedKey(cluster, importedKey, _encryptionService);
                _context.ProxmoxHosts.AddRange(hosts);
                await _context.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }

            // Write initial status to Query DB after committing verified configuration.
            await UpsertClusterStatusAsync(cluster.Id, cluster.Name, "configured", null, DateTime.UtcNow, ct);

            // Auto-authenticate discovered cluster (will create/rotate token when UseApiToken = true)
            var success = await _proxmoxAuthenticator.AuthenticateAndStoreTokenCidAsync(cluster.Id, ct);

            if (success)
            {
                // Immediate health check to populate status fields
                await _collector.RunProxmoxClusterStatusCheckAsync(ct);
            }

            string sshMessage = importedKey != null
                ? "Imported root SSH key verified on every configured host and selected."
                : "Password SSH authentication selected.";
            if (importedKey == null)
            {
                await MigrationQueueControlGate.Sync.WaitAsync(ct);
                try
                {
                    // Reload after token authentication; do not overwrite its fields.
                    _context.ChangeTracker.Clear();
                    var saved = await _context.ProxmoxClusters.Include(c => c.Hosts)
                        .SingleAsync(c => c.Id == cluster.Id, ct);
                    sshMessage = await ProxmoxSshEnrollment.ConfigureAsync(_context, saved,
                        _encryptionService, sshMode, req.SshPrivateKey, req.SshPassphrase, ct, sourceAddress);
                }
                finally { MigrationQueueControlGate.Sync.Release(); }
            }
            TempData["Message"] =
                (success
                    ? $"Cluster \"{cluster.Name}\" discovered, added with {hosts.Count} host(s), and authenticated."
                    : $"Cluster \"{cluster.Name}\" discovered and added with {hosts.Count} host(s), but authentication failed. Please verify credentials.")
                + " " + sshMessage;

            return Ok(new { clusterId = cluster.Id, authenticated = success });
        }



        private async Task<SelectStorageViewModel> BuildStorageViewAsync(int clusterId, CancellationToken ct)
        {
            var cluster = await _context.ProxmoxClusters
                .Include(c => c.Hosts)
                .FirstOrDefaultAsync(c => c.Id == clusterId, ct);

            if (cluster == null)
            {
                return new SelectStorageViewModel
                {
                    ClusterId = clusterId,
                    StorageList = new List<ProxmoxStorageDto>()
                };
            }

            var allNfsStorage = await _proxmoxService.GetNfsStorageAsync(cluster, ct);

            var selectedIds = await _context.Set<ProxSelectedStorage>()
                .Where(s => s.ClusterId == clusterId)
                .Select(s => s.StorageIdentifier)
                .ToHashSetAsync(StringComparer.OrdinalIgnoreCase, ct);

            var storageList = allNfsStorage.Select(s => new ProxmoxStorageDto
            {
                Id = s.Storage,
                Storage = s.Storage,
                Type = s.Type,
                Path = s.Path,
                Node = s.Node,
                IsSelected = selectedIds.Contains(s.Storage)
            }).ToList();

            return new SelectStorageViewModel
            {
                ClusterId = clusterId,
                StorageList = storageList,
                LockedStorageIds = await GetLockedProxmoxStorageIdsAsync(clusterId, ct)
            };
        }

        // =====================================================================
        // NETAPP
        // =====================================================================

        [HttpGet]
        public async Task<IActionResult> NetappHub(int? selectedId = null, CancellationToken ct = default)
        {
            var list = await _context.NetappControllers.ToListAsync(ct);
            NetappController? selected = selectedId.HasValue
                ? list.FirstOrDefault(x => x.Id == selectedId.Value)
                : null;

            var vm = new NetappHubViewModel
            {
                Controllers = list,
                Selected = selected,
                ControllerDeletionBlockReason = selected == null ? null : await GetNetappDeletionBlockReasonAsync(selected.Id, ct),
                SelectedId = selectedId,
                Message = TempData["Message"] as string
            };

            return View(vm);
        }

        private async Task<Guid?> ReadNetappClusterUuidAsync(NetappController controller, CancellationToken ct)
        {
            try
            {
                using var client = _netappAuthService.CreateAuthenticatedClient(controller, out var baseUrl);
                return await NetappClusterIdentity.ReadAsync(client, baseUrl, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        }

        // The caller holds a serializable MainDB transaction. An explicit
        // primary choice replaces the old primary; a sole primary cannot be
        // unchecked without selecting a replacement first.
        private async Task<bool> SetNetappPrimaryAsync(NetappController controller, bool primary, CancellationToken ct)
        {
            var others = await _context.NetappControllers.Where(x => x.Id != controller.Id)
                .OrderBy(x => x.Id).ToListAsync(ct);
            var prior = others.FirstOrDefault(x => x.IsPrimary);
            if (!primary && controller.IsPrimary && prior == null && others.Count != 0)
                return false;
            var chosen = primary || prior == null ? controller : prior;
            controller.IsPrimary = ReferenceEquals(controller, chosen);
            foreach (var other in others) other.IsPrimary = ReferenceEquals(other, chosen);
            return true;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(
            [FromForm] string Hostname,
            [FromForm] string IpAddress,
            [FromForm] bool IsPrimary,
            [FromForm] string Username,
            [FromForm] string PasswordHash,
            CancellationToken ct)
        {
            var controller = new NetappController
            {
                Hostname = (Hostname ?? "").Trim(),
                IpAddress = (IpAddress ?? "").Trim(),
                Username = (Username ?? "").Trim(),
                PasswordHash = _encryptionService.Encrypt(PasswordHash ?? "")
            };
            if (!ModelState.IsValid || string.IsNullOrWhiteSpace(controller.Hostname) ||
                string.IsNullOrWhiteSpace(controller.IpAddress) || string.IsNullOrWhiteSpace(controller.Username) ||
                string.IsNullOrWhiteSpace(PasswordHash))
            {
                TempData["Message"] = "Enter a controller name, address and credentials.";
                return RedirectToAction(nameof(NetappHub));
            }
            var uuid = await ReadNetappClusterUuidAsync(controller, ct);
            if (!uuid.HasValue)
            {
                TempData["Message"] = "Authentication or cluster identity check failed.";
                return RedirectToAction(nameof(NetappHub));
            }
            controller.ClusterUuid = uuid.Value.ToString("D");
            await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            await SetNetappPrimaryAsync(controller, IsPrimary, ct);
            _context.Add(controller);
            await _context.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            TempData["Message"] = $"Controller \"{controller.Hostname}\" added.";
            return RedirectToAction(nameof(NetappHub), new { selectedId = controller.Id });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(
            int id,
            string Hostname,
            string IpAddress,
            bool IsPrimary,
            string Username,
            string PasswordHash,
            CancellationToken ct)
        {
            IActionResult Reject(string message)
            {
                TempData["Message"] = message;
                return RedirectToAction(nameof(NetappHub), new { selectedId = id, tab = "edit" });
            }

            Hostname = (Hostname ?? "").Trim();
            IpAddress = (IpAddress ?? "").Trim();
            Username = (Username ?? "").Trim();
            if (string.IsNullOrWhiteSpace(Hostname) || string.IsNullOrWhiteSpace(IpAddress) ||
                string.IsNullOrWhiteSpace(Username))
                return Reject("Enter a controller name, address and username.");

            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
                var existing = await _context.NetappControllers.FindAsync(id, ct);
                if (existing == null) return RedirectToAction(nameof(NetappHub));
                var changed = !string.Equals(existing.IpAddress, IpAddress, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(existing.Username, Username, StringComparison.Ordinal) ||
                    !string.IsNullOrWhiteSpace(PasswordHash);
                if (changed)
                {
                    var candidate = new NetappController
                    {
                        Id = id, Hostname = Hostname, IpAddress = IpAddress, Username = Username,
                        PasswordHash = string.IsNullOrWhiteSpace(PasswordHash) ? existing.PasswordHash : _encryptionService.Encrypt(PasswordHash)
                    };
                    var proposedUuid = await ReadNetappClusterUuidAsync(candidate, ct);
                    if (!proposedUuid.HasValue)
                        return Reject("Authentication or cluster identity check failed. Changes were not saved.");

                    var volumeIds = _context.SelectedNetappVolumes.Where(v => v.NetappControllerId == id).Select(v => v.Id);
                    var dependent = await volumeIds.AnyAsync(ct) ||
                        await _context.BackupRecords.AnyAsync(x => x.ControllerId == id ||
                            (x.SelectedNetappVolumeId.HasValue && volumeIds.Contains(x.SelectedNetappVolumeId.Value)), ct) ||
                        await _context.BackupSchedules.AnyAsync(x => x.ControllerId == id ||
                            (x.SelectedNetappVolumeId.HasValue && volumeIds.Contains(x.SelectedNetappVolumeId.Value)), ct) ||
                        await _context.SnapMirrorRelations.AnyAsync(x => x.SourceControllerId == id || x.DestinationControllerId == id, ct);
                    if (dependent)
                    {
                        Guid? priorUuid = Guid.TryParse(existing.ClusterUuid, out var saved) && saved != Guid.Empty
                            ? saved : await ReadNetappClusterUuidAsync(existing, ct);
                        if (!priorUuid.HasValue)
                            return Reject("The original cluster identity is unknown. The old address must be reachable once to verify and save its identity. Changes were not saved.");
                        if (priorUuid.Value != proposedUuid.Value)
                            return Reject("This address belongs to a different ONTAP cluster. Existing storage or backup references prevent changing it.");
                    }
                    existing.ClusterUuid = proposedUuid.Value.ToString("D");
                    existing.PasswordHash = candidate.PasswordHash;
                }

                if (!await SetNetappPrimaryAsync(existing, IsPrimary, ct))
                    return Reject("Select another primary controller before clearing this one.");
                existing.Hostname = Hostname;
                existing.IpAddress = IpAddress;
                existing.Username = Username;

                await _context.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return Reject($"Controller \"{existing.Hostname}\" saved.");
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        private async Task<string?> GetNetappDeletionBlockReasonAsync(int controllerId, CancellationToken ct)
        {
            if (await _features.IsEnabledAsync(FF_Experimental, ct) ||
                await _features.IsEnabledAsync(FeatureService.MigrationResetPendingKey, ct))
                return "Cannot delete the controller while Migration is enabled or its reset is incomplete. Turn Migration off first.";

            // Deselected volumes remain as disabled rows for historical backup references.
            // Active selections (including legacy null Disabled flags) must be deselected explicitly.
            var volumes = _context.SelectedNetappVolumes.Where(v => v.NetappControllerId == controllerId);
            if (await volumes.AnyAsync(v => v.Disabled != true, ct))
                return "Cannot delete the controller while storage volumes are selected. Deselect the volumes first.";

            // Historical records must not lose their controller or disabled volume references.
            var volumeIds = volumes.Select(v => v.Id);
            if (await _context.BackupRecords.AnyAsync(b => b.ControllerId == controllerId ||
                    (b.SelectedNetappVolumeId.HasValue && volumeIds.Contains(b.SelectedNetappVolumeId.Value)), ct) ||
                await _context.BackupSchedules.AnyAsync(s => s.ControllerId == controllerId ||
                    (s.SelectedNetappVolumeId.HasValue && volumeIds.Contains(s.SelectedNetappVolumeId.Value)), ct))
                return "Cannot delete the controller while backup records or schedules reference it.";

            return null;
        }

        [HttpPost, ValidateAntiForgeryToken, ActionName("Delete")]
        public async Task<IActionResult> DeleteConfirmed(int id, CancellationToken ct)
        {
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
                var controller = await _context.NetappControllers.FirstOrDefaultAsync(c => c.Id == id, ct);
                if (controller == null) return NotFound();

                var blocked = await GetNetappDeletionBlockReasonAsync(id, ct);
                if (blocked != null) return Conflict(blocked);

                var snapMirrorRelations = await _context.SnapMirrorRelations
                    .Where(r => r.SourceControllerId == id || r.DestinationControllerId == id)
                    .ToListAsync(ct);
                if (snapMirrorRelations.Count > 0)
                    _context.SnapMirrorRelations.RemoveRange(snapMirrorRelations);

                var selectedVolumes = await _context.SelectedNetappVolumes
                    .Where(v => v.NetappControllerId == id)
                    .ToListAsync(ct);
                if (selectedVolumes.Count > 0)
                    _context.SelectedNetappVolumes.RemoveRange(selectedVolumes);

                _context.NetappControllers.Remove(controller);
                await _context.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);

                TempData["Message"] = $"Controller \"{controller.Hostname}\" deleted.";
                return Ok();
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        [HttpGet]
        public async Task<IActionResult> GetVolumesTree(int storageId, CancellationToken ct)
        {
            try
            {
                var controller = await _context.NetappControllers
                    .FirstOrDefaultAsync(c => c.Id == storageId, ct);
                if (controller == null) return NotFound("Controller not found");

                var svms = await _netappVolumeService.GetVserversAndVolumesAsync(controller.Id, ct);
                if (svms == null || !svms.Any())
                    return NotFound("No volume data found for this controller");

                var tracked = await _context.SelectedNetappVolumes
                    .Where(v => v.NetappControllerId == storageId)
                    .ToListAsync(ct);

                static bool Matches(SelectedNetappVolumes s, string? uuid, string? volName, string? mountIp) =>
                    string.Equals(s.Uuid, uuid, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(s.VolumeName, volName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(s.MountIp, mountIp, StringComparison.OrdinalIgnoreCase);

                var treeDto = new NetappControllerTreeDto
                {
                    ControllerName = controller.Hostname,
                    Svms = svms.Select(svm => new NetappSvmDto
                    {
                        Name = svm.Name,
                        Volumes = svm.Volumes.Select(vol =>
                        {
                            var row = tracked.FirstOrDefault(s => Matches(s, vol.Uuid, vol.VolumeName, vol.MountIp));
                            var isSelected = row != null && row.Disabled != true;

                            return new NetappVolumeDto
                            {
                                VolumeName = vol.VolumeName,
                                Uuid = vol.Uuid,
                                MountIp = vol.MountIp,
                                ClusterId = vol.ClusterId,
                                IsSelected = isSelected,
                            };
                        }).ToList()
                    }).ToList()
                };

                return PartialView("_VolumesTreePartial", treeDto);
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"Internal server error: {ex.Message}");
            }
        }

        [HttpGet]
        public async Task<IActionResult> GetSelectedNetappVolumes(int controllerId, CancellationToken ct)
        {
            var uuids = await _context.SelectedNetappVolumes
                .Where(v => v.NetappControllerId == controllerId && v.Disabled != true)
                .Select(v => v.Uuid)
                .Where(u => u != null)
                .Distinct()
                .ToListAsync(ct);

            return Json(uuids);
        }

        private async Task<HashSet<int>> GetLockedNetappVolumeIdsAsync(int controllerId, CancellationToken ct)
        {
            var volumes = await _context.SelectedNetappVolumes.AsNoTracking()
                .Where(v => v.NetappControllerId == controllerId).ToListAsync(ct);
            var ids = volumes.Select(v => v.Id).ToArray();
            var schedules = await _context.BackupSchedules.AsNoTracking()
                .Where(x => x.ControllerId == controllerId || (x.SelectedNetappVolumeId.HasValue && ids.Contains(x.SelectedNetappVolumeId.Value)))
                .Select(x => new { x.SelectedNetappVolumeId, x.VolumeUuid, x.StorageName, x.ControllerId }).ToListAsync(ct);
            var backups = await _context.BackupRecords.AsNoTracking()
                .Where(x => x.ControllerId == controllerId || (x.SelectedNetappVolumeId.HasValue && ids.Contains(x.SelectedNetappVolumeId.Value)))
                .Select(x => new { x.SelectedNetappVolumeId, x.VolumeUuid, x.StorageName, x.ControllerId }).Distinct().ToListAsync(ct);
            var references = schedules.Concat(backups).ToArray();
            var locked = volumes.Where(v => references.Any(r =>
                r.SelectedNetappVolumeId == v.Id || r.ControllerId == controllerId &&
                ((!string.IsNullOrWhiteSpace(r.VolumeUuid) && string.Equals(r.VolumeUuid, v.Uuid, StringComparison.OrdinalIgnoreCase)) ||
                 string.Equals(r.StorageName, v.VolumeName, StringComparison.OrdinalIgnoreCase))))
                .Select(v => v.Id).ToHashSet();

            var routing = HttpContext.RequestServices.GetRequiredService<MigrationStoreRoutingState>();
            if (routing.IsUnavailable)
                return ids.ToHashSet(); // Cannot prove absence of migration references.
            var migrationDb = HttpContext.RequestServices.GetRequiredService<MigrationStoreDbContext>().Db;
            locked.UnionWith(await migrationDb.Set<MigrationSelection>().AsNoTracking()
                .Where(x => x.SelectedNetappVolumeId.HasValue && ids.Contains(x.SelectedNetappVolumeId.Value))
                .Select(x => x.SelectedNetappVolumeId!.Value).ToListAsync(ct));
            locked.UnionWith(await migrationDb.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => x.SelectedNetappVolumeIdAtQueue.HasValue && ids.Contains(x.SelectedNetappVolumeIdAtQueue.Value))
                .Select(x => x.SelectedNetappVolumeIdAtQueue!.Value).ToListAsync(ct));
            return locked;
        }

        private async Task<HashSet<string>> GetLockedProxmoxStorageIdsAsync(int clusterId, CancellationToken ct)
        {
            var locked = new HashSet<string>(await _context.BackupSchedules.AsNoTracking()
                .Where(x => x.ClusterId == clusterId).Select(x => x.StorageName).ToListAsync(ct),
                StringComparer.OrdinalIgnoreCase);
            // Backup records contain the ONTAP volume name; the backup job
            // stores the Proxmox datastore identifier. Keep legacy name fallback.
            var backupStorages = await _context.BackupRecords.AsNoTracking()
                .Select(x => x.Job.Type == "Backup" && x.Job.RelatedVm != null && x.Job.RelatedVm != ""
                    ? x.Job.RelatedVm : x.StorageName).Distinct().ToListAsync(ct);
            locked.UnionWith(backupStorages);
            var routing = HttpContext.RequestServices.GetRequiredService<MigrationStoreRoutingState>();
            if (routing.IsUnavailable)
            {
                locked.UnionWith(await _context.SelectedStorages.AsNoTracking()
                    .Where(x => x.ClusterId == clusterId).Select(x => x.StorageIdentifier).ToListAsync(ct));
                return locked;
            }
            var migrationDb = HttpContext.RequestServices.GetRequiredService<MigrationStoreDbContext>().Db;
            locked.UnionWith(await migrationDb.Set<MigrationSelection>().AsNoTracking()
                .Where(x => x.ClusterId == clusterId).Select(x => x.StorageIdentifier).ToListAsync(ct));
            locked.UnionWith(await migrationDb.Set<MigrationQueueItem>().AsNoTracking()
                .Where(x => (x.ClusterIdAtQueue == clusterId || x.ClusterIdAtQueue == null) && x.StorageIdentifierAtQueue != null)
                .Select(x => x.StorageIdentifierAtQueue!).ToListAsync(ct));
            return locked;
        }

        [HttpGet]
        public async Task<IActionResult> GetInUseSelectedVolumeUuids(int controllerId, CancellationToken ct)
        {
            var ids = (await GetLockedNetappVolumeIdsAsync(controllerId, ct)).ToArray();
            return Json(await _context.SelectedNetappVolumes.AsNoTracking()
                .Where(v => v.NetappControllerId == controllerId && ids.Contains(v.Id) && v.Disabled != true)
                .Select(v => v.Uuid).Distinct().ToListAsync(ct));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SaveSelectedStorage(SelectStorageViewModel model, CancellationToken ct)
        {
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
                if (!await _context.ProxmoxClusters.AnyAsync(x => x.Id == model.ClusterId, ct))
                    return NotFound();
                var existing = await _context.SelectedStorages
                    .Where(s => s.ClusterId == model.ClusterId)
                    .ToListAsync(ct);

                var selectedSet = new HashSet<string>(
                    model.SelectedStorageIds ?? new List<string>(),
                    StringComparer.OrdinalIgnoreCase);

                var toRemove = existing.Where(e => !selectedSet.Contains(e.StorageIdentifier)).ToList();
                var locked = await GetLockedProxmoxStorageIdsAsync(model.ClusterId, ct);
                var blocked = toRemove.Where(x => locked.Contains(x.StorageIdentifier)).Select(x => x.StorageIdentifier).ToArray();
                if (blocked.Length != 0)
                {
                    TempData["Message"] = "Cannot deselect storage used by migration or backups: " + string.Join(", ", blocked);
                    return RedirectToAction(nameof(ProxmoxHub), new { selectedId = model.ClusterId, tab = "storage" });
                }
                _context.SelectedStorages.RemoveRange(toRemove);

                var existingSet = existing
                    .Select(e => e.StorageIdentifier)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var toAdd = selectedSet
                    .Where(id => !existingSet.Contains(id))
                    .Select(id => new ProxSelectedStorage
                    {
                        ClusterId = model.ClusterId,
                        StorageIdentifier = id
                    });

                _context.SelectedStorages.AddRange(toAdd);
                await _context.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);

                _ = Task.Run(async () =>
                {
                    using var linked = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    try
                    {
                        await _collector.RunProxmoxClusterStatusCheckAsync(linked.Token);
                        await _collector.RunInventoryVmSideAsync(linked.Token);
                        await _collector.RunInventoryInfraSideAsync(linked.Token);
                    }
                    catch { /* swallow/log */ }
                });

                TempData["Message"] = "Selected storage updated.";
                return RedirectToAction(nameof(ProxmoxHub), new { selectedId = model.ClusterId, tab = "storage" });
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SaveNetappSelectedVolumes(
            [FromBody] SaveNetappSelectedVolumesRequest request,
            CancellationToken ct)
        {
            await MigrationQueueControlGate.Sync.WaitAsync(ct);
            try
            {
                if (request == null)
                    return BadRequest("Missing request body.");

                var controllerId = request.NetappControllerId;
                var volumes = request.Volumes ?? new();

                if (controllerId <= 0)
                    return BadRequest("Missing controller id.");

                await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
                if (!await _context.NetappControllers.AnyAsync(x => x.Id == controllerId, ct))
                    return NotFound();
                var existing = await _context.SelectedNetappVolumes
                    .Where(v => v.NetappControllerId == controllerId)
                    .ToListAsync(ct);

                static string Normalize(string? value) =>
                    (value ?? "").Trim().ToLowerInvariant();

                static string Key(string? uuid, string? vol, string? ip) =>
                    $"{Normalize(uuid)}||{Normalize(vol)}||{Normalize(ip)}";

                var existingByKey = existing
                    .GroupBy(e => Key(e.Uuid, e.VolumeName, e.MountIp))
                    .ToDictionary(g => g.Key, g => g.First());

                var incomingKeys = volumes
                    .Select(v => Key(v.Uuid, v.VolumeName, v.MountIp))
                    .ToHashSet();

                var locked = await GetLockedNetappVolumeIdsAsync(controllerId, ct);
                var blocked = existing.Where(e => e.Disabled != true && locked.Contains(e.Id) &&
                    !incomingKeys.Contains(Key(e.Uuid, e.VolumeName, e.MountIp))).Select(e => e.VolumeName).Distinct().ToArray();
                if (blocked.Length != 0)
                    return Conflict("Cannot deselect volumes used by migration or backups: " + string.Join(", ", blocked));

                foreach (var v in volumes)
                {
                    var k = Key(v.Uuid, v.VolumeName, v.MountIp);

                    if (existingByKey.TryGetValue(k, out var row))
                    {
                        row.Disabled = false;
                        row.Vserver = v.Vserver;
                        row.VolumeName = v.VolumeName;
                        row.Uuid = v.Uuid;
                        row.MountIp = v.MountIp;
                        row.NetappControllerId = controllerId;
                    }
                    else
                    {
                        _context.SelectedNetappVolumes.Add(new SelectedNetappVolumes
                        {
                            Vserver = v.Vserver,
                            VolumeName = v.VolumeName,
                            Uuid = v.Uuid,
                            MountIp = v.MountIp,
                            NetappControllerId = controllerId,
                            Disabled = false
                        });
                    }
                }

                foreach (var e in existing)
                {
                    var k = Key(e.Uuid, e.VolumeName, e.MountIp);

                    if (!incomingKeys.Contains(k) && e.Disabled != true)
                        e.Disabled = true;
                }

                await _context.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                await _netappVolumeService.UpdateAllSelectedVolumesAsync(ct);

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _collector.RunInventoryInfraSideAsync(CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Inventory refresh after a selected storage update failed.");
                    }
                });

                TempData["Message"] = "Selected storage updated. Refresh started…";

                return Ok();
            }
            finally { MigrationQueueControlGate.Sync.Release(); }
        }

        // =====================================================================
        // EMAIL: Save + Test
        // =====================================================================

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> SaveEmailSettings(
            [Bind(Prefix = "Email")] EmailSettingsViewModel vm,
            CancellationToken ct)
        {
            var sec = (vm.SecurityMode ?? "StartTls").Trim();
            var port = vm.SmtpPort > 0
                ? vm.SmtpPort
                : (sec.Equals("SslTls", StringComparison.OrdinalIgnoreCase) ? 465
                   : sec.Equals("StartTls", StringComparison.OrdinalIgnoreCase) ? 587
                   : 25);

            var noAuth = sec.Equals("None", StringComparison.OrdinalIgnoreCase)
                         && port == 25
                         && string.IsNullOrWhiteSpace(vm.Username);

            if (vm.Enabled && string.IsNullOrWhiteSpace(vm.SmtpHost))
                ModelState.AddModelError("Email.SmtpHost", "SMTP Server is required.");

            var authRequired = vm.Enabled && !noAuth;
            var existing = await _context.EmailSettings.AsNoTracking()
                .FirstAsync(e => e.Id == 1, ct);

            if (authRequired && string.IsNullOrWhiteSpace(vm.Username))
                ModelState.AddModelError("Email.Username",
                    "Username is required unless using Security=None on port 25.");

            if (authRequired &&
                string.IsNullOrWhiteSpace(vm.Password) &&
                string.IsNullOrWhiteSpace(existing.ProtectedPassword))
            {
                ModelState.AddModelError("Email.Password",
                    "Password (or an already saved password) is required when authentication is used.");
            }

            if (!ModelState.IsValid)
            {
                TempData["Error"] = "Fix the highlighted errors.";
                return RedirectToAction(nameof(Config));
            }

            var s = await _context.EmailSettings.FirstAsync(e => e.Id == 1, ct);

            s.Enabled = vm.Enabled;
            s.SmtpHost = string.IsNullOrWhiteSpace(vm.SmtpHost) ? null : vm.SmtpHost.Trim();
            s.SmtpPort = port;
            s.SecurityMode = string.IsNullOrWhiteSpace(sec) ? "StartTls" : sec;

            if (noAuth)
            {
                s.Username = null;
                s.ProtectedPassword = null;
            }
            else
            {
                s.Username = string.IsNullOrWhiteSpace(vm.Username) ? null : vm.Username.Trim();
                if (!string.IsNullOrWhiteSpace(vm.Password))
                    s.ProtectedPassword = _protector.Protect(vm.Password);
            }

            s.From = string.IsNullOrWhiteSpace(vm.From) ? null : vm.From.Trim();
            s.DefaultRecipients = string.IsNullOrWhiteSpace(vm.DefaultRecipients)
                ? null
                : vm.DefaultRecipients.Trim();

            s.OnBackupSuccess = vm.OnBackupSuccess;
            s.BackupNotificationSeverity = vm.BackupNotificationSeverity;
            s.OnBackupFailure = vm.BackupNotificationSeverity != BackupNotificationSeverity.None;
            s.OnRestoreSuccess = vm.OnRestoreSuccess;
            s.OnRestoreFailure = vm.OnRestoreFailure;
            s.OnWarnings = vm.OnWarnings;
            s.AlertTopics = SystemAlertTopics.Write(vm.AlertTopics);
            s.MinSeverity = vm.MinSeverity;

            await _context.SaveChangesAsync(ct);
            TempData["Success"] = "Email settings saved.";
            return RedirectToAction(nameof(Config));
        }

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> SendTestEmail(string to, CancellationToken ct)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(to))
                    throw new InvalidOperationException("Please provide a recipient email.");

                var html =
                    $@"<p>This is a test email from <b>BareProx</b> at {DateTime.UtcNow:u} (UTC).</p>
                       <p>If you received this, SMTP settings work.</p>";

                await _email.SendAsync(to.Trim(), "BareProx test email", html, ct);
                TempData["Success"] = $"Test email sent to {to}.";
            }
            catch (Exception ex)
            {
                TempData["Error"] = $"Failed to send test email: {ex.Message}";
            }

            return RedirectToAction(nameof(Config));
        }


        private async Task UpsertClusterStatusAsync(
    int clusterId,
    string? clusterName,
    string lastStatus,
    string? lastStatusMessage,
    DateTime utcNow,
    CancellationToken ct)
        {
            await using var q = await _qdb.CreateAsync(ct);
            var row = await q.InventoryClusterStatuses
                .FirstOrDefaultAsync(x => x.ClusterId == clusterId, ct);

            if (row is null)
            {
                row = new InventoryClusterStatus
                {
                    ClusterId = clusterId,
                    ClusterName = clusterName,
                    HasQuorum = false,
                    OnlineHostCount = 0,
                    TotalHostCount = 0,
                    LastStatus = lastStatus,
                    LastStatusMessage = lastStatusMessage,
                    LastCheckedUtc = utcNow
                };
                q.InventoryClusterStatuses.Add(row);
            }
            else
            {
                row.ClusterName = clusterName ?? row.ClusterName;
                row.LastStatus = lastStatus;
                row.LastStatusMessage = lastStatusMessage;
                row.LastCheckedUtc = utcNow;
            }

            await q.SaveChangesAsync(ct);
        }

        private async Task RemoveClusterStatusAsync(int clusterId, CancellationToken ct)
        {
            await using var q = await _qdb.CreateAsync(ct);
            var row = await q.InventoryClusterStatuses
                .FirstOrDefaultAsync(x => x.ClusterId == clusterId, ct);
            if (row != null)
            {
                q.InventoryClusterStatuses.Remove(row);
                await q.SaveChangesAsync(ct);
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SaveBackupThrottles(
    [FromForm][Bind(Prefix = "BackupThrottles")] BackupThrottlesOptions backupThrottles,
    string? pane)
        {
            // clamp defensively (mirror your ValidateOnStart rules)
            backupThrottles.MaxParallelVmStatus = Math.Max(1, backupThrottles.MaxParallelVmStatus);
            backupThrottles.MaxParallelProxmoxSnapshotCreates = Math.Max(1, backupThrottles.MaxParallelProxmoxSnapshotCreates);
            backupThrottles.MaxParallelProxmoxSnapshotDeletes = Math.Max(1, backupThrottles.MaxParallelProxmoxSnapshotDeletes);
            backupThrottles.MaxParallelPerNodeSnapshotCreate = Math.Max(1, backupThrottles.MaxParallelPerNodeSnapshotCreate);
            backupThrottles.MaxParallelPerNodeSnapshotDelete = Math.Max(1, backupThrottles.MaxParallelPerNodeSnapshotDelete);
            backupThrottles.ProxmoxSnapshotWaitTimeoutMinutes = Math.Max(1, backupThrottles.ProxmoxSnapshotWaitTimeoutMinutes);
            backupThrottles.CleanupBudgetMinutes = Math.Max(1, backupThrottles.CleanupBudgetMinutes);
            backupThrottles.OntapCloneWaitTimeoutMinutes = Math.Clamp(backupThrottles.OntapCloneWaitTimeoutMinutes, 1, 71582);
            backupThrottles.DelayBetweenDeletesMs = Math.Max(0, backupThrottles.DelayBetweenDeletesMs);

            var appSettingsPath = Path.Combine("/config", "appsettings.json");
            var json = System.IO.File.Exists(appSettingsPath) ? System.IO.File.ReadAllText(appSettingsPath) : "{}";
            var root = JObject.Parse(json);

            root["BackupThrottles"] = JObject.FromObject(backupThrottles);

            var tmp = appSettingsPath + ".tmp";
            System.IO.File.WriteAllText(tmp, root.ToString(Newtonsoft.Json.Formatting.Indented));
            System.IO.File.Copy(tmp, appSettingsPath, overwrite: true);
            System.IO.File.Delete(tmp);

            TempData["Success"] = "Backup settings saved.";
            return RedirectToAction(nameof(Config), new { pane = pane ?? "advanced" });
        }



    }


}
