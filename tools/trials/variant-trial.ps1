<#
.SYNOPSIS
  Which build does an update choose? Four isolated runs against a local feed that offers a full and a lite 1.5.0: Baton 1.4.2 (full) and a
  lite 1.4.9, each reading the feed as a GitHub release and as the latest.json manifest. Expected: 1.4.2 takes the full build, the lite takes the lite.
.DESCRIPTION
  - The apps are copies under <work>\variant\<run>\app, started with BATON_DATA (own data, own pipe, registry in memory); the pipe is accepted only if
    its server is the process started here. Nothing is typed or clicked on the desktop: the update window is read and its button invoked through UI
    Automation (ui.ps1 -ProcessId). The real app and its data are never touched.
  - 1.4.2 is the verified reference (-OldDir: Baton.exe with its .sha256 and .sig, checked with verify-release.ps1; expected size 165,826,172
    bytes: anything else stops the trial). It is only copied, never run from there. Its hash is checked again at the end.
  - The lite 1.4.9 is built here (dotnet publish -p:BatonFlavor=lite -p:Version=1.4.9) and is never signed.
  - srv\files holds the full and the lite 1.5.0 with their .sha256 and .sig; srv\gh\latest.json is the GitHub-format release (tag_name, assets in the
    order of tools\release-assets.ps1), srv\files\latest.json the manifest of tools\make-feed.ps1. A local python server (loopback only) logs every request.
  - Without -DryRun the 1.5.0 files are signed with the real release key (tools\sign-release.ps1; the key never leaves its folder), the update goes
    through and Baton.exe of the run is checked after the swap. With -DryRun the .sig files are made up: the app refuses them when it checks, and what is checked
    is that no exe is requested and, in the GitHub format, whose .sha256 and .sig it read. In both cases the signed files, the .sig, latest.json and the server are removed in a finally.
.EXAMPLE
  powershell -File tools\trials\variant-trial.ps1 -DryRun -OldDir %TEMP%\dm-trials\variant\v142 -FullExe publish\Baton.exe -LiteExe %TEMP%\dm-trials\lite-measure\build2\Baton-lite-net10.exe
#>
param(
  [Parameter(Mandatory)][string]$OldDir,
  [Parameter(Mandatory)][string]$FullExe,
  [Parameter(Mandatory)][string]$LiteExe,
  [switch]$DryRun,
  [string]$Work = (Join-Path $env:TEMP 'dm-trials'),
  [string[]]$Runs = @('old-github', 'old-manifest', 'lite-github', 'lite-manifest')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot)
. (Join-Path $PSScriptRoot 'sandbox.ps1')
$ui = Join-Path $PSScriptRoot 'ui.ps1'
$store = Join-Path $root 'src\Baton.Core\DownloadStore.cs'
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
$base = Join-Path $Work 'variant'
$srv = Join-Path $base 'srv'; $files = Join-Path $srv 'files'; $gh = Join-Path $srv 'gh'
$oldBytes = 165826172
$fails = 0
function Check([bool]$ok, [string]$what, [string]$detail = '') { if ($ok) { "OK   $what" } else { $script:fails++; "FAIL $what" }; if ($detail) { "       $detail" } }
function Ui([Diagnostics.Process]$app, [string]$window, [string]$action, [string]$name = '') {
  $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $ui, '-Window', $window, '-Action', $action, '-ProcessId', $app.Id)
  if ($name) { $a += @('-Name', $name) }
  @(& powershell @a)
}
# Windows may be in Italian or English: both titles and buttons are tried.
$titles = 'Update', 'Aggiornamento'; $buttons = @{ Update = 'Download and install'; Aggiornamento = 'Scarica e installa' }
function Stop-TrialApps { Get-CimInstance Win32_Process -Filter "Name='Baton.exe' OR Name='Baton.exe.old'" | Where-Object { "$($_.ExecutablePath)" -like "$base\*" } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue } }

# --- what must be true before anything runs -----------------------------------------------------------------------------------
$oldExe = Join-Path $OldDir 'Baton.exe'
foreach ($f in $oldExe, "$oldExe.sha256", "$oldExe.sig", $FullExe, $LiteExe) { if (-not (Test-Path -LiteralPath $f)) { throw "missing $f" } }
if ((Split-Path $LiteExe -Leaf) -notmatch '^Baton-lite-net\d+\.exe$') { throw "the lite build must be called Baton-lite-net<N>.exe (it is '$(Split-Path $LiteExe -Leaf)')" }
$oldHash = (Get-FileHash $oldExe -Algorithm SHA256).Hash
$verify = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'tools\verify-release.ps1') -Exe $oldExe -Version 1.4.2 2>&1
if ($LASTEXITCODE -ne 0) { throw "verify-release.ps1 does not accept the 1.4.2 reference: $($verify -join ' | ')" }
if ((Get-Item $oldExe).Length -ne $oldBytes) { throw "the 1.4.2 reference is $((Get-Item $oldExe).Length) bytes, not ${oldBytes}: stopped" }
Write-Host "1.4.2 verified: $oldBytes bytes, signature OK"
foreach ($e in $FullExe, $LiteExe) { if ((Get-Item $e).VersionInfo.ProductVersion -notlike '1.5.0*') { throw "$e is version $((Get-Item $e).VersionInfo.ProductVersion), not 1.5.0" } }
if ((Get-Item $FullExe).Length -lt 100MB -or (Get-Item $LiteExe).Length -gt 60MB) { throw 'FullExe is not the full build or LiteExe is not the lite one (by size)' }

$serverProc = $null; $app = $null
try {
  # Only what this script makes is removed (inside the trial folder): the reference 1.4.2 may sit next to it, in <work>\variant\v142.
  foreach ($leftover in 'srv', 'lite149', 'server.log', 'serve.py', 'old-github', 'old-manifest', 'lite-github', 'lite-manifest') {
    $p = Join-Path $base $leftover
    if (Test-Path $p) { Remove-Item $p -Recurse -Force }
  }
  New-Item -ItemType Directory -Force $files, $gh | Out-Null

  # --- the lite 1.4.9: built here, never signed ------------------------------------------------------------------------------
  $lite149 = Join-Path $base 'lite149'
  & $dotnet publish (Join-Path $root 'src\Baton.App') -c Release -r win-x64 -p:BatonFlavor=lite -p:Version=1.4.9 -o $lite149 -v quiet -nologo | Out-Null
  if ($LASTEXITCODE -ne 0) { throw 'publish of the lite 1.4.9 failed' }
  $lite149Exe = Join-Path $lite149 'Baton.exe'
  Check ((Get-Item $lite149Exe).VersionInfo.ProductVersion -like '1.4.9*') 'the lite 1.4.9 is version 1.4.9'

  # --- the feed ---------------------------------------------------------------------------------------------------------------
  Copy-Item $FullExe (Join-Path $files 'Baton.exe'); $liteName = Split-Path $LiteExe -Leaf
  Copy-Item $LiteExe (Join-Path $files $liteName)
  foreach ($n in 'Baton.exe', $liteName) {
    $p = Join-Path $files $n
    if ($DryRun) {
      $h = (Get-FileHash $p -Algorithm SHA256).Hash.ToLowerInvariant()
      [IO.File]::WriteAllText("$p.sha256", "$h  $n`n")
      [IO.File]::WriteAllText("$p.sig", "# $n 1.5.0`nnot-a-signature`n")   # the app must refuse it
    } else {
      & powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $root 'tools\sign-release.ps1') -Exe $p -Version 1.5.0
      if ($LASTEXITCODE -ne 0) { throw "signing $n failed" }
    }
  }
  $port = Get-FreePort
  $baseUrl = "http://127.0.0.1:$port/files"
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'tools\make-feed.ps1') -Dir $files -BaseUrl $baseUrl -Notes 'variant trial' | Out-Null
  if ($LASTEXITCODE -ne 0) { throw 'make-feed.ps1 failed' }
  $order = @(& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'tools\release-assets.ps1') -Dir $files)
  $release = [ordered]@{ tag_name = 'v1.5.0'; name = 'Baton 1.5.0'; body = 'variant trial'; assets = @($order | ForEach-Object { [ordered]@{ name = $_; browser_download_url = "$baseUrl/$_" } }) }
  [IO.File]::WriteAllText((Join-Path $gh 'latest.json'), (ConvertTo-Json -InputObject $release -Depth 5), (New-Object Text.UTF8Encoding $false))
  "assets in the release: $($order -join ', ')"

  # --- the local server (loopback only) with a request log -------------------------------------------------------------------
  $log = Join-Path $base 'server.log'
  $pyServer = Join-Path $base 'serve.py'
  Set-Content $pyServer -Encoding UTF8 @'
import http.server, sys, os, functools
directory, port, log = sys.argv[1], int(sys.argv[2]), sys.argv[3]
class H(http.server.SimpleHTTPRequestHandler):
    def log_message(self, fmt, *args):
        with open(log, 'a', encoding='utf-8') as f: f.write(self.command + ' ' + self.path + ' ' + str(args[1]) + '\n')
http.server.ThreadingHTTPServer(('127.0.0.1', port), functools.partial(H, directory=directory)).serve_forever()
'@
  New-Item -ItemType File $log | Out-Null
  $psi = New-Object Diagnostics.ProcessStartInfo 'python'
  $psi.Arguments = "-I $(Quote-Argument $pyServer) $(Quote-Argument $srv) $port $(Quote-Argument $log)"
  $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
  $serverProc = [Diagnostics.Process]::Start($psi)
  $until = (Get-Date).AddSeconds(15)
  while ((Get-Date) -lt $until) { try { [void](Invoke-WebRequest -UseBasicParsing "http://127.0.0.1:$port/gh/latest.json" -TimeoutSec 2); break } catch { Start-Sleep -Milliseconds 300 } }
  "server: http://127.0.0.1:$port (process $($serverProc.Id)), log $log"
  $logMark = 0

  # --- the four runs ----------------------------------------------------------------------------------------------------------
  $plan = [ordered]@{
    'old-github'    = @{ Exe = $oldExe;      Feed = "http://127.0.0.1:$port/gh/latest.json";      Want = 'Baton.exe';  WantBytes = (Get-Item $FullExe).Length; Not = $liteName }
    'old-manifest'  = @{ Exe = $oldExe;      Feed = "$baseUrl/latest.json";                       Want = 'Baton.exe';  WantBytes = (Get-Item $FullExe).Length; Not = $liteName }
    'lite-github'   = @{ Exe = $lite149Exe;  Feed = "http://127.0.0.1:$port/gh/latest.json";      Want = $liteName;    WantBytes = (Get-Item $LiteExe).Length; Not = 'Baton.exe' }
    'lite-manifest' = @{ Exe = $lite149Exe;  Feed = "$baseUrl/latest.json";                       Want = $liteName;    WantBytes = (Get-Item $LiteExe).Length; Not = 'Baton.exe' }
  }
  foreach ($run in $Runs) {
    $r = $plan[$run]; if (-not $r) { throw "unknown run $run" }
    "== $run"
    $dir = Join-Path $base $run; $data = Join-Path $dir 'data'; $appDir = Join-Path $dir 'app'
    New-Item -ItemType Directory -Force $data, $appDir | Out-Null
    Copy-Item $r.Exe (Join-Path $appDir 'Baton.exe')
    $exe = Join-Path $appDir 'Baton.exe'
    $from = (Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0]
    # First start (the database is created), then the settings go in while the app is closed.
    $first = Start-SandboxBaton $exe $data '--tray'
    try { $pipe = Wait-SandboxPipe $first $data; "pipe of the first start: $pipe (server = process $($first.Id))"; Start-Sleep -Seconds 2 } finally { Stop-ById $first }
    Start-Sleep -Seconds 1
    Set-TrialSettings $data @{ UpdateCheckEnabled = '1'; UpdateUrl = $r.Feed; DesktopRelocationAsked = '1'; CategoryModeAsked = '1' } $store
    $app = Start-SandboxBaton $exe $data '--tray'
    $pipe = Wait-SandboxPipe $app $data
    "pipe: $pipe (server = process $($app.Id)); $from, update address $($r.Feed)"
    # The automatic check runs about 30 s after the start.
    $title = $null; $until = (Get-Date).AddSeconds(120)
    while (-not $title -and (Get-Date) -lt $until) {
      if ($app.HasExited) { throw 'the app exited' }
      foreach ($t in $titles) { $out = Ui $app $t 'dump'; if ($LASTEXITCODE -eq 0 -and $out.Count -gt 0 -and "$($out[0])" -notmatch 'not found') { $title = $t; $dump = $out; break } }
      if (-not $title) { Start-Sleep -Seconds 2 }
    }
    Check ([bool]$title) "the update is offered to $from"
    if ($title) {
      Check (($dump -join "`n") -match '1\.5\.0') 'the offered version is 1.5.0'
      if ($DryRun) {
        # The made-up signature is refused when the update is checked: the window is the notice (only an OK button, no install button), the
        # exe is never requested. In the GitHub format the choice shows in the .sha256 and .sig the app read; in the manifest format the
        # signature sits in the manifest, so only the real run shows which file it takes.
        Check ("$($dump -join ' ')" -notmatch [regex]::Escape($buttons[$title])) 'the made-up signature is refused (no install button)' (($dump -join ' | ') -replace '(?s)^(.{0,400}).*$', '$1')
        Start-Sleep -Seconds 3; $lines = @(Get-Content $log | Select-Object -Skip $logMark)
        Check (-not ($lines | Where-Object { $_ -like "GET /files/$($r.Want) *" -or $_ -like "GET /files/$($r.Not) *" })) 'no exe was requested' ($lines -join ' | ')
        if ($run -like '*-github') {
          Check ([bool]($lines | Where-Object { $_ -like "GET /files/$($r.Want).sha256 *" }) -and [bool]($lines | Where-Object { $_ -like "GET /files/$($r.Want).sig *" })) "it read the .sha256 and .sig of $($r.Want)"
          Check (-not ($lines | Where-Object { $_ -like "GET /files/$($r.Not).*" })) "it did not read those of $($r.Not)"
        } else { "       (manifest format: the chosen file shows only in the real run)" }
      } else {
      $invoked = Ui $app $title 'invoke' $buttons[$title]
      Check ("$invoked" -match '^invoked') "the button '$($buttons[$title])' was invoked" (((($dump -join ' | ') + ' // ' + "$invoked") -replace '(?s)^(.{0,600}).*$', '$1'))
      # The asset it asks for: the log, read until the exe it wants has been requested (or a minute passes).
      $want = "GET /files/$($r.Want) "; $until = (Get-Date).AddSeconds(90); $lines = @()
      do { Start-Sleep -Seconds 1; $lines = @(Get-Content $log | Select-Object -Skip $logMark) } until (($lines | Where-Object { $_ -like "$want*" }) -or (Get-Date) -gt $until)
      Start-Sleep -Seconds 3; $lines = @(Get-Content $log | Select-Object -Skip $logMark)
      Check ([bool]($lines | Where-Object { $_ -like "$want*" })) "the app asked for $($r.Want)" ($lines -join ' | ')
      Check (-not ($lines | Where-Object { $_ -like "GET /files/$($r.Not) *" })) "the app did not ask for $($r.Not)"
      # Only the GitHub format reads them as files; a manifest carries url, sha256 and signature inside latest.json.
      if ($run -like '*-github') { Check ([bool]($lines | Where-Object { $_ -like "GET /files/$($r.Want).sha256 *" }) -and [bool]($lines | Where-Object { $_ -like "GET /files/$($r.Want).sig *" })) "its .sha256 and .sig were read too" }
        $until = (Get-Date).AddSeconds(300)
        while ((Get-Item $exe).VersionInfo.ProductVersion -notlike '1.5.0*' -and (Get-Date) -lt $until) { Start-Sleep -Seconds 2 }
        Start-Sleep -Seconds 5
        Check ((Get-Item $exe).VersionInfo.ProductVersion -like '1.5.0*') "Baton.exe of the run is now $((Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0])"
        Check ((Get-Item $exe).Length -eq $r.WantBytes) "and it is the $(if ($r.Want -eq 'Baton.exe') { 'full' } else { 'lite' }) build ($((Get-Item $exe).Length) bytes)"
      }
    }
    $logMark = @(Get-Content $log).Count
    Stop-TrialApps; Stop-ById $app; $app = $null
    Start-Sleep -Seconds 2
  }
  if ((Get-FileHash $oldExe -Algorithm SHA256).Hash -ne $oldHash) { $fails++; 'FAIL the 1.4.2 reference changed' } else { 'OK   the 1.4.2 reference is unchanged' }
  if ($fails) { "$fails check(s) FAILED" } else { 'all checks passed' }
}
finally {
  # The apps and the server stop first; then everything signed or served goes: the files, the .sig, latest.json.
  Stop-TrialApps
  if ($app) { Stop-ById $app }
  if ($serverProc) { Stop-ById $serverProc }
  Start-Sleep -Seconds 1
  if (Test-Path $srv) { Remove-Item $srv -Recurse -Force }
  "cleaned: apps and server stopped, $(if (Test-Path $srv) { 'srv STILL THERE' } else { 'srv removed (signed files, .sig, latest.json)' })"
}
if ($fails) { exit 1 }
