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
using System.Text.RegularExpressions;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Creates only the missing Proxmox VM destination folders under an already
/// verified existing NFS mount. Rejects symlink redirection at every level.
/// It never creates folders on the BareProx application server.
/// </summary>
public static class NativeQcow2DestinationDirectoryProvisioner
{
    private static readonly Regex ValidStorage = new(
        "^[A-Za-z][A-Za-z0-9_-]{0,63}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string EnsureVmDirectory(
        SshClient connectedProxmoxSsh,
        SftpClient connectedProxmoxSftp,
        string storageId,
        int vmid)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmoxSsh);
        ArgumentNullException.ThrowIfNull(connectedProxmoxSftp);
        if (!connectedProxmoxSsh.IsConnected || !connectedProxmoxSftp.IsConnected ||
            vmid <= 0 || string.IsNullOrWhiteSpace(storageId) ||
            !ValidStorage.IsMatch(storageId))
            throw new InvalidOperationException("Connected Proxmox and valid storage/VMID required.");

        var root = "/mnt/pve/" + storageId;
        NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
            connectedProxmoxSsh, root);
        var images = root + "/images";
        var vmDirectory = images + "/" + vmid;
        EnsureOne(images);
        EnsureOne(vmDirectory);
        return vmDirectory;

        void EnsureOne(string directory)
        {
            if (connectedProxmoxSftp.Exists(directory))
            {
                NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
                    connectedProxmoxSsh, directory);
                return;
            }
            // All path parts originate from validated storageID and numeric VMID.
            using var command = connectedProxmoxSsh.CreateCommand(
                "/bin/mkdir -m 0750 -- '" + directory + "'");
            command.CommandTimeout = TimeSpan.FromSeconds(20);
            command.Execute();
            if (command.ExitStatus != 0 && !connectedProxmoxSftp.Exists(directory))
                throw new IOException("Unable to create Proxmox QCOW2 destination folder: " + directory);
            NativeQcow2CanonicalPathGuard.RequireCanonicalExistingPath(
                connectedProxmoxSsh, directory);
        }
    }
}
