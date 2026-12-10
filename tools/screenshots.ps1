# Renders the panel off-screen in sample states (no service needed) into docs\screenshots\ for the README.
#   .\screenshots.ps1 [-Scale 2]
param([double]$Scale = 2)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$exe = Join-Path $root 'bin\DnsSwitch.exe'
if (-not (Test-Path $exe)) { throw "Build first: tools\build.ps1" }
$tmp = Join-Path $env:TEMP "dnsswitch-shots-$PID"
$s = $Scale.ToString([Globalization.CultureInfo]::InvariantCulture)
Start-Process -Wait $exe -ArgumentList '--shot', "`"$tmp`"", $s
$out = Join-Path $root 'docs\screenshots'
New-Item -ItemType Directory -Force $out | Out-Null
foreach ($n in 'quad9-doh-dark', 'quad9-doh-light', 'cloudflare-dark', 'cloudflare-light', 'off-dark', 'off-light', 'win10-dark', 'portal-dark', 'rule-light') {
    Copy-Item (Join-Path $tmp "$n.png") (Join-Path $out "$n.png") -Force
}
Remove-Item $tmp -Recurse -Force
Get-ChildItem $out | ForEach-Object { "{0}  {1:N0} KB" -f $_.Name, ($_.Length / 1KB) }
