#!/bin/sh
# /*
#  * BareProx - Backup and Restore Automation for Proxmox using NetApp
#  *
#  * Copyright (C) 2025-2026 Tobias Modig
#  *
#  * This file is part of BareProx.
#  *
#  * BareProx is free software: you can redistribute it and/or modify
#  * it under the terms of the GNU Affero General Public License as published by
#  * the Free Software Foundation, version 3.
#  *
#  * BareProx is distributed in the hope that it will be useful,
#  * but WITHOUT ANY WARRANTY; without even the implied warranty of
#  * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
#  * GNU Affero General Public License for more details.
#  *
#  * You should have received a copy of the GNU Affero General Public License
#  * along with BareProx. If not, see <https://www.gnu.org/licenses/>.
#  */

# BareProx Linux network configuration preflight (read-only).
# No Shift Toolkit code or files are used. No network configuration is modified.
set -eu

if [ "$#" -eq 0 ]; then
    echo 'Usage: audit-network.sh SOURCE_MAC=TARGET_MAC [...]' >&2
    exit 2
fi

known=0
if [ -d /etc/netplan ] && find /etc/netplan -maxdepth 1 -type f -name '*.yaml' | grep -q .; then
    echo 'Detected Netplan (NetworkManager or systemd-networkd renderer)'
    known=1
fi
if [ -d /etc/NetworkManager/system-connections ] || [ -d /run/NetworkManager/system-connections ]; then
    echo 'Detected NetworkManager profiles'
    known=1
fi
if [ -d /etc/systemd/network ] && find /etc/systemd/network -type f -name '*.network' | grep -q .; then
    echo 'Detected systemd-networkd profiles'
    known=1
fi
if [ -f /etc/network/interfaces ]; then
    echo 'Detected ifupdown interfaces'
    known=1
fi
if [ -d /etc/sysconfig/network-scripts ] || [ -d /etc/sysconfig/network ]; then
    echo 'Detected ifcfg/sysconfig (NetworkManager or legacy network scripts)'
    known=1
fi
if [ -d /etc/cloud/cloud.cfg.d ]; then
    echo 'Cloud-init configuration detected; network regeneration requires review'
fi

changed=0
for pair in "$@"; do
    case "$pair" in
        *=*) : ;;
        *) echo 'Expected SOURCE_MAC=TARGET_MAC pairs.' >&2; exit 2 ;;
    esac
    source="$(printf '%s' "$pair" | cut -d= -f1 | tr '[:upper:]' '[:lower:]')"
    target="$(printf '%s' "$pair" | cut -d= -f2 | tr '[:upper:]' '[:lower:]')"
    for mac in "$source" "$target"; do
        if ! printf '%s\n' "$mac" | grep -Eq '^([0-9a-f]{2}:){5}[0-9a-f]{2}$'; then
            echo 'Invalid MAC format. Use aa:bb:cc:dd:ee:ff.' >&2
            exit 2
        fi
    done
    if [ "$source" = "$target" ]; then
        echo "Source MAC preserved: $source"
        continue
    fi
    echo "Source/target MAC differ: $source -> $target"
    dashed="$(printf '%s' "$source" | tr ':' '-')"
    compact="$(printf '%s' "$source" | tr -d ':')"
    for root in /etc/netplan /etc/NetworkManager/system-connections \
        /run/NetworkManager/system-connections /etc/systemd/network \
        /etc/network/interfaces /etc/network/interfaces.d \
        /etc/sysconfig/network-scripts /etc/sysconfig/network \
        /etc/udev/rules.d /etc/cloud/cloud.cfg.d; do
        [ -e "$root" ] || continue
        if grep -RiIqF -e "$source" -e "$dashed" -e "$compact" -- "$root" 2>/dev/null; then
            echo "MAC-bound configuration found in $root; preserve the source MAC or arrange a reviewed network remap." >&2
            changed=1
        fi
    done
done

if [ "$known" -eq 0 ]; then
    echo 'No recognized primary Linux network configuration source; inspect manually.' >&2
    exit 20
fi
if [ "$changed" -ne 0 ]; then
    echo 'Refusing to claim network readiness: one or more static MAC bindings differ from Proxmox target.' >&2
    exit 10
fi
echo 'Static MAC checks passed. Preserve device names and independently verify DHCP/static IPv4/IPv6, routes and DNS after Proxmox boot.'