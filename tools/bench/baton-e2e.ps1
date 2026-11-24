<#
  The end-to-end client of the benchmark (dot-sourced by run-bench.ps1): the real Baton.exe of a folder, driven by the real batonctl.exe of
  the same folder, the way a user or an agent uses it. Not a script to run alone.

  Isolation, because the user's own Baton may be running on this PC:
    - the app starts only with BATON_DATA set to a new folder (registry in memory, its own data, its own pipe), `--background`;
    - the pipe is the one whose name ends with the hash of that folder (PipeNames.ForSandbox): the script waits for that pipe to exist
      before it lets batonctl send anything, and gives batonctl the same BATON_DATA, so it cannot reach the user's pipe;
    - only the process this script started is ever stopped, by its id.
  The time of a run is taken by the caller from the server's log (first request to last byte), not from the polling here.
#>

function Invoke-BatonCtl([string]$ctl, [string]$data, [string[]]$arguments, [int]$timeoutMs = 30000) {
  $psi = New-Object Diagnostics.ProcessStartInfo $ctl
  $psi.Arguments = ($arguments | ForEach-Object { Quote-Argument $_ }) -join ' '
  $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
  $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.EnvironmentVariables['BATON_DATA'] = $data
  [void]$psi.EnvironmentVariables.Remove('DOWNLOADMANAGER_DATA')
  $p = [Diagnostics.Process]::Start($psi)
  $out = $p.StandardOutput.ReadToEndAsync(); $err = $p.StandardError.ReadToEndAsync()
  if (-not $p.WaitForExit($timeoutMs)) { try { $p.Kill() } catch { }; return [pscustomobject]@{ Exit = -1; Out = ''; Err = 'batonctl timed out' } }
  [pscustomobject]@{ Exit = $p.ExitCode; Out = $out.Result.Trim(); Err = $err.Result.Trim() }
}

# Runs the downloads in a fresh isolated app. Returns Seconds (wall, only a fallback), Cpu, PeakMB, Error.
function Measure-Baton([string]$appDir, [string[]]$urls, [string]$folder, [string]$data) {
  $app = Join-Path $appDir 'Baton.exe'; $ctl = Join-Path $appDir 'batonctl.exe'
  foreach ($f in $app, $ctl) { if (-not (Test-Path $f)) { throw "missing $f" } }
  New-Item -ItemType Directory -Force $folder, $data | Out-Null
  $full = [IO.Path]::GetFullPath($data).TrimEnd('\')
  $digest = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($full.ToLowerInvariant()))
  $suffix = '.' + (($digest[0..3] | ForEach-Object { $_.ToString('X2') }) -join '')

  # The welcome wizard (a window on the user's screen) appears only when there is no database yet: an empty file is a valid empty SQLite
  # database, which the app migrates, and means "not a new installation".
  $db = Join-Path $data 'downloads.db'
  if (-not (Test-Path $db)) { New-Item -ItemType File $db | Out-Null }
  $psi = New-Object Diagnostics.ProcessStartInfo $app
  $psi.Arguments = '--background'; $psi.UseShellExecute = $false
  $psi.EnvironmentVariables['BATON_DATA'] = $data
  [void]$psi.EnvironmentVariables.Remove('DOWNLOADMANAGER_DATA')
  $p = [Diagnostics.Process]::Start($psi)
  try { $p.ProcessorAffinity = [IntPtr]$clientMask } catch { }
  $error_ = $null; $cpu = 0.0; $peak = 0.0; $wall = 0.0
  try {
    $deadline = (Get-Date).AddSeconds(60)
    while (-not (@([IO.Directory]::GetFiles('\\.\pipe\') | Where-Object { $_.EndsWith($suffix, [StringComparison]::OrdinalIgnoreCase) }).Count)) {
      if ($p.HasExited) { throw "Baton exited at start (exit $($p.ExitCode))" }
      if ((Get-Date) -gt $deadline) { throw "the isolated pipe (...$suffix) did not appear in 60 s" }
      Start-Sleep -Milliseconds 200
    }
    $ver = Invoke-BatonCtl $ctl $data @('version', '--json')
    $answer = $null; try { $answer = $ver.Out | ConvertFrom-Json } catch { }
    if ($ver.Exit -ne 0 -or -not $answer -or -not $answer.running) { throw "the isolated app does not answer batonctl version ($($ver.Exit)): $($ver.Out) $($ver.Err)" }
    Start-Sleep -Milliseconds 1500   # the app has just started: let its own start-up work settle before the clock matters
    $p.Refresh(); $cpu0 = $p.TotalProcessorTime.TotalSeconds
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $add = Invoke-BatonCtl $ctl $data (@('add', '--folder', $folder, '--start', '--allow-duplicate', '--json') + $urls)
    $added = $null; try { $added = $add.Out | ConvertFrom-Json } catch { }
    if ($add.Exit -ne 0 -or -not $added -or -not $added.ok) { throw "batonctl add failed ($($add.Exit)): $($add.Out) $($add.Err)" }
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
      Start-Sleep -Milliseconds 500
      if ($p.HasExited) { throw 'Baton exited during the run' }
      $list = Invoke-BatonCtl $ctl $data @('list', '--json')
      $d = $null; try { $d = ($list.Out | ConvertFrom-Json).downloads } catch { }
      if (-not $d) { if ($limit.Elapsed.TotalSeconds -gt 900) { throw 'timeout' }; continue }   # a refused poll ("wait a moment") is not a failure
      $d = @($d)
      if (@($d | Where-Object { $_.status -eq 'failed' }).Count) { throw "a download failed: $((@($d | Where-Object { $_.status -eq 'failed' }) | ForEach-Object { $_.error }) -join '; ')" }
      if (@($d | Where-Object { $_.status -eq 'completed' }).Count -ge $urls.Count) { break }
      if ($limit.Elapsed.TotalSeconds -gt 900) { throw 'timeout' }
    }
    $wall = $watch.Elapsed.TotalSeconds
    $p.Refresh(); $cpu = $p.TotalProcessorTime.TotalSeconds - $cpu0; $peak = $p.PeakWorkingSet64 / 1MB
  } catch { $error_ = $_.Exception.Message }
  finally {
    # only the process started here, by id; the user's own Baton is never touched
    try { if (-not $p.HasExited) { $p.Kill(); [void]$p.WaitForExit(10000) } } catch { }
  }
  [pscustomobject]@{ Seconds = $wall; Cpu = $cpu; PeakMB = $peak; Error = $error_ }
}
