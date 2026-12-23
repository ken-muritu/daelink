#!/bin/sh
# Removes Daelink for the current user. Your settings in ~/.config/Daelink are kept unless you pass --purge.
set -eu
data="${XDG_DATA_HOME:-$HOME/.local/share}"
config="${XDG_CONFIG_HOME:-$HOME/.config}"
cache="${XDG_CACHE_HOME:-$HOME/.cache}"
if [ -x "$HOME/.local/bin/daelink" ]; then "$HOME/.local/bin/daelink" --quit >/dev/null 2>&1 || true; fi
rm -f "$HOME/.local/bin/daelink" "${data:?}/applications/tech.daelus.Daelink.desktop" "${data:?}/applications/tech.daelus.Daelink.Screen.desktop" \
      "${data:?}/applications/tech.daelus.Daelink.Desktop.desktop" \
      "${data:?}/icons/hicolor/256x256/apps/tech.daelus.Daelink.png" "${config:?}/autostart/daelink.desktop"
rm -rf "${data:?}/daelink" "${cache:?}/Daelink"
if [ "${1:-}" = "--purge" ]; then rm -rf "${config:?}/Daelink"; fi
if [ -f /usr/share/polkit-1/actions/tech.daelus.daelink.policy ] || [ -f /etc/udev/rules.d/51-daelink-android.rules ]; then
    echo "To remove the admin parts too, run:"
    echo "  sudo rm -f /usr/share/polkit-1/actions/tech.daelus.daelink.policy /etc/udev/rules.d/51-daelink-android.rules"
fi
echo "Daelink is removed."
