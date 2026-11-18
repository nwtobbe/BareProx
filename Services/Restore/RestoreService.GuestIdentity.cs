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

using System.Text.RegularExpressions;
using BareProx.Models;
using Renci.SshNet;

namespace BareProx.Services.Restore;

public partial class RestoreService
{
    // Do not infer guest identity support from a stored VM's metadata: VMs
    // created before 9.3 may not yet have a UID. Probe the actual target node.
    internal static async Task<bool> ReadGuestIdentitySupportAsync(ProxmoxCluster cluster,
        ProxmoxHost host, IEncryptionService encryption, CancellationToken ct)
    {
        using var ssh = new SshClient(host.HostAddress, cluster.Username.Split('@')[0],
            encryption.Decrypt(cluster.PasswordHash));
        await ssh.ConnectAsync(ct);
        if (!string.Equals(await RunRestoreCommandAsync(ssh, "hostname -s", ct), host.Hostname,
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Restore SSH identity does not match the selected Proxmox node.");
        var version = await RunRestoreCommandAsync(ssh, "pveversion", ct);
        var match = Regex.Match(version, @"\Apve-manager/(\d+)\.(\d+)(?:[.\-/]|\z)");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var major) ||
            !int.TryParse(match.Groups[2].Value, out var minor))
            throw new InvalidOperationException("Could not verify the Proxmox version for restore.");
        if (major < 9 || (major == 9 && minor < 3)) return false;
        await RunRestoreCommandAsync(ssh,
            "perl -MPVE::QemuConfig -MPVE::GuestIdentity -e " + QuoteRestoreArg(
                "die 'Guest identity support is unavailable' unless PVE::QemuConfig->can('get_identity') && PVE::QemuConfig->__identity_enabled() && PVE::GuestIdentity->can('adopt');"), ct);
        return true;
    }

    // Case-sensitive base32 UID. A malformed or repeated UID is not evidence
    // that a backup or a current guest has no identity.
    internal static string? ReadRestoreGuestUid(string? meta)
    {
        if (string.IsNullOrWhiteSpace(meta)) return null;
        var values = meta.Split(',').Where(x => x.StartsWith("uid=", StringComparison.Ordinal))
            .Select(x => x[4..]).ToArray();
        if (values.Length == 0) return null;
        if (values.Length != 1 || !Regex.IsMatch(values[0], @"\A[a-z2-7]{20}\z"))
            throw new InvalidOperationException("Malformed Proxmox guest UID; restore identity cannot be verified.");
        return values[0];
    }

    internal static string ReadCurrentRestoreMeta(string raw)
    {
        var lines = raw.Split('\n').TakeWhile(x => !x.TrimStart().StartsWith('['))
            .Where(x => x.StartsWith("meta:", StringComparison.Ordinal)).ToArray();
        if (lines.Length > 1)
            throw new InvalidOperationException("Duplicate Proxmox guest metadata; restore identity cannot be verified.");
        return lines.Length == 0 ? "" : lines[0][5..].Trim();
    }

    // Reservation evidence is the exact raw config produced by Proxmox, not
    // a permissive regex accepting arbitrary meta lines. The 9.3 reservation
    // has its own UID; older releases produce the original lock-only config.
    internal static async Task<string> ReserveRestoreConfigAsync(SshClient ssh, int vmid,
        bool identityMode, CancellationToken ct)
    {
        const string script = """
            my ($id, $mode) = @ARGV;
            PVE::Cluster::check_cfs_quorum();
            my $reservation = PVE::QemuConfig->create_and_lock_config($id, 0, 'create');
            PVE::QemuConfig->lock_config($id, sub {
                my $path = PVE::QemuConfig->config_file($id);
                my $raw = PVE::Tools::file_get_contents($path);
                if ($mode) {
                    require PVE::GuestIdentity;
                    die "Unexpected reserved configuration\n" unless
                        $raw =~ /\A(?:lock: create\nmeta: [^\r\n]+\n?|meta: [^\r\n]+\nlock: create\n?)\z/;
                    my $identity = PVE::GuestIdentity::parse_identity_from_raw_config($raw);
                    die "Reservation identity mismatch\n" unless $identity && defined($identity->{rtime})
                        && ref($reservation) eq 'HASH' && $reservation->{assigned}
                        && $identity->{uid} eq $reservation->{assigned}->{uid}
                        && $identity->{rtime} eq $reservation->{assigned}->{rtime};
                } else {
                    die "Unexpected reserved configuration\n" unless $raw =~ /\Alock: create\n?\z/;
                }
                print MIME::Base64::encode_base64($raw, '');
            });
            """;
        var evidence = await RunRestoreCommandAsync(ssh,
            $"perl -MPVE::Cluster -MPVE::QemuConfig -MPVE::Tools -MMIME::Base64 -e {QuoteRestoreArg(script)} -- {vmid} {(identityMode ? 1 : 0)}", ct);
        if (string.IsNullOrWhiteSpace(evidence))
            throw new InvalidOperationException("Proxmox did not return restore reservation evidence.");
        _ = Convert.FromBase64String(evidence);
        return evidence;
    }

    // Called inside the existing PVE config lock. Keep the current registered
    // identity, not the one copied from a backup or a snapshot section.
    // The independent CreateNew path never adopts an old UID. Recovery of an
    // absent original uses PVE's cluster-wide native adoption after publication.
    internal const string RestoreIdentityFunctions = """
        sub bp_identity_config {
            my ($raw, $current, $mode, $backup_meta, $existing, $target) = @_;
            if (!$mode) {
                # An independent new VM may be restored from a 9.3+ backup
                # on older PVE. Remove only the new identity members without
                # loading a module that is absent on those nodes.
                if (defined($backup_meta) && $backup_meta =~ /(?:^|,)uid=/) {
                    my @lines;
                    for my $line (split(/\n/, $raw, -1)) {
                        if ($line =~ /^meta:\s*([^\r\n]*)\r?\z/) {
                            my $meta = join(',', grep { length($_) && !/\A(?:uid|rtime)=/ } split(/,/, $1));
                            push @lines, "meta: $meta" if length($meta);
                        } else {
                            push @lines, $line;
                        }
                    }
                    $raw = join("\n", @lines);
                }
                return ($raw, undef, undef);
            }
            require PVE::GuestIdentity;
            my $identity = PVE::GuestIdentity::parse_identity_from_raw_config($current);
            die "Current restore reservation has no valid guest identity\n"
                unless $identity && defined($identity->{rtime});
            my $saved = PVE::GuestIdentity::parse_identity($backup_meta);
            die "Guest UID mismatch; replacement refused\n"
                if $existing && $saved && $saved->{uid} ne $identity->{uid};
            PVE::GuestIdentity::assert_node_supports_identity($target) if length($target);
            my @lines;
            my $top = 1;
            my $meta = PVE::GuestIdentity::merge_identity($backup_meta, $identity);
            for my $line (split(/\n/, $raw, -1)) {
                if ($line =~ /^\[/) {
                    $top = 0;
                }
                if ($line =~ /^meta:\s*(.*)\z/) {
                    next if $top;
                    # Pending and snapshot sections must not carry a source UID.
                    my $other = PVE::GuestIdentity::merge_identity($1, undef);
                    push @lines, "meta: $other" if length($other);
                    next;
                }
                push @lines, $line;
            }
            unshift @lines, "meta: $meta";
            return (join("\n", @lines), $identity, $saved ? $saved->{uid} : undef);
        }
        sub bp_adopt_restore_uid {
            my ($id, $mode, $adopt, $assigned, $uid) = @_;
            return unless $mode && $adopt && defined($uid);
            # create_and_lock_config assigned this identity to an absent VMID.
            # Native adopt checks every QEMU/LXC UID under the cluster identity lock.
            my $result = PVE::GuestIdentity::adopt('PVE::QemuConfig', $id, $uid,
                { assigned => $assigned, previous => undef });
            die "Guest identity adoption returned an unknown result\n"
                unless $result->{result} =~ /\A(?:kept|adopted|in-use|skipped)\z/;
            print "Guest UID: $result->{result} ($result->{uid})\n";
        }
        """;
}
