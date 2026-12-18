using System;
using System.Collections.Generic;
using System.Drawing;

namespace GameTranslator
{
    // Wuthering Waves (鳴潮) Main Story / Open-World Dialogue Detector.
    // Supports:
    //   1) Black-screen centered chapter / narration text (excludes semi-transparent reading/letter modals).
    //   2) Cinematic letterbox CG subtitles (top & bottom black bars with white centered subtitle).
    //   3) Standard main-story & walking dialogue: centered gold speaker name (y ~0.66..0.85, handles 1.x & 2.x UI,
    //      bright/campfire scenes, and gold-highlighted dialogue lines) + crisp white/gold subtitle below it.
    //   4) Speakerless non-letterboxed cutscene / parchment CG / outdoor narrator bottom subtitles.
    //   5) Right-side choice & [F] interact pills (1-5 options): dark translucent pills (white or cyan icons)
    //      and bright neutral selected pills (dark text on off-white bar).
    //   6) Top-left exploration quest objective tracker: gold & purple companion-story icons, dimmed-screen
    //      adaptation, 1-4 lines with automatic distance-line cutoff.
    // All coordinates are relative (0..1); tunables live in games/wuthering_waves/profile.json "detector_config".
    public class WutheringWavesMainDetector : IGameDetector
    {
        private struct GoldBand
        {
            public int Y0, Y1, Lx, Rx, Score, MaxTrans;
        }

        public DetectionSnapshot Analyze(Bitmap frame, GameProfile p)
        {
            var snap = new DetectionSnapshot();
            if (frame == null || frame.Width < 320 || frame.Height < 180) return snap;

            int W = frame.Width, H = frame.Height;
            int stride;
            byte[] buf = FastBitmapUtil.ExtractBgraBytes(frame, out stride);
            var edits = new List<KeyValuePair<Rectangle, bool[]>>();

            // 1) Center black-screen / chapter narration (also rejects full-screen dark reading/letter modals early)
            if (p.Cfg("center_enabled", 1) >= 0.5)
            {
                bool isReadingModal;
                if (DetectCenterNarration(buf, stride, W, H, p, snap, edits, out isReadingModal))
                {
                    snap.BinarizeMasks = edits;
                    return snap;
                }
                if (isReadingModal) return snap;
            }

            // 2) Letterbox CG subtitle (top & bottom black bars)
            if (p.Cfg("letterbox_enabled", 1) >= 0.5 && DetectLetterboxSubtitle(buf, stride, W, H, p, snap, edits))
            {
                snap.BinarizeMasks = edits;
                return snap;
            }

            // 3) Standard main-story / overworld dialogue (anchored on centered gold speaker name)
            DetectMainDialogue(buf, stride, W, H, p, snap, edits);

            // 4) Speakerless non-letterboxed bottom subtitle (parchment CG, full-frame cutscene, narrator)
            if (!snap.HasDialogue && p.Cfg("speakerless_enabled", 1) >= 0.5)
                DetectSpeakerlessSubtitle(buf, stride, W, H, p, snap, edits);

            // 5) Right-side choice / interaction pills (both story dialogue choices and standalone F-interact prompts)
            if (snap.HasDialogue || p.Cfg("choice_require_dialogue", 0) < 0.5)
                DetectChoices(buf, stride, W, H, p, snap, edits);

            // 6) Top-left exploration quest objective tracker (when no story dialogue or choice prompt is active)
            if (!snap.HasDialogue && !snap.HasChoices && p.Cfg("quest_enabled", 1) >= 0.5)
                DetectTopLeftQuest(buf, stride, W, H, p, snap, edits);

            snap.BinarizeMasks = edits;
            return snap;
        }

        private static bool IsGoldSpeakerPx(byte[] buf, int stride, int x, int y)
        {
            int i = y * stride + x * 4;
            int b = buf[i], g = buf[i + 1], r = buf[i + 2];
            int l = (r * 77 + g * 150 + b * 29) >> 8;
            // Strict gold/yellow speaker font (excludes warm skin/hair tones which have lower r-b)
            return r >= 185 && g >= 145 && (r - b) >= 62 && (g - b) >= 35 && l >= 150;
        }

        private static bool IsEdgedGoldPx(byte[] buf, int stride, int W, int H, int x, int y, int darkMax, int rad)
        {
            if (!IsGoldSpeakerPx(buf, stride, x, y)) return false;
            int yUp = y - rad >= 0 ? y - rad : 0;
            int yDn = y + rad < H ? y + rad : H - 1;
            int xLt = x - rad >= 0 ? x - rad : 0;
            int xRt = x + rad < W ? x + rad : W - 1;
            if (FastBitmapUtil.Luma(buf, stride, x, yUp) <= darkMax) return true;
            if (FastBitmapUtil.Luma(buf, stride, x, yDn) <= darkMax) return true;
            if (FastBitmapUtil.Luma(buf, stride, xLt, y) <= darkMax) return true;
            if (FastBitmapUtil.Luma(buf, stride, xRt, y) <= darkMax) return true;
            return false;
        }

        private static bool DetectCenterNarration(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits, out bool isReadingModal)
        {
            isReadingModal = false;
            int bgMaxL = (int)p.Cfg("center_bg_max_luma", 45);
            double dTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.08), (int)(W * 0.92), (int)(H * 0.24), bgMaxL);
            double dBot = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.78), (int)(W * 0.92), (int)(H * 0.92), bgMaxL);
            double dLft = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.03), (int)(H * 0.24), (int)(W * 0.14), (int)(H * 0.78), bgMaxL);
            double dRgt = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.86), (int)(H * 0.24), (int)(W * 0.97), (int)(H * 0.78), bgMaxL);
            double outerDark = (dTop + dBot + dLft + dRgt) * 0.25;
            if (outerDark < p.Cfg("center_dark_cov", 0.88)) return false;

            // Detect full-screen dark reading/letter modals (header title in y=0.14..0.225 over dimmed 3D backdrop)
            int tx0 = (int)(W * 0.22), tx1 = (int)(W * 0.78);
            int ty0 = (int)(H * 0.14), ty1 = (int)(H * 0.225);
            int titleWhite = 0, titleTot = 0;
            int tStepX = Math.Max(1, (tx1 - tx0) / 180);
            int tStepY = Math.Max(1, (ty1 - ty0) / 30);
            for (int y = ty0; y < ty1; y += tStepY)
            {
                for (int x = tx0; x < tx1; x += tStepX)
                {
                    titleTot++;
                    if (FastBitmapUtil.Luma(buf, stride, x, y) >= 165 && FastBitmapUtil.Sat(buf, stride, x, y) <= 60)
                        titleWhite++;
                }
            }
            if (titleTot > 0 && (double)titleWhite / titleTot >= 0.004)
            {
                isReadingModal = true;
                return false;
            }

            // Reject semi-transparent dimmed 3D room overlays: true black chapter screens have deep-black outer margins (luma <= 20).
            double deepTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.08), (int)(W * 0.92), (int)(H * 0.24), 20);
            double deepLft = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.03), (int)(H * 0.24), (int)(W * 0.14), (int)(H * 0.78), 20);
            double deepRgt = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.86), (int)(H * 0.24), (int)(W * 0.97), (int)(H * 0.78), 20);
            double deepOuter = (deepTop + deepLft + deepRgt) / 3.0;
            if (deepOuter < p.Cfg("center_deep_dark_cov", 0.60)) return false;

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
            if (cov < p.Cfg("center_text_min_cov", 0.002) || cov > p.Cfg("center_text_max_cov", 0.22)) return false;

            snap.HasDialogue = true;
            snap.DialogueRoi = roi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = "center:N|" + FastBitmapUtil.GridSig(mask, roi.Width, roi.Height, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(roi, mask));
            return true;
        }

        private static bool DetectLetterboxSubtitle(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int barMaxL = (int)p.Cfg("letterbox_max_luma", 22);
            double topBar = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, 0, 0, W, (int)(H * 0.07), barMaxL);
            double botBar = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, 0, (int)(H * 0.92), W, H, barMaxL);
            if (topBar < p.Cfg("letterbox_min_cov", 0.85) || botBar < p.Cfg("letterbox_min_cov", 0.85)) return false;

            int dx0 = (int)(W * p.Cfg("cg_x0", 0.14));
            int dx1 = (int)(W * p.Cfg("cg_x1", 0.86));
            int dy0 = (int)(H * p.Cfg("cg_y0", 0.83));
            int dy1 = (int)(H * p.Cfg("cg_y1", 0.985));
            var roi = Rectangle.FromLTRB(dx0, dy0, dx1, dy1);
            int rad = Math.Max(2, (int)Math.Round(H / 270.0));
            int minL = (int)p.Cfg("text_min_luma", 175);
            int maxS = (int)p.Cfg("text_max_sat", 55);
            int cnt;
            bool[] mask = FastBitmapUtil.BuildMask(roi, (x, y) => FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, minL, maxS, 100, rad), out cnt);
            double area = Math.Max(1.0, (roi.Width * roi.Height) / 4.0);
            if (cnt / area < p.Cfg("cg_min_cov", 0.002)) return false;

            snap.HasDialogue = true;
            snap.DialogueRoi = roi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = "cg:N|" + FastBitmapUtil.GridSig(mask, roi.Width, roi.Height, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(roi, mask));
            return true;
        }

        private static List<GoldBand> ScanGoldBands(byte[] buf, int stride, int W, int H,
            int sy0, int sy1, int sx0, int sx1, bool edgedOnly, int darkMax, int rad)
        {
            var result = new List<GoldBand>();
            int nRows = sy1 - sy0;
            if (nRows <= 4) return result;
            int stepX = Math.Max(1, (sx1 - sx0) / 360);
            var rowGold = new int[nRows];
            var rowTrans = new int[nRows];

            for (int r = 0; r < nRows; r++)
            {
                int y = sy0 + r;
                int gCnt = 0, trans = 0;
                bool prev = false;
                for (int x = sx0; x < sx1; x += stepX)
                {
                    bool g = edgedOnly ? IsEdgedGoldPx(buf, stride, W, H, x, y, darkMax, rad) : IsGoldSpeakerPx(buf, stride, x, y);
                    if (g) gCnt++;
                    if (g != prev) { trans++; prev = g; }
                }
                rowGold[r] = gCnt;
                rowTrans[r] = trans;
            }

            int minBandH = Math.Max(6, (int)(H * 0.012));
            int maxGapY = Math.Max(3, H / 180);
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
                        if (gap > maxGapY) break;
                    }
                    i++;
                }
                int bh = e - s + 1;
                if (bh < minBandH || maxT < 6) continue;

                // Refine horizontal bounds by keeping the centered cluster of columns (trims side campfire/prop glow)
                int colN = (sx1 - sx0 + stepX - 1) / stepX;
                var colCnt = new int[colN];
                for (int r = s; r <= e; r++)
                {
                    int y = sy0 + r;
                    for (int c = 0; c < colN; c++)
                    {
                        int x = sx0 + c * stepX;
                        if (x >= sx1) break;
                        bool g = edgedOnly ? IsEdgedGoldPx(buf, stride, W, H, x, y, darkMax, rad) : IsGoldSpeakerPx(buf, stride, x, y);
                        if (g) colCnt[c]++;
                    }
                }

                int maxGapCols = Math.Max(4, (int)(W * 0.032 / stepX));
                var runs = new List<int[]>(); // { cStart, cEnd, mass }
                int rs = -1, rLast = -1, rMass = 0;
                for (int c = 0; c < colN; c++)
                {
                    if (colCnt[c] == 0) continue;
                    if (rs >= 0 && c - rLast > maxGapCols)
                    {
                        runs.Add(new[] { rs, rLast, rMass });
                        rs = -1;
                    }
                    if (rs < 0) { rs = c; rMass = 0; }
                    rLast = c; rMass += colCnt[c];
                }
                if (rs >= 0) runs.Add(new[] { rs, rLast, rMass });
                if (runs.Count == 0) continue;

                // Pick run closest to horizontal center W/2 (weighted by mass)
                int bestRunIdx = 0;
                double bestRunScore = -1e9;
                for (int k = 0; k < runs.Count; k++)
                {
                    int rx0 = sx0 + runs[k][0] * stepX;
                    int rx1 = sx0 + runs[k][1] * stepX;
                    int rcx = (rx0 + rx1) / 2;
                    double dist = Math.Abs(rcx - W / 2.0) / W;
                    double sc = runs[k][2] - dist * 1200.0;
                    if (sc > bestRunScore) { bestRunScore = sc; bestRunIdx = k; }
                }

                int lx = sx0 + runs[bestRunIdx][0] * stepX;
                int rx = sx0 + runs[bestRunIdx][1] * stepX;
                // Merge immediately adjacent runs if still compact & well-centered (handles spaces in speaker names)
                for (int k = 0; k < runs.Count; k++)
                {
                    if (k == bestRunIdx) continue;
                    int krx0 = sx0 + runs[k][0] * stepX;
                    int krx1 = sx0 + runs[k][1] * stepX;
                    int nLx = Math.Min(lx, krx0);
                    int nRx = Math.Max(rx, krx1);
                    int nCx = (nLx + nRx) / 2;
                    if (nRx - nLx <= W * 0.24 && Math.Abs(nCx - W / 2) <= W * 0.06 &&
                        (krx0 - rx <= W * 0.05 || lx - krx1 <= W * 0.05))
                    {
                        lx = nLx; rx = nRx;
                    }
                }

                var b = new GoldBand();
                b.Y0 = sy0 + s;
                b.Y1 = sy0 + e + 1;
                b.Lx = lx;
                b.Rx = rx;
                b.Score = score;
                b.MaxTrans = maxT;
                result.Add(b);
            }
            return result;
        }

        private static void DetectMainDialogue(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            // Dynamically locate centered gold speaker name in y = [spk_search_y0 .. spk_search_y1]
            // (1.x UI sits at ~0.78-0.83H, 2.x UI at ~0.71-0.77H, walking cutscenes at ~0.67-0.74H)
            int sy0 = (int)(H * p.Cfg("spk_search_y0", 0.66));
            int sy1 = (int)(H * p.Cfg("spk_search_y1", 0.855));
            int sx0 = (int)(W * p.Cfg("spk_search_x0", 0.28));
            int sx1 = (int)(W * p.Cfg("spk_search_x1", 0.72));
            int rad = Math.Max(2, (int)Math.Round(H / 270.0));
            int maxSpkH = Math.Max(14, (int)(H * 0.058));

            var rawBands = ScanGoldBands(buf, stride, W, H, sy0, sy1, sx0, sx1, false, 145, rad);
            var candidates = new List<GoldBand>();
            foreach (var rb in rawBands)
            {
                int bh = rb.Y1 - rb.Y0;
                if (bh > maxSpkH)
                {
                    // Tall merged gold band (e.g. campfire glow or sunlit golden ground):
                    // re-scan with edged-gold to isolate actual speaker strokes from smooth background glow.
                    var subBands = ScanGoldBands(buf, stride, W, H, rb.Y0, rb.Y1, sx0, sx1, true, 145, rad);
                    foreach (var sb in subBands)
                    {
                        int sbh = sb.Y1 - sb.Y0;
                        int sbw = sb.Rx - sb.Lx;
                        // Reject giant sunlit floor slabs that remain tall and wide even when edged
                        if (sbh > (int)(H * 0.080) && sbw > (int)(W * 0.28)) continue;
                        if (sbh > maxSpkH)
                        {
                            var trimmed = sb;
                            trimmed.Y0 = sb.Y1 - maxSpkH;
                            candidates.Add(trimmed);
                        }
                        else
                        {
                            candidates.Add(sb);
                        }
                    }
                }
                else
                {
                    candidates.Add(rb);
                }
            }

            // Filter valid speaker candidates
            var valid = new List<GoldBand>();
            foreach (var c in candidates)
            {
                int bw = c.Rx - c.Lx;
                if (bw < W * 0.015 || bw > W * 0.36) continue;
                int cx = (c.Lx + c.Rx) / 2;
                if (Math.Abs(cx - W / 2) > W * 0.16) continue;
                valid.Add(c);
            }
            if (valid.Count == 0) return;

            // Choose best speaker candidate:
            // If a compact centered band sits 0.015..0.068H above a wider/lower gold band (e.g. gold-highlighted
            // dialogue line 1 in stone dial scene), prefer the upper compact band as the true speaker name.
            int bestIdx = -1;
            double bestMetric = -1e9;
            for (int k = 0; k < valid.Count; k++)
            {
                var c = valid[k];
                int bw = c.Rx - c.Lx;
                int cx = (c.Lx + c.Rx) / 2;
                double cOff = Math.Abs(cx - W / 2.0) / W;

                bool isBelowCompactSpeaker = false;
                for (int j = 0; j < valid.Count; j++)
                {
                    if (j == k) continue;
                    var u = valid[j];
                    int gapY = c.Y0 - u.Y1;
                    int ubw = u.Rx - u.Lx;
                    int ucx = (u.Lx + u.Rx) / 2;
                    double uOff = Math.Abs(ucx - W / 2.0) / W;
                    if (gapY >= (int)(H * 0.012) && gapY <= (int)(H * 0.068) &&
                        ubw <= (int)(W * 0.22) && uOff <= 0.05 &&
                        (bw > ubw * 1.45 || cOff > uOff + 0.03 || c.Y0 >= (int)(H * 0.80)))
                    {
                        isBelowCompactSpeaker = true;
                        break;
                    }
                }
                if (isBelowCompactSpeaker) continue;

                // Favor centered, compact bands (typical speaker name width <= 0.22W)
                double metric = c.Score;
                if (cOff <= 0.04) metric += 600.0;
                else metric -= cOff * 4000.0;
                if (bw <= (int)(W * 0.22)) metric += 400.0;
                else metric -= ((double)bw / W - 0.22) * 3000.0;

                if (metric > bestMetric)
                {
                    bestMetric = metric;
                    bestIdx = k;
                }
            }
            if (bestIdx < 0) bestIdx = 0;

            var spk = valid[bestIdx];
            int bestY0 = spk.Y0, bestY1 = spk.Y1, bestLx = spk.Lx, bestRx = spk.Rx;

            // Dialogue text sits immediately below the gold speaker name
            int dlgY0 = FastBitmapUtil.Clamp(bestY1 + (int)(H * 0.005), 0, H - 10);
            int dlgY1 = FastBitmapUtil.Clamp(bestY1 + (int)(H * p.Cfg("dlg_height_below_spk", 0.175)), dlgY0 + 16, (int)(H * 0.992));
            int dlgX0 = (int)(W * p.Cfg("text_x0", 0.14));
            int dlgX1 = (int)(W * p.Cfg("text_x1", 0.86));
            var dlgRect = Rectangle.FromLTRB(dlgX0, dlgY0, dlgX1, dlgY1);

            int minL = (int)p.Cfg("text_min_luma", 172);
            int maxS = (int)p.Cfg("text_max_sat", 60);
            int darkNb = (int)p.Cfg("text_edge_dark_max", 125);
            int dlgCnt;
            bool[] dlgMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, dlgRect, minL, maxS, darkNb, rad, out dlgCnt);

            // Also preserve edged-gold highlighted keywords inside dialogue lines (e.g. gold terms in line 1)
            int rw = dlgRect.Width, rh = dlgRect.Height;
            for (int y = 0; y < rh; y++)
            {
                int py = dlgRect.Top + y;
                int rowOff = y * rw;
                for (int x = 0; x < rw; x++)
                {
                    if (dlgMask[rowOff + x]) continue;
                    if (IsEdgedGoldPx(buf, stride, W, H, dlgRect.Left + x, py, darkNb + 15, rad))
                    {
                        dlgMask[rowOff + x] = true;
                        if (((x | y) & 1) == 0) dlgCnt++;
                    }
                }
            }

            // Group rows with text stroke transitions (>= 6) into contiguous subtitle bands anchored near dlgY0.
            // This rejects bright floor/VFX noise far below a 1-line walking subtitle (e.g. boss combat VFX).
            var rowTr = new int[rh];
            int transRows = 0, maxRowTrans = 0;
            for (int y = 0; y < rh; y++)
            {
                int rowOff = y * rw;
                int tr = 0;
                bool prev = false;
                for (int x = 0; x < rw; x += 2)
                {
                    bool v = dlgMask[rowOff + x];
                    if (v != prev) { tr++; prev = v; }
                }
                rowTr[y] = tr;
                if (tr > maxRowTrans) maxRowTrans = tr;
                if (tr >= 6) transRows++;
            }

            if (maxRowTrans < (int)p.Cfg("text_min_max_trans", 12) || transRows < (int)p.Cfg("text_min_trans_rows", 5))
                return;

            // Keep only the contiguous subtitle block starting near the top of dlgRect (max inter-line gap 0.036H)
            int firstGoodY = -1;
            for (int y = 0; y < rh; y++)
            {
                if (rowTr[y] >= 6) { firstGoodY = y; break; }
            }
            if (firstGoodY >= 0 && firstGoodY <= (int)(H * 0.055))
            {
                int maxLineGap = Math.Max(8, (int)(H * 0.036));
                int maxBlockH = Math.Max(40, (int)(H * 0.125));
                int lastGoodY = firstGoodY;
                for (int y = firstGoodY + 1; y < rh; y++)
                {
                    if (rowTr[y] >= 6)
                    {
                        if (y - lastGoodY > maxLineGap || y - firstGoodY > maxBlockH) break;
                        lastGoodY = y;
                    }
                }
                int cutY = Math.Min(rh, lastGoodY + Math.Max(4, H / 180));
                for (int y = cutY; y < rh; y++)
                    Array.Clear(dlgMask, y * rw, rw);
            }

            int cleanCnt;
            Rectangle tightLocal = FastBitmapUtil.IsolateSubtitleText(dlgMask, rw, rh, 6, out cleanCnt);
            var tightRoi = new Rectangle(dlgRect.Left + tightLocal.Left, dlgRect.Top + tightLocal.Top, tightLocal.Width, tightLocal.Height);

            // Reject severely off-center bottom-right PC skill HUD false positives
            int dlgCx = tightRoi.Left + tightRoi.Width / 2;
            if (Math.Abs(dlgCx - W / 2) > W * 0.145) return;

            bool[] tightMask = FastBitmapUtil.CropMask(dlgMask, rw, tightLocal);

            // Build normalized speaker ROI with slight horizontal padding
            int padX = Math.Max(6, (int)(W * 0.012));
            int padY = Math.Max(3, (int)(H * 0.006));
            var spkRect = Rectangle.FromLTRB(
                FastBitmapUtil.Clamp(bestLx - padX, 0, W),
                FastBitmapUtil.Clamp(bestY0 - padY, 0, H),
                FastBitmapUtil.Clamp(bestRx + padX, 0, W),
                FastBitmapUtil.Clamp(bestY1 + padY, 0, H));
            int spkCnt;
            bool[] spkMask = FastBitmapUtil.BuildMask(spkRect, (x, y) => IsGoldSpeakerPx(buf, stride, x, y), out spkCnt);

            snap.HasDialogue = true;
            snap.SpeakerRoi = spkRect;
            snap.DialogueRoi = tightRoi;
            snap.DialogueWhiteCount = cleanCnt;
            string spkSig = FastBitmapUtil.StableGridSig(spkMask, spkRect.Width, spkRect.Height, 8, 1);
            string dlgSig = FastBitmapUtil.StableGridSig(dlgMask, rw, rh, 32, 6);
            snap.DialogueSignature = spkSig + "|" + dlgSig;
            edits.Add(new KeyValuePair<Rectangle, bool[]>(spkRect, spkMask));
            edits.Add(new KeyValuePair<Rectangle, bool[]>(tightRoi, tightMask));
        }

        private static void DetectSpeakerlessSubtitle(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            // Non-letterboxed speakerless subtitles (bright parchment CG, full-frame cutscene, outdoor narrator).
            // Distinguished from exploration/combat HUD by strict horizontal centering (|cx - 0.50W| <= 0.045W)
            // and strong edged-white stroke density (maxTr >= 42, transRows >= 12).
            int dx0 = (int)(W * p.Cfg("spkless_x0", 0.08));
            int dx1 = (int)(W * p.Cfg("spkless_x1", 0.92));
            int dy0 = (int)(H * p.Cfg("spkless_y0", 0.825));
            int dy1 = (int)(H * p.Cfg("spkless_y1", 0.968));
            var roi = Rectangle.FromLTRB(dx0, dy0, dx1, dy1);
            int rw = roi.Width, rh = roi.Height;
            if (rw < 40 || rh < 20) return;

            int rad = Math.Max(2, (int)Math.Round(H / 270.0));
            int minL = (int)p.Cfg("spkless_min_luma", 185);
            int maxS = (int)p.Cfg("spkless_max_sat", 50);
            int darkNb = (int)p.Cfg("spkless_edge_dark_max", 120);
            int cnt;
            bool[] mask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, roi, minL, maxS, darkNb, rad, out cnt);

            int stepX = Math.Max(1, rw / 800);
            int transRows = 0, maxRowTrans = 0;
            int minX = rw, maxX = -1, minY = rh, maxY = -1;
            for (int y = 0; y < rh; y++)
            {
                int rowOff = y * rw;
                int tr = 0;
                bool prev = false;
                for (int x = 0; x < rw; x += stepX)
                {
                    bool v = mask[rowOff + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr > maxRowTrans) maxRowTrans = tr;
                if (tr >= 8)
                {
                    transRows++;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    for (int x = 0; x < rw; x++)
                    {
                        if (mask[rowOff + x])
                        {
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                        }
                    }
                }
            }

            int minTransRows = Math.Max((int)p.Cfg("spkless_min_trans_rows", 12), (int)(H * 0.011));
            if (maxRowTrans < (int)p.Cfg("spkless_min_max_trans", 42) || transRows < minTransRows)
                return;
            if (maxX <= minX || maxY <= minY) return;

            double cx = ((minX + maxX) * 0.5 + dx0) / W;
            if (Math.Abs(cx - 0.50) > p.Cfg("spkless_max_center_off", 0.045)) return;

            int cleanCnt;
            Rectangle tightLocal = FastBitmapUtil.IsolateSubtitleText(mask, rw, rh, 8, out cleanCnt);
            var tightRoi = new Rectangle(roi.Left + tightLocal.Left, roi.Top + tightLocal.Top, tightLocal.Width, tightLocal.Height);
            bool[] tightMask = FastBitmapUtil.CropMask(mask, rw, tightLocal);

            snap.HasDialogue = true;
            snap.SpeakerText = "";
            snap.DialogueRoi = tightRoi;
            snap.DialogueWhiteCount = cleanCnt;
            snap.DialogueSignature = "spkless:N|" + FastBitmapUtil.StableGridSig(mask, rw, rh, 32, 6);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(tightRoi, tightMask));
        }

        private static double EstimatePeakLuma(byte[] buf, int stride, int W, int H)
        {
            var samples = new List<int>(400);
            int stepX = Math.Max(1, W / 24);
            int stepY = Math.Max(1, H / 16);
            for (int y = stepY / 2; y < H; y += stepY)
            {
                int rowOff = y * stride;
                for (int x = stepX / 2; x < W; x += stepX)
                {
                    int off = rowOff + x * 4;
                    int l = (buf[off + 2] * 77 + buf[off + 1] * 150 + buf[off] * 29) >> 8;
                    samples.Add(l);
                }
            }
            if (samples.Count == 0) return 220.0;
            samples.Sort();
            int idx = Math.Min(samples.Count - 1, (int)(samples.Count * 0.99));
            return samples[idx];
        }

        private static void DetectTopLeftQuest(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            // Adapt thresholds when the entire frame is dimmed (e.g. fade-in/night interior where p99 < 120)
            double p99 = EstimatePeakLuma(buf, stride, W, H);
            double scale = p99 < 120.0 ? Math.Max(0.28, p99 / 210.0) : 1.0;

            // Search for gold (main/world) or purple/magenta (companion story) quest icon at top-left
            int ix0 = (int)(W * p.Cfg("quest_icon_x0", 0.006));
            int ix1 = (int)(W * p.Cfg("quest_icon_x1", 0.035));
            int iy0 = (int)(H * p.Cfg("quest_icon_y0", 0.215));
            int iy1 = (int)(H * p.Cfg("quest_icon_y1", 0.290));
            int iw = ix1 - ix0, ih = iy1 - iy0;
            if (iw < 6 || ih < 6) return;

            var goldGrid = new byte[iw * ih];
            var purpGrid = new byte[iw * ih];
            int gR = (int)(175 * scale), gG = (int)(140 * scale), gRB = (int)(50 * scale), gGB = (int)(30 * scale);
            int pR = (int)(120 * scale), pB = (int)(140 * scale), pBG = (int)(35 * scale), pRG = (int)(20 * scale);

            for (int y = 0; y < ih; y++)
            {
                int rowOff = (iy0 + y) * stride;
                int gRow = y * iw;
                for (int x = 0; x < iw; x++)
                {
                    int off = rowOff + (ix0 + x) * 4;
                    int b = buf[off], g = buf[off + 1], r = buf[off + 2];
                    if (r >= gR && g >= gG && (r - b) >= gRB && (g - b) >= gGB && r >= g)
                        goldGrid[gRow + x] = 1;
                    else if (r >= pR && b >= pB && (b - g) >= pBG && (r - g) >= pRG)
                        purpGrid[gRow + x] = 1;
                }
            }

            // Sliding compact icon window (0.019W x 0.036H) to handle slight horizontal/vertical shifts
            // while rejecting hollow combat challenge rings (e.g. Tacet Field ring < 0.255 on normal frames)
            int winW = Math.Max(6, Math.Min(iw, (int)(W * 0.019)));
            int winH = Math.Max(6, Math.Min(ih, (int)(H * 0.036)));
            double bestGold = 0.0, bestPurp = 0.0;
            int bestIconY = iy0;
            int stepWin = Math.Max(1, winH / 16);
            int winArea = Math.Max(1, winW * winH);
            for (int wy = 0; wy <= ih - winH; wy += stepWin)
            {
                for (int wx = 0; wx <= iw - winW; wx += stepWin)
                {
                    int gc = 0, pc = 0;
                    for (int dy = 0; dy < winH; dy++)
                    {
                        int ro = (wy + dy) * iw + wx;
                        for (int dx = 0; dx < winW; dx++)
                        {
                            gc += goldGrid[ro + dx];
                            pc += purpGrid[ro + dx];
                        }
                    }
                    double gf = (double)gc / winArea;
                    double pf = (double)pc / winArea;
                    if (gf > bestGold) { bestGold = gf; if (gf >= bestPurp) bestIconY = iy0 + wy; }
                    if (pf > bestPurp) { bestPurp = pf; if (pf > bestGold) bestIconY = iy0 + wy; }
                }
            }

            double minCov = scale < 0.99 ? p.Cfg("quest_icon_dim_min_cov", 0.18) : p.Cfg("quest_icon_min_cov", 0.255);
            if (Math.Max(bestGold, bestPurp) < minCov) return;

            // Objective title + sub-objectives (up to 4 lines); dynamically stops before yellow distance text ("109M ▲")
            int qx0 = (int)(W * p.Cfg("quest_x0", 0.025));
            int qx1 = (int)(W * p.Cfg("quest_x1", 0.285));
            int qy0 = FastBitmapUtil.Clamp(Math.Min((int)(H * p.Cfg("quest_y0", 0.238)), bestIconY - (int)(H * 0.004)), 0, H - 20);
            int qy1 = (int)(H * p.Cfg("quest_y1", 0.405));

            // Detect gold/yellow distance counter ("19M ▲", "109M ▲", "32M") below the title and stop qy1 above it
            int distScanY0 = Math.Max(qy0 + (int)(H * 0.032), (int)(H * 0.282));
            int distScanX1 = Math.Min(qx1, (int)(W * 0.135));
            int distCutY = qy1;
            int minDistPx = Math.Max(5, (int)(W * 0.004));
            int consecDist = 0;
            for (int y = distScanY0; y < qy1; y++)
            {
                int rowOff = y * stride;
                int yCnt = 0;
                for (int x = qx0; x < distScanX1; x++)
                {
                    int off = rowOff + x * 4;
                    int b = buf[off], g = buf[off + 1], r = buf[off + 2];
                    if (r >= (int)(160 * scale) && g >= (int)(130 * scale) && (r - b) >= (int)(45 * scale) && (g - b) >= (int)(25 * scale))
                        yCnt++;
                }
                if (yCnt >= minDistPx)
                {
                    consecDist++;
                    if (consecDist >= Math.Max(3, H / 300))
                    {
                        distCutY = Math.Max(qy0 + (int)(H * 0.032), y - consecDist - 2);
                        break;
                    }
                }
                else
                {
                    consecDist = 0;
                }
            }
            qy1 = distCutY;

            var roi = Rectangle.FromLTRB(qx0, qy0, qx1, qy1);
            int rad = Math.Max(2, (int)Math.Round(H / 270.0));
            int qMinL = (int)(170 * scale);
            int qDarkNb = (int)(140 * scale);
            int qCnt;
            bool[] qMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, roi, qMinL, 60, qDarkNb, rad, out qCnt);

            int rw = roi.Width, rh = roi.Height;
            int transRows = 0, maxRowTrans = 0;
            for (int y = 0; y < rh; y++)
            {
                int rowOff = y * rw;
                int tr = 0; bool prev = false;
                for (int x = 0; x < rw; x += 2)
                {
                    bool v = qMask[rowOff + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr > maxRowTrans) maxRowTrans = tr;
                if (tr >= 4) transRows++;
            }
            if (maxRowTrans < (int)p.Cfg("quest_min_max_trans", 10) || transRows < (int)p.Cfg("quest_min_trans_rows", 6))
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

        private static void DetectChoices(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int y0 = (int)(H * p.Cfg("choice_y0", 0.42));
            int y1 = (int)(H * p.Cfg("choice_y1", 0.775));
            int iconX0 = (int)(W * p.Cfg("choice_icon_x0", 0.642));
            int iconX1 = (int)(W * p.Cfg("choice_icon_x1", 0.715));
            int bgX0 = (int)(W * p.Cfg("choice_bg_x0", 0.640));
            int bgX1 = (int)(W * p.Cfg("choice_bg_x1", 0.810));
            int cropX1 = (int)(W * p.Cfg("choice_crop_x1", 0.94));
            int darkMax = (int)p.Cfg("choice_dark_max", 148);

            int nRows = y1 - y0;
            if (nRows <= 10) return;

            var isPillRow = new bool[nRows];
            var isBrightPillRow = new bool[nRows];
            var rowMedL = new int[nRows];
            int bgStep = Math.Max(2, (bgX1 - bgX0) / 80);
            for (int r = 0; r < nRows; r++)
            {
                int y = y0 + r;
                int dark = 0, tot = 0, sampled = 0;
                int brightNeutral = 0, sumL = 0;
                for (int x = bgX0; x < bgX1; x += bgStep)
                {
                    int l = FastBitmapUtil.Luma(buf, stride, x, y);
                    int s = FastBitmapUtil.Sat(buf, stride, x, y);
                    sampled++;
                    sumL += l;
                    if (l >= 150 && s <= 32) brightNeutral++;
                    // Exclude white text/icon pixels so text inside the pill does not dilute dark-background coverage
                    if (l >= 195 && s <= 45) continue;
                    tot++;
                    if (l <= darkMax) dark++;
                }
                rowMedL[r] = sampled > 0 ? sumL / sampled : 0;
                // Require non-white pixels to be at least 48% of the row (rejects bright white eyes/faces like 32)
                if (sampled > 0 && tot >= sampled * 0.48 && tot >= 10 && (double)dark / tot >= 0.62)
                    isPillRow[r] = true;
                if (sampled >= 12 && (double)brightNeutral / sampled >= 0.72 && rowMedL[r] >= 155)
                    isBrightPillRow[r] = true;
            }

            // Stop scanning each icon row right after the icon (maxIconW) so choice text immediately beside it isn't eaten.
            // Require a dark pixel before the icon run so bright scenery bleeding across iconX0 is skipped.
            // Allow light cyan/blue interact icons ([?] quest icon) via L >= 150 && Sat <= 75.
            var iconRow = new bool[nRows];
            var iconRight = new int[nRows];
            int maxIconW = Math.Max(14, (int)(W * 0.036));
            int minIconW = Math.Max(3, (int)(W * 0.0055));
            int maxIconGap = Math.Max(5, W / 180);
            for (int r = 0; r < nRows; r++)
            {
                if (!isPillRow[r]) continue;
                int y = y0 + r;
                int wCnt = 0, firstX = -1, lastX = iconX0, gapX = 0;
                bool seenDark = (FastBitmapUtil.Luma(buf, stride, Math.Max(0, iconX0 - 1), y) < 155);
                for (int x = iconX0; x < iconX1; x++)
                {
                    int off = y * stride + x * 4;
                    int cb = buf[off], cg = buf[off + 1], cr = buf[off + 2];
                    int l = (cr * 77 + cg * 150 + cb * 29) >> 8;
                    int maxC = cr > cg ? (cr > cb ? cr : cb) : (cg > cb ? cg : cb);
                    int minC = cr < cg ? (cr < cb ? cr : cb) : (cg < cb ? cg : cb);
                    int s = maxC - minC;
                    bool isW = (l >= 185 && s <= 50) || (l >= 145 && s <= 75 && cb >= 150 && cb >= cr + 2 && cg >= cr);
                    if (!seenDark)
                    {
                        if (!isW && l < 155) seenDark = true;
                        continue;
                    }
                    if (isW)
                    {
                        if (firstX < 0) firstX = x;
                        if (x - firstX > maxIconW) { if (gapX >= 2 && wCnt >= minIconW) break; wCnt = 0; break; }
                        wCnt++; lastX = x; gapX = 0;
                    }
                    else if (firstX >= 0)
                    {
                        gapX++;
                        if (gapX > maxIconGap)
                        {
                            if (wCnt >= minIconW) break;
                            wCnt = 0; firstX = -1; lastX = iconX0; gapX = 0;
                        }
                    }
                }
                if (wCnt >= minIconW)
                {
                    iconRow[r] = true;
                    iconRight[r] = lastX;
                }
            }

            var rects = new List<Rectangle>();
            var sigParts = new List<string>();
            var candEdits = new List<KeyValuePair<Rectangle, bool[]>>();
            int minIconH = Math.Max(6, (int)(H * 0.013));
            int maxIconH = Math.Max(minIconH + 8, (int)(H * 0.055));
            int rad = Math.Max(2, (int)Math.Round(H / 270.0));

            // Collect candidate icon bands; spacing 0.038H allows 4-choice tight stacks (0.046H apart)
            // while still collapsing 2-line wrapped choices (< 0.030H between icon and text line).
            var bands = new List<int[]>(); // { s, e, maxR }
            int minPillSpacing = (int)(H * p.Cfg("choice_min_spacing", 0.038));
            int i = 0;
            while (i < nRows)
            {
                if (!iconRow[i]) { i++; continue; }
                int s = i, e = i, gap = 0, refR = iconRight[i];
                int maxShiftX = Math.Max(8, (int)(W * 0.014));
                var rights = new List<int>();
                while (i < nRows)
                {
                    if (iconRow[i] && Math.Abs(iconRight[i] - refR) <= maxShiftX)
                    {
                        gap = 0; e = i; rights.Add(iconRight[i]);
                    }
                    else
                    {
                        gap++;
                        if (gap > Math.Max(3, H / 180)) break;
                    }
                    i++;
                }
                rights.Sort();
                int maxR = rights.Count > 0 ? rights[(rights.Count * 2) / 3] : iconX0;
                int ih = e - s + 1;
                if (ih < minIconH || ih > maxIconH) continue;

                int curCy = (s + e) / 2;
                if (bands.Count > 0)
                {
                    var prev = bands[bands.Count - 1];
                    int prevCy = (prev[0] + prev[1]) / 2;
                    if (curCy - prevCy < minPillSpacing)
                    {
                        if (maxR < prev[2]) bands[bands.Count - 1] = new[] { s, e, maxR };
                        continue;
                    }
                }
                bands.Add(new[] { s, e, maxR });
            }

            foreach (var band in bands)
            {
                int s = band[0], e = band[1], maxR = band[2];
                int cy = (s + e) / 2;
                int maxHalf = (int)(H * p.Cfg("choice_max_half", 0.044));
                int topR = s, botR = e;
                while (topR > 0 && cy - topR < maxHalf && isPillRow[topR - 1]) topR--;
                while (botR < nRows - 1 && botR - cy < maxHalf && isPillRow[botR + 1]) botR++;
                int bandTop = y0 + Math.Max(topR, s - (int)(H * 0.030));
                int bandBot = y0 + Math.Min(botR, e + (int)(H * 0.034)) + 1;

                if (rects.Count > 0 && bandTop < rects[rects.Count - 1].Bottom + 2)
                    bandTop = rects[rects.Count - 1].Bottom + 2;
                int minPillH = Math.Max(minIconH, (int)(H * 0.028));
                if (bandBot - bandTop < minPillH) continue;

                int textX0 = FastBitmapUtil.Clamp(maxR + (int)(W * 0.005), iconX0, cropX1 - 20);
                var rect = Rectangle.FromLTRB(textX0, bandTop, cropX1, bandBot);

                // Verify dark pill backing consistency, low chroma, and luma uniformity inside the pill
                // (rejects colorful 3D foliage/scenery/face FPs while preserving translucent pills over warm campfire glow)
                int darkCheckX1 = Math.Min(cropX1, textX0 + (int)(W * 0.18));
                int dBg = 0, dTot = 0, dSampled = 0;
                double sumL = 0, sumL2 = 0;
                var satVals = new List<int>(160);
                int dStepX = Math.Max(2, (darkCheckX1 - textX0) / 40);
                int dStepY = Math.Max(2, rect.Height / 10);
                for (int yy = rect.Top + 2; yy < rect.Bottom - 2; yy += dStepY)
                {
                    for (int xx = textX0; xx < darkCheckX1; xx += dStepX)
                    {
                        dSampled++;
                        int l = FastBitmapUtil.Luma(buf, stride, xx, yy);
                        int st = FastBitmapUtil.Sat(buf, stride, xx, yy);
                        if (l >= 180 && st <= 55) continue;
                        dTot++;
                        sumL += l;
                        sumL2 += (double)l * l;
                        satVals.Add(st);
                        if (l <= darkMax + 10) dBg++;
                    }
                }
                if (dSampled < 12 || dTot < dSampled * 0.50 || (double)dBg / dTot < 0.72) continue;
                satVals.Sort();
                int medS = satVals[satVals.Count / 2];
                double meanL = sumL / dTot;
                double stdL = Math.Sqrt(Math.Max(0.0, sumL2 / dTot - meanL * meanL));
                if (medS > 56 || (medS > 38 && stdL > 22.0)) continue;
                if (!snap.HasDialogue && medS > 28) continue;

                // Also verify full-width dark pill bar continuity across x=[0.65..0.90]
                int barX0 = (int)(W * 0.65), barX1 = (int)(W * 0.90);
                int barY0 = rect.Top + rect.Height / 4, barY1 = rect.Top + (rect.Height * 3) / 4;
                int bDark = 0, bTot = 0;
                int bStepX = Math.Max(2, (barX1 - barX0) / 48);
                int bStepY = Math.Max(1, (barY1 - barY0) / 6);
                for (int yy = barY0; yy < barY1; yy += bStepY)
                {
                    for (int xx = barX0; xx < barX1; xx += bStepX)
                    {
                        int l = FastBitmapUtil.Luma(buf, stride, xx, yy);
                        int st = FastBitmapUtil.Sat(buf, stride, xx, yy);
                        if (l >= 180 && st <= 55) continue;
                        bTot++;
                        if (l <= darkMax) bDark++;
                    }
                }
                if (bTot < 10 || (double)bDark / bTot < 0.72) continue;

                int tCnt;
                bool[] mask = FastBitmapUtil.BuildMask(rect, (x, y) => FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, 175, 55, 155, rad), out tCnt);
                int trStepX = Math.Max(1, rect.Width / 520);
                int trRows = 0, maxTr = 0;
                for (int yy = 0; yy < rect.Height; yy++)
                {
                    int tr = 0; bool prev = false; int off = yy * rect.Width;
                    for (int xx = 0; xx < rect.Width; xx += trStepX)
                    {
                        bool v = mask[off + xx];
                        if (v != prev) { tr++; prev = v; }
                    }
                    if (tr > maxTr) maxTr = tr;
                    if (tr >= 4) trRows++;
                }
                int minTrRows = Math.Max(4, (int)(H * 0.0046));
                if (maxTr < 8 || trRows < minTrRows) continue;

                // Reject scattered bright background blobs: real pill text starts near textX0 (within 0.06W of icon)
                int firstTextX = rect.Width;
                for (int yy = 0; yy < rect.Height; yy++)
                {
                    int off = yy * rect.Width;
                    for (int xx = 0; xx < rect.Width; xx++)
                    {
                        if (mask[off + xx]) { if (xx < firstTextX) firstTextX = xx; break; }
                    }
                }
                if (firstTextX > (int)(W * 0.075)) continue;

                rects.Add(rect);
                sigParts.Add(string.Format("{0}:{1}", bandTop * 50 / H, (bandBot - bandTop) * 50 / H));
                candEdits.Add(new KeyValuePair<Rectangle, bool[]>(rect, mask));
            }

            // Secondary path: bright off-white selected/hovered PC choice pill (dark text on neutral light bar)
            int minBrightH = Math.Max(14, (int)(H * 0.030));
            int maxBrightH = Math.Max(minBrightH + 10, (int)(H * 0.088));
            int bi = 0;
            while (bi < nRows)
            {
                if (!isBrightPillRow[bi]) { bi++; continue; }
                int bs = bi, be = bi, bgap = 0;
                while (bi < nRows)
                {
                    if (isBrightPillRow[bi]) { bgap = 0; be = bi; }
                    else { bgap++; if (bgap > 2) break; }
                    bi++;
                }
                int bh = be - bs + 1;
                if (bh < minBrightH || bh > maxBrightH) continue;

                int bandTop = y0 + bs;
                int bandBot = y0 + be + 1;
                // Skip if overlapping an already detected dark pill
                bool overlaps = false;
                foreach (var ex in rects)
                {
                    if (bandTop < ex.Bottom && bandBot > ex.Top) { overlaps = true; break; }
                }
                if (overlaps) continue;

                // Require a crisp horizontal pill step: darker background immediately above AND below the bright bar
                int pillSum = 0;
                for (int r = bs; r <= be; r++) pillSum += rowMedL[r];
                int pillAvgL = pillSum / bh;
                int margin = Math.Max(4, (int)(H * 0.012));
                int abvTop = Math.Max(0, bandTop - margin - 4);
                int abvBot = Math.Max(abvTop + 1, bandTop - 3);
                int blwTop = Math.Min(H - 1, bandBot + 3);
                int blwBot = Math.Min(H, bandBot + margin + 4);
                double avgAbv = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, bgX0, abvTop, bgX1, abvBot);
                double avgBlw = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, bgX0, blwTop, bgX1, blwBot);
                if (pillAvgL - avgAbv < 30.0 || pillAvgL - avgBlw < 30.0) continue;

                int textX0 = (int)(W * 0.678);
                var rect = Rectangle.FromLTRB(textX0, bandTop, cropX1, bandBot);
                int darkTextMax = pillAvgL - 18;
                int tCnt;
                bool[] mask = FastBitmapUtil.BuildMask(rect, (x, y) => FastBitmapUtil.Luma(buf, stride, x, y) <= darkTextMax, out tCnt);
                int trStepX = Math.Max(1, rect.Width / 520);
                int minBrightTrRows = Math.Max(4, (int)(H * 0.0055));
                int trRows = 0, maxTr = 0;
                for (int yy = 0; yy < rect.Height; yy++)
                {
                    int tr = 0; bool prev = false; int off = yy * rect.Width;
                    for (int xx = 0; xx < rect.Width; xx += trStepX)
                    {
                        bool v = mask[off + xx];
                        if (v != prev) { tr++; prev = v; }
                    }
                    if (tr > maxTr) maxTr = tr;
                    if (tr >= 6) trRows++;
                }
                if (maxTr < 10 || trRows < minBrightTrRows) continue;

                rects.Add(rect);
                sigParts.Add(string.Format("B{0}:{1}", bandTop * 50 / H, (bandBot - bandTop) * 50 / H));
                candEdits.Add(new KeyValuePair<Rectangle, bool[]>(rect, mask));
            }

            if (rects.Count > 0 && rects.Count <= (int)p.Cfg("choice_max_count", 5))
            {
                // Keep choices and signatures aligned top-to-bottom
                if (rects.Count > 1)
                {
                    var order = new int[rects.Count];
                    for (int k = 0; k < order.Length; k++) order[k] = k;
                    Array.Sort(order, (a, b) => rects[a].Top.CompareTo(rects[b].Top));
                    var sRects = new List<Rectangle>(rects.Count);
                    var sSigs = new List<string>(sigParts.Count);
                    var sEdits = new List<KeyValuePair<Rectangle, bool[]>>(candEdits.Count);
                    for (int k = 0; k < order.Length; k++)
                    {
                        sRects.Add(rects[order[k]]);
                        sSigs.Add(sigParts[order[k]]);
                        sEdits.Add(candEdits[order[k]]);
                    }
                    rects = sRects;
                    sigParts = sSigs;
                    candEdits = sEdits;
                }
                edits.AddRange(candEdits);
                snap.HasChoices = true;
                snap.ChoiceRects = rects;
                snap.ChoicesSignature = string.Join("|", sigParts.ToArray());
            }
        }
    }
}
