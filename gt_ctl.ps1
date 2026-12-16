<#
.SYNOPSIS
  Agent CLI bridge for Game Story Translator (works 100% inside sandbox via workspace file IPC).

.EXAMPLES
  .\gt_ctl.ps1 status
  .\gt_ctl.ps1 wait_next -Timeout 300
  .\gt_ctl.ps1 submit -Id 1 -SpeakerZh "不良少女B" -Zh "小看我的代價，我會讓你好好償還的……！"
  .\gt_ctl.ps1 submit_and_wait -Id 1 -SpeakerZh "不良少女B" -Zh "..." -Timeout 300
  .\gt_ctl.ps1 submit_and_wait -Id 2 -ChoicesZh "答應她||先觀察情況" -Timeout 300
  .\gt_ctl.ps1 context -Last 12
  .\gt_ctl.ps1 cmd -Action stop|pause|resume|rescan|clear|snip|reset_pos|reload_profile [-Arg blue_archive]
  .\gt_ctl.ps1 set_game -Game blue_archive
  .\gt_ctl.ps1 glossary -Game blue_archive [-AddJp "スケバン" -AddZh "不良少女"]
#>
param(
  [Parameter(Position = 0, Mandatory = $true)]
  [ValidateSet('status', 'wait_next', 'submit', 'submit_and_wait', 'context', 'ack_pin', 'cmd', 'set_game', 'glossary')]
  [string]$Action,

  [int]$Id = 0,
  [string]$SpeakerZh = '',
  [string]$Zh = '',
  [string]$JpFixed = '',
  [string]$ChoicesZh = '',
  [string]$Answer = '',
  [string]$Notes = '',
  [int]$Timeout = 300,
  [int]$Last = 12,
  [string]$CmdAction = '',
  [string]$Arg = '',
  [string]$Game = 'blue_archive',
  [string]$AddJp = '',
  [string]$AddZh = ''
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$utf8NoBom = New-Object Text.UTF8Encoding($false)

$root = $PSScriptRoot
$stateDir = Join-Path $root 'state'
$inboxDir = Join-Path $stateDir 'ipc\inbox'
$outboxDir = Join-Path $stateDir 'ipc\outbox'
$stopFlag = Join-Path $stateDir 'ipc\stop.flag'
$currentPath = Join-Path $stateDir 'current.json'
$archivesDir = Join-Path $stateDir 'archives'
$historyPath = Join-Path $stateDir 'history.jsonl'
$pinnedPath = Join-Path $stateDir 'pinned.json'
$activeGamePath = Join-Path $stateDir 'active_game.txt'

New-Item -ItemType Directory -Force $inboxDir, $outboxDir | Out-Null

function Write-Atomic([string]$path, [string]$content) {
  $tmp = "$path.tmp.$([Guid]::NewGuid().ToString('N').Substring(0,8))"
  [IO.File]::WriteAllText($tmp, $content, $utf8NoBom)
  for ($i = 0; $i -lt 8; $i++) {
    try {
      if (Test-Path $path) { Remove-Item -Force $path }
      Move-Item -Force $tmp $path
      return
    } catch { Start-Sleep -Milliseconds 20 }
  }
  Copy-Item -Force $tmp $path
  Remove-Item -Force $tmp -ErrorAction SilentlyContinue
}

function Send-Reply {
  if ($Id -le 0) { return }
  $cList = @()
  if ($ChoicesZh) {
    $cList = @($ChoicesZh -split '\|\|' | ForEach-Object { $_.Trim() })
  }
  $cleanZh = ($Zh.Trim() -replace '\\n', "`n")
  $cleanAns = ($Answer.Trim() -replace '\\n', "`n")
  $obj = [ordered]@{
    id = $Id
    speaker_zh = $SpeakerZh.Trim()
    zh = $cleanZh
    jp_fixed = $JpFixed.Trim()
    choices_zh = $cList
    answer = $cleanAns
    notes = $Notes.Trim()
  }
  $json = $obj | ConvertTo-Json -Compress -Depth 4
  $outFile = Join-Path $outboxDir ("reply_{0:D6}.json" -f $Id)
  Write-Atomic $outFile $json
}

function Wait-NextEvent([int]$timeoutSec) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  while ($true) {
    if (Test-Path $stopFlag) {
      Write-Output '{"status":"stopped"}'
      return
    }
    $files = @(Get-ChildItem -Path $inboxDir -Filter 'event_*.json' -ErrorAction SilentlyContinue | Sort-Object Name)
    if ($files.Count -gt 0) {
      # If player clicked fast and >2 dialogue events piled up, skip stale intermediate ones so translation stays real-time
      $picked = $files[0]
      if ($files.Count -gt 2) {
        $picked = $files[$files.Count - 1]
        for ($i = 0; $i -lt $files.Count - 1; $i++) {
          Remove-Item -Force $files[$i].FullName -ErrorAction SilentlyContinue
        }
      }
      $raw = $null
      for ($r = 0; $r -lt 6; $r++) {
        try { $raw = [IO.File]::ReadAllText($picked.FullName, $utf8NoBom); break }
        catch { Start-Sleep -Milliseconds 20 }
      }
      Remove-Item -Force $picked.FullName -ErrorAction SilentlyContinue
      if ($raw) {
        Write-Output $raw
        return
      }
    }
    if ($timeoutSec -gt 0 -and $sw.Elapsed.TotalSeconds -ge $timeoutSec) {
      Write-Output '{"status":"timeout"}'
      return
    }
    Start-Sleep -Milliseconds 40
  }
}

switch ($Action) {
  'status' {
    $cur = if (Test-Path $currentPath) { [IO.File]::ReadAllText($currentPath, $utf8NoBom) | ConvertFrom-Json } else { $null }
    $alive = $false
    if ($cur -and $cur.pid) {
      $p = Get-Process -Id $cur.pid -ErrorAction SilentlyContinue
      if ($p -and $p.ProcessName -eq 'GameTranslator') { $alive = $true }
    }
    $pending = @(Get-ChildItem -Path $inboxDir -Filter 'event_*.json' -ErrorAction SilentlyContinue).Count
    [ordered]@{
      running = $alive
      pending_inbox = $pending
      current = $cur
    } | ConvertTo-Json -Depth 6
  }

  'submit' {
    Send-Reply
    Write-Output ("{""status"":""submitted"",""id"":$Id}")
  }

  'wait_next' {
    Wait-NextEvent $Timeout
  }

  'submit_and_wait' {
    Send-Reply
    Wait-NextEvent $Timeout
  }

  'context' {
    $cur = if (Test-Path $currentPath) { [IO.File]::ReadAllText($currentPath, $utf8NoBom) | ConvertFrom-Json } else { $null }
    $pin = if (Test-Path $pinnedPath) { [IO.File]::ReadAllText($pinnedPath, $utf8NoBom) | ConvertFrom-Json } else { $null }
    $pinMeta = $null
    if ($pin -and $pin.timestamp) {
      $pinTs = [DateTimeOffset]::Parse($pin.timestamp)
      $ageSec = [int][Math]::Max(0, ([DateTimeOffset]::Now - $pinTs).TotalSeconds)
      $newerThanDlg = $true
      if ($cur -and $cur.current_dialogue -and $cur.current_dialogue.timestamp) {
        $dlgTs = [DateTimeOffset]::Parse($cur.current_dialogue.timestamp)
        $newerThanDlg = $pinTs -ge $dlgTs
      }
      $pinMeta = [ordered]@{
        pin_id = $pin.pin_id
        unconsumed = (-not [bool]$pin.consumed)
        age_sec = $ageSec
        newer_than_dialogue = $newerThanDlg
      }
    }
    # Resolve active archive file (current.history_file -> newest in state\archives\ -> legacy history.jsonl)
    $activeHistPath = $null
    if ($cur -and $cur.history_file -and (Test-Path $cur.history_file)) {
      $activeHistPath = $cur.history_file
    } elseif (Test-Path $archivesDir) {
      $newest = Get-ChildItem -Path $archivesDir -Filter '*.jsonl' -ErrorAction SilentlyContinue |
        Where-Object { $_.Length -gt 0 } | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
      if ($newest) { $activeHistPath = $newest.FullName }
    } elseif (Test-Path $historyPath) {
      $activeHistPath = $historyPath
    }

    # Read and deduplicate by id (latest appended version wins, e.g. after on-demand translate of log_only line)
    $hist = @()
    if ($activeHistPath -and (Test-Path $activeHistPath)) {
      $readCount = [Math]::Max(40, $Last * 3)
      $lines = @(Get-Content -Path $activeHistPath -Encoding UTF8 -Tail $readCount -ErrorAction SilentlyContinue)
      $ordered = New-Object Collections.Specialized.OrderedDictionary
      foreach ($l in $lines) {
        if ($l.Trim()) {
          try {
            $obj = $l | ConvertFrom-Json
            if ($obj -and $obj.id) {
              $k = [string]$obj.id
              if ($ordered.Contains($k)) { $ordered[$k] = $obj } else { $ordered.Add($k, $obj) }
            }
          } catch {}
        }
      }
      $allDedup = @($ordered.Values)
      if ($allDedup.Count -gt $Last) {
        $hist = $allDedup[($allDedup.Count - $Last)..($allDedup.Count - 1)]
      } else {
        $hist = $allDedup
      }
    }
    [ordered]@{
      current = $cur
      history_file = $activeHistPath
      pinned_meta = $pinMeta
      pinned = $pin
      recent_history = $hist
    } | ConvertTo-Json -Depth 8
  }

  'ack_pin' {
    if (Test-Path $pinnedPath) {
      $pin = [IO.File]::ReadAllText($pinnedPath, $utf8NoBom) | ConvertFrom-Json
      $pin | Add-Member -NotePropertyName consumed -NotePropertyValue $true -Force
      Write-Atomic $pinnedPath ($pin | ConvertTo-Json -Depth 8)
      Write-Output '{"status":"acked"}'
    } else {
      Write-Output '{"status":"no_pin"}'
    }
  }

  'cmd' {
    $act = if ($CmdAction) { $CmdAction } else { $Arg }
    if (-not $act) { throw 'Specify -CmdAction (stop|pause|resume|rescan|clear|snip|reset_pos|reload_profile)' }
    if ($act -eq 'stop') {
      Write-Atomic $stopFlag (Get-Date).ToString('o')
    }
    $obj = [ordered]@{ action = $act; arg = $Arg }
    $outFile = Join-Path $outboxDir ("cmd_{0:yyyyMMdd_HHmmss_fff}.json" -f (Get-Date))
    Write-Atomic $outFile ($obj | ConvertTo-Json -Compress)
    Write-Output ("{""status"":""sent"",""action"":""$act""}")
  }

  'set_game' {
    Write-Atomic $activeGamePath $Game
    Write-Output ("{""status"":""ok"",""game"":""$Game""}")
  }

  'glossary' {
    $gPath = Join-Path $root "games\$Game\glossary.json"
    if (-not (Test-Path $gPath)) { throw "Glossary not found: $gPath" }
    $g = [IO.File]::ReadAllText($gPath, $utf8NoBom) | ConvertFrom-Json
    if ($AddJp -and $AddZh) {
      $g.terms | Add-Member -NotePropertyName $AddJp -NotePropertyValue $AddZh -Force
      Write-Atomic $gPath ($g | ConvertTo-Json -Depth 6)
    }
    [IO.File]::ReadAllText($gPath, $utf8NoBom)
  }
}
