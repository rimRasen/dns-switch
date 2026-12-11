# DNS Switch

A small Windows tray app for switching your DNS between **Quad9** (optionally encrypted with DNS over HTTPS) and the **Cloudflare One client**, with one big toggle, the way the Cloudflare client itself works.

<p>
  <img src="docs/screenshots/quad9-doh-dark.png" width="250" alt="Connected to Quad9 with encrypted DNS (dark theme)">
  <img src="docs/screenshots/cloudflare-light.png" width="250" alt="Connected through the Cloudflare One client (light theme)">
  <img src="docs/screenshots/off-dark.png" width="250" alt="Off: back to your normal DNS settings">
</p>
<p>
  <img src="docs/screenshots/portal-dark.png" width="250" alt="Wi-Fi sign-in page: Quad9 paused until you're signed in">
  <img src="docs/screenshots/rule-light.png" width="250" alt="A rule for the home Wi-Fi: always normal DNS there">
</p>

## Features

- **One toggle:** on uses your chosen provider; off puts your own DNS settings back exactly as they were (automatic, or the servers you had typed in).
- **Quad9:** sets `9.9.9.9` / `149.112.112.112` (and `2620:fe::fe` / `2620:fe::9`) on your Wi-Fi and Ethernet adapters, including adapters plugged in later.
- **Encrypted DNS for Quad9:** turns on Windows 11's built-in DNS over HTTPS to `dns.quad9.net`, with no fallback to plain DNS.
- **Cloudflare One client:** if it's installed, picking Cloudflare connects it and picking Quad9 or off disconnects it. If you use the Cloudflare app directly, DNS Switch notices and shows it.
- **Hotel, café and airport Wi-Fi:** when a Wi-Fi sign-in page is in the way, DNS Switch notices, pauses Quad9 so the page can load, and turns encrypted Quad9 back on by itself once you're online. A notification tells you, and clicking it opens the sign-in page.
- **Rules per network:** "on my home Wi-Fi always use normal DNS, on this café's Wi-Fi always use Quad9". Click **Network** in the panel; rules apply whenever you connect to that network, and your usual choice applies everywhere else. Networks that block Quad9 are detected and pointed out.
- **Check:** watches the network for a few seconds (with Windows' `pktmon`) and tells you whether any lookups left your PC unencrypted.
- **Tray icon:** green = connected and encrypted, amber = connected but not encrypted, grey = off, red = the background service isn't running.
- Follows the Windows light/dark theme, scales on high-DPI and mixed-DPI monitors, uses your own pointer scheme.

## Requirements

- Windows 11 (64-bit). Windows 10 works too, but Windows 10 has no DNS over HTTPS, so the encryption option is greyed out there.
- .NET Framework 4.8 (part of Windows 10 May 2019 Update and later, and of Windows 11).
- Optional: the [Cloudflare One client](https://one.one.one.one/) (formerly the 1.1.1.1 / WARP app) for the Cloudflare option.

## Install

1. Download **`DnsSwitch-Setup-<version>.exe`** from [Releases](../../releases) and run it.
2. Accept the administrator prompt (needed once, to install the background service) and click **Install**.
3. Click the shield in the system tray (it may be under the **^** hidden-icons arrow).

Running the setup again installs over the existing version and keeps your settings. For scripted installs, `DnsSwitch-Setup-<version>.exe /S` installs silently (`/NoLaunch` to not start the tray app afterwards).

The setup isn't code-signed, so Windows SmartScreen may show *Windows protected your PC*: choose **More info > Run anyway** if you trust the download. You can check it against the `.sha256` file on the release page first, or build it yourself from source (below).

**Start with Windows** is on by default, so the tray icon is there after every sign-in. Turn it off from the gear menu or the tray icon's right-click menu and it stays off. The service starts with Windows either way and keeps your choice applied.

## Uninstall

**Settings > Apps > Installed apps > DNS Switch > Uninstall** (or `"C:\Program Files\DNS Switch\DnsSwitchSetup.exe" --uninstall`, add `/S` for no dialogs). Uninstalling puts each network adapter's DNS back the way it was before DNS Switch changed it, removes the encrypted-DNS setting it added, and removes the service, files and settings. A short record of what it did is left in `C:\ProgramData\DnsSwitch-uninstall.log`.

## What it changes on your PC

- **A Windows service** named *DNS Switch* (`DnsSwitchService.exe`, runs as LocalSystem) that does the admin-only work. The tray app runs as you and talks to it through a local named pipe (`\\.\pipe\DnsSwitch`) that only signed-in local users can open and that accepts a handful of fixed commands.
- **DNS servers** on your physical network adapters (not on virtual adapters such as Hyper-V, WSL or VPNs). Before changing an adapter for the first time, it saves that adapter's own settings under `HKLM\SOFTWARE\DnsSwitch\Original`, and puts them back when you switch off, switch to Cloudflare, or uninstall.
- **Encrypted DNS** (Windows 11): sets the DNS client policy `DoHPolicy = 2` ("allow DNS over HTTPS") under `HKLM\SOFTWARE\Policies\Microsoft\Windows NT\DNSClient`, and marks Quad9's addresses for automatic upgrade to `https://dns.quad9.net/dns-query` without plain-text fallback. Because it uses the policy, Windows Settings may show the DNS encryption setting as managed by your organisation while it's on.
- Files in `C:\Program Files\DNS Switch` (the tray app, the service, and a copy of the setup used for uninstalling), a Start menu shortcut, a Settings > Apps entry, and logs in `C:\ProgramData\DnsSwitch`.

No telemetry and no accounts. Its own network traffic is limited to:
- **Connectivity checks while Quad9 is on:** the same test Windows itself uses, a request for `http://www.msftconnecttest.com/connecttest.txt`. It's made when you connect to a network, every 10 minutes while all is well, every minute while something's wrong, and every 5 to 15 seconds while a sign-in page has Quad9 paused. If lookups through Quad9 fail, it also asks the network's own DNS server for that one name, to tell a sign-in page apart from a network that blocks Quad9.
- **The Check's test lookups**, when you click Check.

Rules are stored locally, keyed by the Wi-Fi name (read with `netsh wlan show interfaces`) or, for wired networks, by Windows' network profile name.

## Things to know

- **Sign-in pages are detected only while DNS Switch uses Quad9.** The Cloudflare One client has its own handling for them. While a sign-in page has Quad9 paused, the panel says *Sign-in needed* and DNS goes to the network's own server; your saved settings aren't touched.
- **Company-managed Cloudflare client:** if your organisation has locked the client's on/off switch, DNS Switch shows it as managed and won't try to switch away from it.
- DNS Switch doesn't change your browser's own "secure DNS" setting. Chrome and Edge use the system's DNS servers by default, and upgrade to encrypted DNS for Quad9 themselves.

## How encryption is verified

The **Check** row (and the service's `VERIFY` command) starts a short `pktmon` capture filtered to Quad9's addresses on port 53, makes a few uncached lookups, then counts plain-DNS packets. With encryption on it should report *Encrypted, 0 plain DNS packets*; it also confirms the lookups really reach Quad9 by querying `on.quad9.net`.

The policy route above was chosen because it was the one that actually produced zero plain-DNS packets in testing: the per-adapter `DohInterfaceSettings` registry values that older guides describe still let plain DNS through on recent Windows 11 builds.

## Building from source

No Visual Studio or .NET SDK needed: it builds with the C# compiler that ships with .NET Framework 4.8 (C# 5).

```powershell
tools\build.ps1        # -> bin\DnsSwitch.exe, bin\DnsSwitchService.exe, bin\DnsSwitchSetup.exe
tools\install.ps1      # silent install or update with bin\DnsSwitchSetup.exe (asks for admin)
tools\test.ps1         # smoke test against the installed service (no admin, ~1 minute)
tools\package.ps1      # -> dist\DnsSwitch-Setup-<version>.exe + .sha256
tools\screenshots.ps1  # -> docs\screenshots\ (renders the panel off-screen)
tools\uninstall.ps1    # silent uninstall
```

The version number lives in `src\AssemblyInfo.cs`.

| Path | What it is |
| --- | --- |
| `src\DnsSwitchService.cs` | The service: DNS changes, saved settings, encrypted DNS, Cloudflare client, verification, named-pipe server; `--cleanup` for the last step of uninstalling |
| `src\Networks.cs` | The service's network part: rules per network, connectivity checks, sign-in page detection and pause |
| `src\DnsSwitch.cs` | The tray app and its panel (WinForms, drawn by hand) |
| `src\Setup.cs` | The setup: install dialog, silent install, uninstall; carries the other two programs as embedded resources |
| `src\AssemblyInfo.cs` | Version and product information shared by all three programs |
| `tools\` | Build, install, uninstall, test, package and screenshot scripts |

### Developer options

- `tools\call.ps1 <command>` sends one command to the service and prints the reply. Commands: `STATUS`, `SET quad9|cloudflare|off`, `DOH 1|0`, `VERIFY`, `RESTORE`, `PROVIDER quad9|cloudflare`, `RULE quad9|cloudflare|off|none` (for the current network), `UNRULE <url-escaped key>`, `NETCHECK` (check the network now).
- Test hooks for networks (admin-only string values under `HKLM\SOFTWARE\DnsSwitch`, delete them afterwards): `TestNetwork` pretends to be on a Wi-Fi with that name; `TestProbeUrl` sends the connectivity check to another URL, for example a local server that answers with a redirect like a sign-in page.
- `DnsSwitch.exe --shot <folder> [scale]` renders the panel in sample states to PNG files.
- Panel debug log: gear > Diagnostics > *Record panel events*, written to `%LOCALAPPDATA%\DNS Switch\ui-debug.log`. The service always logs to `C:\ProgramData\DnsSwitch\service.log`.
- To try the Windows 10, no-`pktmon` and company-managed-client behaviour on a Windows 11 PC, set the string value `Simulate` under `HKLM\SOFTWARE\DnsSwitch` to a comma-separated list of `nodoh`, `nopktmon`, `warplocked` (delete it afterwards).

## Not affiliated

DNS Switch is an independent project. It isn't made by, endorsed by or affiliated with Quad9 or Cloudflare; their names are used only to say which services it works with.

## License

[MIT](LICENSE)
