using System;
using System.Collections.Generic;
using System.Drawing;

namespace GameTranslator
{
    // Silver Palace (白銀の城) Story, Overworld, Boss CG & Tutorial Detector.
    // Supports:
    //   1) Inline speaker + dialogue subtitles ("話者・肩書き: 台詞") over dark translucent bottom bar (y ~0.815..0.95).
    //      SpeakerText is set to "" so OCR captures the full inline "話者: 台詞" without mid-line split.
    //   2) Boss / cutscene subtitles at bottom.
    //   3) Dark-backdrop tutorial / modal explanation screens (y ~0.70..0.88).
    //   4) Black-screen centered narration & right-side choice pills.
    // All coordinates are relative (0..1); tunables live in games/silver_palace/profile.json "detector_config".
    public class SilverPalaceDetector : IGameDetector
    {
        public DetectionSnapshot Analyze(Bitmap frame, GameProfile p)
        {
            var snap = new DetectionSnapshot();
            if (frame == null || frame.Width < 320 || frame.Height < 180) return snap;

            int W = frame.Width, H = frame.Height;
            int stride;
            byte[] buf = FastBitmapUtil.ExtractBgraBytes(frame, out stride);
            var edits = new List<KeyValuePair<Rectangle, bool[]>>();

            // 1) Center black-screen narration
            if (p.Cfg("center_enabled", 1) >= 0.5 && DetectCenterNarration(buf, stride, W, H, p, snap, edits))
            {
                snap.BinarizeMasks = edits;
                return snap;
            }

            // 1b) Dark purple-mist full-screen document / letter / newspaper / dossier reader
            if (p.Cfg("document_enabled", 1) >= 0.5 && DetectDarkDocument(buf, stride, W, H, p, snap, edits))
            {
                snap.BinarizeMasks = edits;
                return snap;
            }

            // 1c) Light-paper mail / letter box reader (Sparrow Mail & System Mail)
            if (p.Cfg("mail_enabled", 1) >= 0.5 && DetectMailLetter(buf, stride, W, H, p, snap, edits))
            {
                snap.BinarizeMasks = edits;
                return snap;
            }

            // 2) Bottom inline dialogue / overworld / investigation / boss CG subtitle
            DetectBottomSubtitle(buf, stride, W, H, p, snap, edits);

            // 2b) Bright-backdrop fallback (e.g. detective vision): anchored strictly on inline gold speaker prefix
            if (!snap.HasDialogue && p.Cfg("bright_gold_fallback", 1) >= 0.5)
                DetectInlineGoldSubtitle(buf, stride, W, H, p, snap, edits);

            // 3) Right-side choice pills (both with and without bottom dialogue)
            if (snap.HasDialogue || p.Cfg("choice_require_dialogue", 0) < 0.5)
                DetectChoices(buf, stride, W, H, p, snap, edits);

            // 4) Top-left exploration quest objective tracker (when no dialogue or choice is active)
            if (!snap.HasDialogue && !snap.HasChoices && p.Cfg("quest_enabled", 1) >= 0.5)
                DetectTopLeftQuest(buf, stride, W, H, p, snap, edits);

            // 5) Dark-backdrop tutorial / explanation modal (only when no dialogue, quest, or choices are active)
            if (!snap.HasDialogue && !snap.HasChoices && p.Cfg("tutorial_enabled", 1) >= 0.5)
                DetectDarkTutorial(buf, stride, W, H, p, snap, edits);

            snap.BinarizeMasks = edits;
            return snap;
        }

        private static bool DetectCenterNarration(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int bgMaxL = (int)p.Cfg("center_bg_max_luma", 35);
            double dTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.08), (int)(W * 0.92), (int)(H * 0.24), bgMaxL);
            double dBot = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.78), (int)(W * 0.92), (int)(H * 0.92), bgMaxL);
            double dLft = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.03), (int)(H * 0.24), (int)(W * 0.14), (int)(H * 0.78), bgMaxL);
            double dRgt = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.86), (int)(H * 0.24), (int)(W * 0.97), (int)(H * 0.78), bgMaxL);
            double outerDark = (dTop + dBot + dLft + dRgt) * 0.25;
            if (outerDark < p.Cfg("center_dark_cov", 0.92)) return false;

            int zx0 = (int)(W * p.Cfg("center_x0", 0.14));
            int zx1 = (int)(W * p.Cfg("center_x1", 0.86));
            int zy0 = (int)(H * p.Cfg("center_y0", 0.26));
            int zy1 = (int)(H * p.Cfg("center_y1", 0.74));
            var roi = Rectangle.FromLTRB(zx0, zy0, zx1, zy1);
            int cnt;
            bool[] mask = FastBitmapUtil.BuildMask(roi, (x, y) => FastBitmapUtil.Luma(buf, stride, x, y) >= 170 && FastBitmapUtil.Sat(buf, stride, x, y) <= 55, out cnt);
            double cov = cnt / Math.Max(1.0, (roi.Width * roi.Height) / 4.0);
            if (cov < 0.002 || cov > 0.20) return false;

            snap.HasDialogue = true;
            snap.DialogueRoi = roi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = "center:N|" + FastBitmapUtil.GridSig(mask, roi.Width, roi.Height, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(roi, mask));
            return true;
        }


        private static bool DetectDarkDocument(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            // Dark textured full-screen reader (Style 1A/1B): pure dark top-left, left & right margins,
            // bottom purple mist glow (y=0.84..0.99), and top-right gold 4-point star close icon.
            int bgMaxL = (int)p.Cfg("doc_bg_max_luma", 45);
            double dTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H,
                (int)(W * 0.02), (int)(H * 0.04), (int)(W * 0.16), (int)(H * 0.18), bgMaxL);
            double dLft = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H,
                (int)(W * 0.02), (int)(H * 0.20), (int)(W * 0.14), (int)(H * 0.80), bgMaxL);
            double dRgt = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H,
                (int)(W * 0.86), (int)(H * 0.20), (int)(W * 0.98), (int)(H * 0.80), bgMaxL);
            if (dTop < 0.94 || dLft < 0.95 || dRgt < 0.95) return false;

            int pmX0 = (int)(W * 0.15), pmX1 = (int)(W * 0.95);
            int pmY0 = (int)(H * 0.84), pmY1 = (int)(H * 0.99);
            int pmHit = 0, pmTot = 0;
            for (int y = pmY0; y < pmY1; y += 3)
            {
                for (int x = pmX0; x < pmX1; x += 3)
                {
                    pmTot++;
                    int idx = y * stride + x * 4;
                    if (buf[idx] - buf[idx + 1] >= 10) pmHit++;
                }
            }
            if (pmTot == 0 || (double)pmHit / pmTot < 0.70) return false;

            int gx0 = (int)(W * 0.935), gx1 = (int)(W * 0.985);
            int gy0 = (int)(H * 0.020), gy1 = (int)(H * 0.095);
            int gHit = 0, gTot = 0;
            for (int y = gy0; y < gy1; y += 2)
            {
                for (int x = gx0; x < gx1; x += 2)
                {
                    gTot++;
                    int idx = y * stride + x * 4;
                    int b = buf[idx], g = buf[idx + 1], r = buf[idx + 2];
                    if (r >= 155 && g >= 135 && (r - b) >= 25) gHit++;
                }
            }
            double trGold = gTot > 0 ? (double)gHit / gTot : 0.0;
            if (trGold < 0.015 || trGold > 0.25) return false;

            // Body + gold title region (excludes top-right star close icon & bottom-left UID)
            var roi = Rectangle.FromLTRB((int)(W * 0.16), (int)(H * 0.07), (int)(W * 0.85), (int)(H * 0.89));
            int rad = Math.Max(2, Math.Min(5, (int)Math.Round(H / 260.0)));
            int cnt;
            bool[] mask = FastBitmapUtil.BuildMask(roi, (x, y) => {
                int idx = y * stride + x * 4;
                int b = buf[idx], g = buf[idx + 1], r = buf[idx + 2];
                int l = (r * 77 + g * 150 + b * 29) >> 8;
                int mx = Math.Max(r, Math.Max(g, b));
                int mn = Math.Min(r, Math.Min(g, b));
                bool isWhite = l >= 165 && (mx - mn) <= 55;
                bool isGold = r >= 165 && g >= 135 && (r - b) >= 35 && l >= 135;
                return (isWhite || isGold) && FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, 135, 165, 90, rad);
            }, out cnt);

            double cov = cnt / Math.Max(1.0, (roi.Width * roi.Height) / 4.0);
            if (cov < 0.001 || cov > 0.38) return false;

            snap.HasDialogue = true;
            snap.DialogueRoi = roi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = "doc:N|" + FastBitmapUtil.GridSig(mask, roi.Width, roi.Height, 48, 12);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(roi, mask));
            return true;
        }

        private static bool DetectMailLetter(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            // Light-paper mail / letter box reader (Sparrow Mail & System Mail):
            // dark left sidebar, dark top header bar, large light low-saturation paper sheet,
            // and crisp dark-ink text strokes on light paper (works for both mouse/KB and gamepad UI).
            double leftDark = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H,
                (int)(W * 0.02), (int)(H * 0.14), (int)(W * 0.22), (int)(H * 0.82), 78);
            if (leftDark < p.Cfg("mail_left_dark_min", 0.68)) return false;

            double topDark = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H,
                (int)(W * 0.02), (int)(H * 0.01), (int)(W * 0.92), (int)(H * 0.075), 75);
            if (topDark < p.Cfg("mail_top_dark_min", 0.72)) return false;

            int px0 = (int)(W * 0.30), px1 = (int)(W * 0.74);
            int py0 = (int)(H * 0.14), py1 = (int)(H * 0.78);
            int pHit = 0, pTot = 0;
            for (int y = py0; y < py1; y += 4)
            {
                for (int x = px0; x < px1; x += 4)
                {
                    pTot++;
                    if (FastBitmapUtil.Luma(buf, stride, x, y) >= 165 && FastBitmapUtil.Sat(buf, stride, x, y) <= 45)
                        pHit++;
                }
            }
            if (pTot == 0 || (double)pHit / pTot < p.Cfg("mail_paper_min_cov", 0.72)) return false;

            // Distinguish wide System Mail (paper extends to ~x=0.96) from Sparrow Mail (paper ends ~x=0.835)
            int rx0 = (int)(W * 0.84), rx1 = (int)(W * 0.94);
            int ry0 = (int)(H * 0.18), ry1 = (int)(H * 0.62);
            int rHit = 0, rTot = 0;
            for (int y = ry0; y < ry1; y += 4)
            {
                for (int x = rx0; x < rx1; x += 4)
                {
                    rTot++;
                    if (FastBitmapUtil.Luma(buf, stride, x, y) >= 195 && FastBitmapUtil.Sat(buf, stride, x, y) <= 35)
                        rHit++;
                }
            }
            bool isSysMail = rTot > 0 && (double)rHit / rTot >= 0.55;

            Rectangle roi;
            if (isSysMail)
            {
                // Dynamically locate actual light-paper left/right bounds to handle varying aspect ratios,
                // UI scales, and scrollbars without clipping right-edge text or including the left sidebar border.
                int midX = W / 2;
                int scanY0 = (int)(H * 0.20), scanY1 = (int)(H * 0.60);
                int yStride = Math.Max(2, (scanY1 - scanY0) / 36);
                int minL = (int)(W * 0.25), maxR = W - 1;
                int paperL = minL, paperR = maxR;
                for (int x = midX; x >= minL; x -= 2)
                {
                    int hit = 0, tot = 0;
                    for (int y = scanY0; y < scanY1; y += yStride)
                    {
                        tot++;
                        if (FastBitmapUtil.Luma(buf, stride, x, y) >= 165 && FastBitmapUtil.Sat(buf, stride, x, y) <= 45) hit++;
                    }
                    if (tot > 0 && (double)hit / tot < 0.45) { paperL = x + 2; break; }
                }
                for (int x = midX; x <= maxR; x += 2)
                {
                    int hit = 0, tot = 0;
                    for (int y = scanY0; y < scanY1; y += yStride)
                    {
                        tot++;
                        if (FastBitmapUtil.Luma(buf, stride, x, y) >= 165 && FastBitmapUtil.Sat(buf, stride, x, y) <= 45) hit++;
                    }
                    if (tot > 0 && (double)hit / tot < 0.45) { paperR = x - 2; break; }
                }
                int rxL = FastBitmapUtil.Clamp(paperL + Math.Max(4, (int)(W * 0.008)), (int)(W * 0.26), (int)(W * 0.45));
                int rxR = FastBitmapUtil.Clamp(paperR - Math.Max(6, (int)(W * 0.014)), (int)(W * 0.85), W - 2);
                roi = Rectangle.FromLTRB(rxL, (int)(H * 0.12), rxR, (int)(H * 0.69));
            }
            else
            {
                roi = Rectangle.FromLTRB((int)(W * 0.32), (int)(H * 0.12), (int)(W * 0.82), (int)(H * 0.83));
            }

            int rad = Math.Max(2, Math.Min(5, (int)Math.Round(H / 260.0)));
            int cnt;
            bool[] mask = FastBitmapUtil.BuildMask(roi, (x, y) => {
                if (FastBitmapUtil.Luma(buf, stride, x, y) > 135) return false;
                if (x - rad >= 0 && FastBitmapUtil.Luma(buf, stride, x - rad, y) >= 175) return true;
                if (x + rad < W && FastBitmapUtil.Luma(buf, stride, x + rad, y) >= 175) return true;
                if (y - rad >= 0 && FastBitmapUtil.Luma(buf, stride, x, y - rad) >= 175) return true;
                if (y + rad < H && FastBitmapUtil.Luma(buf, stride, x, y + rad) >= 175) return true;
                return false;
            }, out cnt);

            double cov = cnt / Math.Max(1.0, (roi.Width * roi.Height) / 4.0);
            if (cov < 0.002 || cov > 0.25) return false;

            int maxTr = 0, trRows = 0;
            int rw = roi.Width, rh = roi.Height;
            int yStep = Math.Max(1, H / 540);
            for (int y = 0; y < rh; y += yStep)
            {
                int off = y * rw, tr = 0;
                bool prev = false;
                for (int x = 0; x < rw; x++)
                {
                    bool v = mask[off + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr > maxTr) maxTr = tr;
                if (tr >= 8) trRows++;
            }
            if (maxTr < 16 || trRows < 8) return false;

            snap.HasDialogue = true;
            snap.DialogueRoi = roi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = (isSysMail ? "doc:mail_sys:N|" : "doc:mail_sparrow:N|")
                + FastBitmapUtil.GridSig(mask, rw, rh, 48, 12);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(roi, mask));
            return true;
        }

        private static void DetectBottomSubtitle(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int dx0 = (int)(W * p.Cfg("text_x0", 0.17));
            int dx1 = (int)(W * p.Cfg("text_x1", 0.84));
            int dy0 = (int)(H * p.Cfg("text_y0", 0.778));
            int dy1 = (int)(H * p.Cfg("text_y1", 0.950));
            var dlgRect = Rectangle.FromLTRB(dx0, dy0, dx1, dy1);

            int rad = Math.Max(2, Math.Min(5, (int)Math.Round(H / 260.0)));
            int minL = (int)p.Cfg("text_min_luma", 182);
            int maxS = (int)p.Cfg("text_max_sat", 58);
            int darkNb = (int)p.Cfg("text_edge_dark_max", 118);

            // 2a) Letterboxed 2D CG with white subtitle on pure black bottom bar (y=0.88..0.975)
            double topBarDark = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.05), 0, (int)(W * 0.95), (int)(H * 0.10), 28);
            double botBarDark = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.05), (int)(H * 0.88), (int)(W * 0.95), (int)(H * 0.98), 28);
            if (topBarDark >= 0.85 && botBarDark >= 0.85)
            {
                var lbRect = Rectangle.FromLTRB(dx0, (int)(H * 0.88), dx1, (int)(H * 0.975));
                int lbCnt;
                bool[] lbMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, lbRect, minL, maxS, darkNb, rad, out lbCnt);
                int lbMaxTr = 0, lbTrRows = 0;
                for (int y = 0; y < lbRect.Height; y++)
                {
                    int off = y * lbRect.Width, tr = 0; bool prev = false;
                    for (int x = 0; x < lbRect.Width; x++)
                    {
                        bool v = lbMask[off + x];
                        if (v != prev) { tr++; prev = v; }
                    }
                    if (tr > lbMaxTr) lbMaxTr = tr;
                    if (tr >= 6) lbTrRows++;
                }
                double lbCov = lbCnt / Math.Max(1.0, (lbRect.Width * lbRect.Height) / 4.0);
                if (lbCov >= 0.001 && lbCov <= 0.16 && lbMaxTr >= 16 && lbTrRows >= 5)
                {
                    int lbClean;
                    Rectangle lbTight = FastBitmapUtil.IsolateSubtitleText(lbMask, lbRect.Width, lbRect.Height, 2, out lbClean);
                    var lbRoi = new Rectangle(lbRect.Left + lbTight.Left, lbRect.Top + lbTight.Top, lbTight.Width, lbTight.Height);
                    snap.HasDialogue = true;
                    snap.DialogueRoi = lbRoi;
                    snap.SpeakerText = "";
                    snap.DialogueWhiteCount = lbClean;
                    snap.DialogueSignature = "lb:N|" + FastBitmapUtil.StableGridSig(lbMask, lbRect.Width, lbRect.Height, 32, 6);
                    edits.Add(new KeyValuePair<Rectangle, bool[]>(lbRoi, FastBitmapUtil.CropMask(lbMask, lbRect.Width, lbTight)));
                    return;
                }
            }

            double avgLuma = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, dx0, dy0, dx1, dy1);
            if (avgLuma > p.Cfg("bottom_max_avg_luma", 128)) return;

            int dlgCnt;
            bool[] dlgMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, dlgRect, minL, maxS, darkNb, rad, out dlgCnt);

            int rw = dlgRect.Width, rh = dlgRect.Height;
            double area = Math.Max(1.0, (rw * rh) / 4.0);
            double edgCov = dlgCnt / area;
            if (edgCov < p.Cfg("text_min_cov", 0.0024) || edgCov > p.Cfg("text_max_cov", 0.16)) return;

            int activeRows = 0, transRows = 0, maxRowTrans = 0;
            for (int y = 0; y < rh; y++)
            {
                int off = y * rw;
                int wPx = 0, tr = 0;
                bool prev = false;
                for (int x = 0; x < rw; x++)
                {
                    bool v = dlgMask[off + x];
                    if (v) wPx++;
                    if (v != prev) { tr++; prev = v; }
                }
                if ((double)wPx / Math.Max(1, rw) >= 0.008) activeRows++;
                if (tr > maxRowTrans) maxRowTrans = tr;
                if (tr >= 6) transRows++;
            }

            int lEnd = rw * 15 / 100, cStart = rw * 20 / 100, cEnd = rw * 80 / 100, rStart = rw * 85 / 100;
            int lHit = 0, cHit = 0, rHit = 0;
            for (int y = 0; y < rh; y++)
            {
                int off = y * rw;
                for (int x = 0; x < lEnd; x++) if (dlgMask[off + x]) lHit++;
                for (int x = cStart; x < cEnd; x++) if (dlgMask[off + x]) cHit++;
                for (int x = rStart; x < rw; x++) if (dlgMask[off + x]) rHit++;
            }
            double lCov = (double)lHit / Math.Max(1, rh * lEnd);
            double cCov = (double)cHit / Math.Max(1, rh * (cEnd - cStart));
            double rCov = (double)rHit / Math.Max(1, rh * (rw - rStart));

            double activeRowFrac = (double)activeRows / Math.Max(1, rh);
            // Reject full-height bright HUD / puzzle / exploration glare, EXCEPT when the lower subtitle band
            // (y=0.865..0.950) contains dense, centered Japanese dialogue over a bright foreground (e.g. white coat / chessboard).
            if (activeRowFrac > p.Cfg("text_max_active_row_frac", 0.48))
            {
                int loY0 = Math.Max(0, (int)(H * 0.865) - dy0);
                int loMaxTr = 0, loTrRows = 0, loCHit = 0, loLHit = 0, loRHit = 0;
                int loH = Math.Max(1, rh - loY0);
                for (int y = loY0; y < rh; y++)
                {
                    int off = y * rw, tr = 0; bool prev = false;
                    for (int x = 0; x < rw; x++)
                    {
                        bool v = dlgMask[off + x];
                        if (v != prev) { tr++; prev = v; }
                        if (v)
                        {
                            if (x < lEnd) loLHit++;
                            else if (x >= cStart && x < cEnd) loCHit++;
                            else if (x >= rStart) loRHit++;
                        }
                    }
                    if (tr > loMaxTr) loMaxTr = tr;
                    if (tr >= 6) loTrRows++;
                }
                double loLCov = (double)loLHit / Math.Max(1, loH * lEnd);
                double loCCov = (double)loCHit / Math.Max(1, loH * (cEnd - cStart));
                double loRCov = (double)loRHit / Math.Max(1, loH * (rw - rStart));
                int minLoTr = H <= 800 ? 40 : 75;
                if (loMaxTr < minLoTr || loTrRows < 8 || loCCov < 0.008 || loCCov <= loLCov || loCCov <= loRCov)
                    return;
            }
            // Require crisp character stroke transitions (rejects stamina bar & blank CG)
            if (maxRowTrans < (int)p.Cfg("text_min_max_trans", 18) || transRows < (int)p.Cfg("text_min_trans_rows", 7)) return;
            if (transRows > rh * 0.45 && maxRowTrans < 35) return;

            // Reject left-aligned bright menu buttons (e.g. character upgrade "レベルアップ") masquerading as dialogue
            if (avgLuma >= 65 && lCov > cCov * 2.0 && cCov < 0.004) return;

            // Reject active combat HP-bar / pink-glow damage overlays (tall low-transition blobs with magenta/pink combat glow)
            if (avgLuma >= 65 && maxRowTrans < 65 && transRows > rh * 0.25)
            {
                int hpPink = 0, hpTot = 0;
                for (int y = dy0; y < dy1; y += 2)
                {
                    for (int x = dx0; x < dx1; x += 2)
                    {
                        hpTot++;
                        int idx = y * stride + x * 4;
                        int pb = buf[idx], pg = buf[idx + 1], pr = buf[idx + 2];
                        if (pr >= 140 && pb >= 100 && (pr - pg) >= 35 && (pb - pg) >= 15) hpPink++;
                    }
                }
                if (hpTot > 0 && (double)hpPink / hpTot >= 0.003) return;
            }

            // On bright backdrops (avgLuma > 84, e.g. sunny street dialogue), require dense single-line crisp text
            // to cleanly separate street dialogue from combat stamina HUD & bright character menus.
            if (avgLuma > 84)
            {
                if (edgCov < 0.0055 || maxRowTrans < 45 || cCov < 0.005 || cCov <= lCov || cCov <= rCov) return;
            }

            int cleanCnt;
            Rectangle tightLocal = FastBitmapUtil.IsolateSubtitleText(dlgMask, rw, rh, 2, out cleanCnt);
            var tightRoi = new Rectangle(dlgRect.Left + tightLocal.Left, dlgRect.Top + tightLocal.Top, tightLocal.Width, tightLocal.Height);

            // Expand tightRoi leftward if an inline gold/beige speaker prefix (e.g. "Arsene・探偵:") precedes the white text
            int scanTop = tightRoi.Top;
            int scanBot = Math.Min(tightRoi.Bottom, tightRoi.Top + Math.Max(20, (int)(H * 0.055)));
            int minGoldX = tightRoi.Left;
            int goldGap = 0;
            int maxGoldGap = Math.Max(14, (int)(W * 0.025));
            for (int x = tightRoi.Left - 1; x >= dlgRect.Left; x--)
            {
                int colHit = 0;
                for (int y = scanTop; y < scanBot; y++)
                {
                    int idx = y * stride + x * 4;
                    int b = buf[idx], g = buf[idx + 1], r = buf[idx + 2];
                    int l = (r * 77 + g * 150 + b * 29) >> 8;
                    if (r >= 165 && g >= 125 && (r - b) >= 28 && l >= 135
                        && FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, 135, 140, darkNb, rad))
                    {
                        colHit++;
                    }
                }
                if (colHit >= 2) { minGoldX = x; goldGap = 0; }
                else { goldGap++; if (goldGap > maxGoldGap) break; }
            }
            if (minGoldX < tightRoi.Left)
            {
                int newLeft = Math.Max(dlgRect.Left, minGoldX - Math.Max(6, (int)(W * 0.008)));
                tightRoi = Rectangle.FromLTRB(newLeft, tightRoi.Top, tightRoi.Right, tightRoi.Bottom);
            }

            snap.HasDialogue = true;
            snap.DialogueRoi = tightRoi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cleanCnt;
            snap.DialogueSignature = "N|" + FastBitmapUtil.StableGridSig(dlgMask, rw, rh, 32, 6);
            // Include warm gold/beige inline speaker text (e.g. "話者: 台詞") inside the tight OCR crop
            int ocrCnt;
            bool[] ocrMask = FastBitmapUtil.BuildMask(tightRoi, (x, y) => {
                if (dlgMask[(y - dlgRect.Top) * rw + (x - dlgRect.Left)]) return true;
                int idx = y * stride + x * 4;
                int b = buf[idx], g = buf[idx + 1], r = buf[idx + 2];
                int l = (r * 77 + g * 150 + b * 29) >> 8;
                return r >= 165 && g >= 125 && (r - b) >= 28 && l >= 135 && FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, 135, 140, darkNb, rad);
            }, out ocrCnt);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(tightRoi, ocrMask));
        }


        private static void DetectInlineGoldSubtitle(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            // Narrow fallback for bright scenes (e.g. detective-vision white floor) where normal avgLuma/activeRowFrac
            // gates reject the frame: anchor strictly on an edged warm-gold inline speaker prefix ("Arsene・探偵:").
            int sx0 = (int)(W * 0.17);
            int sx1 = (int)(W * 0.52);
            int sy0 = (int)(H * 0.778);
            int sy1 = (int)(H * 0.935);
            int rad = Math.Max(2, Math.Min(5, (int)Math.Round(H / 260.0)));
            int nRows = sy1 - sy0;
            if (nRows <= 6) return;

            var rowTrans = new int[nRows];
            var rowMinX = new int[nRows];
            var rowMaxX = new int[nRows];
            for (int r = 0; r < nRows; r++)
            {
                int y = sy0 + r;
                int tr = 0, lx = sx1, rx = sx0;
                bool prev = false;
                for (int x = sx0; x < sx1; x++)
                {
                    int idx = y * stride + x * 4;
                    int b = buf[idx], g = buf[idx + 1], cr = buf[idx + 2];
                    int l = (cr * 77 + g * 150 + b * 29) >> 8;
                    bool isG = cr >= 180 && g >= 145 && (cr - b) >= 55 && (g - b) >= 30 && l >= 145
                        && FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, 145, 160, 125, rad);
                    if (isG)
                    {
                        if (x < lx) lx = x;
                        if (x > rx) rx = x;
                    }
                    if (isG != prev) { tr++; prev = isG; }
                }
                rowTrans[r] = tr;
                rowMinX[r] = lx;
                rowMaxX[r] = rx;
            }

            int minBandH = Math.Max(6, (int)(H * 0.010));
            int maxBandH = Math.Max(minBandH + 8, (int)(H * 0.038));
            int bestY0 = -1, bestY1 = -1, bestLx = sx1, bestScore = 0;
            int i = 0;
            while (i < nRows)
            {
                if (rowTrans[i] < 6) { i++; continue; }
                int s = i, e = i, gap = 0, maxT = 0, activeR = 0, score = 0;
                int lx = sx1, rx = sx0;
                while (i < nRows)
                {
                    if (rowTrans[i] >= 6)
                    {
                        gap = 0; e = i; activeR++; score += rowTrans[i];
                        if (rowTrans[i] > maxT) maxT = rowTrans[i];
                        if (rowMinX[i] < lx) lx = rowMinX[i];
                        if (rowMaxX[i] > rx) rx = rowMaxX[i];
                    }
                    else
                    {
                        gap++;
                        if (gap > Math.Max(2, H / 240)) break;
                    }
                    i++;
                }
                int bh = e - s + 1;
                int bw = rx - lx;
                if (bh < minBandH || bh > maxBandH) continue;
                if (maxT < 16 || activeR < 8) continue;
                if (bw < W * 0.02 || bw > W * 0.35) continue;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestY0 = sy0 + s;
                    bestY1 = sy0 + e + 1;
                    bestLx = lx;
                }
            }
            if (bestY0 < 0) return;

            // Verify edged white subtitle text follows immediately to the right of the gold speaker
            int txtX0 = bestLx;
            int txtX1 = (int)(W * p.Cfg("text_x1", 0.84));
            if (txtX1 - txtX0 < 20) return;
            int txtY0 = Math.Max(0, bestY0 - (int)(H * 0.008));
            int txtY1 = Math.Min(H, bestY1 + (int)(H * 0.085));
            var txtRect = Rectangle.FromLTRB(txtX0, txtY0, txtX1, txtY1);
            int tCnt;
            bool[] tMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, txtRect, 182, 58, 125, rad, out tCnt);
            int maxTr = 0, trRows = 0;
            for (int y = 0; y < txtRect.Height; y++)
            {
                int off = y * txtRect.Width;
                int tr = 0; bool prev = false;
                for (int x = 0; x < txtRect.Width; x++)
                {
                    bool v = tMask[off + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr > maxTr) maxTr = tr;
                if (tr >= 6) trRows++;
            }
            if (maxTr < 8 || trRows < 5) return;

            int padX = Math.Max(8, (int)(W * 0.010));
            var fullRoi = Rectangle.FromLTRB(
                Math.Max(0, bestLx - padX),
                txtY0,
                txtX1,
                txtY1);
            int fullCnt;
            bool[] fullMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, fullRoi, 145, 160, 125, rad, out fullCnt);

            snap.HasDialogue = true;
            snap.DialogueRoi = fullRoi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = tCnt;
            snap.DialogueSignature = "gold:N|" + FastBitmapUtil.StableGridSig(tMask, txtRect.Width, txtRect.Height, 32, 6);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(fullRoi, fullMask));
        }

        private static void DetectDarkTutorial(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int bgMaxL = (int)p.Cfg("tutorial_bg_max_luma", 55);
            double dTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.08), (int)(W * 0.92), (int)(H * 0.24), bgMaxL);
            double dBot = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.78), (int)(W * 0.92), (int)(H * 0.92), bgMaxL);
            double dLft = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.03), (int)(H * 0.24), (int)(W * 0.14), (int)(H * 0.78), bgMaxL);
            double dRgt = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.86), (int)(H * 0.24), (int)(W * 0.97), (int)(H * 0.78), bgMaxL);
            double outerDark = (dTop + dBot + dLft + dRgt) * 0.25;
            if (outerDark < p.Cfg("tutorial_outer_dark", 0.74)) return;

            // Reject character portrait list screens (bright portraits in top-left quadrant)
            double tlQuadDark = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H,
                (int)(W * 0.02), (int)(H * 0.08), (int)(W * 0.25), (int)(H * 0.35), bgMaxL);
            if (tlQuadDark < 0.82) return;

            // Reject full-width settings / option tables with white labels in the left margin (x=0.02..0.15)
            int lmX0 = (int)(W * 0.02), lmX1 = (int)(W * 0.15), lmY0 = (int)(H * 0.70), lmY1 = (int)(H * 0.89);
            int lmW = 0, lmTot = 0;
            for (int y = lmY0; y < lmY1; y += 2)
                for (int x = lmX0; x < lmX1; x += 2)
                {
                    lmTot++;
                    if (FastBitmapUtil.Luma(buf, stride, x, y) >= 175 && FastBitmapUtil.Sat(buf, stride, x, y) <= 55) lmW++;
                }
            if (lmTot > 0 && (double)lmW / lmTot > 0.008) return;

            int tx0 = (int)(W * p.Cfg("tutorial_x0", 0.16));
            int tx1 = (int)(W * p.Cfg("tutorial_x1", 0.84));
            int ty0 = (int)(H * p.Cfg("tutorial_y0", 0.70));
            int ty1 = (int)(H * p.Cfg("tutorial_y1", 0.89));
            var roi = Rectangle.FromLTRB(tx0, ty0, tx1, ty1);

            double avgL = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, tx0, ty0, tx1, ty1);
            if (avgL > p.Cfg("tutorial_max_luma", 60)) return;

            int rad = Math.Max(2, Math.Min(5, (int)Math.Round(H / 260.0)));
            int cnt;
            bool[] mask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, roi, 178, 58, 110, rad, out cnt);
            double cov = cnt / Math.Max(1.0, (roi.Width * roi.Height) / 4.0);
            if (cov < p.Cfg("tutorial_min_cov", 0.0005) || cov > 0.18) return;

            int maxTr = 0, trRows = 0;
            for (int y = 0; y < roi.Height; y++)
            {
                int off = y * roi.Width;
                int tr = 0; bool prev = false;
                for (int x = 0; x < roi.Width; x++)
                {
                    bool v = mask[off + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr > maxTr) maxTr = tr;
                if (tr >= 4) trRows++;
            }
            if (maxTr < 6 || trRows < 3) return;

            snap.HasDialogue = true;
            snap.DialogueRoi = roi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = "tut:N|" + FastBitmapUtil.GridSig(mask, roi.Width, roi.Height, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(roi, mask));
        }


        private static void DetectTopLeftQuest(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            // Verify circular dark minimap sits above the quest tracker (rejects menus / full-screen CG)
            double minimapDark = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H,
                (int)(W * 0.055), (int)(H * 0.055), (int)(W * 0.135), (int)(H * 0.195), 125);
            if (minimapDark < 0.50) return;

            // White double-diamond quest icon immediately left of the objective title
            int ix0 = (int)(W * p.Cfg("quest_icon_x0", 0.025));
            int ix1 = (int)(W * p.Cfg("quest_icon_x1", 0.046));
            int iy0 = (int)(H * p.Cfg("quest_icon_y0", 0.220));
            int iy1 = (int)(H * p.Cfg("quest_icon_y1", 0.255));
            int wPx = 0, totPx = 0;
            for (int y = iy0; y < iy1; y++)
            {
                for (int x = ix0; x < ix1; x++)
                {
                    totPx++;
                    if (FastBitmapUtil.Luma(buf, stride, x, y) >= 195 && FastBitmapUtil.Sat(buf, stride, x, y) <= 45) wPx++;
                }
            }
            double iconCov = totPx > 0 ? (double)wPx / totPx : 0.0;
            if (iconCov < p.Cfg("quest_icon_min_cov", 0.21)) return;

            // Objective title + sub-objective (stops at y1=0.288 above the dynamic "29m" distance counter)
            int qx0 = (int)(W * p.Cfg("quest_x0", 0.046));
            int qx1 = (int)(W * p.Cfg("quest_x1", 0.185));
            int qy0 = (int)(H * p.Cfg("quest_y0", 0.222));
            int qy1 = (int)(H * p.Cfg("quest_y1", 0.288));
            var roi = Rectangle.FromLTRB(qx0, qy0, qx1, qy1);

            int rad = Math.Max(2, Math.Min(5, (int)Math.Round(H / 260.0)));
            int qCnt;
            bool[] qMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, roi, 180, 55, 145, rad, out qCnt);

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
            // 1) Standard right-side story dialogue choices (icon ~0.637..0.658)
            DetectChoicesInBand(buf, stride, W, H, p, snap, edits,
                p.Cfg("choice_icon_x0", 0.637), p.Cfg("choice_icon_x1", 0.658),
                p.Cfg("choice_bg_x0", 0.640), p.Cfg("choice_bg_x1", 0.840),
                p.Cfg("choice_crop_x1", 0.96), (int)p.Cfg("choice_dark_max", 80));

            // 2) Overworld center-right F-interact prompts (e.g. "[F] 💬 | 新聞の売り子", icon ~0.527..0.546)
            if (!snap.HasChoices && !snap.HasDialogue && p.Cfg("interact_enabled", 1) >= 0.5)
            {
                double dTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.08), (int)(W * 0.92), (int)(H * 0.24), 55);
                double dBot = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.78), (int)(W * 0.92), (int)(H * 0.92), 55);
                double dLft = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.03), (int)(H * 0.24), (int)(W * 0.14), (int)(H * 0.78), 55);
                double dRgt = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.86), (int)(H * 0.24), (int)(W * 0.97), (int)(H * 0.78), 55);
                double outerDark = (dTop + dBot + dLft + dRgt) * 0.25;
                double topBarDark = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.05), 0, (int)(W * 0.95), (int)(H * 0.10), 28);
                if (outerDark < 0.74 && topBarDark < 0.80)
                {
                    DetectChoicesInBand(buf, stride, W, H, p, snap, edits,
                        p.Cfg("interact_icon_x0", 0.527), p.Cfg("interact_icon_x1", 0.546),
                        p.Cfg("interact_bg_x0", 0.520), p.Cfg("interact_bg_x1", 0.690),
                        p.Cfg("interact_crop_x1", 0.78), (int)p.Cfg("interact_dark_max", 95));
                }
            }
        }

        private static void DetectChoicesInBand(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits,
            double iconX0Frac, double iconX1Frac, double bgX0Frac, double bgX1Frac, double cropX1Frac, int darkMax)
        {
            int y0 = (int)(H * p.Cfg("choice_y0", 0.38));
            int y1 = (int)(H * p.Cfg("choice_y1", 0.78));
            int iconX0 = (int)(W * iconX0Frac);
            int iconX1 = (int)(W * iconX1Frac);
            int bgX0 = (int)(W * bgX0Frac);
            int bgX1 = (int)(W * bgX1Frac);
            int cropX1 = (int)(W * cropX1Frac);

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
                    int l = FastBitmapUtil.Luma(buf, stride, x, y);
                    int s = FastBitmapUtil.Sat(buf, stride, x, y);
                    if (l >= 185 && s <= 55) continue;
                    tot++;
                    int idx = y * stride + x * 4;
                    if (l <= darkMax || (iconX0Frac > 0.60 && l <= 118 && (buf[idx + 2] - buf[idx]) >= 10)) dark++;
                }
                if (tot >= 10 && (double)dark / tot >= 0.62) isPillRow[r] = true;
            }

            var iconRow = new bool[nRows];
            var iconRight = new int[nRows];
            int minIconW = iconX0Frac > 0.60 ? Math.Max(3, (int)(W * 0.0018)) : Math.Max(2, (int)(W * 0.0015));
            int iconMinL = iconX0Frac > 0.60 ? 165 : 155;
            for (int r = 0; r < nRows; r++)
            {
                if (!isPillRow[r]) continue;
                int y = y0 + r;
                int wCnt = 0, maxX = iconX0;
                for (int x = iconX0; x < iconX1; x++)
                {
                    if (FastBitmapUtil.Luma(buf, stride, x, y) >= iconMinL && FastBitmapUtil.Sat(buf, stride, x, y) <= 55)
                    {
                        wCnt++;
                        if (x > maxX) maxX = x;
                    }
                }
                if (wCnt >= minIconW)
                {
                    iconRow[r] = true;
                    iconRight[r] = maxX;
                }
            }

            var rects = new List<Rectangle>();
            var sigParts = new List<string>();
            int minIconH = Math.Max(6, (int)(H * 0.011));
            int maxIconH = Math.Max(minIconH + 8, (int)(H * 0.045));
            int rad = Math.Max(2, Math.Min(5, (int)Math.Round(H / 260.0)));
            int i = 0;
            while (i < nRows)
            {
                if (!iconRow[i]) { i++; continue; }
                int s = i, e = i, gap = 0, maxR = iconX0;
                while (i < nRows)
                {
                    if (iconRow[i]) { gap = 0; e = i; if (iconRight[i] > maxR) maxR = iconRight[i]; }
                    else { gap++; if (gap > Math.Max(3, H / 160)) break; }
                    i++;
                }
                int ih = e - s + 1;
                if (ih < minIconH || ih > maxIconH) continue;

                // Verify the choice / interact icon is isolated inside dark pill padding on both edges
                // and has the expected icon white fill density (rejects menu text, frames, and UI icons).
                {
                    int leX0 = Math.Max(0, (int)(W * (iconX0Frac - 0.003)));
                    int leX1 = Math.Min(W, (int)(W * (iconX0Frac + 0.001)));
                    int reX0 = Math.Max(0, (int)(W * (iconX1Frac - 0.002)));
                    int reX1 = Math.Min(W, (int)(W * (iconX1Frac + 0.002)));
                    int leW = 0, leTot = 0, reW = 0, reTot = 0, icW = 0, icTot = 0;
                    for (int rr = s; rr <= e; rr++)
                    {
                        int yy = y0 + rr;
                        for (int xx = leX0; xx < leX1; xx++) { leTot++; if (FastBitmapUtil.Luma(buf, stride, xx, yy) >= 165) leW++; }
                        for (int xx = reX0; xx < reX1; xx++) { reTot++; if (FastBitmapUtil.Luma(buf, stride, xx, yy) >= 165) reW++; }
                        for (int xx = iconX0; xx < iconX1; xx++)
                        {
                            icTot++;
                            if (FastBitmapUtil.Luma(buf, stride, xx, yy) >= iconMinL && FastBitmapUtil.Sat(buf, stride, xx, yy) <= 55) icW++;
                        }
                    }
                    if ((leTot > 0 && (double)leW / leTot > 0.10) || (reTot > 0 && (double)reW / reTot > 0.12))
                        continue;
                    double icFrac = icTot > 0 ? (double)icW / icTot : 0.0;
                    if (iconX0Frac > 0.60)
                    {
                        if (icFrac < 0.14 || icFrac > 0.25) continue;
                    }
                    else
                    {
                        if (icFrac < 0.10 || icFrac > 0.32) continue;
                    }
                }

                int bandTop = y0 + Math.Max(0, s - (int)(H * 0.016));
                int bandBot = y0 + Math.Min(nRows - 1, e + (int)(H * 0.018)) + 1;
                if (rects.Count > 0 && bandTop < rects[rects.Count - 1].Bottom + 2)
                    bandTop = rects[rects.Count - 1].Bottom + 2;
                if (bandBot - bandTop < minIconH) continue;

                int textX0 = FastBitmapUtil.Clamp(maxR + (int)(W * 0.006), iconX0, cropX1 - 20);
                var rect = Rectangle.FromLTRB(textX0, bandTop, cropX1, bandBot);
                int tCnt;
                bool[] mask = FastBitmapUtil.BuildMask(rect, (x, y) => FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, 185, 50, 110, rad), out tCnt);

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
                if (maxTr < 10 || trRows < 5) continue;

                rects.Add(rect);
                sigParts.Add(string.Format("{0}:{1}", bandTop * 50 / H, (bandBot - bandTop) * 50 / H));
                edits.Add(new KeyValuePair<Rectangle, bool[]>(rect, mask));
            }

            if (rects.Count > 0 && rects.Count <= (int)p.Cfg("choice_max_count", 5))
            {
                snap.HasChoices = true;
                snap.ChoiceRects = rects;
                snap.ChoicesSignature = string.Join("|", sigParts.ToArray());
            }
        }
    }
}
