using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace GameTranslator
{
    public class NoteCompletionEventArgs
    {
        public int RequestId;
        public string Prefix;
        public string Completion;
    }

    /// <summary>
    /// Manages the user's notebook file (append + tail style snapshot) and coordinates
    /// inline ghost-text AI completions via either an independent resident subagent (`gt-noter`
    /// polling /gt_note) or DirectLlmClient when an openai_http backend is active.
    /// </summary>
    public class NoteService : IDisposable
    {
        private const int DefaultHandoffAfter = 50;
        private const int DefaultPrewarmLead = 4;
        private const double ActiveStaleSec = 55.0;
        private const int MaxSnapshotEntries = 20;
        private const int MaxSnapshotChars = 2200;
        private const int TailReadBytes = 65536;

        private class PendingRequest
        {
            public int Id;
            public string Prefix;
            public string Suffix;
            public string GameRef;
            public string FilePath;
        }

        private readonly IpcStore _store;
        private readonly DirectLlmClient _directLlm = new DirectLlmClient();
        private readonly string _stopFlag;
        private readonly object _gate = new object();

        private volatile bool _disposed;
        private string _notebookPath = "";
        private int _nextReqId = 1;
        private int _latestReqId = 0;
        private PendingRequest _pendingReq;

        // Track what the active gt-noter worker has already seen in its conversation history
        private string _syncedFilePath = "";
        private DateTime _syncedMtimeUtc = DateTime.MinValue;
        private long _syncedFileLen = -1;
        private readonly List<string> _pendingSavedDeltas = new List<string>();

        // Worker lifecycle & seamless pre-warmed handoff
        private bool _hasActiveWorker;
        private int _activeCount;
        private bool _prewarmSent;
        private long _lastActiveTicks;
        private int _inFlightReqId;
        private string _inFlightPrefix = "";

        public event Action<NoteCompletionEventArgs> CompletionReceived;
        public event Action<bool> WorkerStatusChanged;

        public NoteService(IpcStore store)
        {
            _store = store;
            _stopFlag = Path.Combine(store.StateDir, "ipc", "stop.flag");
        }

        public string NotebookPath
        {
            get { lock (_gate) { return _notebookPath; } }
        }

        public bool IsWorkerActive
        {
            get
            {
                lock (_gate)
                {
                    return _hasActiveWorker && SecondsSinceActive() < ActiveStaleSec;
                }
            }
        }

        private void TouchActiveWorker()
        {
            Interlocked.Exchange(ref _lastActiveTicks, DateTime.UtcNow.Ticks);
        }

        private double SecondsSinceActive()
        {
            long ticks = Interlocked.Read(ref _lastActiveTicks);
            if (ticks <= 0) return double.MaxValue;
            return (DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)).TotalSeconds;
        }

        public void SetNotebookPath(string path)
        {
            string norm = (path ?? "").Trim();
            lock (_gate)
            {
                if (!string.Equals(_notebookPath, norm, StringComparison.OrdinalIgnoreCase))
                {
                    _notebookPath = norm;
                    _syncedFilePath = "";
                    _syncedMtimeUtc = DateTime.MinValue;
                    _syncedFileLen = -1;
                    _pendingSavedDeltas.Clear();
                }
            }
        }

        /// <summary>
        /// Appends a note entry to the active notebook file, preserving existing encoding (UTF-8 / BOM),
        /// newline style (CRLF / LF), and paragraph blank-line separation when detected.
        /// </summary>
        public bool AppendNote(string text, out string error)
        {
            error = "";
            string clean = (text ?? "").TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(clean))
            {
                error = "筆記內容為空";
                return false;
            }

            string path = NotebookPath;
            if (string.IsNullOrEmpty(path))
            {
                error = "尚未選擇筆記本檔案";
                return false;
            }

            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                bool hasBom = false;
                string nl = Environment.NewLine;
                bool needsLeadingNl = false;
                bool useBlankLineSep = false;
                string tail = "";
                bool fileExists = File.Exists(path);

                if (fileExists)
                {
                    byte[] tailBytes = ReadTailRawBytes(path, 8192, out hasBom);
                    if (tailBytes.Length > 0)
                    {
                        tail = Encoding.UTF8.GetString(tailBytes);
                        if (tail.Contains("\r\n")) nl = "\r\n";
                        else if (tail.Contains("\n")) nl = "\n";

                        if (!tail.EndsWith("\n"))
                            needsLeadingNl = true;

                        // Detect if user's notebook separates entries with a blank line
                        if (tail.Contains("\n\n") || tail.Contains("\r\n\r\n"))
                            useBlankLineSep = true;
                    }
                }

                string normalized = clean.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", nl);
                var sb = new StringBuilder();
                if (fileExists)
                {
                    if (needsLeadingNl) sb.Append(nl);
                    if (useBlankLineSep && !tail.EndsWith("\n\n") && !tail.EndsWith("\r\n\r\n"))
                        sb.Append(nl);
                }
                sb.Append(normalized);
                sb.Append(nl);
                if (!fileExists)
                {
                    File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                }
                else
                {
                    using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                    using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                    {
                        sw.Write(sb.ToString());
                    }
                }

                var fi = new FileInfo(path);
                lock (_gate)
                {
                    if (string.Equals(_syncedFilePath, path, StringComparison.OrdinalIgnoreCase))
                    {
                        _syncedMtimeUtc = fi.LastWriteTimeUtc;
                        _syncedFileLen = fi.Length;
                        _pendingSavedDeltas.Add(clean);
                        if (_pendingSavedDeltas.Count > 12) _pendingSavedDeltas.RemoveAt(0);
                    }
                }
                _store.Log("NoteService: appended note (" + clean.Length + " chars) -> " + Path.GetFileName(path));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                _store.Log("NoteService AppendNote error: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Cancels any pending/in-flight completion so stale responses will be ignored.
        /// </summary>
        public void CancelPending()
        {
            lock (_gate)
            {
                _latestReqId = _nextReqId++;
                _pendingReq = null;
            }
        }

        /// <summary>
        /// Queues an inline completion request (latest-wins). Dispatches to resident gt-noter worker
        /// when active, or falls back to DirectLlmClient if an openai_http backend is selected.
        /// </summary>
        public int RequestCompletion(string prefix, string suffix)
        {
            if (string.IsNullOrWhiteSpace(prefix)) return 0;

            int reqId;
            string path;
            bool workerAlive;
            string gameRef = FindMatchingGameContext(prefix);
            BackendOption backend = _store.ActiveBackend;
            bool useDirectHttp = false;

            lock (_gate)
            {
                reqId = _nextReqId++;
                _latestReqId = reqId;
                path = _notebookPath;
                workerAlive = _hasActiveWorker && SecondsSinceActive() < ActiveStaleSec;
                useDirectHttp = (!workerAlive && backend != null && backend.mode == "openai_http");
                if (!useDirectHttp)
                {
                    _pendingReq = new PendingRequest
                    {
                        Id = reqId,
                        Prefix = prefix,
                        Suffix = suffix ?? "",
                        GameRef = gameRef,
                        FilePath = path
                    };
                    Monitor.PulseAll(_gate);
                }
                else
                {
                    _pendingReq = null;
                }
            }

            if (useDirectHttp)
            {
                if (backend != null && backend.mode == "openai_http")
                {
                    int capturedId = reqId;
                    string capturedPrefix = prefix;
                    string capturedSuffix = suffix ?? "";
                    string capturedPath = path;
                    string capturedGameRef = gameRef;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            string snap = ReadTailSnapshot(capturedPath, MaxSnapshotEntries, MaxSnapshotChars);
                            string comp = _directLlm.CompleteNote(backend, snap, capturedGameRef, capturedPrefix, capturedSuffix) ?? "";
                            bool isCurrent;
                            lock (_gate) { isCurrent = (capturedId == _latestReqId); }
                            if (isCurrent)
                            {
                                var h = CompletionReceived;
                                if (h != null) h(new NoteCompletionEventArgs { RequestId = capturedId, Prefix = capturedPrefix, Completion = comp });
                            }
                        }
                        catch (Exception ex)
                        {
                            _store.Log("NoteService DirectLlm completion error: " + ex.Message);
                        }
                    });
                }
            }

            return reqId;
        }

        /// <summary>
        /// Handles long-polling requests from the resident gt-noter subagent (/gt_note).
        /// </summary>
        public string HandleWorkerPoll(string mode, int replyId, string completionText, int waitSec, string style, Func<bool> isConnected)
        {
            string normStyle = (style ?? "mcp").Trim().ToLowerInvariant();
            if (normStyle != "ps" && normStyle != "bash") normStyle = "mcp";
            string retryCmd = normStyle == "mcp"
                ? "call_mcp_tool(ServerName=\"game-translator\", ToolName=\"gt_note_next\", Arguments={})"
                : "gt_note";
            string retryStartCmd = normStyle == "mcp"
                ? "call_mcp_tool(ServerName=\"game-translator\", ToolName=\"gt_note_next\", Arguments={\"mode\": \"start\"})"
                : "gt_note start";

            NoteCompletionEventArgs toEmit = null;
            bool notifyWorkerOnline = false;
            var sb = new StringBuilder();

            lock (_gate)
            {
                int handoffAfter = DefaultHandoffAfter;
                int prewarmAt = Math.Max(1, handoffAfter - DefaultPrewarmLead);

                if (mode == "start")
                {
                    if (_hasActiveWorker && _activeCount >= prewarmAt && _activeCount < handoffAfter && SecondsSinceActive() < ActiveStaleSec)
                    {
                        var standbySw = Stopwatch.StartNew();
                        _store.Log(string.Format("NoteService: pre-warmed standby worker parked (outgoing {0}/{1})", _activeCount, handoffAfter));
                        while (!_disposed && _hasActiveWorker && _activeCount >= prewarmAt && _activeCount < handoffAfter && SecondsSinceActive() < ActiveStaleSec)
                        {
                            if (File.Exists(_stopFlag)) return "筆記補全已停止。請立刻結束，最後只回覆：STOPPED";
                            if (isConnected != null && !isConnected()) return null;
                            if (standbySw.Elapsed.TotalSeconds >= waitSec)
                                return "（正在等待上一班交接，暫無須動作）請再呼叫：" + retryStartCmd;
                            Monitor.Wait(_gate, 150);
                        }
                        if (File.Exists(_stopFlag) || _disposed) return "筆記補全已停止。請立刻結束，最後只回覆：STOPPED";
                        if (isConnected != null && !isConnected()) return null;
                    }

                    bool wasActive = _hasActiveWorker && SecondsSinceActive() < ActiveStaleSec;
                    _hasActiveWorker = true;
                    _activeCount = 0;
                    _prewarmSent = false;
                    _inFlightReqId = 0;
                    _inFlightPrefix = "";
                    // Force fresh style snapshot on first request of a new worker
                    _syncedFilePath = "";
                    _syncedMtimeUtc = DateTime.MinValue;
                    _syncedFileLen = -1;
                    _pendingSavedDeltas.Clear();
                    TouchActiveWorker();
                    if (!wasActive) notifyWorkerOnline = true;
                }
                else
                {
                    bool wasActive = _hasActiveWorker && SecondsSinceActive() < ActiveStaleSec;
                    _hasActiveWorker = true;
                    TouchActiveWorker();
                    if (!wasActive) notifyWorkerOnline = true;

                    // Process completion reply if provided
                    int targetId = replyId > 0 ? replyId : _inFlightReqId;
                    if (targetId > 0 && targetId == _inFlightReqId)
                    {
                        string cleaned = CleanCompletion(completionText, _inFlightPrefix);
                        if (targetId == _latestReqId)
                        {
                            toEmit = new NoteCompletionEventArgs
                            {
                                RequestId = targetId,
                                Prefix = _inFlightPrefix,
                                Completion = cleaned
                            };
                        }
                        _inFlightReqId = 0;
                        _inFlightPrefix = "";
                        _activeCount++;

                        if (_activeCount >= handoffAfter)
                        {
                            _hasActiveWorker = false;
                            _prewarmSent = false;
                            Monitor.PulseAll(_gate);
                            if (toEmit != null) EmitCompletionAsync(toEmit);
                            EmitWorkerStatusAsync(false);
                            return string.Format("已完成本輪 {0} 次筆記補全。請立刻結束交棒給下一班，最後只回覆：NOTE_HANDOFF_NEEDED", _activeCount);
                        }
                        if (!_prewarmSent && _activeCount >= prewarmAt)
                        {
                            _prewarmSent = true;
                            sb.AppendLine(string.Format("【換班預告】本輪已補全 {0}/{1} 次：請先用 send_message 傳送「NOTE_HANDOFF_PREWARM」給主 Agent（只傳這一次、絕對不要結束），然後照常繼續補全！", _activeCount, handoffAfter));
                        }
                    }
                }

                if (toEmit != null) EmitCompletionAsync(toEmit);
                if (notifyWorkerOnline) EmitWorkerStatusAsync(true);

                // Long-poll wait for next completion request
                var sw = Stopwatch.StartNew();
                while (!_disposed)
                {
                    if (File.Exists(_stopFlag))
                    {
                        _hasActiveWorker = false;
                        EmitWorkerStatusAsync(false);
                        return "筆記補全已停止。請立刻結束，最後只回覆：STOPPED";
                    }
                    if (isConnected != null && !isConnected())
                    {
                        _hasActiveWorker = false;
                        Monitor.PulseAll(_gate);
                        EmitWorkerStatusAsync(false);
                        return null;
                    }

                    if (_pendingReq != null)
                    {
                        var req = _pendingReq;
                        _pendingReq = null;
                        _inFlightReqId = req.Id;
                        _inFlightPrefix = req.Prefix;
                        TouchActiveWorker();

                        BuildWorkerPromptLocked(sb, req, normStyle);
                        return sb.ToString();
                    }

                    if (sw.Elapsed.TotalSeconds >= waitSec)
                    {
                        TouchActiveWorker();
                        sb.Append("（暫時沒有新的筆記補全請求）請再呼叫：" + retryCmd);
                        return sb.ToString();
                    }
                    TouchActiveWorker();
                    Monitor.Wait(_gate, 150);
                }
                return "筆記補全已停止。請立刻結束，最後只回覆：STOPPED";
            }
        }

        private void BuildWorkerPromptLocked(StringBuilder sb, PendingRequest req, string normStyle)
        {
            string path = req.FilePath ?? "";
            bool needSnapshot = false;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    var fi = new FileInfo(path);
                    if (!string.Equals(_syncedFilePath, path, StringComparison.OrdinalIgnoreCase) ||
                        fi.LastWriteTimeUtc != _syncedMtimeUtc ||
                        fi.Length != _syncedFileLen)
                    {
                        needSnapshot = true;
                        _syncedFilePath = path;
                        _syncedMtimeUtc = fi.LastWriteTimeUtc;
                        _syncedFileLen = fi.Length;
                        _pendingSavedDeltas.Clear();
                    }
                }
                catch { }
            }

            if (needSnapshot)
            {
                string snap = ReadTailSnapshot(path, MaxSnapshotEntries, MaxSnapshotChars);
                if (!string.IsNullOrEmpty(snap))
                {
                    sb.AppendLine("[NOTE_CTX] 檔案：" + Path.GetFileName(path) + "（以下為檔尾近期筆記，請嚴格模仿其格式、分隔符與風格）");
                    sb.AppendLine(snap);
                    sb.AppendLine();
                }
            }
            else if (_pendingSavedDeltas.Count > 0)
            {
                sb.AppendLine("[SAVED] 使用者剛存入筆記的新條目：");
                for (int i = 0; i < _pendingSavedDeltas.Count; i++)
                    sb.AppendLine(_pendingSavedDeltas[i]);
                sb.AppendLine();
                _pendingSavedDeltas.Clear();
            }

            if (!string.IsNullOrEmpty(req.GameRef))
            {
                sb.AppendLine("[GAME_REF] 僅供判斷詞義參考，切勿模仿此格式：");
                sb.AppendLine(req.GameRef);
                sb.AppendLine();
            }

            sb.AppendLine(string.Format("[COMPLETE #{0}]", req.Id));
            sb.AppendLine("<<<PREFIX>>>");
            sb.AppendLine(req.Prefix);
            if (!string.IsNullOrEmpty(req.Suffix))
            {
                sb.AppendLine("<<<SUFFIX>>>");
                sb.AppendLine(req.Suffix);
            }
            sb.AppendLine("<<<END>>>");
            if (normStyle == "mcp")
                sb.Append(string.Format("只回傳接在 PREFIX 後面的補全文字（不可重複 PREFIX），呼叫 call_mcp_tool(ServerName=\"game-translator\", ToolName=\"gt_note_next\", Arguments={{\"id\": {0}, \"completion\": \"...\"}})", req.Id));
            else
                sb.Append(string.Format("只回傳接在 PREFIX 後面的補全文字（不可重複 PREFIX），執行 gt_note --id {0} \"...\"", req.Id));
        }

        private string FindMatchingGameContext(string prefix)
        {
            if (_store == null || string.IsNullOrWhiteSpace(prefix)) return "";
            // Extract last non-empty line and its leading token(s)
            string[] lines = prefix.Replace("\r\n", "\n").Split('\n');
            string lastLine = "";
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                if (!string.IsNullOrWhiteSpace(lines[i])) { lastLine = lines[i].Trim(); break; }
            }
            if (lastLine.Length < 2) return "";

            string[] tokens = lastLine.Split(new[] { ' ', '\t', '\u3000' }, StringSplitOptions.RemoveEmptyEntries);
            string needle = tokens.Length > 0 ? tokens[0] : lastLine;
            if (needle.Length < 2) return "";

            var history = _store.GetHistorySnapshot();
            int checkedCount = 0;
            for (int i = history.Count - 1; i >= 0 && checkedCount < 5; i--)
            {
                var h = history[i];
                if (h == null || h.type != "dialogue") continue;
                checkedCount++;
                string jp = !string.IsNullOrWhiteSpace(h.jp_fixed) ? h.jp_fixed : (h.jp ?? "");
                if (jp.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string zh = h.zh ?? "";
                    return string.IsNullOrEmpty(zh) ? ("JP: " + jp) : ("JP: " + jp + "\nZH: " + zh);
                }
            }
            return "";
        }

        private static string CleanCompletion(string raw, string prefix)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.Replace("\r\n", "\n").TrimEnd('\r', '\n');
            // Strip accidental markdown code fences
            if (s.StartsWith("```"))
            {
                int nl = s.IndexOf('\n');
                if (nl >= 0) s = s.Substring(nl + 1);
                if (s.EndsWith("```")) s = s.Substring(0, s.Length - 3).TrimEnd('\r', '\n');
            }
            // If model echoed prefix despite instructions, strip the overlapping prefix
            if (!string.IsNullOrEmpty(prefix) && s.StartsWith(prefix, StringComparison.Ordinal))
                s = s.Substring(prefix.Length);
            else if (!string.IsNullOrEmpty(prefix))
            {
                string trimmedPrefix = prefix.TrimStart('\r', '\n');
                if (trimmedPrefix.Length > 0 && s.StartsWith(trimmedPrefix, StringComparison.Ordinal))
                    s = s.Substring(trimmedPrefix.Length);
            }
            return s;
        }

        public static string ReadTailSnapshot(string path, int maxEntries, int maxChars)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
            try
            {
                bool bom;
                byte[] bytes = ReadTailRawBytes(path, TailReadBytes, out bom);
                if (bytes.Length == 0) return "";
                string text = Encoding.UTF8.GetString(bytes);
                if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
                text = text.Replace("\r\n", "\n").Replace("\r", "\n");

                string[] allLines = text.Split('\n');
                var kept = new List<string>();
                int nonEmpty = 0;
                int totalChars = 0;
                for (int i = allLines.Length - 1; i >= 0; i--)
                {
                    string ln = allLines[i];
                    bool isEmpty = string.IsNullOrWhiteSpace(ln);
                    if (kept.Count == 0 && isEmpty) continue; // skip trailing blank lines
                    if (!isEmpty && nonEmpty >= maxEntries) break;
                    if (totalChars + ln.Length + 1 > maxChars && kept.Count > 0) break;
                    kept.Add(ln);
                    totalChars += ln.Length + 1;
                    if (!isEmpty) nonEmpty++;
                }
                kept.Reverse();
                return string.Join("\n", kept.ToArray()).Trim();
            }
            catch
            {
                return "";
            }
        }

        private static byte[] ReadTailRawBytes(string path, int maxBytes, out bool hasBom)
        {
            hasBom = false;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long len = fs.Length;
                if (len == 0) return new byte[0];
                if (len >= 3)
                {
                    byte[] hdr = new byte[3];
                    fs.Read(hdr, 0, 3);
                    if (hdr[0] == 0xEF && hdr[1] == 0xBB && hdr[2] == 0xBF) hasBom = true;
                }
                long start = Math.Max(0, len - maxBytes);
                fs.Seek(start, SeekOrigin.Begin);
                int toRead = (int)(len - start);
                byte[] buf = new byte[toRead];
                int read = 0;
                while (read < toRead)
                {
                    int n = fs.Read(buf, read, toRead - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read != toRead)
                {
                    byte[] resized = new byte[read];
                    Buffer.BlockCopy(buf, 0, resized, 0, read);
                    buf = resized;
                }
                // If we started mid-file, skip any partial leading UTF-8 continuation bytes & first partial line
                if (start > 0)
                {
                    int nlIdx = Array.IndexOf(buf, (byte)'\n');
                    if (nlIdx >= 0 && nlIdx + 1 < buf.Length)
                    {
                        int rem = buf.Length - (nlIdx + 1);
                        byte[] trimmed = new byte[rem];
                        Buffer.BlockCopy(buf, nlIdx + 1, trimmed, 0, rem);
                        return trimmed;
                    }
                }
                return buf;
            }
        }

        private void EmitCompletionAsync(NoteCompletionEventArgs args)
        {
            var h = CompletionReceived;
            if (h != null)
            {
                ThreadPool.QueueUserWorkItem(delegate { h(args); });
            }
        }

        private void EmitWorkerStatusAsync(bool online)
        {
            var h = WorkerStatusChanged;
            if (h != null)
            {
                ThreadPool.QueueUserWorkItem(delegate { h(online); });
            }
        }

        public void SignalShutdown()
        {
            _disposed = true;
            lock (_gate) { Monitor.PulseAll(_gate); }
        }

        public void Dispose()
        {
            SignalShutdown();
        }
    }
}
