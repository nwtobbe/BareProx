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
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Reads guest NIC state through the QEMU Guest Agent after first boot.
/// Identifies MAC addresses reported by the actual guest and optionally
/// validates operator-supplied expected IPs. Power-state "running" alone
/// is insufficient evidence of restored guest networking.
/// </summary>
public sealed class NativeQcow2GuestNetworkVerifier
{
    public sealed record ExpectedAdapter(string MacAddress, string? RequiredIpAddress)
    {
        public bool SkipIpVerification { get; init; }
    }
    public sealed record NetworkProof(
        int VmId, IReadOnlyList<string> FoundMacAddresses,
        IReadOnlyList<string> FoundIpAddresses);

    public async Task<NetworkProof> VerifyAsync(
        SshClient connectedProxmox,
        int vmid,
        IReadOnlyList<ExpectedAdapter> expectedAdapters,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectedProxmox);
        ArgumentNullException.ThrowIfNull(expectedAdapters);
        if (!connectedProxmox.IsConnected || vmid <= 0 ||
            timeout <= TimeSpan.Zero || timeout > TimeSpan.FromHours(2))
            throw new InvalidOperationException("Invalid Proxmox guest-network verification context.");

        if (expectedAdapters.Count == 0)
            throw new InvalidDataException(
                "At least one expected NIC is required to prove guest network identity.");
        var expected = expectedAdapters.Select(x => new
        {
            Mac = NormalizeMac(x.MacAddress),
            Ip = x.SkipIpVerification ? null : NormalizeIp(x.RequiredIpAddress),
            x.SkipIpVerification
        }).ToArray();
        if (expected.Select(x => x.Mac).Distinct(StringComparer.Ordinal).Count() !=
            expected.Length)
            throw new InvalidDataException("Network validation needs unique expected MAC addresses.");
        var expectedMacs = new HashSet<string>(
            expected.Select(x => x.Mac), StringComparer.Ordinal);

        var deadline = DateTime.UtcNow + timeout;
        using var wait = MigrationWaitProgress.Start("Waiting for the expected guest network interfaces and addresses",
            timeout, "Ends the network verification wait");
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            using var command = connectedProxmox.CreateCommand(
                "qm agent " + vmid + " network-get-interfaces");
            command.CommandTimeout = TimeSpan.FromSeconds(30);
            var output = command.Execute();
            if (command.ExitStatus == 0)
            {
                try
                {
                    using var json = JsonDocument.Parse(output);
                    var root = json.RootElement;
                    if (root.ValueKind == JsonValueKind.Object &&
                        root.TryGetProperty("result", out var wrapped))
                        root = wrapped;

                    if (root.ValueKind == JsonValueKind.Array)
                    {
                        var macs = new HashSet<string>(StringComparer.Ordinal);
                        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var byMac = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                        bool ambiguousExpectedMac = false;
                        foreach (var adapter in root.EnumerateArray())
                        {
                            if (adapter.ValueKind != JsonValueKind.Object ||
                                !adapter.TryGetProperty("hardware-address", out var macElement) ||
                                macElement.ValueKind != JsonValueKind.String)
                                continue;
                            // QGA also reports loopback and virtual interfaces.
                            // Ignore malformed/unrelated MACs but never treat
                            // a stripped, corrupted address as the intended NIC.
                            string mac;
                            try { mac = NormalizeMac(macElement.GetString()); }
                            catch (InvalidDataException) { continue; }
                            macs.Add(mac);
                            var addressSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            if (adapter.TryGetProperty("ip-addresses", out var addresses) &&
                                addresses.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var address in addresses.EnumerateArray())
                                {
                                    if (address.TryGetProperty("ip-address", out var ip) &&
                                        ip.ValueKind == JsonValueKind.String &&
                                        !string.IsNullOrWhiteSpace(ip.GetString()))
                                    {
                                        var value = ip.GetString()!;
                                        if (IPAddress.TryParse(value, out var parsedIp))
                                        {
                                            var canonical = parsedIp.ToString();
                                            ips.Add(canonical);
                                            addressSet.Add(canonical);
                                        }
                                    }
                                }
                            }
                            if (!byMac.TryAdd(mac, addressSet) &&
                                expectedMacs.Contains(mac))
                                ambiguousExpectedMac = true;
                        }
                        // Every mapped MAC must be visible. A Windows NIC
                        // with captured DHCPv4 configuration can have no lease.
                        if (!ambiguousExpectedMac &&
                            expected.All(x => byMac.TryGetValue(x.Mac, out var found) &&
                                (x.SkipIpVerification || (found.Any(HasUsableIp) &&
                                    (x.Ip is null || found.Contains(x.Ip))))))
                            return new NetworkProof(vmid,
                                macs.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                                ips.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());
                    }
                }
                catch (JsonException)
                {
                    // Guest agent may still be starting; retry within bounded timeout.
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            "Guest agent did not report the required MAC/IP network identity after Proxmox first boot.");
    }

    private static bool HasUsableIp(string address)
    {
        if (!IPAddress.TryParse(address, out var ip) ||
            IPAddress.IsLoopback(ip) ||
            ip.Equals(IPAddress.Any) ||
            ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.IPv6None) ||
            ip.Equals(IPAddress.None) ||
            ip.IsIPv6LinkLocal ||
            ip.IsIPv6Multicast ||
            ip.IsIPv6SiteLocal)
            return false;

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            // Ignore IPv4 loopback, unspecified, link-local/APIPA,
            // broadcast and multicast. RFC1918 addresses ARE usable for
            // private customer networks and intentionally remain valid.
            if (bytes[0] is 0 or 127 || bytes[0] >= 224 ||
                (bytes[0] == 169 && bytes[1] == 254))
                return false;
        }
        return true;
    }

    private static string? NormalizeIp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!IPAddress.TryParse(text.Trim(), out var parsed) ||
            !HasUsableIp(parsed.ToString()))
            throw new InvalidDataException(
                "Expected guest IP address must be a usable non-link-local IP.");
        return parsed.ToString();
    }

    private static readonly Regex ColonMac = new(
        @"^(?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HyphenMac = new(
        @"^(?:[0-9A-Fa-f]{2}-){5}[0-9A-Fa-f]{2}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PlainMac = new(
        @"^[0-9A-Fa-f]{12}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string NormalizeMac(string? text)
    {
        string value = text?.Trim() ?? "";
        if (!ColonMac.IsMatch(value) && !HyphenMac.IsMatch(value) &&
            !PlainMac.IsMatch(value))
            throw new InvalidDataException(
                "Guest network MAC must be exactly six hexadecimal octets.");
        return value.Replace(":", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .ToLowerInvariant();
    }
}
