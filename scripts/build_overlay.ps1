# Build with Windows' existing .NET Framework compiler. No downloads.
param([switch]$Check)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$refs = @('/r:System.dll','/r:System.Windows.Forms.dll','/r:System.Drawing.dll','/r:System.Web.Extensions.dll',
  "/r:$fw\WPF\UIAutomationClient.dll","/r:$fw\WPF\UIAutomationTypes.dll","/r:$fw\WPF\WindowsBase.dll")
$src = @("$root\desktop\ChatBridge.cs","$root\desktop\Overlay.cs","$root\desktop\Transfer.cs",
  "$root\desktop\Extraction.cs","$root\desktop\Snapshot.cs","$root\desktop\Theme.cs","$root\desktop\Cdp.cs",
  "$root\desktop\OcrValidation.cs","$root\desktop\OcrPreprocessor.cs","$root\desktop\ScreenCapture.cs",
  "$root\desktop\OcrEngine.cs","$root\desktop\TesseractAdapter.cs","$root\desktop\ReplyRegion.cs","$root\desktop\OcrBench.cs",
  "$root\desktop\PromptProtocol.cs","$root\desktop\HoverWidget.cs","$root\desktop\HistoryStore.cs","$root\desktop\ConsoleForm.cs")
$winRtRefs = @("/r:$fw\System.Runtime.dll","/r:$fw\System.Runtime.WindowsRuntime.dll",
  "/r:$fw\System.Runtime.InteropServices.WindowsRuntime.dll","/r:$fw\System.Threading.Tasks.dll",
  "/r:$fw\System.IO.dll","/r:C:\Program Files (x86)\Windows Kits\10\UnionMetadata\10.0.26100.0\Windows.winmd")
$iconRes = "/resource:$root\extension\icon128.png,aicont.icon128.png"
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$binary = Join-Path $dist 'AI-Continuity.exe'
& "$fw\csc.exe" /nologo /codepage:65001 /target:winexe /optimize+ @refs @winRtRefs $iconRes "/out:$binary" @src
if ($LASTEXITCODE -ne 0) { throw 'Overlay build failed' }
Copy-Item "$root\desktop\extraction_rules.json" (Join-Path $dist 'extraction_rules.json') -Force
$run = Start-Process -FilePath $binary -ArgumentList '--test' -PassThru -Wait -WindowStyle Hidden
if ($run.ExitCode -ne 0) { throw 'Pair switching checks failed' }
Write-Output "Verified all ordered chat pairs. Built $binary"
$checks = Join-Path $dist 'TransferChecks.exe'
& "$fw\csc.exe" /nologo /codepage:65001 /target:exe /optimize+ @refs @winRtRefs $iconRes "/out:$checks" "$root\desktop\ChatBridge.cs" "$root\desktop\Transfer.cs" "$root\desktop\Extraction.cs" "$root\desktop\Snapshot.cs" "$root\desktop\Theme.cs" "$root\desktop\Cdp.cs" "$root\desktop\OcrValidation.cs" "$root\desktop\OcrPreprocessor.cs" "$root\desktop\ScreenCapture.cs" "$root\desktop\OcrEngine.cs" "$root\desktop\TesseractAdapter.cs" "$root\desktop\ReplyRegion.cs" "$root\desktop\PromptProtocol.cs" "$root\desktop\HoverWidget.cs" "$root\desktop\HistoryStore.cs" "$root\tests\TransferChecks.cs"
if ($LASTEXITCODE -ne 0) { throw 'Transfer check build failed' }
& $checks
if ($LASTEXITCODE -ne 0) { throw 'Transfer checks failed' }
if ($Check) {
  $diag = & $binary --check
  Write-Output $diag
}
