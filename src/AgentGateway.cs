using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace GameTranslator
{
    /// <summary>
    /// Resident loopback endpoint for the `gt` translator-subagent front-end (same protocol and
    /// state files as gt_agent.ps1, which stays as the fallback when this endpoint is down).
    /// POST http://127.0.0.1:&lt;port&gt;/gt?mode=start|next[&amp;wait=sec], body = reply text (UTF-8).
    /// </summary>
    public class AgentGateway : IDisposable
    {
        private const int DefaultHandoffAfter = 80;
        private const int DefaultPrewarmLead = 5;
        private const int ContextLines = 4;
        private const double ActiveStaleSec = 20.0;
        private static readonly int[] Ports = { 47615, 47616, 47617, 47618, 47619 };

        private readonly IpcStore _store;
        private readonly NoteService _noteService;
        private readonly string _ipcDir, _stopFlag, _lastPath, _sessionPath, _speakersPath, _portPath;
        private const int MaxRequestBodyBytes = 4 * 1024 * 1024;
        private readonly object _gate = new object();
        private readonly object _inboxLock = new object();
        private readonly int _handoffAfter;
        private readonly int _prewarmAt;
        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _disposed;
        private bool _hasActiveWorker;
        private int _activeCount;
        private bool _prewarmSent;
        private long _lastActiveTicks;

        public int Port { get; private set; }

        public AgentGateway(IpcStore store, NoteService noteService = null)
        {
            _store = store;
            _noteService = noteService;
            _ipcDir = Path.Combine(store.StateDir, "ipc");
            _stopFlag = Path.Combine(_ipcDir, "stop.flag");
            _lastPath = Path.Combine(_ipcDir, "agent_last.json");
            _sessionPath = Path.Combine(_ipcDir, "agent_session.json");
            _speakersPath = Path.Combine(_ipcDir, "agent_speakers.json");
            _portPath = Path.Combine(_ipcDir, "gateway_port.txt");

            int h = DefaultHandoffAfter;
            int envH;
            if (int.TryParse(Environment.GetEnvironmentVariable("GT_HANDOFF_AFTER") ?? "", out envH) && envH >= 2) h = envH;
            int lead = DefaultPrewarmLead;
            int envL;
            if (int.TryParse(Environment.GetEnvironmentVariable("GT_PREWARM_LEAD") ?? "", out envL) && envL >= 0) lead = envL;
            _handoffAfter = h;
            _prewarmAt = lead > 0 ? Math.Max(1, h - lead) : (h + 1);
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

        public void Start()
        {
            foreach (int p in Ports)
            {
                try
                {
                    var l = new TcpListener(IPAddress.Loopback, p);
                    l.Start();
                    _listener = l;
                    Port = p;
                    break;
                }
                catch (SocketException) { }
            }
            if (_listener == null)
            {
                _store.Log("AgentGateway: no free port, `gt` will use the PowerShell fallback");
                return;
            }
            JsonUtil.WriteAtomic(_portPath, Port.ToString());
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "AgentGateway" };
            _acceptThread.Start();
            _store.Log("AgentGateway listening on 127.0.0.1:" + Port);
        }

        public void Dispose()
        {
            _disposed = true;
            if (_noteService != null) _noteService.SignalShutdown();
            lock (_gate) { Monitor.PulseAll(_gate); }
            try { if (File.Exists(_portPath) && File.ReadAllText(_portPath).Trim() == Port.ToString()) File.Delete(_portPath); } catch { }
            try { if (_listener != null) _listener.Stop(); } catch { }
        }

        private void AcceptLoop()
        {
            while (!_disposed)
            {
                TcpClient client;
                try { client = _listener.AcceptTcpClient(); }
                catch { if (_disposed) return; Thread.Sleep(50); continue; }
                var t = new Thread(() => HandleClient(client)) { IsBackground = true };
                t.Start();
            }
        }

        // ---------------- HTTP plumbing ----------------

        private void HandleClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 10000;
                    var stream = client.GetStream();
                    string requestLine;
                    var headers = ReadHeaders(stream, out requestLine);
                    if (requestLine == null) return;
                    int len = 0;
                    string cl;
                    if (headers.TryGetValue("content-length", out cl))
                    {
                        if (!int.TryParse(cl, out len) || len < 0 || len > MaxRequestBodyBytes)
                        {
                            byte[] err = Encoding.ASCII.GetBytes(
                                (len > MaxRequestBodyBytes ? "HTTP/1.1 413 Payload Too Large" : "HTTP/1.1 400 Bad Request") +
                                "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                            stream.Write(err, 0, err.Length);
                            stream.Flush();
                            return;
                        }
                    }
                    byte[] body = new byte[len];
                    int read = 0;
                    while (read < len)
                    {
                        int n = stream.Read(body, read, len - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    string reply = Encoding.UTF8.GetString(body, 0, read);

                    string[] parts = requestLine.Split(' ');
                    string target = parts.Length > 1 ? parts[1] : "/";
                    var query = ParseQuery(target);
                    string mode = query.ContainsKey("mode") ? query["mode"] : "next";
                    string style = query.ContainsKey("style") ? query["style"] : "bash";
                    int waitSec = 100;
                    if (query.ContainsKey("wait")) int.TryParse(query["wait"], out waitSec);
                    if (waitSec < 0) waitSec = 0;
                    else if (waitSec > 300) waitSec = 300;

                    string output;
                    if (target.StartsWith("/gt_note"))
                    {
                        int reqId = 0;
                        if (query.ContainsKey("id")) int.TryParse(query["id"], out reqId);
                        output = _noteService != null
                            ? _noteService.HandleWorkerPoll(mode, reqId, reply, waitSec, style, delegate { return IsConnected(client); })
                            : "not found";
                    }
                    else if (target.StartsWith("/gt"))
                    {
                        output = Run(mode, reply, waitSec, style, client);
                    }
                    else
                    {
                        output = "not found";
                    }
                    if (output == null) return; // client went away while waiting
                    byte[] payload = Encoding.UTF8.GetBytes(output.EndsWith("\n") ? output : output + "\n");
                    string head = "HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n";
                    byte[] hb = Encoding.ASCII.GetBytes(head);
                    stream.Write(hb, 0, hb.Length);
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush();
                }
                catch (Exception ex)
                {
                    _store.Log("AgentGateway error: " + ex.Message);
                }
            }
        }

        private static Dictionary<string, string> ReadHeaders(NetworkStream stream, out string requestLine)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            requestLine = null;
            var buf = new List<byte>();
            int prev3 = -1, prev2 = -1, prev1 = -1;
            while (buf.Count < 65536)
            {
                int b = stream.ReadByte();
                if (b < 0) break;
                buf.Add((byte)b);
                if (prev3 == '\r' && prev2 == '\n' && prev1 == '\r' && b == '\n') break;
                prev3 = prev2; prev2 = prev1; prev1 = b;
            }
            string text = Encoding.ASCII.GetString(buf.ToArray());
            string[] lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || lines[0].Length == 0) return headers;
            requestLine = lines[0];
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c > 0) headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
            }
            return headers;
        }

        private static Dictionary<string, string> ParseQuery(string target)
        {
            var q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int i = target.IndexOf('?');
            if (i < 0) return q;
            foreach (string kv in target.Substring(i + 1).Split('&'))
            {
                int e = kv.IndexOf('=');
                if (e > 0) q[Uri.UnescapeDataString(kv.Substring(0, e))] = Uri.UnescapeDataString(kv.Substring(e + 1));
            }
            return q;
        }

        private static bool IsConnected(TcpClient client)
        {
            try
            {
                var s = client.Client;
                return !(s.Poll(0, SelectMode.SelectRead) && s.Available == 0);
            }
            catch { return false; }
        }

        // ---------------- gt protocol (mirrors gt_agent.ps1) ----------------

        private string Run(string mode, string replyText, int waitSec, string style, TcpClient client)
        {
            string normStyle = (style ?? "bash").Trim().ToLowerInvariant();
            if (normStyle != "ps" && normStyle != "mcp") normStyle = "bash";
            string retryCmd = normStyle == "mcp"
                ? "call_mcp_tool(ServerName=\"game-translator\", ToolName=\"gt_next\", Arguments={})"
                : (normStyle == "ps" ? ("Set-ExecutionPolicy -Scope Process Bypass; & '" + Path.Combine(_store.RootDir, "gt.ps1").Replace("'", "''") + "'") : "gt");
            string retryStartCmd = normStyle == "mcp"
                ? "call_mcp_tool(ServerName=\"game-translator\", ToolName=\"gt_next\", Arguments={\"mode\": \"start\"})"
                : (normStyle == "ps" ? ("Set-ExecutionPolicy -Scope Process Bypass; & '" + Path.Combine(_store.RootDir, "gt.ps1").Replace("'", "''") + "' start") : "gt start");
            var sb = new StringBuilder();
            lock (_gate)
            {
                if (mode == "start")
                {
                    // Seamless pre-warmed handoff: if an outgoing worker is in its final prewarm window and alive,
                    // park the incoming worker here without disturbing _lastPath or racing on inbox.
                    if (_hasActiveWorker && _activeCount >= _prewarmAt && _activeCount < _handoffAfter && SecondsSinceActive() < ActiveStaleSec)
                    {
                        var standbySw = System.Diagnostics.Stopwatch.StartNew();
                        _store.Log(string.Format("AgentGateway: pre-warmed standby worker parked (outgoing {0}/{1})", _activeCount, _handoffAfter));
                        while (!_disposed && _hasActiveWorker && _activeCount >= _prewarmAt && _activeCount < _handoffAfter && SecondsSinceActive() < ActiveStaleSec)
                        {
                            if (File.Exists(_stopFlag)) return "翻譯已停止。請立刻結束，最後只回覆：STOPPED";
                            if (!IsConnected(client)) return null;
                            if (standbySw.Elapsed.TotalSeconds >= waitSec)
                                return "（正在等待上一班交接，暫無須動作）請再呼叫：" + retryStartCmd;
                            Monitor.Wait(_gate, 150);
                        }
                        if (File.Exists(_stopFlag) || _disposed) return "翻譯已停止。請立刻結束，最後只回覆：STOPPED";
                        if (!IsConnected(client)) return null;
                        _store.Log(string.Format("AgentGateway: pre-warmed standby worker took over cleanly after {0} ms", standbySw.ElapsedMilliseconds));
                    }

                    JsonUtil.WriteAtomic(_sessionPath, "{\"count\":0}");
                    TryDelete(_lastPath);
                    _activeCount = 0;
                    _prewarmSent = false;
                    _hasActiveWorker = true;
                    TouchActiveWorker();
                    string notes = _store.GetGlossaryNotes();
                    if (notes.Length > 0) sb.AppendLine("本作翻譯要點：" + notes);
                }

                var speakers = LoadSpeakers();
                replyText = (replyText ?? "").Trim();
                string lastRaw = File.Exists(_lastPath) ? SafeRead(_lastPath) : null;
                OcrEvent last = lastRaw != null ? TryParse(lastRaw) : null;

                if (replyText.Length > 0)
                {
                    _hasActiveWorker = true;
                    TouchActiveWorker();
                    if (last == null)
                    {
                        sb.AppendLine("（提醒：目前沒有待回覆的句子，這次的譯文已忽略。下次收到新句子再回覆。）");
                    }
                    else
                    {
                        string err;
                        var reply = BuildReply(last, replyText, speakers, out err);
                        if (err != null)
                        {
                            sb.AppendLine("回覆格式錯誤，未送出：" + err + " 請照下面格式重新回覆同一句。");
                            sb.AppendLine();
                            sb.Append(ShowEvent(last, speakers, normStyle, _store.RootDir));
                            return sb.ToString();
                        }
                        _store.SubmitDirectReply(reply);
                        TryDelete(_lastPath);

                        int count = ReadCount() + 1;
                        JsonUtil.WriteAtomic(_sessionPath, "{\"count\":" + count + "}");
                        _activeCount = count;
                        if (count >= _handoffAfter)
                        {
                            _hasActiveWorker = false;
                            Monitor.PulseAll(_gate);
                            return "已送出 #" + reply.id + "。本輪已翻 " + count + " 句，請立刻結束，最後只回覆：HANDOFF_NEEDED";
                        }
                        if (!_prewarmSent && count >= _prewarmAt && (normStyle == "mcp" || normStyle == "ps"))
                        {
                            _prewarmSent = true;
                            sb.AppendLine(string.Format("【換班預告】本輪已翻 {0}/{1} 句：請先用 send_message 傳送「HANDOFF_PREWARM」給主 Agent（收件者見開頭 SYSTEM_MESSAGE 的 sender，只傳這一次、絕對不要結束），然後照常繼續翻譯並呼叫下一句！", count, _handoffAfter));
                        }
                    }
                }
                else if (last != null)
                {
                    _hasActiveWorker = true;
                    TouchActiveWorker();
                    // Pending event never answered (e.g. the previous call's output was lost): show it again
                    sb.AppendLine("（這句還沒回覆，請先回覆它）");
                    sb.Append(ShowEvent(last, speakers, normStyle, _store.RootDir));
                    return sb.ToString();
                }
            }

            string raw = WaitNextEvent(waitSec, client);
            if (raw == null) return IsConnected(client) ? sb + (normStyle == "mcp" ? "（暫時沒有新句子）請再呼叫：" : "（暫時沒有新句子）請再執行：") + retryCmd : null;
            if (raw == "STOPPED")
            {
                lock (_gate) { _hasActiveWorker = false; Monitor.PulseAll(_gate); }
                return sb + "翻譯已停止。請立刻結束，最後只回覆：STOPPED";
            }

            var ev = TryParse(raw);
            if (ev == null) return sb + (normStyle == "mcp" ? "（收到一筆無法解析的事件，已略過）請再呼叫：" : "（收到一筆無法解析的事件，已略過）請再執行：") + retryCmd;
            if (ev.type == "switch_model")
            {
                lock (_gate) { _hasActiveWorker = false; Monitor.PulseAll(_gate); }
                return sb + "使用者切換了模型。請立刻結束，最後只回覆：SWITCH_MODEL:" + (ev.target_tier ?? "");
            }
            lock (_gate)
            {
                _hasActiveWorker = true;
                TouchActiveWorker();
                JsonUtil.WriteAtomic(_lastPath, raw);
                sb.Append(ShowEvent(ev, LoadSpeakers(), normStyle, _store.RootDir));
            }
            return sb.ToString();
        }

        private string WaitNextEvent(int timeoutSec, TcpClient client)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int tick = 0;
            while (true)
            {
                if (File.Exists(_stopFlag) || _disposed) return "STOPPED";
                if ((++tick % 10) == 0)
                {
                    if (!IsConnected(client)) return null; // never consume an event for a dead caller
                    TouchActiveWorker(); // keep heartbeat alive while waiting during player pauses
                }
                string raw = null;
                bool disconnected = false;
                lock (_inboxLock)
                {
                    string[] files = new string[0];
                    try { files = Directory.GetFiles(_store.InboxDir, "event_*.json"); } catch { }
                    if (files.Length > 0)
                    {
                        if (!IsConnected(client))
                        {
                            disconnected = true;
                        }
                        else
                        {
                            Array.Sort(files, StringComparer.Ordinal);
                            string picked = files[0];
                            if (files.Length > 2)
                            {
                                // Player clicked fast and >2 events piled up: skip stale ones so translation stays real-time
                                picked = files[files.Length - 1];
                                for (int i = 0; i < files.Length - 1; i++) TryDelete(files[i]);
                            }
                            for (int r = 0; r < 6 && raw == null; r++)
                            {
                                try { raw = File.ReadAllText(picked, Encoding.UTF8); }
                                catch { Thread.Sleep(20); }
                            }
                            TryDelete(picked);
                        }
                    }
                }
                if (disconnected) return null;
                if (!string.IsNullOrEmpty(raw)) return raw;
                if (sw.Elapsed.TotalSeconds >= timeoutSec) return null;
                Thread.Sleep(15);
            }
        }

        private static readonly Regex SplitRx = new Regex("[|｜]");

        private static List<string> SplitFields(string text)
        {
            return SplitRx.Split(text).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        }

        private static string Unescape(string s) { return (s ?? "").Trim().Replace("\\n", "\n"); }

        private static int CountKana(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int n = 0;
            foreach (char c in s)
            {
                if ((c >= '\u3041' && c <= '\u3096') || (c >= '\u30A1' && c <= '\u30FA')) n++;
            }
            return n;
        }

        private static bool LooksLikeSentence(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            if (s.Length > 24) return true;
            return s.Length > 10 && s.IndexOfAny(new[] { '。', '！', '？', '!', '?' }) >= 0;
        }

        private static string ResolveKnownSpeaker(OcrEvent ev, Dictionary<string, string> speakers)
        {
            string spkJp = (ev.speaker ?? "").Trim();
            if (spkJp.Length == 0) return "";
            string known;
            if (ev.matched_terms != null && ev.matched_terms.TryGetValue(spkJp, out known) && !string.IsNullOrEmpty(known))
                return known;
            return (speakers != null && speakers.TryGetValue(spkJp, out known) && !string.IsNullOrEmpty(known)) ? known : "";
        }

        private TranslationReply BuildReply(OcrEvent ev, string text, Dictionary<string, string> speakers, out string err)
        {
            err = null;
            var reply = new TranslationReply { id = ev.id, speaker_zh = "", zh = "", jp_fixed = "", choices_zh = new List<string>(), answer = "", notes = "" };
            string type = ev.type ?? "";
            if (type == "choices")
            {
                int n = ev.choices != null ? ev.choices.Count : 0;
                var f = SplitFields(text);
                if (n <= 1 && f.Count >= 1) f = new List<string> { string.Join(" ", f.ToArray()) };
                if (f.Count != n) err = "選項數量不符：原文有 " + n + " 個，你給了 " + f.Count + " 個。";
                else
                {
                    var list = f.Select(Unescape).ToList();
                    for (int ci = 0; ci < list.Count; ci++)
                    {
                        if (CountKana(list[ci]) >= 4)
                        {
                            err = "第 " + (ci + 1) + " 個選項仍包含日文假名，請翻譯成繁體中文。";
                            break;
                        }
                    }
                    if (err == null) reply.choices_zh = list;
                }
            }
            else if (type == "snip_qa")
            {
                string[] parts = SplitRx.Split(text, 2).Select(s => s.Trim()).ToArray();
                if (parts.Length >= 2 && parts[0].Length > 0 && parts[1].Length > 0)
                {
                    reply.zh = Unescape(parts[0]); reply.answer = Unescape(parts[1]);
                }
                else
                {
                    string one = Unescape(string.Join("\n", parts.Where(p => p.Length > 0).ToArray()));
                    reply.zh = one; reply.answer = one;
                }
                if (reply.answer.Length == 0) err = "回覆是空的。";
            }
            else
            {
                string trimmed = (text ?? "").Trim();
                bool leadingPipe = trimmed.StartsWith("|") || trimmed.StartsWith("｜");
                var f = SplitFields(trimmed);
                string spkJp = (ev.speaker ?? "").Trim();

                if (f.Count == 0)
                {
                    err = "回覆是空的。";
                }
                else if (leadingPipe && (f.Count == 1 || f.Count == 2))
                {
                    // Explicit empty speaker slot: |譯文 or |譯文|修正後日文
                    reply.speaker_zh = ResolveKnownSpeaker(ev, speakers);
                    reply.zh = Unescape(f[0]);
                    if (f.Count == 2) reply.jp_fixed = Unescape(f[1]);
                }
                else if (f.Count == 1)
                {
                    reply.zh = Unescape(f[0]);
                    reply.speaker_zh = ResolveKnownSpeaker(ev, speakers);
                }
                else if (f.Count == 2)
                {
                    // Guard against omitted speaker when model replies 譯文|修正後日文
                    if (f[0] != "旁白" && f[0] != "無" && f[0] != "說話者譯名"
                        && CountKana(f[1]) >= 3 && CountKana(f[0]) < 3
                        && (spkJp.Length == 0 || LooksLikeSentence(f[0])))
                    {
                        reply.speaker_zh = ResolveKnownSpeaker(ev, speakers);
                        reply.zh = Unescape(f[0]);
                        reply.jp_fixed = Unescape(f[1]);
                    }
                    else
                    {
                        reply.speaker_zh = f[0];
                        reply.zh = Unescape(f[1]);
                    }
                }
                else if (f.Count == 3)
                {
                    reply.speaker_zh = f[0];
                    reply.zh = Unescape(f[1]);
                    reply.jp_fixed = Unescape(f[2]);
                }
                else
                {
                    err = "欄位太多（" + f.Count + " 個）。格式是 說話者|譯文 或 說話者|譯文|修正後日文，譯文裡不要用 |。";
                }

                if (spkJp.Length == 0 && (reply.speaker_zh == "旁白" || reply.speaker_zh == "無")) reply.speaker_zh = "";
                if (reply.speaker_zh == "說話者譯名") reply.speaker_zh = "";

                if (err == null && reply.zh.Length == 0)
                    err = "譯文是空的。";
                if (err == null && CountKana(reply.zh) >= 3)
                    err = "譯文欄位包含日文假名（疑似把日文或修正後日文填錯到譯文欄）。格式必須是 說話者|繁中譯文 或 說話者|繁中譯文|修正後日文（無說話者請填 旁白|繁中譯文）。";
                if (err == null && spkJp.Length == 0 && reply.speaker_zh.Length > 0)
                    err = "本句為旁白（無說話者），請用「旁白|譯文」或直接只回覆譯文，不要把台詞填進說話者欄。";
                if (err == null && spkJp.Length > 0 && LooksLikeSentence(reply.speaker_zh) && reply.speaker_zh.Length > Math.Max(20, spkJp.Length * 2))
                    err = "說話者欄位過長或像整句台詞，疑似欄位填錯。格式必須是 說話者|繁中譯文 或 說話者|繁中譯文|修正後日文。";

                if (err == null && spkJp.Length > 0 && reply.speaker_zh.Length > 0)
                {
                    speakers[spkJp] = reply.speaker_zh;
                    JsonUtil.WriteAtomic(_speakersPath, JsonUtil.Serialize(speakers));
                }
            }
            return reply;
        }

        private static string ShowEvent(OcrEvent ev, Dictionary<string, string> speakers, string style, string rootDir)
        {
            string type = ev.type ?? "";
            var lines = new List<string>();
            string jp = (ev.jp ?? "").Trim();
            string tpl;

            if (type == "choices")
            {
                var ch = ev.choices ?? new List<string>();
                lines.Add("#" + ev.id + " 選項（" + ch.Count + " 個，依序翻譯，用 | 分隔）");
                for (int i = 0; i < ch.Count; i++) lines.Add((i + 1) + ". " + ch[i]);
                tpl = string.Join("|", Enumerable.Range(1, Math.Max(1, ch.Count)).Select(i => "選項" + i).ToArray());
            }
            else if (type == "snip_qa")
            {
                lines.Add("#" + ev.id + " 框選提問（只回答這段原文，不要回答前文）");
                lines.Add("原文：" + jp);
                if (!string.IsNullOrEmpty(ev.question)) lines.Add("問題：" + ev.question);
                if (!string.IsNullOrEmpty(ev.image_path))
                {
                    string readTool = (style == "ps" || style == "mcp") ? "read_file" : "Read";
                    lines.Add("截圖：" + ev.image_path + (jp.Length > 0 ? "（原文可疑時再看）" : ("（原文空白：必須先用 " + readTool + " 看這張圖）")));
                }
                tpl = "簡短譯文|繁中解答（讀音、單字、文法；換行寫 \\n）";
            }
            else
            {
                string spk = (ev.speaker ?? "").Trim();
                lines.Add("#" + ev.id + " " + (type == "snip" ? "框選翻譯" : "對白"));
                string spkZh;
                if (spk.Length > 0)
                {
                    string known = null;
                    bool fromGlossary = ev.matched_terms != null && ev.matched_terms.TryGetValue(spk, out known) && !string.IsNullOrEmpty(known);
                    if (!fromGlossary) speakers.TryGetValue(spk, out known);
                    if (!string.IsNullOrEmpty(known))
                    {
                        lines.Add("說話者：" + spk + (fromGlossary ? "（術語譯名：" : "（沿用譯名：") + known + "）");
                        spkZh = known;
                    }
                    else
                    {
                        lines.Add("說話者：" + spk);
                        spkZh = "說話者譯名";
                    }
                }
                else
                {
                    lines.Add("說話者：（無，旁白）");
                    spkZh = "旁白";
                }
                lines.Add("原文：" + jp);
                tpl = spkZh + "|譯文";
            }

            if (ev.matched_terms != null && ev.matched_terms.Count > 0)
                lines.Add("術語（必須照用）：" + string.Join("、", ev.matched_terms.Select(kv => kv.Key + "=" + kv.Value).ToArray()));
            var ctx = ev.recent_context ?? new List<string>();
            if (ctx.Count > 0 && type != "snip_qa")
            {
                lines.Add("前文（只供參考，不要翻）：");
                foreach (string c in ctx.Skip(Math.Max(0, ctx.Count - ContextLines))) lines.Add("  " + c);
            }
            if (style == "mcp")
            {
                lines.Add("翻好後呼叫 call_mcp_tool(ServerName=\"game-translator\", ToolName=\"gt_next\", Arguments={\"reply\": \"" + tpl + "\"})");
            }
            else if (style == "ps")
            {
                lines.Add("翻好後執行：");
                lines.Add("Set-ExecutionPolicy -Scope Process Bypass; & '" + Path.Combine(rootDir, "gt.ps1").Replace("'", "''") + "' @'");
                lines.Add(tpl);
                lines.Add("'@");
            }
            else
            {
                lines.Add("翻好後執行：");
                lines.Add("gt <<'E'");
                lines.Add(tpl);
                lines.Add("E");
            }
            if (type == "dialogue" || type == "snip")
                lines.Add("（原文被 OCR 認錯或混入雜訊時，在最後加 |修正後日文）");
            return string.Join("\n", lines.ToArray());
        }

        // ---------------- small helpers ----------------

        private Dictionary<string, string> LoadSpeakers()
        {
            var map = new Dictionary<string, string>();
            try
            {
                if (File.Exists(_speakersPath))
                {
                    var d = JsonUtil.Deserialize<Dictionary<string, object>>(File.ReadAllText(_speakersPath, Encoding.UTF8));
                    if (d != null) foreach (var kv in d) map[kv.Key] = kv.Value != null ? kv.Value.ToString() : "";
                }
            }
            catch { }
            return map;
        }

        private int ReadCount()
        {
            try
            {
                var d = JsonUtil.Deserialize<Dictionary<string, object>>(File.ReadAllText(_sessionPath, Encoding.UTF8));
                object v;
                if (d != null && d.TryGetValue("count", out v)) return Convert.ToInt32(v);
            }
            catch { }
            return 0;
        }

        private static OcrEvent TryParse(string raw)
        {
            try { return JsonUtil.Deserialize<OcrEvent>(raw); } catch { return null; }
        }

        private static string SafeRead(string path)
        {
            try { return File.ReadAllText(path, Encoding.UTF8); } catch { return null; }
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch { }
        }
    }
}
