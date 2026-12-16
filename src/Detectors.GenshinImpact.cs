using System;
using System.Collections.Generic;
using System.Drawing;

namespace GameTranslator
{
    // Genshin Impact (原神) Story & Cutscene Detector.
    // Supports:
    //   1) Normal dialogue: dynamically locates centered bright gold speaker name (#FFC300, y ~0.70..0.84,
    //      handling 1-line, 2-line, and 3-line vertical shifts) + white centered subtitle below it.
    //   2) Cutscene / CG subtitles without speaker name (SpeakerText = "").
    //   3) Right-side rounded dark/translucent choice pills (1-4 options) anchored on the circular speech-bubble icon.
    //   4) Black-screen centered narration text.
    // Works on both PC keyboard/mouse and controller UI layouts without relying on top-left HUD buttons.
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
            int i = 0;
            while (i < nRows)
            {
                if (rowTrans[i] < 4 || rowGold[i] < 3) { i++; continue; }
                int s = i, e = i, gap = 0, score = 0, maxT = 0;
                while (i < nRows)
                {
                    if (rowTrans[i] >= 4 && rowGold[i] >= 3)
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
                if (bw < W * 0.015 || bw > W * 0.44) continue;
                int cx = (lx + rx) / 2;
                if (Math.Abs(cx - W / 2) > W * 0.14) continue;

                if (bestY0 < 0 || (sy0 + e) > bestY1 || score > bestScore * 2)
                {
                    bestScore = score;
                    bestY0 = sy0 + effS;
                    bestY1 = sy0 + e + 1;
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
            int dy1 = (int)(H * p.Cfg("text_y1", 0.922));
            // For 1-line dialogue where the speaker name shifts down (e.g. y ~0.79-0.82), start DialogueRoi below the gold divider
            if (hasSpk && foundSpk.Bottom + (int)(H * 0.008) > dy0 && foundSpk.Bottom < (int)(H * 0.86))
                dy0 = foundSpk.Bottom + (int)(H * 0.008);
            var dlgRect = Rectangle.FromLTRB(dx0, dy0, dx1, dy1);
            if (dlgRect.Height < 16) return;

            double avgLuma = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, dx0, dy0, dx1, dy1);
            double maxAvgL = hasSpk ? p.Cfg("bottom_max_avg_luma_with_spk", 175) : p.Cfg("bottom_max_avg_luma", 140);
            if (avgLuma > maxAvgL) return;

            int rad = Math.Max(2, (int)Math.Round(H / 260.0));
            int minL = (int)p.Cfg("text_min_luma", 185);
            int maxS = (int)p.Cfg("text_max_sat", 52);
            int darkNb = (int)p.Cfg("text_edge_dark_max", 125);
            int dlgCnt;
            bool[] dlgMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, dlgRect, minL, maxS, darkNb, rad, out dlgCnt);

            int rw = dlgRect.Width, rh = dlgRect.Height;
            double area = Math.Max(1.0, (rw * rh) / 4.0);
            double edgCov = dlgCnt / area;
            double minCov = hasSpk ? p.Cfg("text_min_cov_with_spk", 0.004) : p.Cfg("text_min_cov", 0.008);
            if (edgCov < minCov || edgCov > p.Cfg("text_max_cov", 0.22)) return;

            int transRows = 0, maxRowTrans = 0;
            for (int y = 0; y < rh; y++)
            {
                int off = y * rw;
                int tr = 0; bool prev = false;
                for (int x = 0; x < rw; x += 2)
                {
                    bool v = dlgMask[off + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr > maxRowTrans) maxRowTrans = tr;
                if (tr >= 8) transRows++;
            }

            int minMaxTr = hasSpk ? (int)p.Cfg("text_min_max_trans_with_spk", 24) : (int)p.Cfg("text_min_max_trans", 40);
            int minTrRows = hasSpk ? (int)p.Cfg("text_min_trans_rows_with_spk", 8) : (int)p.Cfg("text_min_trans_rows", 10);
            if (maxRowTrans < minMaxTr || transRows < minTrRows) return;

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

            int cleanCnt;
            Rectangle tightLocal = FastBitmapUtil.IsolateSubtitleText(dlgMask, rw, rh, 6, out cleanCnt);
            var tightRoi = new Rectangle(dlgRect.Left + tightLocal.Left, dlgRect.Top + tightLocal.Top, tightLocal.Width, tightLocal.Height);
            bool[] tightMask = FastBitmapUtil.CropMask(dlgMask, rw, tightLocal);

            snap.HasDialogue = true;
            snap.DialogueRoi = tightRoi;
            snap.DialogueWhiteCount = cleanCnt;
            snap.DialogueSignature = spkSig + "|" + FastBitmapUtil.StableGridSig(dlgMask, rw, rh, 32, 6);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(tightRoi, tightMask));
        }

        private static void DetectChoices(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int y0 = (int)(H * p.Cfg("choice_y0", 0.44));
            int y1 = (int)(H * p.Cfg("choice_y1", 0.785));
            int iconX0 = (int)(W * p.Cfg("choice_icon_x0", 0.664));
            int iconX1 = (int)(W * p.Cfg("choice_icon_x1", 0.688));
            int bgX0 = (int)(W * p.Cfg("choice_bg_x0", 0.70));
            int bgX1 = (int)(W * p.Cfg("choice_bg_x1", 0.915));
            int cropX0 = (int)(W * p.Cfg("choice_crop_x0", 0.688));
            int cropX1 = (int)(W * p.Cfg("choice_crop_x1", 0.945));
            int darkMax = (int)p.Cfg("choice_dark_max", 138);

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
                if (tot > 0 && (double)dark / tot >= 0.52) isPillRow[r] = true;
            }

            var iconRow = new bool[nRows];
            var iconMinX = new int[nRows];
            var iconMaxX = new int[nRows];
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
                if (wCnt >= Math.Max(3, (iconX1 - iconX0) / 10)) iconRow[r] = true;
            }

            var rects = new List<Rectangle>();
            var sigParts = new List<string>();
            var candEdits = new List<KeyValuePair<Rectangle, bool[]>>();
            int minIconH = Math.Max(5, (int)(H * 0.014));
            int maxIconH = Math.Max(minIconH + 8, (int)(H * 0.036));
            int minIconW = Math.Max(6, (int)(W * 0.011));
            int rad = Math.Max(2, (int)Math.Round(H / 260.0));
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

                int bandTop = y0 + Math.Max(0, s - (int)(H * 0.014));
                int bandBot = y0 + Math.Min(nRows - 1, e + (int)(H * 0.016)) + 1;
                if (rects.Count > 0 && bandTop < rects[rects.Count - 1].Bottom + 2)
                    bandTop = rects[rects.Count - 1].Bottom + 2;
                if (bandBot - bandTop < minIconH) continue;

                var rect = Rectangle.FromLTRB(cropX0, bandTop, cropX1, bandBot);
                int tCnt;
                bool[] mask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, rect, 175, 58, 138, rad, out tCnt);

                int trRows = 0, maxTr = 0;
                for (int yy = 0; yy < rect.Height; yy++)
                {
                    int tr = 0; bool prev = false; int off = yy * rect.Width;
                    for (int xx = 0; xx < rect.Width; xx++)
                    {
                        bool v = mask[off + xx];
                        if (v != prev) { tr++; prev = v; }
                    }
                    if (tr > maxTr) maxTr = tr;
                    if (tr >= 6) trRows++;
                }
                if (maxTr < 8 || trRows < 4) continue;

                rects.Add(rect);
                sigParts.Add(string.Format("{0}:{1}", bandTop * 50 / H, (bandBot - bandTop) * 50 / H));
                candEdits.Add(new KeyValuePair<Rectangle, bool[]>(rect, mask));
            }

            // Keep only choices forming a contiguous bottom-anchored stack (Genshin options stack upward from y ~0.70-0.78)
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
