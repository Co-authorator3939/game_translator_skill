<#
.SYNOPSIS
  Minimal, error-tolerant IPC front-end for the low-tier translator subagent.
  Called through the bash shim `gt` (same folder); not meant to be typed directly.

  gt start            reset session counter, wait for first event
  gt                  wait for next event
  gt <<'E'            submit reply for the event last shown, then wait for next
  說話者|譯文
  E

  Reply formats (fields split by | or ｜, empty fields ignored):
    dialogue / snip : 說話者|譯文[|修正原文]   (single field = 譯文 only)
    choices         : 選項1|選項2|...          (count must match)
    snip_qa         : 簡短譯文|解答
#>
param(
  [ValidateSet('start', 'next')]
  [string]$Mode = 'next',
  [string]$ReplyFile = '',
  [int]$WaitSec = 100,
  [int]$HandoffAfter = 80,
  [int]$ContextLines = 4,
  [ValidateSet('bash', 'ps', 'mcp')]
  [string]$Style = 'bash'
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$utf8NoBom = New-Object Text.UTF8Encoding($false)

$root = if ($env:GT_DIR) { [IO.Path]::GetFullPath($env:GT_DIR) } else { $PSScriptRoot }
$scriptDir = $PSScriptRoot
$quotedGtPs1 = "'" + (Join-Path $scriptDir 'gt.ps1').Replace("'", "''") + "'"
$retryCmd = if ($Style -eq 'mcp') { 'call_mcp_tool(ServerName="game-translator", ToolName="gt_next", Arguments={})' } elseif ($Style -eq 'ps') { "Set-ExecutionPolicy -Scope Process Bypass; & $quotedGtPs1" } else { 'gt' }
$ipcDir = "$root\state\ipc"
$inboxDir = "$ipcDir\inbox"
$outboxDir = "$ipcDir\outbox"
$stopFlag = "$ipcDir\stop.flag"
$lastPath = "$ipcDir\agent_last.json"
$sessionPath = "$ipcDir\agent_session.json"
$speakersPath = "$ipcDir\agent_speakers.json"

[void][IO.Directory]::CreateDirectory($inboxDir)
[void][IO.Directory]::CreateDirectory($outboxDir)

function Write-Atomic([string]$path, [string]$content) {
  $tmp = "$path.tmp.$([Guid]::NewGuid().ToString('N').Substring(0,8))"
  [IO.File]::WriteAllText($tmp, $content, $utf8NoBom)
  for ($i = 0; $i -lt 8; $i++) {
    try {
      if ([IO.File]::Exists($path)) { [IO.File]::Delete($path) }
      [IO.File]::Move($tmp, $path)
      return
    } catch { Start-Sleep -Milliseconds 20 }
  }
  [IO.File]::Copy($tmp, $path, $true)
  Remove-Quiet $tmp
}

function Remove-Quiet([string]$path) { try { [IO.File]::Delete($path) } catch {} }

function Read-Json([string]$path) {
  if (-not [IO.File]::Exists($path)) { return $null }
  try { return ([IO.File]::ReadAllText($path, $utf8NoBom) | ConvertFrom-Json) } catch { return $null }
}

function Get-Speakers {
  $map = @{}
  $obj = Read-Json $speakersPath
  if ($obj) { foreach ($p in $obj.PSObject.Properties) { $map[$p.Name] = [string]$p.Value } }
  return $map
}

function Split-Fields([string]$text) {
  return @($text -split '[|｜]' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })
}

function Unescape([string]$s) { return ($s.Trim() -replace '\\n', "`n") }

function Count-Kana([string]$s) {
  if (-not $s) { return 0 }
  return [regex]::Matches($s, '[\u3041-\u3096\u30A1-\u30FA]').Count
}

function Test-LooksLikeSentence([string]$s) {
  if (-not $s) { return $false }
  if ($s.Length -gt 24) { return $true }
  return ($s.Length -gt 10 -and $s -match '[。！？!?]')
}

function Resolve-KnownSpeaker($ev, $speakers) {
  $spkJp = ([string]$ev.speaker).Trim()
  if (-not $spkJp) { return '' }
  if ($ev.matched_terms -and $ev.matched_terms.PSObject.Properties[$spkJp]) {
    $v = [string]$ev.matched_terms.PSObject.Properties[$spkJp].Value
    if ($v) { return $v }
  }
  if ($speakers[$spkJp]) { return $speakers[$spkJp] }
  return ''
}

function Show-Event($ev, $speakers) {
  $type = [string]$ev.type
  $lines = New-Object Collections.Generic.List[string]
  $jp = ([string]$ev.jp).Trim()
  $terms = @()
  if ($ev.matched_terms) { $terms = @($ev.matched_terms.PSObject.Properties | ForEach-Object { "$($_.Name)=$($_.Value)" }) }

  switch ($type) {
    'choices' {
      $ch = @($ev.choices)
      $lines.Add("#$($ev.id) 選項（$($ch.Count) 個，依序翻譯，用 | 分隔）")
      for ($i = 0; $i -lt $ch.Count; $i++) { $lines.Add("$($i + 1). $($ch[$i])") }
      $tpl = (1..$ch.Count | ForEach-Object { "選項$_" }) -join '|'
    }
    'snip_qa' {
      $lines.Add("#$($ev.id) 框選提問（只回答這段原文，不要回答前文）")
      $lines.Add("原文：$jp")
      if ($ev.question) { $lines.Add("問題：$($ev.question)") }
      if ($ev.image_path) {
        $readTool = if ($Style -eq 'ps' -or $Style -eq 'mcp') { 'read_file' } else { 'Read' }
        $hint = if ($jp) { '（原文可疑時再看）' } else { "（原文空白：必須先用 $readTool 看這張圖）" }
        $lines.Add("截圖：$($ev.image_path)$hint")
      }
      $tpl = '簡短譯文|繁中解答（讀音、單字、文法；換行寫 \n）'
    }
    default {
      $spk = ([string]$ev.speaker).Trim()
      $label = if ($type -eq 'snip') { '框選翻譯' } else { '對白' }
      $lines.Add("#$($ev.id) $label")
      if ($spk) {
        $known = $null
        $fromGloss = $false
        if ($ev.matched_terms -and $ev.matched_terms.PSObject.Properties[$spk]) {
          $gVal = [string]$ev.matched_terms.PSObject.Properties[$spk].Value
          if ($gVal) { $known = $gVal; $fromGloss = $true }
        }
        if (-not $known) { $known = $speakers[$spk] }
        if ($known) {
          $tag = if ($fromGloss) { '術語譯名' } else { '沿用譯名' }
          $lines.Add("說話者：$spk（${tag}：$known）")
        } else { $lines.Add("說話者：$spk") }
        $spkZh = if ($known) { $known } else { '說話者譯名' }
      } else {
        $lines.Add('說話者：（無，旁白）')
        $spkZh = '旁白'
      }
      $lines.Add("原文：$jp")
      $tpl = "$spkZh|譯文"
    }
  }

  if ($terms.Count -gt 0) { $lines.Add("術語（必須照用）：$($terms -join '、')") }
  $ctx = @($ev.recent_context)
  if ($ctx.Count -gt 0 -and $type -ne 'snip_qa') {
    $lines.Add('前文（只供參考，不要翻）：')
    $ctx | Select-Object -Last $ContextLines | ForEach-Object { $lines.Add("  $_") }
  }
  if ($Style -eq 'mcp') {
    $lines.Add("翻好後呼叫 call_mcp_tool(ServerName=`"game-translator`", ToolName=`"gt_next`", Arguments={`"reply`": `"$tpl`"})")
  } elseif ($Style -eq 'ps') {
    $lines.Add('翻好後執行：')
    $lines.Add("Set-ExecutionPolicy -Scope Process Bypass; & $quotedGtPs1 @'")
    $lines.Add($tpl)
    $lines.Add("'@")
  } else {
    $lines.Add('翻好後執行：')
    $lines.Add("gt <<'E'")
    $lines.Add($tpl)
    $lines.Add('E')
  }
  if ($type -eq 'dialogue' -or $type -eq 'snip') {
    $lines.Add('（原文被 OCR 認錯或混入雜訊時，在最後加 |修正後日文）')
  }
  Write-Output ($lines -join "`n")
}

function Wait-NextEvent([int]$timeoutSec) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  while ($true) {
    if ([IO.File]::Exists($stopFlag)) { return 'STOPPED' }
    $files = @([IO.Directory]::GetFiles($inboxDir, 'event_*.json') | Sort-Object)
    if ($files.Count -gt 0) {
      # Player clicked fast and >2 events piled up: skip stale ones so translation stays real-time
      $picked = $files[0]
      if ($files.Count -gt 2) {
        $picked = $files[$files.Count - 1]
        for ($i = 0; $i -lt $files.Count - 1; $i++) { Remove-Quiet $files[$i] }
      }
      $raw = $null
      for ($r = 0; $r -lt 6; $r++) {
        try { $raw = [IO.File]::ReadAllText($picked, $utf8NoBom); break }
        catch { Start-Sleep -Milliseconds 20 }
      }
      Remove-Quiet $picked
      if ($raw) { return $raw }
    }
    if ($sw.Elapsed.TotalSeconds -ge $timeoutSec) { return $null }
    Start-Sleep -Milliseconds 40
  }
}

# ---------- start ----------
if ($Mode -eq 'start') {
  Write-Atomic $sessionPath '{"count":0}'
  Remove-Quiet $lastPath
  $gameFile = Join-Path $root 'state\active_game.txt'
  if ([IO.File]::Exists($gameFile)) {
    $game = [IO.File]::ReadAllText($gameFile).Trim()
    $gloss = Read-Json "$root\games\$game\glossary.json"
    if ($gloss -and $gloss.notes) { Write-Output "本作翻譯要點：$(([string]$gloss.notes).Trim())" }
  }
}

$speakers = Get-Speakers
$replyText = ''
if ($ReplyFile -and [IO.File]::Exists($ReplyFile)) {
  $replyText = [IO.File]::ReadAllText($ReplyFile, $utf8NoBom).Trim()
  Remove-Quiet $ReplyFile
}

# ---------- submit ----------
if ($replyText) {
  $last = Read-Json $lastPath
  if (-not $last) {
    Write-Output '（提醒：目前沒有待回覆的句子，這次的譯文已忽略。下次收到新句子再回覆。）'
  } else {
    $ev = $last
    $type = [string]$ev.type
    $reply = [ordered]@{ id = [int]$ev.id; speaker_zh = ''; zh = ''; jp_fixed = ''; choices_zh = @(); answer = ''; notes = '' }
    $err = $null

    switch ($type) {
      'choices' {
        $n = @($ev.choices).Count
        $f = @(Split-Fields $replyText)
        if ($n -le 1 -and $f.Count -ge 1) { $f = @(($f -join ' ')) }
        if ($f.Count -ne $n) { $err = "選項數量不符：原文有 $n 個，你給了 $($f.Count) 個。" }
        else {
          $list = @($f | ForEach-Object { Unescape $_ })
          for ($ci = 0; $ci -lt $list.Count; $ci++) {
            if ((Count-Kana $list[$ci]) -ge 4) {
              $err = "第 $($ci + 1) 個選項仍包含日文假名，請翻譯成繁體中文。"
              break
            }
          }
          if (-not $err) { $reply.choices_zh = $list }
        }
      }
      'snip_qa' {
        $parts = @($replyText -split '[|｜]', 2 | ForEach-Object { $_.Trim() })
        if ($parts.Count -ge 2 -and $parts[0] -and $parts[1]) {
          $reply.zh = Unescape $parts[0]; $reply.answer = Unescape $parts[1]
        } else {
          $one = Unescape (($parts | Where-Object { $_ }) -join "`n")
          $reply.zh = $one; $reply.answer = $one
        }
        if (-not $reply.answer) { $err = '回覆是空的。' }
      }
      default {
        $trimmed = $replyText.Trim()
        $leadingPipe = $trimmed.StartsWith('|') -or $trimmed.StartsWith('｜')
        $f = @(Split-Fields $trimmed)
        $spkJp = ([string]$ev.speaker).Trim()
        if ($f.Count -eq 0) {
          $err = '回覆是空的。'
        } elseif ($leadingPipe -and ($f.Count -eq 1 -or $f.Count -eq 2)) {
          $reply.speaker_zh = Resolve-KnownSpeaker $ev $speakers
          $reply.zh = Unescape $f[0]
          if ($f.Count -eq 2) { $reply.jp_fixed = Unescape $f[1] }
        } elseif ($f.Count -eq 1) {
          $reply.zh = Unescape $f[0]
          $reply.speaker_zh = Resolve-KnownSpeaker $ev $speakers
        } elseif ($f.Count -eq 2) {
          if ($f[0] -ne '旁白' -and $f[0] -ne '無' -and $f[0] -ne '說話者譯名' -and (Count-Kana $f[1]) -ge 3 -and (Count-Kana $f[0]) -lt 3 -and (-not $spkJp -or (Test-LooksLikeSentence $f[0]))) {
            $reply.speaker_zh = Resolve-KnownSpeaker $ev $speakers
            $reply.zh = Unescape $f[0]
            $reply.jp_fixed = Unescape $f[1]
          } else {
            $reply.speaker_zh = $f[0]; $reply.zh = Unescape $f[1]
          }
        } elseif ($f.Count -eq 3) {
          $reply.speaker_zh = $f[0]; $reply.zh = Unescape $f[1]; $reply.jp_fixed = Unescape $f[2]
        } else {
          $err = "欄位太多（$($f.Count) 個）。格式是 說話者|譯文 或 說話者|譯文|修正後日文，譯文裡不要用 |。"
        }
        if (-not $spkJp -and ($reply.speaker_zh -eq '旁白' -or $reply.speaker_zh -eq '無')) { $reply.speaker_zh = '' }
        if ($reply.speaker_zh -eq '說話者譯名') { $reply.speaker_zh = '' }
        if (-not $err -and -not $reply.zh) { $err = '譯文是空的。' }
        if (-not $err -and (Count-Kana $reply.zh) -ge 3) {
          $err = '譯文欄位包含日文假名（疑似把日文或修正後日文填錯到譯文欄）。格式必須是 說話者|繁中譯文 或 說話者|繁中譯文|修正後日文（無說話者請填 旁白|繁中譯文）。'
        }
        if (-not $err -and -not $spkJp -and $reply.speaker_zh) {
          $err = '本句為旁白（無說話者），請用「旁白|譯文」或直接只回覆譯文，不要把台詞填進說話者欄。'
        }
        if (-not $err -and $spkJp -and (Test-LooksLikeSentence $reply.speaker_zh) -and $reply.speaker_zh.Length -gt [Math]::Max(20, $spkJp.Length * 2)) {
          $err = '說話者欄位過長或像整句台詞，疑似欄位填錯。格式必須是 說話者|繁中譯文 或 說話者|繁中譯文|修正後日文。'
        }
        if (-not $err -and $spkJp -and $reply.speaker_zh) {
          $speakers[$spkJp] = $reply.speaker_zh
          Write-Atomic $speakersPath ($speakers | ConvertTo-Json -Compress)
        }
      }
    }

    if ($err) {
      Write-Output "回覆格式錯誤，未送出：$err 請照下面格式重新回覆同一句。"
      Write-Output ''
      Show-Event $ev $speakers
      exit 0
    }

    Write-Atomic ("$outboxDir\reply_{0:D6}.json" -f $reply.id) ($reply | ConvertTo-Json -Compress -Depth 4)
    Remove-Quiet $lastPath

    $sess = Read-Json $sessionPath
    $count = if ($sess) { [int]$sess.count + 1 } else { 1 }
    Write-Atomic $sessionPath ("{""count"":$count}")
    if ($count -ge $HandoffAfter) {
      Write-Output "已送出 #$($reply.id)。本輪已翻 $count 句，請立刻結束，最後只回覆：HANDOFF_NEEDED"
      exit 0
    }
  }
} else {
  # Pending event never answered (e.g. the previous call's output was lost): show it again
  $last = Read-Json $lastPath
  if ($last) {
    Write-Output '（這句還沒回覆，請先回覆它）'
    Show-Event $last $speakers
    exit 0
  }
}

# ---------- wait ----------
$raw = Wait-NextEvent $WaitSec
if ($raw -eq 'STOPPED') {
  Write-Output '翻譯已停止。請立刻結束，最後只回覆：STOPPED'
  exit 0
}
if (-not $raw) {
  $verb = if ($Style -eq 'mcp') { '請再呼叫' } else { '請再執行' }
  Write-Output "（暫時沒有新句子）${verb}：$retryCmd"
  exit 0
}

try { $ev = $raw | ConvertFrom-Json } catch {
  $verb = if ($Style -eq 'mcp') { '請再呼叫' } else { '請再執行' }
  Write-Output "（收到一筆無法解析的事件，已略過）${verb}：$retryCmd"
  exit 0
}
if ([string]$ev.type -eq 'switch_model') {
  $tier = [string]$ev.target_tier
  Write-Output "使用者切換了模型。請立刻結束，最後只回覆：SWITCH_MODEL:$tier"
  exit 0
}
Write-Atomic $lastPath $raw
Show-Event $ev $speakers
