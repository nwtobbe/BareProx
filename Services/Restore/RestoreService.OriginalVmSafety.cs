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


using System.Text.Json;
using System.Text.RegularExpressions;
using BareProx.Models;
using BareProx.Services.Proxmox.Helpers;
using Renci.SshNet;

namespace BareProx.Services.Restore;

public partial class RestoreService
{
    /// <summary>
    /// A VMID may have been reused for an unrelated VM or may be missing because
    /// a Proxmox request failed. Neither case is permission to overwrite it.
    /// Read cluster-wide ownership plus the actual pmxcfs configuration from a
    /// verified Proxmox node. No failure is translated to "VM missing".
    /// </summary>
    private static async Task<bool> OriginalVmExistsAndMatchesAsync(
        IServiceProvider services, ProxmoxCluster cluster, ProxmoxHost targetHost,
        BackupRecord backup, CancellationToken ct)
    {
        var owner = await FindVerifiedOriginalVmHostAsync(services, cluster, targetHost, backup, ct);
        if (owner == null) return false;
        if (owner.Id != targetHost.Id)
            throw new InvalidOperationException(
                $"VMID {backup.VMID} moved to '{owner.Hostname}' during restore. Retry to use its current node.");
        return true;
    }

    private static async Task RequireRestoreConfigDestinationAsync(SshClient ssh, ProxmoxHost host,
        int vmid, CancellationToken ct)
    {
        var directory = $"/etc/pve/nodes/{host.Hostname}/qemu-server";
        var path = $"{directory}/{vmid}.conf";
        await RunRestoreCommandAsync(ssh,
            $"test -d {QuoteRestoreArg(directory)} && test ! -e {QuoteRestoreArg(path)} && test ! -L {QuoteRestoreArg(path)} || " +
            "{ echo 'The selected target node already has a configuration for this VMID or is unavailable.' >&2; exit 1; }", ct);
    }

    private static async Task RequireRestoredConfigOwnerAsync(SshClient ssh, ProxmoxHost host,
        int vmid, CancellationToken ct)
    {
        // pmxcfs is authoritative; the cluster resources API may lag a rename.
        var expected = $"/etc/pve/nodes/{host.Hostname}/qemu-server/{vmid}.conf";
        var paths = await RunRestoreCommandAsync(ssh,
            $"find /etc/pve/nodes -mindepth 3 -maxdepth 3 \\( -path '*/qemu-server/{vmid}.conf' -o -path '*/lxc/{vmid}.conf' \\) -print", ct);
        if (!string.Equals(paths, expected, StringComparison.Ordinal))
            throw new InvalidOperationException($"Restored VMID {vmid} is not uniquely owned by selected node '{host.Hostname}'; restore lock retained.");
    }

    private static async Task<ProxmoxHost?> FindVerifiedOriginalVmHostAsync(
        IServiceProvider services, ProxmoxCluster cluster, ProxmoxHost targetHost,
        BackupRecord backup, CancellationToken ct)
    {
        if (backup.VMID < 100)
            throw new InvalidOperationException("The backup's original VMID is invalid.");

        var encryption = services.GetRequiredService<IEncryptionService>();
        var helpers = services.GetRequiredService<IProxmoxHelpersService>();
        using var ssh = new SshClient(targetHost.HostAddress, cluster.Username.Split('@')[0],
            encryption.Decrypt(cluster.PasswordHash));
        await ssh.ConnectAsync(ct);

        var node = await RunRestoreCommandAsync(ssh, "hostname -s", ct);
        if (!string.Equals(node, targetHost.Hostname, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Target SSH identity does not match the selected Proxmox node.");

        var id = backup.VMID;
        using var inventory = JsonDocument.Parse(await RunRestoreCommandAsync(
            ssh, "pvesh get /cluster/resources --type vm --output-format json", ct));
        if (inventory.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Proxmox did not return a complete cluster VM inventory.");
        var matches = inventory.RootElement.EnumerateArray()
            .Where(x => x.TryGetProperty("vmid", out var v) &&
                (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var number) && number == id ||
                 v.ValueKind == JsonValueKind.String && v.GetString() == id.ToString()))
            .ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException("The original VMID is ambiguous across the Proxmox cluster.");

        // pmxcfs may contain a stale or newly placed configuration not yet in
        // /cluster/resources. Account for every node, both QEMU and LXC.
        var paths = await RunRestoreCommandAsync(ssh,
            $"find /etc/pve/nodes -mindepth 3 -maxdepth 3 \\( " +
            $"-path '*/qemu-server/{id}.conf' -o -path '*/lxc/{id}.conf' \\) -print", ct);
        var configs = paths.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (matches.Length == 0)
        {
            if (configs.Length != 0)
                throw new InvalidOperationException("VMID has a Proxmox configuration but no cluster inventory entry. Restore stopped.");
            return null; // Cluster inventory and all pmxcfs node configs agree it is absent.
        }

        var entry = matches[0];
        if (!entry.TryGetProperty("type", out var type) || type.GetString() != "qemu")
            throw new InvalidOperationException("The original VMID is occupied by a different Proxmox guest type.");
        if (!entry.TryGetProperty("node", out var owner) ||
            owner.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(owner.GetString()))
            throw new InvalidOperationException("The Proxmox VM owner cannot be verified.");
        var ownerName = owner.GetString()!;
        var currentHost = cluster.Hosts.SingleOrDefault(x =>
            string.Equals(x.Hostname, ownerName, StringComparison.OrdinalIgnoreCase));
        if (currentHost == null)
            throw new InvalidOperationException("The existing VM is on an unconfigured Proxmox node.");
        // Node placement is mutable (HA and live migration). The saved
        // configuration identity checks below, not the old node name,
        // determine whether the current VM is safe to replace.

        var expectedConfig = $"/etc/pve/nodes/{ownerName}/qemu-server/{id}.conf";
        if (configs.Length != 1 || !string.Equals(configs[0], expectedConfig, StringComparison.Ordinal))
            throw new InvalidOperationException("The original VMID has conflicting Proxmox configurations.");

        var live = await RunRestoreCommandAsync(ssh, $"cat -- {QuoteRestoreArg(expectedConfig)}", ct);
        using var saved = JsonDocument.Parse(backup.ConfigurationJson);
        if (!saved.RootElement.TryGetProperty("config", out var config) &&
            !saved.RootElement.TryGetProperty("data", out config))
            throw new InvalidOperationException("The backup lacks a verifiable saved VM configuration.");
        var savedSettings = helpers.FlattenConfig(config);
        var liveSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in live.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[')) break; // current configuration, not snapshot sections
            var separator = trimmed.IndexOf(':');
            if (separator <= 0 || trimmed.StartsWith('#')) continue;
            liveSettings[trimmed[..separator].Trim()] = trimmed[(separator + 1)..].Trim();
        }
        var savedGuestUid = ReadRestoreGuestUid(savedSettings.GetValueOrDefault("meta"));
        if (savedGuestUid is not null &&
            !string.Equals(savedGuestUid, ReadRestoreGuestUid(ReadCurrentRestoreMeta(live)), StringComparison.Ordinal))
            throw new InvalidOperationException("Existing Proxmox guest UID differs from the backup; replacement refused.");

        if (!savedSettings.TryGetValue("name", out var expectedName) ||
            !liveSettings.TryGetValue("name", out var currentName) ||
            !string.Equals(expectedName.Trim(), currentName, StringComparison.Ordinal))
            throw new InvalidOperationException("The current VM name differs from the saved configuration. Replacement refused.");

        static string? SmbiosUuid(Dictionary<string, string> settings)
        {
            if (!settings.TryGetValue("smbios1", out var smbios)) return null;
            return smbios.Split(',').FirstOrDefault(x => x.StartsWith("uuid=", StringComparison.OrdinalIgnoreCase))?[5..];
        }
        var savedUuid = SmbiosUuid(savedSettings);
        var currentUuid = SmbiosUuid(liveSettings);
        if (!string.IsNullOrWhiteSpace(savedUuid) &&
            !string.Equals(savedUuid, currentUuid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Existing VM SMBIOS UUID differs from the backup; replacement refused.");

        if (savedSettings.TryGetValue("vmgenid", out var savedGeneration) &&
            !string.Equals(savedGeneration, liveSettings.GetValueOrDefault("vmgenid"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Existing VM generation ID differs from the backup; replacement refused.");

        // A name alone is not enough to identify an existing guest: it can have
        // been deleted and its VMID reused with an identical name.
        var diskKeys = savedSettings.Keys.Where(k =>
            Regex.IsMatch(k, @"^(scsi|virtio|ide|sata|efidisk|tpmstate)\d+$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToArray();
        var matchingDiskCount = diskKeys.Count(k =>
            liveSettings.TryGetValue(k, out var currentDisk) &&
            string.Equals(savedSettings[k].Split(',')[0], currentDisk.Split(',')[0],
                StringComparison.OrdinalIgnoreCase));
        // For old backups with neither SMBIOS UUID nor vmgenid, require
        // two independent pieces of evidence. A single-disk VM can use its
        // NIC hardware address as the second matching identity.
        static string? Mac(string? nic)
        {
            if (string.IsNullOrWhiteSpace(nic)) return null;
            var first = nic.Split(',')[0].Split('=', 2);
            return first.Length == 2 && Regex.IsMatch(first[1],
                @"\A(?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}\z") ? first[1] : null;
        }
        bool matchingNic = savedSettings.Keys.Where(k => Regex.IsMatch(k,
                @"^net\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .Any(k => liveSettings.TryGetValue(k, out var liveNic) &&
                !string.IsNullOrWhiteSpace(Mac(savedSettings[k])) &&
                string.Equals(Mac(savedSettings[k]), Mac(liveNic),
                    StringComparison.OrdinalIgnoreCase));
        if (matchingDiskCount == 0 ||
            (string.IsNullOrWhiteSpace(savedUuid) &&
             !savedSettings.ContainsKey("vmgenid") &&
             matchingDiskCount < 2 && !matchingNic))
            throw new InvalidOperationException(
                "The live VM configuration cannot be identified as the backed-up VM. Replacement refused.");

        return currentHost;
    }
}
