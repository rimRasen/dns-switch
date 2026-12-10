# Removes DNS Switch and puts each network adapter's DNS back the way it was before the app changed it.
# Asks for administrator rights itself. Also run by Settings > Apps > DNS Switch > Uninstall.
#   -Pause   wait for Enter before closing (used by the Settings entry)
param([switch]$Pause)

$logDir = Join-Path $env:ProgramData 'DnsSwitch'
$log = Join-Path $env:ProgramData 'DnsSwitch-uninstall.log'
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

# Per-user bits belong to whoever runs this, which may differ from the account that elevates.
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'DNS Switch' -ErrorAction SilentlyContinue
Remove-Item (Join-Path $env:LOCALAPPDATA 'DNS Switch') -Recurse -Force -ErrorAction SilentlyContinue

if (-not $admin) {
    Get-Process DnsSwitch -ErrorAction SilentlyContinue | Stop-Process -Force
    try { $p = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"") }
    catch { Write-Host "Uninstall cancelled: administrator rights are needed." -ForegroundColor Yellow; if ($Pause) { Read-Host 'Press Enter to close' }; exit 1 }
    if (Test-Path $log) { Get-Content $log }
    if ($Pause) { Read-Host 'Press Enter to close' }
    exit $p.ExitCode
}

"" | Out-File $log -Encoding utf8
function Log($m) { $m | Out-File $log -Append -Encoding utf8 }
$dst = Join-Path $env:ProgramFiles 'DNS Switch'
$quad9 = '9.9.9.9', '149.112.112.112', '2620:fe::fe', '2620:fe::9'

# 1. Ask the service to restore everything (it also handles a connected Cloudflare One client).
$restored = $false
try {
    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'DnsSwitch', [System.IO.Pipes.PipeDirection]::InOut)
    $pipe.Connect(3000)
    $b = [System.Text.Encoding]::UTF8.GetBytes("RESTORE`n"); $pipe.Write($b, 0, $b.Length); $pipe.Flush()
    $reply = (New-Object System.IO.StreamReader($pipe)).ReadToEnd()
    $pipe.Dispose()
    $restored = $reply -match 'ok=1'
    Log "Service: $(($reply -split "`n" | Where-Object { $_ -like 'msg=*' }) -replace '^msg=')"
} catch { Log "Service not reachable; restoring from the saved settings directly." }

Get-Process DnsSwitch -ErrorAction SilentlyContinue | Stop-Process -Force
if (Get-Service DnsSwitch -ErrorAction SilentlyContinue) {
    Stop-Service DnsSwitch -Force -ErrorAction SilentlyContinue
    sc.exe delete DnsSwitch | Out-Null
    Log "Removed the service."
}

# 2. Fallback: restore from the saved originals; adapters without one go back to automatic only if they
#    still carry Quad9 or Cloudflare-client addresses.
if (-not $restored) {
    $saved = 'HKLM:\SOFTWARE\DnsSwitch\Original'
    foreach ($a in @(Get-NetAdapter -Physical)) {
        $k = Join-Path $saved $a.InterfaceGuid
        if (Test-Path $k) {
            $v = Get-ItemProperty $k
            $servers = @(($v.V4 -split ',') + ($v.V6 -split ',') | Where-Object { $_ })
            Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ResetServerAddresses
            if ($servers.Count) { Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ServerAddresses $servers }
            Log "Restored $($a.Name)."
        } else {
            $cur = @((Get-DnsClientServerAddress -InterfaceIndex $a.ifIndex).ServerAddresses)
            if ($cur.Count -and -not ($cur | Where-Object { $quad9 -notcontains $_ -and $_ -notlike '127.0.2.*' -and $_ -notlike 'fd01:db8:1111:*' })) {
                Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ResetServerAddresses
                Log "Reset $($a.Name) to automatic."
            }
        }
    }
}

# 3. Encrypted-DNS settings, app settings, shortcut, Settings > Apps entry, files.
$pol = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\DNSClient'
if ((Get-ItemProperty $pol -ErrorAction SilentlyContinue).DoHPolicy -eq 2) { Remove-ItemProperty $pol -Name DoHPolicy }
foreach ($ip in $quad9) {
    Set-DnsClientDohServerAddress -ServerAddress $ip -AutoUpgrade $false -AllowFallbackToUdp $false -ErrorAction SilentlyContinue | Out-Null
}
Remove-Item 'HKLM:\SOFTWARE\DnsSwitch' -Recurse -ErrorAction SilentlyContinue
Remove-Item 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\DnsSwitch' -Recurse -ErrorAction SilentlyContinue
Remove-Item (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\DNS Switch.lnk') -ErrorAction SilentlyContinue
Remove-Item $dst -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $logDir -Recurse -Force -ErrorAction SilentlyContinue
Clear-DnsClientCache
Log "DNS Switch removed."
exit 0
