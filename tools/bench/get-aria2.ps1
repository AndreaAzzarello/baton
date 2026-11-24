<#
.SYNOPSIS
  Gets the multi-connection command-line downloader the benchmark compares with, from the project's own release, and only if the file is
  the one whose SHA-256 is pinned here. It goes to %LOCALAPPDATA%\Baton-bench\tools\aria2 (not the repository, not the PATH).
.NOTES
  The aria2 project publishes no hash for its releases (not in the notes, not as a GitHub digest). The pinned SHA-256 is the one in the public
  manifest of Scoop's Main bucket (bucket/aria2.json, version 1.37.0-1) for this same file, and it matches what was computed here on
  2026-11-24. So it is a hash published by a third party, not by the project: docs/benchmarks.md says so.
#>
param([string]$Tools = (Join-Path $env:LOCALAPPDATA 'Baton-bench\tools'))
$ErrorActionPreference = 'Stop'
$url = 'https://github.com/aria2/aria2/releases/download/release-1.37.0/aria2-1.37.0-win-64bit-build1.zip'
$sha256 = '67d015301eef0b612191212d564c5bb0a14b5b9c4796b76454276a4d28d9b288'
$target = Join-Path $Tools 'aria2'
if (Test-Path (Join-Path $target 'aria2c.exe')) { "aria2c is already there: ${target}"; return }

# the download goes to a new, empty folder of its own, and is not opened before its hash is checked
$stage = Join-Path $env:TEMP ('baton-bench-aria2-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $stage | Out-Null
try {
  [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
  $zip = Join-Path $stage 'aria2.zip'
  Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
  $actual = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
  if ($actual -ne $sha256) { throw "SHA-256 of the download is $actual, not the pinned ${sha256}: not used" }
  $unpacked = Join-Path $stage 'unpacked'
  Expand-Archive -Path $zip -DestinationPath $unpacked
  $exe = Get-ChildItem $unpacked -Recurse -Filter aria2c.exe | Select-Object -First 1
  if (-not $exe) { throw 'aria2c.exe is not in the archive' }
  New-Item -ItemType Directory -Force $target | Out-Null
  Copy-Item $exe.FullName (Join-Path $target 'aria2c.exe')
  @{ Url = $url; Sha256 = $sha256; HashSource = "Scoop Main bucket manifest bucket/aria2.json 1.37.0-1 (not published by the aria2 project)"; Fetched = (Get-Date -Format o) } |
    ConvertTo-Json | Set-Content (Join-Path $target 'SOURCE.json') -Encoding UTF8
  "aria2c $((& (Join-Path $target 'aria2c.exe') --version | Select-Object -First 1)) -> $target"
} finally {
  Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
}
