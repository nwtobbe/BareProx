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

set -euo pipefail
export LC_ALL=C
. /etc/os-release
release=$(printf '%s' "$VERSION_ID" | cut -d. -f1)
if [[ "$ID" != rhel || "$(uname -m)" != x86_64 || ! "$release" =~ ^(8|9|10)$ ]]; then
    echo "Run on x86-64 Red Hat Enterprise Linux 8, 9 or 10." >&2
    exit 2
fi
baseos="${1:-rhel-${release}-for-x86_64-baseos-rpms}"
appstream="${2:-rhel-${release}-for-x86_64-appstream-rpms}"
out="$PWD/bareprox-rhel-$release-amd64.zip"
[[ ! -e "$out" ]] || { echo "Output already exists: $out" >&2; exit 2; }
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
cd "$work"
# Install missing download prerequisites only; never install QGA or upgrade the system.
dnf_command=(dnf)
if (( EUID != 0 )); then dnf_command=(sudo dnf); fi
echo "BP_STAGE prerequisites"
if ! rpm -q dnf-plugins-core zip >/dev/null 2>&1 || ! command -v zip >/dev/null 2>&1 || ! dnf download --help >/dev/null 2>&1; then
    echo "Installing required download utilities (dnf-plugins-core and zip)."
    "${dnf_command[@]}" -y --disablerepo='*' \
        --enablerepo="$baseos" --enablerepo="$appstream" \
        --setopt=gpgcheck=1 --setopt=install_weak_deps=False install dnf-plugins-core zip || exit 51
fi
command -v zip >/dev/null 2>&1 && dnf download --help >/dev/null 2>&1 ||
    { echo "Required download utilities are unavailable after installation." >&2; exit 52; }
echo "BP_STAGE download"
"${dnf_command[@]}" download --resolve --alldeps --setopt=install_weak_deps=False \
    --disablerepo='*' --enablerepo="$baseos" --enablerepo="$appstream" \
    --arch=x86_64,noarch qemu-guest-agent || exit 53
shopt -s nullglob
rpms=(*.rpm)
(( ${#rpms[@]} > 0 && ${#rpms[@]} <= 512 )) || { echo "Unexpected RPM count." >&2; exit 54; }
# Only import the distribution-supplied local release keys, once, if an
# RPM actually reports a missing key. Never fetch keys from a remote source.
rpmkeys_command=(rpmkeys)
if (( EUID != 0 )); then rpmkeys_command=(sudo rpmkeys); fi
keys_imported=0
verified_count=0
printf "BP_VERIFY %s %s\n" "$verified_count" "${#rpms[@]}"
for rpm in "${rpms[@]}"; do
    # Require a valid signature, not merely a valid package digest.
    signature_status=0
    signature=$(rpmkeys --checksig --verbose "$rpm" 2>&1) || signature_status=$?
    if grep -Eq ':[[:space:]]*NOKEY([[:space:]]|$)' <<<"$signature"; then
        printf '%s\n' "$signature"
        if (( keys_imported != 0 )); then
            echo "A required signing key is still missing after the local release-key import: $rpm" >&2
            exit 55
        fi
        key_file=/etc/pki/rpm-gpg/RPM-GPG-KEY-redhat-release
        # The fixed OS-supplied file must resolve to a root-owned regular file
        # that is not writable by group or other users.
        if [[ ! -f "$key_file" || ! -r "$key_file" ]] ||
           [[ "$(stat -L -c %u -- "$key_file")" != 0 ]]; then
            echo "The trusted local Red Hat release-key file is unavailable or not root-owned." >&2
            exit 59
        fi
        key_mode=$(stat -L -c %a -- "$key_file") || exit 59
        if [[ ! "$key_mode" =~ ^[0-7]{3,4}$ ]] || (( (8#$key_mode & 022) != 0 )); then
            echo "The local Red Hat release-key file has unsafe permissions." >&2
            exit 59
        fi
        echo "Importing locally supplied Red Hat release keys after NOKEY."
        "${rpmkeys_command[@]}" --import "$key_file" || exit 59
        keys_imported=1
        signature_status=0
        signature=$(rpmkeys --checksig --verbose "$rpm" 2>&1) || signature_status=$?
    fi
    printf '%s\n' "$signature"
    if (( signature_status != 0 )) ||
       grep -Eq ':[[:space:]]*NOKEY([[:space:]]|$)' <<<"$signature" ||
       ! grep -Eiq 'Signature.*: OK' <<<"$signature"; then
        echo "No verified RPM signature: $rpm" >&2
        exit 55
    fi
    verified_count=$((verified_count + 1))
    printf "BP_VERIFY %s %s\n" "$verified_count" "${#rpms[@]}"
done
echo "BP_STAGE zip"
sha256sum -- "${rpms[@]}" > SHA256SUMS || exit 56
cat > bundle.properties <<EOF
format=bareprox-linux-offline-v1
distro=rhel
release=$release
architecture=x86_64
manager=dnf
source_image=rhel:$release
EOF
zip -q bundle.zip "${rpms[@]}" bundle.properties SHA256SUMS || exit 57
mv -n -- bundle.zip "$out" || exit 58
[[ ! -e bundle.zip ]] || { echo "Output appeared during download; not overwritten." >&2; exit 58; }
echo "Created $out. Review package provenance and keep it private."
