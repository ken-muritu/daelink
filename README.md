# Daelink

Mirror and control an Android phone from a Windows or Linux laptop in one click. Daelink finds the phone over the cable,
the USB-tether network or the phone's Wi-Fi hotspot, and opens its screen at the phone's real-world size.
It is a small app for Windows (.NET) and Linux (Python + GTK 4), built on [scrcpy](https://github.com/Genymobile/scrcpy) and adb.

Site: https://daelink.daelus.co.ke

![Daelink panel](docs/panel.png)

## What it does

- **Connects on launch.** It tries the cable first, then the USB-tether gateway, then the hotspot gateway (port 5555).
  While the cable is in, it runs `adb tcpip 5555` so you can unplug later and stay connected.
- **Life-size window.** The window size comes from the phone's pixels and DPI and the monitor's physical size
  (read from EDID), so the phone on screen matches the phone in your hand. You can still resize it.
- **Sound on the PC or the phone.** Your choice is saved, and changing it reopens the mirror with or without `--no-audio`.
- **Light on the phone.** It streams at `--max-size=1024 --max-fps=30 --video-bit-rate=4M` to keep the phone cooler.
- **Check / fix.** This restarts the adb server, reconnects offline devices and reconnects over the network.
- **USB tethering.** It flips the switch in the phone's tethering settings for you. It never uses `svc usb setFunctions`,
  which can leave adb stuck offline.
- **Status lines.** It shows which links are up (USB tether, Wi-Fi, Bluetooth) and the phone's battery %,
  temperature (red at 45 °C or more) and data SIM network.
- **Tray icon.** Use it to open the panel, connect, pick where sound plays or quit. Closing the window hides it to the tray.
  You can turn on *Start with Windows*, which starts Daelink in the tray.
- **Phone screen off while mirroring.** The phone stays awake with its screen dark: cooler, saves battery, private.
- **Notifications on the PC.** New phone notifications pop up as Windows notifications; click one to open that app
  in the phone window. Read over adb, so there is no app to install on the phone. Nothing is stored or sent anywhere.
- **Codes to the clipboard.** One-time codes (OTP, verification codes) and M-Pesa transaction codes are copied to the
  PC clipboard the moment they arrive. Turn it off with one tick box.
- **Ctrl+Alt+P** anywhere shows or hides the phone window.
- **Transfer files** moves files both ways. Browse the phone (Camera, Screenshots, Downloads, WhatsApp, SD card or any folder), tick what you want, pick the laptop folder, then copy or move. To send, add files or folders, or drop them on the panel, then pick the phone folder. Moves delete the original only after the copy is checked by size; laptop originals go to the Recycle Bin. Photos sent to the phone show up in its Gallery. You can also drag files out of the phone list into Explorer. It works like File Explorer: search as you type (Enter searches subfolders or the whole phone), filter by type, a Recent view, thumbnails, a preview pane (Alt+P) for photos, videos, PDFs and text, back/forward/up, sorting, F2 rename, Del delete, Ctrl+Shift+N new folder, and Ctrl+C / Ctrl+V.
- **Connect by QR code** (Android 11+, same Wi-Fi network): on the phone open *Wireless debugging* › *Pair device with QR
  code* and scan the code on screen. No cable and no typing; the typed pairing code still works too. After a phone
  restart, turn Wireless debugging on and connect again without re-pairing.
- **Over Tailscale:** with Tailscale on the laptop and the phone, **Connect by Wi-Fi** also finds the phone on another
  network, as long as it has not restarted.
- **Heat and battery alerts** when the phone reaches 45 °C or drops to 15%.
- **Fingerprint-confirmed linking** (optional, with the Daelink companion app for Android): a new laptop is only
  trusted after Windows Hello on the PC and your fingerprint (or screen lock) on the phone. The phone signs a one-time
  challenge with a hardware-backed key; Daelink checks the signature before opening the phone. Unlink a laptop in the
  app and it has to be confirmed again. Without the app, nothing changes.
- **Updates.** Daelink checks GitHub for a newer release (at most once every six hours, also while it sits in the tray) and,
  when the phone window is closed, installs it by itself and restarts; an **Update** button is there if you prefer to click it.
  It can also update the companion app on a connected phone. Untick *Check for updates* to switch the check off, or
  *Install updates automatically* to install only on click.
- Only one copy runs at a time. Launching it again brings the panel forward and connects.

## Other phones

Daelink can open more than your own phone, such as a virtual phone or a spare one reached over Tailscale or the local network. Choose **Add or remove phones** (on Linux, **Add a phone...**) and give its name and `address:port`. Each saved phone gets its own **Open** button and its own window. A shortcut can open one directly with `Daelink.exe --phone "Name"` (Linux: `daelink --phone "Name"`). These windows stream at a lighter size and bitrate, because they usually cross a longer network.

## Install

1. Download `Daelink-win64.zip` from [Releases](https://github.com/ken-muritu/daelink/releases) and unzip it anywhere.
2. On the phone, turn on **Developer options → USB debugging**.
3. Plug in the cable, run `Daelink.exe`, and tap **Allow** on the phone the first time.

The zip contains `Daelink.exe` and the official scrcpy release (with its adb) in a `scrcpy-win64-v*` folder.
Keep that folder next to the exe. Daelink needs Windows 10 or 11, which already include .NET Framework 4.8.

Settings are saved in `%APPDATA%\Daelink\settings.json`:

```json
{ "sound": "pc", "title": "Phone" }
```

`title` is the phone window's name.

### Linux

Download `Daelink-linux-x86_64.tar.gz` from [Releases](https://github.com/ken-muritu/daelink/releases), then:

```sh
tar -xzf Daelink-linux-x86_64.tar.gz
cd Daelink && ./install.sh
```

Open **Daelink** from the app menu, or run `daelink`. It is made for Ubuntu, Debian, Fedora, Arch, openSUSE and
other distributions with Python 3 and GTK 4, on Wayland and X11, and has been tested on Ubuntu so far. The download includes the official scrcpy build
and its adb. See [linux/README.md](linux/README.md) for what it needs and how it differs from the Windows app.

## Notes

- After the phone restarts, Wi-Fi control is off. Plug in the cable once, or (Android 11+, after pairing once) turn
  Wireless debugging on and connect on the same Wi-Fi. Daelink then reopens port 5555, so Tailscale works again.
- Once Wi-Fi control is on, Android stops answering adb on the cable itself. Daelink then uses the USB-tether address.
- Unplugging the cable or restarting the phone turns USB tethering off. Click **Turn on USB tethering** to turn it on again.

## Build

Each push is built by GitHub Actions (`.github/workflows/build.yml`), and a `v*` tag publishes a release.
To build locally with the .NET SDK:

```
dotnet build Daelink.csproj -c Release -o out
```

Then put a scrcpy release folder next to `out\Daelink.exe`.

## Licence

Daelink is MIT licensed (see [LICENSE](LICENSE)). scrcpy and adb are Apache-2.0 and ship unmodified (see [NOTICE](NOTICE)).

## Other laptops (Windows and Linux)

Daelink can also link a **Windows laptop** to the laptop you are on, Windows or Linux, and control it from anywhere, over [Tailscale](https://tailscale.com)
(a private link; nothing is opened to the internet). In the panel choose **Other laptops... > Add a Windows laptop**, pick the laptop,
type its Windows user name, and paste the one line Daelink shows into PowerShell (as administrator) on that laptop. Daelink serves the
setup script itself over Tailscale and finishes by itself when the key works. Then use **Terminal** or **Desktop** (Remote Desktop) per laptop;
when that laptop shares its screen, **Screen** shows and controls it in a window (F11 for full screen), and on Windows **Keyboard** uses this laptop's keyboard and mouse on it with no window (push a screen edge or press Ctrl+Alt+K to switch and return);
the card shows which links are up. Desktop sound plays on a Bluetooth headset or speaker
connected to that laptop when you open it, otherwise on this one. Each card has
**Sound** (Auto, This laptop, That laptop) and **Mic** (off unless you turn it on; sent when sound plays on this laptop); both apply the next time Desktop opens. Key-only SSH, Remote Desktop only from Tailscale addresses. Same panel on both. Linux also has a command line: `daelink laptop add|setup|check|terminal|desktop|list|remove`.
The setup script is in `linux/daelink/data/setup.ps1` and undoes with `-Undo`.
