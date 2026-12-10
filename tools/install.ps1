# Installs or updates DNS Switch from this source tree: runs bin\DnsSwitchSetup.exe silently
# (it asks for administrator rights). Build first with tools\build.ps1.
#   -NoLaunch    don't start the tray app afterwards
param([switch]$NoLaunch)
$setup = Join-Path (Split-Path $PSScriptRoot -Parent) 'bin\DnsSwitchSetup.exe'
if (-not (Test-Path $setup)) { throw "Build first: tools\build.ps1" }
$a = @('/S')
if ($NoLaunch) { $a += '/NoLaunch' }
try { $p = Start-Process $setup -ArgumentList $a -Wait -PassThru }
catch { Write-Host "Install cancelled: administrator rights are needed." -ForegroundColor Yellow; exit 1 }
Get-Content (Join-Path $env:ProgramData 'DnsSwitch\install.log') -ErrorAction SilentlyContinue
exit $p.ExitCode
