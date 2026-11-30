#!/usr/bin/env bash
# Builds the Linux release files from a published binary:
#   PipelineWatch-linux-x64                       the bare binary (used by the in-app updater)
#   pipelinewatch_amd64.deb                       installer for Ubuntu/Debian (sudo apt install ./file.deb)
#   PipelineWatch-linux-x64.tar.gz                binary + install.sh for any distro, installs for your user
# File names carry no version, so ".../releases/latest/download/<name>" links (the website) always get the newest.
# Usage: build-packages.sh <version> <path-to-PipelineWatch-binary> <output-dir>
set -euo pipefail
VERSION="$1"; BIN="$2"; OUT="$3"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ICON_SRC="$HERE/../icon.png"
mkdir -p "$OUT"
WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT

# 1) bare binary for the updater
install -m 755 "$BIN" "$OUT/PipelineWatch-linux-x64"

# 2) .deb
DEB="$WORK/deb"
install -Dm 755 "$BIN" "$DEB/opt/pipelinewatch/PipelineWatch"
install -Dm 644 "$ICON_SRC" "$DEB/usr/share/icons/hicolor/256x256/apps/pipelinewatch.png"
mkdir -p "$DEB/usr/bin" "$DEB/usr/share/applications" "$DEB/DEBIAN"
ln -s /opt/pipelinewatch/PipelineWatch "$DEB/usr/bin/pipelinewatch"
sed "s|@EXEC@|/opt/pipelinewatch/PipelineWatch|; s|@ICON@|pipelinewatch|" "$HERE/pipelinewatch.desktop" > "$DEB/usr/share/applications/pipelinewatch.desktop"
SIZE_KB=$(du -sk "$DEB" | cut -f1)
cat > "$DEB/DEBIAN/control" <<EOF
Package: pipelinewatch
Version: $VERSION
Section: devel
Priority: optional
Architecture: amd64
Installed-Size: $SIZE_KB
Depends: libwebkit2gtk-4.1-0, libgtk-3-0, libnotify4, libnotify-bin, xdg-utils
Recommends: pulseaudio-utils | pipewire-bin, mpv
Maintainer: Pipeline Watch <noreply@github.com>
Homepage: https://github.com/Veekash2/Work-Alert-Manager
Description: Watches GitLab pipelines and staging, alarms when something breaks
 Desktop app that watches a GitLab project's main pipeline, staging deploys and
 staging-sync emails, shows who merged what, and sounds an alarm when something
 goes red. Same dashboard as the Windows version.
EOF
dpkg-deb --root-owner-group --build "$DEB" "$OUT/pipelinewatch_amd64.deb" >/dev/null

# 3) .tar.gz with install script
TGZ="$WORK/PipelineWatch-$VERSION-linux-x64"
mkdir -p "$TGZ"
install -m 755 "$BIN" "$TGZ/PipelineWatch"
install -m 755 "$HERE/install.sh" "$TGZ/install.sh"
install -m 644 "$ICON_SRC" "$TGZ/pipelinewatch.png"
install -m 644 "$HERE/pipelinewatch.desktop" "$TGZ/pipelinewatch.desktop"
cat > "$TGZ/README.txt" <<EOF
Pipeline Watch $VERSION for Linux (x64)

Install for your user:   ./install.sh
Uninstall:               ./install.sh --uninstall
Needs: WebKitGTK 4.1, libnotify, xdg-utils, an audio player — install.sh tells you the exact command.
EOF
tar -C "$WORK" -czf "$OUT/PipelineWatch-linux-x64.tar.gz" "PipelineWatch-$VERSION-linux-x64"

ls -la "$OUT"
