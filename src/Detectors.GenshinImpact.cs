using System;
using System.Collections.Generic;
using System.Drawing;

namespace GameTranslator
{
    // Genshin Impact (原神) Story, Cutscene & Top-Left Quest Guidance Detector.
    // Supports:
    //   1) Normal dialogue: dynamically locates centered bright gold speaker name (#FFC300, y ~0.74..0.84,
    //      handling 1-line, 2-line, and 3-line vertical shifts) + white centered subtitle below it,
    //      including ultra-short Japanese lines (e.g. うぅ…, ……) and bright boss-combat floors.
    //   2) Cutscene / CG subtitles without speaker name (SpeakerText = ""), with automatic horizontal
    //      expansion for wide CG lines carrying an inline gold speaker prefix (e.g. アナスターシャ：).
    //   3) Right-side rounded dark/translucent choice pills (1-5 options) anchored on the circular
    //      3-dot speech-bubble icon, using geometric fill/dot contrast and pill dark continuity.
    //   4) Black-screen centered narration text.
    //   5) Top-left exploration/combat quest guidance (gold Archon/world quest icon or cyan challenge icon
    //      below the minimap, covering single-line, long 22-char, and 7-row multi-objective stacks on both
    //      dark and bright snow/ivory backgrounds).
    //   6) Modal rejections: Dialogue History backlog, dark yellow-highlight tutorial, and focus-hint modal.
    // Works on both PC keyboard/mouse and controller UI layouts across 720p/1080p/1440p/4K.
    public class GenshinImpactDetector : IGameDetector
    {
        public DetectionSnapshot Analyze(Bitmap frame, GameProfile p)
        {
            var snap = new DetectionSnapshot();
            if (frame == null || frame.Width < 320 || frame.Height < 180) return snap;

            int W = frame.Width, H = frame.Height;
            int stride;
            byte[] buf = FastBitmapUtil.ExtractBgraBytes(frame, out stride);
            var edits = new List<KeyValuePair<Rectangle, bool[]>>();

            // 1) Black-screen centered narration
            if (p.Cfg("center_enabled", 1) >= 0.5 && DetectCenterNarration(buf, stride, W, H, p, snap, edits))
            {
                snap.BinarizeMasks = edits;
                return snap;
            }

            // 2) Bottom dialogue / CG subtitle
            DetectBottomDialogue(buf, stride, W, H, p, snap, edits);

            // 3) Right-side choice pills
            if (snap.HasDialogue || p.Cfg("choice_require_dialogue", 1) < 0.5)
                DetectChoices(buf, stride, W, H, p, snap, edits);

            // 4) Top-left exploration/combat quest objective tracker (when no story dialogue or choice prompt is active)
            if (!snap.HasDialogue && !snap.HasChoices && p.Cfg("quest_enabled", 1) >= 0.5)
                DetectTopLeftQuest(buf, stride, W, H, p, snap, edits);

            snap.BinarizeMasks = edits;
            return snap;
        }

        private static bool IsGenshinGold(byte[] buf, int stride, int x, int y)
        {
            int i = y * stride + x * 4;
            int b = buf[i], g = buf[i + 1], r = buf[i + 2];
            int l = (r * 77 + g * 150 + b * 29) >> 8;
            return r >= 195 && g >= 145 && b <= 115 && (r - b) >= 95 && (g - b) >= 50 && l >= 150;
        }

        private static bool IsQuestCyan(byte[] buf, int stride, int x, int y)
        {
            int i = y * stride + x * 4;
            int b = buf[i], g = buf[i + 1], r = buf[i + 2];
            int gbDiff = g - b;
            if (gbDiff < 0) gbDiff = -gbDiff;
            return b >= 165 && g >= 155 && r <= 120 && (b - r) >= 65 && (g - r) >= 55 && gbDiff <= 32;
        }

        private static bool DetectCenterNarration(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int bgMaxL = (int)p.Cfg("center_bg_max_luma", 30);
            double dTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.08), (int)(W * 0.92), (int)(H * 0.24), bgMaxL);
            double dBot = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.78), (int)(W * 0.92), (int)(H * 0.92), bgMaxL);
            double dLft = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.03), (int)(H * 0.24), (int)(W * 0.14), (int)(H * 0.78), bgMaxL);
            double dRgt = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.86), (int)(H * 0.24), (int)(W * 0.97), (int)(H * 0.78), bgMaxL);
            double outerDark = (dTop + dBot + dLft + dRgt) * 0.25;
            if (outerDark < p.Cfg("center_dark_cov", 0.94)) return false;

            double botLuma = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, (int)(W * 0.14), (int)(H * 0.81), (int)(W * 0.86), (int)(H * 0.95));
            if (botLuma > 18) return false;

            int zx0 = (int)(W * p.Cfg("center_x0", 0.12));
            int zx1 = (int)(W * p.Cfg("center_x1", 0.88));
            int zy0 = (int)(H * p.Cfg("center_y0", 0.24));
            int zy1 = (int)(H * p.Cfg("center_y1", 0.76));
            var roi = Rectangle.FromLTRB(zx0, zy0, zx1, zy1);
            int minL = (int)p.Cfg("center_text_min_luma", 165);
            int maxS = (int)p.Cfg("center_text_max_sat", 55);
            int cnt;
            bool[] mask = FastBitmapUtil.BuildMask(roi, (x, y) => FastBitmapUtil.Luma(buf, stride, x, y) >= minL && FastBitmapUtil.Sat(buf, stride, x, y) <= maxS, out cnt);
            double area = Math.Max(1.0, (roi.Width * roi.Height) / 4.0);
            double cov = cnt / area;
            if (cov < p.Cfg("center_text_min_cov", 0.002) || cov > p.Cfg("center_text_max_cov", 0.20)) return false;

            snap.HasDialogue = true;
            snap.DialogueRoi = roi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = "center:N|" + FastBitmapUtil.GridSig(mask, roi.Width, roi.Height, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(roi, mask));
            return true;
        }

        private static bool FindGoldSpeakerBand(byte[] buf, int stride, int W, int H, GameProfile p,
            out Rectangle spkRect)
        {
            spkRect = Rectangle.Empty;
            int sy0 = (int)(H * p.Cfg("spk_y0", 0.74));
            int sy1 = (int)(H * p.Cfg("spk_y1", 0.84));
            int sx0 = (int)(W * p.Cfg("spk_x0", 0.28));
            int sx1 = (int)(W * p.Cfg("spk_x1", 0.72));
            int stepX = Math.Max(1, (sx1 - sx0) / 360);

            int nRows = sy1 - sy0;
            if (nRows <= 4) return false;
            var rowGold = new int[nRows];
            var rowTrans = new int[nRows];
            var rowMinX = new int[nRows];
            var rowMaxX = new int[nRows];

            for (int r = 0; r < nRows; r++)
            {
                int y = sy0 + r;
                int gCnt = 0, trans = 0, lx = sx1, rx = sx0;
                bool prev = false;
                for (int x = sx0; x < sx1; x += stepX)
                {
                    bool g = IsGenshinGold(buf, stride, x, y);
                    if (g)
                    {
                        gCnt++;
                        if (x < lx) lx = x;
                        if (x > rx) rx = x;
                    }
                    if (g != prev) { trans++; prev = g; }
                }
                rowGold[r] = gCnt;
                rowTrans[r] = trans;
                rowMinX[r] = lx;
                rowMaxX[r] = rx;
            }

            int bestY0 = -1, bestY1 = -1, bestScore = 0, bestLx = sx1, bestRx = sx0;
            int minBandH = Math.Max(6, (int)(H * 0.012));
            int maxSpkH = Math.Max(minBandH + 6, (int)(H * 0.055));
            int rad = Math.Max(2, (int)Math.Round(H / 260.0));
            int i = 0;
            while (i < nRows)
            {
                if (!((rowTrans[i] >= 4 && rowGold[i] >= 3) || (rowTrans[i] >= 2 && rowGold[i] >= 8))) { i++; continue; }
                int s = i, e = i, gap = 0, score = 0, maxT = 0;
                while (i < nRows)
                {
                    if ((rowTrans[i] >= 4 && rowGold[i] >= 3) || (rowTrans[i] >= 2 && rowGold[i] >= 8))
                    {
                        gap = 0; e = i;
                        score += rowTrans[i];
                        if (rowTrans[i] > maxT) maxT = rowTrans[i];
                    }
                    else
                    {
                        gap++;
                        if (gap > Math.Max(3, H / 180)) break;
                    }
                    i++;
                }
                int bh = e - s + 1;
                if (bh < minBandH || maxT < 6) continue;
                int effS = bh > maxSpkH ? (e - maxSpkH + 1) : s;
                int lx = sx1, rx = sx0;
                for (int r = effS; r <= e; r++)
                {
                    if (rowGold[r] >= 3)
                    {
                        if (rowMinX[r] < lx) lx = rowMinX[r];
                        if (rowMaxX[r] > rx) rx = rowMaxX[r];
                    }
                }
                int bw = rx - lx;
                if (bw < W * 0.010 || bw > W * 0.32) continue;
                int cx = (lx + rx) / 2;
                if (Math.Abs(cx - W / 2) > W * 0.14) continue;

                // Reject fragmented gold regions (e.g. multiple yellow-highlighted phrases in a tutorial paragraph)
                // by ensuring no wide empty gap splits the gold span horizontally.
                int candY0 = sy0 + effS;
                int candY1 = sy0 + e + 1;
                int maxInternalGap = 0, curGap = 0;
                int gStep = Math.Max(1, W / 1280);
                for (int x = lx; x <= rx; x += gStep)
                {
                    bool colHasGold = false;
                    for (int y = candY0; y < candY1; y++)
                    {
                        if (IsGenshinGold(buf, stride, x, y)) { colHasGold = true; break; }
                    }
                    if (!colHasGold)
                    {
                        curGap += gStep;
                        if (curGap > maxInternalGap) maxInternalGap = curGap;
                    }
                    else
                    {
                        curGap = 0;
                    }
                }
                if (maxInternalGap > W * 0.038) continue;

                // Reject tutorial/body rows where gold highlight text is interleaved inline with white text.
                int wx0 = (int)(W * 0.16), wx1 = (int)(W * 0.84);
                int wStepX = Math.Max(1, (wx1 - wx0) / 400);
                int wStepY = Math.Max(1, (candY1 - candY0) / 16);
                int maxInlineWhiteTr = 0;
                for (int y = candY0; y < candY1; y += wStepY)
                {
                    int wtr = 0;
                    bool prevW = false;
                    for (int x = wx0; x < wx1; x += wStepX)
                    {
                        bool ew = FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, 185, 52, 135, rad);
                        if (ew != prevW) { wtr++; prevW = ew; }
                    }
                    if (wtr > maxInlineWhiteTr) maxInlineWhiteTr = wtr;
                }
                if (maxInlineWhiteTr >= 18) continue;

                if (bestY0 < 0 || (sy0 + e) > bestY1 || score > bestScore * 2)
                {
                    bestScore = score;
                    bestY0 = candY0;
                    bestY1 = candY1;
                    bestLx = lx;
                    bestRx = rx;
                }
            }

            if (bestY0 < 0) return false;
            int padX = Math.Max(6, (int)(W * 0.012));
            int padY = Math.Max(3, (int)(H * 0.005));
            spkRect = Rectangle.FromLTRB(
                FastBitmapUtil.Clamp(bestLx - padX, 0, W),
                FastBitmapUtil.Clamp(bestY0 - padY, 0, H),
                FastBitmapUtil.Clamp(bestRx + padX, 0, W),
                FastBitmapUtil.Clamp(bestY1 + padY, 0, H));
            return true;
        }

        private static void DetectBottomDialogue(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            Rectangle foundSpk;
            bool hasSpk = FindGoldSpeakerBand(buf, stride, W, H, p, out foundSpk);

            int dx0 = (int)(W * p.Cfg("text_x0", 0.14));
            int dx1 = (int)(W * p.Cfg("text_x1", 0.86));
            int dy0 = (int)(H * p.Cfg("text_y0", 0.805));
            int dy1 = (int)(H * (hasSpk ? p.Cfg("text_y1", 0.938) : p.Cfg("text_cg_y1", 0.955)));
            // Anchor DialogueRoi cleanly below the gold speaker divider for both lower 1-line speakers (y ~0.80-0.82)
            // and higher combat-HUD speakers (e.g. y ~0.75-0.78).
            if (hasSpk && foundSpk.Bottom < (int)(H * 0.86))
            {
                int belowSpk = foundSpk.Bottom + (int)(H * 0.008);
                if (belowSpk > dy0)
                    dy0 = belowSpk;
                else if (foundSpk.Bottom < (int)(H * 0.790))
                    dy0 = Math.Max((int)(H * 0.790), belowSpk);
            }
            var dlgRect = Rectangle.FromLTRB(dx0, dy0, dx1, dy1);
            if (dlgRect.Height < Math.Max(12, (int)(H * 0.020))) return;

            double avgLuma = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, dx0, dy0, dx1, dy1);
            double maxAvgL = hasSpk ? p.Cfg("bottom_max_avg_luma_with_spk", 220) : p.Cfg("bottom_max_avg_luma", 140);
            if (avgLuma > maxAvgL) return;

            int rad = Math.Max(2, (int)Math.Round(H / 260.0));
            int minL = (int)p.Cfg("text_min_luma", 185);
            int maxS = (int)p.Cfg("text_max_sat", 52);
            int darkNb = (int)p.Cfg("text_edge_dark_max", 142);
            int dlgCnt;
            bool[] dlgMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, dlgRect, minL, maxS, darkNb, rad, out dlgCnt);

            int rw = dlgRect.Width, rh = dlgRect.Height;
            double area = Math.Max(1.0, (rw * rh) / 4.0);
            double edgCov = dlgCnt / area;
            double minCov = hasSpk ? p.Cfg("text_min_cov_with_spk", 0.0008) : p.Cfg("text_min_cov", 0.008);
            if (edgCov < minCov || edgCov > p.Cfg("text_max_cov", 0.22)) return;

            int stepX = Math.Max(1, rw / 500);
            int rowTrCutoff = hasSpk ? 4 : 8;
            int transRows = 0, maxRowTrans = 0;
            for (int y = 0; y < rh; y++)
            {
                int off = y * rw;
                int tr = 0; bool prev = false;
                for (int x = 0; x < rw; x += stepX)
                {
                    bool v = dlgMask[off + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr > maxRowTrans) maxRowTrans = tr;
                if (tr >= rowTrCutoff) transRows++;
            }

            int minMaxTr = hasSpk ? (int)p.Cfg("text_min_max_trans_with_spk", 8) : (int)p.Cfg("text_min_max_trans", 32);
            int minTrRows = hasSpk
                ? Math.Max(2, (int)Math.Round(H * p.Cfg("text_min_trans_rows_frac_with_spk", 0.004)))
                : Math.Max(6, (int)Math.Round(H * p.Cfg("text_min_trans_rows_frac", 0.014)));
            if (maxRowTrans < minMaxTr || transRows < minTrRows) return;

            // Reject full-screen UI modals when no valid gold speaker is anchored
            if (!hasSpk)
            {
                if (IsBacklogHistoryModal(buf, stride, W, H)) return;
                if (IsFocusHintModal(buf, stride, W, H)) return;
                if (IsDarkTutorialYellowModal(buf, stride, W, H)) return;
            }

            string spkSig = "N";
            int spkCnt = 0;
            if (hasSpk)
            {
                bool[] spkMask = FastBitmapUtil.BuildMask(foundSpk, (x, y) => IsGenshinGold(buf, stride, x, y), out spkCnt);
                snap.SpeakerRoi = foundSpk;
                spkSig = FastBitmapUtil.StableGridSig(spkMask, foundSpk.Width, foundSpk.Height, 8, 1);
                edits.Add(new KeyValuePair<Rectangle, bool[]>(foundSpk, spkMask));
            }
            else
            {
                snap.SpeakerText = "";
            }

            int isoMinTr = hasSpk ? 4 : 6;
            int cleanCnt;
            Rectangle tightLocal = FastBitmapUtil.IsolateSubtitleText(dlgMask, rw, rh, isoMinTr, out cleanCnt);

            // For wide speakerless CG subtitles (e.g. inline gold speaker prefix "アナスターシャ：" + wide white line),
            // expand horizontally when text touches near dx0/dx1 or gold inline speaker sits just left of dx0.
            if (!hasSpk)
            {
                int edgeTol = Math.Max(8, (int)(W * 0.04));
                bool touchesEdge = tightLocal.Left < edgeTol || (rw - tightLocal.Right) < edgeTol;
                if (touchesEdge)
                {
                    int expX0 = FastBitmapUtil.Clamp((int)(W * p.Cfg("text_wide_x0", 0.03)), 0, W - 2);
                    int expX1 = FastBitmapUtil.Clamp((int)(W * p.Cfg("text_wide_x1", 0.97)), expX0 + 1, W);
                    var expRect = Rectangle.FromLTRB(expX0, dy0, expX1, dy1);
                    int expCnt;
                    bool[] expMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, expRect, minL, maxS, darkNb, rad, out expCnt);
                    int erw = expRect.Width, erh = expRect.Height;
                    // Also include inline gold speaker pixels inside the subtitle vertical span
                    int subY0 = FastBitmapUtil.Clamp(tightLocal.Top - Math.Max(4, (int)(H * 0.008)), 0, erh);
                    int subY1 = FastBitmapUtil.Clamp(tightLocal.Bottom + Math.Max(4, (int)(H * 0.008)), 0, erh);
                    for (int y = subY0; y < subY1; y++)
                    {
                        int py = expRect.Top + y;
                        int mRow = y * erw;
                        for (int x = 0; x < erw; x++)
                        {
                            if (!expMask[mRow + x] && IsGenshinGold(buf, stride, expRect.Left + x, py))
                                expMask[mRow + x] = true;
                        }
                    }
                    int expCleanCnt;
                    Rectangle expTight = FastBitmapUtil.IsolateSubtitleText(expMask, erw, erh, isoMinTr, out expCleanCnt);
                    dlgRect = expRect;
                    dlgMask = expMask;
                    rw = erw;
                    rh = erh;
                    tightLocal = expTight;
                    cleanCnt = expCleanCnt;
                }
            }

            var tightRoi = new Rectangle(dlgRect.Left + tightLocal.Left, dlgRect.Top + tightLocal.Top, tightLocal.Width, tightLocal.Height);
            bool[] tightMask = FastBitmapUtil.CropMask(dlgMask, rw, tightLocal);

            snap.HasDialogue = true;
            snap.DialogueRoi = tightRoi;
            snap.DialogueWhiteCount = cleanCnt;
            snap.DialogueSignature = spkSig + "|" + FastBitmapUtil.StableGridSig(dlgMask, rw, rh, 32, 6);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(tightRoi, tightMask));
        }

        private static bool IsBacklogHistoryModal(byte[] buf, int stride, int W, int H)
        {
            int ux0 = (int)(W * 0.14), ux1 = (int)(W * 0.86);
            int uy0 = (int)(H * 0.18), uy1 = (int)(H * 0.72);
            double darkFrac = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, ux0, uy0, ux1, uy1, 75);
            if (darkFrac < 0.80) return false;

            int textRows = 0;
            int stepY = Math.Max(1, (uy1 - uy0) / 220);
            int stepX = Math.Max(2, (ux1 - ux0) / 480);
            int sampledRows = 0;
            for (int y = uy0; y < uy1; y += stepY)
            {
                sampledRows++;
                int tr = 0;
                bool prev = false;
                for (int x = ux0; x < ux1; x += stepX)
                {
                    bool w = FastBitmapUtil.Luma(buf, stride, x, y) >= 175 && FastBitmapUtil.Sat(buf, stride, x, y) <= 55;
                    if (w != prev) { tr++; prev = w; }
                }
                if (tr >= 16) textRows++;
            }
            return sampledRows > 0 && ((double)textRows / sampledRows) >= 0.30;
        }

        private static bool IsFocusHintModal(byte[] buf, int stride, int W, int H)
        {
            // Focus/difficulty hint modal has a full-screen dark dimmed overlay + solid bright cream/white
            // bottom button bar spanning both far-left and far-right edges at y ~0.86..0.91.
            double dTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.04), (int)(W * 0.92), (int)(H * 0.20), 65);
            double dMid = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.14), (int)(H * 0.18), (int)(W * 0.86), (int)(H * 0.72), 75);
            if (dTop < 0.80 || dMid < 0.75) return false;

            double lBright = 1.0 - FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.02), (int)(H * 0.86), (int)(W * 0.28), (int)(H * 0.91), 199);
            double rBright = 1.0 - FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.72), (int)(H * 0.86), (int)(W * 0.98), (int)(H * 0.91), 199);
            return lBright >= 0.70 && rBright >= 0.70;
        }

        private static bool IsDarkTutorialYellowModal(byte[] buf, int stride, int W, int H)
        {
            // Dark strategy/combat tutorial modal has pitch-dark outer margins + multi-line bottom text
            // containing yellow-highlighted terms mixed inline with white text on the same rows.
            double dTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.04), (int)(W * 0.92), (int)(H * 0.20), 65);
            double dLft = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.02), (int)(H * 0.12), (int)(W * 0.24), (int)(H * 0.76), 65);
            double dRgt = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.76), (int)(H * 0.12), (int)(W * 0.98), (int)(H * 0.76), 65);
            if (dTop < 0.85 || dLft < 0.85 || dRgt < 0.85) return false;

            int tx0 = (int)(W * 0.18), tx1 = (int)(W * 0.82);
            int ty0 = (int)(H * 0.72), ty1 = (int)(H * 0.92);
            int stepY = Math.Max(1, (ty1 - ty0) / 80);
            int stepX = Math.Max(1, (tx1 - tx0) / 400);
            int mixedRows = 0;
            for (int y = ty0; y < ty1; y += stepY)
            {
                int gCnt = 0, wTr = 0;
                bool prevW = false;
                for (int x = tx0; x < tx1; x += stepX)
                {
                    if (IsGenshinGold(buf, stride, x, y)) gCnt++;
                    bool w = FastBitmapUtil.Luma(buf, stride, x, y) >= 185 && FastBitmapUtil.Sat(buf, stride, x, y) <= 52;
                    if (w != prevW) { wTr++; prevW = w; }
                }
                if (gCnt >= 3 && wTr >= 16) mixedRows++;
            }
            return mixedRows >= 6;
        }

        private static void DetectTopLeftQuest(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            // 1) Locate gold Archon/world quest icon or cyan challenge icon below the minimap
            int ix0 = FastBitmapUtil.Clamp((int)(W * p.Cfg("quest_icon_x0", 0.018)), 0, W - 1);
            int ix1 = FastBitmapUtil.Clamp((int)(W * p.Cfg("quest_icon_x1", 0.044)), ix0 + 1, W);
            int iy0 = FastBitmapUtil.Clamp((int)(H * p.Cfg("quest_icon_y0", 0.212)), 0, H - 1);
            int iy1 = FastBitmapUtil.Clamp((int)(H * p.Cfg("quest_icon_y1", 0.258)), iy0 + 1, H);

            int goldPx = 0, cyanPx = 0, totPx = 0;
            int gMinX = ix1, gMaxX = ix0, gMinY = iy1, gMaxY = iy0;
            int cMinX = ix1, cMaxX = ix0, cMinY = iy1, cMaxY = iy0;
            for (int y = iy0; y < iy1; y++)
            {
                for (int x = ix0; x < ix1; x++)
                {
                    totPx++;
                    if (IsGenshinGold(buf, stride, x, y))
                    {
                        goldPx++;
                        if (x < gMinX) gMinX = x;
                        if (x > gMaxX) gMaxX = x;
                        if (y < gMinY) gMinY = y;
                        if (y > gMaxY) gMaxY = y;
                    }
                    else if (IsQuestCyan(buf, stride, x, y))
                    {
                        cyanPx++;
                        if (x < cMinX) cMinX = x;
                        if (x > cMaxX) cMaxX = x;
                        if (y < cMinY) cMinY = y;
                        if (y > cMaxY) cMaxY = y;
                    }
                }
            }

            if (totPx <= 0) return;
            double goldCov = (double)goldPx / totPx;
            double cyanCov = (double)cyanPx / totPx;
            double minIconCov = p.Cfg("quest_icon_min_cov", 0.04);
            double maxGoldCov = p.Cfg("quest_icon_max_cov", 0.55);
            double maxCyanCov = p.Cfg("quest_cyan_max_cov", 0.45);

            bool isGoldIcon = goldCov >= minIconCov && goldCov <= maxGoldCov;
            bool isCyanIcon = !isGoldIcon && cyanCov >= minIconCov && cyanCov <= maxCyanCov;
            if (!isGoldIcon && !isCyanIcon) return;

            int icX0 = isGoldIcon ? gMinX : cMinX;
            int icX1 = (isGoldIcon ? gMaxX : cMaxX) + 1;
            int icY0 = isGoldIcon ? gMinY : cMinY;
            int icY1 = (isGoldIcon ? gMaxY : cMaxY) + 1;

            // 2) Scan top-left quest text block (handles both dark indoor and bright snow/ivory walls)
            int qx0 = FastBitmapUtil.Clamp((int)(W * p.Cfg("quest_x0", 0.024)), 0, W - 1);
            int qx1 = FastBitmapUtil.Clamp((int)(W * p.Cfg("quest_x1", 0.295)), qx0 + 1, W);
            int qy0 = FastBitmapUtil.Clamp(Math.Max((int)(H * p.Cfg("quest_y0", 0.218)), icY0 - (int)(H * 0.008)), 0, H - 1);
            int qy1 = FastBitmapUtil.Clamp((int)(H * p.Cfg("quest_y1", 0.468)), qy0 + 1, H);
            var scanRect = Rectangle.FromLTRB(qx0, qy0, qx1, qy1);
            int rw = scanRect.Width, rh = scanRect.Height;
            if (rw < 20 || rh < 12) return;

            int rad = Math.Max(2, (int)Math.Round(H / 260.0));
            int minL = (int)p.Cfg("quest_text_min_luma", 185);
            int maxS = (int)p.Cfg("quest_text_max_sat", 55);
            int darkNb = (int)p.Cfg("quest_text_edge_dark_max", 145);
            int qCnt;
            bool[] qMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, scanRect, minL, maxS, darkNb, rad, out qCnt);

            // Include gold/cyan secondary quest lines (e.g. "[V]押して追跡", "48m", "高所 13m", "[P] 挑戦を中断する")
            // while masking out the quest icon itself so it does not count as text.
            int icPad = Math.Max(2, H / 400);
            int icMaskX0 = FastBitmapUtil.Clamp(icX0 - qx0 - icPad, 0, rw);
            int icMaskX1 = FastBitmapUtil.Clamp(icX1 - qx0 + icPad, 0, rw);
            int icMaskY0 = FastBitmapUtil.Clamp(icY0 - qy0 - icPad, 0, rh);
            int icMaskY1 = FastBitmapUtil.Clamp(icY1 - qy0 + icPad, 0, rh);

            for (int y = 0; y < rh; y++)
            {
                int py = qy0 + y;
                int rowOff = y * rw;
                bool inIconY = (y >= icMaskY0 && y < icMaskY1);
                for (int x = 0; x < rw; x++)
                {
                    if (inIconY && x >= icMaskX0 && x < icMaskX1)
                    {
                        qMask[rowOff + x] = false;
                        continue;
                    }
                    if (!qMask[rowOff + x])
                    {
                        int px = qx0 + x;
                        if (IsGenshinGold(buf, stride, px, py) || IsQuestCyan(buf, stride, px, py))
                            qMask[rowOff + x] = true;
                    }
                }
            }

            // 3) Per-row left-aligned text run extraction:
            //    Quest lines start immediately right of the icon (x ~0.039..0.075); walking rightward with
            //    a horizontal gap cutoff prevents unrelated right-side scenery (e.g. lamps) from merging,
            //    while keeping ◇ sub-objective bullets (x ~0.026..0.038) on rows that have valid text.
            int textAncX0 = FastBitmapUtil.Clamp((int)(W * 0.039) - qx0, 0, rw - 1);
            int textAncX1 = FastBitmapUtil.Clamp((int)(W * 0.075) - qx0, textAncX0 + 1, rw);
            int maxHGap = Math.Max(10, (int)(W * 0.025));
            int stepX = Math.Max(1, rw / 260);

            var rowOk = new bool[rh];
            var rowLx = new int[rh];
            var rowRx = new int[rh];
            var rowTr = new int[rh];

            for (int y = 0; y < rh; y++)
            {
                int off = y * rw;
                int startX = -1;
                for (int x = textAncX0; x < textAncX1; x++)
                {
                    if (qMask[off + x]) { startX = x; break; }
                }
                if (startX < 0) continue;

                int lastX = startX, gap = 0;
                for (int x = startX; x < rw; x++)
                {
                    if (qMask[off + x])
                    {
                        lastX = x;
                        gap = 0;
                    }
                    else
                    {
                        gap++;
                        if (gap > maxHGap) break;
                    }
                }

                int tr = 0;
                bool prev = false;
                for (int x = startX; x <= lastX; x += stepX)
                {
                    bool v = qMask[off + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (prev) tr++;

                rowTr[y] = tr;
                if (tr >= 4)
                {
                    rowOk[y] = true;
                    int lx = startX;
                    // Below the icon, include ◇ sub-objective markers sitting just left of textAncX0
                    if ((qy0 + y) > icY1 + 2)
                    {
                        for (int x = 0; x < textAncX0; x++)
                        {
                            if (qMask[off + x]) { lx = x; break; }
                        }
                    }
                    rowLx[y] = lx;
                    rowRx[y] = lastX;
                }
            }

            // 4) Walk vertically downward from the title band beside the icon, stopping at the first wide gap
            int titleMaxY = icY1 + (int)(H * 0.015);
            int startY = -1;
            for (int y = 0; y < rh; y++)
            {
                if (rowOk[y] && (qy0 + y) <= titleMaxY) { startY = y; break; }
            }
            if (startY < 0) return;

            int maxVGap = Math.Max(8, (int)(H * 0.028));
            int lastY = startY, vGap = 0;
            for (int y = startY; y < rh; y++)
            {
                if (rowOk[y])
                {
                    lastY = y;
                    vGap = 0;
                }
                else
                {
                    vGap++;
                    if (vGap > maxVGap) break;
                }
            }

            int maxRowTrans = 0, transRows = 0, titleRows = 0;
            int minX = rw, maxX = -1;
            for (int y = startY; y <= lastY; y++)
            {
                if (!rowOk[y]) continue;
                transRows++;
                if ((qy0 + y) <= titleMaxY) titleRows++;
                if (rowTr[y] > maxRowTrans) maxRowTrans = rowTr[y];
                if (rowLx[y] < minX) minX = rowLx[y];
                if (rowRx[y] > maxX) maxX = rowRx[y];
            }

            int minMaxTr = (int)p.Cfg("quest_min_max_trans", 12);
            int minTrRows = Math.Max(4, (int)Math.Round(H * p.Cfg("quest_min_trans_rows_frac", 0.008)));
            int minTitleRows = Math.Max(3, (int)Math.Round(H * 0.004));
            if (maxRowTrans < minMaxTr || transRows < minTrRows || titleRows < minTitleRows || maxX < minX)
                return;

            // Zero out non-active mask regions outside the isolated quest block so scenery cannot pollute signatures
            int cleanCnt = 0;
            for (int y = 0; y < rh; y++)
            {
                int off = y * rw;
                if (y < startY || y > lastY || !rowOk[y])
                {
                    Array.Clear(qMask, off, rw);
                    continue;
                }
                int lx = rowLx[y], rx = rowRx[y];
                if (lx > 0) Array.Clear(qMask, off, lx);
                if (rx + 1 < rw) Array.Clear(qMask, off + rx + 1, rw - (rx + 1));
                for (int x = lx; x <= rx; x++)
                {
                    if (qMask[off + x] && ((x | y) & 1) == 0) cleanCnt++;
                }
            }

            int padX = Math.Max(6, (int)(W * 0.006));
            int padY = Math.Max(4, (int)(H * 0.006));
            int cx0 = Math.Max(0, minX - padX);
            int cy0 = Math.Max(0, startY - padY);
            int cx1 = Math.Min(rw, maxX + 1 + padX);
            int cy1 = Math.Min(rh, lastY + 1 + padY);
            var tightLocal = Rectangle.FromLTRB(cx0, cy0, cx1, cy1);
            var tightRoi = new Rectangle(scanRect.Left + tightLocal.Left, scanRect.Top + tightLocal.Top, tightLocal.Width, tightLocal.Height);
            bool[] tightMask = FastBitmapUtil.CropMask(qMask, rw, tightLocal);

            snap.HasDialogue = true;
            snap.SpeakerText = "";
            snap.DialogueRoi = tightRoi;
            snap.DialogueWhiteCount = cleanCnt;
            snap.DialogueSignature = "quest:N|" + FastBitmapUtil.StableGridSig(tightMask, tightRoi.Width, tightRoi.Height, 24, 6);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(tightRoi, tightMask));
        }

        private static void DetectChoices(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int y0 = (int)(H * p.Cfg("choice_y0", 0.44));
            int y1 = (int)(H * p.Cfg("choice_y1", 0.785));
            int iconX0 = (int)(W * p.Cfg("choice_icon_x0", 0.667));
            int iconX1 = (int)(W * p.Cfg("choice_icon_x1", 0.688));
            int bgX0 = (int)(W * p.Cfg("choice_bg_x0", 0.695));
            int bgX1 = (int)(W * p.Cfg("choice_bg_x1", 0.845));
            int cropX0 = (int)(W * p.Cfg("choice_crop_x0", 0.688));
            int cropX1 = (int)(W * p.Cfg("choice_crop_x1", 0.945));
            int darkMax = (int)p.Cfg("choice_dark_max", 148);

            int nRows = y1 - y0;
            if (nRows <= 10) return;

            var isPillRow = new bool[nRows];
            int bgStep = Math.Max(2, (bgX1 - bgX0) / 80);
            for (int r = 0; r < nRows; r++)
            {
                int y = y0 + r;
                int dark = 0, tot = 0;
                for (int x = bgX0; x < bgX1; x += bgStep)
                {
                    tot++;
                    if (FastBitmapUtil.Luma(buf, stride, x, y) <= darkMax) dark++;
                }
                // Threshold 0.28 keeps middle rows of translucent pills alive even when dense white JP text
                // covers ~40-50% of the row, while still blocking bright white backgrounds (dark ~0.00..0.18).
                if (tot > 0 && (double)dark / tot >= 0.28) isPillRow[r] = true;
            }

            var iconRow = new bool[nRows];
            var iconMinX = new int[nRows];
            var iconMaxX = new int[nRows];
            int iconMinWhite = Math.Max(5, (iconX1 - iconX0) * 2 / 9);
            for (int r = 0; r < nRows; r++)
            {
                iconMinX[r] = iconX1;
                iconMaxX[r] = iconX0;
                if (!isPillRow[r]) continue;
                int y = y0 + r;
                int wCnt = 0;
                for (int x = iconX0; x < iconX1; x++)
                {
                    if (FastBitmapUtil.Luma(buf, stride, x, y) >= 180 && FastBitmapUtil.Sat(buf, stride, x, y) <= 58)
                    {
                        wCnt++;
                        if (x < iconMinX[r]) iconMinX[r] = x;
                        if (x > iconMaxX[r]) iconMaxX[r] = x;
                    }
                }
                if (wCnt >= iconMinWhite) iconRow[r] = true;
            }

            var rects = new List<Rectangle>();
            var sigParts = new List<string>();
            var candEdits = new List<KeyValuePair<Rectangle, bool[]>>();
            int minIconH = Math.Max(5, (int)(H * 0.014));
            int maxIconH = Math.Max(minIconH + 8, (int)(H * 0.036));
            int minIconW = Math.Max(6, (int)(W * 0.011));
            int rad = Math.Max(2, (int)Math.Round(H / 260.0));
            int minTrRows = Math.Max(3, (int)(H * 0.005));
            int i = 0;
            while (i < nRows)
            {
                if (!iconRow[i]) { i++; continue; }
                int s = i, e = i, gap = 0;
                int lx = iconX1, rx = iconX0;
                while (i < nRows)
                {
                    if (iconRow[i])
                    {
                        gap = 0; e = i;
                        if (iconMinX[i] < lx) lx = iconMinX[i];
                        if (iconMaxX[i] > rx) rx = iconMaxX[i];
                    }
                    else { gap++; if (gap > Math.Max(2, H / 180)) break; }
                    i++;
                }
                int ih = e - s + 1;
                int iw = rx - lx + 1;
                if (ih < minIconH || ih > maxIconH || iw < minIconW) continue;

                // 1) Geometric white fill of the circular speech-bubble icon (true icons ~0.72..0.80;
                //    rejects sparse bright clothing/railing FPs ~0.30..0.46 and solid glare bars >0.88).
                int icWhite = 0, icTot = ih * iw;
                for (int yy = y0 + s; yy <= y0 + e; yy++)
                {
                    for (int xx = lx; xx <= rx; xx++)
                    {
                        if (FastBitmapUtil.Luma(buf, stride, xx, yy) >= 180 && FastBitmapUtil.Sat(buf, stride, xx, yy) <= 58)
                            icWhite++;
                    }
                }
                double icFill = icTot > 0 ? (double)icWhite / icTot : 0;
                if (icFill < 0.58 || icFill > 0.88) continue;

                // 2) Speech-bubble 3-dot interior contrast: the 3 dark dots across the middle of the white bubble
                //    produce >= 4 horizontal luma transitions (typically 6), rejecting flat white background gaps.
                int midR0 = y0 + s + (int)(ih * 0.28);
                int midR1 = y0 + s + Math.Max((int)(ih * 0.28) + 1, (int)(ih * 0.72));
                int icStepX = Math.Max(1, iw / 40);
                int icMaxTr = 0;
                for (int yy = midR0; yy < midR1; yy++)
                {
                    int tr = 0;
                    bool prevW = FastBitmapUtil.Luma(buf, stride, lx, yy) >= 170;
                    for (int xx = lx + icStepX; xx <= rx; xx += icStepX)
                    {
                        bool curW = FastBitmapUtil.Luma(buf, stride, xx, yy) >= 170;
                        if (curW != prevW) { tr++; prevW = curW; }
                    }
                    if (tr > icMaxTr) icMaxTr = tr;
                }
                if (icMaxTr < 4) continue;

                int bandTop = y0 + Math.Max(0, s - (int)(H * 0.014));
                int bandBot = y0 + Math.Min(nRows - 1, e + (int)(H * 0.016)) + 1;
                if (rects.Count > 0 && bandTop < rects[rects.Count - 1].Bottom + 2)
                    bandTop = rects[rects.Count - 1].Bottom + 2;
                if (bandBot - bandTop < minIconH) continue;

                // 3) Dark pill cap surrounding the icon + dark continuity across the opaque left-to-mid pill body
                if (FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, iconX0, bandTop, iconX1, bandBot, darkMax) < 0.35) continue;
                if (FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, bgX0, bandTop, bgX1, bandBot, darkMax) < 0.42) continue;

                var rect = Rectangle.FromLTRB(cropX0, bandTop, cropX1, bandBot);
                int tCnt;
                bool[] mask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, rect, 175, 58, darkMax, rad, out tCnt);

                // 4) Resolution-normalized, short-JP-safe text presence check strictly inside the icon's vertical span
                //    so downward padding (+0.016*H) cannot borrow text from a choice pill below.
                int checkY0 = Math.Max(0, (y0 + s) - rect.Top);
                int checkY1 = Math.Min(rect.Height, (y0 + e + 1) - rect.Top);
                int stepX = Math.Max(1, rect.Width / 240);
                int trRows = 0, maxTr = 0;
                for (int yy = checkY0; yy < checkY1; yy++)
                {
                    int tr = 0; bool prev = false; int off = yy * rect.Width;
                    for (int xx = 0; xx < rect.Width; xx += stepX)
                    {
                        bool v = mask[off + xx];
                        if (v != prev) { tr++; prev = v; }
                    }
                    if (tr > maxTr) maxTr = tr;
                    if (tr >= 4) trRows++;
                }
                if (maxTr < 6 || trRows < minTrRows) continue;

                rects.Add(rect);
                sigParts.Add(string.Format("{0}:{1}", bandTop * 50 / H, (bandBot - bandTop) * 50 / H));
                candEdits.Add(new KeyValuePair<Rectangle, bool[]>(rect, mask));
            }

            // Keep only choices forming a contiguous bottom-anchored stack (Genshin options stack upward from y ~0.70-0.78).
            // Gap tolerance 0.065*H accommodates 2-line wrapped choices while rejecting unrelated upper-screen artifacts.
            if (rects.Count > 0 && rects[rects.Count - 1].Bottom < (int)(H * 0.68))
            {
                rects.Clear();
                sigParts.Clear();
                candEdits.Clear();
            }
            if (rects.Count > 1)
            {
                int keepFrom = rects.Count - 1;
                while (keepFrom > 0 && (rects[keepFrom].Top - rects[keepFrom - 1].Bottom) <= (int)(H * 0.065))
                    keepFrom--;
                if (keepFrom > 0)
                {
                    rects.RemoveRange(0, keepFrom);
                    sigParts.RemoveRange(0, keepFrom);
                    candEdits.RemoveRange(0, keepFrom);
                }
            }
            if (rects.Count > 0 && rects.Count <= (int)p.Cfg("choice_max_count", 5))
            {
                snap.HasChoices = true;
                snap.ChoiceRects = rects;
                snap.ChoicesSignature = string.Join("|", sigParts.ToArray());
                edits.AddRange(candEdits);
            }
        }
    }
}
