# Uninstalls DNS Switch silently and waits for it to finish (the same as Settings > Apps > Uninstall,
# without the dialogs). Asks for administrator rights.
$setup = Join-Path $env:ProgramFiles 'DNS Switch\DnsSwitchSetup.exe'
if (-not (Test-Path $setup)) { "DNS Switch is not installed."; exit 0 }
# Run a temporary copy, so the uninstaller can delete the install folder and we can wait for it.
$tmp = Join-Path $env:TEMP "DnsSwitchSetup-$PID.exe"
Copy-Item $setup $tmp
try { $p = Start-Process $tmp -ArgumentList '--uninstall', '/S' -Wait -PassThru }
catch { Write-Host "Uninstall cancelled: administrator rights are needed." -ForegroundColor Yellow; Remove-Item $tmp; exit 1 }
Remove-Item $tmp -ErrorAction SilentlyContinue
Get-Content (Join-Path $env:ProgramData 'DnsSwitch-uninstall.log') -ErrorAction SilentlyContinue
exit $p.ExitCode
