# Changelog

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
