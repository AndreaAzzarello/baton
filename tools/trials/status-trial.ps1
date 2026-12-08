<#
.SYNOPSIS
  Four texts of 1.5 seen in a running app, isolated in %TEMP%\dm-trials\status (BATON_DATA: registry in memory, own data, own pipe):
    network   (language it, 2 connections per server)
      a) a server that refuses with 503 and Retry-After: 600: "Attempt 1 failed, retrying at HH:MM" with HH:MM = the refusal + 10 minutes (+-1)
      b) three downloads from one slow host with a cap of 2: "Waiting for a free connection" on the third row
    settings  (language left automatic)
      c) Settings > General: the language list is "Automatic (<language of Windows>)", then the languages of src\languages.props
      d) Settings > Updates: the row that says which build this is ("Variante: completa (include .NET)" for the full build)
.DESCRIPTION
  Only the process started here is touched, by id, and the pipe is checked by who listens on it before batonctl sends anything.
  The windows are read with UI Automation (ui.ps1 -ProcessId); no mouse or keyboard input is simulated. Every download goes to the
  trial folder. Texts are compared in the language of the session (it); -ShowRed alters every expected text on purpose, to see FAIL.
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\trials\status-trial.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\trials\status-trial.ps1 -Session settings -ShowRed
#>
param([ValidateSet('both', 'network', 'settings')][string]$Session = 'both', [string]$AppDir, [switch]$ShowRed)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
. (Join-Path $PSScriptRoot 'sandbox.ps1')
$work = if ($env:DM_TRIALS) { $env:DM_TRIALS } else { Join-Path $env:TEMP 'dm-trials' }
$base = Join-Path $work 'status'
$ui = Join-Path $PSScriptRoot 'ui.ps1'
$shot = Join-Path $PSScriptRoot 'shot.ps1'
$store = Join-Path $root 'src\Baton.Core\DownloadStore.cs'
$serverExe = Join-Path $root 'tools\bench\BenchServer\bin\Release\net10.0\BenchServer.exe'
if (-not $AppDir) { $AppDir = Join-Path $root 'publish' }
New-Item -ItemType Directory -Force $work | Out-Null
if (-not (Test-Path "$work\started.txt")) { Get-Date -Format o | Set-Content "$work\started.txt" }
$script:failed = 0
function Check([bool]$ok, [string]$what, [string]$detail = '') {
  # Write-Host: these functions also return values (a hashtable, a process) and the lines must not end up in them.
  if ($ok) { Write-Host "OK   $what" } else { Write-Host "FAIL $what"; $script:failed++ }
  if ($detail) { Write-Host "       $detail" }
}
function Expect([string]$text) { if ($ShowRed) { "X $text" } else { $text } }
function Ui([Diagnostics.Process]$app, [string]$window, [string]$action, [string]$name = '') {
  $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $ui, '-Window', $window, '-Action', $action, '-ProcessId', $app.Id)
  if ($name) { $a += @('-Name', $name) }
  @(& powershell @a)
}
function Wait-Window([Diagnostics.Process]$app, [string]$window, [int]$seconds = 45) {
  $until = (Get-Date).AddSeconds($seconds)
  while ((Get-Date) -lt $until) {
    if ($app.HasExited) { throw 'the app exited' }
    $out = Ui $app $window 'dump'
    if ($LASTEXITCODE -eq 0 -and $out.Count -gt 0 -and "$($out[0])" -notmatch 'not found') { return $out }
    Start-Sleep -Milliseconds 500
  }
  throw "window '$window' did not open in $seconds s"
}
function Take-Shot([Diagnostics.Process]$app, [string]$title, [string]$file) {
  New-Item -ItemType Directory -Force "$base\shots" | Out-Null
  & powershell -NoProfile -ExecutionPolicy Bypass -File $shot -Title $title -Out "$base\shots\$file" -NoFront -ProcessId $app.Id 2>$null | Out-Null
}

# An isolated app with a data folder of its own and the categories pointed into the trial; returns @{ Data; Dl }.
function New-Isolated([string]$name, [hashtable]$settings) {
  $data = Join-Path $base "data-$name"; $dl = Join-Path $base "dl-$name"
  foreach ($d in $data, $dl) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }   # inside the trial folder only
  New-Item -ItemType Directory -Force $dl | Out-Null
  $started = Get-Date
  $first = Start-SandboxBaton $script:Exe $data '--tray'
  try {
    $pipe = Wait-SandboxPipe $first $data
    Write-Host "pipe of the first start: $pipe (server = process $($first.Id))"
    Start-Sleep -Seconds 2
  } finally { Stop-ById $first }
  Start-Sleep -Seconds 1
  # Did the first start create a category folder in the user's profile?
  $created = @(Get-CategoryFolders $data | Where-Object { $_ -and (Test-Path $_) -and (Get-Item $_).CreationTime -gt $started })
  Check ($created.Count -eq 0) 'the first start created no folder outside the trial' ($created -join '; ')
  $count = Set-TrialCategoryFolders $data $dl
  Write-Host "categories moved into the trial folder ($count)"
  $all = @{ UpdateCheckEnabled = '0'; DesktopRelocationAsked = '1'; PortableBrowserHost = '0' }
  foreach ($k in $settings.Keys) { $all[$k] = $settings[$k] }
  Set-TrialSettings $data $all $store
  @{ Data = $data; Dl = $dl }
}
function Start-Window([hashtable]$s) {
  $app = Start-SandboxBaton $script:Exe $s.Data ''
  $pipe = Wait-SandboxPipe $app $s.Data
  Write-Host "pipe: $pipe (server = process $($app.Id))"
  Start-Sleep -Milliseconds 800
  Send-WindowBehind $app
  $app
}

$script:Exe = Join-Path $AppDir 'Baton.exe'; $ctl = Join-Path $AppDir 'batonctl.exe'
foreach ($f in $script:Exe, $ctl, $serverExe) { if (-not (Test-Path $f)) { throw "missing $f" } }
# The app and the command line are run from a copy inside the trial, so finish.ps1 recognizes them by their path.
$copy = Join-Path $base 'app'
New-Item -ItemType Directory -Force $copy | Out-Null
Copy-Item $script:Exe "$copy\Baton.exe" -Force; Copy-Item $ctl "$copy\batonctl.exe" -Force
$script:Exe = "$copy\Baton.exe"; $ctl = "$copy\batonctl.exe"
"app: $script:Exe ($((Get-Item $script:Exe).VersionInfo.ProductVersion))"

# ---------------------------------------------------------------------------------------------------------------------------
if ($Session -in 'both', 'network') {
  '== session network (language it, 2 connections per server)'
  $server = $null; $app = $null
  try {
    $psi = New-Object Diagnostics.ProcessStartInfo $serverExe
    $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardInput = $true
    $server = [Diagnostics.Process]::Start($psi)
    $http = ($server.StandardOutput.ReadLine() | ConvertFrom-Json).http
    if (-not $http) { throw 'BenchServer did not say where it listens' }
    "BenchServer at $http (process $($server.Id))"
    $s = New-Isolated 'network' @{ Language = 'it'; MaxConnectionsPerServer = '2'; MaxConcurrentDownloads = '5' }
    $app = Start-Window $s
    [void](Wait-Window $app 'Baton')

    # a) 503 with Retry-After: 600 on the first request
    '-- a) Retry-After 600'
    $add = Invoke-BatonCtl $ctl $s.Data @('add', '--folder', $s.Dl, '--start', '--allow-duplicate', '--json', "$http/f/retry.bin?size=1000000&p503=1&retry=600&group=retrytrial")
    $added = $add.Out | ConvertFrom-Json
    Check ($add.Exit -eq 0 -and $added.ok) 'the download was added' "$($add.Out) $($add.Err)"
    $id = $added.results[0].id
    $row = $null
    $until = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $until -and -not ($row -and "$($row.error)" -like 'Tentativo*')) {
      Start-Sleep -Seconds 2
      $row = @(((Invoke-BatonCtl $ctl $s.Data @('list', '--json')).Out | ConvertFrom-Json).downloads) | Where-Object { $_.id -eq $id }
    }
    $log = @(Invoke-RestMethod "$http/log?group=retrytrial")
    $raw = $log[0].startUtc   # a string in Windows PowerShell, a date in newer ones
    $refused = if ($raw -is [datetime]) { $raw.ToUniversalTime().ToLocalTime() } else { [datetime]::Parse("$raw", [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal).ToLocalTime() }
    $m = [regex]::Match("$($row.error)", '^Tentativo (\d+) fallito, nuovo tentativo alle (\d{1,2})[:.](\d{2})')
    Check $m.Success (Expect 'batonctl shows "Tentativo N fallito, nuovo tentativo alle HH:MM"') "error: $($row.error)"
    if ($m.Success) {
      Check ($m.Groups[1].Value -eq '1') (Expect 'N = 1') "N = $($m.Groups[1].Value)"
      $shown = [datetime]::Today.AddHours([int]$m.Groups[2].Value).AddMinutes([int]$m.Groups[3].Value)
      $want = $refused.AddMinutes(10)
      $wantMinute = [datetime]::Today.AddHours($want.Hour).AddMinutes($want.Minute)
      $delta = [math]::Abs(($shown - $wantMinute).TotalMinutes); if ($delta -gt 720) { $delta = 1440 - $delta }
      Check ($delta -le 1) (Expect 'HH:MM = refusal + 10 min (+-1)') ("refused at {0:HH:mm:ss}, shown {1:HH:mm}, expected {2:HH:mm} (difference {3} min)" -f $refused, $shown, $want, $delta)
    }
    $dump = Ui $app 'Baton' 'dump'
    $line = @($dump | Where-Object { $_ -like '*retry.bin*' }) | Select-Object -First 1
    "dump row: $line"
    Check ("$line" -match 'In attesa') (Expect 'the row of the list says "In attesa"') "$line"
    # The full text is the tooltip of the row; UI Automation shows it only if WPF exposes it as HelpText. If not, batonctl (the same snapshot) is the proof.
    Write-Host $(if ("$line" -match 'help: Tentativo 1') { 'note: the retry text is also in the HelpText of the row' } else { 'note: HelpText of the row is empty; the text above comes from batonctl list (same snapshot as the tooltip)' })
    Take-Shot $app 'Baton' 'a-retry.png'
    [void](Invoke-BatonCtl $ctl $s.Data @('remove', "$id", '--json'))

    # b) three downloads, cap 2: the third waits for a connection
    '-- b) waiting for a free connection'
    $names = 'slow1.bin', 'slow2.bin', 'slow3.bin'; $ids = @()
    foreach ($n in $names) {
      $r = Invoke-BatonCtl $ctl $s.Data @('add', '--folder', $s.Dl, '--start', '--allow-duplicate', '--json', "$http/f/${n}?size=209715200&conn=200000&rtt=40&group=$($n -replace '\.bin$', '')")
      $a = $r.Out | ConvertFrom-Json
      $ids += $a.results[0].id
      if ($n -ne $names[-1]) {
        # "downloading" is also what batonctl says while a download only waits in the budget: the next one is added once this one has bytes.
        $until = (Get-Date).AddSeconds(60)
        do { Start-Sleep -Seconds 1; $st = @(((Invoke-BatonCtl $ctl $s.Data @('list', '--json')).Out | ConvertFrom-Json).downloads) | Where-Object { $_.id -eq $a.results[0].id } } until (($st -and $st.downloaded -gt 0) -or (Get-Date) -gt $until)
        Check ($st.downloaded -gt 0) "$n has downloaded bytes before the next one is added" "status: $($st.status), downloaded: $($st.downloaded)"
      }
    }
    $wait = 'In attesa di una connessione libera'
    $rows = @{}
    $until = (Get-Date).AddSeconds(60)
    do {
      Start-Sleep -Seconds 2
      $dump = Ui $app 'Baton' 'dump'
      foreach ($n in $names) { $rows[$n] = @($dump | Where-Object { $_ -like "*$n*" }) | Select-Object -First 1 }
    } until (("$($rows['slow3.bin'])" -like "*status: $wait*") -or (Get-Date) -gt $until)
    $rows.GetEnumerator() | Sort-Object Name | ForEach-Object { "dump row: $($_.Value)" }
    Check ("$($rows['slow3.bin'])" -like "*$(Expect $wait)*") (Expect "the third row says '$wait'")
    Check (-not ("$($rows['slow1.bin'])" -like "*$wait*") -and -not ("$($rows['slow2.bin'])" -like "*$wait*")) 'the first two rows do not'
    # What the server saw: a download that waits for a free connection in the budget has asked for nothing yet or only sent its probe.
    # Counted on the JSON text: Windows PowerShell hands an empty JSON array over as one object, which would count 1.
    foreach ($n in $names) { $g = $n -replace '\.bin$', ''; Write-Host ("server log {0}: {1} request(s)" -f $n, ([regex]::Matches((Invoke-WebRequest -UseBasicParsing "$http/log?group=$g").Content, '"n":')).Count) }
    Take-Shot $app 'Baton' 'b-waiting.png'
    foreach ($i in $ids) { [void](Invoke-BatonCtl $ctl $s.Data @('remove', "$i", '--json')) }
  } catch { Check $false "session network stopped: $($_.Exception.Message)" } finally {
    Stop-ById $app
    if ($server) { try { $server.StandardInput.Close() } catch { }; Stop-ById $server }
  }
}

# ---------------------------------------------------------------------------------------------------------------------------
if ($Session -in 'both', 'settings') {
  '== session settings (language left automatic)'
  $app = $null
  try {
    $s = New-Isolated 'settings' @{}
    $app = Start-Window $s
    [void](Wait-Window $app 'Baton')
    [void](Ui $app 'Baton' 'invoke' 'Impostazioni')
    [void](Wait-Window $app 'Impostazioni')

    # c) the language list
    '-- c) language list'
    $props = Get-Content (Join-Path $root 'src\languages.props') -Raw
    $codes = ([regex]::Match($props, '<BatonLanguages>([^<]+)</BatonLanguages>').Groups[1].Value -split ';')
    function Native([string]$code) { $n = [Globalization.CultureInfo]::GetCultureInfo($code).NativeName; $n.Substring(0, 1).ToUpperInvariant() + $n.Substring(1) }
    $windows = [Globalization.CultureInfo]::CurrentUICulture.TwoLetterISOLanguageName
    $auto = if ($codes -contains $windows) { $windows } else { 'en' }
    $expected = @("Automatica ($(Native $auto))") + @($codes | ForEach-Object { Native $_ } | Sort-Object { $_.ToLowerInvariant() })
    $combo = "Lingua dell'interfaccia"
    Take-Shot $app 'Impostazioni' 'c-settings-general.png'
    [void](Ui $app 'Impostazioni' 'expand' $combo)
    Start-Sleep -Milliseconds 500
    $items = @(Ui $app 'Impostazioni' 'items' $combo)
    [void](Ui $app 'Impostazioni' 'collapse' $combo)
    "list: $($items -join ' | ')"
    Check (($items -join '|') -eq ((@($expected | ForEach-Object { Expect $_ })) -join '|')) (Expect 'the list is exactly "Automatica (<language of Windows>)" and the languages of src\languages.props') "expected: $($expected -join ' | ')"

    # d) the build row of Settings > Updates
    '-- d) build row'
    [void](Ui $app 'Impostazioni' 'select' 'Aggiornamenti')
    Start-Sleep -Milliseconds 700
    $dump = Ui $app 'Impostazioni' 'dump'
    $variant = 'Variante: completa (include .NET)'
    Check (@($dump | Where-Object { $_ -like "*$(Expect $variant)*" }).Count -ge 1) (Expect "Settings > Updates shows '$variant'")
    Take-Shot $app 'Impostazioni' 'd-settings-updates.png'
  } catch { Check $false "session settings stopped: $($_.Exception.Message)" } finally { Stop-ById $app }
}

''
if ($script:failed) { "$script:failed check(s) FAILED"; exit 1 } else { 'all checks passed' }
