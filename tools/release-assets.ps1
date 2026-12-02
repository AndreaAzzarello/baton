<#
.SYNOPSIS
The order in which the files of a release are uploaded, and a check of the assets a release really has.

.EXAMPLE
powershell -File tools\release-assets.ps1 -Dir out\release                        # the files, in the order to upload them
powershell -File tools\release-assets.ps1 -Dir out\release -Check assets.json     # assets.json: the "assets" of the GitHub release

.DESCRIPTION
Versions 1.1 and older take the FIRST ".exe" asset of a release (those up to 1.4.2 do too when Baton.exe is missing), and the lite
build, the installer and batonctl.exe are all ".exe" files signed under their own names: so Baton.exe, with its .sha256 and .sig, goes
up first, alone, and nothing is ever re-uploaded over an ".exe" (a re-upload moves the asset to the end of the list: start again).
-Check reads a release's JSON (an object with "assets", or the list itself) and fails unless the first ".exe" is Baton.exe, every
file of -Dir is there and nothing else is. Read the release by id for a draft (GitHub's "releases/tags/<tag>" does not return drafts,
"releases/<id>" does) and again after publishing from "releases/latest", the address the app reads.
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
$firstExe = $actual | Where-Object { $_ -match '\.exe$' } | Select-Object -First 1
if ($firstExe -cne 'Baton.exe') { $problems += "the first .exe asset is '$firstExe', not Baton.exe (versions 1.1 and older would install it)" }
foreach ($n in $names) { if ($actual -cnotcontains $n) { $problems += "missing: $n" } }
foreach ($n in $actual) { if ($names -cnotcontains $n) { $problems += "unexpected: $n" } }
if ($problems) { $problems | ForEach-Object { [Console]::Error.WriteLine($_) }; exit 1 }
"OK: $($actual.Count) assets, the first .exe is Baton.exe."
