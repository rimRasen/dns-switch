# Sends one command to the DNS Switch service and prints the reply. e.g.  .\call.ps1 STATUS
param([Parameter(Mandatory)][string]$Command)
$p = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'DnsSwitch', [System.IO.Pipes.PipeDirection]::InOut)
$p.Connect(3000)
$w = New-Object System.IO.StreamWriter($p, (New-Object System.Text.UTF8Encoding($false)))
$w.Write("$Command`n"); $w.Flush()
(New-Object System.IO.StreamReader($p)).ReadToEnd()
$p.Dispose()
