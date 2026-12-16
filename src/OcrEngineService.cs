using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Windows.Foundation;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace GameTranslator
{
    public class OcrEngineService : IDisposable
    {
        private readonly object _sync = new object();
        private OcrEngine _winEngine;
        private OneOcrProvider _oneOcr;
        private RapidOcrProvider _rapidOcr;
        private string _langTag;
        private string _rootDir;
        private bool _disposed;

        public string ActiveLanguage { get { return _langTag; } }
        public string ActiveBackend { get; private set; }      // "oneocr", "rapidocr", "windows_ocr"
        public string ActiveBackendLabel { get; private set; } // "OneOCR", "RapidOCR", "WinOCR"
        public bool IsFallback { get; private set; }
        public string FallbackReason { get; private set; }
        public bool PrefersRawImage { get { return _oneOcr != null || _rapidOcr != null; } }

        public event Action<string, bool, string> BackendChanged;

        public OcrEngineService(string languageTag, string rootDir = "")
        {
            _rootDir = rootDir ?? "";
            ActiveBackend = "windows_ocr";
            ActiveBackendLabel = "WinOCR";
            IsFallback = false;
            FallbackReason = "";
            Initialize(languageTag);
        }

        public void Initialize(string languageTag)
        {
            bool notify = false;
            string notifyBackend = null;
            bool notifyFallback = false;
            string notifyReason = null;

            lock (_sync)
            {
                if (_disposed) return;
                _langTag = string.IsNullOrEmpty(languageTag) ? "ja" : languageTag;

                // Keep Windows.Media.Ocr ready as final safety-net fallback
                InitWinOcr(_langTag);

                // Intentional design: this repository is built primarily for translating Japanese games (ja -> zh-TW).
                // Initialize neural backends (OneOCR / RapidOCR) once for Japanese and do NOT tear down/rebuild them
                // on language-tag changes (only Windows.Media.Ocr above refreshes as a safety-net fallback).
                if (_oneOcr != null || _rapidOcr != null) return;

                string oneErr;
                _oneOcr = OneOcrProvider.TryCreate(_rootDir, out oneErr);
                if (_oneOcr != null)
                {
                    SetBackendLocked("oneocr", "OneOCR", false, "", out notifyBackend, out notifyFallback, out notifyReason);
                    notify = true;
                }
                else
                {
                    string rapidErr;
                    _rapidOcr = RapidOcrProvider.TryCreate(_rootDir, _langTag, out rapidErr);
                    if (_rapidOcr != null)
                    {
                        SetBackendLocked("rapidocr", "RapidOCR", true,
                            "OneOCR 不可用（" + oneErr + "），已自動降級至本機開源神經網路 RapidOCR",
                            out notifyBackend, out notifyFallback, out notifyReason);
                        notify = true;
                    }
                    else
                    {
                        SetBackendLocked("windows_ocr", "WinOCR", true,
                            "OneOCR 不可用（" + oneErr + "）；RapidOCR 亦不可用（" + rapidErr + "），已降級至內建 Windows.Media.Ocr",
                            out notifyBackend, out notifyFallback, out notifyReason);
                        notify = true;
                    }
                }
            }
            if (notify) RaiseBackendChanged(notifyBackend, notifyFallback, notifyReason);
        }

        private void SetBackendLocked(string backend, string label, bool isFallback, string reason,
            out string outBackend, out bool outFallback, out string outReason)
        {
            ActiveBackend = backend;
            ActiveBackendLabel = label;
            IsFallback = isFallback;
            FallbackReason = reason ?? "";
            outBackend = ActiveBackend;
            outFallback = IsFallback;
            outReason = FallbackReason;
        }

        private void RaiseBackendChanged(string backend, bool isFallback, string reason)
        {
            var h = BackendChanged;
            if (h != null) h(backend, isFallback, reason);
        }

        private void InitWinOcr(string languageTag)
        {
            OcrEngine eng = null;
            try
            {
                var lang = new Language(languageTag);
                if (OcrEngine.IsLanguageSupported(lang))
                    eng = OcrEngine.TryCreateFromLanguage(lang);
            }
            catch { }

            if (eng == null)
            {
                eng = OcrEngine.TryCreateFromUserProfileLanguages();
                if (eng != null) _langTag = eng.RecognizerLanguage.LanguageTag;
            }
            if (eng == null)
            {
                var avail = OcrEngine.AvailableRecognizerLanguages;
                if (avail != null && avail.Count > 0)
                {
                    eng = OcrEngine.TryCreateFromLanguage(avail[0]);
                    _langTag = avail[0].LanguageTag;
                }
            }
            _winEngine = eng;
        }

        private static T AwaitOp<T>(IAsyncOperation<T> op)
        {
            if (op.Status == AsyncStatus.Completed) return op.GetResults();
            using (var ev = new ManualResetEventSlim(false))
            {
                op.Completed = delegate(IAsyncOperation<T> info, AsyncStatus status) { ev.Set(); };
                ev.Wait();
                return op.GetResults();
            }
        }

        /// <summary>
        /// Runs OCR using active backend priority: OneOCR -> RapidOCR -> Windows.Media.Ocr.
        /// Automatically degrades and notifies listeners if a primary backend fails at runtime.
        /// </summary>
        public List<string> RecognizeLines(Bitmap bmp, int targetHeight)
        {
            if (bmp == null || bmp.Width < 4 || bmp.Height < 4) return new List<string>();

            bool notify = false;
            string notifyBackend = null;
            bool notifyFallback = false;
            string notifyReason = null;
            List<string> result = null;

            lock (_sync)
            {
                if (_disposed) return new List<string>();

                // 1) Primary: local Windows 11 OneOCR
                if (_oneOcr != null)
                {
                    try
                    {
                        using (var work = PreparePaddedBitmap(bmp, 1.0, 56))
                        {
                            var raw = _oneOcr.RecognizeLines(work);
                            var cleaned = CleanLines(raw);
                            if (cleaned.Count > 0) return cleaned;
                        }
                        // Retry with gentle upscale for tiny crops
                        if (bmp.Height < 48)
                        {
                            using (var work = PreparePaddedBitmap(bmp, 1.6, 56))
                            {
                                var raw = _oneOcr.RecognizeLines(work);
                                var cleaned = CleanLines(raw);
                                if (cleaned.Count > 0) return cleaned;
                            }
                        }
                        return new List<string>();
                    }
                    catch (Exception ex)
                    {
                        try { _oneOcr.Dispose(); } catch { }
                        _oneOcr = null;
                        string rapidErr;
                        _rapidOcr = RapidOcrProvider.TryCreate(_rootDir, _langTag, out rapidErr);
                        if (_rapidOcr != null)
                            SetBackendLocked("rapidocr", "RapidOCR", true, "OneOCR 執行錯誤（" + ex.Message + "），已自動降級至 RapidOCR",
                                out notifyBackend, out notifyFallback, out notifyReason);
                        else
                            SetBackendLocked("windows_ocr", "WinOCR", true, "OneOCR 執行錯誤（" + ex.Message + "），且 RapidOCR 不可用，已降級至 WinOCR",
                                out notifyBackend, out notifyFallback, out notifyReason);
                        notify = true;
                    }
                }

                // 2) Fallback #1: local open-source RapidOCR (PP-OCR ONNX)
                if (_rapidOcr != null)
                {
                    try
                    {
                        using (var work = PreparePaddedBitmap(bmp, 1.0, 32))
                        {
                            var raw = _rapidOcr.RecognizeLines(work);
                            result = CleanLines(raw);
                        }
                    }
                    catch (Exception ex)
                    {
                        try { _rapidOcr.Dispose(); } catch { }
                        _rapidOcr = null;
                        SetBackendLocked("windows_ocr", "WinOCR", true,
                            "RapidOCR 執行錯誤（" + ex.Message + "），已自動降級至內建 Windows.Media.Ocr",
                            out notifyBackend, out notifyFallback, out notifyReason);
                        notify = true;
                    }
                }

                // 3) Fallback #2: built-in Windows.Media.Ocr
                if (result == null)
                {
                    if (_winEngine == null)
                    {
                        result = new List<string>();
                    }
                    else
                    {
                        var lines = RunWinOcrPass(bmp, 1.0, true);
                        if (lines.Count == 0)
                        {
                            double scale = 1.8;
                            if (targetHeight > 0 && bmp.Height < targetHeight)
                                scale = Math.Max(1.4, Math.Min(2.2, (double)targetHeight / bmp.Height));
                            lines = RunWinOcrPass(bmp, scale, true);
                        }
                        if (lines.Count == 0 && bmp.Height > 140)
                            lines = RunWinOcrPass(bmp, 0.65, true);
                        result = lines;
                    }
                }
            }

            if (notify) RaiseBackendChanged(notifyBackend, notifyFallback, notifyReason);
            return result;
        }

        private List<string> CleanLines(List<string> raw)
        {
            var result = new List<string>();
            if (raw == null) return result;
            foreach (var r in raw)
            {
                string c = CleanOcrLine(r, _langTag);
                if (!string.IsNullOrEmpty(c)) result.Add(c);
            }
            return result;
        }

        private static Bitmap PreparePaddedBitmap(Bitmap bmp, double scale, int minDim)
        {
            int nw = Math.Max(4, (int)Math.Round(bmp.Width * scale));
            int nh = Math.Max(4, (int)Math.Round(bmp.Height * scale));
            int pad = Math.Max(20, Math.Min(48, nh / 3));
            int outW = Math.Max(minDim, nw + pad * 2);
            int outH = Math.Max(minDim, nh + pad * 2);
            int ox = (outW - nw) / 2;
            int oy = (outH - nh) / 2;

            var work = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(work))
            {
                g.Clear(SampleEdgeColor(bmp));
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(bmp, ox, oy, nw, nh);
            }
            return work;
        }

        private List<string> RunWinOcrPass(Bitmap bmp, double scale, bool addPadding)
        {
            var result = new List<string>();
            int nw = Math.Max(4, (int)Math.Round(bmp.Width * scale));
            int nh = Math.Max(4, (int)Math.Round(bmp.Height * scale));
            int pad = addPadding ? Math.Max(20, Math.Min(48, nh / 3)) : 0;

            using (var work = new Bitmap(nw + pad * 2, nh + pad * 2, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(work))
                {
                    if (pad > 0)
                    {
                        Color bg = SampleEdgeColor(bmp);
                        g.Clear(bg);
                    }
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bmp, pad, pad, nw, nh);
                }

                byte[] bytes;
                using (var ms = new MemoryStream())
                {
                    work.Save(ms, ImageFormat.Bmp);
                    bytes = ms.ToArray();
                }

                using (var ras = new InMemoryRandomAccessStream())
                {
                    using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
                    {
                        writer.WriteBytes(bytes);
                        AwaitOp(writer.StoreAsync());
                        writer.DetachStream();
                    }
                    ras.Seek(0);

                    var dec = AwaitOp(BitmapDecoder.CreateAsync(ras));
                    using (var sb = AwaitOp(dec.GetSoftwareBitmapAsync()))
                    {
                        var ocr = AwaitOp(_winEngine.RecognizeAsync(sb));
                        if (ocr != null && ocr.Lines != null)
                        {
                            foreach (var line in ocr.Lines)
                            {
                                string cleaned = CleanOcrLine(line.Text, _langTag);
                                if (!string.IsNullOrEmpty(cleaned))
                                    result.Add(cleaned);
                            }
                        }
                    }
                }
            }
            return result;
        }

        private static Color SampleEdgeColor(Bitmap bmp)
        {
            try
            {
                int w = bmp.Width;
                int h = bmp.Height;
                Color c1 = bmp.GetPixel(Math.Min(1, w - 1), Math.Min(1, h - 1));
                Color c2 = bmp.GetPixel(Math.Max(0, w - 2), Math.Min(1, h - 1));
                Color c3 = bmp.GetPixel(Math.Min(1, w - 1), Math.Max(0, h - 2));
                Color c4 = bmp.GetPixel(Math.Max(0, w - 2), Math.Max(0, h - 2));
                return Color.FromArgb(255,
                    (c1.R + c2.R + c3.R + c4.R) / 4,
                    (c1.G + c2.G + c3.G + c4.G) / 4,
                    (c1.B + c2.B + c3.B + c4.B) / 4);
            }
            catch
            {
                return Color.FromArgb(255, 24, 30, 42);
            }
        }

        public string RecognizeText(Bitmap bmp, int targetHeight, string joiner)
        {
            var lines = RecognizeLines(bmp, targetHeight);
            return string.Join(joiner, lines.ToArray());
        }

        private static bool IsCjkOrJp(char c)
        {
            return (c >= 0x3000 && c <= 0x30FF) ||
                   (c >= 0x31F0 && c <= 0x31FF) ||
                   (c >= 0x4E00 && c <= 0x9FFF) ||
                   (c >= 0xFF00 && c <= 0xFFEF);
        }

        public static string CleanOcrLine(string raw, string langTag)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            if (langTag != null && (langTag.StartsWith("ja", StringComparison.OrdinalIgnoreCase) || langTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase)))
            {
                var sb = new StringBuilder(s.Length);
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c == ' ')
                    {
                        char prev = sb.Length > 0 ? sb[sb.Length - 1] : '\0';
                        char next = (i + 1 < s.Length) ? s[i + 1] : '\0';
                        if (IsCjkOrJp(prev) || IsCjkOrJp(next))
                            continue;
                    }
                    sb.Append(c);
                }
                s = sb.ToString();
            }
            s = Regex.Replace(s, @"\s{2,}", " ").Trim();
            return s;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                try { if (_oneOcr != null) _oneOcr.Dispose(); } catch { }
                try { if (_rapidOcr != null) _rapidOcr.Dispose(); } catch { }
                _oneOcr = null;
                _rapidOcr = null;
            }
        }
    }
}
