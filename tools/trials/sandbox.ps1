# Shared by the trial scripts (dot-sourced, not a script to run alone): an isolated Baton the way the bench starts one, with the
# pipe checked by who listens on it, not by its name alone.
#   - the app starts only with BATON_DATA set to a folder of its own (registry in memory, own data, own pipe);
#   - nothing is sent to it before the pipe exists AND its server is the process started here (GetNamedPipeServerProcessId);
#   - only a process started here is ever stopped, by its id.

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class PipeOwner {
  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint serverProcessId);
  public static int ServerOf(System.IO.Pipes.NamedPipeClientStream pipe) {
    uint pid;
    return GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid) ? (int)pid : -1;
  }
}
'@ -ErrorAction SilentlyContinue

# Windows PowerShell 5.1 strips double quotes from arguments of external programs, so Python code goes in a file.
function Invoke-Py([string]$code, [string[]]$arguments) {
  $dir = Join-Path ($(if ($env:DM_TRIALS) { $env:DM_TRIALS } else { Join-Path $env:TEMP 'dm-trials' })) 'py'
  New-Item -ItemType Directory -Force $dir | Out-Null
  $hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($code))[0..5]) -replace '-'
  $file = Join-Path $dir "$hash.py"
  [IO.File]::WriteAllText($file, $code.Replace("`r`n", "`n"), (New-Object Text.UTF8Encoding $false))
  python -I $file @arguments
}

function Quote-Argument([string]$value) { '"' + ($value -replace '"', '\"') + '"' }

# The pipe of an app started with BATON_DATA = $data (Baton.Core.Integration.PipeNames.ForSandbox): the default name, a dot, and
# the first 4 bytes of SHA-256 of the folder in lower case. The default name is not repeated here: the real pipe is the one without a suffix.
function Get-SandboxPipeSuffix([string]$data) {
  $full = [IO.Path]::GetFullPath($data).TrimEnd('\')
  $digest = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($full.ToLowerInvariant()))
  '.' + (($digest[0..3] | ForEach-Object { $_.ToString('X2') }) -join '')
}

# The full name of the sandbox pipe, found by its suffix among the open pipes (the default name is computed by the app).
function Find-SandboxPipe([string]$data) {
  $suffix = Get-SandboxPipeSuffix $data
  $found = @([IO.Directory]::GetFiles('\\.\pipe\') | Where-Object { $_.EndsWith($suffix, [StringComparison]::OrdinalIgnoreCase) })
  if ($found.Count -eq 1) { $found[0].Substring('\\.\pipe\'.Length) } else { $null }
}

# Starts the app isolated. An empty database file means "not a new installation": the welcome window does not open.
function Start-SandboxBaton([string]$exe, [string]$data, [string]$arguments = '--tray') {
  New-Item -ItemType Directory -Force $data | Out-Null
  $db = Join-Path $data 'downloads.db'
  if (-not (Test-Path $db)) { New-Item -ItemType File $db | Out-Null }
  $psi = New-Object Diagnostics.ProcessStartInfo $exe
  $psi.Arguments = $arguments; $psi.UseShellExecute = $false
  $psi.EnvironmentVariables['BATON_DATA'] = $data
  [void]$psi.EnvironmentVariables.Remove('DOWNLOADMANAGER_DATA')
  [Diagnostics.Process]::Start($psi)
}

# Waits for the sandbox pipe, then connects once to it and checks that its server is the process $proc. Returns the pipe name;
# throws (and the caller stops) if the pipe is not there in time or belongs to another process.
function Wait-SandboxPipe([Diagnostics.Process]$proc, [string]$data, [int]$timeoutSeconds = 60) {
  $deadline = (Get-Date).AddSeconds($timeoutSeconds)
  $name = $null
  while (-not ($name = Find-SandboxPipe $data)) {
    if ($proc.HasExited) { throw "Baton exited at start (exit $($proc.ExitCode))" }
    if ((Get-Date) -gt $deadline) { throw "the isolated pipe (...$(Get-SandboxPipeSuffix $data)) did not appear in $timeoutSeconds s" }
    Start-Sleep -Milliseconds 200
  }
  $client = New-Object IO.Pipes.NamedPipeClientStream('.', $name, [IO.Pipes.PipeDirection]::InOut)
  try {
    $client.Connect(5000)
    $owner = [PipeOwner]::ServerOf($client)
  } finally { $client.Dispose() }
  if ($owner -ne $proc.Id) { throw "the pipe $name belongs to process $owner, not to the one started here ($($proc.Id)): stopped, nothing was sent" }
  $name
}

function Invoke-BatonCtl([string]$ctl, [string]$data, [string[]]$arguments, [int]$timeoutMs = 30000) {
  $psi = New-Object Diagnostics.ProcessStartInfo $ctl
  $psi.Arguments = ($arguments | ForEach-Object { Quote-Argument $_ }) -join ' '
  $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
  $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.StandardOutputEncoding = [Text.Encoding]::UTF8; $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
  $psi.EnvironmentVariables['BATON_DATA'] = $data
  [void]$psi.EnvironmentVariables.Remove('DOWNLOADMANAGER_DATA')
  $p = [Diagnostics.Process]::Start($psi)
  $out = $p.StandardOutput.ReadToEndAsync(); $err = $p.StandardError.ReadToEndAsync()
  if (-not $p.WaitForExit($timeoutMs)) { try { $p.Kill() } catch { }; return [pscustomobject]@{ Exit = -1; Out = ''; Err = 'batonctl timed out' } }
  [pscustomobject]@{ Exit = $p.ExitCode; Out = $out.Result.Trim(); Err = $err.Result.Trim() }
}

function Stop-ById([Diagnostics.Process]$proc) {
  try { if ($proc -and -not $proc.HasExited) { $proc.Kill(); [void]$proc.WaitForExit(10000) } } catch { }
}

# Writes settings into the database of an isolated app that is NOT running. A key the app does not read (a typo) would be written without
# an error, so each key is checked against the store's own list first. A value of $null deletes the key (the default applies again).
function Set-TrialSettings([string]$data, [hashtable]$settings, [string]$storeSource) {
  $source = Get-Content $storeSource -Raw
  foreach ($key in $settings.Keys) {
    if ($source -notmatch ('case nameof\(AppSettings\.' + [regex]::Escape($key) + '\)')) { throw "the store does not read a setting called '$key'" }
  }
  # Windows PowerShell 5.1 turns a piped array of arrays into an object with a "value" key: the hashtable goes in as it is.
  $json = ConvertTo-Json -InputObject $settings -Compress
  $py = @'
import sqlite3, sys, json
d = sqlite3.connect(sys.argv[1])
for k, v in json.load(open(sys.argv[2], encoding='utf-8')).items():
    if v is None:
        d.execute("DELETE FROM settings WHERE key=?", (k,))
    else:
        d.execute("INSERT INTO settings(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (k, v))
d.commit()
'@
  # The JSON goes through a file too (its quotes would be stripped); Python reads the file.
  $jsonFile = Join-Path $env:TEMP ('dm-settings-' + [guid]::NewGuid().ToString('N') + '.json')
  [IO.File]::WriteAllText($jsonFile, $json, (New-Object Text.UTF8Encoding $false))
  try { Invoke-Py $py @((Join-Path $data 'downloads.db'), $jsonFile) } finally { Remove-Item $jsonFile -Force -ErrorAction SilentlyContinue }
  # Read back: every key must now hold what was asked for (a silent no-op is how a setting that never applied goes unseen).
  $back = Invoke-Py "import sqlite3, sys`nfor r in sqlite3.connect(sys.argv[1]).execute('SELECT key, value FROM settings'):`n    print(r[0] + '=' + str(r[1]))" @((Join-Path $data 'downloads.db'))
  foreach ($key in $settings.Keys) {
    $stored = @($back | Where-Object { $_ -like "$key=*" })
    if ($null -eq $settings[$key]) { if ($stored.Count) { throw "setting '$key' was not removed" } }
    elseif ($stored.Count -ne 1 -or $stored[0] -ne "$key=$($settings[$key])") { throw "setting '$key' was not stored as asked: $($stored -join ';')" }
  }
  if ($LASTEXITCODE) { throw 'could not write the settings' }
}

# Points every category at a folder of the trial, before anything is downloaded (the real ones are on the user's Desktop).
function Set-TrialCategoryFolders([string]$data, [string]$folder) {
  New-Item -ItemType Directory -Force $folder | Out-Null
  $py = @'
import sqlite3, sys
d = sqlite3.connect(sys.argv[1])
d.execute("UPDATE categories SET folder=?", (sys.argv[2],))
d.commit()
print(d.execute("SELECT count(*) FROM categories").fetchone()[0])
'@
  Invoke-Py $py @((Join-Path $data 'downloads.db'), $folder)
}

# Sends the main window of a process to the bottom of the stack without activating it (a window that just opened must not sit over
# what the user is doing). PrintWindow still draws it, and UI Automation does not need it in front.
Add-Type -Namespace TrialWin -Name Z -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);' -ErrorAction SilentlyContinue
function Send-WindowBehind([Diagnostics.Process]$proc) {
  $proc.Refresh()
  if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { [void][TrialWin.Z]::SetWindowPos($proc.MainWindowHandle, [IntPtr]1, 0, 0, 0, 0, 0x13) }  # HWND_BOTTOM; NOSIZE | NOMOVE | NOACTIVATE
}

# The folders of the categories as the app stored them.
function Get-CategoryFolders([string]$data) {
  $py = @'
import sqlite3, sys
for r in sqlite3.connect(sys.argv[1]).execute("SELECT folder FROM categories"):
    print(r[0])
'@
  @(Invoke-Py $py @((Join-Path $data 'downloads.db')))
}

# A free TCP port on loopback, for a local BenchServer or feed.
function Get-FreePort {
  $l = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $l.Start(); $port = $l.LocalEndpoint.Port; $l.Stop(); $port
}
