# Offline check of the Wuthering Waves detector on saved 2560x1440 screenshots.
#   powershell -File tools\ww_test.ps1 <png...> [-Dump <dir>]
# Compiles src\Detectors.WutheringWaves.cs (+ deps) with tools\ww_harness.cs into %TEMP%\ww_harness.exe,
# then prints gate result, speaker/dialogue OCR and every detected choice per image.
[CmdletBinding(PositionalBinding = $false)]
param(
  [Parameter(Mandatory = $true, ValueFromRemainingArguments = $true)][string[]]$Images,
  [string]$Dump = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$src = Join-Path $root 'src'
$fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$winmd = 'C:\Windows\System32\WinMetadata'
$exe = Join-Path $env:TEMP 'ww_harness.exe'
$sources = @('Models.cs', 'OneOcrProvider.cs', 'RapidOcrProvider.cs', 'OcrEngineService.cs', 'Detectors.cs', 'Detectors.WutheringWaves.cs', 'Detectors.WutheringWavesMain.cs', 'Detectors.HonkaiStarRail.cs', 'Detectors.GenshinImpact.cs', 'Detectors.SilverPalace.cs', 'Detectors.StellaSora.cs') | ForEach-Object { Join-Path $src $_ }
$sources += (Join-Path $PSScriptRoot 'ww_harness.cs')
$refs = @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Runtime.dll', 'System.Web.Extensions.dll',
  (Join-Path $fw 'System.Runtime.WindowsRuntime.dll'),
  (Join-Path $winmd 'Windows.Foundation.winmd'), (Join-Path $winmd 'Windows.Globalization.winmd'),
  (Join-Path $winmd 'Windows.Graphics.winmd'), (Join-Path $winmd 'Windows.Media.winmd'), (Join-Path $winmd 'Windows.Storage.winmd'))
& (Join-Path $fw 'csc.exe') /nologo /codepage:65001 /target:exe /optimize+ /platform:x64 "/out:$exe" ($refs | ForEach-Object { "/r:$_" }) $sources
if ($LASTEXITCODE -ne 0) { throw "harness build failed" }
$profile = Join-Path $root 'games\wuthering_waves_nameless_dream\profile.json'
$a = @($profile)
if ($Dump) { $a += @('-dump', (New-Item -ItemType Directory -Force $Dump).FullName) }
$a += $Images
& $exe @a
