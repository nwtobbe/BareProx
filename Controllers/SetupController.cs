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
using BareProx.Services;
using BareProx.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using DbConfigModel = BareProx.Models.DatabaseConfigModels;

namespace BareProx.Controllers
{
    [Route("Setup")]
    [AllowAnonymous]
    public sealed class SetupController : Controller
    {
        private static readonly SemaphoreSlim InitialAdminGate = new(1, 1);
        private readonly IEncryptionService _encryptionService;
        private readonly ILogger<SetupController> _logger;
        private readonly IServiceProvider _services;
        private readonly IHostApplicationLifetime _lifetime;
        private readonly string _configFile = Path.Combine("/config", "DatabaseConfig.json");

        // Identity services are registered only once a database configuration
        // was present at process startup. Resolve them inside Admin actions
        // so initial /Setup/Config still renders on an unconfigured instance.
        public SetupController(
            IEncryptionService encryptionService,
            ILogger<SetupController> logger,
            IServiceProvider services,
            IHostApplicationLifetime lifetime)
        {
            _encryptionService = encryptionService;
            _logger = logger;
            _services = services;
            _lifetime = lifetime;
        }

        private bool IsConfigured()
        {
            if (!System.IO.File.Exists(_configFile)) return false;
            try
            {
                var root = JObject.Parse(System.IO.File.ReadAllText(_configFile))["DatabaseConfig"];
                if (root is null) return false;
                var type = (string?)root["DbType"];
                var dbName = (string?)root["DbName"];
                if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(dbName))
                    return false;
                return string.Equals(type, "Sqlite", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(type, "SqlServer", StringComparison.OrdinalIgnoreCase) &&
                     new[] { "DbServer", "DbUser", "DbPassword" }.All(property =>
                         !string.IsNullOrWhiteSpace((string?)root[property])));
            }
            catch { return false; }
        }

        [HttpGet("Config")]
        public IActionResult Config()
        {
            if (IsConfigured())
                return View("~/Views/Setup/Restart.cshtml");

            DbConfigModel model;
            if (System.IO.File.Exists(_configFile))
            {
                var root = JObject.Parse(System.IO.File.ReadAllText(_configFile));
                model = root["DatabaseConfig"]?.ToObject<DbConfigModel>() ?? new DbConfigModel();
                if (!string.IsNullOrWhiteSpace(model.DbPassword))
                {
                    try { model.DbPassword = _encryptionService.Decrypt(model.DbPassword); }
                    catch { /* Preserve existing configured value. */ }
                }
            }
            else model = new DbConfigModel();

            return View("~/Views/Setup/Config.cshtml", model);
        }

        [HttpPost("Config"), ValidateAntiForgeryToken]
        public IActionResult Config(DbConfigModel model)
        {
            if (IsConfigured()) return Conflict("Database setup has already been completed.");
            if (model.DbType == "Sqlite")
            {
                model.DbServer = "";
                model.DbUser = "";
                model.DbPassword = "";
                ModelState.Remove(nameof(model.DbServer));
                ModelState.Remove(nameof(model.DbUser));
                ModelState.Remove(nameof(model.DbPassword));
            }

            if (!ModelState.IsValid)
                return View("~/Views/Setup/Config.cshtml", model);

            var root = System.IO.File.Exists(_configFile)
                ? JObject.Parse(System.IO.File.ReadAllText(_configFile))
                : new JObject();
            if (model.DbType == "SqlServer" && !string.IsNullOrWhiteSpace(model.DbPassword))
                model.DbPassword = _encryptionService.Encrypt(model.DbPassword);

            root["DatabaseConfig"] = JObject.FromObject(model);
            System.IO.File.WriteAllText(_configFile, root.ToString(Formatting.Indented));
            _logger.LogInformation("Initial database configuration saved; restart BareProx to initialize Identity.");
            return RedirectToAction(nameof(Restart));
        }

        [HttpGet("Restart")]
        public IActionResult Restart()
        {
            // First-run host has no Identity registration and must be restarted
            // after the persisted database settings are saved.
            if (!IsConfigured())
                return RedirectToAction(nameof(Config));
            if (_services.GetService<UserManager<IdentityUser>>() is not null)
                return RedirectToAction(nameof(Admin));
            return View("~/Views/Setup/Restart.cshtml");
        }

        [HttpPost("RestartNow"), ValidateAntiForgeryToken]
        public IActionResult RestartNow()
        {
            // Fail closed: this anonymous endpoint is usable ONLY on the
            // initial, database-unconfigured process after a valid database
            // configuration has been persisted. It is never a general-purpose
            // unauthenticated restart endpoint on a configured installation.
            if (!IsConfigured())
                return BadRequest("Save the database configuration first.");
            if (_services.GetService<UserManager<IdentityUser>>() is not null)
                return Conflict("Database and Identity have already been initialized.");

            // Stop the APPLICATION, not the host OS. The deployment/service
            // manager must be configured to start BareProx again.
            _logger.LogWarning("First-run database setup completed; operator requested BareProx application restart.");
            HttpContext.Response.OnCompleted(() =>
            {
                _lifetime.StopApplication();
                return Task.CompletedTask;
            });
            Response.Headers.CacheControl = "no-store";
            return View("~/Views/Setup/Restarting.cshtml");
        }

        [HttpGet("Admin")]
        public async Task<IActionResult> Admin(CancellationToken ct)
        {
            if (!IsConfigured())
                return RedirectToAction(nameof(Config));
            var users = _services.GetService<UserManager<IdentityUser>>();
            if (users is null)
                return View("~/Views/Setup/Restart.cshtml");

            if (await users.Users.AnyAsync(ct))
                return Redirect("/Identity/Account/Login");

            return View("~/Views/Setup/Admin.cshtml", new BootstrapAdminViewModel());
        }

        [HttpPost("Admin"), ValidateAntiForgeryToken]
        public async Task<IActionResult> Admin(BootstrapAdminViewModel model, CancellationToken ct)
        {
            if (!IsConfigured())
                return BadRequest("Configure the database before creating the first administrator.");
            var users = _services.GetService<UserManager<IdentityUser>>();
            var roles = _services.GetService<RoleManager<IdentityRole>>();
            var signIn = _services.GetService<SignInManager<IdentityUser>>();
            var db = _services.GetService<ApplicationDbContext>();
            if (users is null || roles is null || signIn is null || db is null)
                return View("~/Views/Setup/Restart.cshtml");

            await InitialAdminGate.WaitAsync(ct);
            try
            {
                if (await users.Users.AnyAsync(ct))
                    return Redirect("/Identity/Account/Login");

                if (!ModelState.IsValid)
                    return View("~/Views/Setup/Admin.cshtml", model);

                if (!await roles.RoleExistsAsync(BareProxRoles.Administrator))
                    return StatusCode(503, "RBAC roles were not initialized. Check the BareProx startup log.");

                // Serialize the initial user and role insert in the MAIN
                // Identity database, including across separate server processes.
                // A failed role grant rolls back the user creation.
                await using var tx = await db.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, ct);
                if (await users.Users.AnyAsync(ct))
                    return Redirect("/Identity/Account/Login");

                var user = new IdentityUser
                {
                    UserName = model.UserName.Trim(),
                    Email = string.IsNullOrWhiteSpace(model.Email) ? null : model.Email.Trim(),
                    EmailConfirmed = !string.IsNullOrWhiteSpace(model.Email)
                };
                var created = await users.CreateAsync(user, model.Password);
                if (!created.Succeeded)
                {
                    foreach (var error in created.Errors)
                        ModelState.AddModelError(string.Empty, error.Description);
                    return View("~/Views/Setup/Admin.cshtml", model);
                }

                var assigned = await users.AddToRoleAsync(user, BareProxRoles.Administrator);
                if (!assigned.Succeeded)
                {
                    ModelState.AddModelError(string.Empty,
                        "Could not grant Administrator role. Review the server log before retrying.");
                    return View("~/Views/Setup/Admin.cshtml", model);
                }

                await tx.CommitAsync(ct);
                await signIn.SignInAsync(user, isPersistent: false);
                _logger.LogWarning("First Administrator created through setup: {UserId}", user.Id);
                return RedirectToAction("Index", "Home");
            }
            finally { InitialAdminGate.Release(); }
        }
    }
}
