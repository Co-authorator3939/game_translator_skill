---
name: game-translator
description: Real-time game story translator and Japanese/language study companion for Windows. Captures dialogue & game-specific choice buttons via local Windows OCR while keeping the primary monitor 100% clean, displays live translations & backlog on the secondary monitor, delegates ongoing translation to the lowest-tier subagent (flash_lite / haiku), supports region Snip & Ask (Win+Shift+Q), and keeps shared live story context so the main agent can answer follow-up grammar, vocabulary, or plot questions anytime.
---

# Game Story Translator (`<skill_dir>`)

Local zero-dependency real-time game story translation system designed for **both Antigravity (Gemini) and Claude Code**.

- **Default display mode is Bilingual Outlined Text (`💬 雙語純字（上方）`)**: crisp outlined Traditional Chinese directly above dialogue & choices (no background box, click-through, capturable), always default on launch and switchable anytime (`Alt+Shift+M` or toolbar) to Secondary-only (`📺 副螢幕（乾淨）`) or Immersive Cover (`🎭 沉浸覆蓋（原文）`).
- **Companion UI (`bin\GameTranslator.exe`, .NET 8/4.8 WPF)** runs on the interactive `WinSta0\Default` desktop and defaults to the **bottom 1/3 of the right portrait secondary monitor** (resolution-independent via `WorkArea`).
- **Per-game specialization** lives in `games\<game>\` (`profile.json`, `glossary.json`, concise `CLAUDE.md` operational notes). Cross-game detector design rules, pitfalls, and calibration workflow live in `DETECTORS.md`; the list of games is the subfolders of `games\`.
- **Lowest-tier Subagent** handles the continuous line-by-line translation loop to save quota.
- **Main Agent** stays free in the terminal to answer follow-up questions about grammar, vocabulary, nuance, plot, or **Snip & Ask (`Win+Shift+Q`)** screen captures using live shared state files.
- **Zero dependency on `computer-use`**: runs completely standalone (use `start_translator.bat` or `install.ps1` to share with any Windows 10/11 PC).

---

## Architecture & Files

| Path | Role |
|---|---|
| `bin\GameTranslator.exe` | Native WPF Companion UI + resolution-independent ROI watcher + Windows OCR + `Win+Shift+Q` Snip tool |
| `gt_ctl.ps1` | Workspace file-IPC CLI bridge (runs **inside sandbox**, no repeated approval prompts) |
| `gt` / `gt.ps1` + `src\AgentGateway.cs` (+ `gt_agent.ps1` fallback) | Minimal, error-tolerant translator-subagent front-ends for **Claude Code** (`gt` bash shim, copy in `~/.local/bin/gt`, `style=bash`) and **Antigravity** (`bin\GtMcpBridge.exe` MCP `gt_next`, `style=mcp`, with `gt.ps1` fallback). Both talk to the resident loopback endpoint inside `GameTranslator.exe` (`127.0.0.1:47615+`, port in `state\ipc\gateway_port.txt`) and fall back cleanly to `gt_agent.ps1` (same protocol/state). Keep `AgentGateway.cs` and `gt_agent.ps1` in sync. Prints compact events with a ready-to-fill reply template; validates replies; applies replies directly in memory; tracks id, speaker names (`state\ipc\agent_speakers.json`), handoff count (80, with pre-warm standby at 75) |
| `prompts\claude_translator.md` & `prompts\antigravity_translator.md` | Tested subagent prompts for Claude Code (`gt`) and Antigravity (`gt.ps1`), also installed into `~/.claude/agents/gt-translator.md` & `~/.gemini/config/agents/gt-translator.md` |
| `prompts\antigravity_noter.md` | Independent low-tier `gt-noter` subagent prompt for Antigravity MCP notebook inline ghost-text auto-completion (`gt_note_next` / `/gt_note`), isolated from translator history |
| `build.ps1` | Compiles `src\*.cs` -> `bin\GameTranslator.exe` with built-in Windows `csc.exe` |
| `DETECTORS.md` | General detector design guide, cross-game pitfalls (gating, translucent box jitter, bilingual overlay self-triggering, choice polarity/hover), and calibration workflow |
| `games\<game>\profile.json` | Window matchers, relative (`0.0–1.0`) ROIs, game-specific detector thresholds |
| `games\<game>\glossary.json` | Character names & world terminology (JP -> Traditional Chinese Taiwan); `notes` = per-game tone/style rules, printed to the translator subagent on `gt start` |
| `games\<game>\CLAUDE.md` | Lean per-game operational memo (launch prerequisites, unsupported modes, game-specific gotchas, offline test command) |
| `tools\lock.ps1` | Cross-agent mutex (`acquire\|release\|status <name> <owner>`). When several agents calibrate games in parallel: hold `desktop` around each activate/act/screenshot burst, hold `gtexe` while building or live-testing `GameTranslator.exe` |
| `start_translator.bat` | Standalone launcher (double-click to open Companion UI without `computer-use`; run as Admin for elevated games) |
| `install.ps1` | Portable installer that registers this skill for both Gemini & Claude Code and verifies Windows OCR languages |
| `task_timer.ps1` & `statusline_usage.ps1` | Session timer & subscription usage delta (`state\usage.json`) for mandatory end-of-task wrap-up reports (5h / weekly % consumed) |
| `state\current.json` | Live current dialogue, active choices, active archive path, watcher status |
| `state\archives\<game>_<ts>.jsonl` | Resumable per-session story logs (on launch or game switch, UI shows a log picker to resume an existing archive or start a fresh one; empty sessions never create placeholder files; switchable & renamable in UI) |
| `state\pinned.json` | Latest **Snip & Ask (`Win+Shift+Q`)** capture or Backlog pinned line (includes `ocr_text`, `image_path`, `question`, and surrounding dialogue context!) |
| `state\snips\*.png` | Cropped PNG images captured via `Win+Shift+Q` Snip & Ask |

---

## 1. Starting a Live Translation Session (Main Agent Workflow)

0. **Start session timer & snapshot subscription usage** (see *Wrap-up Report & Subscription Usage* below):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File <skill_dir>\task_timer.ps1 -Start "<game> translation"
   ```
   *(If `state\usage.json` is missing or not yet configured in this environment, note it and prompt the user with the setup instructions below so future runs can record usage automatically.)*

1. **Select game profile** (check `games\` and read `games\<game>\CLAUDE.md` + `glossary.json`; ask the user which game if unclear):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File <skill_dir>\gt_ctl.ps1 set_game -Game <game>
   ```
   *(If adding a new game or editing a detector, read `DETECTORS.md` first, inspect the primary monitor via `computer-use`, create `games\<new_game>\profile.json` + `glossary.json` + a lean `CLAUDE.md`, then set it.)*

2. **Ensure `GameTranslator.exe` is running on the interactive desktop**:
   - First check status (runs inside sandbox):
     ```powershell
     powershell -NoProfile -ExecutionPolicy Bypass -File <skill_dir>\gt_ctl.ps1 status
     ```
   - If `running` is `false`:
     - **Option A (if sibling `computer_use_skill\run_in_session1.ps1` is installed on this PC)**: auto-launch into Session 1 interactive desktop (`BypassSandbox: true`, once):
       ```powershell
       powershell -NoProfile -ExecutionPolicy Bypass -File <computer_use_dir>\run_in_session1.ps1 launch -Text '<skill_dir>\bin\GameTranslator.exe' -Display all
       ```
     - **Option B (standalone / no `computer-use`)**: ask the user to double-click `<skill_dir>\start_translator.bat` (or right-click **Run as Administrator** for elevated games). Once open, all `gt_ctl.ps1` commands work with zero dependency on `computer-use`.

3. **Launch the lowest-tier Translator Subagent in the background**:
   - **In Antigravity (Gemini)**: call `invoke_subagent` with `TypeName: "gt-translator"`, `Role: "Story Translator"`, `Prompt: "開始即時翻譯"` (defined in `~/.gemini/config/agents/gt-translator.md`: `model: flash_lite`, `tools: [read_file]` + MCP `call_mcp_tool` only — zero `run_command`/PowerShell overhead, `gt_next` protocol & 80-line seamless pre-warmed handoff baked in; override `Model: "flash"` / `"pro"` on `SWITCH_MODEL:<tier>`). If `gt-translator` is not yet loaded in the current session (agent definitions load at session start), restart `agy` or use `define_subagent` with `EnableMCPTools: true, EnableWriteTools: false` and `prompts\antigravity_translator.md`. No glossary needed in the prompt: `gt_next` prints matched terms per line.
   - **In Claude Code**: call the `Agent` tool with `subagent_type: "gt-translator"` (defined in `~/.claude/agents/gt-translator.md`: haiku, tools Bash + Read only, protocol baked into its system prompt), `run_in_background: true`, prompt `開始即時翻譯`. If that type is not listed (definitions load at session start), use `general-purpose` + `model: "haiku"` and paste `prompts\claude_translator.md` verbatim as the prompt (the **`gt` protocol**, section 2A). No glossary needed in the prompt: `gt` shows the matched terms per line.
   - **Do NOT block the main conversation**: once launched, immediately tell the user translation is live and remain ready for follow-up questions or stop commands.
   - **Optional — Notebook Inline Auto-Completion (`gt-noter`)**: when the user wants AI inline ghost-text completion in the bottom notebook box (and is not using a local `openai_http` backend), spawn a separate lowest-tier background subagent `gt-noter` (`flash_lite`, `Prompt: "開始筆記自動補全"`). It polls `gt_note_next` (`/gt_note`) completely isolated from `gt-translator`'s conversation history, syncs the notebook tail once on load/change (+ incremental `[SAVED]` deltas on append), and supports the same seamless pre-warmed handoff (`NOTE_HANDOFF_PREWARM` at 46/50 -> `NOTE_HANDOFF_NEEDED` at 50/50).
   - **Important**: Do not run Antigravity and Claude Code translator subagents simultaneously against the same `state\ipc\inbox` (they would compete for events). Stop the other side first before switching.

---

## 2A. Claude Code: `gt` Protocol (preferred for `haiku`)

One Bash call per line, ~30 output tokens of overhead instead of ~150 for the full `gt_ctl.ps1 submit_and_wait ...` command line.

- `gt start` resets the session counter and waits; `gt` waits; `gt <<'E'` + reply + `E` submits for the event last shown, then waits. A single-argument form `gt '譯文'` also works.
- Reply format: dialogue/snip `說話者|譯文[|修正後日文]` (one field = 譯文 only, speaker auto-filled from cache); choices `選項1|選項2` (count checked); snip_qa `簡短譯文|解答`. `|` and `｜` both split; empty fields (`||`) ignored; literal `\n` becomes a newline.
- Malformed replies are NOT submitted: `gt` reprints the event with the template so the subagent retries. Replies with no pending event are ignored with a notice.
- `gt` with no reply while an event is still unanswered re-shows that event instead of skipping it; the gateway never consumes an event for a caller that already disconnected.
- Waits 100 s per call (under the Bash tool's 120 s default timeout), so idle polling also keeps the prompt cache warm. Prints plain instructions for `STOPPED`, `SWITCH_MODEL:<tier>`, and `HANDOFF_NEEDED` (after 80 replies).
- Shows only the last 4 context lines. Testing: `GT_DIR=<windows-style dir> GT_WAIT=<sec> gt ...` runs against a scratch `state\ipc`.
- Before relaunching a subagent, make sure no orphaned `gt_ctl.ps1`/`gt_agent.ps1` wait process is still polling the inbox (it would swallow events).

## 2B. Antigravity (Gemini): MCP `gt_next` Protocol (preferred for `flash_lite`, zero PowerShell overhead)

Antigravity's `run_command` spawns a new Windows PowerShell 5.1 process per call (~1.0 s overhead). To eliminate that completely, Antigravity registers a tiny resident Stdio MCP bridge (`bin\GtMcpBridge.exe`, compiled from `src\GtMcpBridge.cs`) in `~/.gemini/config/mcp_config.json` under server name `game-translator`, exposing `gt_next(reply, mode)` (for `gt-translator`) and `gt_note_next(id, completion, mode)` (for `gt-noter`) that talks directly to `AgentGateway` (`127.0.0.1:<port>/gt?...&style=mcp`, ~5–15 ms round-trip, 0 ms shell spawn).

- **Agent definition** (`~/.gemini/config/agents/gt-translator.md`): `tools: [call_mcp_tool, read_file]` only — **`run_command` is removed**, physically preventing PowerShell spawns.
- **Start**: `call_mcp_tool(ServerName="game-translator", ToolName="gt_next", Arguments={"mode": "start"})`
- **Submit & wait**: `call_mcp_tool(ServerName="game-translator", ToolName="gt_next", Arguments={"reply": "莉亞|嗯，我知道了。"})`
- **Idle wait**: blocks inside the MCP bridge for 45 s (`GT_MCP_WAIT` env var to override), then returns `（暫時沒有新句子）請再呼叫：...` so the subagent immediately re-calls `gt_next` (keeping prompt cache warm with zero background task churn).
- **Fallback (`gt.ps1`)**: `gt.ps1` + `gt_agent.ps1 -Style ps` remain intact if MCP is not configured (`agy mcp add game-translator <skill_dir>\bin\GtMcpBridge.exe`).
- **Seamless pre-warmed handoff (zero downtime, 80-line rotation)**:
  - At reply **75 / 80** (`PrewarmLead = 5`), `AgentGateway` prepends a one-time `【換班預告】` banner instructing the outgoing `gt-translator` to send `HANDOFF_PREWARM` to the Main Agent via `send_message` while continuing to translate lines 76–80.
  - On `HANDOFF_PREWARM`: Main Agent **does NOT kill** the outgoing subagent; it immediately spawns a pre-warmed incoming `gt-translator` (`flash_lite`). When the incoming subagent calls `gt_next(mode="start")`, `AgentGateway` automatically parks it in a zero-race standby queue (never touching `_lastPath` or stealing inbox events) until the outgoing subagent submits line 80.
  - At reply **80 / 80**: `AgentGateway` applies line 80, wakes the parked incoming subagent in `<1 ms` (which immediately resets `count=0`, loads glossary notes, and catches line 81 with zero gap), and returns `HANDOFF_NEEDED` to the outgoing subagent.
  - On `HANDOFF_NEEDED`: Main Agent kills the outgoing subagent; if a pre-warmed incoming subagent is already running, do NOT spawn another one (only spawn a fallback if none was pre-warmed). On `SWITCH_MODEL:<tier>` or `STOPPED`, kill both outgoing and any pre-warmed incoming subagent.
- **Path diagnostics**: both `GtMcpBridge.exe` (`path=mcp_gateway|mcp_offline`, `ps_ms=0`) and `gt.ps1` (`path=gateway|fallback`) append one line (last 200 kept, nothing on stdout) to `state\ipc\gt_path.log`.

*(Note: `gt_ctl.ps1` remains the Main Agent CLI for `status`, `context`, `ack_pin`, `cmd`, `set_game`, and `glossary`.)*

---

## 3. Answering User Follow-up Questions (Grammar / Vocab / Plot / Snip & Ask)

Whenever the user asks about the current dialogue, a previous line, choices, or a region they snipped (`Win+Shift+Q`):

1. Run ONE command (inside sandbox):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File <skill_dir>\gt_ctl.ps1 context -Last 15
   ```
2. Inspect the returned JSON:
   - **`pinned_meta` & `pinned`** (deciding whether the user is asking about a snip/pin vs current dialogue):
     - Prioritize `pinned` when: (a) the user explicitly mentions the snip/screenshot, OR (b) `pinned_meta.unconsumed == true` AND (`pinned_meta.age_sec <= 90` or `pinned_meta.newer_than_dialogue == true`), OR (c) the Japanese term the user asks about appears in `pinned.ocr_text`.
     - After answering a question about `pinned`, mark it consumed so stale snips don't interfere with later dialogue questions:
       ```powershell
       powershell -NoProfile -ExecutionPolicy Bypass -File <skill_dir>\gt_ctl.ps1 ack_pin
       ```
     - If `pinned.kind == "snip"` and `ocr_text` looks slightly garbled or empty (e.g. stylized font / furigana / small icon text), **directly read `pinned.image_path` with your file/image reading tool** to see the exact cropped screenshot!
   - **`current` & `recent_history`**: Full live plot context (speakers, JP originals, ZH translations, active choices).
3. Answer clearly with:
   - Accurate reading (假名 / 振り仮名) & word-by-word breakdown
   - Grammar pattern & nuance in this exact character/story context
   - Natural Traditional Chinese explanation
4. **Updating glossary on request**: If the user corrects a term/name, persist it with:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File <skill_dir>\gt_ctl.ps1 glossary -Game <game> -AddJp '<原文>' -AddZh '<譯名>'
   ```

---

## 4. Controls, Display Modes, Glossary, Model Switcher & Hotkeys (Companion UI)

- **Display Mode Dropdown (`Alt+Shift+M` to cycle)** (toolbar, always defaults to `bilingual` on launch):
  1. `📺 副螢幕（乾淨）`: Primary monitor stays 100% clean; translations show only in the secondary monitor Companion UI.
  2. `💬 雙語純字（上方）` *(default)*: Pure transparent outlined text (no background box) overlaid directly above the dialogue box and above each choice button; click-through and capturable for screenshots/recording.
  3. `🎭 沉浸覆蓋（原文）`: Native-style opaque/gradient overlay directly covering the original dialogue area AND each detected choice button rect (click-through passes clicks straight into the game, `WDA_EXCLUDEFROMCAPTURE` keeps OCR seeing the clean underlying game). Auto-hides when leaving story dialogue or Alt-Tabbing away from the game.
- **Backend / Model Dropdown** (toolbar): Switch live between:
  - `Agent · 輕量 (flash_lite / haiku)` / `標準 (flash / sonnet)` / `高階 (pro / opus)` — switching subagent tier emits `switch_model` so the parent agent transparently swaps the background subagent's model.
  - `本地 Strata (127.0.0.1:8080)` / `本地 Ollama (127.0.0.1:11434)` / custom OpenAI-compatible APIs configured in `config\backends.json` — calls the endpoint directly (zero agent quota), while still writing `history.jsonl`, `current.json`, and `pinned.json` so the main agent can answer follow-up questions anytime.
- **`📖 術語` (Glossary Quick Bar)**: Add `原文 → 指定譯名` directly in the UI (or ask the Main Agent: `gt_ctl.ps1 glossary -Game <game> -AddJp '<原文>' -AddZh '<譯名>'`). Hot-reloads immediately via `matched_terms` on the very next sentence or `Alt+R` rescan.
- **`Win+Shift+Q`** (or click **`✂ 框選提問`**): Freezes the primary monitor -> drag-select ANY text/paragraph -> crops PNG + padded Windows OCR + focuses the inline **提問欄** (hit Enter or click quick chips `翻譯` / `單字讀音` / `文法拆解` for instant inline answer, AND writes `state\pinned.json` for deep Main Agent follow-up).
- **`Alt+P`**: Pause / Resume **auto-translation** (while paused, OCR monitoring & Backlog / `history.jsonl` logging continue normally with zero translation calls; resuming does NOT backfill old paused lines; click `↻` / `Alt+R` to translate the current line on demand).
- **`Alt+R`**: Force immediate re-scan & translate of current dialogue & choices.
- **Quick Notebook (bottom bar)**: Click `📓 選擇筆記本…` to pick/create a `.txt`/`.md` file, type in the compact 2-line scrollable box, press `Tab` to accept inline ghost-text AI completion (`Esc` dismiss, `Alt+\` or `Ctrl+Space` manual trigger), and `Ctrl+Enter` (or **送出**) to append & save.
- **Resumable History Archives (`📜 紀錄` bar & Startup Picker)**:
  - Stored in `state\archives\<game>_<yyyyMMdd_HHmmss>.jsonl` (or custom name).
  - **On launch (or when switching to a different game)**, the Companion UI holds capture (`selecting_log`) and displays a **Log Picker** listing saved archives for the current game (with sentence count, last update time, last line preview, and an optional toggle to view other games' archives) alongside a prominent **「＋ 直接開新紀錄」** card (with optional custom chapter name) so lines from different games/chapters are never mixed accidentally.
  - Dropdown switches between any saved archive to review & continue appending to it, and **`📂 選擇紀錄`** re-opens the visual archive picker anytime.
  - **`✏ 改名`**: Renames the active archive cleanly (e.g., `<game>_ch1`).
  - **`＋ 歸檔新開` / `📄`**: Preserves the current non-empty archive in `state\archives\` and opens a fresh session lazily (never creates a 0-byte placeholder file if nothing is written).
- **Stop everything** (Main Agent):
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File <skill_dir>\gt_ctl.ps1 cmd -CmdAction stop
  ```
  (Closes `GameTranslator.exe` and writes `stop.flag` so the background translator subagent exits cleanly.)
---

## 5. Wrap-up Report & Subscription Usage (Every Session)

- Mark major phases as you go when helpful:
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File <skill_dir>\task_timer.ps1 -Phase "<phase>"
  ```
- **Mandatory at task end** (when translation stops normally, is aborted, or is blocked): run `task_timer.ps1 -End` and include its output in your final reply:
  - **Time per phase + total duration**
  - **Subscription usage consumed: 5h and weekly % (`start -> end` and delta)**
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File <skill_dir>\task_timer.ps1 -End
  ```
- **Data source (`state\usage.json`)**:
  - Written by `statusline_usage.ps1` (or an equivalent agent-specific hook) using the JSON shape `{ts, five_hour:{used_percentage, resets_at}, seven_day:{used_percentage, resets_at}}` (`resets_at` as Unix epoch seconds or ISO-8601).
  - **Never guess or fabricate usage numbers.** If `state\usage.json` is missing or stale (unconfigured environment, API-key auth, or no status line), report usage as `N/A` and clearly state why.
- **When the environment is NOT configured yet (ask the user to set it up)**:
  - Whenever `state\usage.json` is missing or your current agent has no configured usage hook in this environment, **proactively ask the user to configure the environment so usage data can be collected**, giving the exact concrete setup steps for the active agent:
    - **Claude Code**: ask the user to add `statusLine` in `~/.claude/settings.json` pointing to `statusline_usage.ps1`:
      ```json
      "statusLine": {
        "type": "command",
        "command": "powershell -NoProfile -ExecutionPolicy Bypass -File <skill_dir>/statusline_usage.ps1"
      }
      ```
    - **Other agents (Antigravity / Gemini, Codex, etc.)**: if your agent has no entry in the list below, check whether a CLI/status command, local cache/log file, or status-line hook exists to read plan usage into the same `state\usage.json` shape (`{ts, five_hour:{used_percentage, resets_at}, seven_day:{used_percentage, resets_at}}`), ask the user for any required environment/CLI setup or permissions, test it, and record your entry below (or explicitly note that no reliable source exists and usage = `N/A`):
      - Claude Code: `statusline_usage.ps1` as `statusLine` in `~/.claude/settings.json`.
