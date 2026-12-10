# Builds bin\DnsSwitch.exe (tray app) and bin\DnsSwitchService.exe (service). No admin needed.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$src = Join-Path $root 'src'
$bin = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$sma = (Get-ChildItem 'C:\Windows\Microsoft.NET\assembly\GAC_MSIL\System.Management.Automation' -Recurse -Filter System.Management.Automation.dll | Select-Object -First 1).FullName
$ico = Join-Path $src 'app.ico'

function Build-Ui($withIcon) {
    $a = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', "/out:$bin\DnsSwitch.exe",
           "/win32manifest:$src\DnsSwitch.manifest", '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Core.dll')
    if ($withIcon) { $a += "/win32icon:$ico" }
    & $csc @a "$src\DnsSwitch.cs" "$src\AssemblyInfo.cs"
    if ($LASTEXITCODE) { throw "UI build failed" }
}

if (-not (Test-Path $ico)) {
    Build-Ui $false
    & "$bin\DnsSwitch.exe" --make-icon $ico | Out-Null
    Start-Sleep -Milliseconds 500
}
Build-Ui $true

& $csc /nologo /target:exe /platform:x64 /optimize+ "/out:$bin\DnsSwitchService.exe" "/win32icon:$ico" `
    /r:System.ServiceProcess.dll /r:System.Core.dll "/r:$sma" "$src\DnsSwitchService.cs" "$src\AssemblyInfo.cs"
if ($LASTEXITCODE) { throw "Service build failed" }
"Built: $bin"
