# Builds the release zip: dist\DnsSwitch-<version>.zip with both programs, the install/uninstall scripts,
# README, LICENSE and CHANGELOG, plus SHA256SUMS.txt inside and a .sha256 file next to the zip.
# The version comes from src\AssemblyInfo.cs (AssemblyInformationalVersion).
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

& (Join-Path $PSScriptRoot 'build.ps1')
$ver = [regex]::Match((Get-Content (Join-Path $root 'src\AssemblyInfo.cs') -Raw), 'AssemblyInformationalVersion\("([^"]+)"\)').Groups[1].Value
if (-not $ver) { throw "No AssemblyInformationalVersion in src\AssemblyInfo.cs" }
$name = "DnsSwitch-$ver"
$dist = Join-Path $root 'dist'
$stage = Join-Path $dist $name
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $stage | Out-Null

Copy-Item (Join-Path $root 'bin\DnsSwitch.exe'), (Join-Path $root 'bin\DnsSwitchService.exe') $stage
foreach ($f in 'install.ps1', 'install.cmd', 'uninstall.ps1', 'uninstall.cmd') { Copy-Item (Join-Path $PSScriptRoot $f) $stage }
foreach ($f in 'README.md', 'LICENSE', 'CHANGELOG.md') {
    $p = Join-Path $root $f
    if (Test-Path $p) { Copy-Item $p $stage } else { Write-Warning "$f is missing from the release" }
}

Get-ChildItem $stage -File | Sort-Object Name | ForEach-Object {
    "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.Name
} | Set-Content (Join-Path $stage 'SHA256SUMS.txt') -Encoding ascii

$zip = Join-Path $dist "$name.zip"
Remove-Item $zip, "$zip.sha256" -ErrorAction SilentlyContinue
# Entries are added one by one with "/" in their names: Windows PowerShell's Compress-Archive and ZipFile
# both write "\" here, which the zip format doesn't allow and some unzip tools mishandle.
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$fs = [IO.File]::Open($zip, [IO.FileMode]::CreateNew)
$za = New-Object IO.Compression.ZipArchive($fs, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($f in Get-ChildItem $stage -File | Sort-Object Name) {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($za, $f.FullName, "$name/$($f.Name)", [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $za.Dispose(); $fs.Dispose() }
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
"$hash  $name.zip" | Set-Content "$zip.sha256" -Encoding ascii
"Release: $zip"
"SHA-256: $hash"
