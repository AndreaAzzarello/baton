# PreToolUse (Bash, PowerShell): blocks commands that would change the real registration of the app or delete files
# on the Desktop. It only blocks, with a reason; it never changes or deletes anything itself.
# Allowed: reading the registry, tests, sandboxed runs (BATON_DATA), anything inside the project folder.
# Fail-closed: an input it cannot read or any error of its own blocks the command (exit 2), and settings.json has
# "onFailure": "block" for a timeout or a script that cannot start.
$ErrorActionPreference = "Stop"
trap {
  [Console]::Error.WriteLine("BLOCCATO dal guard del progetto: errore interno del controllo ($_). Nel dubbio il comando non viene eseguito.")
  exit 2
}
[Console]::InputEncoding = [Text.Encoding]::UTF8
[Console]::OutputEncoding = [Text.Encoding]::UTF8

function Block([string]$reason) {
  [Console]::Error.WriteLine("BLOCCATO dal guard del progetto: $reason")
  exit 2
}

try { $hookInput = [Console]::In.ReadToEnd() | ConvertFrom-Json } catch { Block "richiesta dell'hook non leggibile, quindi non controllabile." }
$command = $hookInput.tool_input.command

# Edit/Write: architectural decisions live in the owner's vault, never in docs/adr/ (docs/agents/domain.md).
$target = $hookInput.tool_input.file_path
if ($target -and ($target -replace '\\', '/') -match '(?i)/docs/adr(/|$)') {
  Block "gli ADR vanno in ClaudeVault\decisioni, non in docs/adr/ (vedi docs/agents/domain.md)."
}
if (-not $command) { exit 0 }

# A statement that only reads the registry (reg query, Get-ItemProperty) cannot change the Run key or the native hosts, so it is taken
# out before the check below: a command that reads the key and also creates a snapshot file (New-Item) is not a registration change.
# A backtick that continues a line joins the lines first (the statement goes on, a pipe on the next line still belongs to it); then the
# command is cut at ; & | && || and line ends, but only OUTSIDE quotes (a ";" inside a string is not a separator: "'HKCU:\x; reg query', <Run key>"
# must not turn the key into a separate statement that looks like a read). When the quoting is ambiguous (an unclosed quote, \" or `" or
# a here-string) nothing is dropped. A statement is dropped only when it starts with reg query / Get-ItemProperty, holds no redirection,
# variable, parenthesis, brace (script block), assignment or backtick, and no parameter other than the plain read ones (-Path,
# -LiteralPath, -Name; reg: /v /ve /s /reg:32 /reg:64; so no -OutVariable in any spelling, abbreviated or with an en or em dash), and has
# no pipe on either side (its output could feed a writer such as Set-ItemProperty). Whatever is not dropped is checked as before, so
# when in doubt the old, stricter check applies: a false positive is better than a gap.
function Split-OutsideQuotes([string]$text) {
  # Alternating statement, separator, statement...; $null when the quoting cannot be trusted.
  if ($text -match '\\["'']|\x60["'']|@["'']') { return $null }
  $parts = New-Object 'Collections.Generic.List[string]'
  $current = New-Object Text.StringBuilder
  $quote = [char]0
  $i = 0
  while ($i -lt $text.Length) {
    $c = $text[$i]
    if ($quote -ne [char]0) {
      [void]$current.Append($c); if ($c -eq $quote) { $quote = [char]0 }; $i++; continue
    }
    if ($c -eq [char]34 -or $c -eq [char]39) { $quote = $c; [void]$current.Append($c); $i++; continue }
    $two = if ($i + 1 -lt $text.Length) { $text.Substring($i, 2) } else { '' }
    $separator = $null
    if ($two -eq '&&' -or $two -eq '||' -or $two -eq "`r`n") { $separator = $two }
    elseif ($c -eq ';' -or $c -eq '|' -or $c -eq '&' -or $c -eq "`n") { $separator = [string]$c }
    if ($null -eq $separator) { [void]$current.Append($c); $i++; continue }
    $parts.Add($current.ToString()); $parts.Add($separator); [void]$current.Clear(); $i += $separator.Length
  }
  if ($quote -ne [char]0) { return $null }
  $parts.Add($current.ToString())
  return , $parts.ToArray()
}
function Has-OtherParameters([string]$statement) {
  $isReg = $statement -match '(?i)^reg(\.exe)?\s'
  foreach ($m in [regex]::Matches($statement, '(?<=^|\s)[-\u2013\u2014\u2015/]\S*')) {
    $token = $m.Value.ToLowerInvariant()
    if ($isReg) { if ($token -notin '/v', '/ve', '/s', '/reg:32', '/reg:64') { return $true } }
    elseif ($token[0] -ne '/' -and $token -notin '-path', '-literalpath', '-name') { return $true }
  }
  return $false
}
function Remove-ReadOnlyRegistryStatements([string]$text) {
  $joined = [regex]::Replace($text, '\x60[ \t]*\r?\n', ' ')
  $parts = Split-OutsideQuotes $joined
  if ($null -eq $parts) { return $text }
  $kept = New-Object 'Collections.Generic.List[string]'
  for ($i = 0; $i -lt $parts.Length; $i += 2) {
    $before = if ($i -gt 0) { $parts[$i - 1] } else { '' }
    $after = if ($i + 1 -lt $parts.Length) { $parts[$i + 1] } else { '' }
    $statement = $parts[$i].Trim()
    $readsOnly = ($statement -match '(?i)^(reg(\.exe)?\s+query|Get-ItemProperty)\b') -and
      ($statement -notmatch '[<>$(){}=@\x60]') -and (-not (Has-OtherParameters $statement)) -and
      ($before -ne '|') -and ($after -ne '|')
    if (-not $readsOnly) { $kept.Add($parts[$i]) }
  }
  return ($kept -join "`n")
}

# Commands that write to the registry (reg.exe, PowerShell cmdlets and their aliases, .NET RegistryKey calls).
$writesRegistry = '(?i)\breg(\.exe)?\s+(add|delete|import|copy|restore|load|unload)\b|\b(Set|New|Remove|Rename|Clear|Copy|Move)-ItemProperty\b|\b(New|Set|Remove)-Item\b|(^|[\s;&|(])(sp|rp|rnp|clp|cpp|mp|ni|si|ri|mi|cpi)\s|\.(SetValue|DeleteValue|DeleteSubKey|DeleteSubKeyTree|CreateSubKey)\('
# File commands that name a registry path (rm HKCU:\..., cp ... Registry::...) write there too.
$registryToken = '(\bHK(CU|LM|CR|U|CC):|\bHKEY_|Registry::)'
$writesRegistryPath = '(?i)(^|[\s;&|(])(rm|del|erase|rd|rmdir|cp|copy|mv|move)\b[^;&|\r\n]*' + $registryToken
# Moving into the registry (cd HKCU:\...) and writing with a relative path (-Path ., -Path Run) in the same command: not checkable.
$entersRegistry = '(?i)(^|[\s;&|(])(Set-Location|sl|cd|chdir|pushd|Push-Location)\b[^;&|\r\n]*' + $registryToken

$checked = Remove-ReadOnlyRegistryStatements $command
$writes = ($checked -match $writesRegistry) -or ($checked -match $writesRegistryPath)

if ($writes) {
  if ($checked -match $entersRegistry) {
    Block "spostamento nel registro (cd HKCU:\...) e scrittura nello stesso comando: con un percorso relativo non si può verificare quale chiave si tocca. Scrivi il percorso intero, o per le prove usa BATON_DATA, che tiene il registro in memoria."
  }
  if ($checked -match '(?i)CurrentVersion\\+Run(Once)?\b') {
    Block "modifica della chiave Run (avvio con Windows). La voce si gestisce solo dall'app (Impostazioni) tramite SystemRegistration; per le prove usa BATON_DATA, che tiene il registro in memoria. Leggere la chiave (reg query, Get-ItemProperty) è consentito."
  }
  if ($checked -match '(?i)NativeMessagingHosts') {
    Block "modifica di NativeMessagingHosts. L'host nativo lo registra l'app all'avvio (SystemRegistration.RegisterBrowserHost) o il link baton:register; per le prove usa BATON_DATA. La lettura è consentita."
  }
}

# Deleting on the Desktop, except inside the project folder (wherever it is: the paths of this checkout are taken out
# first, in Windows, forward-slash and Git Bash form, as a whole folder name; never when the command has ".." segments).
$deletes = '(?i)(^|[\s;&|(])(Remove-Item|ri|rm|rmdir|rd|del|erase)\b|\[(System\.)?IO\.(File|Directory)\]::Delete'
$root = Split-Path (Split-Path $PSScriptRoot)
$forms = @($root, ($root -replace '\\', '/'), ('/' + $root.Substring(0, 1).ToLower() + ($root.Substring(2) -replace '\\', '/')))
# Home-relative spellings of the same folder (~, $HOME, $env:USERPROFILE, %USERPROFILE%), when the project is under the home.
$userHome = $env:USERPROFILE
if ($userHome -and $root.StartsWith($userHome.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
  $rel = $root.Substring($userHome.TrimEnd('\').Length + 1)
  foreach ($prefix in '~', '$HOME', '${HOME}', '$env:USERPROFILE', '%USERPROFILE%') {
    $forms += "$prefix\$rel"
    $forms += "$prefix/" + ($rel -replace '\\', '/')
  }
}
$outside = $command
if ($command -notmatch '(^|[\\/])\.\.([\\/]|$)') {
  foreach ($form in $forms) {
    $outside = [regex]::Replace($outside, [regex]::Escape($form) + '(?=[\\/"''\s;|&)]|$)', '<project>', 'IgnoreCase')
  }
}
# "Desktop" only counts as a path segment (next to a separator), as the folder passed to cd, or through the .NET API:
# the word inside a message, comment or heredoc is not a path.
$desktopOutsideProject = '(?i)[\\/]Desktop(?=[\\/"''\s;|&)]|$)|(^|[\s"''=(~:])Desktop[\\/]|\b(cd|sl|pushd|Set-Location|Push-Location)\s+["'']?Desktop\b|GetFolderPath\(\s*.Desktop.\s*\)|SpecialFolder\]::Desktop'
if ($command -match $deletes -and $outside -match $desktopOutsideProject) {
  Block "cancellazione sul Desktop dell'utente. Le prove scrivono solo nella cartella di lavoro (%TEMP%\dm-trials); i file sul Desktop vanno rimossi solo dall'utente, o dopo una sua conferma esplicita."
}
exit 0
