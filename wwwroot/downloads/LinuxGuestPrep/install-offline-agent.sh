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

# BareProx original offline Linux QEMU guest agent installer.
#
# Requires an operator-reviewed distribution-matched bundle generated from
# upstream repositories. No Shift Toolkit package or script is used.
# This script never connects to a repository or powers off the guest.
set -eu

[ "$#" -eq 1 ] || { echo "Usage: install-offline-agent.sh BUNDLE_DIRECTORY" >&2; exit 2; }
bundle="$1"
[ -d "$bundle" ] || { echo 'Bundle directory missing.' >&2; exit 2; }
bundle="$(cd "$bundle" && pwd -P)"
[ -f "$bundle/bundle.properties" ] && [ -f "$bundle/SHA256SUMS" ] ||
    { echo 'Incomplete offline package manifest.' >&2; exit 2; }
[ "$(id -u)" -eq 0 ] || { echo 'Offline installation requires root.' >&2; exit 2; }
[ -r /etc/os-release ] || { echo 'Cannot determine guest OS.' >&2; exit 2; }

# Read a constrained, non-executable manifest; do NOT source it as shell.
# Git for Windows may check out offline manifests with CRLF.
# Strip only a trailing CR; never source or execute the manifest values.
cr=$(printf '\r')
property() { sed -n "s/^$1=//p" "$bundle/bundle.properties" | head -n 1 | sed "s/${cr}\$//"; }
[ "$(property format)" = bareprox-linux-offline-v1 ] ||
    { echo 'Unsupported offline bundle format.' >&2; exit 2; }
distro="$(property distro)"
release="$(property release)"
arch="$(property architecture)"
manager="$(property manager)"
case "$distro:$release:$manager" in
  ubuntu:18.04:apt|ubuntu:20.04:apt|ubuntu:22.04:apt|ubuntu:24.04:apt|ubuntu:26.04:apt|\
  debian:11:apt|debian:12:apt|debian:13:apt|\
  rocky:8:dnf|rocky:9:dnf|rocky:10:dnf|almalinux:9:dnf|almalinux:10:dnf|\
  centos:7:yum|centos:9:dnf|centos:10:dnf|\
  rhel:8:dnf|rhel:9:dnf|rhel:10:dnf|sles:15.7:zypper|sles:16.0:zypper) ;;
  *) echo 'Unsupported distribution/release in package manifest.' >&2; exit 2 ;;
esac
[ "$arch" = x86_64 ] || { echo 'Unsupported package architecture.' >&2; exit 2; }
[ "$(uname -m)" = x86_64 ] || { echo 'Guest CPU architecture is not x86_64.' >&2; exit 2; }

# Use /etc/os-release values as simple data; they are local OS-owned values.
guest_distro="$(sed -n 's/^ID=//p' /etc/os-release | head -n 1 | tr -d '"')"
guest_release="$(sed -n 's/^VERSION_ID=//p' /etc/os-release | head -n 1 | tr -d '"')"
[ "$guest_distro" = "$distro" ] || { echo 'Bundle Linux distribution mismatch.' >&2; exit 2; }
case "$distro" in
  rocky|almalinux|centos|rhel) [ "$release" = "$(printf '%s' "$guest_release" | cut -d. -f1)" ] ;;
  *) [ "$release" = "$guest_release" ] ;;
esac || { echo 'Bundle Linux release mismatch.' >&2; exit 2; }

# SHA256 checks are a corruption guard, not a substitute for authenticating
# the supplier/provenance of the manifest itself.
# SHA256SUMS may also have CRLF on Windows: normalize only line endings.
# The original hashes and filenames remain unchanged and are fully verified.
( cd "$bundle" && sed "s/${cr}\$//" SHA256SUMS | sha256sum --status -c - ) ||
    { echo 'Offline package checksum verification failed.' >&2; exit 3; }
if find "$bundle" -maxdepth 1 -type l | grep -q .; then
    echo 'Symlinked offline package assets are forbidden.' >&2
    exit 3
fi

cd "$bundle"
# The package pool is NOT an instruction to reinstall all base-system packages.
# Select QGA plus dependencies currently absent. Version conflicts fail closed
# instead of rewriting installed core packages or fetching remotely.
if [ "$manager" = apt ]; then
    command -v apt-get >/dev/null 2>&1 || exit 4
    command -v dpkg-deb >/dev/null 2>&1 || exit 4
    set --
    agent=0
    for deb in ./*.deb; do
        [ -f "$deb" ] || { echo 'No DEB packages in offline bundle.' >&2; exit 4; }
        name=$(dpkg-deb -f "$deb" Package) || exit 4
        case "$name" in
            ''|*[!a-zA-Z0-9+.-]*) exit 4 ;;
        esac
        if [ "$name" = qemu-guest-agent ]; then agent=$((agent+1)); fi
        if [ "$name" = qemu-guest-agent ] ||
           ! dpkg -s "$name" 2>/dev/null | grep -qx 'Status: install ok installed'; then
            set -- "$@" "$deb"
        fi
    done
    [ "$agent" -eq 1 ] && [ "$#" -gt 0 ] || exit 4
    # The original Linux GuestPrep process sets this deadline BEFORE trying
    # online APT, so online -> offline cannot cause two separate five-minute
    # lock waits. Standalone operator use gets one bounded deadline. The APT
    # front-end's native fcntl lock wait is used; NEVER remove lock files,
    # stop unattended-upgrades, or spin on a separate flock primitive.
    now=$(date +%s) || exit 4
    deadline=${BAREPROX_APT_LOCK_DEADLINE:-}
    case "$deadline" in
        ''|*[!0-9]*) deadline=$((now + 300)) ;;
        *) [ "${#deadline}" -le 12 ] || exit 4 ;;
    esac
    wait_seconds=$((deadline - now))
    [ "$wait_seconds" -ge 0 ] || wait_seconds=0
    [ "$wait_seconds" -le 300 ] || wait_seconds=300
    # --no-download also blocks APT acquisition of explicitly supplied local
    # archives on some versions. Permit local acquisition, but provide NO
    # repository sources, cached indexes, or network-capable method handlers.
    # Keep this private transaction directory for failure diagnosis.
    transaction=$(mktemp -d "$bundle/.bareprox-apt-XXXXXX") || exit 4
    chmod 0700 "$transaction" || exit 4
    mkdir "$transaction/sourceparts" "$transaction/lists" \
        "$transaction/lists/partial" "$transaction/archives" \
        "$transaction/archives/partial" "$transaction/methods" || exit 4
    : > "$transaction/sources.list"
    for method in file copy; do
        [ -x "/usr/lib/apt/methods/$method" ] || {
            echo "Required local APT method missing: $method" >&2
            exit 4
        }
        ln -s "/usr/lib/apt/methods/$method" "$transaction/methods/$method" || exit 4
    done
    if [ -x /usr/lib/apt/methods/store ]; then
        ln -s /usr/lib/apt/methods/store "$transaction/methods/store" || exit 4
    fi
    # No http/https/ftp/mirror method exists in this allowlist. Missing or
    # incompatible dependencies fail; never retry using the guest's repos.
    # Retain APT output for precise failure diagnosis and classify only
    # confirmed lock errors separately from dependency, signature or package
    # failures. Never retry the original mutating VMware GuestPrep process.
    apt_log="$transaction/apt-install.log"
    if DEBIAN_FRONTEND=noninteractive LC_ALL=C apt-get -y --no-remove --no-install-recommends \
        -o "DPkg::Lock::Timeout=$wait_seconds" \
        -o "Dir::Etc::sourcelist=$transaction/sources.list" \
        -o "Dir::Etc::sourceparts=$transaction/sourceparts" \
        -o "Dir::State::lists=$transaction/lists" \
        -o "Dir::Cache::archives=$transaction/archives" \
        -o Dir::Cache::pkgcache= -o Dir::Cache::srcpkgcache= \
        -o "Dir::Bin::methods=$transaction/methods" \
        -o Acquire::Retries=0 \
        -o APT::Get::AllowUnauthenticated=false install "$@" > "$apt_log" 2>&1; then
        cat "$apt_log"
    else
        cat "$apt_log" >&2
        if grep -Eq 'Could not get lock|Unable to acquire the dpkg frontend lock|Could not open lock file' "$apt_log"; then
            echo "APT/dpkg lock did not become available within the BareProx wait budget; original source is unchanged." >&2
            exit 7
        fi
        exit 5
    fi

elif [ "$manager" = dnf ] || [ "$manager" = yum ]; then
    command -v rpm >/dev/null 2>&1 || exit 4
    command -v "$manager" >/dev/null 2>&1 || exit 4
    # A dependency pool is not a list of requested installations. Installing
    # every absent package can replace alternative providers already in use
    # (for example Rocky's fips-provider-next). Start with QGA alone and add
    # only providers of missing mandatory capabilities, recursively.
    work=$(mktemp -d "$bundle/.bareprox-rpm-XXXXXX") || exit 4
    chmod 0700 "$work" || exit 4
    : > "$work/pool"
    : > "$work/selected"
    agent=0
    for package in ./*.rpm; do
        [ -f "$package" ] || { echo 'No RPM packages in offline bundle.' >&2; exit 4; }
        case "$package" in *[!a-zA-Z0-9+._:/%-]*) echo 'Unsupported RPM filename.' >&2; exit 4 ;; esac
        name=$(rpm -qp --queryformat '%{NAME}' "$package") || exit 4
        case "$name" in ''|*[!a-zA-Z0-9+._-]*) exit 4 ;; esac
        printf '%s\n' "$package" >> "$work/pool"
        # Include virtual Provides and owned paths. Only capability names are
        # used for discovery; DNF/YUM must still verify all versions/rich deps.
        rpm -qp --provides "$package" > "$work/raw" || exit 4
        awk '{print $1}' "$work/raw" > "$work/$(basename "$package").provides" || exit 4
        rpm -qpl "$package" >> "$work/$(basename "$package").provides" || exit 4
        if [ "$name" = qemu-guest-agent ]; then
            agent=$((agent+1))
            printf '%s\n' "$package" >> "$work/selected"
        fi
    done
    [ "$agent" -eq 1 ] || exit 4
    # The queue can grow while read: appended packages are inspected before
    # EOF. A package is enqueued once, so cycles terminate without replay.
    while IFS= read -r package; do
        rpm -qp --requires "$package" > "$work/requires" || exit 4
        while IFS= read -r requirement; do
            case "$requirement" in
                ''|rpmlib\(*) continue ;;
                \(*) continue ;; # Rich expressions are enforced by DNF, not reinterpreted here.
            esac
            capability=${requirement%% *}
            # Respect installed alternate providers. If their version is too
            # old, the final solver must reject rather than force an upgrade.
            if rpm -q --whatprovides "$capability" >/dev/null 2>&1; then continue; fi
            provider=''
            while IFS= read -r candidate; do
                if grep -Fx -- "$capability" "$work/$(basename "$candidate").provides" >/dev/null; then
                    if [ -n "$provider" ] && [ "$provider" != "$candidate" ]; then
                        echo "Ambiguous offline provider for $capability; review the bundle." >&2
                        exit 4
                    fi
                    provider="$candidate"
                fi
            done < "$work/pool"
            # Missing/rich/versioned dependencies remain solver errors; never
            # switch to remote repositories or skip broken dependencies.
            if [ -n "$provider" ] && ! grep -Fx -- "$provider" "$work/selected" >/dev/null; then
                printf '%s\n' "$provider" >> "$work/selected"
            fi
        done < "$work/requires"
    done < "$work/selected"
    set --
    while IFS= read -r package; do set -- "$@" "$package"; done < "$work/selected"
    [ "$#" -gt 0 ] || exit 4
    echo 'Offline RPM transaction requests (QGA and required missing providers only):'
    cat "$work/selected"
    if [ "$manager" = dnf ]; then
        # RHEL download-only hosts may have the release keys installed on disk
        # but not yet imported into RPM. The migration source is a different
        # guest; authenticate selected packages with its own local keys.
        if [ "$distro" = rhel ]; then
            command -v rpmkeys >/dev/null 2>&1 || exit 4
            keys_imported=0
            for package in "$@"; do
                signature_status=0
                signature=$(LC_ALL=C rpmkeys --checksig --verbose "$package" 2>&1) || signature_status=$?
                if printf '%s\n' "$signature" | grep -Eq ':[[:space:]]*NOKEY([[:space:]]|$)'; then
                    printf '%s\n' "$signature"
                    [ "$keys_imported" -eq 0 ] || exit 5
                    key_file=/etc/pki/rpm-gpg/RPM-GPG-KEY-redhat-release
                    [ -f "$key_file" ] && [ -r "$key_file" ] &&
                        [ "$(stat -L -c %u -- "$key_file")" = 0 ] || exit 5
                    key_mode=$(stat -L -c %a -- "$key_file") || exit 5
                    case "$key_mode" in
                        ''|*[!0-7]*) exit 5 ;;
                    esac
                    [ "$((0$key_mode & 022))" -eq 0 ] || exit 5
                    echo 'Importing the locally supplied Red Hat release keys for offline installation.'
                    rpmkeys --import "$key_file" || exit 5
                    keys_imported=1
                    signature_status=0
                    signature=$(LC_ALL=C rpmkeys --checksig --verbose "$package" 2>&1) || signature_status=$?
                fi
                printf '%s\n' "$signature"
                [ "$signature_status" -eq 0 ] &&
                    ! printf '%s\n' "$signature" | grep -Eq ':[[:space:]]*NOKEY([[:space:]]|$)' &&
                    printf '%s\n' "$signature" | grep -Eiq 'Signature.*: OK' || exit 5
            done
        fi
        # Authenticate the local package signatures against the guest's
        # trusted distribution RPM keys. Never enable remote repositories.
        dnf -y --disablerepo='*' --setopt=install_weak_deps=False \
            --setopt=localpkg_gpgcheck=1 install "$@" || exit 5
    else
        yum -y --disablerepo='*' localinstall "$@" || exit 5
    fi
elif [ "$manager" = zypper ]; then
    command -v zypper >/dev/null 2>&1 || exit 4
    # This path is not enabled by automated BareProx Linux migration.
    echo 'Automated offline zypper dependency selection is not supported.' >&2
    exit 4
else
    echo 'Unsupported offline package manager.' >&2
    exit 4
fi

if ! command -v qemu-ga >/dev/null 2>&1 &&
    [ ! -x /usr/sbin/qemu-ga ] && [ ! -x /usr/bin/qemu-ga ]; then
    echo 'QEMU guest agent was not installed successfully.' >&2
    exit 6
fi
systemctl list-unit-files qemu-guest-agent.service --no-legend 2>/dev/null |
    grep -q '^qemu-guest-agent\.service ' ||
    { echo 'QEMU guest agent systemd unit missing.' >&2; exit 6; }
echo 'Offline QEMU guest agent installation verified; initramfs and network preparation still required.'