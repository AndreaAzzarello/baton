# Which build of Baton a release program is, by its name and by what the file says about itself. Dot-sourced by sign-release.ps1,
# verify-release.ps1, build-packages.ps1 and release-assets.ps1 (ASCII only, so Windows PowerShell 5.1 reads it right).
#
# The release signature covers the file NAME, and the app takes a build's update only under that build's own name, so a lite program
# must never be signed (or published) as Baton.exe: the old versions in the field would install it in place of the full one.
#   Baton.exe (or the old DownloadManager.exe)  the full build, which carries its own .NET
#   Baton-lite-net<N>.exe                       the lite build, which needs the .NET <N> Desktop Runtime
# The lite build says so in its file description ("Baton lite", written by the build: -p:BatonFlavor=lite).
$script:LiteDescription = 'Baton lite'
$script:LiteNamePattern = '^Baton-lite-net[1-9][0-9]?\.exe$'

# 'full', 'lite', or $null for any other name (the installer, batonctl.exe, a package). Names are compared exactly, case included.
function Get-VariantOfName([string]$Name) {
    if ($Name -ceq 'Baton.exe' -or $Name -ceq 'DownloadManager.exe') { return 'full' }
    if ($Name -cmatch $script:LiteNamePattern) { return 'lite' }
    return $null
}

function Get-VariantOfDescription([string]$Description) {
    if ($Description -ceq $script:LiteDescription) { 'lite' } else { 'full' }
}

# Throws unless a program and the name it is signed or published under agree about the build. The installer and batonctl.exe have no
# build of their own: any name is fine for them, but a file that says "lite" is only ever called Baton-lite-net<N>.exe.
function Assert-VariantMatches([string]$Description, [string]$Name) {
    $byName = Get-VariantOfName $Name
    $byFile = Get-VariantOfDescription $Description
    if ($byName -eq 'full' -and $byFile -eq 'lite') { throw "$Name is the full build's name, but the file is the lite build: sign and publish it as Baton-lite-net<N>.exe." }
    if ($byName -eq 'lite' -and $byFile -eq 'full') { throw "$Name is the lite build's name, but the file is not the lite build." }
    if ($null -eq $byName -and $byFile -eq 'lite') { throw "$Name looks like the lite build (its description says so) under a name that is not Baton-lite-net<N>.exe." }
}

function Get-FileDescription([string]$Path) { [Diagnostics.FileVersionInfo]::GetVersionInfo($Path).FileDescription }
