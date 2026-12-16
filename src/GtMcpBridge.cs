using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace GameTranslatorMcp
{
    /// <summary>
    /// Ultra-lightweight resident Stdio MCP server for the gt-translator subagent.
    /// Exposes a single tool `gt_next(reply, mode)` that talks directly over loopback TCP
    /// to GameTranslator.exe's AgentGateway (zero PowerShell / bash / run_command overhead).
    /// Compiled with built-in .NET Framework 4.x csc.exe (C# 5 syntax, zero external deps).
    /// </summary>
    public static class Program
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static JavaScriptSerializer CreateJson()
        {
            return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        }
        private static readonly object OutLock = new object();
        private static readonly object ActiveLock = new object();
        private static readonly Dictionary<string, TcpClient> ActiveCalls = new Dictionary<string, TcpClient>();

        private static StreamWriter _stdout;
        private static string _rootDir;
        private static int _defaultWaitSec = 45;

        public static int Main(string[] args)
        {
            _rootDir = Environment.GetEnvironmentVariable("GT_DIR");
            if (string.IsNullOrWhiteSpace(_rootDir))
            {
                string exeDir = AppDomain.CurrentDomain.BaseDirectory;
                _rootDir = Path.GetFullPath(Path.Combine(exeDir, ".."));
            }
            else
            {
                _rootDir = Path.GetFullPath(_rootDir);
            }

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--root" && i + 1 < args.Length)
                    _rootDir = Path.GetFullPath(args[++i]);
                else if (args[i] == "--wait" && i + 1 < args.Length)
                    int.TryParse(args[++i], out _defaultWaitSec);
            }

            string envWait = Environment.GetEnvironmentVariable("GT_MCP_WAIT");
            int parsedWait;
            if (!string.IsNullOrWhiteSpace(envWait) && int.TryParse(envWait.Trim(), out parsedWait) && parsedWait >= 0)
                _defaultWaitSec = parsedWait;

            var stdin = new StreamReader(Console.OpenStandardInput(), Utf8NoBom);
            _stdout = new StreamWriter(Console.OpenStandardOutput(), Utf8NoBom) { AutoFlush = true, NewLine = "\n" };

            string line;
            while ((line = stdin.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0) continue;

                Dictionary<string, object> msg;
                try { msg = CreateJson().Deserialize<Dictionary<string, object>>(line); }
                catch { continue; }
                if (msg == null) continue;

                string method = GetStr(msg, "method");
                bool hasId = msg.ContainsKey("id") && msg["id"] != null;
                object id = hasId ? msg["id"] : null;
                var prms = GetDict(msg, "params");

                if (method == "initialize")
                {
                    string proto = GetStr(prms, "protocolVersion");
                    if (string.IsNullOrEmpty(proto)) proto = "2024-11-05";
                    var res = new Dictionary<string, object>
                    {
                        { "protocolVersion", proto },
                        { "capabilities", new Dictionary<string, object> { { "tools", new Dictionary<string, object>() } } },
                        { "serverInfo", new Dictionary<string, object> { { "name", "game-translator" }, { "version", "1.0.0" } } }
                    };
                    if (hasId) SendResult(id, res);
                }
                else if (method == "notifications/initialized")
                {
                    // Notification: no response
                }
                else if (method == "notifications/cancelled")
                {
                    object reqId = prms != null && prms.ContainsKey("requestId") ? prms["requestId"] : null;
                    if (reqId != null) CancelActiveCall(reqId.ToString());
                }
                else if (method == "ping")
                {
                    if (hasId) SendResult(id, new Dictionary<string, object>());
                }
                else if (method == "tools/list")
                {
                    if (hasId) SendResult(id, BuildToolsList());
                }
                else if (method == "tools/call")
                {
                    if (!hasId) continue;
                    object callId = id;
                    var callParams = prms;
                    var t = new Thread(() => HandleToolCall(callId, callParams)) { IsBackground = true };
                    t.Start();
                }
                else if (hasId)
                {
                    SendError(id, -32601, "Method not found: " + method);
                }
            }
            return 0;
        }

        private static Dictionary<string, object> BuildToolsList()
        {
            var props = new Dictionary<string, object>
            {
                {
                    "reply",
                    new Dictionary<string, object>
                    {
                        { "type", "string" },
                        { "description", "Translation for the previous event: '說話者|譯文' (or '說話者|譯文|修正後日文'), choices '選項1|選項2', snip_qa '簡短譯文|解答'. Omit when starting or re-waiting." }
                    }
                },
                {
                    "mode",
                    new Dictionary<string, object>
                    {
                        { "type", "string" },
                        { "enum", new[] { "start", "next" } },
                        { "description", "Use 'start' on the very first call of a translator session to reset the counter and load glossary notes; otherwise omit or use 'next'." }
                    }
                }
            };

            var tool = new Dictionary<string, object>
            {
                { "name", "gt_next" },
                { "description", "ONLY for the gt-translator subagent (never call from main agent). Submit translation for the current game line (optional) and wait for the next dialogue/choice event from GameTranslator.exe." },
                {
                    "inputSchema",
                    new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", props }
                    }
                }
            };

            var noteProps = new Dictionary<string, object>
            {
                {
                    "id",
                    new Dictionary<string, object>
                    {
                        { "type", "integer" },
                        { "description", "Request ID from the previous [COMPLETE #<id>] prompt. Omit when starting or re-waiting." }
                    }
                },
                {
                    "completion",
                    new Dictionary<string, object>
                    {
                        { "type", "string" },
                        { "description", "Inline completion suffix to append right after PREFIX (do not repeat PREFIX). Empty string if no suggestion." }
                    }
                },
                {
                    "mode",
                    new Dictionary<string, object>
                    {
                        { "type", "string" },
                        { "enum", new[] { "start", "next" } },
                        { "description", "Use 'start' on the first call of a gt-noter session; otherwise omit or use 'next'." }
                    }
                }
            };

            var noteTool = new Dictionary<string, object>
            {
                { "name", "gt_note_next" },
                { "description", "ONLY for the gt-noter subagent (never call from main agent). Submit an inline notebook completion (optional) and wait for the next notebook completion request from GameTranslator.exe." },
                {
                    "inputSchema",
                    new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", noteProps }
                    }
                }
            };

            return new Dictionary<string, object> { { "tools", new object[] { tool, noteTool } } };
        }

        private static void HandleToolCall(object id, Dictionary<string, object> prms)
        {
            string toolName = GetStr(prms, "name");
            if (toolName != "gt_next" && toolName != "gt_note_next")
            {
                SendError(id, -32602, "Unknown tool: " + toolName);
                return;
            }

            var args = GetDict(prms, "arguments");
            bool isNote = (toolName == "gt_note_next");
            string reply = isNote ? GetStr(args, "completion") : GetStr(args, "reply");
            string mode = GetStr(args, "mode");
            if (mode != "start") mode = "next";

            int noteReqId = 0;
            if (isNote && args != null && args.ContainsKey("id") && args["id"] != null)
                int.TryParse(args["id"].ToString(), out noteReqId);

            int waitSec = _defaultWaitSec;
            if (args != null && args.ContainsKey("wait") && args["wait"] != null)
            {
                int w;
                if (int.TryParse(args["wait"].ToString(), out w) && w >= 0 && w <= 120) waitSec = w;
            }

            var sw = Stopwatch.StartNew();
            string callKey = id.ToString();
            string reason;
            int connectMs, gwMs;
            string endpoint = isNote
                ? ("/gt_note?mode=" + mode + "&id=" + noteReqId + "&wait=" + waitSec + "&style=mcp")
                : ("/gt?mode=" + mode + "&wait=" + waitSec + "&style=mcp");
            string text = CallAgentGateway(callKey, endpoint, waitSec, reply, out connectMs, out gwMs, out reason);

            if (text != null)
            {
                AppendPathLog(mode, reply, waitSec, "mcp_gateway", connectMs, gwMs, (int)sw.ElapsedMilliseconds, "");
                SendToolText(id, text, false);
                return;
            }

            // Gateway unreachable (e.g. GameTranslator.exe closed or not started yet)
            AppendPathLog(mode, reply, waitSec, "mcp_offline", connectMs, gwMs, (int)sw.ElapsedMilliseconds, reason);
            string stopFlag = Path.Combine(_rootDir, "state", "ipc", "stop.flag");
            if (File.Exists(stopFlag))
            {
                SendToolText(id, isNote ? "筆記補全已停止。請立刻結束，最後只回覆：STOPPED" : "翻譯已停止。請立刻結束，最後只回覆：STOPPED", false);
                return;
            }

            string retryCall = isNote ? "gt_note_next()" : "gt_next()";
            SendToolText(id, "無法連線至 GameTranslator.exe 的常駐服務（" + reason + "）。請確認翻譯視窗已開啟後再呼叫：" + retryCall, true);
        }

        private static string CallAgentGateway(string callKey, string endpoint, int waitSec, string reply, out int connectMs, out int gwMs, out string reason)
        {
            connectMs = -1;
            gwMs = -1;
            reason = "";

            string portFile = Path.Combine(_rootDir, "state", "ipc", "gateway_port.txt");
            if (!File.Exists(portFile))
            {
                reason = "no_port_file";
                return null;
            }

            int port = 0;
            try
            {
                string s = File.ReadAllText(portFile, Utf8NoBom).Trim();
                int.TryParse(s, out port);
            }
            catch (Exception ex)
            {
                reason = "port_read_error: " + ex.Message;
                return null;
            }
            if (port <= 0)
            {
                reason = "bad_port";
                return null;
            }

            var client = new TcpClient();
            lock (ActiveLock) { ActiveCalls[callKey] = client; }
            try
            {
                client.NoDelay = true;
                var cSw = Stopwatch.StartNew();
                var ar = client.BeginConnect("127.0.0.1", port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(500, false))
                {
                    reason = "connect_timeout_500ms port=" + port;
                    return null;
                }
                client.EndConnect(ar);
                connectMs = (int)cSw.ElapsedMilliseconds;
                client.SendTimeout = 5000;
                client.ReceiveTimeout = (waitSec + 20) * 1000;

                byte[] bodyBytes = Utf8NoBom.GetBytes(reply ?? "");
                string reqHead =
                    "POST " + endpoint + " HTTP/1.1\r\n" +
                    "Host: 127.0.0.1:" + port + "\r\n" +
                    "Content-Type: text/plain; charset=utf-8\r\n" +
                    "Content-Length: " + bodyBytes.Length + "\r\n" +
                    "Connection: close\r\n\r\n";
                byte[] headBytes = Encoding.ASCII.GetBytes(reqHead);

                var stream = client.GetStream();
                stream.Write(headBytes, 0, headBytes.Length);
                if (bodyBytes.Length > 0) stream.Write(bodyBytes, 0, bodyBytes.Length);
                stream.Flush();

                byte[] rawBytes;
                using (var ms = new MemoryStream())
                {
                    var buf = new byte[8192];
                    int n;
                    while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                        ms.Write(buf, 0, n);
                    rawBytes = ms.ToArray();
                }
                gwMs = (int)cSw.ElapsedMilliseconds;
                if (rawBytes.Length == 0)
                {
                    reason = "empty_response";
                    return null;
                }

                int splitIdx = -1;
                for (int i = 0; i <= rawBytes.Length - 4; i++)
                {
                    if (rawBytes[i] == 13 && rawBytes[i + 1] == 10 && rawBytes[i + 2] == 13 && rawBytes[i + 3] == 10)
                    {
                        splitIdx = i;
                        break;
                    }
                }
                if (splitIdx < 0)
                {
                    reason = "no_header_end bytes=" + rawBytes.Length;
                    return null;
                }

                string header = Encoding.ASCII.GetString(rawBytes, 0, splitIdx);
                int firstNl = header.IndexOf('\r');
                string statusLine = firstNl > 0 ? header.Substring(0, firstNl) : header;
                if (!statusLine.StartsWith("HTTP/1.1 200") && !statusLine.StartsWith("HTTP/1.0 200"))
                {
                    reason = "http_non200: " + statusLine;
                    return null;
                }

                int bodyOff = splitIdx + 4;
                int bodyLen = rawBytes.Length - bodyOff;
                if (bodyLen <= 0)
                {
                    reason = "empty_body";
                    return null;
                }
                return Utf8NoBom.GetString(rawBytes, bodyOff, bodyLen).TrimEnd('\r', '\n');
            }
            catch (Exception ex)
            {
                reason = "exception: " + ex.GetType().Name + ": " + ex.Message;
                return null;
            }
            finally
            {
                lock (ActiveLock) { ActiveCalls.Remove(callKey); }
                try { client.Close(); } catch { }
            }
        }

        private static void CancelActiveCall(string callKey)
        {
            TcpClient c = null;
            lock (ActiveLock)
            {
                if (ActiveCalls.TryGetValue(callKey, out c)) ActiveCalls.Remove(callKey);
            }
            if (c != null) { try { c.Close(); } catch { } }
        }

        private static void AppendPathLog(string mode, string reply, int waitSec, string pathTag, int connectMs, int gwMs, int totalMs, string reason)
        {
            try
            {
                string ipcDir = Path.Combine(_rootDir, "state", "ipc");
                Directory.CreateDirectory(ipcDir);
                string logFile = Path.Combine(ipcDir, "gt_path.log");
                string cleanReason = (reason ?? "").Replace("\r", " ").Replace("\n", " ");
                string entry = string.Format("{0} pid={1} mode={2} reply={3} wait={4} path={5} ps_ms=0 connect_ms={6} gw_ms={7} total_ms={8} reason={9}",
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                    Process.GetCurrentProcess().Id,
                    mode,
                    string.IsNullOrEmpty(reply) ? 0 : 1,
                    waitSec,
                    pathTag,
                    connectMs,
                    gwMs,
                    totalMs,
                    cleanReason);
                var lines = new List<string>();
                if (File.Exists(logFile)) lines.AddRange(File.ReadAllLines(logFile, Utf8NoBom));
                lines.Add(entry);
                if (lines.Count > 200) lines.RemoveRange(0, lines.Count - 200);
                File.WriteAllLines(logFile, lines.ToArray(), Utf8NoBom);
            }
            catch { }
        }

        private static void SendToolText(object id, string text, bool isError)
        {
            var contentItem = new Dictionary<string, object>
            {
                { "type", "text" },
                { "text", text ?? "" }
            };
            var res = new Dictionary<string, object>
            {
                { "content", new object[] { contentItem } },
                { "isError", isError }
            };
            SendResult(id, res);
        }

        private static void SendResult(object id, object result)
        {
            var resp = new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", id },
                { "result", result }
            };
            WriteJson(resp);
        }

        private static void SendError(object id, int code, string message)
        {
            var resp = new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", id },
                { "error", new Dictionary<string, object> { { "code", code }, { "message", message } } }
            };
            WriteJson(resp);
        }

        private static void WriteJson(object obj)
        {
            string s = CreateJson().Serialize(obj);
            lock (OutLock)
            {
                _stdout.WriteLine(s);
            }
        }

        private static string GetStr(Dictionary<string, object> d, string key)
        {
            if (d == null) return "";
            object v;
            return (d.TryGetValue(key, out v) && v != null) ? v.ToString() : "";
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            return (d.TryGetValue(key, out v)) ? (v as Dictionary<string, object>) : null;
        }
    }
}
