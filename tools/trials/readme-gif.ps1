<#
.SYNOPSIS
  GIF G1 of the README: a 100 MB download in real time (the server of scenario S1: 2 MB/s per connection, 40 ms), the progress window with the
  connections on the segments, a pause and a resume. English or Italian. The isolated app only; nothing is simulated on the desktop.
.DESCRIPTION
  - Baton.exe and batonctl.exe are run from a copy in <work>\gif\app (finish.ps1 recognizes them by that path), never the real app.
  - The app's data and its Downloads folder live on a virtual drive (subst B:) of <work>\gif\store, so no path of the user's profile is
    ever drawn in a frame. The script refuses if B: is taken, and in the finally it stops the app before it removes the drive.
  - The pipe is the sandbox one (named from B:\data) and is accepted only if its server is the process started here.
  - The window is captured with PrintWindow (works behind other windows; flag 2), a frame about every 250 ms; the time between two captures
    is the delay of the frame, so the GIF plays in real time. A black frame is captured again, never dropped.
  - Pause and resume are UI Automation Invoke calls on the toolbar buttons, the row is selected with SelectionItem: no mouse, no keys.
  - The frames are put together by Pillow (python -I) and checked: 10 s at most, 3 MB at most.
  - Every name in the two windows is read through UI Automation and the script fails if one holds a path of the user's profile.
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\trials\readme-gif.ps1 -Language en -Out docs\screenshots\demo.gif
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\trials\readme-gif.ps1 -Language it -Out docs\screenshots\demo.it.gif
#>
param(
  [ValidateSet('en', 'it')][string]$Language = 'en',
  [Parameter(Mandatory)][string]$Out,
  [string]$AppDir,
  [ValidateSet('Light', 'Dark')][string]$Theme = 'Dark',
  [int]$IntervalMs = 250,
  [int]$PauseAfterSeconds = 3, [int]$PauseSeconds = 1,
  [string]$Drive = 'B:',
  [string]$Name = 'open-movie-1080p.mp4',
  [string]$Work = (Join-Path $env:TEMP 'dm-trials')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot)
if (-not $AppDir) { $AppDir = Join-Path $root 'publish' }
. (Join-Path $PSScriptRoot 'sandbox.ps1')
$serverExe = Join-Path $root 'tools\bench\BenchServer\bin\Release\net10.0\BenchServer.exe'
$store = Join-Path $root 'src\Baton.Core\DownloadStore.cs'
$base = Join-Path $Work 'gif'
$frames = Join-Path $base "frames-$Language"
$names = if ($Language -eq 'it') { @{ Pause = 'Pausa'; Start = 'Avvia'; Progress = 'Avanzamento' } } else { @{ Pause = 'Pause'; Start = 'Start'; Progress = 'Progress' } }

Add-Type -AssemblyName System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class G {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  public struct RECT { public int L, T, R, B; }
  // The visible top-level windows of one process, the progress window ("NN % · name") before the main one.
  public static IntPtr Find(uint pid, bool progress) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h, l) => {
      if (!IsWindowVisible(h)) return true;
      uint p; GetWindowThreadProcessId(h, out p);
      if (p != pid) return true;
      var sb = new StringBuilder(512); GetWindowText(h, sb, 512);
      var t = sb.ToString();
      bool isProgress = t.Contains("\u00b7");
      if (isProgress == progress && found == IntPtr.Zero) found = h;
      return true; }, IntPtr.Zero);
    return found;
  }
  public static System.Drawing.Bitmap Shot(IntPtr h) {
    RECT r; GetWindowRect(h, out r);
    var bmp = new System.Drawing.Bitmap(r.R - r.L, r.B - r.T);
    using (var g = System.Drawing.Graphics.FromImage(bmp)) { IntPtr dc = g.GetHdc(); PrintWindow(h, dc, 2); g.ReleaseHdc(dc); }
    return bmp;
  }
  // True when the frame is (almost) all black: PrintWindow sometimes returns that while WPF has not drawn yet.
  public static bool IsBlack(System.Drawing.Bitmap b) {
    int step = Math.Max(1, Math.Min(b.Width, b.Height) / 16);
    for (int y = 0; y < b.Height; y += step) for (int x = 0; x < b.Width; x += step) {
      var c = b.GetPixel(x, y); if (c.R > 12 || c.G > 12 || c.B > 12) return false; }
    return true;
  }
}
"@
[G]::SetProcessDPIAware() | Out-Null
$A = [System.Windows.Automation.AutomationElement]
$TS = [System.Windows.Automation.TreeScope]

function Find-Element([System.Windows.Automation.AutomationElement]$window, [string]$name, [switch]$Row) {
  if ($Row) {
    # A row's UI Automation name is "file, status, size": found by the file name it starts with.
    $c = New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataItem)
    foreach ($e in $window.FindAll($TS::Descendants, $c)) { if ($e.Current.Name -like "$name*") { return $e } }
    return $null
  }
  $window.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $name)))
}
function Main-Window([int]$procId) {
  $pc = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $procId)
  foreach ($w in $A::RootElement.FindAll($TS::Children, $pc)) { if ($w.Current.Name -eq 'Baton') { return $w } }
}
function Invoke-Button([System.Windows.Automation.AutomationElement]$window, [string]$name) {
  $b = Find-Element $window $name
  if (-not $b) { throw "button '$name' not found" }
  $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

# ------------------------------------------------------------------------------------------------------------------------------
foreach ($f in (Join-Path $AppDir 'Baton.exe'), (Join-Path $AppDir 'batonctl.exe'), $serverExe) { if (-not (Test-Path $f)) { throw "missing $f" } }
python -I -c "import PIL" 2>$null; if ($LASTEXITCODE) { throw 'Pillow is not installed for python' }
# The drive must be free: nothing is taken over.
if ((Test-Path "$Drive\") -or ((subst) -match "^$([regex]::Escape($Drive))")) { throw "$Drive is taken: choose another -Drive" }
if (@(Get-Process -Name Baton -ErrorAction SilentlyContinue).Count) { Write-Host 'note: a Baton process is running (the real app?): it is never touched, the pipe is checked by process id' }

New-Item -ItemType Directory -Force $base | Out-Null
$store1 = Join-Path $base 'store'
foreach ($d in $store1, $frames) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }
New-Item -ItemType Directory -Force $store1, $frames | Out-Null
$copy = Join-Path $base 'app'
New-Item -ItemType Directory -Force $copy | Out-Null
Copy-Item (Join-Path $AppDir 'Baton.exe') "$copy\Baton.exe" -Force; Copy-Item (Join-Path $AppDir 'batonctl.exe') "$copy\batonctl.exe" -Force
$exe = "$copy\Baton.exe"; $ctl = "$copy\batonctl.exe"

$server = $null; $app = $null; $mapped = $false; $log = @()
try {
  subst $Drive $store1
  if ($LASTEXITCODE) { throw "subst $Drive failed" }
  $mapped = $true
  $data = "$Drive\data"; $dl = "$Drive\Downloads"
  New-Item -ItemType Directory -Force $data, $dl | Out-Null

  # The first start writes the default categories; then settings and category folders go in while the app is closed.
  $first = Start-SandboxBaton $exe $data '--tray'
  try { Wait-SandboxPipe $first $data | Out-Null; Start-Sleep -Seconds 2 } finally { Stop-ById $first }
  Start-Sleep -Seconds 1
  Set-TrialCategoryFolders $data $dl | Out-Null
  Set-TrialSettings $data @{ Language = $Language; Theme = $Theme; UpdateCheckEnabled = '0'; DesktopRelocationAsked = '1'; CategoryModeAsked = '1'; PortableBrowserHost = '0' } $store

  $psi = New-Object Diagnostics.ProcessStartInfo $serverExe
  $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardInput = $true
  $server = [Diagnostics.Process]::Start($psi)
  $http = ($server.StandardOutput.ReadLine() | ConvertFrom-Json).http
  if (-not $http) { throw 'BenchServer did not say where it listens' }
  $url = "$http/f/${Name}?size=104857600&conn=2000000&rtt=40"

  $app = Start-SandboxBaton $exe $data ''
  $pipe = Wait-SandboxPipe $app $data
  Write-Host "pipe: $pipe (server = process $($app.Id)); data on $Drive"
  Start-Sleep -Milliseconds 1500
  $main = Main-Window $app.Id
  if (-not $main) { throw 'the main window did not open' }

  # --- the scene -------------------------------------------------------------------------------------------------------------
  $clock = [Diagnostics.Stopwatch]::StartNew()
  $shots = New-Object System.Collections.Generic.List[object]   # @{ Main; Progress; AtMs }
  function Shoot([IntPtr]$h, [string]$kind) {
    for ($try = 0; $try -lt 4; $try++) {
      $bmp = [G]::Shot($h)
      if (-not [G]::IsBlack($bmp)) { break }
      $bmp.Dispose(); $bmp = $null; Start-Sleep -Milliseconds 60   # a black frame is captured again
    }
    if (-not $bmp) { throw "four black captures of the $kind window in a row" }
    $file = Join-Path $frames ('f{0:D3}-{1}.png' -f $shots.Count, $kind)
    $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    $file
  }
  # The main window every time; the progress window as well when it is open (the GIF puts it over the main one, as on the desktop).
  function Capture([switch]$Progress) {
    $hm = [G]::Find([uint32]$app.Id, $false)
    if ($hm -eq [IntPtr]::Zero) { throw 'the main window is gone' }
    $at = $clock.ElapsedMilliseconds
    $main = Shoot $hm 'main'
    $prog = $null
    if ($Progress) { $hp = [G]::Find([uint32]$app.Id, $true); if ($hp -ne [IntPtr]::Zero) { $prog = Shoot $hp 'progress' } }
    $shots.Add(@{ Main = $main; Progress = $prog; AtMs = $at })
  }
  function Wait-Until([long]$ms, [switch]$Progress) { while ($clock.ElapsedMilliseconds -lt $ms) { Capture -Progress:$Progress; $left = $ms - $clock.ElapsedMilliseconds; if ($left -gt 0) { Start-Sleep -Milliseconds ([math]::Min($IntervalMs, $left)) } } }

  Capture                                                                     # the empty list: the start of the story
  $add = Invoke-BatonCtl $ctl $data @('add', '--folder', $dl, '--start', '--json', $url)
  if ($add.Exit -ne 0) { throw "batonctl add failed: $($add.Out) $($add.Err)" }
  $t0 = $clock.ElapsedMilliseconds
  Wait-Until ($t0 + 1000)                                              # the row, "Connecting", the first bytes
  $row = $null
  for ($i = 0; $i -lt 40 -and -not $row; $i++) { $row = Find-Element $main $Name -Row; if (-not $row) { Start-Sleep -Milliseconds 100 } }
  if (-not $row) { throw 'the download row did not appear' }
  $row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
  Invoke-Button $main $names.Progress                                         # opens the progress window
  for ($i = 0; $i -lt 40 -and -not [G]::Find([uint32]$app.Id, $true); $i++) { Start-Sleep -Milliseconds 100 }
  if (-not [G]::Find([uint32]$app.Id, $true)) { throw 'the progress window did not open' }
  Wait-Until ($t0 + $PauseAfterSeconds * 1000) -Progress
  Invoke-Button $main $names.Pause; $log += 'paused'
  Wait-Until ($clock.ElapsedMilliseconds + $PauseSeconds * 1000) -Progress
  Invoke-Button $main $names.Start; $log += 'resumed'
  # Until it is done: the progress window closes or the file shows up complete.
  $deadline = $clock.ElapsedMilliseconds + 60000
  while ($clock.ElapsedMilliseconds -lt $deadline) {
    $final = Join-Path $dl $Name
    $done = Test-Path -LiteralPath $final
    Capture -Progress
    if ($done) { Start-Sleep -Milliseconds 400; Capture; break }
    Start-Sleep -Milliseconds $IntervalMs
  }
  if (-not $done) { throw 'the download did not complete in 60 s' }
  $total = $clock.ElapsedMilliseconds
  Write-Host ("captured {0} frames in {1:N1} s ({2})" -f $shots.Count, ($total / 1000), ($log -join ', '))

  # --- privacy: every name the two windows expose --------------------------------------------------------------------------------
  $texts = @()
  foreach ($w in @($main) + @($A::RootElement.FindAll($TS::Children, (New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, [int]$app.Id))))) {
    foreach ($e in $w.FindAll($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) { $texts += $e.Current.Name; $texts += $e.Current.HelpText }
  }
  $bad = @($texts | Where-Object { $_ -and ($_ -match '(?i)[A-Z]:\\Users\\' -or $_ -match [regex]::Escape($env:USERNAME) -or $_ -match [regex]::Escape($env:COMPUTERNAME)) })
  if ($bad.Count) { throw "a window shows a personal path or name: $($bad -join ' | ')" }

  # --- the GIF -------------------------------------------------------------------------------------------------------------------
  $list = Join-Path $base "frames-$Language.json"
  [IO.File]::WriteAllText($list, (ConvertTo-Json -InputObject @($shots | ForEach-Object { @{ main = $_.Main; progress = $_.Progress; at = $_.AtMs } }) -Compress), (New-Object Text.UTF8Encoding $false))
  $py = Join-Path $base 'make-gif.py'
  Set-Content $py -Encoding UTF8 @'
import json, sys, os
from PIL import Image
frames = json.load(open(sys.argv[1], encoding='utf-8'))
out, total_ms = sys.argv[2], int(sys.argv[3])
def load(f): return Image.open(f).convert('RGB')
composed = []
for f in frames:
    base = load(f['main'])
    if f.get('progress'):                      # the progress window over the main one, centered, as it opens on the desktop
        p = load(f['progress'])
        base.paste(p, ((base.width - p.width) // 2, (base.height - p.height) // 2))
    composed.append(base)
W, H = composed[0].size
scale = min(1.0, 900 / W)                      # the README shows it at 560 px; 900 px keeps the text readable on a sharp screen
W2, H2 = int(W * scale), int(H * scale)
canvases = [c.resize((W2, H2), Image.LANCZOS) for c in composed]
# One palette for every frame (taken from all of them) keeps the colors from flickering.
sheet = Image.new('RGB', (W2, H2 * len(canvases)))
for k, c in enumerate(canvases): sheet.paste(c, (0, k * H2))
pal = sheet.quantize(colors=128, method=Image.Quantize.MEDIANCUT, dither=Image.Dither.NONE)
frames_q = [c.quantize(palette=pal, dither=Image.Dither.NONE) for c in canvases]
at = [f['at'] for f in frames]
dur = [max(20, at[k + 1] - at[k]) for k in range(len(at) - 1)] + [800]   # the last frame stays on screen a moment (the whole GIF must stay within 10 s)
frames_q[0].save(out, save_all=True, append_images=frames_q[1:], duration=dur, loop=0, optimize=True, disposal=1)
print('frames', len(frames_q), 'size', W2, 'x', H2, 'seconds', round(sum(dur) / 1000, 1), 'bytes', os.path.getsize(out))
'@
  $outFull = if ([IO.Path]::IsPathRooted($Out)) { $Out } else { Join-Path $root $Out }
  $res = Invoke-Py (Get-Content $py -Raw) @($list, $outFull, "$total")
  Write-Host ($res -join "`n")
  $size = (Get-Item $outFull).Length
  $seconds = [double](($res -join ' ') -replace '.*seconds ([0-9.]+).*', '$1')
  if ($size -gt 3MB) { throw "the GIF is $size bytes, over 3 MB" }
  if ($seconds -gt 10.0) { throw "the GIF lasts $seconds s, over 10 s" }
  Write-Host "OK: $outFull ($([math]::Round($size / 1MB, 2)) MB, $seconds s)"
}
finally {
  # The app is stopped first, then the drive goes (a running app would hold files on it).
  if ($app) { Stop-ById $app }
  if ($server) { Stop-ById $server }
  Start-Sleep -Seconds 1
  if ($mapped) { subst $Drive /d }
  Write-Host "finished: app stopped, server stopped, $Drive removed"
}
