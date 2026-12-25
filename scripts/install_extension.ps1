#Requires -Version 5.1
<#
.SYNOPSIS
  Extract the latest built extension zip to a fixed local path and
  print the Chrome "Load unpacked" instructions.

.DESCRIPTION
  Finds the newest dist/ai-continuity-extension-*.zip, wipes
  %LOCALAPPDATA%\AI-Continuity\extension\, extracts the zip there
  (zip root = extension contents, so manifest.json lands directly in
  the target folder), and prints the folder path plus the three-click
  workflow. Does NOT launch Chrome or attempt any CLI install -
  Chrome blocks that in a normal profile. Idempotent: safe to re-run.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$distDir  = Join-Path $repoRoot 'dist'
$dest     = Join-Path $env:LOCALAPPDATA 'AI-Continuity\extension'

$zip = Get-ChildItem -Path $distDir -Filter 'ai-continuity-extension-*.zip' -File |
  Sort-Object { [version]($_.BaseName -replace '.*-v', '') } -Descending |
  Select-Object -First 1

if (-not $zip) {
  throw "no dist/ai-continuity-extension-*.zip found - run scripts\build_extension.ps1 first"
}

if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
New-Item -ItemType Directory -Path $dest -Force | Out-Null
Expand-Archive -Path $zip.FullName -DestinationPath $dest -Force

if (-not (Test-Path (Join-Path $dest 'manifest.json'))) {
  throw "extraction produced no manifest.json at $dest - zip layout unexpected"
}

Write-Output "extracted: $($zip.Name)"
Write-Output "to:        $dest"
Write-Output ""
Write-Output "Next steps (manual - Chrome has no CLI install for unpacked extensions):"
Write-Output "  1. Open  chrome://extensions"
Write-Output "  2. Enable  Developer mode  (top-right toggle)"
Write-Output "  3. Click  Load unpacked  and select:"
Write-Output "     $dest"
