#!/usr/bin/env bash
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

# BareProx: acquire Ubuntu/Debian QEMU Guest Agent DEBs in WSL Ubuntu.
# Uses separate APT package status, repositories and cache in /tmp.
# Does not install packages in WSL or touch VMware guests.
set -euo pipefail
umask 077
(( $# == 3 )) || { echo "Usage: download-qga-wsl-apt.sh DISTRO RELEASE STAGING_DIR" >&2; exit 2; }
distro="$1"
release="$2"
output="$3"
[[ -d "$output" && ! -L "$output" ]] || { echo "Missing/unsafe WSL output directory" >&2; exit 2; }
[[ "$(uname -m)" == x86_64 ]] || { echo "x86_64 WSL Ubuntu required" >&2; exit 2; }
for tool in apt-get sha256sum mktemp cp grep sed sort curl gpg awk; do
    command -v "$tool" >/dev/null 2>&1 || { echo "Missing WSL tool: $tool" >&2; exit 2; }
done
case "$distro:$release" in
    ubuntu:22.04) suite=jammy; vendor=ubuntu ;;
    ubuntu:24.04) suite=noble; vendor=ubuntu ;;
    ubuntu:26.04) suite=resolute; vendor=ubuntu ;;
    debian:12) suite=bookworm; vendor=debian ;;
    debian:13) suite=trixie; vendor=debian ;;
    *) echo "Unsupported WSL APT acquisition profile: $distro $release" >&2; exit 2 ;;
esac
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/lists/partial" "$work/archives/partial"
: > "$work/status"
case "$vendor" in
    ubuntu)
        key=/usr/share/keyrings/ubuntu-archive-keyring.gpg
        [[ -s "$key" ]] || { echo "WSL Ubuntu archive signing key missing: $key" >&2; exit 3; }
        cat > "$work/sources.list" <<EOF
deb [arch=amd64 signed-by=$key] https://archive.ubuntu.com/ubuntu/ $suite main universe
deb [arch=amd64 signed-by=$key] https://archive.ubuntu.com/ubuntu/ $suite-updates main universe
deb [arch=amd64 signed-by=$key] https://security.ubuntu.com/ubuntu/ $suite-security main universe
EOF
        ;;
    debian)
        # Use Debian's RELEASE-SPECIFIC ftp-master archive and security keys.
        # Their primary fingerprints were published in Debian's signed
        # release announcement; these are pinned, not fetched as trust hints.
        # This works even if WSL Ubuntu does not have debian-archive-keyring
        # installed (or its older keyring lacks the Debian 13 keys).
        case "$release" in
            12)
                archive_fpr=B8B80B5B623EAB6AD8775C45B7C5D7D6350947F8
                security_fpr=05AB90340C0C5E797F44A8C8254CF3B5AEC0A8F0 ;;
            13)
                archive_fpr=04B54C3CDCA79751B16BC6B5225629DF75B188BD
                security_fpr=5E04A1E3223A19A20706E20F9904613D4CCE68C6 ;;
        esac
        fetch_pinned_debian_key() {
            local kind="$1" expected="$2"
            local url="https://ftp-master.debian.org/keys/$kind.asc"
            local armored="$work/$kind.asc" binary="$work/$kind.gpg"
            curl --fail --location --proto '=https' --tlsv1.2 \
                --retry 2 --connect-timeout 15 --max-time 90 \
                --silent --show-error "$url" --output "$armored"
            local primary count
            primary=$(gpg --batch --quiet --with-colons --show-keys "$armored" 2>/dev/null |
                awk -F: '$1=="fpr" {print toupper($10); exit}')
            count=$(gpg --batch --quiet --with-colons --show-keys "$armored" 2>/dev/null |
                awk -F: '$1=="pub" {n++} END {print n+0}')
            if [[ "$primary" != "$expected" || "$count" != 1 ]]; then
                echo "Unexpected Debian release-key fingerprint for $kind; refusing repository access" >&2
                exit 3
            fi
            gpg --batch --yes --dearmor --output "$binary" "$armored"
            [[ -s "$binary" ]] || { echo "Debian signing key could not be loaded" >&2; exit 3; }
        }
        fetch_pinned_debian_key "archive-key-$release" "$archive_fpr"
        fetch_pinned_debian_key "archive-key-$release-security" "$security_fpr"
        cat > "$work/sources.list" <<EOF
deb [arch=amd64 signed-by=$work/archive-key-$release.gpg] https://deb.debian.org/debian/ $suite main
deb [arch=amd64 signed-by=$work/archive-key-$release.gpg] https://deb.debian.org/debian/ $suite-updates main
deb [arch=amd64 signed-by=$work/archive-key-$release-security.gpg] https://security.debian.org/debian-security/ $suite-security main
EOF
        key="$work/archive-key-$release.gpg and $work/archive-key-$release-security.gpg"
        ;;
esac
# APT operates on an isolated empty target package database, never WSL dpkg.
# Official repository Release metadata requires vendor-signed verification.
apt_args=(
    -o "Dir::Etc::sourcelist=$work/sources.list"
    -o "Dir::Etc::sourceparts=-"
    -o "Dir::Etc::main=/dev/null"
    -o "Dir::Etc::parts=-"
    -o "Dir::State::status=$work/status"
    -o "Dir::State::lists=$work/lists"
    -o "Dir::Cache::archives=$work/archives"
    -o "APT::Architecture=amd64"
    -o "APT::Sandbox::User=root"
    -o "Acquire::Retries=2"
    -o "Acquire::https::Timeout=25"
    -o "Acquire::AllowInsecureRepositories=false"
    -o "APT::Get::AllowUnauthenticated=false"
)
echo "WSL Ubuntu: refreshing signed $distro $release repository metadata..."
apt-get "${apt_args[@]}" update
echo "WSL Ubuntu: resolving complete QEMU Guest Agent dependency closure..."
apt-get "${apt_args[@]}" -y --download-only --no-install-recommends install qemu-guest-agent
shopt -s nullglob
packages=("$work"/archives/*.deb)
(( ${#packages[@]} > 0 )) || { echo "APT downloaded no DEBs" >&2; exit 4; }
found=false
for package in "${packages[@]}"; do
    name=${package##*/}
    # APT encodes the Debian epoch as %3a, which MSBuild reads as a colon.
    # The package metadata retains the epoch after it is removed from the filename.
    if [[ "$name" =~ ^([^_]+_)[0-9]+(%3[aA]|:)(.+\.deb)$ ]]; then
        name="${BASH_REMATCH[1]}${BASH_REMATCH[3]}"
    fi
    target="$output/$name"
    if [[ -e "$target" || -L "$target" ]]; then
        echo "Duplicate APT package filename after epoch normalization: $name" >&2
        exit 4
    fi
    case "$name" in qemu-guest-agent_*.deb) found=true ;; esac
    cp -- "$package" "$target"
done
[[ "$found" == true ]] || { echo "QEMU Guest Agent is missing from APT package closure" >&2; exit 4; }
printf 'format=bareprox-linux-offline-v1\ndistro=%s\nrelease=%s\narchitecture=x86_64\nmanager=apt\nsource_image=WSL-Ubuntu-signed-%s-repositories\n' \
    "$distro" "$release" "$vendor" > "$output/bundle.properties"
(cd "$output"; sha256sum -- ./*.deb | sed 's#  \./#  #' | LC_ALL=C sort -k2) > "$output/SHA256SUMS"
{
    echo "Distribution: $distro $release"
    echo "Vendor-signed APT keyring: $key"
    if [[ "$vendor" == debian ]]; then
        echo "Pinned Debian release key primary fingerprints: $archive_fpr / $security_fpr"
        echo "Release key source: https://ftp-master.debian.org/keys/"
    fi
    echo "APT sources: "
    cat "$work/sources.list"
    echo "APT Release metadata validated; no packages installed on the WSL host."
    echo "Operator review required: license, package authenticity and guest dependency compatibility."
} > "$output/PROVENANCE.txt"
echo "WSL APT bundle ready: ${#packages[@]} DEBs."
