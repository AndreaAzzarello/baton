<#
.SYNOPSIS
  Gets a published Baton release for the end-to-end benchmark and checks it the way the app checks an update (tools\verify-release.ps1):
  Baton.exe with its .sha256 and .sig, and batonctl.exe out of the signed baton-extension-<version>.zip. Nothing is installed; the files go to
  %LOCALAPPDATA%\Baton-bench\tools\baton-<version>\ (not the repository, not the PATH) and are only ever run with BATON_DATA set.
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\bench\get-baton-release.ps1 -Version 1.4.2
.NOTES
  Reads the public release with `gh release download` (a download, not a write to GitHub).
#>
param(
  [string]$Version = '1.4.2',
  [string]$Repo = 'AndreaAzzarello/baton',
  [string]$Tools = (Join-Path $env:LOCALAPPDATA 'Baton-bench\tools')
)
$ErrorActionPreference = 'Stop'
$verify = Join-Path (Split-Path $PSScriptRoot) 'verify-release.ps1'
$target = Join-Path $Tools "baton-$Version"
if ((Test-Path (Join-Path $target 'Baton.exe')) -and (Test-Path (Join-Path $target 'batonctl.exe'))) { "already there: $target"; return }

$stage = Join-Path $env:TEMP ('baton-bench-release-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $stage | Out-Null
try {
  $tag = "v$Version"
  $assets = 'Baton.exe', 'Baton.exe.sha256', 'Baton.exe.sig', "baton-extension-$Version.zip", "baton-extension-$Version.zip.sha256", "baton-extension-$Version.zip.sig"
  foreach ($a in $assets) { gh release download $tag --repo $Repo --pattern $a --dir $stage; if ($LASTEXITCODE) { throw "gh could not download $a" } }
  & $verify -Exe (Join-Path $stage 'Baton.exe') -Version $Version
  if ($LASTEXITCODE) { throw 'Baton.exe did not verify' }
  & $verify -Exe (Join-Path $stage "baton-extension-$Version.zip")
  if ($LASTEXITCODE) { throw 'the extension package did not verify' }
  Add-Type -AssemblyName System.IO.Compression.FileSystem
  $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $stage "baton-extension-$Version.zip"))
  try {
    $entry = $zip.Entries | Where-Object { $_.Name -eq 'batonctl.exe' } | Select-Object -First 1
    if (-not $entry) { throw 'batonctl.exe is not in the signed package' }
    New-Item -ItemType Directory -Force $target | Out-Null
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $target 'batonctl.exe'), $true)
  } finally { $zip.Dispose() }
  Copy-Item (Join-Path $stage 'Baton.exe') (Join-Path $target 'Baton.exe')
  @{ Version = $Version; Repo = $Repo; Fetched = (Get-Date -Format o)
     BatonExeSha256 = (Get-FileHash (Join-Path $target 'Baton.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
     BatonctlSha256 = (Get-FileHash (Join-Path $target 'batonctl.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
     Verified = 'tools\verify-release.ps1 (SHA-256 and ECDSA signature) on Baton.exe and on the extension package' } |
    ConvertTo-Json | Set-Content (Join-Path $target 'SOURCE.json') -Encoding UTF8
  "Baton $Version verified -> $target"
} finally { Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue }
