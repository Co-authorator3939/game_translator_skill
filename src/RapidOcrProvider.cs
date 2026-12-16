using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace GameTranslator
{
    /// <summary>
    /// Persistent local open-source neural OCR fallback (RapidOCR / PP-OCRv4 ONNX) via tools/rapidocr_worker.py.
    /// Keeps the ONNX model warm in memory so each OCR call completes in ~60-120ms.
    /// Note: This repository is primarily built for translating Japanese games (ja -> zh-TW), so the worker
    /// is intentionally initialized once and not rebuilt on language-tag changes.
    /// </summary>
    internal sealed class RapidOcrProvider : IDisposable
    {
        private readonly object _lock = new object();
        private Process _proc;
        private StreamWriter _stdin;
        private StreamReader _stdout;
        private readonly JavaScriptSerializer _ser = new JavaScriptSerializer();
        private bool _disposed;

        private class WorkerHandshake
        {
            public bool ready { get; set; }
            public string error { get; set; }
        }

        private class WorkerReply
        {
            public List<string> lines { get; set; }
            public string error { get; set; }
        }

        public static RapidOcrProvider TryCreate(string rootDir, string langTag, out string failReason)
        {
            failReason = "";
            string scriptPath = Path.Combine(rootDir ?? "", "tools", "rapidocr_worker.py");
            if (!File.Exists(scriptPath))
            {
                string exeDir = AppDomain.CurrentDomain.BaseDirectory;
                string alt = Path.Combine(exeDir ?? "", "..", "tools", "rapidocr_worker.py");
                if (File.Exists(alt)) scriptPath = Path.GetFullPath(alt);
            }
            if (!File.Exists(scriptPath))
            {
                failReason = "找不到 tools/rapidocr_worker.py";
                return null;
            }

            var pythons = new List<string>();
            string envPy = Environment.GetEnvironmentVariable("GT_PYTHON");
            if (string.IsNullOrWhiteSpace(envPy)) envPy = Environment.GetEnvironmentVariable("CU_PYTHON");
            if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy.Trim())) pythons.Add(envPy.Trim());

            string baseRoot = !string.IsNullOrEmpty(rootDir) ? rootDir : Path.GetDirectoryName(Path.GetDirectoryName(scriptPath));
            if (!string.IsNullOrEmpty(baseRoot))
            {
                string[] venvCandidates = new string[]
                {
                    Path.Combine(baseRoot, ".venv", "Scripts", "python.exe"),
                    Path.Combine(baseRoot, "tools", ".venv", "Scripts", "python.exe")
                };
                foreach (var vc in venvCandidates)
                {
                    if (File.Exists(vc) && !pythons.Contains(vc)) pythons.Add(vc);
                }
            }
            pythons.Add("python");
            pythons.Add("py");
            pythons.Add("python3");

            string effectiveLang = string.IsNullOrWhiteSpace(langTag) ? "ja" : langTag.Trim();
            var errors = new List<string>();
            foreach (var py in pythons)
            {
                string args = (py == "py")
                    ? string.Format("-3 -u \"{0}\" --lang \"{1}\"", scriptPath, effectiveLang)
                    : string.Format("-u \"{0}\" --lang \"{1}\"", scriptPath, effectiveLang);

                RapidOcrProvider prov = null;
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = py,
                        Arguments = args,
                        UseShellExecute = false,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };
                    var p = Process.Start(psi);
                    if (p == null) continue;

                    // Drain stderr asynchronously so ONNX/Python warnings never fill the 4KB OS pipe and deadlock
                    var stderrTail = new Queue<string>();
                    p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (string.IsNullOrEmpty(e.Data)) return;
                        lock (stderrTail)
                        {
                            stderrTail.Enqueue(e.Data);
                            while (stderrTail.Count > 4) stderrTail.Dequeue();
                        }
                    };
                    p.BeginErrorReadLine();

                    prov = new RapidOcrProvider
                    {
                        _proc = p,
                        _stdin = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true },
                        _stdout = p.StandardOutput
                    };

                    // Wait up to 30 seconds for first-run ONNX model download/warm-up handshake
                    string line = ReadLineWithTimeout(prov._stdout, 30000);
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        string errSnippet = "";
                        lock (stderrTail) { if (stderrTail.Count > 0) errSnippet = " | stderr: " + string.Join(" / ", stderrTail.ToArray()); }
                        errors.Add(py + ": startup timeout" + errSnippet);
                        prov.Dispose();
                        continue;
                    }
                    var hs = prov._ser.Deserialize<WorkerHandshake>(line);
                    if (hs != null && hs.ready)
                        return prov;

                    errors.Add(py + ": " + (hs != null && !string.IsNullOrEmpty(hs.error) ? hs.error : "not ready"));
                    prov.Dispose();
                }
                catch (Exception ex)
                {
                    errors.Add(py + ": " + ex.Message);
                    if (prov != null) prov.Dispose();
                }
            }

            failReason = "RapidOCR 不可用（可執行 pip install rapidocr onnxruntime pillow；詳情: " + string.Join("; ", errors.ToArray()) + "）";
            return null;
        }

        private static string ReadLineWithTimeout(StreamReader reader, int timeoutMs)
        {
            var task = reader.ReadLineAsync();
            if (task.Wait(timeoutMs)) return task.Result;
            return null;
        }

        public List<string> RecognizeLines(Bitmap bmp)
        {
            var lines = new List<string>();
            if (bmp == null) return lines;

            lock (_lock)
            {
                if (_disposed || _proc == null || _proc.HasExited)
                    throw new InvalidOperationException("RapidOCR worker is not running.");

                byte[] pngBytes;
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    pngBytes = ms.ToArray();
                }

                string req = "{\"png_b64\":\"" + Convert.ToBase64String(pngBytes) + "\"}";
                _stdin.WriteLine(req);
                string resp = ReadLineWithTimeout(_stdout, 15000);
                if (string.IsNullOrWhiteSpace(resp))
                    throw new TimeoutException("RapidOCR worker timed out.");

                var rep = _ser.Deserialize<WorkerReply>(resp);
                if (rep != null && !string.IsNullOrEmpty(rep.error))
                    throw new InvalidOperationException("RapidOCR worker error: " + rep.error);
                if (rep != null && rep.lines != null)
                    lines.AddRange(rep.lines);
            }
            return lines;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                try { if (_stdin != null) { _stdin.WriteLine("{\"cmd\":\"quit\"}"); _stdin.Close(); } } catch { }
                try { if (_proc != null && !_proc.HasExited) _proc.Kill(); } catch { }
                try { if (_proc != null) _proc.Dispose(); } catch { }
                _proc = null;
                _stdin = null;
                _stdout = null;
            }
        }
    }
}
