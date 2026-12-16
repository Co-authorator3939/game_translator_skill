<#
.SYNOPSIS
  Standalone portable installer for Game Story Translator (Antigravity / Gemini + Claude Code).
  Compiles native binaries with Windows built-in csc.exe, registers skills, subagents,
  Antigravity MCP bridge (GtMcpBridge.exe), and Claude Code `gt` shim. Zero external dependencies.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 -Rebuild
#>
param(
  [switch]$Rebuild
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$utf8NoBom = New-Object Text.UTF8Encoding($false)

$root   = $PSScriptRoot
$exe    = Join-Path $root 'bin\GameTranslator.exe'
$mcpExe = Join-Path $root 'bin\GtMcpBridge.exe'

Write-Host '=== Game Story Translator Installer ===' -ForegroundColor Cyan
Write-Host "Install directory: $root"

# 1. Check installed Windows OCR languages
try {
  Add-Type -AssemblyName System.Runtime.WindowsRuntime
  $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
  $langs = @([Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages | ForEach-Object { $_.LanguageTag })
  Write-Host ('Installed Windows OCR languages: ' + ($langs -join ', '))
  if ($langs -notcontains 'ja') {
    Write-Warning "Japanese OCR ('ja') is not installed! Install it via: Windows Settings -> Time & Language -> Language & region -> Add Japanese (ensure 'Optical Character Recognition' is checked)."
  }
} catch {
  Write-Warning "Could not query Windows OCR languages: $($_.Exception.Message)"
}

# 2. Build GameTranslator.exe & GtMcpBridge.exe if missing or -Rebuild specified
if ($Rebuild -or -not (Test-Path $exe) -or -not (Test-Path $mcpExe)) {
  Write-Host 'Compiling GameTranslator.exe and GtMcpBridge.exe...' -ForegroundColor Yellow
  & (Join-Path $root 'build.ps1')
}

# 3. Register thin pointer SKILL.md for BOTH Antigravity (Gemini) and Claude Code
$skillMd = Join-Path $root 'SKILL.md'
$ctlPs1  = Join-Path $root 'gt_ctl.ps1'
$batPath = Join-Path $root 'start_translator.bat'

$geminiDir = Join-Path $env:USERPROFILE '.gemini\config\skills\game-translator'
$claudeDir = Join-Path $env:USERPROFILE '.claude\skills\game-translator'
New-Item -ItemType Directory -Force $geminiDir, $claudeDir | Out-Null

$geminiContent = @"
---
name: game-translator
description: Real-time game story translator and language study companion for Windows. Displays live translations & resumable archives on the secondary monitor or overlaid directly above dialogue/choices, auto-detects game dialogue and choices, delegates translation to the lowest-tier subagent (flash_lite via MCP), supports Win+Shift+Q Snip & Ask, and shares live story context for follow-up grammar/vocabulary questions.
---

# Game Story Translator (Windows)

This is a global pointer to the single source of truth for the local Windows `game-translator` skill.

Before starting, controlling, or answering follow-up questions about live game translation:
1. **Read the full, up-to-date skill documentation** at ``$skillMd`` (treating ``<skill_dir>`` as ``$root``).
2. **Check game-specific specialization notes** in ``$root\games\<game>\CLAUDE.md`` and ``glossary.json``.
3. **Start the Companion UI** (no ``computer-use`` required): if ``gt_ctl.ps1 status`` shows ``running: false``, ask the user to double-click ``$batPath`` (right-click **Run as Administrator** for elevated games) — or launch via sibling ``computer_use_skill\run_in_session1.ps1`` if installed.
4. **Run all ongoing IPC commands via** ``$ctlPs1`` and delegate continuous translation to the ``gt-translator`` (``flash_lite``) subagent using the ``game-translator`` MCP tool (``gt_next``).
"@

$claudeContent = @"
---
name: game-translator
description: Real-time game story translator and language study companion for Windows. Displays live translations & resumable archives on the secondary monitor or overlaid directly above dialogue/choices, auto-detects game dialogue and choices, delegates translation to the lowest-tier subagent (haiku), supports Win+Shift+Q Snip & Ask, and shares live story context for follow-up grammar/vocabulary questions.
---

# Game Story Translator (Windows)

This is a global pointer to the single source of truth for the local Windows `game-translator` skill.

Before starting, controlling, or answering follow-up questions about live game translation:
1. **Read the full, up-to-date skill documentation** at ``$skillMd`` (treating ``<skill_dir>`` as ``$root``).
2. **Check game-specific specialization notes** in ``$root\games\<game>\CLAUDE.md`` and ``glossary.json``.
3. **Start the Companion UI** (no ``computer-use`` required): if ``gt_ctl.ps1 status`` shows ``running: false``, ask the user to double-click ``$batPath`` (right-click **Run as Administrator** for elevated games) — or launch via sibling ``computer_use_skill\run_in_session1.ps1`` if installed.
4. **Run all ongoing IPC commands via** ``$ctlPs1`` and delegate continuous translation to the ``gt-translator`` (``haiku``) background subagent.
"@

[IO.File]::WriteAllText((Join-Path $geminiDir 'SKILL.md'), $geminiContent, $utf8NoBom)
[IO.File]::WriteAllText((Join-Path $claudeDir 'SKILL.md'), $claudeContent, $utf8NoBom)
Write-Host "Registered Antigravity skill : $geminiDir\SKILL.md" -ForegroundColor Green
Write-Host "Registered Claude Code skill : $claudeDir\SKILL.md" -ForegroundColor Green

# 4. Register Antigravity Stdio MCP server (`game-translator` -> bin\GtMcpBridge.exe)
$agyCmd = Get-Command agy -ErrorAction SilentlyContinue
$mcpRegistered = $false
if ($agyCmd) {
  try {
    & agy mcp add game-translator $mcpExe | Out-Null
    if ($LASTEXITCODE -eq 0) {
      Write-Host "Registered Antigravity MCP   : game-translator -> $mcpExe" -ForegroundColor Green
      $mcpRegistered = $true
    }
  } catch {}
}
if (-not $mcpRegistered) {
  $mcpCfgDir  = Join-Path $env:USERPROFILE '.gemini\config'
  $mcpCfgPath = Join-Path $mcpCfgDir 'mcp_config.json'
  New-Item -ItemType Directory -Force $mcpCfgDir | Out-Null
  $cfg = @{}
  if (Test-Path $mcpCfgPath) {
    $raw = [IO.File]::ReadAllText($mcpCfgPath, $utf8NoBom).Trim()
    if ($raw) {
      try {
        Add-Type -AssemblyName System.Web.Extensions
        $ser = New-Object System.Web.Script.Serialization.JavaScriptSerializer
        $cfg = $ser.DeserializeObject($raw)
      } catch { $cfg = @{} }
    }
  }
  if (-not ($cfg -is [System.Collections.IDictionary])) { $cfg = @{} }
  if (-not $cfg.ContainsKey('mcpServers') -or -not ($cfg['mcpServers'] -is [System.Collections.IDictionary])) {
    $cfg['mcpServers'] = @{}
  }
  $cfg['mcpServers']['game-translator'] = @{
    command  = $mcpExe
    disabled = $false
  }
  $jsonOut = $cfg | ConvertTo-Json -Depth 6
  [IO.File]::WriteAllText($mcpCfgPath, $jsonOut, $utf8NoBom)
  Write-Host "Updated Antigravity MCP file : $mcpCfgPath" -ForegroundColor Green
}

# 5. Install gt-translator custom subagent definitions for BOTH Antigravity and Claude Code
$geminiAgentsDir = Join-Path $env:USERPROFILE '.gemini\config\agents'
$claudeAgentsDir = Join-Path $env:USERPROFILE '.claude\agents'
New-Item -ItemType Directory -Force $geminiAgentsDir, $claudeAgentsDir | Out-Null

$agyPromptFile = Join-Path $root 'prompts\antigravity_translator.md'
if (Test-Path $agyPromptFile) {
  $agyBody = ([IO.File]::ReadAllText($agyPromptFile, $utf8NoBom)) -replace 'D:\\Agent\\game_translator_skill', $root
  $agyAgentMd = @"
---
name: gt-translator
description: Live game-story translator loop for the game-translator skill ($root). Uses the game-translator MCP tool (gt_next) in a loop, translating Japanese dialogue/choices into Traditional Chinese (Taiwan) with zero shell/PowerShell overhead. Only spawn when the main agent starts live translation.
subagent: true
mainAgent: false
model: flash_lite
tools:
  - read_file
---

$agyBody
"@
  [IO.File]::WriteAllText((Join-Path $geminiAgentsDir 'gt-translator.md'), $agyAgentMd, $utf8NoBom)
  Write-Host "Installed Antigravity agent  : $geminiAgentsDir\gt-translator.md" -ForegroundColor Green
}

$agyNoterFile = Join-Path $root 'prompts\antigravity_noter.md'
if (Test-Path $agyNoterFile) {
  $agyNoterBody = ([IO.File]::ReadAllText($agyNoterFile, $utf8NoBom)) -replace 'D:\\Agent\\game_translator_skill', $root
  $agyNoterMd = @"
---
name: gt-noter
description: Inline notebook auto-completion engine for the game-translator skill ($root). Uses the game-translator MCP tool (gt_note_next) in a loop to provide VS Code-style inline ghost text completions tailored to the user's notebook format.
subagent: true
mainAgent: false
model: flash_lite
tools: []
---

$agyNoterBody
"@
  [IO.File]::WriteAllText((Join-Path $geminiAgentsDir 'gt-noter.md'), $agyNoterMd, $utf8NoBom)
  Write-Host "Installed Antigravity agent  : $geminiAgentsDir\gt-noter.md" -ForegroundColor Green
}

$claudePromptFile = Join-Path $root 'prompts\claude_translator.md'
if (Test-Path $claudePromptFile) {
  $claudeBody = [IO.File]::ReadAllText($claudePromptFile, $utf8NoBom)
  $claudeAgentMd = @"
---
name: gt-translator
description: Live game-story translator loop for the game-translator skill ($root). Runs ``gt`` in a loop, translating Japanese dialogue/choices into Traditional Chinese (Taiwan). Only spawn when the main agent starts live translation.
tools: Bash, Read
model: haiku
---

$claudeBody
"@
  [IO.File]::WriteAllText((Join-Path $claudeAgentsDir 'gt-translator.md'), $claudeAgentMd, $utf8NoBom)
  Write-Host "Installed Claude Code agent  : $claudeAgentsDir\gt-translator.md" -ForegroundColor Green
}

# 6. Install portable `gt` bash shim for Claude Code (~/.local/bin/gt)
$gtSrc = Join-Path $root 'gt'
if (Test-Path $gtSrc) {
  $localBin = Join-Path $env:USERPROFILE '.local\bin'
  New-Item -ItemType Directory -Force $localBin | Out-Null
  $rootSlash = $root -replace '\\', '/'
  $gtText = ([IO.File]::ReadAllText($gtSrc, $utf8NoBom)) -replace '\$\{GT_DIR:-\$SCRIPT_DIR\}', "`${GT_DIR:-$rootSlash}"
  $gtText = $gtText -replace "`r`n", "`n"
  $gtDst = Join-Path $localBin 'gt'
  [IO.File]::WriteAllText($gtDst, $gtText, $utf8NoBom)
  Write-Host "Installed Claude `gt` shim    : $gtDst" -ForegroundColor Green
}

Write-Host ''
Write-Host 'Installation complete!' -ForegroundColor Cyan
Write-Host 'Next steps:'
Write-Host '  1. Restart Antigravity CLI (`agy`) or Claude Code so the new MCP server & `gt-translator` agent load.'
Write-Host "  2. Launch the Companion UI via `start_translator.bat` (right-click 'Run as Administrator' for elevated games like Wuthering Waves)."
Write-Host '  3. Tell your agent: "開始遊戲翻譯（<遊戲名稱>）" — or switch to a local Ollama/Strata model directly in the UI dropdown!'
