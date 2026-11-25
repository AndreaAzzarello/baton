<#
.SYNOPSIS
  Runs the unstable-network scenario (S5) a few times for some clients and keeps the server's request log of every run, to see where time is
  lost: how long a client waits before it reconnects after a cut, a 503 or a stall. Analysis: tools/bench/analyze-log.py.
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\bench\s5-timeline.ps1 -Clients engine-old,engine-new,aria2c -Runs 3
#>
param(
  [string[]]$Clients = @('engine-old', 'engine-new', 'aria2c'),
  [int]$Runs = 3,
  [int]$SizeMB = 100,
  [long]$FaultSeed = 7,
  [string]$Out = (Join-Path $env:LOCALAPPDATA ('Baton-bench\' + (Get-Date -Format 'yyyy-MM-dd-HHmm') + '-s5-timeline')),
  [string]$OldEngine = (Join-Path $env:LOCALAPPDATA 'Baton-bench\src-1.4.2\tools\bench\EngineBench\bin\Release\net10.0\EngineBench.exe'),
  [string]$Aria2 = (Join-Path $env:LOCALAPPDATA 'Baton-bench\tools\aria2\aria2c.exe')
)
$ErrorActionPreference = 'Stop'
$Clients = @($Clients | ForEach-Object { $_ -split ',' })
$root = Split-Path (Split-Path $PSScriptRoot)
$newEngine = Join-Path $root 'tools\bench\EngineBench\bin\Release\net10.0\EngineBench.exe'
$serverExe = Join-Path $root 'tools\bench\BenchServer\bin\Release\net10.0\BenchServer.exe'
$known = (Get-Content (Join-Path $PSScriptRoot 'download-managers.json') -Raw | ConvertFrom-Json).processes
$running = @(Get-Process -ErrorAction SilentlyContinue | ForEach-Object { $_.ProcessName.ToLowerInvariant() + '.exe' })
$dm = @($known | Where-Object { $running -contains $_.exe })
if ($dm.Count) { throw "Refusing to measure: download manager(s) running: $(($dm | ForEach-Object { $_.exe }) -join ', ')" }
New-Item -ItemType Directory -Force $Out | Out-Null
$work = Join-Path $env:TEMP ('baton-s5-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $work | Out-Null

$psi = New-Object Diagnostics.ProcessStartInfo $serverExe
$psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.UseShellExecute = $false
$server = [Diagnostics.Process]::Start($psi)
try {
  $http = ($server.StandardOutput.ReadLine() | ConvertFrom-Json).http
  $bytes = [long]$SizeMB * 1MB
  $query = "conn=4000000&rtt=40&cutmean=$([long]($bytes / 6))&p503=0.05&stallp=0.3&stallms=800&fseed=$FaultSeed"
  foreach ($client in $Clients) {
    for ($run = 1; $run -le $Runs; $run++) {
      $group = "s5-$client-$run"
      $url = "$http/f/s5-$SizeMB" + "MB.bin?size=$bytes&seed=42&$query&group=$group"
      $dir = Join-Path $work $group
      New-Item -ItemType Directory -Force $dir | Out-Null
      $watch = [Diagnostics.Stopwatch]::StartNew()
      if ($client -like 'engine-*') {
        $exe = if ($client -eq 'engine-old') { $OldEngine } else { $newEngine }
        $line = & $exe --connections 8 --data (Join-Path $dir 'engine') --timeout 600 --url $url
        $seconds = ($line | ConvertFrom-Json).Seconds
      } else {
        & $Aria2 -x 8 -s 8 -k 1M --file-allocation=none --max-tries=50 --retry-wait=1 --console-log-level=warn --summary-interval=0 --allow-overwrite=true -d $dir -o file.bin $url | Out-Null
        $seconds = $watch.Elapsed.TotalSeconds
      }
      $log = Invoke-WebRequest "$http/log?group=$group" -UseBasicParsing
      Set-Content (Join-Path $Out "$group.json") $log.Content -Encoding UTF8
      '{0,-12} run {1}: {2,6:N2} s' -f $client, $run, $seconds
      Remove-Item -Recurse -Force $dir -ErrorAction SilentlyContinue
    }
  }
} finally {
  $server.StandardInput.Close()
  if (-not $server.WaitForExit(5000)) { $server.Kill() }
  Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
"Logs: $Out"
