#!/bin/sh
# Installs Daelink for the current user: app menu entry, icon and a `daelink` command.
#   ./install.sh            install for this user (no password needed)
#   ./install.sh --system   also add the sign-in check for linking and the USB rule (asks for your password)
# Run it from the unpacked Daelink folder. Run ./uninstall.sh to remove everything again.
set -eu
here=$(dirname "$(readlink -f "$0")")
system=0
[ "${1:-}" = "--system" ] && system=1
if [ "$(id -u)" = "0" ]; then
    echo "Run install.sh as yourself, not with sudo. Use ./install.sh --system for the admin parts." >&2
    exit 1
fi

data="${XDG_DATA_HOME:-$HOME/.local/share}"
dest="$data/daelink"
bin="$HOME/.local/bin"

# ----- what Daelink needs from the system -----
missing=""
command -v python3 >/dev/null 2>&1 || missing="python3"
if [ -z "$missing" ] && ! python3 -c "import gi; gi.require_version('Gtk','4.0'); gi.require_version('Gdk','4.0'); gi.require_version('GdkPixbuf','2.0'); from gi.repository import Gtk, Gdk, GdkPixbuf, Gio" >/dev/null 2>&1; then
    missing="gtk4"
fi
if [ -n "$missing" ]; then
    echo "Daelink needs Python 3 with GTK 4. Install it, then run ./install.sh again:" >&2
    if command -v apt-get >/dev/null 2>&1; then echo "  sudo apt-get install python3 python3-gi gir1.2-gtk-4.0" >&2
    elif command -v dnf >/dev/null 2>&1; then echo "  sudo dnf install python3 python3-gobject gtk4" >&2
    elif command -v pacman >/dev/null 2>&1; then echo "  sudo pacman -S python python-gobject gtk4" >&2
    elif command -v zypper >/dev/null 2>&1; then echo "  sudo zypper install python3 python3-gobject typelib-1_0-Gtk-4_0 gtk4" >&2
    elif command -v apk >/dev/null 2>&1; then echo "  sudo apk add python3 py3-gobject3 gtk4.0" >&2
    else echo "  the packages are usually called python3, python3-gobject (PyGObject) and gtk4" >&2
    fi
    exit 1
fi
scrcpy_dir=$(ls -d "$here"/scrcpy-linux-* 2>/dev/null | sort -r | head -n 1)
if [ -z "$scrcpy_dir" ] || [ ! -x "$scrcpy_dir/scrcpy" ] || [ ! -x "$scrcpy_dir/adb" ]; then
    echo "The scrcpy-linux folder is missing from $here. Unpack the whole Daelink download and try again." >&2
    exit 1
fi
if ! "$scrcpy_dir/scrcpy" --version >/dev/null 2>&1; then
    echo "The bundled scrcpy does not run on this computer (it needs a 64-bit Intel/AMD Linux)." >&2
    echo "Install scrcpy and adb with your package manager instead; Daelink will use those." >&2
    if ! command -v scrcpy >/dev/null 2>&1 || ! command -v adb >/dev/null 2>&1; then exit 1; fi
fi

# ----- copy the app -----
if [ "$here" != "$dest" ]; then
    mkdir -p "$data"
    new="${dest:?}.new"
    rm -rf "${new:?}"
    mkdir -p "$new"
    cp -R "$here"/. "$new"/
    rm -rf "${dest:?}"
    mv "$new" "$dest"
fi
chmod +x "$dest/daelink" "$dest/install.sh" "$dest/uninstall.sh"
mkdir -p "$bin" "$data/applications" "$data/icons/hicolor/256x256/apps"
ln -sfn "$dest/daelink" "$bin/daelink"
cp "$dest/daelink.png" "$data/icons/hicolor/256x256/apps/tech.daelus.Daelink.png"
# A full path: some docks (COSMIC) do not find a user icon by name.
icon="$data/icons/hicolor/256x256/apps/tech.daelus.Daelink.png"
# Exec uses the desktop-entry quoting rules: wrap in double quotes and escape " ` $ \ with a backslash.
quoted=$(printf '%s' "$dest/daelink" | sed 's/[\\"`$]/\\&/g')
cat > "$data/applications/tech.daelus.Daelink.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Daelink
GenericName=Phone on your laptop
Comment=See and control your Android phone, and move files, without the internet
Exec="$quoted"
Icon=$icon
Terminal=false
Categories=Utility;
Keywords=phone;android;mirror;scrcpy;adb;files;
StartupNotify=true
StartupWMClass=tech.daelus.Daelink
Actions=toggle;

[Desktop Action toggle]
Name=Show or hide the phone
Exec="$quoted" --toggle
DESKTOP
# The Screen and Desktop windows have their own ids, so each needs an entry for the dock to show the icon.
for window in Screen Desktop; do
cat > "$data/applications/tech.daelus.Daelink.$window.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Daelink $window
Exec="$quoted"
Icon=$icon
Terminal=false
NoDisplay=true
StartupWMClass=tech.daelus.Daelink.$window
DESKTOP
done
if command -v update-desktop-database >/dev/null 2>&1; then update-desktop-database "$data/applications" >/dev/null 2>&1 || true; fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then gtk-update-icon-cache -q -t "$data/icons/hicolor" >/dev/null 2>&1 || true; fi
# An autostart entry made by an older copy must point at this one.
auto="${XDG_CONFIG_HOME:-$HOME/.config}/autostart/daelink.desktop"
if [ -f "$auto" ]; then
    grep -v '^Exec=' "$auto" > "$auto.tmp"
    printf 'Exec="%s" --tray\n' "$quoted" >> "$auto.tmp"
    mv "$auto.tmp" "$auto"
fi

# ----- admin parts -----
if [ "$system" = "1" ]; then
    echo "Adding the sign-in check and the USB rule (your password is needed once)..."
    sudo install -D -m 0644 "$dest/tech.daelus.daelink.policy" /usr/share/polkit-1/actions/tech.daelus.daelink.policy
    sudo install -D -m 0644 "$dest/51-daelink-android.rules" /etc/udev/rules.d/51-daelink-android.rules
    sudo udevadm control --reload >/dev/null 2>&1 || true
    sudo udevadm trigger --subsystem-match=usb >/dev/null 2>&1 || true
fi

echo "Daelink is installed. Find it in your app menu, or run: daelink"
case ":$PATH:" in
    *":$bin:"*) ;;
    *) echo "Note: $bin is not on your PATH, so use the app menu or run $bin/daelink" ;;
esac
if [ ! -f /usr/share/polkit-1/actions/tech.daelus.daelink.policy ]; then
    echo "Optional: ./install.sh --system adds a password/fingerprint check on this laptop before a new phone is linked."
fi
if [ -n "${WAYLAND_DISPLAY:-}" ] && ! command -v wl-copy >/dev/null 2>&1; then
    echo "Optional: install wl-clipboard so codes (OTP, M-Pesa) are copied even while another window is in front."
fi
echo "Show/hide key: Daelink asks your desktop for Ctrl+Alt+P. If your desktop does not offer that, add a keyboard"
echo "shortcut in your system settings that runs: $bin/daelink --toggle"
