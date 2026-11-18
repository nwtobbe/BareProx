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

using BareProx.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace BareProx.Areas.Identity.Pages.Account;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SessionActivityModel(GuiSessionActivity activity) : PageModel
{
    public IActionResult OnGet() => ReadActivity(recordActivity: false);

    // Razor Pages validates the antiforgery token on unsafe requests.
    public IActionResult OnPost() => ReadActivity(recordActivity: true);

    private IActionResult ReadActivity(bool recordActivity)
    {
        var session = GuiSessionActivity.CurrentSession(HttpContext);
        if (session is null) return Unauthorized();
        if (!string.Equals(Request.Headers["X-BareProx-Gui-Session"].ToString(), session,
            StringComparison.Ordinal))
            return StatusCode(StatusCodes.Status409Conflict);

        var remaining = activity.Read(session, recordActivity);
        return remaining is { } valid
            ? new JsonResult(new { remainingMs = (long)valid.TotalMilliseconds })
            : Unauthorized();
    }
}
