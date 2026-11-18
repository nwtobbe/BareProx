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

using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Opens a native migration SSH/SFTP connection, waiting and trying again
/// when the Proxmox host can't be reached for a moment (connect timeout,
/// refused or reset before login). Only the connect is retried: no command
/// has run yet, so nothing on Proxmox, ONTAP, VMware or the guest is
/// repeated. Wrong credentials and host-key problems fail immediately, and
/// commands on an already open session are never retried here.
/// </summary>
internal static class NativeSshConnect
{
    // Waits before attempts 2, 3 and 4. Each attempt also has SSH.NET's own
    // connect timeout, so a host that never answers fails after about two
    // and a half minutes instead of 30 seconds.
    private static readonly TimeSpan[] Waits =
    {
        TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)
    };

    internal static async Task ConnectAsync(BaseClient client, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (client.IsConnected) return;
            try
            {
                client.Connect();
                return;
            }
            catch (Exception ex) when (attempt < Waits.Length && IsTransient(ex))
            {
                await Task.Delay(Waits[attempt], ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception ex) => ex switch
    {
        SshAuthenticationException => false,
        SocketException => true,
        // Lost/reset/refused before login, or sshd shedding load. Host key,
        // key exchange and login rejections are configuration errors.
        SshConnectionException c => c.DisconnectReason is not (
            DisconnectReason.HostKeyNotVerifiable or DisconnectReason.KeyExchangeFailed or
            DisconnectReason.MacError or DisconnectReason.ProtocolVersionNotSupported or
            DisconnectReason.HostNotAllowedToConnect or DisconnectReason.NoMoreAuthenticationMethodsAvailable or
            DisconnectReason.AuthenticationCanceledByUser or DisconnectReason.IllegalUserName),
        SshOperationTimeoutException => true,
        _ => false
    };
}
