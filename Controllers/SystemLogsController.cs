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

using BareProx.Services.Logging;
using BareProx.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Serilog.Events;

namespace BareProx.Controllers;

[Authorize]
[Route("Settings/Logs")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SystemLogsController(SystemLogSettings settings, LiveSystemLog log,
    OperatorAuditTrail audit, ILogger<SystemLogsController> logger) : Controller
{
    [HttpGet("")]
    public IActionResult Index() => View(settings.Current);

    [HttpGet("Live")]
    public IActionResult Live(Guid? instance, long after = 0, string? minimumLevel = null,
        string? source = null, string? category = null, string? search = null)
    {
        if (!ModelState.IsValid || after < 0 || source?.Length > 512 ||
            category?.Length > 32 || search?.Length > 160 ||
            !SystemLogSettings.TryParseLevel(minimumLevel ?? settings.Current.MinimumLevel, out var level))
            return BadRequest();

        return Ok(log.Read(instance, after, level, source, category, search?.Trim()));
    }

    [HttpGet("Audit")]
    public async Task<IActionResult> Audit(string? search, long? before, CancellationToken ct)
    {
        if (!ModelState.IsValid || before is <= 0) return BadRequest();
        var page = await audit.ReadAsync(search, before, ct);
        if (page.Unavailable) Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return View(page);
    }

    [HttpPost("Settings")]
    [ValidateAntiForgeryToken]
    public IActionResult SaveSettings([FromForm] string? minimumLevel,
        [FromForm] bool includeExceptionStackTraces = false, [FromForm] string? outputMinimumLevel = null)
    {
        OperatorAuditTrail.SetOutcome(HttpContext, "Rejected");
        var outputLevel = default(LogEventLevel);
        if (!ModelState.IsValid || !SystemLogSettings.TryParseLevel(minimumLevel, out var level) ||
            (outputMinimumLevel is not null && !SystemLogSettings.TryParseLevel(outputMinimumLevel, out outputLevel)))
        {
            TempData["SystemLogError"] = "Choose valid default log and viewer levels.";
            return RedirectToAction(nameof(Index));
        }

        try
        {
            settings.Save(level, includeExceptionStackTraces, outputMinimumLevel is null ? null : outputLevel);
            OperatorAuditTrail.SetOutcome(HttpContext, "Completed");
            TempData["SystemLogSaved"] = "Logging settings saved.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not save system logging settings");
            TempData["SystemLogError"] = "Logging settings could not be saved. Check the configuration directory.";
        }

        return RedirectToAction(nameof(Index));
    }
}
