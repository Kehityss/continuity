#Requires -Version 5.1
<#
.SYNOPSIS
  Deploy dist/AI-Continuity.exe and dist/extraction_rules.json to
  %LOCALAPPDATA%\AI-Continuity\ safely and verify SHA256 hashes.
#>
[CmdletBinding()]
param(
  [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$distDir  = Join-Path $repoRoot 'dist'
$destDir  = Join-Path $env:LOCALAPPDATA 'AI-Continuity'

$srcExe   = Join-Path $distDir 'AI-Continuity.exe'
$srcRules = Join-Path $distDir 'extraction_rules.json'
if (-not (Test-Path $srcExe)) {
  throw "dist/AI-Continuity.exe not found - run scripts\build_overlay.ps1 first"
}
if (-not (Test-Path $srcRules)) {
  throw "dist/extraction_rules.json not found - run scripts\build_overlay.ps1 first"
}

$check = Start-Process -FilePath $srcExe -ArgumentList '--test' -PassThru -Wait -WindowStyle Hidden
if ($check.ExitCode -ne 0) {
  throw "dist/AI-Continuity.exe --test failed (exit $($check.ExitCode)); aborting deploy"
}

New-Item -ItemType Directory -Path $destDir -Force | Out-Null
$dstExe   = Join-Path $destDir 'AI-Continuity.exe'
$dstRules = Join-Path $destDir 'extraction_rules.json'

# Stop any running instance from the install directory before overwriting.
Get-Process -Name 'AI-Continuity' -ErrorAction SilentlyContinue | ForEach-Object {
  $proc = $_
  $procPath = $null
  try { $procPath = $proc.MainModule.FileName } catch {}
  if (-not $procPath -or [string]::Equals($procPath, $dstExe, [StringComparison]::OrdinalIgnoreCase)) {
    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
  }
}
Start-Sleep -Milliseconds 300

if (Test-Path $dstExe) {
  $hSrc = (Get-FileHash $srcExe -Algorithm SHA256).Hash
  $hDst = (Get-FileHash $dstExe -Algorithm SHA256).Hash
  if ($hSrc -ne $hDst) {
    Copy-Item $dstExe (Join-Path $destDir 'AI-Continuity-before-deploy.exe') -Force
  }
}

Copy-Item $srcExe $dstExe -Force
Copy-Item $srcRules $dstRules -Force

$exeSrcHash   = (Get-FileHash $srcExe -Algorithm SHA256).Hash
$exeDstHash   = (Get-FileHash $dstExe -Algorithm SHA256).Hash
$rulesSrcHash = (Get-FileHash $srcRules -Algorithm SHA256).Hash
$rulesDstHash = (Get-FileHash $dstRules -Algorithm SHA256).Hash

if ($exeSrcHash -ne $exeDstHash -or $rulesSrcHash -ne $rulesDstHash) {
  throw 'SHA256 verification failed after copying desktop overlay files'
}

Write-Output "deployed:  $dstExe ($exeDstHash)"
Write-Output "rules:     $dstRules ($rulesDstHash)"

if (-not $NoLaunch) {
  Start-Process -FilePath $dstExe
  Start-Sleep -Milliseconds 400
  $running = Get-Process -Name 'AI-Continuity' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($running) {
    Write-Output "running:   PID $($running.Id)"
  }
}
