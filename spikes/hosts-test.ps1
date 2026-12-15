# Feasibility test: does blocking via the Windows hosts file work in every browser
# (normal + private windows, with/without secure DNS)? Must run as Administrator.
#
#   Block:   powershell -NoProfile -ExecutionPolicy Bypass -File spikes\hosts-test.ps1
#   Unblock: powershell -NoProfile -ExecutionPolicy Bypass -File spikes\hosts-test.ps1 -Remove
param(
  [switch]$Remove,
  [string[]]$Domains = @('example.com', 'www.example.com')
)

$ErrorActionPreference = 'Stop'
$hosts = "$env:SystemRoot\System32\drivers\etc\hosts"
$begin = '# >>> WebBlocker test >>>'
$end   = '# <<< WebBlocker test <<<'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
  [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { Write-Error 'Run this from an Administrator PowerShell.'; exit 1 }

# One-time backup of the original hosts file.
$backup = "$hosts.webblocker.bak"
if (-not (Test-Path $backup)) { Copy-Item $hosts $backup; "Backed up hosts to $backup" }

# Strip any previous test block.
$text = [IO.File]::ReadAllText($hosts)
$text = [regex]::Replace($text, "(?s)\r?\n?$([regex]::Escape($begin)).*?$([regex]::Escape($end))\r?\n?", "`r`n")
$text = $text.TrimEnd() + "`r`n"

if (-not $Remove) {
  $lines = foreach ($d in $Domains) { "0.0.0.0 $d"; ":: $d" }
  $text += "$begin`r`n" + ($lines -join "`r`n") + "`r`n$end`r`n"
}

[IO.File]::WriteAllText($hosts, $text, [Text.Encoding]::ASCII)
ipconfig /flushdns | Out-Null

if ($Remove) { "Removed test block. Flushed DNS." } else { "Blocked: $($Domains -join ', '). Flushed DNS." }
"System resolver now says:"
foreach ($d in $Domains) {
  try { $r = Resolve-DnsName $d -Type A -ErrorAction Stop | Where-Object IPAddress | Select-Object -First 1; "  $d -> $($r.IPAddress)" }
  catch { "  $d -> (no answer)" }
}
