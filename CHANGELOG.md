# Changelog

## 1.2.1 - 2026-12-11

- **Start with Windows is now on by default**: the tray app turns it on the first time it runs (this includes upgrading from an earlier version). If you turn it off, it stays off.
- Uninstall also removes the tray app's per-user preference.

## 1.2.0 - 2026-12-10

- **Wi-Fi sign-in pages:** when a hotel, café or airport sign-in page is in the way of Quad9, DNS Switch pauses Quad9 so the page can load and turns encrypted Quad9 back on by itself once you're online. Tray notifications for both; clicking the first opens the sign-in page.
- **Rules per network:** click Network in the panel to always use Quad9, the Cloudflare One client or normal DNS on that network. Rules apply whenever you connect; your usual choice applies elsewhere. Settings > Network rules lists them.
- Networks that block Quad9 are detected and shown (*Quad9 blocked here*), with a notification; nothing is changed without you.
- Fixed: clicking an item in a settings submenu (such as Diagnostics) could close the panel before the click registered.

## 1.1.0 - 2026-12-10

- **One-file setup:** `DnsSwitch-Setup-<version>.exe` replaces the zip and its scripts. Run it, click Install, done. `/S` installs silently.
- Uninstalling from Settings > Apps now uses the setup program (with a confirmation and a final message) instead of a PowerShell script; `--uninstall /S` for no dialogs.
- Install and uninstall no longer start PowerShell windows; the last uninstall step is done by the service program (`DnsSwitchService.exe --cleanup`).
- Upgrading from 1.0.0 removes its old uninstall scripts.

## 1.0.0 - 2026-12-10

First release.

- Tray app with one toggle to switch Windows DNS between Quad9 and the Cloudflare One client, or back to your own settings.
- Encrypted DNS (DNS over HTTPS) for Quad9 on Windows 11, with a built-in packet-capture check that no plain DNS leaves the PC.
- Saves each network adapter's own DNS settings (IPv4 and IPv6) before changing them, and restores them on off, on switching to Cloudflare, and on uninstall.
- Follows the Cloudflare One client when it's used directly; respects an organisation-locked client.
- Windows 10 support with encryption greyed out.
- Background service for the admin-only work, so there are no UAC prompts after installing.
- Light and dark theme, per-monitor DPI scaling, auto-hide taskbar aware placement.
- Self-elevating install and uninstall scripts, Settings > Apps entry, release zip with SHA-256 checksums.
