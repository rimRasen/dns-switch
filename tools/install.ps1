# Installs or updates DNS Switch. Asks for administrator rights itself.
#   Release zip: double-click install.cmd (or right-click install.ps1 > Run with PowerShell).
#   Source tree: tools\build.ps1, then tools\install.ps1.
#   -NoLaunch    don't start the tray app afterwards
param([switch]$NoLaunch)
$ErrorActionPreference = 'Stop'

$logDir = Join-Path $env:ProgramData 'DnsSwitch'
$log = Join-Path $logDir 'install.log'

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    if ($NoLaunch) { $a += '-NoLaunch' }
    try { $p = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -WindowStyle Hidden -ArgumentList $a }
    catch { Write-Host "Install cancelled: administrator rights are needed to install the DNS Switch service." -ForegroundColor Yellow; exit 1 }
    if (Test-Path $log) { Get-Content $log }
    exit $p.ExitCode
}

New-Item -ItemType Directory -Force $logDir | Out-Null
"" | Out-File $log -Encoding utf8
function Log($m) { $m | Out-File $log -Append -Encoding utf8 }
$dst = Join-Path $env:ProgramFiles 'DNS Switch'

try {
    # --- requirements
    $cv = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
    $build = [int]$cv.CurrentBuildNumber
    if ($build -lt 10240) { throw "DNS Switch needs Windows 10 or 11 (this is build $build)." }
    if (-not [Environment]::Is64BitOperatingSystem) { throw "DNS Switch needs 64-bit Windows." }
    $net = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -ErrorAction SilentlyContinue).Release
    if (-not $net -or $net -lt 528040) { throw "DNS Switch needs .NET Framework 4.8 (included in Windows 10 May 2019 Update and later)." }
    $os = if ($build -ge 22000) { 'Windows 11' } else { 'Windows 10 (encrypted DNS needs Windows 11, so that option will be greyed out)' }
    Log "Windows build $build - $os"

    # --- files: next to this script (release zip) or ..\bin (source tree)
    $from = if (Test-Path (Join-Path $PSScriptRoot 'DnsSwitch.exe')) { $PSScriptRoot } else { Join-Path (Split-Path $PSScriptRoot -Parent) 'bin' }
    foreach ($f in 'DnsSwitch.exe', 'DnsSwitchService.exe') {
        if (-not (Test-Path (Join-Path $from $f))) { throw "$f not found in $from (build it first with tools\build.ps1)." }
    }

    New-Item -ItemType Directory -Force $dst | Out-Null
    $svc = Get-Service DnsSwitch -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -ne 'Stopped') {
        Stop-Service DnsSwitch -Force
        (Get-Service DnsSwitch).WaitForStatus('Stopped', '00:00:30')
        Log "stopped service"
    }
    $ui = @(Get-Process DnsSwitch -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq "$dst\DnsSwitch.exe" })
    if ($ui.Count) { $ui | Stop-Process -Force; Start-Sleep -Milliseconds 500; Log "closed running tray app" }

    Copy-Item (Join-Path $from 'DnsSwitchService.exe'), (Join-Path $from 'DnsSwitch.exe') $dst -Force
    foreach ($s in 'uninstall.ps1', 'uninstall.cmd') {
        $p = Join-Path $PSScriptRoot $s
        if (Test-Path $p) { Copy-Item $p $dst -Force }
    }
    Get-ChildItem $dst -File | Unblock-File   # downloaded files carry a "from the internet" mark
    Log "copied to $dst"

    if (-not $svc) {
        sc.exe create DnsSwitch binPath= "`"$dst\DnsSwitchService.exe`"" start= auto DisplayName= "DNS Switch" | Out-Null
        sc.exe description DnsSwitch "Switches Windows DNS between Quad9 (optionally DNS over HTTPS) and the Cloudflare One client." | Out-Null
        sc.exe failure DnsSwitch reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
        Log "created service"
    }
    Start-Service DnsSwitch
    Log "service: $((Get-Service DnsSwitch).Status)"

    $lnk = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\DNS Switch.lnk'
    $sh = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk)
    $sh.TargetPath = "$dst\DnsSwitch.exe"
    $sh.WorkingDirectory = $dst
    $sh.Description = 'Switch DNS between Quad9 and the Cloudflare One client'
    $sh.Save()
    Log "Start menu shortcut: $lnk"

    # Settings > Apps entry, so it can be uninstalled like any other app
    $ver = (Get-Item "$dst\DnsSwitch.exe").VersionInfo.ProductVersion
    $u = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\DnsSwitch'
    if (-not (Test-Path $u)) { New-Item $u | Out-Null }
    $vals = @{
        DisplayName = 'DNS Switch'; DisplayVersion = $ver; Publisher = 'rimRasen'
        DisplayIcon = "$dst\DnsSwitch.exe"; InstallLocation = $dst
        UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$dst\uninstall.ps1`" -Pause"
        URLInfoAbout = 'https://github.com/rimRasen/dns-switch'
    }
    foreach ($k in $vals.Keys) { Set-ItemProperty $u -Name $k -Value $vals[$k] }
    Set-ItemProperty $u -Name NoModify -Value 1 -Type DWord
    Set-ItemProperty $u -Name NoRepair -Value 1 -Type DWord
    Set-ItemProperty $u -Name EstimatedSize -Value ([int]((Get-ChildItem $dst -File | Measure-Object Length -Sum).Sum / 1KB)) -Type DWord
    Log "registered in Settings > Apps"

    if (-not $NoLaunch) {
        Start-Process explorer.exe "`"$dst\DnsSwitch.exe`""   # via Explorer so it runs as the signed-in user, not elevated
        Log "started DNS Switch (look for the shield in the system tray)"
    }
    Log "Installed DNS Switch $((Get-Item "$dst\DnsSwitch.exe").VersionInfo.ProductVersion)."
    Log "OK"
    exit 0
} catch {
    Log "ERROR: $($_.Exception.Message)"
    exit 1
}
