#Requires -Version 5.1
<#
.SYNOPSIS
  Build a versioned .zip of the AI-Continuity Relay extension.

.DESCRIPTION
  Reads extension/manifest.json for the version, zips the CONTENTS of
  extension/ (zip root = manifest.json, not an extension/ folder), and
  writes dist/ai-continuity-extension-v<VERSION>.zip.

  Deterministic: entries are name-sorted and all carry a fixed
  timestamp (1980-01-01), so rebuilding unchanged sources produces
  identical bytes. Existing zips for the same version are overwritten;
  other versions are left alone.

  Excludes: dotfiles/dirs, *.map, *.swp, Thumbs.db, .DS_Store,
  node_modules/, .git/, __pycache__/. Never excludes .js/.html/.css/.md,
  manifest.json, selectors.json, or icon files.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$repoRoot  = Split-Path -Parent $PSScriptRoot
$extDir    = Join-Path $repoRoot 'extension'
$distDir   = Join-Path $repoRoot 'dist'
$manifest  = Join-Path $extDir 'manifest.json'

if (-not (Test-Path $manifest)) { throw "manifest not found: $manifest" }
$m = Get-Content $manifest -Raw | ConvertFrom-Json
$version = $m.version
if (-not ($version -is [string]) -or [string]::IsNullOrWhiteSpace($version)) {
  throw "manifest.json has no usable string 'version' field"
}

# ---- collect files (contents of extension/, recursive) ----
$excludeDirNames = @('node_modules', '.git', '__pycache__')
$excludeFilePatterns = @('*.map', '*.swp', 'Thumbs.db', '.DS_Store')

$files = Get-ChildItem -Path $extDir -Recurse -File | Where-Object {
  $rel = $_.FullName.Substring($extDir.Length).TrimStart('\', '/')
  $parts = $rel -split '[\\/]'
  $name = $_.Name
  if ($name.StartsWith('.')) { return $false }                 # dotfiles
  foreach ($d in $excludeDirNames) {
    if ($parts -contains $d) { return $false }
  }
  foreach ($pat in $excludeFilePatterns) {
    if ($name -like $pat) { return $false }
  }
  return $true
} | Sort-Object { $_.FullName.Substring($extDir.Length).TrimStart('\', '/') }

if (-not $files) { throw "no files found under $extDir" }

# ---- deterministic zip ----
if (-not (Test-Path $distDir)) { New-Item -ItemType Directory -Path $distDir -Force | Out-Null }
$zipName = "ai-continuity-extension-v$version.zip"
$zipPath = Join-Path $distDir $zipName

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

$fixedTime = [DateTime]::new(1980, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
$fs = [System.IO.File]::Open($zipPath, [System.IO.FileMode]::CreateNew)
try {
  $zip = New-Object System.IO.Compression.ZipArchive(
    $fs, [System.IO.Compression.ZipArchiveMode]::Create)
  try {
    foreach ($f in $files) {
      $rel = $f.FullName.Substring($extDir.Length).TrimStart('\', '/')
      $entryName = ($rel -replace '\\', '/')   # zip spec wants forward slashes
      $entry = $zip.CreateEntry($entryName,
        [System.IO.Compression.CompressionLevel]::Optimal)
      $entry.LastWriteTime = $fixedTime
      $in = [System.IO.File]::OpenRead($f.FullName)
      try {
        $out = $entry.Open()
        try { $in.CopyTo($out) } finally { $out.Dispose() }
      } finally { $in.Dispose() }
    }
  } finally { $zip.Dispose() }
} finally { $fs.Dispose() }

Write-Output "zip:    $zipPath"
Write-Output "files:  $($files.Count)"
Write-Output "version: $version"
