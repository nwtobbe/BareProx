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
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using BareProx.Models;
using Renci.SshNet;

namespace BareProx.Services.Proxmox.Migration;

/// <summary>
/// Publish only new migration guests. On 9.3+ PVE owns VMID registration
/// and UID assignment. A failed or ambiguous operation is never replayed.
/// </summary>
internal static class ProxmoxMigrationRegistration
{
    private static readonly Regex NodeName = new(@"\A[A-Za-z0-9][A-Za-z0-9.-]{0,62}\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex Identity = new(@"\A[a-z2-7]{20}:[0-9]{1,15}\z",
        RegexOptions.CultureInvariant);

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private static string Run(SshClient ssh, string command, CancellationToken ct, int seconds = 30)
    {
        ct.ThrowIfCancellationRequested();
        using var cmd = ssh.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(seconds);
        var output = cmd.Execute();
        ct.ThrowIfCancellationRequested();
        if (cmd.ExitStatus != 0)
            throw new IOException("Proxmox migration registration or identity verification failed. Inspect the destination configuration and migration recovery evidence before retrying.");
        return output.Trim();
    }

    private static bool SupportsIdentity(SshClient ssh, CancellationToken ct)
    {
        var version = Run(ssh, "pveversion", ct);
        var match = Regex.Match(version, @"\Apve-manager/(\d+)\.(\d+)(?:[.\-/]|\z)");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var major) ||
            !int.TryParse(match.Groups[2].Value, out var minor))
            throw new InvalidDataException("Proxmox version could not be verified for migration registration.");
        return major > 9 || (major == 9 && minor >= 3);
    }

    private static string RequireNode(SshClient ssh, string? node, CancellationToken ct)
    {
        var actual = Run(ssh, "hostname -s", ct);
        // Older saved targets may identify the node only by its pinned
        // address. Resolve the name on that already authenticated host.
        if (!NodeName.IsMatch(actual) ||
            (!string.IsNullOrWhiteSpace(node) &&
                !string.Equals(actual, node, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Migration SSH node differs from the selected Proxmox configuration owner.");
        return actual;
    }

    // Only the reservation made by this invocation can be replaced. Under
    // the same VM config lock, preserve the native UID and registration time
    // and publish the exact existing BareProx configuration. Do not use
    // qm create with disk options: the verified disks already exist.
    private const string NativePublish = """
        my ($id, $node, $encoded) = @ARGV;
        die "Guest identity support unavailable\n"
            unless PVE::QemuConfig->can('get_identity') &&
                PVE::QemuConfig->__identity_enabled() && PVE::GuestIdentity->can('parse_identity_from_raw_config');
        PVE::Cluster::cfs_update();
        PVE::Cluster::check_cfs_quorum();
        my $raw = MIME::Base64::decode_base64($encoded);
        die "Unexpected metadata, lock or section in new migration config\n"
            if $raw =~ /(?:^|\n)\s*(?:meta\s*:|lock\s*:|\[)/i;
        my $reservation = PVE::QemuConfig->create_and_lock_config($id, 0, 'create');
        die "Native registration did not return a newly assigned guest identity\n"
            unless ref($reservation) eq 'HASH' && !$reservation->{existed} &&
                $reservation->{assigned} && defined($reservation->{assigned}->{rtime});
        PVE::QemuConfig->lock_config($id, sub {
            PVE::Cluster::check_cfs_quorum();
            my $path = PVE::QemuConfig->config_file($id);
            my $expected = "/etc/pve/nodes/$node/qemu-server/$id.conf";
            my @owners = grep { -e $_ || -l $_ }
                (glob("/etc/pve/nodes/*/qemu-server/$id.conf"), glob("/etc/pve/nodes/*/lxc/$id.conf"));
            die "Unexpected migration configuration owner\n"
                unless @owners == 1 && $owners[0] eq $expected;
            my $current = PVE::Tools::file_get_contents($path);
            die "Unexpected reserved configuration\n" unless
                $current =~ /\A(?:lock: create\nmeta: [^\r\n]+\n?|meta: [^\r\n]+\nlock: create\n?)\z/;
            my $identity = PVE::GuestIdentity::parse_identity_from_raw_config($current);
            die "Migration reservation identity mismatch\n"
                unless $identity && defined($identity->{rtime}) &&
                    $identity->{uid} eq $reservation->{assigned}->{uid} &&
                    $identity->{rtime} eq $reservation->{assigned}->{rtime};
            die "Reserved VM is running\n" if PVE::QemuServer::check_running($id);
            my $meta = PVE::GuestIdentity::merge_identity(undef, $identity);
            my $final = "meta: $meta\n" . $raw;
            my $locked = "lock: create\n" . $final;
            die "Migration reservation changed\n" unless PVE::Tools::file_get_contents($path) eq $current;
            PVE::Tools::file_set_contents($path, $locked);
            die "Locked migration configuration readback mismatch\n"
                unless PVE::Tools::file_get_contents($path) eq $locked;
            # Publish the already verified config under the native config
            # lock; do not unlock an unrelated guest via a separate command.
            PVE::Tools::file_set_contents($path, $final);
            die "Published migration configuration readback mismatch\n"
                unless PVE::Tools::file_get_contents($path) eq $final;
            print "$identity->{uid}:$identity->{rtime}";
        });
        """;

    private const string VerifyIdentity = """
        my ($id, $node, $uid, $rtime) = @ARGV;
        PVE::Cluster::cfs_update();
        PVE::Cluster::check_cfs_quorum();
        my $expected = "/etc/pve/nodes/$node/qemu-server/$id.conf";
        PVE::QemuConfig->lock_config($id, sub {
            my @owners = grep { -e $_ || -l $_ }
                (glob("/etc/pve/nodes/*/qemu-server/$id.conf"), glob("/etc/pve/nodes/*/lxc/$id.conf"));
            die "Unexpected migration configuration owner\n"
                unless @owners == 1 && $owners[0] eq $expected;
            my $raw = PVE::Tools::file_get_contents(PVE::QemuConfig->config_file($id));
            my $identity = PVE::GuestIdentity::parse_identity_from_raw_config($raw);
            die "Migration destination identity changed\n"
                unless $identity && defined($identity->{rtime}) &&
                    $identity->{uid} eq $uid && $identity->{rtime} eq $rtime;
            print 'verified';
        });
        """;

    internal static string Publish(SshClient ssh, string? configuredNode, int vmid, string configuration,
        Func<SftpClient> connectLegacySftp, CancellationToken ct)
    {
        if (vmid is < 100 or > 999999999 || string.IsNullOrWhiteSpace(configuration) ||
            Encoding.UTF8.GetByteCount(configuration) > 65536 ||
            Regex.IsMatch(configuration, @"(?:^|\n)\s*(?:meta\s*:|lock\s*:|\[)", RegexOptions.IgnoreCase))
            throw new InvalidDataException("Invalid new migration VM configuration.");
        var node = RequireNode(ssh, configuredNode, ct);
        if (!SupportsIdentity(ssh, ct))
        {
            // Old PVE releases retain raw config creation, but use exclusive
            // creation for every disk mode (including legacy VMDK/RAW).
            using var sftp = connectLegacySftp();
            ct.ThrowIfCancellationRequested();
            var path = $"/etc/pve/nodes/{node}/qemu-server/{vmid}.conf";
            using (var stream = sftp.Open(path, FileMode.CreateNew, FileAccess.Write))
            {
                var bytes = Encoding.UTF8.GetBytes(configuration);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
            if (!string.Equals(sftp.ReadAllText(path), configuration, StringComparison.Ordinal))
                throw new InvalidDataException("Published legacy migration configuration differs from the requested configuration.");
            return node + "|legacy";
        }
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(configuration));
        var result = Run(ssh, "perl -MPVE::Cluster -MPVE::QemuConfig -MPVE::QemuServer -MPVE::Tools " +
            "-MPVE::GuestIdentity -MMIME::Base64 -e " + Quote(NativePublish) +
            $" -- {vmid} {Quote(node)} {Quote(encoded)}", ct, 90);
        if (!Identity.IsMatch(result))
            throw new InvalidDataException("Proxmox did not return valid migration guest identity evidence.");
        return node + "|" + result;
    }

    // Receipt is attempt-local. Never derive the expected UID by reading
    // whatever guest happens to occupy the VMID at boot time.
    internal static void RequireIdentity(SshClient ssh, MigrationQueueItem item, CancellationToken ct)
    {
        var pieces = item.DestinationRegistrationReceipt?.Split('|');
        if (item.VmId is not >= 100 || pieces is not { Length: 2 } ||
            !NodeName.IsMatch(pieces[0]))
            throw new InvalidDataException("Migration destination registration evidence is missing.");
        if (pieces[1] == "legacy") return;
        if (!Identity.IsMatch(pieces[1]))
            throw new InvalidDataException("Migration destination registration evidence is invalid.");
        RequireNode(ssh, pieces[0], ct);
        var identity = pieces[1].Split(':');
        var result = Run(ssh, "perl -MPVE::Cluster -MPVE::QemuConfig -MPVE::Tools -MPVE::GuestIdentity -e " +
            Quote(VerifyIdentity) + $" -- {item.VmId.Value} {Quote(pieces[0])} {Quote(identity[0])} {Quote(identity[1])}", ct);
        if (result != "verified")
            throw new InvalidDataException("Migration destination UID could not be verified.");
    }
}
