# 原神 (Genshin Impact) — 劇情偵測器 Profile

通用偵測器設計原則見 [DETECTORS.md](../../DETECTORS.md)。

## 偵測器設計摘要（`GenshinImpactDetector`）
實作於 `src/Detectors.GenshinImpact.cs`，同時相容 PC 鍵鼠與手把介面（不依賴左上角按鈕）：
- **一般劇情對話與 CG 字幕**：動態搜尋底部置中亮金色話者名稱（`#FFC300`，掃描範圍 `y = 0.70–0.84`，可同時涵蓋單行對白下移至 `y ~0.79–0.82` 與雙行對白 `y ~0.75–0.80`），偵測到話者時自動將 `DialogueRoi` 頂緣推至金色分隔線下方（`SpeakerRoi.Bottom + 0.008H`），底緣裁至 `0.922` 以避開底部手把提示「非表示」；若無話者則設 `SpeakerText = ""`（過場 CG 字幕）。
- **右側玩家選項（1–4 項）**：於對話成立時掃描右側半透明圓角選項列（`y = 0.44–0.785`、`choice_dark_max = 138` 以支援亮色場景地板），精準鎖定圓形對話圖示（`x = 0.664–0.688`、文字裁切起點 `0.688`），並以圖示寬高與底部（`y >= 0.68`）向上連續堆疊過濾誤判。
- **黑底置中過場旁白**：偵測全黑畫面與中央白字，輸出 `center:N|<sig>`、`SpeakerText = ""`。
- **測試樣本**：收錄於 `games/genshin_impact/samples/`（含 `manifest.json` 標註預期結果）。
