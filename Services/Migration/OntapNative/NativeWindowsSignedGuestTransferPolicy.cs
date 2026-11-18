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

namespace BareProx.Services.Migration.OntapNative;

// Signed vCenter/ESXi Guest Operations URLs are bearer capabilities, not
// authenticated API requests. The user's explicit vCenter certificate option
// applies to their HTTPS handshake, but never permits redirects or forwarding
// session credentials, cookies or API headers to the signed-URL endpoint.
internal static class NativeWindowsSignedGuestTransferPolicy
{
    internal static void Require(HttpClientHandler handler, bool allowUntrustedCertificate)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (handler.AllowAutoRedirect || handler.UseCookies ||
            handler.UseDefaultCredentials || handler.Credentials is not null ||
            handler.PreAuthenticate)
            throw new InvalidOperationException(
                "Signed VMware guest transfer must not use redirects, cookies or HTTP credentials.");

        // Only the exact callback installed for the operator's explicit
        // AllowUntrustedCertificate setting is permitted. No arbitrary custom
        // TLS callback can silently weaken transport policy.
        var expected = allowUntrustedCertificate
            ? HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            : null;
        if (handler.ServerCertificateCustomValidationCallback != expected)
            throw new InvalidOperationException(
                "Signed VMware guest transfer TLS policy does not match the saved vCenter certificate setting.");
    }
}
