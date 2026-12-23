# Daelink for Linux

Your phone. On your laptop. See and control an Android phone, hear it, get its notifications and move files
both ways, over the cable or the phone's own hotspot. Nothing goes through the internet.

This is the Linux edition of Daelink. It does what the Windows app does and uses the same phone companion app,
so a phone linked on one works the same way on the other.

## Install

1. Download `Daelink-linux-x86_64.tar.gz` from the [releases page](https://github.com/ken-muritu/daelink/releases)
   and unpack it: `tar -xzf Daelink-linux-x86_64.tar.gz`
2. Run the installer from the unpacked folder: `cd Daelink && ./install.sh`
3. Open **Daelink** from your app menu, or run `daelink`.

`./install.sh` needs no password. It copies the app to `~/.local/share/daelink`, adds the menu entry and icon,
and a `daelink` command in `~/.local/bin`.

`./install.sh --system` asks for your password once and adds two things:

- a password or fingerprint check on this laptop before a new phone is linked (through polkit, the same sign-in
  your desktop uses);
- a USB rule so the phone's debugging interface can be reached without root, for the few desktops that do not
  already allow it.

`./uninstall.sh` removes it again (`--purge` also removes your settings).

### What it needs

- A 64-bit Intel/AMD Linux with a desktop (GNOME, KDE Plasma, Cinnamon, Xfce and others; Wayland or X11).
- Python 3.8 or newer with PyGObject and GTK 4.6 or newer (dragging or copying phone files out needs GTK 4.8).
  The installer checks and prints the exact command if anything is missing:

  | Distribution | Command |
  | --- | --- |
  | Ubuntu, Debian, Mint, Pop!_OS | `sudo apt-get install python3 python3-gi gir1.2-gtk-4.0` |
  | Fedora | `sudo dnf install python3 python3-gobject gtk4` |
  | Arch, Manjaro | `sudo pacman -S python python-gobject gtk4` |
  | openSUSE | `sudo zypper install python3 python3-gobject typelib-1_0-Gtk-4_0 gtk4` |

- scrcpy and adb come in the download (the official scrcpy build). On other processors, install `scrcpy` and
  `adb` with your package manager and Daelink uses those.

Optional extras, used when they are there:

- `freerdp3-x11` (FreeRDP): for **Desktop**, another laptop's full desktop. Remmina is used if FreeRDP is missing, with its
  own window and certificate settings.
- `wl-clipboard`: on Wayland, lets Daelink copy a code (OTP, M-Pesa) while another window is in front. Without it
  the notification has a **Copy** button instead.
- `ffmpegthumbnailer`, `totem` or `ffmpeg`: video thumbnails in the Files window. `poppler-utils`: PDF previews.

## On the phone (once)

1. Settings › About phone › tap **Build number** seven times, then Settings › Developer options › turn on
   **USB debugging**.
2. Plug the phone in and press **Connect by cable** in Daelink. Tick **Always allow from this computer** on the
   phone and tap **Allow**.
3. For fingerprint-confirmed linking, install the Daelink companion app (`Daelink-companion.apk` on the releases
   page). Without it the phone is linked by the Allow prompt alone.

## Differences from the Windows app

| | Windows | Linux |
| --- | --- | --- |
| Show/hide key | Ctrl+Alt+P, always | Ctrl+Alt+P where the desktop lets apps ask for a global key (GNOME 48+, KDE Plasma 6); the desktop asks you to approve it the first time. Elsewhere, or if you decline, add a keyboard shortcut in your system settings that runs `daelink --toggle` |
| Hiding the phone window | Minimises it | Closes it and opens it again when shown. Linux desktops do not let one app minimise another app's window; the phone is not touched either way |
| Tray icon | Always | Where the desktop has a tray (KDE, Cinnamon, Xfce, MATE, Budgie; GNOME with the AppIndicator extension, which Ubuntu ships). Without one, closing the panel minimises it instead of hiding it |
| Laptop sign-in before linking | Windows Hello | polkit password or fingerprint, after `./install.sh --system`. On a desktop with no polkit prompt (some bare window managers) this step is skipped and the phone's fingerprint check alone links it |
| Connect by Wi-Fi | The phone's hotspot or USB tether | Those, and also when phone and laptop are on the same Wi-Fi: connect by cable once and Daelink remembers where the phone is (and checks it is the same phone) |
| Moving laptop files to the phone | Recycle Bin | Trash. A file on a drive with no Trash is left in place and Daelink says so |
| Panel layout | One panel of buttons | One card per device (phone, other laptops) with its state and one main action, and a first-run question that leads into the right flow |
| Other laptops (Tailscale) | The same: a card per laptop, Add, Terminal (OpenSSH), Desktop (Remote Desktop) | Link a Windows laptop and open a Terminal or Remote Desktop on it from its card |

Connect over Wi-Fi also finds the phone over Tailscale. After a phone restart, turn Wireless debugging on and connect once on the same Wi-Fi: Daelink reopens port 5555, so the Tailscale route works again.

## Run from the source

```sh
linux/build.sh            # makes linux/dist/Daelink and the tar.gz (downloads and checks scrcpy)
linux/dist/Daelink/daelink
python3 -m unittest discover -s linux/tests
```

Settings are in `~/.config/Daelink/settings.json`. Set `DAELINK_DEBUG=1` to print each status line.

## What has been tested

Tested end to end on Ubuntu 26.04 (GNOME 50, Wayland and the X11 backend) with a Samsung Galaxy A20s on
Android 11: cable and Wi-Fi mirroring, USB tethering, the tray, notifications, linking by fingerprint, and every
Files operation with checksums. The installer's package hints for Fedora, Arch and openSUSE, the `--system`
step run from a terminal, and the fallback to a system-installed scrcpy have not been run on those systems yet.

## Other laptops (Linux panel)

Daelink can also link your **Windows laptop** to your Linux laptop and control it from anywhere, over [Tailscale](https://tailscale.com)
(a private link; nothing is opened to the internet). In the panel choose **Other laptops... > Add a Windows laptop**, pick the laptop,
type its Windows user name, and paste the one line Daelink shows into PowerShell (as administrator) on that laptop. Daelink serves the
setup script itself over Tailscale and finishes by itself when the key works. Then use **Terminal** or **Desktop** (Remote Desktop) per laptop;
the card shows which links are up. Key-only SSH, Remote Desktop only from Tailscale addresses. Command line: `daelink laptop add|setup|check|terminal|desktop|list|remove`.
The setup script is in `linux/daelink/data/setup.ps1` and undoes with `-Undo`.

**Desktop** asks for the Windows password (not the PIN), does not save it, and fills the screen; Ctrl+Alt+Enter leaves and
returns. It takes over the session that is open on that laptop, whose own screen then stays locked, so **Screen** shows
"locked" until someone unlocks it there or you use Desktop again. The laptop's certificate is checked over the paired SSH link.

**The phone window** has the phone's real size and rounded corners, with no title bar, on screens at 100% scale with Xwayland or
X11; it is made smaller if it would not fit. Move it with Super+drag and close it with your desktop's close-window shortcut or
from Daelink. On scaled screens it is an ordinary window. If the phone never asks "Allow USB debugging?", an old unanswered
question is blocking it: Daelink waits 8 seconds and then opens pairing, which does not need that question.
