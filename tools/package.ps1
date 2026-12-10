# Builds the release: dist\DnsSwitch-Setup-<version>.exe and a .sha256 file next to it.
# The version comes from src\AssemblyInfo.cs (AssemblyInformationalVersion).
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

& (Join-Path $PSScriptRoot 'build.ps1')
$ver = [regex]::Match((Get-Content (Join-Path $root 'src\AssemblyInfo.cs') -Raw), 'AssemblyInformationalVersion\("([^"]+)"\)').Groups[1].Value
if (-not $ver) { throw "No AssemblyInformationalVersion in src\AssemblyInfo.cs" }

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
$name = "DnsSwitch-Setup-$ver.exe"
$out = Join-Path $dist $name
Copy-Item (Join-Path $root 'bin\DnsSwitchSetup.exe') $out -Force
$hash = (Get-FileHash $out -Algorithm SHA256).Hash.ToLower()
[IO.File]::WriteAllText("$out.sha256", "$hash  $name`n", (New-Object System.Text.ASCIIEncoding))
"Release: $out"
"SHA-256: $hash"
