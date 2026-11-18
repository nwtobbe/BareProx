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
using System.Linq;
using System.Text;

namespace BareProx.Services.Migration.OntapNative;

/// <summary>
/// Linux follows the regular native migration route regardless of the NIC MAC.
/// Only when a destination MAC differs, install a single first-KVM-boot action
/// that maps the old MAC binding in existing network profiles to its new MAC.
/// IP addressing, DNS, gateways, routes and DHCP configuration are not edited.
/// No additional guest-exec RPC, SELinux proof policy, or QGA policy change.
/// </summary>
internal static class NativeLinuxMacTransition
{
    private const string Root = "/var/lib/bareprox/native-linux";

    // Only the four supported network profile formats are rewritten.
    // A MAC elsewhere in a profile is NOT silently replaced. Keeping the
    // parser strict protects unrelated profile settings without the former
    // cross-filesystem scan/attestation machinery.
    private const string RebindLibrary = """
        bp_profile_kind() {
          case "$1" in
            /etc/NetworkManager/system-connections/*) bp_kind=nm ;;
            /etc/netplan/*.yaml|/etc/netplan/*.yml) bp_kind=netplan ;;
            /etc/systemd/network/*.network) bp_kind=networkd ;;
            /etc/sysconfig/network-scripts/ifcfg-*|/etc/sysconfig/network/ifcfg-*) bp_kind=ifcfg ;;
            *) return 70 ;;
          esac
        }
        bp_rewrite() {
          awk -v old="$2" -v fresh="$3" -v kind="$4" '
            function trim(v) { sub(/^[ \t]*/, "", v); sub(/[ \t]*$/, "", v); return v }
            BEGIN { section=""; matching=0; changed=0 }
            {
              line=$0
              lower=tolower(line)
              clean=trim(lower)
              # Ignore non-executable comments that happen to mention the
              # VMware MAC; only active network profile bindings matter.
              if (clean ~ /^#/ || clean ~ /^;/) { print line; next }
              if (clean ~ /^\[[^]]+\]$/) section=clean
              if (kind=="netplan") {
                indent=match(line,/[^ \t]/)-1
                if (matching && clean!="" && clean !~ /^#/ && indent<=matchindent) matching=0
                if (clean=="match:") { matching=1; matchindent=indent }
              }
              if (index(lower,old)) {
                delim=(kind=="netplan" ? ":" : "=")
                pos=index(line,delim)
                if (!pos) exit 70
                key=trim(substr(lower,1,pos-1))
                value=trim(substr(lower,pos+1))
                if (length(value)>1 && substr(value,1,1)=="\"" && substr(value,length(value),1)=="\"")
                  value=substr(value,2,length(value)-2)
                if (length(value)>1 && substr(value,1,1)==sprintf("%c",39) &&
                    substr(value,length(value),1)==sprintf("%c",39))
                  value=substr(value,2,length(value)-2)
                # Obsolete NM mac= metadata is not an active NIC binding.
                if (kind=="nm" && (section=="[ethernet]" || section=="[802-3-ethernet]") &&
                    key=="mac") { print line; next }
                permitted=(kind=="nm" && (section=="[ethernet]" || section=="[802-3-ethernet]") &&
                           key=="mac-address") ||
                          (kind=="ifcfg" && key=="hwaddr") ||
                          (kind=="networkd" && section=="[match]" && key=="macaddress") ||
                          (kind=="netplan" && matching && indent>matchindent && key=="macaddress")
                if (!permitted || value!=old) exit 70
                changed++
                if (changed!=1 || index(substr(lower,index(lower,old)+length(old)),old)) exit 70
                at=index(lower,old)
                print substr(line,1,at-1) fresh substr(line,at+length(old))
              } else print line
            }
            # A profile might only mention the source MAC in a comment or
            # obsolete metadata: in that case the actual .link name mapping
            # still preserves its network config without a file rewrite.
            END { if(changed>1) exit 70 }
          ' "$1"
        }
        bp_restore() {
          [ -f "$bp_manifest" ] || return 0
          while IFS='|' read -r file original work; do
            [ -f "$original" ] || continue
            tmp="${file}.bareprox-rollback-{{NONCE}}"
            [ ! -e "$tmp" ] && [ ! -L "$tmp" ] || continue
            cp -a "$original" "$tmp" && mv -f "$tmp" "$file" || :
          done < "$bp_manifest"
          if [ "$bp_netplan" -eq 1 ]; then netplan generate >/dev/null 2>&1 || :; fi
        }
        """;

    internal static void AppendInstall(StringBuilder script, string receiptPath,
        IReadOnlyList<string> destinations, IReadOnlyList<string> sources)
    {
        var pairs = ChangedPairs(destinations, sources).ToArray();
        if (pairs.Length == 0) return;
        var nonce = receiptPath[(receiptPath.LastIndexOf('/') + 1)..]
            .Replace(".ready", "", StringComparison.Ordinal);
        if (nonce.Length != 32 ||
            nonce.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidOperationException("Linux MAC mapping requires the original preparation nonce.");

        var runnerPath = Root + "/" + nonce + ".network.sh";
        var attempted = Root + "/" + nonce + ".network-attempted";
        var unitName = "bareprox-native-network-" + nonce + ".service";
        var unitPath = "/etc/systemd/system/" + unitName;
        var stage = Root + "/" + nonce + ".network-backups";

        var boot = new StringBuilder();
        boot.AppendLine("#!/bin/sh");
        boot.AppendLine("set -eu");
        boot.AppendLine("umask 077");
        boot.AppendLine("[ \"$(id -u)\" -eq 0 ] || exit 70");
        // Never change the original VMware guest's network profiles.
        boot.AppendLine("case \"$(systemd-detect-virt --vm 2>/dev/null || true)\" in kvm|qemu) ;; *) exit 70 ;; esac");
        boot.AppendLine("[ -d " + Root + " ] && [ ! -L " + Root + " ] || exit 70");
        boot.AppendLine("[ ! -e '" + attempted + "' ] && [ ! -L '" + attempted + "' ] || exit 70");
        // Fail before any network rewrite if the destination NIC is absent,
        // duplicated, or an original source NIC is unexpectedly still present.
        foreach (var (source, destination) in pairs)
        {
            boot.AppendLine("bp_old=0; bp_new=0");
            boot.AppendLine("for bp_address in /sys/class/net/*/address; do");
            boot.AppendLine("  [ -r \"$bp_address\" ] || continue");
            boot.AppendLine("  [ -e \"${bp_address%/address}/device\" ] || continue");
            boot.AppendLine("  IFS= read -r bp_actual < \"$bp_address\" || exit 70");
            boot.AppendLine("  [ \"$bp_actual\" != '" + source + "' ] || bp_old=$((bp_old+1))");
            boot.AppendLine("  [ \"$bp_actual\" != '" + destination + "' ] || bp_new=$((bp_new+1))");
            boot.AppendLine("done");
            boot.AppendLine("[ \"$bp_old\" -eq 0 ] && [ \"$bp_new\" -eq 1 ] || exit 70");
        }
        boot.AppendLine("( set -C; : > '" + attempted + "' ) || exit 70");
        boot.AppendLine("[ ! -e '" + stage + "' ] && [ ! -L '" + stage + "' ] || exit 70");
        boot.AppendLine("mkdir -m 0700 '" + stage + "' || exit 70");
        // Only directories containing network profiles can be written.
        // An unexpected symlink parent must not redirect root's changes.
        boot.AppendLine("for bp_parent in /etc/NetworkManager/system-connections /etc/netplan /etc/systemd/network /etc/sysconfig/network-scripts /etc/sysconfig/network; do");
        boot.AppendLine("  [ ! -L \"$bp_parent\" ] || exit 70");
        boot.AppendLine("done");
        boot.AppendLine("bp_manifest='" + stage + "/manifest'");
        boot.AppendLine("( set -C; : > \"$bp_manifest\" ) || exit 70");
        boot.AppendLine("bp_total=0; bp_netplan=0; bp_publishing=0");
        boot.AppendLine(RebindLibrary.Replace("{{NONCE}}", nonce, StringComparison.Ordinal));
        boot.AppendLine("for bp_file in /etc/NetworkManager/system-connections/* \\");
        boot.AppendLine("  /etc/netplan/*.yaml /etc/netplan/*.yml \\");
        boot.AppendLine("  /etc/systemd/network/*.network \\");
        boot.AppendLine("  /etc/sysconfig/network-scripts/ifcfg-* /etc/sysconfig/network/ifcfg-*; do");
        boot.AppendLine("  [ -e \"$bp_file\" ] || [ -L \"$bp_file\" ] || continue");
        boot.AppendLine("  [ -f \"$bp_file\" ] && [ ! -L \"$bp_file\" ] && [ -r \"$bp_file\" ] || exit 70");
        boot.AppendLine("  case \"$bp_file\" in *[!A-Za-z0-9_./\\ -]*) exit 70 ;; esac");
        boot.AppendLine("  bp_needed=0");
        foreach (var (source, _) in pairs)
        {
            boot.AppendLine("  if grep -iqF '" + source + "' \"$bp_file\"; then bp_needed=1; else bp_rc=$?; [ \"$bp_rc\" -eq 1 ] || exit 70; fi");
        }
        boot.AppendLine("  [ \"$bp_needed\" -eq 1 ] || continue");
        boot.AppendLine("  bp_profile_kind \"$bp_file\" || exit 70");
        boot.AppendLine("  bp_total=$((bp_total+1))");
        boot.AppendLine("  bp_original='" + stage + "/'\"$bp_total\"'.original'");
        boot.AppendLine("  bp_work='" + stage + "/'\"$bp_total\"'.work'");
        boot.AppendLine("  bp_temp='" + stage + "/'\"$bp_total\"'.temp'");
        boot.AppendLine("  cp -a \"$bp_file\" \"$bp_original\" || exit 70");
        boot.AppendLine("  cp -a \"$bp_file\" \"$bp_work\" || exit 70");
        foreach (var (source, destination) in pairs)
        {
            boot.AppendLine("  if grep -iqF '" + source + "' \"$bp_work\"; then");
            boot.AppendLine("    bp_rewrite \"$bp_work\" '" + source + "' '" + destination + "' \"$bp_kind\" > \"$bp_temp\" || exit 70");
            boot.AppendLine("    cat \"$bp_temp\" > \"$bp_work\" || exit 70");
            boot.AppendLine("    rm \"$bp_temp\" || exit 70");
            boot.AppendLine("  else bp_rc=$?; [ \"$bp_rc\" -eq 1 ] || exit 70; fi");
        }
        boot.AppendLine("  [ \"$bp_kind\" != netplan ] || bp_netplan=1");
        boot.AppendLine("  printf '%s|%s|%s\\n' \"$bp_file\" \"$bp_original\" \"$bp_work\" >> \"$bp_manifest\" || exit 70");
        boot.AppendLine("done");
        boot.AppendLine("trap 'if [ \"$bp_publishing\" -eq 1 ]; then bp_restore; fi' EXIT");
        boot.AppendLine("bp_publishing=1");
        boot.AppendLine("while IFS='|' read -r bp_file bp_original bp_work; do");
        boot.AppendLine("  [ -f \"$bp_file\" ] && [ ! -L \"$bp_file\" ] || exit 70");
        boot.AppendLine("  cmp -s \"$bp_file\" \"$bp_original\" || exit 70");
        boot.AppendLine("  bp_target=\"${bp_file}.bareprox-" + nonce + ".tmp\"");
        boot.AppendLine("  [ ! -e \"$bp_target\" ] && [ ! -L \"$bp_target\" ] || exit 70");
        boot.AppendLine("  cp -a \"$bp_work\" \"$bp_target\" || exit 70");
        boot.AppendLine("  mv \"$bp_target\" \"$bp_file\" || exit 70");
        boot.AppendLine("done < \"$bp_manifest\"");
        // Ubuntu 26.04 can start systemd-networkd from Dracut before the
        // first-KVM-boot network profile rewrite has generated its new Netplan
        // backend file. Generate alone does not apply that file: the guest
        // may remain on the initramfs DHCP fallback with no static IPv4.
        // Do NOT call netplan apply synchronously in this oneshot. Its unit
        // is ordered Before=systemd-networkd.service, so applying here can
        // deadlock waiting for networkd to start or restart.
        // Queue one delayed activation ONLY for a changed Netplan profile.
        // The transient timer runs after this mapping unit has exited, and
        // no extra guest-exec/QGA permissions, MAC proofs or reboots are used.
        boot.AppendLine("if [ \"$bp_netplan\" -eq 1 ]; then");
        boot.AppendLine("  netplan generate || exit 70");
        boot.AppendLine("  bp_netplan_bin=$(command -v netplan) || exit 70");
        boot.AppendLine("  case \"$bp_netplan_bin\" in /usr/bin/netplan|/usr/sbin/netplan) ;; *) exit 70 ;; esac");
        boot.AppendLine("  systemd-run --collect --unit=bareprox-netplan-apply-" + nonce + " --on-active=5s --timer-property=AccuracySec=1s \"$bp_netplan_bin\" apply >/dev/null 2>&1 || exit 70");
        boot.AppendLine("fi");
        boot.AppendLine("bp_publishing=0");
        boot.AppendLine("trap - EXIT");
        boot.AppendLine("exit 0");

        // The normal GuestPrep already journals the only VMware-side
        // mutating process. No additional guest-agent proof or permission
        // changes are needed: normal QGA network-get-interfaces verifies the
        // destination NIC MAC/IP after the usual Linux first-boot checks.
        script.AppendLine("[ -d " + Root + " ] && [ ! -L " + Root + " ] || exit 81");
        script.AppendLine("[ ! -e '" + runnerPath + "' ] && [ ! -L '" + runnerPath + "' ] || exit 81");
        script.AppendLine("[ ! -e '" + unitPath + "' ] && [ ! -L '" + unitPath + "' ] || exit 81");
        script.AppendLine("( set -C; cat > '" + runnerPath + "' <<'BAREPROX_MAC_RUNNER'");
        script.Append(boot);
        script.AppendLine("BAREPROX_MAC_RUNNER");
        script.AppendLine(") || exit 81");
        script.AppendLine("chmod 0700 '" + runnerPath + "' || exit 81");
        script.AppendLine("( set -C; cat > '" + unitPath + "' <<'BAREPROX_MAC_UNIT'");
        script.AppendLine("[Unit]");
        script.AppendLine("Description=BareProx Linux source-to-target MAC profile mapping");
        script.AppendLine("DefaultDependencies=no");
        script.AppendLine("Wants=systemd-udev-settle.service");
        script.AppendLine("After=local-fs.target systemd-udev-trigger.service systemd-udev-settle.service");
        script.AppendLine("Before=basic.target network-pre.target NetworkManager.service systemd-networkd.service networking.service");
        script.AppendLine("ConditionPathExists=!" + attempted);
        script.AppendLine("[Service]");
        script.AppendLine("Type=oneshot");
        script.AppendLine("ExecStart=/bin/sh " + runnerPath);
        script.AppendLine("TimeoutStartSec=90");
        script.AppendLine("[Install]");
        script.AppendLine("WantedBy=basic.target");
        script.AppendLine("BAREPROX_MAC_UNIT");
        script.AppendLine(") || exit 82");
        script.AppendLine("chmod 0644 '" + unitPath + "' || exit 82");
        script.AppendLine("systemctl enable '" + unitName + "' >/dev/null || exit 82");
    }

    private static IEnumerable<(string Source, string Destination)> ChangedPairs(
        IReadOnlyList<string> destinations, IReadOnlyList<string> sources)
    {
        if (sources.Count != destinations.Count || sources.Count is < 1 or > 32)
            throw new InvalidOperationException("Linux MAC mapping requires positional source and destination NICs.");
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] == destinations[i]) continue;
            if (sources.Where((_, j) => j != i).Contains(destinations[i], StringComparer.Ordinal))
                throw new InvalidOperationException("Linux MAC mapping cannot swap another source NIC's identity.");
            yield return (sources[i], destinations[i]);
        }
    }
}
