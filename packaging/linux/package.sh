#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C

if [[ $# != 3 ]]; then
    echo 'Usage: package.sh <published-linux-x64-directory> <version> <output-directory>' >&2
    exit 2
fi

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
publish=$(realpath -- "$1")
version=$2
mkdir -p -- "$3"
output=$(realpath -- "$3")
app="$publish/WTF-NetWatch"

if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    echo 'Package version must have the form MAJOR.MINOR.PATCH.' >&2
    exit 2
fi

if [[ ! -x "$app" ]] || ! readelf -h "$app" | grep -q 'Advanced Micro Devices X86-64'; then
    echo 'The publish directory must contain the executable Linux x86_64 app.' >&2
    exit 2
fi

if command -v desktop-file-validate >/dev/null; then
    desktop-file-validate "$here/wtf-netwatch.desktop"
fi

work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
stage="$work/stage"
install -d -m 755 "$stage/usr/bin" "$stage/usr/lib/wtf-netwatch"
cp -a -- "$publish/." "$stage/usr/lib/wtf-netwatch/"
ln -s ../lib/wtf-netwatch/WTF-NetWatch "$stage/usr/bin/wtf-netwatch"
install -Dm644 "$here/wtf-netwatch.desktop" "$stage/usr/share/applications/wtf-netwatch.desktop"
install -Dm644 "$here/../../avalonia/Assets/netwatch.svg" "$stage/usr/share/icons/hicolor/scalable/apps/wtf-netwatch.svg"
chmod -R go-w "$stage/usr"

deb="wtf-netwatch_${version}-1_amd64.deb"
arch="wtf-netwatch-${version}-1-x86_64.pkg.tar.zst"
description='Desktop network monitoring and diagnostics'
project_url='https://github.com/AlexFirst404/wtf-netwatch'

install -d -m 755 "$stage/DEBIAN"
cat > "$stage/DEBIAN/control" <<EOF
Package: wtf-netwatch
Version: ${version}-1
Architecture: amd64
Maintainer: AlexFirst404
Section: net
Priority: optional
Installed-Size: $(du -sk -- "$stage/usr" | cut -f1)
Homepage: $project_url
Depends: libc6 (>= 2.35), libgcc-s1, libstdc++6, libgssapi-krb5-2, libssl3t64 | libssl3, libicu78 | libicu76 | libicu74 | libicu72 | libicu70, zlib1g, ca-certificates, tzdata, libx11-6, libice6, libsm6, libfontconfig1, libxext6, libxi6, libxrandr2, libxcursor1, libgl1, fonts-dejavu-core, libglib2.0-bin, xdg-utils, iproute2, iputils-ping, traceroute
Recommends: pkexec | policykit-1
Suggests: xwayland, iw, network-manager, systemd-resolved
Description: $description
 Graphical network monitoring with DNS, HTTPS, ping, route, VPN, proxy and
 speed diagnostics, incident history, notifications and local logs.
EOF
(
    cd -- "$stage"
    find usr -type f -print0 | sort -z | xargs -0 md5sum > DEBIAN/md5sums
)
dpkg-deb --root-owner-group -Zxz --build "$stage" "$work/$deb"

# Pacman's package metadata and integrity manifest, generated from the same payload as the .deb.
cat > "$stage/.PKGINFO" <<EOF
pkgname = wtf-netwatch
pkgbase = wtf-netwatch
pkgver = ${version}-1
pkgdesc = $description
url = $project_url
builddate = ${SOURCE_DATE_EPOCH:-$(date +%s)}
packager = NetWatch
size = $(du -sb -- "$stage/usr" | cut -f1)
arch = x86_64
xdata = pkgtype=pkg
depend = glibc>=2.35
depend = gcc-libs
depend = krb5
depend = libssl.so=3-64
depend = libcrypto.so=3-64
depend = icu
depend = zlib
depend = ca-certificates
depend = tzdata
depend = libx11
depend = libice
depend = libsm
depend = fontconfig
depend = libxext
depend = libxi
depend = libxrandr
depend = libxcursor
depend = libglvnd
depend = ttf-dejavu
depend = glib2
depend = xdg-utils
depend = iproute2
depend = iputils
depend = traceroute
optdepend = xorg-xwayland: launch in Wayland sessions
optdepend = iw: Wi-Fi information
optdepend = networkmanager: per-link DNS and Wi-Fi information
optdepend = systemd: systemd-resolved integration
optdepend = polkit: authorize updates from the application
EOF

(
    cd -- "$stage"
    bsdtar -cf - --format=mtree --options='!all,use-set,type,uid,gid,mode,time,size,md5,sha256,link' \
        --uid 0 --gid 0 --uname root --gname root .PKGINFO usr | gzip -n > .MTREE
    bsdtar -cf - --uid 0 --gid 0 --uname root --gname root .PKGINFO .MTREE usr \
        | zstd -q -6 -o "$work/$arch"
)

install -m 644 "$work/$deb" "$work/$arch" "$output/"
(
    cd -- "$output"
    sha256sum -- "$deb" "$arch" > SHA256SUMS
)
printf '%s\n' "$output/$deb" "$output/$arch" "$output/SHA256SUMS"
