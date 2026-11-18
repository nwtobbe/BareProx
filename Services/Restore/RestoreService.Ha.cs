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
using Renci.SshNet;

namespace BareProx.Services.Restore;

public partial class RestoreService
{
    private sealed record RestoreHaResource(int Vmid, string State, Dictionary<string, string> Settings);

    private static async Task<JsonElement?> ReadRestoreHaResourceAsync(SshClient ssh, int vmid, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await RunRestoreCommandAsync(ssh,
            "pvesh get /cluster/ha/resources --output-format json", ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Cannot verify Proxmox HA resources.");
        var matches = doc.RootElement.EnumerateArray()
            .Where(x => x.GetProperty("sid").GetString() == $"vm:{vmid}").ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException($"Ambiguous HA resource vm:{vmid}.");
        if (matches.Length == 0) return null;
        using var resource = JsonDocument.Parse(await RunRestoreCommandAsync(ssh,
            $"pvesh get /cluster/ha/resources/vm:{vmid} --output-format json", ct));
        if (resource.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"Cannot verify HA settings for vm:{vmid}.");
        return resource.RootElement.Clone();
    }

    private static RestoreHaResource ParseRestoreHaResource(JsonElement resource, int vmid)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        var state = "started";
        foreach (var property in resource.EnumerateObject())
        {
            if (property.Name is "digest" or "sid" or "type") continue;
            if (property.Name == "state")
            {
                state = property.Value.GetString() ?? "";
                continue;
            }
            if (property.Name is not ("comment" or "group" or "max_restart" or "max_relocate" or "failback" or "auto-rebalance"))
                throw new InvalidOperationException($"Unknown HA resource option '{property.Name}' for vm:{vmid}; cannot guarantee preservation.");
            if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException($"Invalid HA resource option '{property.Name}' for vm:{vmid}.");
            settings.Add(property.Name, property.Value.ValueKind switch
            {
                JsonValueKind.True => "1",
                JsonValueKind.False => "0",
                _ => property.Value.ToString()
            });
        }
        if (state is not ("started" or "enabled" or "stopped" or "disabled" or "ignored"))
            throw new InvalidOperationException($"Unknown requested HA state '{state}' for vm:{vmid}.");
        return new RestoreHaResource(vmid, state, settings);
    }

    private static async Task<SshClient> ConnectRestoreHaAsync(IServiceProvider services,
        ProxmoxCluster cluster, ProxmoxHost host, CancellationToken ct)
    {
        var ssh = new SshClient(host.HostAddress, cluster.Username.Split('@')[0],
            services.GetRequiredService<IEncryptionService>().Decrypt(cluster.PasswordHash));
        try
        {
            await ssh.ConnectAsync(ct);
            if (!string.Equals(await RunRestoreCommandAsync(ssh, "hostname -s", ct), host.Hostname,
                StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("HA SSH node identity does not match the verified Proxmox node.");
            await RunRestoreCommandAsync(ssh, "perl -MPVE::Cluster -e 'PVE::Cluster::check_cfs_quorum();'", ct);
            return ssh;
        }
        catch { ssh.Dispose(); throw; }
    }

    private static async Task<RestoreHaResource?> CaptureRestoreHaAsync(IServiceProvider services,
        ProxmoxCluster cluster, ProxmoxHost host, int vmid, bool originalExists, CancellationToken ct)
    {
        using var ssh = await ConnectRestoreHaAsync(services, cluster, host, ct);
        var resource = await ReadRestoreHaResourceAsync(ssh, vmid, ct);
        if (resource == null) return null;
        if (!originalExists)
            throw new InvalidOperationException($"VMID {vmid} still has an HA resource but no verified original VM. Resolve the stale HA ownership before restoring.");
        return ParseRestoreHaResource(resource.Value, vmid);
    }

    private static bool SameHaSettings(RestoreHaResource expected, RestoreHaResource actual) =>
        expected.Settings.Count == actual.Settings.Count &&
        expected.Settings.All(p => actual.Settings.TryGetValue(p.Key, out var value) && value == p.Value);

    private static async Task RequireRestoreHaDisabledAsync(SshClient ssh, RestoreHaResource saved, CancellationToken ct)
    {
        var current = await ReadRestoreHaResourceAsync(ssh, saved.Vmid, ct)
            ?? throw new InvalidOperationException($"HA resource vm:{saved.Vmid} disappeared.");
        var actual = ParseRestoreHaResource(current, saved.Vmid);
        if (actual.State != "disabled" || !SameHaSettings(saved, actual))
            throw new InvalidOperationException($"HA resource vm:{saved.Vmid} changed during restore; automatic reactivation refused.");
    }

    private static async Task DisableRestoreHaAsync(IServiceProvider services, ProxmoxCluster cluster,
        ProxmoxHost queryHost, RestoreHaResource saved, Action markDisableAttempt, CancellationToken ct)
    {
        using var ssh = await ConnectRestoreHaAsync(services, cluster, queryHost, ct);
        var resource = await ReadRestoreHaResourceAsync(ssh, saved.Vmid, ct)
            ?? throw new InvalidOperationException($"HA resource vm:{saved.Vmid} disappeared before restore.");
        var actual = ParseRestoreHaResource(resource, saved.Vmid);
        if (actual.State != saved.State || !SameHaSettings(saved, actual))
            throw new InvalidOperationException($"HA resource vm:{saved.Vmid} changed before restore.");
        markDisableAttempt();
        await RunRestoreCommandAsync(ssh, $"ha-manager set vm:{saved.Vmid} --state disabled", ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            while (true)
            {
                await RequireRestoreHaDisabledAsync(ssh, saved, deadline.Token);
                using var inventory = JsonDocument.Parse(await RunRestoreCommandAsync(ssh,
                    "pvesh get /cluster/resources --type vm --output-format json", deadline.Token));
                if (inventory.RootElement.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("Cannot verify current HA VM node.");
                var matches = inventory.RootElement.EnumerateArray().Where(x =>
                    x.TryGetProperty("vmid", out var id) && int.TryParse(id.ToString(), out var number) &&
                    number == saved.Vmid).ToArray();
                if (matches.Length != 1 || matches[0].GetProperty("type").GetString() != "qemu")
                    throw new InvalidOperationException($"Cannot verify the current node for HA VM {saved.Vmid}.");
                var node = matches[0].GetProperty("node").GetString();
                if (string.IsNullOrWhiteSpace(node) ||
                    !cluster.Hosts.Any(h => string.Equals(h.Hostname, node, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"HA VM {saved.Vmid} is on an unconfigured or unknown node.");
                var manager = await RunRestoreCommandAsync(ssh, "ha-manager status", deadline.Token);
                var actualStopped = Regex.IsMatch(manager,
                    $@"(?m)^service vm:{saved.Vmid} \({Regex.Escape(node)}, (?:disabled|stopped)\)\s*$");
                if (actualStopped && Regex.IsMatch(manager, @"(?m)^quorum OK\s*$"))
                {
                    using var status = JsonDocument.Parse(await RunRestoreCommandAsync(ssh,
                        $"pvesh get {QuoteRestoreArg($"/nodes/{node}/qemu/{saved.Vmid}/status/current")} --output-format json", deadline.Token));
                    if (status.RootElement.GetProperty("status").GetString() == "stopped")
                        return;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"HA resource vm:{saved.Vmid} did not confirm a stopped/disabled state within five minutes. Restore stopped; recovery will review the saved HA state.");
        }
    }

    private static async Task RemoveRestoreHaAsync(IServiceProvider services, ProxmoxCluster cluster,
        ProxmoxHost originalHost, RestoreHaResource saved, Action markRemoveAttempt, CancellationToken ct)
    {
        using var ssh = await ConnectRestoreHaAsync(services, cluster, originalHost, ct);
        await RequireRestoreHaDisabledAsync(ssh, saved, ct);
        // Do not purge rule memberships. Proxmox 9 can otherwise remove
        // resource affinity rules when deleting the last member.
        var version = await RunRestoreCommandAsync(ssh, "pveversion", ct);
        var match = Regex.Match(version, @"\Apve-manager/(\d+)\.");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var major) || major < 8)
            throw new InvalidOperationException("Could not verify a supported Proxmox version for HA resource removal.");
        markRemoveAttempt();
        await RunRestoreCommandAsync(ssh,
            $"ha-manager remove vm:{saved.Vmid}" + (major >= 9 ? " --purge 0" : ""), ct);
        if (await ReadRestoreHaResourceAsync(ssh, saved.Vmid, ct) != null)
            throw new InvalidOperationException($"HA resource vm:{saved.Vmid} was not removed.");
    }

    private static async Task RestoreSavedHaAsync(IServiceProvider services, ProxmoxCluster cluster,
        ProxmoxHost targetHost, RestoreHaResource saved, bool removeAttempted, string requestedState, CancellationToken ct,
        bool recoveringBeforeReplacement = false)
    {
        using var ssh = await ConnectRestoreHaAsync(services, cluster, targetHost, ct);
        var existing = await ReadRestoreHaResourceAsync(ssh, saved.Vmid, ct);
        if (existing == null)
        {
            if (!removeAttempted)
                throw new InvalidOperationException($"HA resource vm:{saved.Vmid} unexpectedly disappeared; refusing to recreate it.");
            var options = string.Join(' ', saved.Settings.Select(x => "--" + x.Key + " " + QuoteRestoreArg(x.Value)));
            await RunRestoreCommandAsync(ssh, $"ha-manager add vm:{saved.Vmid} --state disabled {options}", ct);
        }
        else
        {
            var actual = ParseRestoreHaResource(existing.Value, saved.Vmid);
            if (!SameHaSettings(saved, actual))
                throw new InvalidOperationException($"HA resource vm:{saved.Vmid} changed; refusing to overwrite it.");
            if (recoveringBeforeReplacement && actual.State == requestedState)
                return; // The disable request may have failed before changing anything.
            if (removeAttempted && !recoveringBeforeReplacement)
                throw new InvalidOperationException($"HA resource vm:{saved.Vmid} was unexpectedly recreated; refusing to overwrite it.");
        }
        await RequireRestoreHaDisabledAsync(ssh, saved, ct);
        try
        {
            if (requestedState != "disabled")
                await RunRestoreCommandAsync(ssh, $"ha-manager set vm:{saved.Vmid} --state {QuoteRestoreArg(requestedState)}", ct);
            var current = await ReadRestoreHaResourceAsync(ssh, saved.Vmid, ct)
                ?? throw new InvalidOperationException($"HA resource vm:{saved.Vmid} is missing after restoration.");
            var actual = ParseRestoreHaResource(current, saved.Vmid);
            if (actual.State != requestedState || !SameHaSettings(saved, actual))
                throw new InvalidOperationException($"HA resource vm:{saved.Vmid} was not restored exactly; review its state.");
        }
        catch (Exception ex)
        {
            // A lost response may have applied the requested state. Only
            // disable an entry whose saved settings still match.
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                var current = await ReadRestoreHaResourceAsync(ssh, saved.Vmid, recovery.Token);
                if (current != null && SameHaSettings(saved, ParseRestoreHaResource(current.Value, saved.Vmid)))
                {
                    await RunRestoreCommandAsync(ssh, $"ha-manager set vm:{saved.Vmid} --state disabled", recovery.Token);
                    await RequireRestoreHaDisabledAsync(ssh, saved, recovery.Token);
                }
                else
                    throw new InvalidOperationException("HA entry ownership could not be verified.");
            }
            catch (Exception recoveryError)
            {
                throw new InvalidOperationException($"HA restoration for vm:{saved.Vmid} failed and its disabled state could not be confirmed. Review HA before starting the restored VM. {ex.Message}", recoveryError);
            }
            throw new InvalidOperationException($"HA restoration for vm:{saved.Vmid} failed; HA was left disabled. {ex.Message}", ex);
        }
    }
}
