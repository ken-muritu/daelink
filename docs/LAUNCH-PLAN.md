# Daelink launch plan: one app to link and control your devices

Goal: someone with no technical help installs Daelink, links a second device in under 3 minutes, and it keeps working across networks, reboots and sleep. Minimal screens, plain words, no step they could get wrong.

## Principles
1. **One front door.** A Home screen of device cards (phone, laptops). Each card has ONE primary action (Open) and a one-line honest status. Everything else is behind a small menu.
2. **Add a device = one flow**: pick what it is, do one thing, Daelink finishes by itself and says so. Never ask for a value Daelink can find (Tailscale peers, phone address, Windows user name).
3. **Hide the plumbing.** Say "private link", not Tailscale/SSH/RDP, except in an Advanced line. Daelink checks and fixes the link itself; every failure names ONE next action.
4. **Every state has a screen.** No blank panels, no raw errors. Each state below maps to a message and a button.
5. **Undo everywhere.** Each setup has a removal that restores the machine.

## Device and state matrix (each cell needs a designed state and a test)
| Area | States |
|---|---|
| This laptop | first run, returning, no internet, private link not installed / not signed in / signed in |
| Phone | cable, same Wi-Fi, hotspot, USB tether, away from home (private link), phone off, USB debugging off, Android < 11 |
| Windows laptop | not set up, set up, asleep/off, locked screen, Windows Home (no desktop), different account, password changed |
| Any link | key missing/refused, port blocked, IP changed, slow/offline, two devices with the same name |
| Platforms | controller: Linux (done), Windows (app exists, laptops missing), macOS (not started); target: Windows (done), Linux, macOS |

## Work, in order (each step ends with CI green and a manual run)
1. **Clean-machine proof** (done): CI runs the Windows setup on a fresh Windows machine, checks every claim, then undoes it.
2. **Home screen** (Linux): replace the button stack with device cards + "Add a device"; first-run wizard of at most 3 screens; status checks run in the background and update the cards.
3. **Private link built in**: Daelink installs/signs in the link itself (one confirmation) so nobody visits another site; show a QR/short code to sign in the other device.
4. **Failure copy + self-repair**: one "Fix it" button per card that retries wake, reconnect, key refresh, and tells what it did.
5. **Windows app parity**: same Home, same laptops flow (control Windows→Windows, Windows→Linux).
6. **Linux as a target** (setup script for Linux laptops), then macOS controller.
7. **Website**: one page: what it is (10 words), 3 steps with real screenshots, download button that detects the OS, a Connect page per device, short troubleshooting by symptom. Remove anything that is not on the path to "installed and linked".
8. **Launch gates**: fresh-install test on Ubuntu, Fedora, Debian and Windows 10/11; reboot and sleep recovery; travel test (home Wi-Fi to hotspot to school Wi-Fi); keyboard-only and screen-reader pass; uninstall leaves nothing behind; privacy statement matches behaviour (nothing leaves the user's devices).

## Measures
Time to first link (target under 3 minutes), steps where a tester hesitates (target 0), setups that finish without help (target 9 of 10 friends).
