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

# BareProx: download distro-native QEMU Guest Agent RPMs from WSL Ubuntu.
# This never installs packages into WSL, VMware or Proxmox; uses verified vendor-signed RPMs.
set -euo pipefail
umask 077
(( $# == 3 )) || { echo "Usage: download-qga-wsl.sh DISTRO RELEASE STAGING_DIR" >&2; exit 2; }
distro="$1"
release="$2"
output="$3"
[[ -d "$output" && ! -L "$output" ]] || { echo "Unsafe/missing staging directory" >&2; exit 2; }
[[ "$(uname -m)" == x86_64 ]] || { echo "x86_64 WSL Ubuntu is required" >&2; exit 2; }
for tool in dnf rpm curl gpg sha256sum awk mktemp; do
    command -v "$tool" >/dev/null 2>&1 || {
        echo "WSL missing $tool. Install in Ubuntu: sudo apt update && sudo apt install dnf dnf-plugins-core rpm gnupg curl ca-certificates" >&2
        exit 2
    }
done
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/gpg" "$work/db" "$work/cache" "$work/log" "$work/repos"
chmod 0700 "$work/gpg"
case "$distro:$release" in
    centos:9|centos:10)
        key_url=https://www.centos.org/keys/RPM-GPG-KEY-CentOS-Official-SHA256
        fingerprint=99DB70FAE1D7CE227FB6488205B555B38483C65D
        base="https://mirror.stream.centos.org/$release-stream"
        repos=("$base/BaseOS/x86_64/os/" "$base/AppStream/x86_64/os/")
        manager=dnf ;;
    almalinux:9|almalinux:10)
        key_url="https://repo.almalinux.org/almalinux/RPM-GPG-KEY-AlmaLinux-$release"
        case "$release" in
            9) fingerprint=BF18AC2876178908D6E71267D36CB86CB86B3716 ;;
            10) fingerprint=EE6DB7B98F5BF5EDD9DA0DE5DEE5C11CC2A1E572 ;;
        esac
        base="https://repo.almalinux.org/almalinux/$release"
        repos=("$base/BaseOS/x86_64/os/" "$base/AppStream/x86_64/os/")
        manager=dnf ;;
    rocky:8|rocky:9|rocky:10)
        key_url="https://download.rockylinux.org/pub/rocky/RPM-GPG-KEY-Rocky-$release"
        case "$release" in
            8) fingerprint=7051C470A929F454CEBE37B715AF5DAC6D745A60 ;;
            9) fingerprint=21CB256AE16FC54C6E652949702D426D350D275D ;;
            10) fingerprint=FC226859C0860BF0DDB95B085B106C736FEDFC85 ;;
        esac
        base="https://download.rockylinux.org/pub/rocky/$release"
        repos=("$base/BaseOS/x86_64/os/" "$base/AppStream/x86_64/os/")
        manager=dnf ;;
    *)
        echo "WSL RPM helper supports CentOS Stream 9/10, Rocky 8-10 and AlmaLinux 9/10 only; requested $distro:$release" >&2
        exit 2 ;;
esac
curl --fail --location --proto '=https' --tlsv1.2 --retry 2 --connect-timeout 15 \
    --max-time 90 --silent --show-error "$key_url" -o "$work/key.asc"
# Check only the primary publisher keys, not an unrelated subkey.
# Accept every key in a multi-key download only when it is independently
# pinned for this exact distribution/release.
actual=$(GNUPGHOME="$work/gpg" gpg --batch --quiet --with-colons --show-keys "$work/key.asc" |
    awk -F: '$1=="pub" {want=1; next} $1=="sub" {want=0}
        $1=="fpr" && want {print toupper($10); want=0}')
printf '%s\n' "$actual" | grep -Fxq "$fingerprint" || {
    echo "Vendor primary GPG fingerprint mismatch for $distro $release; refusing to download" >&2
    exit 3
}
while IFS= read -r primary; do
    [[ -n "$primary" ]] || { echo "Empty RPM signing key fingerprint" >&2; exit 3; }
    if [[ "$primary" != "$fingerprint" ]]; then
        echo "Unrecognized additional RPM publisher key in $key_url; refusing to import" >&2
        exit 3
    fi
done <<< "$actual"
# Only the fingerprint-pinned active publisher key is imported into RPM's
# isolated trust DB. GnuPG works in a disposable private temporary home.
GNUPGHOME="$work/gpg" gpg --batch --quiet --import "$work/key.asc" || {
    echo "Cannot parse official vendor GPG key material" >&2
    exit 3
}
GNUPGHOME="$work/gpg" gpg --batch --armor --export "$fingerprint" > "$work/trusted-key.asc"
[[ -s "$work/trusted-key.asc" ]] || {
    echo "Unable to isolate current vendor signing key" >&2
    exit 3
}
trusted_primary=$(GNUPGHOME="$work/gpg" gpg --batch --quiet --with-colons \
    --show-keys "$work/trusted-key.asc" |
    awk -F: '$1=="pub" {want=1; next} $1=="sub" {want=0}
        $1=="fpr" && want {print toupper($10); want=0}')
[[ "$trusted_primary" == "$fingerprint" ]] || {
    echo "Current vendor signing key export contains an unexpected identity" >&2
    exit 3
}
rpm --dbpath "$work/db" --initdb
rpm --dbpath "$work/db" --import "$work/trusted-key.asc" || {
    echo "Current vendor signing key was rejected by WSL RPM crypto policy" >&2
    exit 3
}
# Only explicit official repos, no host repos, isolated unprivileged cache.
args=("--releasever=$release" "--forcearch=x86_64"
    "--setopt=module_platform_id=platform:el$release"
    "--setopt=reposdir=$work/repos" "--setopt=cachedir=$work/cache"
    "--setopt=logdir=$work/log" "--disablerepo=*")
index=0
for url in "${repos[@]}"; do
    index=$((index + 1))
    id="bp-$index"
    args+=("--repofrompath=$id,$url" "--enablerepo=$id"
        "--setopt=$id.gpgcheck=1" "--setopt=$id.repo_gpgcheck=0"
        "--setopt=$id.gpgkey=file://$work/trusted-key.asc")
done
echo "WSL Ubuntu: resolving vendor-signed $distro $release QEMU Guest Agent RPM dependencies..."
dnf "${args[@]}" download --resolve --alldeps --downloaddir="$output" qemu-guest-agent
shopt -s nullglob
rpms=("$output"/*.rpm)
(( ${#rpms[@]} > 0 )) || { echo "No RPM files downloaded" >&2; exit 4; }
found=false
signature_failures=0
for pkg in "${rpms[@]}"; do
    name="$(basename "$pkg")"
    case "$name" in qemu-guest-agent-*.rpm) found=true ;; esac
    # RPM itself must verify the vendor signature using the isolated,
    # fingerprint-pinned publisher key. Check exit status AND require explicit
    # signature verification evidence; digest-only success is not sufficient.
    status=0
    signature="$(rpm --dbpath "$work/db" --checksig "$pkg" 2>&1)" || status=$?
    rejected=false
    reason=''
    if (( status != 0 )); then
        reason="RPM verification returned exit $status"
        rejected=true
    elif [[ "$signature" == *NOKEY* ||
            "$signature" == *"NOT OK"* ||
            "$signature" == *"not signed"* ||
            "$signature" == *"Policy rejects"* ]]; then
        reason="RPM reported an untrusted, missing or rejected signature"
        rejected=true
    elif [[ "$signature" != *"signatures OK"* &&
            "$signature" != *"signatures and digests OK"* &&
            "$signature" != *"signature OK"* &&
            "$signature" != *"Signature"*": OK"* ]]; then
        reason="No recognized verified signature in RPM output"
        rejected=true
    fi
    if [[ "$rejected" == true ]]; then
        signature_failures=$((signature_failures + 1))
        # Keep the package pool untrusted; the Windows launcher will not
        # publish it. Print the precise RPM and the vendor crypto error rather
        # than only returning the generic exit-5 summary.
        if (( signature_failures <= 8 )); then
            echo "Rejected Alma/Rocky/CentOS RPM: $name ($reason)" >&2
            printf '%s\n' "$signature" >&2
            echo 'Verbose RPM signature evidence:' >&2
            rpm --dbpath "$work/db" --checksig --verbose "$pkg" >&2 || true
        fi
    fi
done
if (( signature_failures > 0 )); then
    echo "$signature_failures of ${#rpms[@]} RPMs failed vendor-signature verification." >&2
    if (( signature_failures > 8 )); then
        echo 'Only the first eight failures were expanded; no bundle was approved.' >&2
    fi
    echo "No WSL global RPM trust or crypto policy was changed." >&2
    exit 5
fi
[[ "$found" == true ]] || { echo "QEMU Guest Agent RPM missing from resolved set" >&2; exit 4; }
printf 'format=bareprox-linux-offline-v1\ndistro=%s\nrelease=%s\narchitecture=x86_64\nmanager=%s\nsource_image=WSL-Ubuntu-official-repositories\n' \
    "$distro" "$release" "$manager" > "$output/bundle.properties"
(cd "$output"; sha256sum -- *.rpm | LC_ALL=C sort -k2) > "$output/SHA256SUMS"
: > "$output/required-packages.txt"
: > "$output/resolver-notes.txt"
: > "$output/unresolved-packages.txt"
{
    echo "Distro: $distro $release"
    echo "Vendor signing key fingerprint: $fingerprint"
    echo "Signing key source: $key_url"
    echo 'Official repository URLs:'
    printf '%s\n' "${repos[@]}"
    echo 'WSL download only; review target dependencies and redistribution license.'
} > "$output/PROVENANCE.txt"
echo "WSL RPM bundle ready: ${#rpms[@]} vendor-signed packages."
