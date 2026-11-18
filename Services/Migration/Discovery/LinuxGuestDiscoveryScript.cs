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

using System.Text;

namespace BareProx.Services.Migration;

internal static class LinuxGuestDiscoveryScript
{
    internal static string Build(string directory, string nonce) => Script
        .Replace("__DIRECTORY64__", Convert.ToBase64String(Encoding.UTF8.GetBytes(directory)), StringComparison.Ordinal)
        .Replace("__NONCE__", nonce, StringComparison.Ordinal);

    private const string Script = """
        #!/bin/sh
        set -eu
        umask 077
        LC_ALL=C
        export LC_ALL
        d=$(printf %s '__DIRECTORY64__' | base64 -d)
        [ -d "$d" ] && [ ! -L "$d" ] || exit 71
        [ "$(readlink -f "$d")" = "$d" ] || exit 72
        [ "$(stat -c %u "$d")" = "$(id -u)" ] || exit 73
        chmod 700 "$d"
        started=$(date +%s)
        first_section=1
        complete=true
        # All writes stay within the new private temporary directory. A
        # scratch file bounds command output while preserving its exit code.
        fact() {
            key=$1
            value=$2
            if [ "$count" -ge 64 ] || [ "${#value}" -gt 2048 ]; then complete=false; return; fi
            count=$((count + 1))
            [ "$first_fact" = 1 ] || printf ',' >&3
            first_fact=0
            encoded=$(printf %s "$value" | base64 | tr -d '\n')
            printf '{"name":"%s","valueBase64":"%s"}' "$key" "$encoded" >&3
        }
        section() {
            [ "$first_section" = 1 ] || printf ',' >&3
            first_section=0
            first_fact=1
            count=0
            complete=true
            printf '{"id":"%s","facts":[' "$1" >&3
        }
        end_section() {
            reason=Observed
            [ "$complete" = true ] || reason=Partial
            printf '],"complete":%s,"reasonCode":"%s"}' "$complete" "$reason" >&3
        }
        collect() {
            name=$1
            shift
            if ! command -v "$1" >/dev/null 2>&1 || ! command -v timeout >/dev/null 2>&1; then complete=false; fact unavailableProbe "$name"; return; fi
            now=$(date +%s)
            if [ $((now - started)) -gt 90 ]; then complete=false; return; fi
            [ ! -e "$d/probe.tmp" ] && [ ! -L "$d/probe.tmp" ] || exit 76
            # noclobber rejects a pre-existing scratch file; no unknown path is adopted.
            if (set -C; ulimit -f 8; timeout -k 1 4 "$@" >"$d/probe.tmp" 2>/dev/null); then
                value=$(head -c 2049 "$d/probe.tmp")
                fact "$name" "$value"
            else
                complete=false
                fact unavailableProbe "$name"
            fi
            # Only this script's exact private scratch file; no recursive deletion.
            if [ -f "$d/probe.tmp" ] && [ ! -L "$d/probe.tmp" ]; then rm -- "$d/probe.tmp"; fi
        }
        set -C
        exec 3>"$d/inventory.json"
        printf '{"schemaVersion":1,"provider":"Linux","nonce":"__NONCE__","sections":[' >&3
        section os
        if [ -r /etc/os-release ]; then
            # Parse data, never source/execute an os-release file.
            for field in ID ID_LIKE VERSION_ID; do
                value=$(awk -v key="$field" 'index($0,key "=")==1 {v=substr($0,length(key)+2); gsub(/^['\''"]|['\''"]$/, "", v); print substr(v,1,256); exit}' /etc/os-release)
                case "$field" in ID) fact distro "$value";; ID_LIKE) fact family "$value";; VERSION_ID) fact version "$value";; esac
            done
        else complete=false; fi
        collect architecture uname -m
        collect runningKernel uname -r
        end_section
        section privilege
        fact uid "$(id -u)"
        # Preserve the real UID. Check the exact worker privileges
        # without publishing sudoers content or altering guest power.
        # -k ignores cached authentication; timeout bounds policy lookups.
        if [ "$(id -u)" != 0 ] && [ -x /usr/bin/sudo ] && command -v timeout >/dev/null 2>&1; then
            if timeout -k 1 4 /usr/bin/sudo -n -k -- /bin/sh -c '[ "$(id -u)" = 0 ]' >/dev/null 2>&1; then
                fact sudoRootShell verified
            elif [ -n "${BAREPROX_SUDO_PASSWORD:-}" ] && {
                printf '%s\n' "$BAREPROX_SUDO_PASSWORD" |
                    timeout -k 1 4 /usr/bin/sudo -S -k -p '' -- /bin/sh -c '[ "$(id -u)" = 0 ]' >/dev/null 2>&1
            }; then
                fact sudoRootShell verified
            fi
            if timeout -k 1 4 /usr/bin/sudo -n -k -l -- /bin/systemctl --no-block poweroff >/dev/null 2>&1; then
                fact sudoShutdown permitted
            elif [ -n "${BAREPROX_SUDO_PASSWORD:-}" ] && {
                printf '%s\n' "$BAREPROX_SUDO_PASSWORD" |
                    timeout -k 1 4 /usr/bin/sudo -S -k -p '' -l -- /bin/systemctl --no-block poweroff >/dev/null 2>&1
            }; then
                fact sudoShutdown permitted
            fi
            unset BAREPROX_SUDO_PASSWORD
        fi
        end_section
        section storage
        if [ ! -d /sys/firmware ]; then complete=false
        elif [ -d /sys/firmware/efi ]; then fact firmware UEFI
        else fact firmware BIOS; fi
        collect disks lsblk -J -o NAME,TYPE,FSTYPE,UUID,RO,TRAN
        collect mounts findmnt -J -o TARGET,SOURCE,FSTYPE
        if [ -r /etc/fstab ]; then
            collect rootReference awk '$1 !~ /^#/ && $2=="/" {print $1}' /etc/fstab
        else complete=false; fi
        for marker in /dev/mapper /proc/mdstat /etc/crypttab /etc/lvm/lvm.conf; do
            if [ -e "$marker" ]; then fact storageIndicator "$marker"; fi
        done
        for module in virtio_pci virtio_scsi virtio_blk virtio_net; do
            if [ -d "/sys/module/$module" ]; then fact loadedOrBuiltinVirtio "$module"; fi
        done
        kernel=$(uname -r)
        case "$kernel" in ''|*[!A-Za-z0-9._+-]*) complete=false;; *)
            if [ -r "/lib/modules/$kernel/modules.builtin" ]; then
                collect builtinVirtio awk '/virtio_(pci|scsi|blk|net)\.ko/ {print}' "/lib/modules/$kernel/modules.builtin"
            else complete=false; fi
            if command -v lsinitramfs >/dev/null 2>&1; then
                collect initramfsVirtio /bin/bash -o pipefail -c 'lsinitramfs "$1" | awk "/virtio_(pci|scsi|blk|net)/ {print}"' sh "/boot/initrd.img-$kernel"
            elif command -v lsinitrd >/dev/null 2>&1; then
                collect initramfsVirtio /bin/bash -o pipefail -c 'lsinitrd "$1" | awk "/virtio_(pci|scsi|blk|net)/ {print}"' sh "/boot/initramfs-$kernel.img"
            else complete=false; fi
        esac
        collect installedKernels /bin/sh -c 'for k in /lib/modules/*; do [ ! -d "$k" ] || printf "%s\n" "${k##*/}"; done'
        end_section
        section components
        collect agentState systemctl show qemu-guest-agent.service --property=LoadState,ActiveState --no-pager
        collect vmwareToolsState systemctl show open-vm-tools.service vmtoolsd.service --property=LoadState,ActiveState --no-pager
        for tool in update-initramfs dracut mkinitrd; do
            if command -v "$tool" >/dev/null 2>&1; then fact initramfsTool "$tool"; fi
        done
        for module in vmw_vmci vmw_vsock_vmci_transport vmxnet3 vmw_pvscsi; do
            if [ -d "/sys/module/$module" ]; then fact vmwareModule "$module"; fi
        done
        end_section
        section network
        collect links ip -j -d link show
        collect addresses ip -j address show
        collect routes ip -j route show
        collect dns resolvectl dns
        for service in NetworkManager systemd-networkd wicked networking; do
            collect networkService systemctl show "$service.service" --property=Id,LoadState,ActiveState --no-pager
        done
        # Report presence, not raw profile contents (can contain passwords).
        for config in /etc/netplan /etc/NetworkManager/system-connections /etc/systemd/network /etc/wicked /etc/sysconfig/network-scripts /etc/network/interfaces; do
            if [ -e "$config" ]; then fact networkConfiguration "$config"; fi
        done
        end_section
        section packages
        if command -v dpkg-query >/dev/null 2>&1; then
            fact packageManager dpkg
            collect installedPackages dpkg-query -W '-f=${Package} ${Version} ${Status}\n' qemu-guest-agent open-vm-tools initramfs-tools
        elif command -v rpm >/dev/null 2>&1; then
            fact packageManager rpm
            collect installedPackages rpm -q qemu-guest-agent open-vm-tools dracut
        else complete=false; fi
        for manager in apt-get dnf yum zypper; do
            if command -v "$manager" >/dev/null 2>&1; then fact packageTool "$manager"; fi
        done
        fact repositoryReachability NotChecked
        end_section
        printf ']}' >&3
        exec 3>&-
        [ "$(stat -c %s "$d/inventory.json")" -le 262144 ] || exit 74
        exit 0
        """;
}
