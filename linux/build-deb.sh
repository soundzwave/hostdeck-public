#!/bin/sh
# Pure Python + shared web assets: the same .deb runs on ARM64 and x86_64.
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
version=${1:-0.1.0~beta+linux.2}
case "$version" in ''|*[!0-9A-Za-z.+~:-]*) echo 'Invalid Debian version' >&2; exit 2;; esac
out="$root/dist"
mkdir -p "$out"
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT HUP INT TERM
install -d "$stage/DEBIAN" "$stage/usr/lib/hostdeck/linux" "$stage/usr/bin" \
    "$stage/usr/share/applications" "$stage/usr/share/icons/hicolor/scalable/apps" \
    "$stage/usr/share/doc/hostdeck"
cp -R "$root/linux/hostdeck_linux" "$stage/usr/lib/hostdeck/linux/"
find "$stage" -type d -name __pycache__ -exec rm -rf -- {} +
cp -R "$root/web" "$root/lang" "$stage/usr/lib/hostdeck/"
cp "$root/linux/bridge.js" "$root/linux/home-adapter.js" "$root/linux/sidebar-adapter.js" "$root/linux/linux.css" "$stage/usr/lib/hostdeck/linux/"
install -m 755 "$root/linux/hostdeck" "$stage/usr/bin/hostdeck"
install -m 644 "$root/linux/hostdeck.desktop" "$stage/usr/share/applications/"
install -m 644 "$root/assets/icon.svg" "$stage/usr/share/icons/hicolor/scalable/apps/hostdeck.svg"
install -m 644 "$root/LICENSE" "$stage/usr/share/doc/hostdeck/copyright"
install -m 644 "$root/THIRD-PARTY-NOTICES.md" "$root/linux/README.md" "$stage/usr/share/doc/hostdeck/"
cat > "$stage/DEBIAN/control" <<EOF
Package: hostdeck
Version: $version
Section: net
Priority: optional
Architecture: all
Maintainer: soundzwave
Depends: python3 (>= 3.11), python3-gi, gir1.2-gtk-4.0, gir1.2-webkit-6.0, python3-paramiko (>= 3.0), python3-cryptography, python3-serial
Recommends: fonts-dejavu-mono
Suggests: freerdp-wayland | freerdp3-wayland, freerdp-sdl | freerdp3-sdl, freerdp-x11 | freerdp3-x11
Description: Hostdeck network engineering console for Linux
 SSH, SFTP, Telnet, serial, VNC, device web interfaces and local PTYs
 in a native GTK4 window. Supports ARM64 and x86_64 Debian systems.
EOF
find "$stage" -type d -exec chmod 755 {} +
find "$stage" -type f -exec chmod 644 {} +
chmod 755 "$stage/usr/bin/hostdeck"
dpkg-deb --root-owner-group --build "$stage" "$out/hostdeck_${version}_all.deb"
