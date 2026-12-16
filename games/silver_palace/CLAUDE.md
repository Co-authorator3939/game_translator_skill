# 白銀之城 (Silver Palace / 白銀の城) — 劇情偵測器 Profile

通用偵測器設計原則見 [DETECTORS.md](../../DETECTORS.md)。

## 偵測器設計摘要（`SilverPalaceDetector`）
實作於 `src/Detectors.SilverPalace.cs`，針對《白銀之城》（UE5）實機日文 UI 校準：
- **底部行內話者對話／探索對話／搜查板與 Boss 過場字幕**：《白銀之城》將話者與對白合併顯示為行內格式（如「`フギン・銀枠: じゃあ、手分けしよう。`」），因此偵測器設 `SpeakerText = ""`，並於就地正規化 OCR 遮罩時同時保留金色話者前綴與白色台詞，避免從句中誤切。在明亮街道場景（`avgLuma > 84`）下以中央文字占比優勢過濾戰鬥耐力條與角色／狀態選單。
- **暗底教學／系統說明畫面**：偵測四周暗底覆蓋與 `y = 0.70–0.89` 置中說明文字，輸出 `tut:N|<sig>`。
- **黑底置中過場文本與右側選項列**：同時提供黑底置中旁白（`center:N|<sig>`）與右側深色選項按鈕偵測，可依後續版本實機需求於 `profile.json` 的 `detector_config` 微調。
