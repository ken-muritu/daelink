# Azure VMs in Daelink

Daelink can open and keep connected a set of remote Windows machines (for example four Azure VMs) from your phone or
any of your laptops, with one tap. It needs one small service on the laptop that holds the Remote Desktop windows (the
"host laptop"), reached over Tailscale.

## What runs on the host laptop (Windows)

- `vm4.ps1` connects every VM that is not connected (`mstsc /v:<address>`, using the credentials saved in Windows),
  and tiles the new windows into the screen's corners. It skips when the file `paused` exists or there is no internet.
  `-Only WVM2` reconnects one machine; `-Dry` only reports.
- A scheduled task runs `vm4.ps1` every two minutes and at logon (the watchdog), in your signed-in session.
- `vmctl.ps1` is a tiny HTTP service on the laptop's Tailscale address (port 8765). Every request needs the secret token
  in `token.txt`. It serves a control page and `/api/status`, `/api/open`, `/api/reconnect?vm=`, `/api/pause`, `/api/resume`.

Edit the VM names and addresses at the top of both scripts. Make the token with `openssl rand -hex 16` and keep it out
of git. Register both scripts as scheduled tasks that run as your user, "only when logged on".

## In Daelink

Paste the link `http://<tailscale address>:8765/?t=<token>` once:

- Windows and Linux: the **Azure VMs** card on the home screen, **Set link...**.
- Android companion: **Azure VMs**, **Set VM link**; it opens the control page in the browser.

The card shows how many VMs are connected, and offers Open all, Reconnect for any that are down, Pause or Resume the
watchdog, and Open page. The link stays on the device and only works on your Tailscale network.

## Control a VM from the phone, inside Daelink

The Android app has the Remote Desktop engine built in (FreeRDP, Apache-2.0). The AZURE VMS section lists your VMs with a
**Control** button each. It pauses the watchdog for that VM (up to 4 hours), takes the VM from the host laptop and opens a live,
touch-controlled session. The VM password is asked once and kept encrypted by the phone's hardware keystore. **Hand back**
reconnects the host laptop's window and clears the pause. While the phone holds a VM, the host's window for it is disconnected,
because a VM allows one session at a time. The control page has the same Control and Hand back buttons for any other RDP app.

The app now has the internet permission (a session needs it) and allows plain http for the control link, which only travels
inside your Tailscale network. The engine's camera, microphone and storage permissions are removed, and its own screens are not
reachable from other apps.

## Your own computers too

The control service also lists the laptops (MY COMPUTERS: name, Tailscale address, RDP port, user, optional graphics mode) so the
phone can see and control them with the same session screen. Windows: turn Remote Desktop on (a Pro edition) and sign in with the
account's password. Linux (GNOME): `grdctl rdp set-tls-cert/set-tls-key/set-credentials` then `grdctl rdp enable`; it shares the
live screen. Connecting to a Windows laptop takes over whoever is viewing it. Some machines drop a default-graphics session;
`gfx: rfx` in the entry fixes that.

## Honest limits

- A remote machine allows one session at a time. If another computer connects to it, the host laptop's window is taken.
- The service is plain HTTP inside your Tailscale network, protected by the token. Do not expose it elsewhere.
- Daelink does not simulate activity inside the VMs. It only connects and reconnects windows.
