# Builds WebBlocker into artifacts\WebBlocker (CLI, service and tray app side by side).
# Then install with:  .\artifacts\WebBlocker\webblocker.exe install
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'artifacts\WebBlocker'

if (Test-Path $out) { Remove-Item $out -Recurse -Force }

dotnet test (Join-Path $root 'WebBlocker.slnx') --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }

foreach ($project in 'WebBlocker.Cli', 'WebBlocker.Service', 'WebBlocker.Agent') {
    dotnet publish (Join-Path $root "src\$project") -c Release -o $out --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "Publishing $project failed." }
}

Write-Host "Built into $out"
Write-Host "Install with: & '$out\webblocker.exe' install"
