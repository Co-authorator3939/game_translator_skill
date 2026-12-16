# 崩壞：星穹鐵道 (Honkai: Star Rail) — 劇情偵測器 Profile

通用偵測器設計原則見 [DETECTORS.md](../../DETECTORS.md)。

## 偵測器設計摘要（`HonkaiStarRailDetector`）
實作於 `src/Detectors.HonkaiStarRail.cs`，參數可於 `profile.json` 的 `detector_config` 調整：
- **一般劇情對話與旁白／CG 字幕**：偵測底部 `y = 0.805–0.958` 帶暗描邊白字與筆劃密度（並以活躍列比例與平均亮度過濾戰鬥 HUD 與自由探索畫面）。若上方 `y = 0.735–0.802` 存在置中暖金／米色話者文字則切出 `SpeakerRoi`，否則設 `SpeakerText = ""`（旁白與過場字幕）。
- **右側玩家選項（1–4 項）**：支援深色半透明選項與游標懸停時的琥珀金色高亮底色，以左側白色圖示（箭頭／對話氣泡／離開門）為錨點，僅裁切圖示右側文字並就地轉為白底黑字；簽章僅編碼垂直位置，避免滑鼠移過高亮時重複送出 OCR。
- **黑底置中過場／世界觀文本**：偵測四周高黑度覆蓋與中央白字，輸出 `center:N|<sig>`、`SpeakerText = ""`。
