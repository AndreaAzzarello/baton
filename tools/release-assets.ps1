<#
.SYNOPSIS
The order in which the files of a release are uploaded, and a check of the assets a release really has.

.EXAMPLE
powershell -File tools\release-assets.ps1 -Dir out\release                        # the files, in the order to upload them
powershell -File tools\release-assets.ps1 -Dir out\release -Check assets.json     # assets.json: the "assets" of the GitHub release

.DESCRIPTION
Upload order: Baton.exe, with its .sha256 and .sig, goes up first and alone (a draft with those three files), then the others one at a
time; nothing is ever re-uploaded over an ".exe" (--clobber), delete it and upload it again instead.
GitHub's API lists the assets by NAME, not in the order they were uploaded, so the order of the upload does not decide what a client
sees. Versions 1.1 and older take the first ".exe" of that list (so the lite build, the installer or Baton.exe, whichever comes first
by name: a known limit, docs\SIGNING.md); 1.2 and later choose by exact name.
-Check reads a release's JSON (an object with "assets", or the list itself) and fails unless: every file of -Dir is there and nothing
else is (exact names), Baton.exe with its .sha256 and .sig are among them, and the "digest" (sha256) the API reports for each asset is
the hash of the signed file of the same name in -Dir. Read the release by id for a draft (GitHub's "releases/tags/<tag>" does not return
drafts, "releases/<id>" does) and again after publishing from "releases/latest", the address the app reads.
#>
param(
    [Parameter(Mandatory)][string]$Dir,
    [string]$Check
)
$ErrorActionPreference = 'Stop'
$Dir = (Resolve-Path -LiteralPath $Dir).Path
$names = [string[]]@(Get-ChildItem -LiteralPath $Dir -File | Where-Object { $_.Name -ne 'latest.json' } | ForEach-Object { $_.Name })
if ($names -cnotcontains 'Baton.exe') { throw "Baton.exe is not in $Dir." }
$first = @('Baton.exe', 'Baton.exe.sha256', 'Baton.exe.sig')
$rest = [string[]]@($names | Where-Object { $first -cnotcontains $_ })
[Array]::Sort($rest, [StringComparer]::Ordinal)
$order = @($first | Where-Object { $names -ccontains $_ }) + $rest

if (-not $Check) { $order; return }

$json = Get-Content -LiteralPath $Check -Raw | ConvertFrom-Json
$assets = if ($json -is [array]) { $json } elseif ($json.PSObject.Properties.Name -contains 'assets') { $json.assets } else { throw "$Check has no assets." }
$actual = [string[]]@($assets | ForEach-Object { $_.name })
$problems = @()
foreach ($n in $first) { if ($names -cnotcontains $n) { $problems += "not in -Dir: $n (sign Baton.exe first)" } }
foreach ($n in $names) { if ($actual -cnotcontains $n) { $problems += "missing: $n" } }
foreach ($n in $actual) { if ($names -cnotcontains $n) { $problems += "unexpected: $n" } }
foreach ($a in $assets) {
    if ($names -cnotcontains $a.name) { continue }
    $want = (Get-FileHash -LiteralPath (Join-Path $Dir $a.name) -Algorithm SHA256).Hash.ToLowerInvariant()
    $got = if ($a.PSObject.Properties.Name -contains 'digest' -and "$($a.digest)" -match '^sha256:([0-9a-fA-F]{64})$') { $Matches[1].ToLowerInvariant() } else { $null }
    if (-not $got) { $problems += "no sha256 digest reported for: $($a.name)" }
    elseif ($got -ne $want) { $problems += "digest differs from the local file: $($a.name)" }
}
if ($problems) { $problems | ForEach-Object { [Console]::Error.WriteLine($_) }; exit 1 }
"OK: $($actual.Count) assets, names and digests match the signed files, Baton.exe with its .sha256 and .sig is there."
