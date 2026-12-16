using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;

namespace GameTranslator
{
    public class BackendOption
    {
        public string id { get; set; }
        public string label { get; set; }
        public string mode { get; set; } // "subagent" or "openai_http"
        public string tier { get; set; } // "flash_lite", "flash", "pro"
        public string base_url { get; set; }
        public string model { get; set; }
        public string api_key_env { get; set; }
        public string api_key { get; set; }
    }

    public class BackendsConfig
    {
        public string default_backend { get; set; }
        public List<BackendOption> backends { get; set; }

        public BackendsConfig()
        {
            default_backend = "subagent_lite";
            backends = new List<BackendOption>();
        }
    }

    /// <summary>
    /// Zero-dependency OpenAI-compatible HTTP client for local Strata / Ollama / custom LLM APIs.
    /// </summary>
    public class DirectLlmClient
    {
        private readonly object _modelsLock = new object();
        private readonly Dictionary<string, string> _resolvedModels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static DirectLlmClient()
        {
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072; } catch { }
        }

        public TranslationReply Translate(BackendOption backend, OcrEvent ev, string glossaryNotes)
        {
            if (backend == null || string.IsNullOrEmpty(backend.base_url))
                throw new InvalidOperationException("Backend base_url is not configured.");

            string apiKey = !string.IsNullOrEmpty(backend.api_key)
                ? backend.api_key
                : (!string.IsNullOrEmpty(backend.api_key_env) ? Environment.GetEnvironmentVariable(backend.api_key_env) : "");

            string baseUrl = backend.base_url.TrimEnd('/');
            string model = ResolveModel(baseUrl, backend.model, apiKey);

            string sysPrompt = BuildSystemPrompt(ev.type, glossaryNotes);
            string userPrompt = BuildUserPrompt(ev);

            var payload = new Dictionary<string, object>();
            payload["model"] = model;
            payload["temperature"] = 0.2;
            payload["max_tokens"] = ev.type == "snip_qa" ? 700 : 320;
            payload["messages"] = new object[]
            {
                new Dictionary<string, object> { { "role", "system" }, { "content", sysPrompt } },
                new Dictionary<string, object> { { "role", "user" }, { "content", userPrompt } }
            };

            string respText = HttpPostJson(baseUrl + "/chat/completions", JsonUtil.Serialize(payload), apiKey, 25000);
            string content = ExtractAssistantContent(respText);
            return ParseReply(ev, content);
        }

        public string CompleteNote(BackendOption backend, string fileSnapshot, string gameRef, string prefix, string suffix)
        {
            if (backend == null || string.IsNullOrEmpty(backend.base_url)) return "";
            string apiKey = !string.IsNullOrEmpty(backend.api_key)
                ? backend.api_key
                : (!string.IsNullOrEmpty(backend.api_key_env) ? Environment.GetEnvironmentVariable(backend.api_key_env) : "");

            string baseUrl = backend.base_url.TrimEnd('/');
            string model = ResolveModel(baseUrl, backend.model, apiKey);

            string sysPrompt =
                "你是行內筆記自動補全引擎。嚴格模仿筆記本既有範例的結構、分隔符與風格（繁體中文台灣用語）。\n" +
                "只輸出接在 PREFIX 後面的補全文字，絕不重複 PREFIX，不加引號、解釋或 Markdown 標記。若無法判斷或已完整請輸出空字串。";

            var ub = new StringBuilder();
            if (!string.IsNullOrEmpty(fileSnapshot))
            {
                ub.AppendLine("[NOTE_CTX]");
                ub.AppendLine(fileSnapshot);
                ub.AppendLine();
            }
            if (!string.IsNullOrEmpty(gameRef))
            {
                ub.AppendLine("[GAME_REF]（僅供詞義參考，勿模仿此格式）");
                ub.AppendLine(gameRef);
                ub.AppendLine();
            }
            ub.AppendLine("<<<PREFIX>>>");
            ub.AppendLine(prefix ?? "");
            if (!string.IsNullOrEmpty(suffix))
            {
                ub.AppendLine("<<<SUFFIX>>>");
                ub.AppendLine(suffix);
            }
            ub.Append("<<<END>>>");

            var payload = new Dictionary<string, object>();
            payload["model"] = model;
            payload["temperature"] = 0.2;
            payload["max_tokens"] = 120;
            payload["messages"] = new object[]
            {
                new Dictionary<string, object> { { "role", "system" }, { "content", sysPrompt } },
                new Dictionary<string, object> { { "role", "user" }, { "content", ub.ToString() } }
            };

            string respText = HttpPostJson(baseUrl + "/chat/completions", JsonUtil.Serialize(payload), apiKey, 12000);
            string content = ExtractAssistantContent(respText);
            if (string.IsNullOrEmpty(content)) return "";
            string clean = content.Replace("\r\n", "\n").TrimEnd('\r', '\n');
            if (!string.IsNullOrEmpty(prefix) && clean.StartsWith(prefix, StringComparison.Ordinal))
                clean = clean.Substring(prefix.Length);
            return clean;
        }

        private string ResolveModel(string baseUrl, string configured, string apiKey)
        {
            if (!string.IsNullOrWhiteSpace(configured) && !string.Equals(configured, "auto", StringComparison.OrdinalIgnoreCase))
                return configured;
            string cached;
            lock (_modelsLock)
            {
                if (_resolvedModels.TryGetValue(baseUrl, out cached) && !string.IsNullOrEmpty(cached))
                    return cached;
            }

            string raw = HttpGet(baseUrl + "/models", apiKey, 3500);
            var root = JsonUtil.Deserialize<Dictionary<string, object>>(raw);
            if (root != null && root.ContainsKey("data"))
            {
                var arr = root["data"] as System.Collections.ArrayList;
                if (arr != null && arr.Count > 0)
                {
                    var first = arr[0] as Dictionary<string, object>;
                    if (first != null && first.ContainsKey("id") && first["id"] != null)
                    {
                        string id = first["id"].ToString();
                        lock (_modelsLock) { _resolvedModels[baseUrl] = id; }
                        return id;
                    }
                }
            }
            throw new InvalidOperationException("無法從 " + baseUrl + "/models 取得可用模型，請確認本地模型已啟動。");
        }

        private static string BuildSystemPrompt(string type, string glossaryNotes)
        {
            var sb = new StringBuilder();
            sb.AppendLine("你是專業的日本遊戲劇情翻譯與日語教學助手，輸出自然流暢的繁體中文（台灣用語）。");
            if (!string.IsNullOrWhiteSpace(glossaryNotes))
                sb.AppendLine("遊戲設定：" + glossaryNotes);
            sb.AppendLine("嚴格遵守輸入中提供的 matched_terms 專有名詞對照表，不可自行改譯。");
            sb.AppendLine("輸入文字來自遊戲畫面 OCR，若明顯漏字或單字辨識錯誤請依上下文合理修補。");

            if (type == "choices")
                sb.AppendLine("請只輸出 JSON：{\"choices_zh\":[\"選項1譯文\",\"選項2譯文\"]}，順序與數量必須與輸入完全一致。");
            else if (type == "snip_qa")
                sb.AppendLine("請只輸出 JSON：{\"zh\":\"自然繁中譯文\",\"answer\":\"針對使用者問題的精準解析（包含讀音、單字拆解、文法或劇情語氣）\"}。");
            else
                sb.AppendLine("請只輸出 JSON：{\"speaker_zh\":\"說話者譯名(旁白留空)\",\"zh\":\"自然繁中譯文\",\"jp_fixed\":\"修正後日文(無需修正留空)\"}。");

            return sb.ToString();
        }

        private static string BuildUserPrompt(OcrEvent ev)
        {
            var obj = new Dictionary<string, object>();
            obj["type"] = ev.type;
            if (!string.IsNullOrEmpty(ev.speaker)) obj["speaker"] = ev.speaker;
            if (!string.IsNullOrEmpty(ev.jp)) obj["jp"] = ev.jp;
            if (ev.choices != null && ev.choices.Count > 0) obj["choices"] = ev.choices;
            if (!string.IsNullOrEmpty(ev.question)) obj["question"] = ev.question;
            if (ev.matched_terms != null && ev.matched_terms.Count > 0) obj["matched_terms"] = ev.matched_terms;
            if (ev.recent_context != null && ev.recent_context.Count > 0)
            {
                var ctx = new List<string>();
                int start = Math.Max(0, ev.recent_context.Count - 6);
                for (int i = start; i < ev.recent_context.Count; i++)
                {
                    if (!string.IsNullOrEmpty(ev.recent_context[i]))
                        ctx.Add(ev.recent_context[i]);
                }
                if (ctx.Count > 0) obj["recent_context"] = ctx;
            }
            return JsonUtil.Serialize(obj);
        }

        private static string ExtractAssistantContent(string respText)
        {
            var root = JsonUtil.Deserialize<Dictionary<string, object>>(respText);
            if (root != null && root.ContainsKey("choices"))
            {
                var choices = root["choices"] as System.Collections.ArrayList;
                if (choices != null && choices.Count > 0)
                {
                    var c0 = choices[0] as Dictionary<string, object>;
                    if (c0 != null && c0.ContainsKey("message"))
                    {
                        var msg = c0["message"] as Dictionary<string, object>;
                        if (msg != null && msg.ContainsKey("content") && msg["content"] != null)
                            return msg["content"].ToString().Trim();
                    }
                }
            }
            return respText;
        }

        private static TranslationReply ParseReply(OcrEvent ev, string content)
        {
            var reply = new TranslationReply { id = ev.id };
            string json = ExtractJsonObject(content);
            if (!string.IsNullOrEmpty(json))
            {
                try
                {
                    var parsed = JsonUtil.Deserialize<TranslationReply>(json);
                    if (parsed != null)
                    {
                        parsed.id = ev.id;
                        return parsed;
                    }
                }
                catch { }
            }
            // Fallback if model returned plain text instead of JSON
            if (ev.type == "snip_qa") reply.answer = content;
            else reply.zh = content;
            return reply;
        }

        private static string ExtractJsonObject(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            int a = s.IndexOf('{');
            int b = s.LastIndexOf('}');
            if (a >= 0 && b > a) return s.Substring(a, b - a + 1);
            return null;
        }

        private static string HttpGet(string url, string apiKey, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = timeoutMs;
            if (!string.IsNullOrEmpty(apiKey))
                req.Headers["Authorization"] = "Bearer " + apiKey;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }

        private static string HttpPostJson(string url, string body, string apiKey, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.Timeout = timeoutMs;
            if (!string.IsNullOrEmpty(apiKey))
                req.Headers["Authorization"] = "Bearer " + apiKey;
            byte[] data = Encoding.UTF8.GetBytes(body);
            req.ContentLength = data.Length;
            using (var st = req.GetRequestStream())
                st.Write(data, 0, data.Length);
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }
    }
}
