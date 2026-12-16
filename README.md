# Game Story Translator（Windows 即時遊戲劇情翻譯與日文學習助手）

零外部依賴的 Windows 原生即時遊戲劇情翻譯工具，支援 **Antigravity CLI (`agy`)**、**Claude Code**，也可直連本地 **Ollama / Strata** 等 OpenAI 相容模型。

本專案**主要專為翻譯日文遊戲（日文 `ja` → 繁體中文台灣用語）所設計**。透過本機神經網路 OCR（OneOCR / RapidOCR，備援 Windows OCR）與視窗級擷取（WGC）自動偵測對話與選項，交由輕量翻譯子代理（`flash_lite` / `haiku`）在背景即時翻譯成繁體中文（台灣），同時讓主對話保持空閒，隨時能針對劇情、文法、單字或畫面框選提問。

---

## 核心特色

- **三種顯示模式隨時切換（`Alt+Shift+M`）**
  - `💬 雙語純字（上方）`（預設）：高對比描邊繁中直接浮在原文與選項上方，滑鼠點擊完全穿透遊戲；搭配 Windows Graphics Capture（WGC）視窗擷取，**你截圖／錄影看得到中文譯文，但 OCR 永遠讀不到疊上去的字**。
  - `📺 副螢幕（乾淨）`：主螢幕零覆蓋，僅在副螢幕伴隨視窗（預設右下角 1/3）顯示。
  - `🎭 沉浸覆蓋（原文）`：直接以面板覆蓋原始對話框與選項。
- **極低延遲與省額度架構**
  - 日常翻譯交給最低階子代理（`flash_lite` / `haiku`）處理；支援依術語表自動注入角色譯名，不塞爆上下文。
  - **Antigravity 走常駐 Stdio MCP 橋接**（`GtMcpBridge.exe` → `AgentGateway`），完全省掉 PowerShell 冷啟動開銷，加上記憶體直寫與 **80 句提前預熱無縫換班**，單句翻完約 **0.6–1.0 秒**。
  - **Claude Code** 走輕量 `gt` bash 腳本直連常駐 `AgentGateway`。
- **日文學習與劇情紀錄**
  - **`Win+Shift+Q` 框選提問**：框選遊戲畫面任何文字或圖片，直接輸入問題查單字、讀音、文法，或回到終端讓主 Agent 結合最近劇情上下文深入解析。
  - **可接續的劇情紀錄檔**：啟動或切換遊戲時會先跳出紀錄選擇器，可選擇接續舊章節或開新紀錄（支援改名、歷史回顧、單句釘選 📌 追問）。
  - **術語表即時熱重載**：點工具列 `📖 術語` 即可新增角色譯名或專有名詞（含自訂主角名），下一句立刻生效。
- **零外部執行期依賴**：使用 Windows 內建 `.NET Framework 4.x`（`csc.exe`）、WPF 與 Windows 內建 OCR，不需安裝 Python 或任何大型套件。

---

## 目前內建支援的遊戲

| Profile ID | 遊戲／模式 | 語言需求 | 備註 |
|---|---|---|---|
| `blue_archive` | 蔚藍檔案（Blue Archive） | 遊戲文字設為日文 | 支援劇情對話框與選項按鈕自動偵測 |
| `stella_sora` | 星塔旅人（ステラソラ） | 遊戲文字設為日文 | 支援對話框、電影黑邊、CG 字幕、置中旁白與選項 |
| `wuthering_waves_nameless_dream` | 鳴潮｜第二索拉：未名之夢（3.8 視覺小說活動） | 遊戲文字設為日文 | 支援米白紙張對話框、1–4 選項（含長選項與亮底）、黑底置中旁白；繼承 `wuthering_waves` 共用角色術語表 |
| `wuthering_waves` | 鳴潮｜主線劇情（Wuthering Waves Main Story） | 遊戲文字設為日文 | 支援主線／行走劇情金色話者與底部字幕、右側 1–4 選項、CG 黑邊字幕與黑底置中章節大字；同時存放共用角色術語表 |
| `honkai_star_rail` | 崩壞：星穹鐵道（Honkai: Star Rail） | 遊戲文字設為日文 | 支援一般對白與話者、無話者旁白／CG 字幕、右側 1–4 選項（含懸停琥珀高亮）與黑底置中文本 |
| `genshin_impact` | 原神（Genshin Impact） | 遊戲文字設為日文 | 支援 PC／手把雙版面劇情對白與金色話者、右側 1–4 選項、CG 字幕與黑底置中旁白 |
| `silver_palace` | 白銀之城（Silver Palace / 白銀の城） | 遊戲文字設為日文 | 支援行內話者對話（主線／探索／搜查板）、Boss 過場字幕、暗底教學說明、黑底置中文本與右側選項 |

> 想新增其他遊戲或調整偵測器，請參考 [DETECTORS.md](DETECTORS.md) 與 `games/<遊戲>/profile.json`。

---

## 系統需求

1. **作業系統**：Windows 10 / 11（建議 Windows 11 以啟用無黃框的 WGC 視窗擷取）。
2. **OCR 引擎（三層自動備援）**：
   - **優先：Windows 11 本機 OneOCR（自動偵測）**：與剪取工具（`Win+Shift+T`）同源的神經網路引擎，會自動搜尋系統內建的 `Microsoft.ScreenSketch` 或專案下的 `ocr\oneocr\`，免裝語言包即支援高準度日文辨識。
   - **第一備援：本機開源神經網路 RapidOCR（選裝，建議安裝）**：當環境找不到 OneOCR（例如 Windows 10 或未安裝新版剪取工具）時自動降級使用：
     ```powershell
     pip install rapidocr onnxruntime pillow
     ```
   - **最終保底：Windows 內建日文 OCR（建議安裝）**：若上述兩者皆不可用，自動降級至 `Windows.Media.Ocr`（開啟 **Windows 設定 → 時間與語言 → 語言與地區 → 新增語言 → 日本語（Japanese）** 並勾選 **「光學字元辨識」**）。
   - **降級提醒**：一旦觸發備援，工具列會顯示琥珀色 `⚠ OCR: RapidOCR / WinOCR (Fallback)`（滑鼠懸停可看原因），並同步於 `state\current.json` 與每筆事件寫入 `ocr_engine` / `ocr_fallback` / `ocr_fallback_reason` 供翻譯 Agent 感知。
   - **語言設計說明**：本工具以**翻譯日文遊戲為主**，神經網路 OCR（OneOCR / RapidOCR）啟動時僅初始化一次（維持常駐低延遲），刻意不在切換語言標籤時重建中文或其他語系 OCR Worker。
3. **翻譯後端（擇一）**：
   - **Antigravity CLI (`agy`)**（推薦，支援零 PowerShell 延遲的 MCP 通道）
   - **Claude Code**
   - **本地 OpenAI 相容模型**（如 Ollama、Strata — 不需開 AI Agent 也能單獨使用）

---

## 安裝教學

### 步驟 1：下載專案

```powershell
git clone https://github.com/Arsene3939/game_translator_skill.git
cd game_translator_skill
```

### 步驟 2：執行一鍵安裝腳本

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
```

`install.ps1` 會自動完成以下動作：
1. 檢查電腦是否已安裝 Windows 日文 OCR（`ja`），未安裝會顯示提示。
2. 用 Windows 內建 `csc.exe` 編譯 `bin\GameTranslator.exe` 與 `bin\GtMcpBridge.exe`。
3. 註冊 Skill 與 `gt-translator` 子代理到 **Antigravity**（`~/.gemini/config/`）與 **Claude Code**（`~/.claude/`）。
4. 自動將 `game-translator` MCP 伺服器註冊進 Antigravity（`~/.gemini/config/mcp_config.json`）。
5. 安裝 `gt` 指令到 `~/.local/bin/gt` 供 Claude Code 使用。

> 日後若修改了 `src\*.cs`，執行 `powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1`（或 `install.ps1 -Rebuild`）即可重新編譯。

### 步驟 3：重開你的 AI CLI

安裝完成後，請**重新開啟一次 Antigravity CLI (`agy`) 或 Claude Code**，讓新註冊的 Skill、MCP 伺服器與 `gt-translator` 子代理生效。

*(Antigravity 可執行 `agy mcp list` 確認 `game-translator` 顯示為 `enabled`。)*

---

## 基本使用教學

### 1. 啟動翻譯（搭配 Antigravity / Claude Code）

1. 開啟遊戲並將**遊戲文字語言設為日文**（語音不限）。
2. 啟動伴隨視窗：雙擊專案資料夾裡的 **`start_translator.bat`**。
   - **重要**：像《鳴潮》這類以系統管理員權限執行的遊戲，請對 `start_translator.bat`（或 `bin\GameTranslator.exe`）按右鍵選擇 **「以系統管理員身分執行」**，否則 Windows 安全機制（UIPI）會擋住擷取與熱鍵。
3. 在 Antigravity 或 Claude Code 裡跟主 Agent 說：
   > 「幫我開始遊戲翻譯，現在玩的是鳴潮未名之夢（或蔚藍檔案／星塔旅人）」
4. 在伴隨視窗跳出的**紀錄選擇器**中，選擇「＋ 直接開新紀錄」（可自訂章節名稱）或點選之前的紀錄接續。
5. 進到遊戲劇情畫面後就會自動辨識並即時翻譯！

> **純本地模型用法（不開 Agent）**：直接執行 `start_translator.bat`，在上方下拉選單切換為 **本地 Strata** 或 **本地 Ollama**（可在 `config\backends.json` 調整端點與模型名稱），選好紀錄即可獨立翻譯。

---

### 2. 常用快捷鍵

| 快捷鍵 | 功能 |
|---|---|
| `Win + Shift + Q` | **框選提問（Snip & Ask）**：在畫面上拖曳框選任何區域，辨識文字並提問文法／單字／翻譯 |
| `Alt + Shift + M` | **切換顯示模式**：雙語純字（上方） ↔ 沉浸覆蓋 ↔ 副螢幕（乾淨） |
| `Alt + P` | **暫停／繼續自動翻譯**：暫停期間仍會記錄日文原文，之後可在歷史清單點 `譯` 單獨補翻 |
| `Alt + R` | **強制重新辨識目前畫面**（若被顯卡軟體如 NVIDIA Overlay 佔用，直接點視窗上的 `↻` 按鈕即可） |

---

### 3. 追問文法、單字與劇情

翻譯子代理在背景持續工作的同時，你的主終端對話完全不會被卡住，隨時可以直接發問：
- 「剛剛這句裡的『〜てみせる』是什麼語氣？」
- 「前面那個單字怎麼讀？」
- 用 `Win+Shift+Q` 框選一張圖後直接問：「這段是什麼意思？」
- 或在歷史紀錄區點某一句旁邊的 `📌` 釘選，再回到終端追問該句。

---

### 4. 自訂術語表與主角名

點視窗上方 **`📖 術語`**，輸入 `原文 → 指定譯名`（例如把你的主角自訂名加進去避免被音譯，或修正某個專有名詞）按 Enter，會立刻寫入該遊戲的 `games\<game>\glossary.json` 並即時生效，點旁邊的 `↻ 重翻本句` 就能立即用新譯名重翻。

---

### 5. 結束翻譯

跟主 Agent 說「**翻譯任務結束**」，它會自動關閉 `GameTranslator.exe` 並結束翻譯子代理；所有對話紀錄都會保存在本機 `state\archives\*.jsonl`，下次開啟可隨時接續。

---

## 資料夾結構

```text
game_translator_skill/
├── install.ps1              # 一鍵安裝腳本（編譯＋註冊 Antigravity / Claude / MCP）
├── build.ps1                # 編譯 bin\GameTranslator.exe 與 bin\GtMcpBridge.exe
├── start_translator.bat     # 啟動伴隨視窗（提權遊戲請用系統管理員執行）
├── config/
│   └── backends.json        # 翻譯後端設定（Agent 子代理 / Ollama / Strata）
├── games/
│   └── <game>/              # 各遊戲專屬 profile.json、glossary.json、CLAUDE.md
├── prompts/                 # Antigravity 與 Claude Code 翻譯子代理提示詞
├── src/                     # C# 原始碼（WPF UI、WGC 擷取、OCR、偵測器、AgentGateway、MCP 橋接）
├── tools/                   # 離線偵測器測試與開發輔助腳本
├── SKILL.md                 # AI Agent 完整操作手冊
├── DETECTORS.md             # 遊戲偵測器開發與校準規範
└── state/                   # （不納入 git）本機執行期紀錄、截圖、視窗偏好、IPC 與 log
```

---

## 常見問題（FAQ）

- **畫面有對話但都沒反應？**
  1. 確認伴隨視窗左上角狀態為 `● 監控中`（不是 `○ 等待遊戲視窗` 或 `● 請選擇紀錄檔`）。
  2. 確認已安裝 Windows **日文 OCR**（可重跑 `install.ps1` 檢查輸出）。
  3. 遊戲若以系統管理員身分執行，請改用**系統管理員身分**啟動 `start_translator.bat`。
  4. 確認遊戲內**文字語言是日文**。
- **Antigravity 翻譯速度偏慢（>2 秒）？**
  - 確認有重新開啟 `agy`，並執行 `agy mcp list` 確認 `game-translator` 為 `enabled`。可查看 `state\ipc\gt_path.log`，正常走 MCP 會顯示 `path=mcp_gateway ps_ms=0`。
- **可以同時開 Antigravity 和 Claude Code 的翻譯子代理嗎？**
  - **不行**，兩邊會搶同一個 `state\ipc\inbox`，切換工具前請先停止另一邊。
- **本機紀錄與截圖會上傳嗎？**
  - 所有遊戲進度紀錄（`state\archives\`）、框選截圖（`state\snips\`）、除錯圖（`state\debug\`）與設定皆保存在本機 `state\` 資料夾，且已全部列在 `.gitignore` 中。
