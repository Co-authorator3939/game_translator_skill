# 鳴潮 (Wuthering Waves) — 主線劇情 Profile

通用偵測器設計原則見 [DETECTORS.md](../../DETECTORS.md)。

## UI 分離與共用術語架構
鳴潮本體（`Client-Win64-Shipping`）內不同玩法的對話 UI 差異極大，因此拆成獨立 Profile（各自獨立偵測器、ROI 與紀錄檔），透過 `"glossary_extends": "wuthering_waves"` 共用本資料夾的 `glossary.json`：
- **`wuthering_waves`（本資料夾）**：主線／伴星任務開放世界劇情（`WutheringWavesMainDetector`，實作於 `src/Detectors.WutheringWavesMain.cs`）。
- **`wuthering_waves_nameless_dream`**：3.8 視覺小說活動「第二索拉：未名之夢」（見 [../wuthering_waves_nameless_dream/CLAUDE.md](../wuthering_waves_nameless_dream/CLAUDE.md)）。

## 偵測器設計摘要（`WutheringWavesMainDetector`）
- **一般主線／行走劇情對話**：在 `y = 0.66–0.855` 動態定位置中金色話者名稱（同時相容 1.x 版底部版面、2.x 偏高版面與行走過場字幕），再於話者下方立即擷取帶暗邊白字對白，並將話者與對白就地正規化為白底黑字供 Windows OCR 辨識。
- **右側玩家選項（1–4 項）**：於對話成立時掃描右側 `y = 0.42–0.775` 的深色半透明選項列，以左側白色對話氣泡圖示為錨點，僅裁切圖示右側文字並以位置編碼簽章（游標移動不重複觸發）。
- **CG 黑邊字幕**：偵測上下電影黑邊（`y < 0.07`、`y > 0.92`），輸出 `cg:N|<sig>`、`SpeakerText = ""`。
- **黑底置中章節／過場大字**：偵測四周高黑度覆蓋與中央白字，輸出 `center:N|<sig>`、`SpeakerText = ""`。

## 術語分工
- 角色名與共通世界觀詞彙放本資料夾 `glossary.json`；活動限定詞彙放子活動 `glossary.json`（系統自動合併、子活動優先覆寫且即時熱重載）。
