param([Parameter(Mandatory)][string]$Dir)
# Writes SHA256SUMS.txt for the files of $Dir (not the sums file itself): "<lowercase hash>  <name>" (two spaces), sorted by name
# (ordinal), LF line endings, ASCII without a byte-order mark. That is the format "sha256sum -c" reads on Linux, macOS and Git Bash;
# Set-Content wrote CRLF (releases 1.4.1 and 1.4.2), and every name then ended with a carriage return.
# Used by .github/workflows/release.yml (PowerShell 7) and by the test in tests/Baton.Tests/PackagesTests.cs (Windows PowerShell 5.1).
$ErrorActionPreference = 'Stop'
$target = Join-Path (Resolve-Path -LiteralPath $Dir).Path 'SHA256SUMS.txt'
$files = @(Get-ChildItem -LiteralPath $Dir -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' })
$names = [string[]]@($files | ForEach-Object { $_.Name })
[Array]::Sort($names, [StringComparer]::Ordinal)
$text = ''
foreach ($name in $names) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $Dir $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    $text += "$hash  $name`n"
}
[IO.File]::WriteAllText($target, $text, (New-Object Text.ASCIIEncoding))
