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


using System.Net.Http;

// Services/Proxmox/Authentication/ProxmoxAuthHeaders.cs)
namespace BareProx.Services.Proxmox.Authentication
{
    internal static class ProxmoxAuthHeaders
    {
        public static void ApplyApiToken(HttpClient client, string apiTokenId, string apiTokenSecret)
        {
            // Clear any cookie/CSRF from earlier
            client.DefaultRequestHeaders.Authorization = null;
            client.DefaultRequestHeaders.Remove("Cookie");
            client.DefaultRequestHeaders.Remove("CSRFPreventionToken");

            // Tokens use this Authorization scheme (no CSRF required)
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "Authorization",
                $"PVEAPIToken={apiTokenId}={apiTokenSecret}"
            );
        }
    }
}
