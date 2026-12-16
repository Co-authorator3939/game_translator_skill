using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace GameTranslator
{
    public class DetectionSnapshot
    {
        public bool HasDialogue;
        public string DialogueSignature;
        public int DialogueWhiteCount;
        public bool HasChoices;
        public List<Rectangle> ChoiceRects;
        public string ChoicesSignature;
        // Optional per-frame overrides for games with several dialogue layouts (pixels; Empty = profile.rois.*).
        public Rectangle DialogueRoi;
        public Rectangle SpeakerRoi;
        // Non-null = use this speaker instead of OCR'ing a speaker ROI ("" = no speaker, e.g. narration).
        public string SpeakerText;
        // Optional binary masks deferred for legacy Windows.Media.Ocr fallback only (skipped by OneOCR/RapidOCR).
        public List<KeyValuePair<Rectangle, bool[]>> BinarizeMasks;

        public DetectionSnapshot()
        {
            ChoiceRects = new List<Rectangle>();
        }
    }

    public interface IGameDetector
    {
        DetectionSnapshot Analyze(Bitmap frame, GameProfile profile);
    }

    public static class DetectorFactory
    {
        public static IGameDetector Create(string name)
        {
            if (string.Equals(name, "blue_archive", StringComparison.OrdinalIgnoreCase))
                return new BlueArchiveDetector();
            if (string.Equals(name, "wuthering_waves_vn", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "wuthering_waves_nameless_dream", StringComparison.OrdinalIgnoreCase))
                return new WutheringWavesDetector();
            if (string.Equals(name, "wuthering_waves", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "wuthering_waves_main", StringComparison.OrdinalIgnoreCase))
                return new WutheringWavesMainDetector();
            if (string.Equals(name, "honkai_star_rail", StringComparison.OrdinalIgnoreCase))
                return new HonkaiStarRailDetector();
            if (string.Equals(name, "genshin_impact", StringComparison.OrdinalIgnoreCase))
                return new GenshinImpactDetector();
            if (string.Equals(name, "silver_palace", StringComparison.OrdinalIgnoreCase))
                return new SilverPalaceDetector();
            if (string.Equals(name, "stella_sora", StringComparison.OrdinalIgnoreCase))
                return new StellaSoraDetector();
            return new GenericDetector();
        }
    }

    internal static class FastBitmapUtil
    {
        public static int Clamp(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        public static int Luma(byte[] buf, int stride, int x, int y)
        {
            int i = y * stride + x * 4;
            return (buf[i + 2] * 77 + buf[i + 1] * 150 + buf[i] * 29) >> 8;
        }

        public static int Sat(byte[] buf, int stride, int x, int y)
        {
            int i = y * stride + x * 4;
            int b = buf[i], g = buf[i + 1], r = buf[i + 2];
            int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
            int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
            return maxC - minC;
        }

        public static byte[] ExtractBgraBytes(Bitmap bmp, out int stride)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                stride = data.Stride;
                byte[] buf = new byte[stride * bmp.Height];
                Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                return buf;
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        public static bool[] BuildMask(Rectangle r, Func<int, int, bool> pred, out int count)
        {
            var m = new bool[r.Width * r.Height];
            count = 0;
            for (int y = 0; y < r.Height; y++)
            {
                int row = y * r.Width;
                for (int x = 0; x < r.Width; x++)
                {
                    if (pred(r.Left + x, r.Top + y))
                    {
                        m[row + x] = true;
                        if (((x | y) & 1) == 0) count++;
                    }
                }
            }
            return m;
        }

        public static int KeepMainRun(bool[] m, int w, int h, int maxGap, double keepFrac)
        {
            var col = new int[w];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (m[y * w + x]) col[x]++;
            var runs = new List<int[]>();
            int rs = -1, last = -1, mass = 0;
            for (int x = 0; x < w; x++)
            {
                if (col[x] == 0) continue;
                if (rs >= 0 && x - last > maxGap) { runs.Add(new[] { rs, last, mass }); rs = -1; }
                if (rs < 0) { rs = x; mass = 0; }
                last = x; mass += col[x];
            }
            if (rs >= 0) runs.Add(new[] { rs, last, mass });
            int best = 0;
            foreach (var r in runs) if (r[2] > best) best = r[2];
            int kept = 0;
            foreach (var r in runs)
            {
                if (r[2] >= best * keepFrac) { kept += r[2]; continue; }
                for (int y = 0; y < h; y++)
                    for (int x = r[0]; x <= r[1]; x++)
                        m[y * w + x] = false;
            }
            return kept / 4;
        }

        public static string GridSig(bool[] m, int w, int h, int cols, int rows)
        {
            if (w <= 0 || h <= 0) return "";
            var hitc = new int[cols * rows];
            var totc = new int[cols * rows];
            for (int y = 0; y < h; y += 2)
            {
                int gy = Math.Min(rows - 1, y * rows / h);
                for (int x = 0; x < w; x += 2)
                {
                    int gx = Math.Min(cols - 1, x * cols / w);
                    totc[gy * cols + gx]++;
                    if (m[y * w + x]) hitc[gy * cols + gx]++;
                }
            }
            var c = new char[cols * rows];
            for (int i = 0; i < c.Length; i++)
            {
                double f = totc[i] == 0 ? 0 : (double)hitc[i] / totc[i];
                c[i] = f < 0.02 ? '0' : (f < 0.10 ? '1' : (f < 0.22 ? '2' : '3'));
            }
            return new string(c);
        }

        public static void WriteMask(Bitmap frame, Rectangle r, bool[] m)
        {
            r = Rectangle.Intersect(r, new Rectangle(0, 0, frame.Width, frame.Height));
            if (r.Width <= 0 || r.Height <= 0) return;
            var data = frame.LockBits(r, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[r.Width * 4];
                for (int y = 0; y < r.Height; y++)
                {
                    for (int x = 0; x < r.Width; x++)
                    {
                        byte v = m[y * r.Width + x] ? (byte)0 : (byte)255;
                        int i = x * 4;
                        row[i] = v; row[i + 1] = v; row[i + 2] = v; row[i + 3] = 255;
                    }
                    Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
                }
            }
            finally { frame.UnlockBits(data); }
        }

        public static double SampleDarkFrac(byte[] buf, int stride, int W, int H, int x0, int y0, int x1, int y1, int maxLuma)
        {
            x0 = Clamp(x0, 0, W); x1 = Clamp(x1, 0, W);
            y0 = Clamp(y0, 0, H); y1 = Clamp(y1, 0, H);
            if (x1 <= x0 || y1 <= y0) return 0;
            int sx = Math.Max(1, (x1 - x0) / 80);
            int sy = Math.Max(1, (y1 - y0) / 24);
            int hit = 0, tot = 0;
            for (int y = y0; y < y1; y += sy)
            {
                int rowOff = y * stride;
                for (int x = x0; x < x1; x += sx)
                {
                    int i = rowOff + x * 4;
                    int l = (buf[i + 2] * 77 + buf[i + 1] * 150 + buf[i] * 29) >> 8;
                    tot++;
                    if (l <= maxLuma) hit++;
                }
            }
            return tot > 0 ? (double)hit / tot : 0;
        }

        public static double SampleAvgLuma(byte[] buf, int stride, int W, int H, int x0, int y0, int x1, int y1)
        {
            x0 = Clamp(x0, 0, W); x1 = Clamp(x1, 0, W);
            y0 = Clamp(y0, 0, H); y1 = Clamp(y1, 0, H);
            if (x1 <= x0 || y1 <= y0) return 0;
            int sx = Math.Max(1, (x1 - x0) / 80);
            int sy = Math.Max(1, (y1 - y0) / 24);
            long sum = 0; int tot = 0;
            for (int y = y0; y < y1; y += sy)
            {
                int rowOff = y * stride;
                for (int x = x0; x < x1; x += sx)
                {
                    int i = rowOff + x * 4;
                    sum += (buf[i + 2] * 77 + buf[i + 1] * 150 + buf[i] * 29) >> 8;
                    tot++;
                }
            }
            return tot > 0 ? (double)sum / tot : 0;
        }


        public static bool[] BuildEdgedWhiteMask(byte[] buf, int stride, int W, int H, Rectangle r,
            int minLuma, int maxSat, int darkMax, int rad, out int count)
        {
            int rw = r.Width, rh = r.Height;
            var m = new bool[rw * rh];
            count = 0;
            int left = r.Left, top = r.Top;
            int rad2 = rad * 2;
            for (int y = 0; y < rh; y++)
            {
                int py = top + y;
                int rowOff = py * stride;
                int yUpOff = (py - rad >= 0 ? py - rad : 0) * stride;
                int yDnOff = (py + rad < H ? py + rad : H - 1) * stride;
                int yUp2Off = (py - rad2 >= 0 ? py - rad2 : 0) * stride;
                int yDn2Off = (py + rad2 < H ? py + rad2 : H - 1) * stride;
                int mRow = y * rw;
                for (int x = 0; x < rw; x++)
                {
                    int px = left + x;
                    int i = rowOff + px * 4;
                    int b = buf[i], g = buf[i + 1], rr = buf[i + 2];
                    int l = (rr * 77 + g * 150 + b * 29) >> 8;
                    if (l < minLuma) continue;
                    int maxC = rr > g ? (rr > b ? rr : b) : (g > b ? g : b);
                    int minC = rr < g ? (rr < b ? rr : b) : (g < b ? g : b);
                    if (maxC - minC > maxSat) continue;

                    int px4 = px * 4;
                    int uIdx = yUpOff + px4;
                    if (((buf[uIdx + 2] * 77 + buf[uIdx + 1] * 150 + buf[uIdx] * 29) >> 8) <= darkMax)
                    { m[mRow + x] = true; if (((x | y) & 1) == 0) count++; continue; }
                    int dIdx = yDnOff + px4;
                    if (((buf[dIdx + 2] * 77 + buf[dIdx + 1] * 150 + buf[dIdx] * 29) >> 8) <= darkMax)
                    { m[mRow + x] = true; if (((x | y) & 1) == 0) count++; continue; }
                    int xLt = px - rad >= 0 ? px - rad : 0;
                    int lIdx = rowOff + xLt * 4;
                    if (((buf[lIdx + 2] * 77 + buf[lIdx + 1] * 150 + buf[lIdx] * 29) >> 8) <= darkMax)
                    { m[mRow + x] = true; if (((x | y) & 1) == 0) count++; continue; }
                    int xRt = px + rad < W ? px + rad : W - 1;
                    int rIdx = rowOff + xRt * 4;
                    if (((buf[rIdx + 2] * 77 + buf[rIdx + 1] * 150 + buf[rIdx] * 29) >> 8) <= darkMax)
                    { m[mRow + x] = true; if (((x | y) & 1) == 0) count++; continue; }

                    // Second ring (rad*2) preserves solid interiors of dense kanji strokes (e.g. 春, 皇, 議)
                    int u2Idx = yUp2Off + px4;
                    if (((buf[u2Idx + 2] * 77 + buf[u2Idx + 1] * 150 + buf[u2Idx] * 29) >> 8) <= darkMax)
                    { m[mRow + x] = true; if (((x | y) & 1) == 0) count++; continue; }
                    int d2Idx = yDn2Off + px4;
                    if (((buf[d2Idx + 2] * 77 + buf[d2Idx + 1] * 150 + buf[d2Idx] * 29) >> 8) <= darkMax)
                    { m[mRow + x] = true; if (((x | y) & 1) == 0) count++; continue; }
                    int xLt2 = px - rad2 >= 0 ? px - rad2 : 0;
                    int l2Idx = rowOff + xLt2 * 4;
                    if (((buf[l2Idx + 2] * 77 + buf[l2Idx + 1] * 150 + buf[l2Idx] * 29) >> 8) <= darkMax)
                    { m[mRow + x] = true; if (((x | y) & 1) == 0) count++; continue; }
                    int xRt2 = px + rad2 < W ? px + rad2 : W - 1;
                    int r2Idx = rowOff + xRt2 * 4;
                    if (((buf[r2Idx + 2] * 77 + buf[r2Idx + 1] * 150 + buf[r2Idx] * 29) >> 8) <= darkMax)
                    { m[mRow + x] = true; if (((x | y) & 1) == 0) count++; }
                }
            }
            return m;
        }

        /// <summary>
        /// Zeros out non-subtitle background rows (rows lacking text stroke transitions) so 3D scene motion
        /// outside subtitle lines cannot pollute signatures or OCR, and returns a tight padded local bounding box.
        /// </summary>
        public static Rectangle IsolateSubtitleText(bool[] m, int w, int h, int minRowTrans, out int cleanCount)
        {
            var keepRow = new bool[h];
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                int tr = 0; bool prev = false;
                for (int x = 0; x < w; x += 2)
                {
                    bool v = m[off + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr >= minRowTrans)
                {
                    int y0 = Math.Max(0, y - 3);
                    int y1 = Math.Min(h - 1, y + 3);
                    for (int yy = y0; yy <= y1; yy++) keepRow[yy] = true;
                }
            }

            int minX = w, maxX = -1, minY = h, maxY = -1;
            cleanCount = 0;
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                if (!keepRow[y])
                {
                    Array.Clear(m, off, w);
                    continue;
                }
                for (int x = 0; x < w; x++)
                {
                    if (m[off + x])
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                        if (((x | y) & 1) == 0) cleanCount++;
                    }
                }
            }

            if (maxX < minX || maxY < minY) return new Rectangle(0, 0, w, h);
            int padX = Math.Max(14, w / 48);
            int padY = Math.Max(6, h / 14);
            int cx0 = Math.Max(0, minX - padX);
            int cy0 = Math.Max(0, minY - padY);
            int cx1 = Math.Min(w, maxX + 1 + padX);
            int cy1 = Math.Min(h, maxY + 1 + padY);
            return Rectangle.FromLTRB(cx0, cy0, cx1, cy1);
        }

        public static bool[] CropMask(bool[] m, int w, Rectangle localCrop)
        {
            int cw = localCrop.Width, ch = localCrop.Height;
            var sub = new bool[cw * ch];
            for (int y = 0; y < ch; y++)
                Array.Copy(m, (localCrop.Top + y) * w + localCrop.Left, sub, y * cw, cw);
            return sub;
        }

        /// <summary>
        /// Coarse 3-level grid signature designed for 3D games with semi-transparent subtitles over animated scenes.
        /// </summary>
        public static string StableGridSig(bool[] m, int w, int h, int cols, int rows)
        {
            if (w <= 0 || h <= 0) return "";
            var hitc = new int[cols * rows];
            var totc = new int[cols * rows];
            for (int y = 0; y < h; y += 2)
            {
                int gy = Math.Min(rows - 1, y * rows / h);
                int rowOff = y * w;
                for (int x = 0; x < w; x += 2)
                {
                    int gx = Math.Min(cols - 1, x * cols / w);
                    int idx = gy * cols + gx;
                    totc[idx]++;
                    if (m[rowOff + x]) hitc[idx]++;
                }
            }
            var c = new char[cols * rows];
            for (int i = 0; i < c.Length; i++)
            {
                double f = totc[i] == 0 ? 0 : (double)hitc[i] / totc[i];
                c[i] = f < 0.04 ? '0' : (f < 0.18 ? '1' : '2');
            }
            return new string(c);
        }

        public static bool IsEdgedWhite(byte[] buf, int stride, int W, int H, int x, int y, int minLuma, int maxSat, int darkMax, int rad)
        {
            int i = y * stride + x * 4;
            int b = buf[i], g = buf[i + 1], r = buf[i + 2];
            int l = (r * 77 + g * 150 + b * 29) >> 8;
            if (l < minLuma) return false;
            int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
            int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
            if (maxC - minC > maxSat) return false;
            int yUp = y - rad >= 0 ? y - rad : 0;
            int yDn = y + rad < H ? y + rad : H - 1;
            int xLt = x - rad >= 0 ? x - rad : 0;
            int xRt = x + rad < W ? x + rad : W - 1;
            if (Luma(buf, stride, x, yUp) <= darkMax) return true;
            if (Luma(buf, stride, x, yDn) <= darkMax) return true;
            if (Luma(buf, stride, xLt, y) <= darkMax) return true;
            if (Luma(buf, stride, xRt, y) <= darkMax) return true;
            return false;
        }

        /// <summary>
        /// Computes a compact binary white-text signature over a rectangle (immune to dark/animated backgrounds).
        /// Resolution-independent: always downsamples to cols x rows grid.
        /// </summary>
        public static string ComputeWhiteTextSignature(byte[] buf, int stride, int imgW, int imgH, Rectangle roi, int cols, int rows, out int whiteCount, out double avgLuma)
        {
            whiteCount = 0;
            long lumaSum = 0;
            long totalSamples = 0;
            int x0 = Math.Max(0, roi.Left);
            int y0 = Math.Max(0, roi.Top);
            int x1 = Math.Min(imgW, roi.Right);
            int y1 = Math.Min(imgH, roi.Bottom);
            int rw = x1 - x0;
            int rh = y1 - y0;
            if (rw <= 0 || rh <= 0) { avgLuma = 0; return ""; }

            int[] cellWhite = new int[cols * rows];
            int[] cellTotal = new int[cols * rows];

            // Stride sampling proportional to resolution (~2px at 1440p, 1px at 720p)
            int stepX = Math.Max(1, rw / 480);
            int stepY = Math.Max(1, rh / 120);

            for (int y = y0; y < y1; y += stepY)
            {
                int gy = (int)((long)(y - y0) * rows / rh);
                if (gy >= rows) gy = rows - 1;
                int rowOff = y * stride;
                for (int x = x0; x < x1; x += stepX)
                {
                    int gx = (int)((long)(x - x0) * cols / rw);
                    if (gx >= cols) gx = cols - 1;
                    int idx = rowOff + x * 4;
                    int b = buf[idx];
                    int g = buf[idx + 1];
                    int r = buf[idx + 2];
                    int maxC = Math.Max(r, Math.Max(g, b));
                    int minC = Math.Min(r, Math.Min(g, b));
                    int luma = (r * 77 + g * 150 + b * 29) >> 8;

                    lumaSum += luma;
                    totalSamples++;
                    int ci = gy * cols + gx;
                    cellTotal[ci]++;
                    if (luma >= 185 && (maxC - minC) <= 50)
                    {
                        whiteCount++;
                        cellWhite[ci]++;
                    }
                }
            }

            avgLuma = totalSamples > 0 ? (double)lumaSum / totalSamples : 0;
            char[] sig = new char[cols * rows];
            for (int i = 0; i < sig.Length; i++)
            {
                if (cellTotal[i] == 0) { sig[i] = '0'; continue; }
                double frac = (double)cellWhite[i] / cellTotal[i];
                // Quantize into 4 levels for stable change detection
                if (frac < 0.03) sig[i] = '0';
                else if (frac < 0.14) sig[i] = '1';
                else if (frac < 0.30) sig[i] = '2';
                else sig[i] = '3';
            }
            return new string(sig);
        }

        public static string ComputeDarkTextSignature(byte[] buf, int stride, int imgW, int imgH, List<Rectangle> rects)
        {
            if (rects == null || rects.Count == 0) return "";
            var parts = new List<string>();
            const int cols = 24;
            const int rows = 4;
            foreach (var r in rects)
            {
                int x0 = Math.Max(0, r.Left);
                int y0 = Math.Max(0, r.Top);
                int x1 = Math.Min(imgW, r.Right);
                int y1 = Math.Min(imgH, r.Bottom);
                int rw = x1 - x0;
                int rh = y1 - y0;
                if (rw <= 0 || rh <= 0) continue;

                int[] cellDark = new int[cols * rows];
                int[] cellTotal = new int[cols * rows];
                int stepX = Math.Max(1, rw / 240);
                int stepY = Math.Max(1, rh / 40);

                for (int y = y0; y < y1; y += stepY)
                {
                    int gy = (int)((long)(y - y0) * rows / rh);
                    if (gy >= rows) gy = rows - 1;
                    int rowOff = y * stride;
                    for (int x = x0; x < x1; x += stepX)
                    {
                        int gx = (int)((long)(x - x0) * cols / rw);
                        if (gx >= cols) gx = cols - 1;
                        int idx = rowOff + x * 4;
                        int luma = (buf[idx + 2] * 77 + buf[idx + 1] * 150 + buf[idx] * 29) >> 8;
                        int ci = gy * cols + gx;
                        cellTotal[ci]++;
                        if (luma < 150) cellDark[ci]++;
                    }
                }
                char[] sig = new char[cols * rows];
                for (int i = 0; i < sig.Length; i++)
                {
                    if (cellTotal[i] == 0) { sig[i] = '0'; continue; }
                    double frac = (double)cellDark[i] / cellTotal[i];
                    sig[i] = frac < 0.05 ? '0' : (frac < 0.22 ? '1' : '2');
                }
                parts.Add(string.Format("{0}:{1}:{2}", r.Top * 100 / Math.Max(1, imgH), r.Height * 100 / Math.Max(1, imgH), new string(sig)));
            }
            return string.Join("|", parts.ToArray());
        }
    }

    public class BlueArchiveDetector : IGameDetector
    {
        public DetectionSnapshot Analyze(Bitmap frame, GameProfile profile)
        {
            var snap = new DetectionSnapshot();
            if (frame == null || frame.Width < 100 || frame.Height < 100) return snap;

            int W = frame.Width;
            int H = frame.Height;
            var client = new Rectangle(0, 0, W, H);
            var cfg = profile.blue_archive ?? new BlueArchiveConfig();

            int stride;
            byte[] buf = FastBitmapUtil.ExtractBgraBytes(frame, out stride);

            // 1) Dialogue presence: signature thin bright horizontal divider line at y ~= 0.7825 + dark bottom backdrop + white text
            bool hasDivider = DetectDividerLine(buf, stride, W, H, cfg);
            Rectangle spkRect = profile.rois.speaker.ToPixels(client);
            Rectangle dlgRect = profile.rois.dialogue.ToPixels(client);

            int spkWhite, dlgWhite;
            double spkLuma, dlgLuma;
            string spkSig = FastBitmapUtil.ComputeWhiteTextSignature(buf, stride, W, H, spkRect, 32, 6, out spkWhite, out spkLuma);
            string dlgSig = FastBitmapUtil.ComputeWhiteTextSignature(buf, stride, W, H, dlgRect, 48, 10, out dlgWhite, out dlgLuma);

            int dlgSampledPixels = Math.Max(1, (dlgRect.Width / Math.Max(1, dlgRect.Width / 480)) * (dlgRect.Height / Math.Max(1, dlgRect.Height / 120)));
            double whiteRatio = (double)dlgWhite / dlgSampledPixels;

            if (hasDivider && dlgLuma <= cfg.bottom_max_avg_luma && whiteRatio >= cfg.min_white_text_ratio)
            {
                snap.HasDialogue = true;
                snap.DialogueWhiteCount = spkWhite + dlgWhite;
                snap.DialogueSignature = spkSig + "|" + dlgSig;
            }

            // 2) Blue Archive Choice Buttons specialized detector:
            //    Scan choices_search region for centered, wide, bright low-saturation horizontal bars
            if (profile.rois.choices_search != null)
            {
                Rectangle search = profile.rois.choices_search.ToPixels(client);
                var bars = DetectChoiceBars(buf, stride, W, H, search, cfg);
                if (bars.Count > 0)
                {
                    snap.HasChoices = true;
                    snap.ChoiceRects = bars;
                    snap.ChoicesSignature = FastBitmapUtil.ComputeDarkTextSignature(buf, stride, W, H, bars);
                }
            }

            return snap;
        }

        private bool DetectDividerLine(byte[] buf, int stride, int W, int H, BlueArchiveConfig cfg)
        {
            int centerY = (int)Math.Round(H * cfg.divider_y);
            int halfSearch = Math.Max(4, (int)Math.Round(H * cfg.divider_search_half_ratio));
            int cmpOffset = Math.Max(3, (int)Math.Round(H * 0.0045));
            int xStart = Math.Max(0, (int)Math.Round(W * cfg.divider_x_start));
            int xEnd = Math.Min(W - 1, (int)Math.Round(W * cfg.divider_x_end));
            int stepX = Math.Max(2, (xEnd - xStart) / 160);

            int yMin = Math.Max(cmpOffset, centerY - halfSearch);
            int yMax = Math.Min(H - 1 - cmpOffset, centerY + halfSearch);

            for (int y = yMin; y <= yMax; y++)
            {
                int hits = 0;
                int total = 0;
                int rowCur = y * stride;
                int rowAbove = (y - cmpOffset) * stride;
                int rowBelow = (y + cmpOffset) * stride;

                for (int x = xStart; x <= xEnd; x += stepX)
                {
                    total++;
                    int off = x * 4;
                    int lCur = (buf[rowCur + off + 2] * 77 + buf[rowCur + off + 1] * 150 + buf[rowCur + off] * 29) >> 8;
                    int lAbv = (buf[rowAbove + off + 2] * 77 + buf[rowAbove + off + 1] * 150 + buf[rowAbove + off] * 29) >> 8;
                    int lBlw = (buf[rowBelow + off + 2] * 77 + buf[rowBelow + off + 1] * 150 + buf[rowBelow + off] * 29) >> 8;
                    double bg = (lAbv + lBlw) * 0.5;
                    if (lCur - bg >= cfg.divider_min_jump && lCur >= 70 && lCur <= 210)
                        hits++;
                }
                if (total > 0 && ((double)hits / total) >= cfg.divider_min_coverage)
                    return true;
            }
            return false;
        }

        private List<Rectangle> DetectChoiceBars(byte[] buf, int stride, int W, int H, Rectangle search, BlueArchiveConfig cfg)
        {
            var results = new List<Rectangle>();
            int y0 = Math.Max(0, search.Top);
            int y1 = Math.Min(H, search.Bottom);
            // Core central check band (x = 0.30..0.70 of screen width)
            int cx0 = Math.Max(search.Left, (int)Math.Round(W * 0.30));
            int cx1 = Math.Min(search.Right, (int)Math.Round(W * 0.70));
            if (cx1 <= cx0 || y1 <= y0) return results;

            int stepX = Math.Max(2, (cx1 - cx0) / 100);
            int minH = Math.Max(14, (int)Math.Round(H * cfg.choice_min_height_ratio));
            int maxH = Math.Max(minH + 10, (int)Math.Round(H * cfg.choice_max_height_ratio));
            int minW = (int)Math.Round(W * cfg.choice_min_width_ratio);
            int maxCenterOffset = (int)Math.Round(W * cfg.choice_max_center_offset_ratio);

            // Row coverage hysteresis: a strong row (>= choice_min_row_coverage) starts/extends a bar; weak rows
            // (>= choice_min_row_coverage_weak) only bridge it. Long, bold choice text pulls its rows down to ~0.55,
            // which used to split one button into a too-short top band (dropped) and a lower band (cropped text).
            double weakCov = cfg.choice_min_row_coverage_weak > 0 ? Math.Min(cfg.choice_min_row_coverage_weak, cfg.choice_min_row_coverage) : cfg.choice_min_row_coverage;
            bool[] isBarRow = new bool[y1 - y0];
            bool[] isWeakRow = new bool[y1 - y0];
            for (int y = y0; y < y1; y++)
            {
                int rowOff = y * stride;
                int brightCount = 0;
                int total = 0;
                for (int x = cx0; x < cx1; x += stepX)
                {
                    total++;
                    int idx = rowOff + x * 4;
                    int b = buf[idx];
                    int g = buf[idx + 1];
                    int r = buf[idx + 2];
                    int maxC = Math.Max(r, Math.Max(g, b));
                    int minC = Math.Min(r, Math.Min(g, b));
                    int luma = (r * 77 + g * 150 + b * 29) >> 8;
                    if (luma >= cfg.choice_min_luma && (maxC - minC) <= cfg.choice_max_saturation)
                        brightCount++;
                }
                double cov = total > 0 ? (double)brightCount / total : 0;
                if (cov >= cfg.choice_min_row_coverage) isBarRow[y - y0] = true;
                if (cov >= weakCov) isWeakRow[y - y0] = true;
            }

            // Group contiguous bright rows into vertical candidate bands (allowing 1-2px gap from dark text lines inside button)
            int i = 0;
            while (i < isBarRow.Length)
            {
                if (!isBarRow[i]) { i++; continue; }
                int start = i;
                int gap = 0;
                int lastStrong = i;
                while (i < isBarRow.Length)
                {
                    if (isBarRow[i]) { gap = 0; lastStrong = i; i++; }
                    else if (isWeakRow[i]) { gap = 0; i++; }
                    else { gap++; if (gap > Math.Max(3, H / 260)) break; i++; }
                }
                int end = lastStrong + 1;
                i = Math.Max(i, end);
                int bh = end - start;
                if (bh < minH || bh > maxH) continue;

                int topY = y0 + start;
                int midY = topY + bh / 2;
                // Measure exact horizontal extent of the light bar around top/bottom inner edges (avoiding text pixels at midY)
                int probeY1 = topY + Math.Max(2, bh / 5);
                int probeY2 = topY + bh - Math.Max(2, bh / 5);
                int leftX = FindEdge(buf, stride, W, search.Left, search.Right, probeY1, probeY2, cfg, true);
                int rightX = FindEdge(buf, stride, W, search.Left, search.Right, probeY1, probeY2, cfg, false);

                int bw = rightX - leftX;
                if (bw < minW) continue;
                int barCenterX = (leftX + rightX) / 2;
                if (Math.Abs(barCenterX - W / 2) > maxCenterOffset) continue;

                // Ensure the bar actually contains dark text pixels inside (not just an empty white flash/banner)
                int darkPx = CountDarkPixels(buf, stride, leftX + bw / 12, topY + bh / 6, rightX - bw / 12, topY + bh - bh / 6);
                // Only need *some* text: short choices like 「まさか……。」 leave ~110 dark samples on a full-width bar,
                // which the old area-scaled bar (bw*bh/1800 ≈ 124 at 1440p) rejected outright.
                if (darkPx < Math.Max(12, (bw * bh) / 9000)) continue;

                int padX = Math.Max(4, bw / 40);
                // No vertical padding: the band edges are exact, and the bilingual overlay draws the next choice's
                // translation in the gap between buttons, which padding would pull into this button's OCR crop.
                int padY = 0;
                results.Add(Rectangle.FromLTRB(
                    Math.Max(0, leftX - padX),
                    Math.Max(0, topY - padY),
                    Math.Min(W, rightX + padX),
                    Math.Min(H, topY + bh + padY)
                ));
            }

            // Blue Archive has 1 to 4 choice bars max
            if (results.Count > 4) results.Clear();
            return results;
        }

        private int FindEdge(byte[] buf, int stride, int W, int minX, int maxX, int y1, int y2, BlueArchiveConfig cfg, bool fromLeft)
        {
            int step = Math.Max(2, W / 640);
            int start = fromLeft ? minX : maxX - 1;
            int end = fromLeft ? maxX : minX;
            int dir = fromLeft ? step : -step;
            int run = 0;
            for (int x = start; fromLeft ? (x < end) : (x >= end); x += dir)
            {
                if (IsLightBarPixel(buf, stride, x, y1, cfg) || IsLightBarPixel(buf, stride, x, y2, cfg))
                {
                    run++;
                    if (run >= 3) return x - dir * 2;
                }
                else
                {
                    run = 0;
                }
            }
            return fromLeft ? maxX : minX;
        }

        private bool IsLightBarPixel(byte[] buf, int stride, int x, int y, BlueArchiveConfig cfg)
        {
            int idx = y * stride + x * 4;
            int b = buf[idx];
            int g = buf[idx + 1];
            int r = buf[idx + 2];
            int maxC = Math.Max(r, Math.Max(g, b));
            int minC = Math.Min(r, Math.Min(g, b));
            int luma = (r * 77 + g * 150 + b * 29) >> 8;
            return luma >= cfg.choice_min_luma && (maxC - minC) <= cfg.choice_max_saturation;
        }

        private int CountDarkPixels(byte[] buf, int stride, int x0, int y0, int x1, int y1)
        {
            int count = 0;
            int stepX = Math.Max(1, (x1 - x0) / 160);
            int stepY = Math.Max(1, (y1 - y0) / 24);
            for (int y = y0; y < y1; y += stepY)
            {
                int rowOff = y * stride;
                for (int x = x0; x < x1; x += stepX)
                {
                    int idx = rowOff + x * 4;
                    int luma = (buf[idx + 2] * 77 + buf[idx + 1] * 150 + buf[idx] * 29) >> 8;
                    if (luma < 145) count++;
                }
            }
            return count;
        }
    }

    public class GenericDetector : IGameDetector
    {
        public DetectionSnapshot Analyze(Bitmap frame, GameProfile profile)
        {
            var snap = new DetectionSnapshot();
            if (frame == null || profile.rois == null || profile.rois.dialogue == null) return snap;
            var client = new Rectangle(0, 0, frame.Width, frame.Height);
            int stride;
            byte[] buf = FastBitmapUtil.ExtractBgraBytes(frame, out stride);
            Rectangle dlgRect = profile.rois.dialogue.ToPixels(client);
            int white;
            double avgLuma;
            string sig = FastBitmapUtil.ComputeWhiteTextSignature(buf, stride, frame.Width, frame.Height, dlgRect, 48, 10, out white, out avgLuma);
            if (white > 12)
            {
                snap.HasDialogue = true;
                snap.DialogueWhiteCount = white;
                snap.DialogueSignature = sig;
            }
            return snap;
        }
    }
}
