<#
.SYNOPSIS
  Runs the benchmark: BenchServer, the engine of 1.4.2 and of HEAD, and the other clients, on the scenarios S1-S7. See tools/bench/README.md.
.DESCRIPTION
  Rounds are alternated (client A, client B, A, B...) inside every scenario; round 0 of each series is a warm-up, written to the CSV
  with warmup=true and left out of the summary. Results go to %LOCALAPPDATA%\Baton-bench\<date>\ (results.csv, summary.csv, env.json),
  never into the repository. The server is pinned to the upper half of the cores and the clients to the lower half.
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\bench\run-bench.ps1 -Clients engine-old,engine-new -Scenarios s1,s2 -Rounds 5
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\bench\run-bench.ps1 -Noise      # the same binary 10 times: how big is the noise
#>
param(
  [string[]]$Scenarios = @('s1', 's2', 's3', 's4', 's5', 's6', 's7', 's8'),
  [string[]]$Clients = @('engine-old', 'engine-new'),   # engine-old, engine-new, curl, aria2c
  [int]$Rounds = 5,
  [int]$SizeMB = 100,
  [int]$Connections = 8,
  [int]$FaultSeed = 7,              # S5: the seed of the faults (503, cut places, stalls); they follow the bytes asked for, the same for every client
  [switch]$Noise,
  [switch]$AllowDownloadManagers,   # measure anyway while a download manager runs (it is recorded in env.json); never for browsers
  [string]$Out,
  [string]$OldEngine = (Join-Path $env:LOCALAPPDATA 'Baton-bench\src-1.4.2\tools\bench\EngineBench\bin\Release\net10.0\EngineBench.exe'),
  [string]$NewEngine,
  [string]$Aria2 = (Join-Path $env:LOCALAPPDATA 'Baton-bench\tools\aria2\aria2c.exe'),
  [string]$BatonOldDir = (Join-Path $env:LOCALAPPDATA 'Baton-bench\tools\baton-1.4.2'),   # Baton.exe + batonctl.exe of a verified release (get-baton-release.ps1)
  [string]$BatonNewDir = (Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'publish')    # the local build: dotnet publish of Baton.App and Baton.Cli
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot)
if (-not $NewEngine) { $NewEngine = Join-Path $root 'tools\bench\EngineBench\bin\Release\net10.0\EngineBench.exe' }
$serverExe = Join-Path $root 'tools\bench\BenchServer\bin\Release\net10.0\BenchServer.exe'
# powershell -File hands a,b,c over as one string
$Scenarios = @($Scenarios | ForEach-Object { $_ -split ',' }); $Clients = @($Clients | ForEach-Object { $_ -split ',' })
if ($Noise) { $Clients = @('engine-new'); $Rounds = 10 }
if (-not $Out) { $Out = Join-Path $env:LOCALAPPDATA ("Baton-bench\" + (Get-Date -Format 'yyyy-MM-dd-HHmm') + $(if ($Noise) { '-noise' } else { '' })) }
New-Item -ItemType Directory -Force $Out | Out-Null
$work = Join-Path $env:TEMP ('baton-bench-work-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $work | Out-Null

$cores = [Environment]::ProcessorCount
$all = [long]([math]::Pow(2, $cores) - 1)
$half = [math]::Max(1, [int]($cores / 2))
$clientMask = [long]([math]::Pow(2, $half) - 1)
$serverMask = if ($cores -ge 4) { $all - $clientMask } else { $all }

# --- scenarios: the query of the address (BenchServer) and what the client does --------------------------------------
$bytes = [long]$SizeMB * 1MB
$definitions = [ordered]@{
  s1 = @{ Query = 'conn=2000000&rtt=40'; Text = 'every connection limited to 2 MB/s, 40 ms RTT' }
  s1r = @{ Query = 'conn=2000000&rtt=40&ramp=300'; Text = 'S1 with a simulated slow start: a new connection goes from 10 % to its limit in 300 ms' }
  s9 = @{ Query = 'total=16000000&conn=4000000&rtt=40&penalty=4'; Text = 'more than 4 open requests halve the total (16 -> 8 MB/s): a capacity test, won by construction by an adaptive policy'; EngineOnly = $true }
  s9r = @{ Query = 'total=16000000&conn=4000000&rtt=40&penalty=4&ramp=300'; Text = 'S9 with the simulated slow start'; EngineOnly = $true }
  s2 = @{ Query = 'total=40000000&rtt=10'; Text = 'one 40 MB/s link, no per-connection limit' }
  s3 = @{ Query = 'ranges=0&conn=10000000&rtt=20'; Text = 'no Range support, 10 MB/s' }
  s4 = @{ Query = 'conn=2000000&rtt=40&maxconn=4&retry=1'; Text = 'at most 4 simultaneous requests, 429 beyond' }
  s5 = @{ Query = "conn=4000000&rtt=40&cutmean=$([long]($bytes / 6))&p503=0.05&stallp=0.3&stallms=800&fseed=$FaultSeed"; Text = 'unstable: cut connections, 503, stalls'; NoBrowser = $true }
  s6 = @{ Query = 'conn=2000000&rtt=40'; Text = 'paused at 30 % and started again'; PauseAt = 0.3; EngineOnly = $true }
  s8 = @{ Query = 'rtt=0'; Text = 'unlimited loopback, 1 GB: disk and CPU costs show'; SizeMB = 1024 }
  s7 = @{ Query = 'conn=2000000&rtt=40'; Text = '10 downloads from one host'; Downloads = 10; EngineOnly = $true }
  s7b = @{ Query = 'conn=2000000&rtt=40&maxconn=16&retry=1'; Text = '10 downloads from one host that refuses a 17th request with 429'; Downloads = 10; EngineOnly = $true }
}

# --- helpers --------------------------------------------------------------------------------------------------------
function Quote-Argument([string]$value) { '"' + ($value -replace '"', '\"') + '"' }

function Start-Pinned([string]$exe, [string[]]$arguments, [long]$mask, [switch]$KeepInput) {
  $psi = New-Object Diagnostics.ProcessStartInfo $exe
  $psi.Arguments = ($arguments | ForEach-Object { Quote-Argument $_ }) -join ' '
  $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.RedirectStandardInput = [bool]$KeepInput
  $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
  $p = [Diagnostics.Process]::Start($psi)
  try { $p.ProcessorAffinity = [IntPtr]$mask } catch { }
  $p
}

# Runs a client to its end; returns what it printed, the wall time, its CPU time and its peak working set.
function Measure-Client([string]$exe, [string[]]$arguments) {
  $watch = [Diagnostics.Stopwatch]::StartNew()
  $p = Start-Pinned $exe $arguments $clientMask
  $out = $p.StandardOutput.ReadToEndAsync(); $err = $p.StandardError.ReadToEndAsync()
  $cpu = [TimeSpan]::Zero; $peak = 0
  while (-not $p.HasExited) {
    Start-Sleep -Milliseconds 100
    try { $p.Refresh(); $cpu = $p.TotalProcessorTime; $peak = [math]::Max($peak, $p.PeakWorkingSet64) } catch { }
  }
  $p.WaitForExit()
  [pscustomobject]@{ Exit = $p.ExitCode; Out = $out.Result.Trim(); Err = $err.Result.Trim(); Seconds = $watch.Elapsed.TotalSeconds; Cpu = $cpu.TotalSeconds; PeakMB = $peak / 1MB }
}

function Median([double[]]$values) {
  if (-not $values -or $values.Count -eq 0) { return $null }
  $s = $values | Sort-Object
  $n = $s.Count
  if ($n % 2 -eq 1) { $s[($n - 1) / 2] } else { ($s[$n / 2 - 1] + $s[$n / 2]) / 2 }
}

# Download managers hook into the browsers (even headless, even with a throw-away profile) and take the download over: the numbers would be theirs.
function Get-DownloadManagers {
  $known = (Get-Content (Join-Path $PSScriptRoot 'download-managers.json') -Raw | ConvertFrom-Json).processes
  $running = @(Get-Process -ErrorAction SilentlyContinue | ForEach-Object { $_.ProcessName.ToLowerInvariant() + '.exe' })
  @($known | Where-Object { $running -contains $_.exe } | ForEach-Object { "$($_.exe) ($($_.product))" })
}
$downloadManagers = @(Get-DownloadManagers)
if ($downloadManagers.Count -and (($Clients | Where-Object { $_ -like 'browser-*' }) -or -not $AllowDownloadManagers)) {
  throw "Refusing to measure: download manager(s) running: $($downloadManagers -join ', '). They take a browser's downloads over and they load the machine and the network stack, so no number measured now could be reproduced; close them and run again."
}

# --- the end-to-end client (real Baton.exe driven by batonctl) ---
. (Join-Path $PSScriptRoot 'baton-e2e.ps1')

# --- the server ------------------------------------------------------------------------------------------------------
if (-not (Test-Path $serverExe)) { throw "BenchServer is not built: dotnet build tools\bench\BenchServer -c Release" }
$server = Start-Pinned $serverExe @() $serverMask -KeepInput
$http = ($server.StandardOutput.ReadLine() | ConvertFrom-Json).http
if (-not $http) { throw 'BenchServer did not say where it listens' }
"BenchServer at $http (pinned to mask 0x$($serverMask.ToString('x')), clients 0x$($clientMask.ToString('x')))"

# --- the environment, once ------------------------------------------------------------------------------------------
function Hash-Of([string]$path) { if ($path -and (Test-Path $path)) { (Get-FileHash $path -Algorithm SHA256).Hash.ToLowerInvariant() } else { $null } }
$defender = try { $m = Get-MpComputerStatus; @{ RealTimeProtection = $m.RealTimeProtectionEnabled; SignaturesUpdated = "$($m.AntivirusSignatureLastUpdated)" } } catch { @{ Note = 'not readable' } }
$curl = Join-Path $env:SystemRoot 'System32\curl.exe'
$env_ = [ordered]@{
  Date = (Get-Date -Format o); Machine = @{ Cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name; LogicalCores = $cores; OS = [Environment]::OSVersion.VersionString }
  Defender = $defender
  DownloadManagersFound = $downloadManagers
  WindowsUpdateService = "$((Get-Service wuauserv -ErrorAction SilentlyContinue).Status)"
  PowerPlan = ((powercfg /getactivescheme) -join ' ')
  Dotnet = (& "C:\Program Files\dotnet\dotnet.exe" --version)
  Commit = (git -C $root rev-parse HEAD)
  BenchServerSha256 = (Hash-Of $serverExe)
  TreeDirty = [bool]@(git -C $root status --porcelain --untracked-files=no).Count   # true: the numbers do not come from the commit alone
  DirtyFiles = @(git -C $root status --porcelain --untracked-files=no | ForEach-Object { $_.Substring(3) })
  Settings = @{ Scenarios = $Scenarios; Clients = $Clients; Rounds = $Rounds; SizeMB = $SizeMB; Connections = $Connections; Noise = [bool]$Noise }
  Clients = [ordered]@{
    'engine-old' = @{ Path = $OldEngine; Sha256 = (Hash-Of $OldEngine) }
    'engine-new' = @{ Path = $NewEngine; Sha256 = (Hash-Of $NewEngine) }
    'baton-old' = @{ Path = $BatonOldDir; BatonSha256 = (Hash-Of (Join-Path $BatonOldDir 'Baton.exe')); BatonctlSha256 = (Hash-Of (Join-Path $BatonOldDir 'batonctl.exe'))
                     Version = $(if (Test-Path (Join-Path $BatonOldDir 'Baton.exe')) { (Get-Item (Join-Path $BatonOldDir 'Baton.exe')).VersionInfo.FileVersion }) }
    'baton-new' = @{ Path = $BatonNewDir; BatonSha256 = (Hash-Of (Join-Path $BatonNewDir 'Baton.exe')); BatonctlSha256 = (Hash-Of (Join-Path $BatonNewDir 'batonctl.exe'))
                     Version = $(if (Test-Path (Join-Path $BatonNewDir 'Baton.exe')) { (Get-Item (Join-Path $BatonNewDir 'Baton.exe')).VersionInfo.FileVersion }) }
    curl = @{ Path = $curl; Sha256 = (Hash-Of $curl); Version = ((& $curl --version | Select-Object -First 1)) }
    aria2c = @{ Path = $Aria2; Sha256 = (Hash-Of $Aria2); Version = $(if (Test-Path $Aria2) { (& $Aria2 --version | Select-Object -First 1) } else { $null }) }
  }
}
$env_ | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $Out 'env.json') -Encoding UTF8

# --- the runs --------------------------------------------------------------------------------------------------------
$csv = Join-Path $Out 'results.csv'
$rows = New-Object System.Collections.Generic.List[object]
function Run-One([string]$scenario, [string]$client, [int]$round) {
  $d = $definitions[$scenario]
  $group = "$scenario-$client-$round"
  $count = if ($d.Downloads) { $d.Downloads } else { 1 }
  $size = if ($d.SizeMB) { $d.SizeMB } else { $SizeMB }   # this scenario's file, in MB
  $bytes = [long]$size * 1MB
  $urls = @(1..$count | ForEach-Object { "$http/f/$scenario-$_-$size" + "MB.bin?size=$bytes&seed=42&$($d.Query)&group=$group" })
  $dir = Join-Path $work $group
  New-Item -ItemType Directory -Force $dir | Out-Null
  $row = [ordered]@{ scenario = $scenario; client = $client; round = $round; warmup = ($round -eq 0); seconds = $null; mbps = $null; ttfbMs = $null; p50 = $null; p95 = $null
                     cpuSeconds = $null; peakMB = $null; writtenMB = $null; writeOps = $null; otherOps = $null; dbCommits = $null; lastFirstByteMs = $null; firstDoneMs = $null; peakEngineConnections = $null; peakRequests = $null; refused429 = $null; connections = $null; requests = $null; extraMB = $null; hashOk = $null; error = $null; dmProcesses = ($downloadManagers -join '; '); command = '' }
  try {
    $sha = (Invoke-RestMethod "$http/sha?size=$bytes&seed=42")
    if ($client -like 'engine-*') {
      $exe = if ($client -eq 'engine-old') { $OldEngine } else { $NewEngine }
      $arguments = @('--connections', "$Connections", '--data', (Join-Path $dir 'engine'), '--timeout', '900')
      if ($d.PauseAt) { $arguments += @('--pause-at', "$($d.PauseAt)") }
      foreach ($u in $urls) { $arguments += @('--url', $u) }
      $row.command = "$([IO.Path]::GetFileName($exe)) " + ($arguments -join ' ')
      $r = Measure-Client $exe $arguments
      $j = $r.Out | ConvertFrom-Json
      $row.seconds = $j.Seconds; $row.mbps = $j.MeanMBps; $row.ttfbMs = $j.FirstByteMs; $row.p50 = $j.P50MBps; $row.p95 = $j.P95MBps
      $row.cpuSeconds = $j.CpuSeconds; $row.peakMB = $j.PeakMB; $row.writtenMB = $j.WrittenBytes / 1MB; $row.writeOps = $j.WriteOps; $row.otherOps = $j.OtherOps; $row.dbCommits = $j.DbCommits; $row.lastFirstByteMs = $j.LastFirstByteMs; $row.firstDoneMs = $j.FirstDoneMs; $row.peakEngineConnections = $j.PeakConnections; $row.hashOk = $j.HashOk; $row.error = $j.Error
    } elseif ($client -like 'baton-*') {
      $appDir = if ($client -eq 'baton-old') { $BatonOldDir } else { $BatonNewDir }
      $files = Join-Path $dir 'files'
      $row.command = 'Baton.exe --background (BATON_DATA isolated) + batonctl add <urls> --folder <folder> --start --allow-duplicate, polled with batonctl list --json'
      $m = Measure-Baton $appDir $urls $files (Join-Path $dir 'data')
      $row.seconds = $m.Seconds; $row.cpuSeconds = $m.Cpu; $row.peakMB = $m.PeakMB; $row.error = $m.Error
      $got = @(Get-ChildItem $files -File -ErrorAction SilentlyContinue)
      $row.hashOk = ($got.Count -eq $urls.Count) -and (@($got | Where-Object { (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -ne $sha }).Count -eq 0)
    } else {
      $file = Join-Path $dir 'file.bin'
      if ($client -eq 'curl') {
        $arguments = @('-sS', '-o', $file, '-w', '%{time_starttransfer} %{time_total}')
        if ($scenario -eq 's5') { $arguments += @('--retry', '50', '--retry-delay', '1', '--retry-all-errors', '-C', '-') }
        $exe = $curl
      } elseif ($client -eq 'aria2c') {
        $arguments = @('-x', "$Connections", '-s', "$Connections", '-k', '1M', '--file-allocation=none', '--max-tries=50', '--retry-wait=1', '--console-log-level=warn',
                       '--summary-interval=0', '--allow-overwrite=true', '--auto-file-renaming=false', '-d', $dir, '-o', 'file.bin')
        $exe = $Aria2
      } elseif ($client -like 'browser-*') {
        $arguments = @((Join-Path $PSScriptRoot 'browser-dl.mjs'), '--browser', ($client -replace '^browser-', ''), '--out', $dir, '--timeout', '900', '--url')
        $exe = (Get-Command node).Source
      } else { throw "unknown client $client" }
      $arguments += $urls[0]
      $row.command = "$([IO.Path]::GetFileName($exe)) " + (($arguments | Where-Object { $_ -ne $urls[0] }) -join ' ') + ' <url>'
      $r = Measure-Client $exe $arguments
      if ($client -like 'browser-*') {
        $b = $null; try { $b = $r.Out | ConvertFrom-Json } catch { }
        if (-not $b) { throw "browser client printed nothing usable (exit $($r.Exit)): $($r.Out) $($r.Err)" }
        if ($b.error) { throw "browser download failed: $($b.error)" }
        $file = $b.file; $r.Seconds = $b.seconds
      }
      $row.seconds = $r.Seconds; $row.cpuSeconds = $r.Cpu; $row.peakMB = $r.PeakMB
      # curl's own times (-w) are those of its last transfer: with the retries of S5 (-C -) that is the last piece, not the download, so S5 keeps the
      # wall time of the process and the first byte from the server's log
      if ($client -eq 'curl' -and $scenario -ne 's5' -and $r.Out -match '^(\S+) (\S+)$') { $row.ttfbMs = [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture) * 1000; $row.seconds = [double]::Parse($Matches[2], [Globalization.CultureInfo]::InvariantCulture) }
      if ($r.Exit -ne 0) { $row.error = "exit $($r.Exit): $($r.Err)" }
      $row.hashOk = (Test-Path $file) -and ((Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant() -eq $sha)
      if ($row.seconds -gt 0 -and $row.hashOk) { $row.mbps = $bytes / $row.seconds / 1e6 }
    }
    # what the server saw: connections, requests, and the bytes it sent beyond one copy of the files
    $logJson = Invoke-RestMethod "$http/log?group=$group"   # Windows PowerShell hands a JSON array over as one object: take it out of its wrapper
    $log = @($logJson)
    $row.connections = @($log | Select-Object -ExpandProperty connection -Unique).Count
    $row.requests = $log.Count
    # most requests open at once on the server's clock, and the refusals (429)
    $row.refused429 = @($log | Where-Object { $_.status -eq 429 }).Count
    $edges = @($log | Where-Object { $_.endMs -ge 0 } | ForEach-Object { [pscustomobject]@{ t = [double]$_.startMs; d = 1 }; [pscustomobject]@{ t = [double]$_.endMs; d = -1 } } | Sort-Object t, d)
    $open = 0; $peak = 0; foreach ($e in $edges) { $open += $e.d; if ($open -gt $peak) { $peak = $open } }
    $row.peakRequests = $peak
    if ($client -like 'baton-*' -and $log.Count) {
      # End-to-end timing on the server's clock: from the first request to the last write of the files (the client's disk tail included,
      # which matters when the network is fast), not from the polling of batonctl. Time to first byte is the first byte of DATA, not of
      # the one-byte probe that comes first.
      $t0 = @($log | ForEach-Object { ([datetime]$_.startUtc).ToUniversalTime() } | Sort-Object)[0]
      $end = (@(Get-ChildItem $files -File | ForEach-Object { $_.LastWriteTimeUtc } | Sort-Object -Descending))[0]
      $span = ($end - $t0).TotalSeconds
      if ($span -gt 0 -and $row.hashOk) { $row.seconds = $span; $row.mbps = $bytes * $count / $span / 1e6 }
      $firstStart = ($log | Measure-Object -Property startMs -Minimum).Minimum
      $data = @($log | Where-Object { $_.sent -gt 1000 -and $_.firstByteMs -ge 0 } | Sort-Object firstByteMs | Select-Object -First 1)
      if ($data) { $row.ttfbMs = $data[0].firstByteMs - $firstStart }
    }
    if ($client -like 'browser-*' -and $log.Count -eq 0) { throw 'the server saw no request from the browser: something else downloaded the file' }
    $row.extraMB = [math]::Round((($log | Measure-Object -Property sent -Sum).Sum - $bytes * $count) / 1MB, 2)
    if ($null -eq $row.ttfbMs) {
      $first = @($log | Where-Object { $_.firstByteMs -ge 0 } | Sort-Object startMs | Select-Object -First 1)
      if ($first) { $row.ttfbMs = $first[0].firstByteMs - $first[0].startMs }
    }
  } catch { $row.error = ("$($row.error) $($_.Exception.Message)").Trim() }
  finally { Remove-Item -Recurse -Force $dir -ErrorAction SilentlyContinue }
  [pscustomobject]$row
}

try {
  foreach ($scenario in $Scenarios) {
    $d = $definitions[$scenario]
    $active = @($Clients | Where-Object { -not (($d.EngineOnly -and $_ -notlike 'engine-*') -or ($d.NoBrowser -and $_ -like 'browser-*')) })
    "== $scenario ($($d.Text)): $($active -join ', '), $Rounds rounds + a warm-up"
    for ($round = 0; $round -le $Rounds; $round++) {
      foreach ($client in $active) {
        $row = Run-One $scenario $client $round
        if ($client -like 'browser-*' -and ($row.error -or -not $row.hashOk)) {
          throw "Browser run failed, not written to the CSV ($scenario $client round ${round}): $($row.error) hash ok: $($row.hashOk)"
        }
        $rows.Add($row)
        $row | Export-Csv $csv -NoTypeInformation -Append
        '{0,-3} {1,-11} r{2} {3,7:N2} s {4,7:N2} MB/s  ttfb {5,6:N0} ms  conn {6,2}  hash {7}  {8}{9}' -f $scenario, $client, $round, $row.seconds, $row.mbps, $row.ttfbMs, $row.connections, $row.hashOk,
          $(if ($round -eq 0) { '(warm-up) ' } else { '' }), $row.error
      }
    }
  }
} finally {
  $server.StandardInput.Close()
  if (-not $server.WaitForExit(5000)) { $server.Kill() }
  Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}

# --- the summary: median, min, max and the number of rounds, warm-ups left out ----------------------------------------
$summary = $rows | Where-Object { -not $_.warmup -and -not $_.error -and $_.hashOk } | Group-Object scenario, client | ForEach-Object {
  $g = $_.Group
  $s = $g | ForEach-Object { [double]$_.seconds }
  [pscustomobject][ordered]@{
    scenario = $g[0].scenario; client = $g[0].client; rounds = $g.Count
    medianSeconds = [math]::Round((Median $s), 3); minSeconds = [math]::Round(($s | Measure-Object -Minimum).Minimum, 3); maxSeconds = [math]::Round(($s | Measure-Object -Maximum).Maximum, 3)
    spreadPercent = [math]::Round((($s | Measure-Object -Maximum).Maximum - ($s | Measure-Object -Minimum).Minimum) / (Median $s) * 100, 2)
    medianMBps = [math]::Round((Median ($g | ForEach-Object { [double]$_.mbps })), 2)
    medianTtfbMs = [math]::Round((Median ($g | Where-Object { $null -ne $_.ttfbMs } | ForEach-Object { [double]$_.ttfbMs })), 0)
    medianCpuSeconds = [math]::Round((Median ($g | ForEach-Object { [double]$_.cpuSeconds })), 2)
    medianWrittenMB = [math]::Round((Median ($g | Where-Object { $null -ne $_.writtenMB } | ForEach-Object { [double]$_.writtenMB })), 1)
    medianWriteOps = (Median ($g | Where-Object { $null -ne $_.writeOps } | ForEach-Object { [double]$_.writeOps }))
    medianOtherOps = (Median ($g | Where-Object { $null -ne $_.otherOps } | ForEach-Object { [double]$_.otherOps }))
    medianDbCommits = (Median ($g | Where-Object { $null -ne $_.dbCommits } | ForEach-Object { [double]$_.dbCommits }))
    medianPeakMB = [math]::Round((Median ($g | ForEach-Object { [double]$_.peakMB })), 1)
    medianConnections = (Median ($g | ForEach-Object { [double]$_.connections }))
    medianExtraMB = [math]::Round((Median ($g | ForEach-Object { [double]$_.extraMB })), 2)
  }
}
$summary | Export-Csv (Join-Path $Out 'summary.csv') -NoTypeInformation
$failed = @($rows | Where-Object { -not $_.warmup -and ($_.error -or -not $_.hashOk) })
''
$summary | Format-Table -AutoSize | Out-String -Width 200
if ($failed.Count) { "WARNING: $($failed.Count) rounds failed or had a wrong hash (see results.csv)" }
"Results: $Out"
