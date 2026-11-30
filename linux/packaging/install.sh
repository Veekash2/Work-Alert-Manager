#!/usr/bin/env bash
# Pipeline Watch for Linux — installs for your user only (no sudo needed):
#   ~/.local/share/pipelinewatch/PipelineWatch   the app (it can update itself here)
#   ~/.local/bin/pipelinewatch                   command to start it
#   app-menu entry + icon
# Run:   ./install.sh            Uninstall:   ./install.sh --uninstall
set -euo pipefail

APP_DIR="$HOME/.local/share/pipelinewatch"
BIN_LINK="$HOME/.local/bin/pipelinewatch"
DESKTOP="$HOME/.local/share/applications/pipelinewatch.desktop"
ICON="$HOME/.local/share/icons/hicolor/256x256/apps/pipelinewatch.png"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if [[ "${1:-}" == "--uninstall" ]]; then
  pkill -f "$APP_DIR/PipelineWatch" 2>/dev/null || true
  rm -rf "$APP_DIR" "$BIN_LINK" "$DESKTOP" "$ICON" "$HOME/.config/autostart/pipelinewatch.desktop"
  echo "Pipeline Watch removed. (Your settings stay in ~/.config/PipelineWatch — delete that folder to remove them too.)"
  exit 0
fi

mkdir -p "$APP_DIR" "$(dirname "$BIN_LINK")" "$(dirname "$DESKTOP")" "$(dirname "$ICON")"
install -m 755 "$HERE/PipelineWatch" "$APP_DIR/PipelineWatch"
install -m 644 "$HERE/pipelinewatch.png" "$ICON"
ln -sf "$APP_DIR/PipelineWatch" "$BIN_LINK"
sed "s|@EXEC@|$APP_DIR/PipelineWatch|; s|@ICON@|$ICON|" "$HERE/pipelinewatch.desktop" > "$DESKTOP"
command -v update-desktop-database >/dev/null && update-desktop-database "$(dirname "$DESKTOP")" 2>/dev/null || true

echo "✔ Pipeline Watch installed. Start it from your app menu, or run: pipelinewatch"

# Check what it needs to run, and print the install command for this system's package manager.
LDC="$(command -v ldconfig || echo /sbin/ldconfig)"
has_lib() { "$LDC" -p 2>/dev/null | grep -q "$1"; }
need_webkit=0; need_notify=0; need_xdg=0; need_audio=0
has_lib 'libwebkit2gtk-4.1.so.0' || need_webkit=1
{ has_lib 'libnotify.so.4' && command -v notify-send >/dev/null; } || need_notify=1
command -v xdg-open >/dev/null || need_xdg=1
command -v pw-play >/dev/null || command -v paplay >/dev/null || command -v mpv >/dev/null || need_audio=1

if (( need_webkit + need_notify + need_xdg + need_audio )); then
  pkgs=(); mgr=""
  if command -v apt-get >/dev/null; then
    mgr="sudo apt install"
    (( need_webkit )) && pkgs+=(libwebkit2gtk-4.1-0); (( need_notify )) && pkgs+=(libnotify4 libnotify-bin)
    (( need_xdg )) && pkgs+=(xdg-utils); (( need_audio )) && pkgs+=(pulseaudio-utils)
  elif command -v dnf >/dev/null; then
    mgr="sudo dnf install"
    (( need_webkit )) && pkgs+=(webkit2gtk4.1); (( need_notify )) && pkgs+=(libnotify)
    (( need_xdg )) && pkgs+=(xdg-utils); (( need_audio )) && pkgs+=(pipewire-utils)
  elif command -v pacman >/dev/null; then
    mgr="sudo pacman -S"
    (( need_webkit )) && pkgs+=(webkit2gtk-4.1); (( need_notify )) && pkgs+=(libnotify)
    (( need_xdg )) && pkgs+=(xdg-utils); (( need_audio )) && pkgs+=(pipewire-audio)
  elif command -v zypper >/dev/null; then
    mgr="sudo zypper install"
    (( need_webkit )) && pkgs+=(libwebkit2gtk-4_1-0); (( need_notify )) && pkgs+=(libnotify-tools)
    (( need_xdg )) && pkgs+=(xdg-utils); (( need_audio )) && pkgs+=(pipewire-tools)
  fi
  echo
  if [[ -n "$mgr" ]]; then
    echo "It also needs a few system packages that aren't installed yet:"
    echo "  $mgr ${pkgs[*]}"
  else
    echo "It also needs: WebKitGTK 4.1, libnotify, xdg-utils and an audio player (PipeWire, PulseAudio or mpv)."
  fi
fi
