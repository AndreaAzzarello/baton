<#
.SYNOPSIS
Writes latest.json, the update manifest, from the signed files of a release folder: the full build at the top level (what every version
since 1.1 reads), the lite build under "variants.lite", the extension's package under "extension".

.EXAMPLE
powershell -File tools\make-feed.ps1 -Dir out\release -BaseUrl https://example.org/baton/1.5.0 -Notes "What is new"

.DESCRIPTION
Reads Baton.exe, Baton-lite-net<N>.exe (optional) and baton-extension-<version>.zip (optional) with the .sha256 and .sig that
tools\sign-release.ps1 wrote next to them; it signs nothing. It stops when the versions in the .sig files differ, when a hash file does
not match its file, when the full build is missing, or when a file is not the build its name says. The top level always points at
Baton.exe, so a manifest never offers the lite build to a version that does not know it.
#>
param(
    [Parameter(Mandatory)][string]$Dir,
    [Parameter(Mandatory)][string]$BaseUrl,
    [string]$Notes = ''
)
$ErrorActionPreference = 'Stop'
$Dir = (Resolve-Path -LiteralPath $Dir).Path
$BaseUrl = $BaseUrl.TrimEnd('/')
# The same rule as the app: https, or http only to this computer (local trials).
if ($BaseUrl -notmatch '^(https://|http://(127\.0\.0\.1|localhost)[:/])') { throw 'The download address must be https.' }
. (Join-Path $PSScriptRoot 'release-names.ps1')
$utf8 = New-Object Text.UTF8Encoding($false)

# One signed file: its entry (url, sha256, signature) and the version its signature says.
function Read-Signed([string]$name) {
    $file = Join-Path $Dir $name
    foreach ($f in $file, "$file.sha256", "$file.sig") { if (-not (Test-Path -LiteralPath $f)) { throw "$([IO.Path]::GetFileName($f)) is missing: sign $name first (tools\sign-release.ps1)." } }
    $sha = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
    $declared = if ((Get-Content -LiteralPath "$file.sha256" -Raw) -match '\b[0-9a-fA-F]{64}\b') { $Matches[0].ToLowerInvariant() } else { '(none)' }
    if ($declared -ne $sha) { throw "$name.sha256 says $declared, the file is $sha." }
    $sig = [IO.File]::ReadAllText("$file.sig")
    if ($sig -notmatch '(?m)^# (\S+) (\d+\.\d+\.\d+)\s*$') { throw "$name.sig has no '# <name> <version>' line." }
    if ($Matches[1] -cne $name) { throw "$name.sig was written for $($Matches[1])." }
    [pscustomobject]@{ Name = $name; Url = "$BaseUrl/$name"; Sha256 = $sha; Signature = $sig; Version = $Matches[2] }
}

$full = Read-Signed 'Baton.exe'
if ((Get-VariantOfName $full.Name) -ne 'full') { throw 'Baton.exe is not the full build.' }
$liteFiles = @(Get-ChildItem -LiteralPath $Dir -File | Where-Object { (Get-VariantOfName $_.Name) -eq 'lite' })
if ($liteFiles.Count -gt 1) { throw "More than one lite build in $Dir ($($liteFiles.Name -join ', ')): a release has one." }
$lite = if ($liteFiles.Count -eq 1) { Read-Signed $liteFiles[0].Name } else { $null }
$package = Get-ChildItem -LiteralPath $Dir -File | Where-Object { $_.Name -cmatch '^baton-extension-\d+\.\d+\.\d+\.zip$' } | Select-Object -First 1
$extension = if ($package) { Read-Signed $package.Name } else { $null }

foreach ($other in $lite, $extension) {
    if ($other -and $other.Version -ne $full.Version) { throw "$($other.Name) is signed as $($other.Version), Baton.exe as $($full.Version): one release, one version." }
}

$manifest = [ordered]@{ version = $full.Version; notes = $Notes; url = $full.Url; sha256 = $full.Sha256; signature = $full.Signature }
if ($lite) { $manifest.variants = [ordered]@{ lite = [ordered]@{ url = $lite.Url; sha256 = $lite.Sha256; signature = $lite.Signature } } }
if ($extension) { $manifest.extension = [ordered]@{ url = $extension.Url; sha256 = $extension.Sha256; signature = $extension.Signature } }
if ($manifest.url -notmatch '/Baton\.exe$') { throw 'The top level of the manifest must point at Baton.exe.' }
$path = Join-Path $Dir 'latest.json'
[IO.File]::WriteAllText($path, ($manifest | ConvertTo-Json -Depth 5), $utf8)
"latest.json: version $($full.Version), full build$(if ($lite) { ", lite build ($($lite.Name))" })$(if ($extension) { ", extension package" })"
