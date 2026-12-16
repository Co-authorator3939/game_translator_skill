# Build (into %TEMP%) and run the offline StellaSoraDetector harness: ss_detect.ps1 <png> [<png> ...]
# $env:SS_NOOCR = '1' skips OCR; $env:SS_PROFILE overrides the profile path.
param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Images)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$src = Join-Path $root 'src'
$fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$winmd = 'C:\Windows\System32\WinMetadata'
$out = Join-Path $env:TEMP 'ss_detect.exe'
$files = @('Models.cs', 'OneOcrProvider.cs', 'RapidOcrProvider.cs', 'OcrEngineService.cs', 'Detectors.cs', 'Detectors.WutheringWaves.cs', 'Detectors.WutheringWavesMain.cs', 'Detectors.HonkaiStarRail.cs', 'Detectors.GenshinImpact.cs', 'Detectors.SilverPalace.cs', 'Detectors.StellaSora.cs') | ForEach-Object { Join-Path $src $_ }
$newest = ($files + (Join-Path $PSScriptRoot 'ss_detect.cs') | ForEach-Object { (Get-Item $_).LastWriteTime } | Measure-Object -Maximum).Maximum
if (-not (Test-Path $out) -or (Get-Item $out).LastWriteTime -lt $newest) {
  $refs = @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Web.Extensions.dll', 'System.Runtime.dll',
    (Join-Path $fw 'System.Runtime.WindowsRuntime.dll'), (Join-Path $winmd 'Windows.Foundation.winmd'),
    (Join-Path $winmd 'Windows.Globalization.winmd'), (Join-Path $winmd 'Windows.Graphics.winmd'),
    (Join-Path $winmd 'Windows.Media.winmd'), (Join-Path $winmd 'Windows.Storage.winmd'))
  & (Join-Path $fw 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /optimize+ "/out:$out" ($refs | ForEach-Object { "/r:$_" }) $files (Join-Path $PSScriptRoot 'ss_detect.cs') | Out-Host
  if ($LASTEXITCODE -ne 0) { throw 'harness build failed' }
}
[Console]::OutputEncoding = [Text.Encoding]::UTF8
& $out @Images
