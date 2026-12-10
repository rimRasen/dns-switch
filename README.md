# DNS Switch

A small Windows tray app for switching your DNS between **Quad9** (optionally encrypted with DNS over HTTPS) and the **Cloudflare One client**, with one big toggle, the way the Cloudflare client itself works.

<p>
  <img src="docs/screenshots/quad9-doh-dark.png" width="250" alt="Connected to Quad9 with encrypted DNS (dark theme)">
  <img src="docs/screenshots/cloudflare-light.png" width="250" alt="Connected through the Cloudflare One client (light theme)">
  <img src="docs/screenshots/off-dark.png" width="250" alt="Off: back to your normal DNS settings">
</p>

## Features

- **One toggle:** on uses your chosen provider; off puts your own DNS settings back exactly as they were (automatic, or the servers you had typed in).
- **Quad9:** sets `9.9.9.9` / `149.112.112.112` (and `2620:fe::fe` / `2620:fe::9`) on your Wi-Fi and Ethernet adapters, including adapters plugged in later.
- **Encrypted DNS for Quad9:** turns on Windows 11's built-in DNS over HTTPS to `dns.quad9.net`, with no fallback to plain DNS.
- **Cloudflare One client:** if it's installed, picking Cloudflare connects it and picking Quad9 or off disconnects it. If you use the Cloudflare app directly, DNS Switch notices and shows it.
- **Check:** watches the network for a few seconds (with Windows' `pktmon`) and tells you whether any lookups left your PC unencrypted.
- **Tray icon:** green = connected and encrypted, amber = connected but not encrypted, grey = off, red = the background service isn't running.
- Follows the Windows light/dark theme, scales on high-DPI and mixed-DPI monitors, uses your own pointer scheme.

## Requirements

- Windows 11 (64-bit). Windows 10 works too, but Windows 10 has no DNS over HTTPS, so the encryption option is greyed out there.
- .NET Framework 4.8 (part of Windows 10 May 2019 Update and later, and of Windows 11).
- Optional: the [Cloudflare One client](https://one.one.one.one/) (formerly the 1.1.1.1 / WARP app) for the Cloudflare option.

## Install

1. Download `DnsSwitch-<version>.zip` from [Releases](../../releases) and unzip it.
2. Double-click **`install.cmd`** and accept the administrator prompt (needed once, to install the background service).
3. Click the shield in the system tray (it may be under the **^** hidden-icons arrow).

The programs aren't code-signed, so Windows SmartScreen may warn about them. You can check the download against `SHA256SUMS.txt` (inside the zip) and the `.sha256` file on the release page, or build it yourself from source (below).

**Start with Windows** is off by default: turn it on from the gear menu or the tray icon's right-click menu. The service starts with Windows either way and keeps your choice applied.

## Uninstall

**Settings > Apps > Installed apps > DNS Switch > Uninstall**, or run `uninstall.cmd` from the zip. Uninstalling puts each network adapter's DNS back the way it was before DNS Switch changed it, removes the encrypted-DNS setting it added, and removes the service, files and settings. A short record of what it did is left in `C:\ProgramData\DnsSwitch-uninstall.log`.

## What it changes on your PC

- **A Windows service** named *DNS Switch* (`DnsSwitchService.exe`, runs as LocalSystem) that does the admin-only work. The tray app runs as you and talks to it through a local named pipe (`\\.\pipe\DnsSwitch`) that only signed-in local users can open and that accepts a handful of fixed commands.
- **DNS servers** on your physical network adapters (not on virtual adapters such as Hyper-V, WSL or VPNs). Before changing an adapter for the first time, it saves that adapter's own settings under `HKLM\SOFTWARE\DnsSwitch\Original`, and puts them back when you switch off, switch to Cloudflare, or uninstall.
- **Encrypted DNS** (Windows 11): sets the DNS client policy `DoHPolicy = 2` ("allow DNS over HTTPS") under `HKLM\SOFTWARE\Policies\Microsoft\Windows NT\DNSClient`, and marks Quad9's addresses for automatic upgrade to `https://dns.quad9.net/dns-query` without plain-text fallback. Because it uses the policy, Windows Settings may show the DNS encryption setting as managed by your organisation while it's on.
- Files in `C:\Program Files\DNS Switch`, a Start menu shortcut, a Settings > Apps entry, and logs in `C:\ProgramData\DnsSwitch`.

No telemetry, no accounts, no network traffic of its own beyond your DNS lookups (and the Check's test lookups).

## Things to know

- **Hotel, café and airport Wi-Fi sign-in pages** may not load with encrypted DNS on, because it never falls back to the network's own DNS. Turn encryption off (or switch DNS Switch off) until you're signed in.
- **Company-managed Cloudflare client:** if your organisation has locked the client's on/off switch, DNS Switch shows it as managed and won't try to switch away from it.
- DNS Switch doesn't change your browser's own "secure DNS" setting. Chrome and Edge use the system's DNS servers by default, and upgrade to encrypted DNS for Quad9 themselves.

## How encryption is verified

The **Check** row (and the service's `VERIFY` command) starts a short `pktmon` capture filtered to Quad9's addresses on port 53, makes a few uncached lookups, then counts plain-DNS packets. With encryption on it should report *Encrypted, 0 plain DNS packets*; it also confirms the lookups really reach Quad9 by querying `on.quad9.net`.

The policy route above was chosen because it was the one that actually produced zero plain-DNS packets in testing: the per-adapter `DohInterfaceSettings` registry values that older guides describe still let plain DNS through on recent Windows 11 builds.

## Building from source

No Visual Studio or .NET SDK needed: it builds with the C# compiler that ships with .NET Framework 4.8 (C# 5).

```powershell
tools\build.ps1        # -> bin\DnsSwitch.exe, bin\DnsSwitchService.exe
tools\install.ps1      # install or update from bin\ (asks for admin)
tools\test.ps1         # smoke test against the installed service (no admin, ~1 minute)
tools\package.ps1      # -> dist\DnsSwitch-<version>.zip + .sha256
tools\screenshots.ps1  # -> docs\screenshots\ (renders the panel off-screen)
tools\uninstall.ps1
```

The version number lives in `src\AssemblyInfo.cs`.

| Path | What it is |
| --- | --- |
| `src\DnsSwitchService.cs` | The service: DNS changes, saved settings, encrypted DNS, Cloudflare client, verification, named-pipe server |
| `src\DnsSwitch.cs` | The tray app and its panel (WinForms, drawn by hand) |
| `src\AssemblyInfo.cs` | Version and product information shared by both programs |
| `tools\` | Build, install, uninstall, test, package and screenshot scripts |

### Developer options

- `tools\call.ps1 <command>` sends one command to the service and prints the reply. Commands: `STATUS`, `SET quad9|cloudflare|off`, `DOH 1|0`, `VERIFY`, `RESTORE`, `PROVIDER quad9|cloudflare`.
- `DnsSwitch.exe --shot <folder> [scale]` renders the panel in sample states to PNG files.
- Panel debug log: gear > Diagnostics > *Record panel events*, written to `%LOCALAPPDATA%\DNS Switch\ui-debug.log`. The service always logs to `C:\ProgramData\DnsSwitch\service.log`.
- To try the Windows 10, no-`pktmon` and company-managed-client behaviour on a Windows 11 PC, set the string value `Simulate` under `HKLM\SOFTWARE\DnsSwitch` to a comma-separated list of `nodoh`, `nopktmon`, `warplocked` (delete it afterwards).

## Not affiliated

DNS Switch is an independent project. It isn't made by, endorsed by or affiliated with Quad9 or Cloudflare; their names are used only to say which services it works with.

## License

[MIT](LICENSE)
