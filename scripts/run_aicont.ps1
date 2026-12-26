<#
.SYNOPSIS
  Safe zero-cost launcher for AI-Continuity (aicont).
  Ensures local Ollama is running and wires existing OpenCode NVIDIA NIM /
  OpenRouter Free API keys into the child process environment in memory only.
  Never prints, logs, copies, or commits credentials.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\run_aicont.ps1 -Check
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\run_aicont.ps1 providers --route public
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\run_aicont.ps1 -IncludeAntigravity providers --route public
#>
[CmdletBinding()]
param(
    [switch]$Check,
    [switch]$NoStartOllama,
    [switch]$IncludeAntigravity,
    [switch]$IncludeCodexLocal,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$CliArgs
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

function Test-OllamaUp {
    try {
        $null = Invoke-RestMethod -Uri 'http://127.0.0.1:11434/api/tags' -TimeoutSec 2 -ErrorAction Stop
        return $true
    } catch { return $false }
}

$ollamaUp = Test-OllamaUp
if (-not $ollamaUp -and -not $NoStartOllama) {
    $cmd = Get-Command ollama -ErrorAction SilentlyContinue
    if ($cmd) {
        $null = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
            CommandLine = "`"$($cmd.Source)`" serve"
        }
        for ($i = 0; $i -lt 20; $i++) {
            Start-Sleep -Milliseconds 350
            if (Test-OllamaUp) { $ollamaUp = $true; break }
        }
    }
}

$modelCount = 0
if ($ollamaUp) {
    try {
        $tags = Invoke-RestMethod -Uri 'http://127.0.0.1:11434/api/tags' -TimeoutSec 3
        $modelCount = @($tags.models).Count
    } catch {}
}

$envNames = @(
    'AICONT_ENABLE_OLLAMA',
    'AICONT_NIM_PROTOTYPE',
    'NVIDIA_API_KEY',
    'OPENROUTER_API_KEY',
    'AICONT_AGY_INCLUDED',
    'AICONT_CODEX_LOCAL'
)
$saved = @{}
foreach ($n in $envNames) { $saved[$n] = [Environment]::GetEnvironmentVariable($n, 'Process') }

try {
    $env:AICONT_ENABLE_OLLAMA = '1'

    $authPath = Join-Path $env:USERPROFILE '.local\share\opencode\auth.json'
    if (Test-Path $authPath) {
        $auth = Get-Content $authPath -Raw | ConvertFrom-Json
        if ($null -ne $auth.nvidia -and $auth.nvidia.type -eq 'api' -and -not [string]::IsNullOrEmpty($auth.nvidia.key)) {
            $nv = [string]$auth.nvidia.key
            if ($nv.StartsWith('nvapi-')) {
                $env:NVIDIA_API_KEY = $nv
                $env:AICONT_NIM_PROTOTYPE = '1'
            }
        }
        if ($null -ne $auth.openrouter -and $auth.openrouter.type -eq 'api' -and -not [string]::IsNullOrEmpty($auth.openrouter.key)) {
            $or = [string]$auth.openrouter.key
            if ($or.StartsWith('sk-')) {
                $env:OPENROUTER_API_KEY = $or
            }
        }
    }

    if ($IncludeAntigravity) { $env:AICONT_AGY_INCLUDED = '1' }
    if ($IncludeCodexLocal)  { $env:AICONT_CODEX_LOCAL = '1' }

    # Safe boolean-only status summary (never echoes secret values or prefixes).
    $nvSet  = if ($env:NVIDIA_API_KEY) { 'SET' } else { 'MISSING' }
    $orSet  = if ($env:OPENROUTER_API_KEY) { 'SET' } else { 'MISSING' }
    $agySet = if ($env:AICONT_AGY_INCLUDED -eq '1') { 'ON' } else { 'OFF' }
    $cdxSet = if ($env:AICONT_CODEX_LOCAL -eq '1') { 'ON' } else { 'OFF' }
    Write-Host ("aicont env | Ollama={0} ({1} models) | NVIDIA={2} | OpenRouter={3} | Agy={4} | CodexLocal={5}" -f `
        $(if ($ollamaUp) { 'UP' } else { 'DOWN' }), $modelCount, $nvSet, $orSet, $agySet, $cdxSet)

    Push-Location $root
    try {
        if ($Check -or -not $CliArgs -or $CliArgs.Count -eq 0) {
            Write-Host '--- local ---'
            python -B -m aicont.cli providers --route local
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            Write-Host '--- public ---'
            python -B -m aicont.cli providers --route public
            exit $LASTEXITCODE
        }
        python -B -m aicont.cli @CliArgs
        exit $LASTEXITCODE
    } finally {
        Pop-Location
    }
} finally {
    foreach ($n in $envNames) {
        [Environment]::SetEnvironmentVariable($n, $saved[$n], 'Process')
    }
}
