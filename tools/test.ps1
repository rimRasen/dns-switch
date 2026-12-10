# Smoke test for the DNS Switch service (talks to it over its named pipe, like the tray app does).
# Runs without admin. It switches DNS while it runs and puts your starting mode and encryption
# setting back at the end. Takes about a minute. No mouse or keyboard input is simulated.
#   .\test.ps1                 full run
#   .\test.ps1 -SkipCloudflare don't touch the Cloudflare One client
param([switch]$SkipCloudflare)

$script:pass = 0; $script:fail = 0

function Invoke-Svc([string]$cmd, [int]$timeoutMs = 60000) {
    $p = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'DnsSwitch', [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous)
    try {
        $p.Connect(3000)
        $b = [System.Text.Encoding]::UTF8.GetBytes("$cmd`n")
        $p.Write($b, 0, $b.Length); $p.Flush()
        $t = (New-Object System.IO.StreamReader($p)).ReadToEndAsync()
        if (-not $t.Wait($timeoutMs)) { return @{ timeout = '1' } }
        $d = @{ raw = $t.Result }
        foreach ($line in $t.Result -split "`n") { $k, $v = $line -split '=', 2; if ($k) { $d[$k] = $v } }
        return $d
    } catch { return @{ error = $_.Exception.Message } }
    finally { $p.Dispose() }
}

function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) { $script:pass++; Write-Host "  PASS  $name" -ForegroundColor Green }
    else { $script:fail++; Write-Host "  FAIL  $name  $detail" -ForegroundColor Red }
}

Write-Host "DNS Switch smoke test"
$start = Invoke-Svc STATUS
if ($start.ok -ne '1') { Write-Host "Service not reachable: $($start.error)" -ForegroundColor Red; exit 2 }
$startMode = $start.mode; $startDoh = $start.doh
Write-Host "  starting state: mode=$startMode doh=$startDoh effective=$($start.effective)"
$cloudflare = -not $SkipCloudflare -and $start.warp -ne 'missing'

try {
    Write-Host "Protocol"
    $s = Invoke-Svc STATUS
    $missing = @(@('mode', 'provider', 'doh', 'dohActive', 'effective', 'warp', 'busy', 'adapters') | Where-Object { -not $s.ContainsKey($_) })
    Check 'STATUS has all fields' ($missing.Count -eq 0) "missing: $($missing -join ', ')"
    Check 'unknown command rejected' ((Invoke-Svc 'FROBNICATE').msg -eq 'Unknown command')
    Check 'bad argument rejected' ((Invoke-Svc 'SET google').msg -eq 'Unknown command')
    Check 'over-long line dropped' ((Invoke-Svc ('SET ' + 'q' * 600)).raw -eq '')

    $p = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'DnsSwitch', [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous)
    $p.Connect(3000)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $r = $p.ReadAsync((New-Object byte[] 16), 0, 16)
    $closed = $r.Wait(15000) -and $r.Result -eq 0
    $p.Dispose()
    Check 'silent client dropped' $closed "after $([int]$sw.Elapsed.TotalSeconds)s"

    Write-Host "Quad9"
    $r = Invoke-Svc 'SET quad9'
    $s = Invoke-Svc STATUS
    Check 'switch to Quad9' ($r.ok -eq '1' -and $s.effective -eq 'quad9') "$($r.msg) / effective=$($s.effective)"
    $r = Invoke-Svc 'DOH 1'; $s = Invoke-Svc STATUS
    Check 'encryption on' ($s.dohActive -eq '1') $r.msg

    $v = Invoke-Svc VERIFY
    if ($v.verdict -eq 'unavailable') { Write-Host "  SKIP  check (pktmon not available)" }
    else { Check 'check: encrypted, 0 plain packets' ($v.verdict -eq 'encrypted') "verdict=$($v.verdict) plain=$($v.plain)" }

    $job = [powershell]::Create().AddScript("function Invoke-Svc { ${function:Invoke-Svc} }`nInvoke-Svc VERIFY")
    $h = $job.BeginInvoke(); Start-Sleep -Milliseconds 800
    $busy = Invoke-Svc 'SET off'
    [void]$job.EndInvoke($h); $job.Dispose()
    Check 'second command refused while busy' ($busy.ok -eq '0' -and $busy.msg -like 'Busy*') $busy.msg

    $r = Invoke-Svc 'DOH 0'; $v = Invoke-Svc VERIFY
    if ($v.verdict -ne 'unavailable') { Check 'check catches plain DNS with encryption off' ($v.verdict -eq 'plain') "verdict=$($v.verdict) plain=$($v.plain)" }
    $r = Invoke-Svc 'DOH 1'

    if ($cloudflare) {
        Write-Host "Cloudflare One client"
        $r = Invoke-Svc 'SET cloudflare'; $s = Invoke-Svc STATUS
        Check 'switch to Cloudflare' ($s.effective -eq 'cloudflare' -and $s.warp -eq 'Connected') "$($r.msg) / effective=$($s.effective)"
        $r = Invoke-Svc 'SET quad9'; $s = Invoke-Svc STATUS
        Check 'back to Quad9' ($s.effective -eq 'quad9' -and $s.warp -eq 'Disconnected') "$($r.msg) / effective=$($s.effective)"
    } else { Write-Host "  SKIP  Cloudflare client tests" }

    Write-Host "Off"
    $r = Invoke-Svc 'SET off'; $s = Invoke-Svc STATUS
    Check 'switch off' ($r.ok -eq '1' -and $s.mode -eq 'off' -and $s.effective -ne 'quad9' -and $s.effective -ne 'cloudflare') "$($r.msg) / effective=$($s.effective)"
} finally {
    Write-Host "Restoring starting state (mode=$startMode doh=$startDoh)"
    [void](Invoke-Svc "DOH $startDoh")
    [void](Invoke-Svc "SET $startMode")
}
$color = if ($script:fail) { 'Red' } else { 'Green' }
Write-Host ("{0} passed, {1} failed" -f $script:pass, $script:fail) -ForegroundColor $color
exit [int]($script:fail -gt 0)
