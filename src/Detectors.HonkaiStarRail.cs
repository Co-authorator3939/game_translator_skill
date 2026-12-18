using System;
using System.Collections.Generic;
using System.Drawing;

namespace GameTranslator
{
    // Honkai: Star Rail (崩壊：スターレイル) Story & Cutscene Detector.
    // Supports:
    //   1) Normal cutscene dialogue: warm gold/beige centered speaker name + white centered/left-aligned subtitle (incl. white-flash & short typewriter).
    //   2) Narration & bright 2D CG subtitles without speaker name (SpeakerText = "").
    //   3) Overworld HUD & 2D minigame elevated dialogue (y ~0.748..0.835).
    //   4) Full-screen blue CRT scanline terminal lore logs and dark-screen lore/transition text.
    //   5) Right-side choice pills (1-5 options, 1-line or wrapped 2-line, decoupled from bottom dialogue),
    //      anchored on isolated white arrow/speech/exit icons surrounded by dark/amber pill backgrounds.
    //   6) Top-left quest guidance HUD (gold/orange/blue/purple mission icon + 2-4 line objective text).
    //   7) Rejects combat HUD (4-character cyan/green HP bar row) and right-side phone group chat modals.
    // All coordinates and thresholds scale proportionally with W/H; tunables live in games/honkai_star_rail/profile.json "detector_config".
    public class HonkaiStarRailDetector : IGameDetector
    {
        private struct IconBlob
        {
            public int X;
            public int Y;
            public int W;
            public int H;
            public int Area;
        }

        public DetectionSnapshot Analyze(Bitmap frame, GameProfile p)
        {
            var snap = new DetectionSnapshot();
            if (frame == null || frame.Width < 320 || frame.Height < 180) return snap;

            int W = frame.Width, H = frame.Height;
            int stride;
            byte[] buf = FastBitmapUtil.ExtractBgraBytes(frame, out stride);
            var edits = new List<KeyValuePair<Rectangle, bool[]>>();

            // 0) Combat HUD guard (4-character party cyan/green HP bars at bottom-left)
            if (p.Cfg("combat_guard_enabled", 1) >= 0.5 && IsCombatHud(buf, stride, W, H))
            {
                snap.BinarizeMasks = edits;
                return snap;
            }

            bool isPhoneModal = IsRightPhoneModal(buf, stride, W, H);
            bool isOverworldHud = HasOverworldPartyHud(buf, stride, W, H);

            // 1) Full-screen blue CRT terminal lore log (e.g. 管理人の注釈.wav)
            if (p.Cfg("crt_enabled", 1) >= 0.5 && DetectCrtTerminalLore(buf, stride, W, H, p, snap, edits))
            {
                snap.BinarizeMasks = edits;
                return snap;
            }

            // 2) Bottom dialogue / narration / CG subtitle / overworld HUD dialogue
            // Runs BEFORE dark-screen center narration so centered overlays (e.g. tarot card) never hijack real bottom dialogue.
            if (!isPhoneModal)
                DetectBottomDialogue(buf, stride, W, H, p, snap, edits);

            // 3) Dark-screen centered lore / loading-screen lore fallback
            if (!snap.HasDialogue && !isPhoneModal && p.Cfg("center_enabled", 1) >= 0.5)
            {
                if (DetectCenterNarration(buf, stride, W, H, p, snap, edits))
                {
                    snap.BinarizeMasks = edits;
                    return snap;
                }
            }

            // 4) Right-side choice pills (decoupled from bottom dialogue presence by default; never coexist with overworld party HUD)
            if (!isPhoneModal && !isOverworldHud && (snap.HasDialogue || p.Cfg("choice_require_dialogue", 0) < 0.5))
                DetectChoices(buf, stride, W, H, p, snap, edits);

            // 5) Top-left quest guidance HUD (gold/orange/blue/purple mission icon + objective text)
            if (!isPhoneModal && !snap.HasDialogue && !snap.HasChoices && p.Cfg("quest_enabled", 1) >= 0.5)
                DetectTopLeftQuest(buf, stride, W, H, p, isOverworldHud, snap, edits);

            snap.BinarizeMasks = edits;
            return snap;
        }

        private static bool IsSpeakerGold(byte[] buf, int stride, int x, int y)
        {
            int i = y * stride + x * 4;
            int b = buf[i], g = buf[i + 1], r = buf[i + 2];
            int l = (r * 77 + g * 150 + b * 29) >> 8;
            return r >= 165 && g >= 130 && (r - b) >= 24 && l >= 135;
        }

        private static bool IsCombatHud(byte[] buf, int stride, int W, int H)
        {
            int x0 = (int)(W * 0.07);
            int x1 = (int)(W * 0.56);
            int y0 = (int)(H * 0.865);
            int y1 = (int)(H * 0.945);
            if (x1 <= x0 || y1 <= y0) return false;

            int stepX = Math.Max(1, (x1 - x0) / 200);
            int hpRows = 0;
            for (int y = y0; y < y1; y++)
            {
                int rowOff = y * stride;
                int hit = 0, tot = 0;
                for (int x = x0; x < x1; x += stepX)
                {
                    int i = rowOff + x * 4;
                    int b = buf[i], g = buf[i + 1], r = buf[i + 2];
                    tot++;
                    if (g >= 180 && b >= 145 && (g - r) >= 22) hit++;
                }
                if (tot > 0 && (double)hit / tot >= 0.32) hpRows++;
            }

            int minHpRows = Math.Max(1, H / 360);
            int maxHpRows = Math.Max(12, (int)(H * 0.040));
            return hpRows >= minHpRows && hpRows <= maxHpRows;
        }

        private static bool IsRightPhoneModal(byte[] buf, int stride, int W, int H)
        {
            int rx0 = (int)(W * 0.58), rx1 = (int)(W * 0.93);
            int ry0 = (int)(H * 0.18), ry1 = (int)(H * 0.82);
            int sx = Math.Max(1, (rx1 - rx0) / 70);
            int sy = Math.Max(1, (ry1 - ry0) / 50);
            int hit = 0, tot = 0;
            for (int y = ry0; y < ry1; y += sy)
            {
                int rowOff = y * stride;
                for (int x = rx0; x < rx1; x += sx)
                {
                    int i = rowOff + x * 4;
                    int b = buf[i], g = buf[i + 1], r = buf[i + 2];
                    int l = (r * 77 + g * 150 + b * 29) >> 8;
                    int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
                    int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
                    tot++;
                    if (l >= 185 && (maxC - minC) <= 25) hit++;
                }
            }
            if (tot == 0 || (double)hit / tot < 0.70) return false;

            // Distinguish from full-screen white flash (e.g. sample 24) where left upper half is also pure white
            double leftAvg = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, (int)(W * 0.05), (int)(H * 0.15), (int)(W * 0.48), (int)(H * 0.62));
            return leftAvg < 220.0;
        }

        private static bool DetectCrtTerminalLore(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int bx0 = (int)(W * 0.10), bx1 = (int)(W * 0.90);
            int by0 = (int)(H * 0.10), by1 = (int)(H * 0.85);
            int sx = Math.Max(1, (bx1 - bx0) / 80);
            int sy = Math.Max(1, (by1 - by0) / 60);
            int blueHit = 0, tot = 0;
            for (int y = by0; y < by1; y += sy)
            {
                int rowOff = y * stride;
                for (int x = bx0; x < bx1; x += sx)
                {
                    int i = rowOff + x * 4;
                    int b = buf[i], g = buf[i + 1], r = buf[i + 2];
                    int l = (r * 77 + g * 150 + b * 29) >> 8;
                    tot++;
                    if (b > r + 25 && b > g + 15 && l >= 15 && l <= 120) blueHit++;
                }
            }
            if (tot == 0 || (double)blueHit / tot < p.Cfg("crt_blue_min_frac", 0.82)) return false;

            int rx0 = (int)(W * p.Cfg("crt_x0", 0.12));
            int rx1 = (int)(W * p.Cfg("crt_x1", 0.88));
            int ry0 = (int)(H * p.Cfg("crt_y0", 0.10));
            int ry1 = (int)(H * p.Cfg("crt_y1", 0.78));
            var scanRect = Rectangle.FromLTRB(rx0, ry0, rx1, ry1);
            int minL = (int)p.Cfg("crt_text_min_luma", 145);
            int maxS = (int)p.Cfg("crt_text_max_sat", 95);
            int cnt;
            bool[] mask = FastBitmapUtil.BuildMask(scanRect,
                (x, y) => FastBitmapUtil.Luma(buf, stride, x, y) >= minL && FastBitmapUtil.Sat(buf, stride, x, y) <= maxS,
                out cnt);

            int rw = scanRect.Width, rh = scanRect.Height;
            int stepX = Math.Max(1, rw / 480);
            int textRows = 0;
            int minY = rh, maxY = -1, minX = rw, maxX = -1;
            for (int y = 0; y < rh; y++)
            {
                int off = y * rw;
                int tr = 0; bool prev = false;
                for (int x = 0; x < rw; x += stepX)
                {
                    bool v = mask[off + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr >= 8)
                {
                    textRows++;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    for (int x = 0; x < rw; x++)
                    {
                        if (mask[off + x])
                        {
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                        }
                    }
                }
            }

            int minTextRows = Math.Max(20, (int)(H * 0.055));
            if (textRows < minTextRows || maxY < minY || maxX < minX) return false;

            int padX = Math.Max(16, (int)(W * 0.030));
            int padY = Math.Max(12, (int)(H * 0.025));
            int lx0 = FastBitmapUtil.Clamp(minX - padX, 0, rw - 1);
            int ly0 = FastBitmapUtil.Clamp(minY - padY, 0, rh - 1);
            int lx1 = FastBitmapUtil.Clamp(maxX + 1 + padX, lx0 + 1, rw);
            int ly1 = FastBitmapUtil.Clamp(maxY + 1 + padY, ly0 + 1, rh);
            var localCrop = Rectangle.FromLTRB(lx0, ly0, lx1, ly1);
            var tightRoi = new Rectangle(scanRect.Left + localCrop.Left, scanRect.Top + localCrop.Top, localCrop.Width, localCrop.Height);
            bool[] tightMask = FastBitmapUtil.CropMask(mask, rw, localCrop);

            snap.HasDialogue = true;
            snap.DialogueRoi = tightRoi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = "crt:N|" + FastBitmapUtil.StableGridSig(tightMask, tightRoi.Width, tightRoi.Height, 32, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(tightRoi, tightMask));
            return true;
        }

        private static bool DetectCenterNarration(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int bgMaxL = (int)p.Cfg("center_bg_max_luma", 45);
            double dTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.08), (int)(W * 0.92), (int)(H * 0.24), bgMaxL);
            double dBot = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.78), (int)(W * 0.92), (int)(H * 0.92), bgMaxL);
            double dLft = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.03), (int)(H * 0.24), (int)(W * 0.14), (int)(H * 0.78), bgMaxL);
            double dRgt = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.86), (int)(H * 0.24), (int)(W * 0.97), (int)(H * 0.78), bgMaxL);
            double outerDark = (dTop + dBot + dLft + dRgt) * 0.25;
            if (outerDark < p.Cfg("center_dark_cov", 0.90)) return false;

            double botLuma = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, (int)(W * 0.14), (int)(H * 0.81), (int)(W * 0.86), (int)(H * 0.95));
            if (botLuma > 35) return false;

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

            // Verify text-like horizontal transitions so solid bright graphics don't falsely trigger
            int stepX = Math.Max(1, roi.Width / 480);
            int maxTr = 0, trRows = 0;
            for (int y = 0; y < roi.Height; y++)
            {
                int off = y * roi.Width;
                int tr = 0; bool prev = false;
                for (int x = 0; x < roi.Width; x += stepX)
                {
                    bool v = mask[off + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr > maxTr) maxTr = tr;
                if (tr >= 6) trRows++;
            }
            if (maxTr < 10 || trRows < Math.Max(4, (int)(H * 0.008))) return false;

            snap.HasDialogue = true;
            snap.DialogueRoi = roi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = "center:N|" + FastBitmapUtil.GridSig(mask, roi.Width, roi.Height, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(roi, mask));
            return true;
        }

        private static bool FindGoldSpeakerBand(byte[] buf, int stride, int W, int H, int sx0, int sx1, int sy0, int sy1,
            out Rectangle spkRect, out bool[] spkMask)
        {
            spkRect = Rectangle.Empty;
            spkMask = null;
            int nRows = sy1 - sy0;
            if (nRows <= 4 || sx1 <= sx0) return false;

            int stepX = Math.Max(1, (sx1 - sx0) / 420);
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
                    bool g = IsSpeakerGold(buf, stride, x, y);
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
            int minBandH = Math.Max(5, (int)(H * 0.011));
            int maxBandH = Math.Max(minBandH + 8, (int)(H * 0.055));
            int maxGap = Math.Max(3, H / 180);
            int i = 0;
            while (i < nRows)
            {
                if (!(rowTrans[i] >= 4 && rowGold[i] >= 3)) { i++; continue; }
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
                        if (gap > maxGap) break;
                    }
                    i++;
                }
                int bh = e - s + 1;
                if (bh < minBandH || maxT < 6) continue;
                int effS = bh > maxBandH ? (e - maxBandH + 1) : s;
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
                if (bw < W * 0.012 || bw > W * 0.42) continue;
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
            int padX = Math.Max(8, (int)(W * 0.015));
            int padY = Math.Max(4, (int)(H * 0.006));
            spkRect = Rectangle.FromLTRB(
                FastBitmapUtil.Clamp(bestLx - padX, 0, W),
                FastBitmapUtil.Clamp(bestY0 - padY, 0, H),
                FastBitmapUtil.Clamp(bestRx + padX, 0, W),
                FastBitmapUtil.Clamp(bestY1 + padY, 0, H));
            int spkCnt;
            spkMask = FastBitmapUtil.BuildMask(spkRect, (x, y) => IsSpeakerGold(buf, stride, x, y), out spkCnt);
            double spkCov = spkCnt / Math.Max(1.0, (spkRect.Width * spkRect.Height) / 4.0);
            if (spkCov < 0.002 || spkCov > 0.35)
            {
                spkRect = Rectangle.Empty;
                spkMask = null;
                return false;
            }
            return true;
        }

        private static bool HasCleanHorizontalTextLine(bool[] mask, int rw, int rh, int H, int stepX, int minLineMaxTr, int minLineRows)
        {
            int maxGap = Math.Max(2, H / 200);
            int maxLineH = Math.Max(16, (int)(H * 0.072));
            int y = 0;
            while (y < rh)
            {
                int tr = RowTrans(mask, rw, y, stepX);
                if (tr < 12) { y++; continue; }
                int s = y, e = y, gap = 0, bestTr = tr, goodRows = 0;
                while (y < rh)
                {
                    int rt = RowTrans(mask, rw, y, stepX);
                    if (rt >= 12)
                    {
                        gap = 0; e = y; goodRows++;
                        if (rt > bestTr) bestTr = rt;
                    }
                    else
                    {
                        gap++;
                        if (gap > maxGap) break;
                    }
                    y++;
                }
                int bh = e - s + 1;
                if (goodRows >= minLineRows && (bestTr >= 45 || (bh <= maxLineH && bestTr >= minLineMaxTr)))
                    return true;
            }
            return false;
        }

        private static int RowTrans(bool[] mask, int rw, int y, int stepX)
        {
            int off = y * rw;
            int tr = 0;
            bool prev = false;
            for (int x = 0; x < rw; x += stepX)
            {
                bool v = mask[off + x];
                if (v != prev) { tr++; prev = v; }
            }
            return tr;
        }

        private static bool TryDetectElevatedDialogue(byte[] buf, int stride, int W, int H, GameProfile p,
            int minL, int maxS, int darkNb, int rad, bool requireUpperBand,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int ex0 = (int)(W * p.Cfg("elevated_x0", 0.20));
            int ex1 = (int)(W * p.Cfg("elevated_x1", 0.80));
            int ey0 = (int)(H * p.Cfg("elevated_y0", 0.748));
            int ey1 = (int)(H * p.Cfg("elevated_y1", 0.835));
            var elevRect = Rectangle.FromLTRB(ex0, ey0, ex1, ey1);

            double elevAvg = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, ex0, ey0, ex1, ey1);
            if (elevAvg > p.Cfg("elevated_max_avg_luma", 195)) return false;

            int eCnt;
            bool[] eMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, elevRect, minL, maxS, darkNb, rad, out eCnt);
            int rw = elevRect.Width, rh = elevRect.Height;
            double area = Math.Max(1.0, (rw * rh) / 4.0);
            double eCov = eCnt / area;
            if (eCov < 0.002 || eCov > 0.26) return false;

            int stepX = Math.Max(1, rw / 380);
            int leftLimit = (int)(rw * 0.58);
            int upperLimitY = Math.Max(1, (int)(H * 0.792) - ey0);
            int maxTr = 0, leftMaxTr = 0, trRows = 0;
            int upperMaxTr = 0, upperLeftMaxTr = 0, upperTrRows = 0;
            for (int y = 0; y < rh; y++)
            {
                int off = y * rw;
                int tr = 0, ltr = 0;
                bool prev = false, lprev = false;
                for (int x = 0; x < rw; x += stepX)
                {
                    bool v = eMask[off + x];
                    if (v != prev) { tr++; prev = v; }
                    if (x < leftLimit && v != lprev) { ltr++; lprev = v; }
                }
                if (tr > maxTr) maxTr = tr;
                if (ltr > leftMaxTr) leftMaxTr = ltr;
                if (tr >= 10) trRows++;
                if (y < upperLimitY)
                {
                    if (tr > upperMaxTr) upperMaxTr = tr;
                    if (ltr > upperLeftMaxTr) upperLeftMaxTr = ltr;
                    if (tr >= 12) upperTrRows++;
                }
            }

            int minElevTrRows = Math.Max(8, (int)Math.Round(H * 0.014));
            if (maxTr < (int)p.Cfg("elevated_min_max_trans", 36)
                || leftMaxTr < (int)p.Cfg("elevated_min_left_trans", 20)
                || trRows < minElevTrRows)
                return false;

            if (requireUpperBand)
            {
                int minUpperRows = Math.Max(6, (int)Math.Round(H * 0.012));
                if (upperMaxTr < 48 || upperLeftMaxTr < 24 || upperTrRows < minUpperRows)
                    return false;
            }

            Rectangle elevSpk;
            bool[] elevSpkMask;
            bool hasElevSpk = FindGoldSpeakerBand(buf, stride, W, H,
                (int)(W * 0.35), (int)(W * 0.65),
                (int)(H * 0.700), (int)(H * 0.748),
                out elevSpk, out elevSpkMask);

            CommitBottomDialogue(elevRect, eMask, rw, rh, hasElevSpk, elevSpk, elevSpkMask, snap, edits);
            return true;
        }

        private static void DetectBottomDialogue(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int rad = Math.Max(2, (int)Math.Round(H / 260.0));
            int minL = (int)p.Cfg("text_min_luma", 180);
            int maxS = (int)p.Cfg("text_max_sat", 55);
            int darkNb = (int)p.Cfg("text_edge_dark_max", 128);

            // Locate centered gold speaker in standard cutscene zone (y ~0.73..0.80)
            Rectangle foundSpk;
            bool[] foundSpkMask;
            bool hasSpk = FindGoldSpeakerBand(buf, stride, W, H,
                (int)(W * p.Cfg("spk_x0", 0.28)),
                (int)(W * p.Cfg("spk_x1", 0.72)),
                (int)(H * p.Cfg("spk_y0", 0.730)),
                (int)(H * p.Cfg("spk_y1", 0.800)),
                out foundSpk, out foundSpkMask);

            // Pass A: Standard cutscene / narration / CG bottom dialogue (y ~0.798..0.960)
            int dx0 = (int)(W * p.Cfg("text_x0", 0.12));
            int dx1 = (int)(W * p.Cfg("text_x1", 0.88));
            int dy0 = (int)(H * p.Cfg("text_y0", 0.798));
            int dy1 = (int)(H * p.Cfg("text_y1", 0.960));
            var dlgRect = Rectangle.FromLTRB(dx0, dy0, dx1, dy1);

            double avgLuma = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, dx0, dy0, dx1, dy1);
            if (avgLuma <= p.Cfg("bottom_max_avg_luma", 185))
            {
                int dlgCnt;
                bool[] dlgMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, dlgRect, minL, maxS, darkNb, rad, out dlgCnt);
                int rw = dlgRect.Width, rh = dlgRect.Height;
                double area = Math.Max(1.0, (rw * rh) / 4.0);
                double edgCov = dlgCnt / area;

                int stepX = Math.Max(1, rw / 480);
                int activeRows = 0, transRows = 0, maxRowTrans = 0;
                int rowSamples = Math.Max(1, (rw + stepX - 1) / stepX);
                for (int y = 0; y < rh; y++)
                {
                    int off = y * rw;
                    int wPx = 0, tr = 0;
                    bool prev = false;
                    for (int x = 0; x < rw; x += stepX)
                    {
                        bool v = dlgMask[off + x];
                        if (v) wPx++;
                        if (v != prev) { tr++; prev = v; }
                    }
                    if ((double)wPx / rowSamples >= 0.008) activeRows++;
                    if (tr > maxRowTrans) maxRowTrans = tr;
                    if (tr >= 6) transRows++;
                }

                double activeRowFrac = (double)activeRows / Math.Max(1, rh);
                double minCov = hasSpk ? p.Cfg("text_min_cov_with_spk", 0.0004) : p.Cfg("text_min_cov", 0.0018);
                int minMaxTr = hasSpk ? (int)p.Cfg("text_min_max_trans_with_spk", 10) : (int)p.Cfg("text_min_max_trans", 18);
                int minTrRows = hasSpk
                    ? Math.Max(5, (int)Math.Round(H * 0.008))
                    : Math.Max(6, (int)Math.Round(H * p.Cfg("text_min_trans_rows_ratio", 0.011)));

                bool passStandard = edgCov >= minCov && edgCov <= p.Cfg("text_max_cov", 0.26)
                    && activeRowFrac <= p.Cfg("text_max_active_row_frac", 0.78)
                    && maxRowTrans >= minMaxTr && transRows >= minTrRows;

                // When no speaker name is present, require a clean horizontal text-line band to reject 3D clothing/scene clutter (e.g. sample 21)
                if (passStandard && !hasSpk)
                {
                    int minCleanRows = Math.Max(5, (int)Math.Round(H * 0.010));
                    if (!HasCleanHorizontalTextLine(dlgMask, rw, rh, H, stepX, 20, minCleanRows))
                        passStandard = false;
                }

                if (passStandard)
                {
                    // Guard against 2-line overworld/minigame dialogue (e.g. sample 27) whose 2nd line barely
                    // crosses dy0=0.798 while line 1 sits cleanly above in y=0.75..0.79 and y>0.820 has no subtitle.
                    if (p.Cfg("elevated_enabled", 1) >= 0.5)
                    {
                        int cutY = Math.Min(rh, Math.Max(1, (int)(H * 0.820) - dy0));
                        int lowerMaxTr = 0;
                        for (int y = cutY; y < rh; y++)
                        {
                            int rt = RowTrans(dlgMask, rw, y, stepX);
                            if (rt > lowerMaxTr) lowerMaxTr = rt;
                        }
                        if (lowerMaxTr < 30
                            && TryDetectElevatedDialogue(buf, stride, W, H, p, minL, maxS, darkNb, rad, true, snap, edits))
                            return;
                    }
                    CommitBottomDialogue(dlgRect, dlgMask, rw, rh, hasSpk, foundSpk, foundSpkMask, snap, edits);
                    return;
                }
            }

            // Pass B: Elevated overworld/minigame dialogue fallback (relaxed upper-band requirement)
            if (p.Cfg("elevated_enabled", 1) >= 0.5)
                TryDetectElevatedDialogue(buf, stride, W, H, p, minL, maxS, darkNb, rad, false, snap, edits);
        }

        private static void CommitBottomDialogue(Rectangle dlgRect, bool[] dlgMask, int rw, int rh,
            bool hasSpk, Rectangle spkRect, bool[] spkMask,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            string spkSig = "N";
            if (hasSpk && spkRect != Rectangle.Empty && spkMask != null)
            {
                snap.SpeakerRoi = spkRect;
                spkSig = FastBitmapUtil.StableGridSig(spkMask, spkRect.Width, spkRect.Height, 8, 1);
                edits.Add(new KeyValuePair<Rectangle, bool[]>(spkRect, spkMask));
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

        private static bool IsChoiceBgPx(byte[] buf, int stride, int x, int y, int darkMax)
        {
            int i = y * stride + x * 4;
            int b = buf[i], g = buf[i + 1], r = buf[i + 2];
            int l = (r * 77 + g * 150 + b * 29) >> 8;
            if (l <= darkMax) return true;
            return r >= 85 && (r - b) >= 20 && l <= 165;
        }

        private static double RegionMeanLuma(byte[] buf, int stride, int W, int H, int x0, int y0, int x1, int y1)
        {
            x0 = FastBitmapUtil.Clamp(x0, 0, W);
            x1 = FastBitmapUtil.Clamp(x1, 0, W);
            y0 = FastBitmapUtil.Clamp(y0, 0, H);
            y1 = FastBitmapUtil.Clamp(y1, 0, H);
            if (x1 <= x0 || y1 <= y0) return 255.0;
            long sum = 0;
            int cnt = 0;
            int sx = Math.Max(1, (x1 - x0) / 16);
            int sy = Math.Max(1, (y1 - y0) / 16);
            for (int y = y0; y < y1; y += sy)
            {
                int rowOff = y * stride;
                for (int x = x0; x < x1; x += sx)
                {
                    int i = rowOff + x * 4;
                    sum += (buf[i + 2] * 77 + buf[i + 1] * 150 + buf[i] * 29) >> 8;
                    cnt++;
                }
            }
            return cnt > 0 ? (double)sum / cnt : 255.0;
        }

        private static double PillBgFrac(byte[] buf, int stride, int W, int H, int x0, int x1, int y0, int y1, int darkMax)
        {
            x0 = FastBitmapUtil.Clamp(x0, 0, W);
            x1 = FastBitmapUtil.Clamp(x1, 0, W);
            y0 = FastBitmapUtil.Clamp(y0, 0, H);
            y1 = FastBitmapUtil.Clamp(y1, 0, H);
            if (x1 <= x0 || y1 <= y0) return 0.0;
            int sx = Math.Max(1, (x1 - x0) / 60);
            int sy = Math.Max(1, (y1 - y0) / 16);
            int ok = 0, tot = 0;
            for (int y = y0; y < y1; y += sy)
            {
                for (int x = x0; x < x1; x += sx)
                {
                    tot++;
                    if (IsChoiceBgPx(buf, stride, x, y, darkMax)) ok++;
                }
            }
            return tot > 0 ? (double)ok / tot : 0.0;
        }

        private static void DetectChoices(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int y0 = (int)(H * p.Cfg("choice_y0", 0.30));
            int y1 = (int)(H * p.Cfg("choice_y1", 0.80));
            int iconX0 = (int)(W * p.Cfg("choice_icon_x0", 0.630));
            int iconX1 = (int)(W * p.Cfg("choice_icon_x1", 0.720));
            int bgX1 = (int)(W * p.Cfg("choice_bg_x1", 0.925));
            int cropX1 = (int)(W * p.Cfg("choice_crop_x1", 0.965));
            int darkMax = (int)p.Cfg("choice_dark_max", 95);

            int sw = iconX1 - iconX0;
            int sh = y1 - y0;
            if (sw <= 10 || sh <= 10) return;

            // 1) Extract bright white connected components in the icon search column
            var white = new bool[sw * sh];
            for (int ry = 0; ry < sh; ry++)
            {
                int py = y0 + ry;
                int rowOff = py * stride;
                int mRow = ry * sw;
                for (int rx = 0; rx < sw; rx++)
                {
                    int i = rowOff + (iconX0 + rx) * 4;
                    int b = buf[i], g = buf[i + 1], r = buf[i + 2];
                    int l = (r * 77 + g * 150 + b * 29) >> 8;
                    if (l < 188) continue;
                    int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
                    int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
                    if (maxC - minC <= 58) white[mRow + rx] = true;
                }
            }

            var vis = new bool[sw * sh];
            var queue = new int[sw * sh];
            var candidates = new List<IconBlob>();

            int minBw = Math.Max(6, (int)(W * 0.009));
            int maxBw = Math.Max(minBw + 8, (int)(W * 0.036));
            int minBh = Math.Max(8, (int)(H * 0.016));
            int maxBh = Math.Max(minBh + 8, (int)(H * 0.048));
            double surroundMaxL = p.Cfg("choice_icon_surround_max_luma", 125.0);

            for (int ry = 0; ry < sh; ry++)
            {
                for (int rx = 0; rx < sw; rx++)
                {
                    int startIdx = ry * sw + rx;
                    if (!white[startIdx] || vis[startIdx]) continue;

                    int head = 0, tail = 0;
                    queue[tail++] = startIdx;
                    vis[startIdx] = true;
                    int minX = rx, maxX = rx, minY = ry, maxY = ry, area = 0;

                    while (head < tail)
                    {
                        int cur = queue[head++];
                        int cy = cur / sw;
                        int cx = cur - cy * sw;
                        area++;
                        if (cx < minX) minX = cx;
                        if (cx > maxX) maxX = cx;
                        if (cy < minY) minY = cy;
                        if (cy > maxY) maxY = cy;

                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int ny = cy + dy;
                            if (ny < 0 || ny >= sh) continue;
                            int nRow = ny * sw;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int nx = cx + dx;
                                if (nx < 0 || nx >= sw) continue;
                                int nIdx = nRow + nx;
                                if (white[nIdx] && !vis[nIdx])
                                {
                                    vis[nIdx] = true;
                                    queue[tail++] = nIdx;
                                }
                            }
                        }
                    }

                    int bw = maxX - minX + 1;
                    int bh = maxY - minY + 1;
                    if (bw < minBw || bw > maxBw || bh < minBh || bh > maxBh) continue;
                    double fill = (double)area / (bw * bh);
                    if (fill < 0.25) continue;

                    int bx = iconX0 + minX;
                    int by = y0 + minY;

                    // 2) Verify 4-sided dark/amber pill surround around the isolated icon
                    int gx0 = bx + bw + Math.Max(2, (int)(W * 0.003));
                    int gx1 = bx + bw + Math.Max(6, (int)(W * 0.009));
                    int lx0 = bx - Math.Max(8, (int)(W * 0.008));
                    int lx1 = bx - Math.Max(2, (int)(W * 0.002));
                    int ty0 = by - Math.Max(4, (int)(H * 0.008));
                    int ty1 = by - 1;
                    int by0 = by + bh + 1;
                    int by1 = by + bh + Math.Max(4, (int)(H * 0.008));

                    double lGap = RegionMeanLuma(buf, stride, W, H, gx0, by, gx1, by + bh);
                    double lLft = RegionMeanLuma(buf, stride, W, H, lx0, by, lx1, by + bh);
                    double lTop = RegionMeanLuma(buf, stride, W, H, bx, ty0, bx + bw, ty1);
                    double lBot = RegionMeanLuma(buf, stride, W, H, bx, by0, bx + bw, by1);
                    if (lGap > surroundMaxL || lLft > surroundMaxL || lTop > surroundMaxL || lBot > surroundMaxL) continue;

                    // 3) Verify horizontal dark/amber pill background extending to the right
                    int pBgX0 = FastBitmapUtil.Clamp(bx + bw + (int)(W * 0.010), 0, bgX1 - 10);
                    double bgFrac = PillBgFrac(buf, stride, W, H, pBgX0, bgX1, by, by + bh, darkMax);
                    if (bgFrac < 0.50) continue;

                    IconBlob blob;
                    blob.X = bx;
                    blob.Y = by;
                    blob.W = bw;
                    blob.H = bh;
                    blob.Area = area;
                    candidates.Add(blob);
                }
            }

            if (candidates.Count == 0) return;

            // 4) Group candidate icons by vertical X-column (real HSR choice icons align strictly at the same X)
            int xTol = Math.Max(8, (int)(W * 0.015));
            List<IconBlob> bestCol = null;
            int bestColMinX = int.MaxValue;
            for (int c = 0; c < candidates.Count; c++)
            {
                int anchorX = candidates[c].X;
                var group = new List<IconBlob>();
                for (int k = 0; k < candidates.Count; k++)
                {
                    if (Math.Abs(candidates[k].X - anchorX) <= xTol)
                        group.Add(candidates[k]);
                }
                if (bestCol == null || group.Count > bestCol.Count || (group.Count == bestCol.Count && anchorX < bestColMinX))
                {
                    bestCol = group;
                    bestColMinX = anchorX;
                }
            }

            if (bestCol == null || bestCol.Count == 0) return;
            bestCol.Sort(delegate(IconBlob a, IconBlob b) { return a.Y.CompareTo(b.Y); });

            // Merge any vertically overlapping fragments in the same column
            var icons = new List<IconBlob>();
            int minIconSep = Math.Max(14, (int)(H * 0.042));
            for (int c = 0; c < bestCol.Count; c++)
            {
                if (icons.Count > 0 && (bestCol[c].Y - icons[icons.Count - 1].Y) < minIconSep)
                {
                    if (bestCol[c].Area > icons[icons.Count - 1].Area)
                        icons[icons.Count - 1] = bestCol[c];
                    continue;
                }
                icons.Add(bestCol[c]);
            }

            // 5) Build choice text ROIs with dynamic vertical expansion for 1-line & wrapped 2-line pills
            var rects = new List<Rectangle>();
            var sigParts = new List<string>();
            var candEdits = new List<KeyValuePair<Rectangle, bool[]>>();
            int rad = Math.Max(2, (int)Math.Round(H / 260.0));
            int minPadY = Math.Max(6, (int)(H * 0.012));
            int maxHalfH = Math.Max(18, (int)(H * 0.040));

            for (int c = 0; c < icons.Count; c++)
            {
                IconBlob ic = icons[c];
                int cy = ic.Y + ic.H / 2;
                int pBgX0 = FastBitmapUtil.Clamp(ic.X + ic.W + (int)(W * 0.010), 0, bgX1 - 10);

                // Expand up & down while pill background continues (captures wrapped 2-line choice pills cleanly)
                int topLimit = Math.Max(y0, cy - maxHalfH);
                int botLimit = Math.Min(y1, cy + maxHalfH);
                if (c > 0)
                {
                    int prevCy = icons[c - 1].Y + icons[c - 1].H / 2;
                    int mid = (prevCy + cy) / 2 + 2;
                    if (mid > topLimit) topLimit = mid;
                }
                if (c + 1 < icons.Count)
                {
                    int nextCy = icons[c + 1].Y + icons[c + 1].H / 2;
                    int mid = (cy + nextCy) / 2 - 2;
                    if (mid < botLimit) botLimit = mid;
                }

                int bandTop = Math.Max(topLimit, ic.Y - minPadY);
                while (bandTop > topLimit)
                {
                    if (PillBgFrac(buf, stride, W, H, pBgX0, bgX1, bandTop - 1, bandTop, darkMax) < 0.45) break;
                    bandTop--;
                }
                int bandBot = Math.Min(botLimit, ic.Y + ic.H + minPadY);
                while (bandBot < botLimit)
                {
                    if (PillBgFrac(buf, stride, W, H, pBgX0, bgX1, bandBot, bandBot + 1, darkMax) < 0.45) break;
                    bandBot++;
                }

                if (rects.Count > 0 && bandTop < rects[rects.Count - 1].Bottom + 2)
                    bandTop = rects[rects.Count - 1].Bottom + 2;
                if (bandBot - bandTop < minBh) continue;

                int textX0 = FastBitmapUtil.Clamp(ic.X + ic.W + (int)(W * 0.005), iconX0, cropX1 - 20);
                var rect = Rectangle.FromLTRB(textX0, bandTop, cropX1, bandBot);
                int tCnt;
                bool[] mask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, rect, 165, 70, 135, rad, out tCnt);

                int stepX = Math.Max(1, rect.Width / 340);
                int trRows = 0, maxTr = 0;
                for (int yy = 0; yy < rect.Height; yy++)
                {
                    int tr = RowTrans(mask, rect.Width, yy, stepX);
                    if (tr > maxTr) maxTr = tr;
                    if (tr >= 4) trRows++;
                }
                int minChoiceTrRows = Math.Max(3, (int)Math.Round(H * 0.004));
                if (maxTr < 6 || trRows < minChoiceTrRows) continue;

                rects.Add(rect);
                sigParts.Add(string.Format("{0}:{1}", bandTop * 50 / H, (bandBot - bandTop) * 50 / H));
                candEdits.Add(new KeyValuePair<Rectangle, bool[]>(rect, mask));
            }

            if (rects.Count > 0 && rects.Count <= (int)p.Cfg("choice_max_count", 5))
            {
                edits.AddRange(candEdits);
                snap.HasChoices = true;
                snap.ChoiceRects = rects;
                snap.ChoicesSignature = string.Join("|", sigParts.ToArray());
            }
        }
        private static bool HasOverworldPartyHud(byte[] buf, int stride, int W, int H)
        {
            int x0 = (int)(W * 0.865);
            int x1 = (int)(W * 0.935);
            int y0 = (int)(H * 0.290);
            int y1 = (int)(H * 0.600);
            if (x1 <= x0 || y1 <= y0) return false;

            int stepX = Math.Max(1, (x1 - x0) / 80);
            int maxGap = Math.Max(2, H / 180);
            int bands = 0;
            bool inBand = false;
            int gap = 0;

            for (int y = y0; y < y1; y++)
            {
                int rowOff = y * stride;
                int hit = 0, tot = 0;
                for (int x = x0; x < x1; x += stepX)
                {
                    int i = rowOff + x * 4;
                    int b = buf[i], g = buf[i + 1], r = buf[i + 2];
                    tot++;
                    if (g >= 180 && b >= 170 && (g - r) >= 25) hit++;
                }
                bool active = (tot > 0 && (double)hit / tot >= 0.45);
                if (active)
                {
                    if (!inBand)
                    {
                        bands++;
                        inBand = true;
                    }
                    gap = 0;
                }
                else if (inBand)
                {
                    gap++;
                    if (gap > maxGap) inBand = false;
                }
            }
            return bands >= 2;
        }

        private static void DetectTopLeftQuest(byte[] buf, int stride, int W, int H, GameProfile p,
            bool isOverworldHud, DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            if (p.Cfg("quest_require_party_hud", 1) >= 0.5 && !isOverworldHud) return;

            // 1) Mission icon anchor left of objective title (gold Trailblaze, orange Continuance, blue Adventure, purple Companion)
            int ix0 = FastBitmapUtil.Clamp((int)(W * p.Cfg("quest_icon_x0", 0.0146)), 0, W - 1);
            int ix1 = FastBitmapUtil.Clamp((int)(W * p.Cfg("quest_icon_x1", 0.0281)), ix0 + 1, W);
            int iy0 = FastBitmapUtil.Clamp((int)(H * p.Cfg("quest_icon_y0", 0.2620)), 0, H - 1);
            int iy1 = FastBitmapUtil.Clamp((int)(H * p.Cfg("quest_icon_y1", 0.2861)), iy0 + 1, H);

            int goldPx = 0, orangePx = 0, bluePx = 0, purplePx = 0, totPx = 0;
            for (int y = iy0; y < iy1; y++)
            {
                int rowOff = y * stride;
                for (int x = ix0; x < ix1; x++)
                {
                    totPx++;
                    int off = rowOff + x * 4;
                    int b = buf[off], g = buf[off + 1], r = buf[off + 2];
                    if (r >= 170 && g >= 135 && (r - b) >= 40 && (g - b) >= 20) goldPx++;
                    if (r >= 175 && g >= 70 && g <= 175 && b <= 110 && (r - b) >= 75 && (r - g) >= 35) orangePx++;
                    if (b >= 165 && g >= 115 && (b - r) >= 45) bluePx++;
                    if (r >= 130 && b >= 165 && (r - g) >= 25 && (b - g) >= 40) purplePx++;
                }
            }
            if (totPx <= 0) return;

            double maxCov = (double)Math.Max(Math.Max(goldPx, orangePx), Math.Max(bluePx, purplePx)) / totPx;
            if (maxCov < p.Cfg("quest_icon_min_cov", 0.16) || maxCov > p.Cfg("quest_icon_max_cov", 0.85))
                return;

            // 2) Quest text block (covers 2-line standard up to 4-line wrapped (任意) or [V] navigation prompt)
            int qx0 = FastBitmapUtil.Clamp((int)(W * p.Cfg("quest_x0", 0.031)), 0, W - 2);
            int qx1 = FastBitmapUtil.Clamp((int)(W * p.Cfg("quest_x1", 0.248)), qx0 + 1, W);
            int qy0 = FastBitmapUtil.Clamp((int)(H * p.Cfg("quest_y0", 0.256)), 0, H - 2);
            int qy1 = FastBitmapUtil.Clamp((int)(H * p.Cfg("quest_y1", 0.375)), qy0 + 1, H);
            var roi = Rectangle.FromLTRB(qx0, qy0, qx1, qy1);

            int rad = Math.Max(2, (int)Math.Round(H / 260.0));
            int minL = (int)p.Cfg("quest_text_min_luma", 175);
            int maxS = (int)p.Cfg("quest_text_max_sat", 65);
            int darkNb = (int)p.Cfg("quest_edge_dark_max", 145);
            int qCnt;
            bool[] qMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, roi, minL, maxS, darkNb, rad, out qCnt);

            int rw = roi.Width, rh = roi.Height;
            int stepX = Math.Max(1, rw / 210);
            int transRows = 0, maxRowTrans = 0;
            for (int y = 0; y < rh; y++)
            {
                int tr = RowTrans(qMask, rw, y, stepX);
                if (tr > maxRowTrans) maxRowTrans = tr;
                if (tr >= 4) transRows++;
            }

            int minTrRows = Math.Max(6, (int)Math.Round(H * p.Cfg("quest_min_trans_rows_ratio", 0.012)));
            if (maxRowTrans < (int)p.Cfg("quest_min_max_trans", 12) || transRows < minTrRows)
                return;

            int cleanCnt;
            Rectangle tightLocal = FastBitmapUtil.IsolateSubtitleText(qMask, rw, rh, 4, out cleanCnt);
            var tightRoi = new Rectangle(roi.Left + tightLocal.Left, roi.Top + tightLocal.Top, tightLocal.Width, tightLocal.Height);
            bool[] tightMask = FastBitmapUtil.CropMask(qMask, rw, tightLocal);

            snap.HasDialogue = true;
            snap.SpeakerText = "";
            snap.DialogueRoi = tightRoi;
            snap.DialogueWhiteCount = cleanCnt;
            snap.DialogueSignature = "quest:N|" + FastBitmapUtil.StableGridSig(qMask, rw, rh, 24, 6);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(tightRoi, tightMask));
        }
    }
}
