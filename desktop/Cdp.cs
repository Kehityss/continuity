using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// Optional Chrome DevTools Protocol transport for Electron/Chromium AI
// apps whose UIA tree is shallow. Enabled per site by env
// AICONT_<SITE>_CDP (e.g. http://127.0.0.1:9229) or by "cdp_ports" in
// extraction_rules.json. Any failure falls back to the UIA path —
// CDP is an accelerator, never a requirement.
internal sealed class Cdp {
    public readonly string Site;
    public readonly string BaseUrl;
    public string Transport { get { return "CDP"; } }

    Cdp(string site, string url) { Site = site; BaseUrl = url.TrimEnd('/'); }

    // Env var name: AICONT_CHATGPT_CDP, AICONT_DEVIN_CDP,
    // AICONT_ANTIGRAVITY_CDP, AICONT_DEEPSEEK_CDP, AICONT_GEMINI_CDP.
    static string EnvName(string site) {
        return "AICONT_" + (site ?? "").ToUpperInvariant() + "_CDP";
    }

    // Resolve + probe. Returns null when CDP is not configured or the
    // endpoint does not answer /json/version — caller falls back to UIA.
    public static Cdp For(string site, ExtractionRules rules) {
        string url = Environment.GetEnvironmentVariable(EnvName(site));
        if (String.IsNullOrWhiteSpace(url) && rules != null) {
            int port;
            if (rules.CdpPorts != null &&
                rules.CdpPorts.TryGetValue(site ?? "", out port) && port > 0)
                url = "http://127.0.0.1:" + port;
        }
        if (String.IsNullOrWhiteSpace(url)) return null;
        try {
            GetJson(url + "/json/version", 900);
            return new Cdp(site, url);
        } catch { return null; }
    }

    static string GetJson(string url, int timeoutMs) {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = "GET";
        req.Timeout = timeoutMs;
        req.ReadWriteTimeout = timeoutMs;
        req.Proxy = null;
        using (var res = (HttpWebResponse)req.GetResponse())
        using (var sr = new StreamReader(res.GetResponseStream()))
            return sr.ReadToEnd();
    }

    // Pick the page target whose URL belongs to this site. Returns the
    // target's webSocketDebuggerUrl, or null. Pure — unit-testable.
    internal static string MatchPageTarget(string jsonList, string site) {
        object parsed;
        try {
            parsed = new JavaScriptSerializer().DeserializeObject(jsonList);
        } catch { return null; }
        IEnumerable list = parsed as IEnumerable;
        if (list == null || parsed is string || parsed is Dictionary<string, object>) {
            var dict = parsed as Dictionary<string, object>;
            if (dict != null && dict.ContainsKey("targetInfos"))
                list = dict["targetInfos"] as IEnumerable;
        }
        if (list == null) return null;
        foreach (var item in list) {
            var t = item as Dictionary<string, object>;
            if (t == null) continue;
            string type = Str(t, "type");
            if (type != "page" && type != "") continue;
            string pageUrl = Str(t, "url");
            if (SiteOf(pageUrl) == site)
                return Str(t, "webSocketDebuggerUrl");
        }
        return null;
    }

    static string Str(Dictionary<string, object> d, string key) {
        object v;
        return d != null && d.TryGetValue(key, out v) && v != null
            ? v.ToString() : "";
    }

    // Same host mapping the UIA path uses for Chrome tabs.
    internal static string SiteOf(string url) {
        if (String.IsNullOrWhiteSpace(url)) return null;
        Uri u;
        if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return null;
        if (u.Host == "chat.deepseek.com") return "DeepSeek";
        if (u.Host == "gemini.google.com") return "Gemini";
        if (u.Host == "chatgpt.com" || u.Host == "chat.openai.com") return "ChatGPT";
        if (u.Host == "claude.ai") return "Claude Web";
        if (u.Host.EndsWith("devin.ai", StringComparison.OrdinalIgnoreCase)) return "Devin";
        if (u.Host.IndexOf("antigravity", StringComparison.OrdinalIgnoreCase) >= 0)
            return "Antigravity";
        return null;
    }

    // Per-site composer selector (first match wins) and last-reply
    // selector. Mirrors extension/selectors.json priorities.
    static string ComposerJs(string site) {
        switch (site) {
            case "ChatGPT":
                return "#prompt-textarea, form div.ProseMirror[contenteditable='true'], form [contenteditable='true'][role='textbox']";
            case "Claude":
            case "Claude Web":
                return "fieldset div.ProseMirror[contenteditable='true'], div[contenteditable='true'].ProseMirror, [data-testid='chat-input'][contenteditable='true']";
            case "Gemini":
                return ".ql-editor, rich-textarea [contenteditable='true'], [contenteditable='true'][role='textbox']";
            case "DeepSeek":
                return "#chat-input, textarea";
            case "Devin":
                return "[data-slate-editor='true'][contenteditable='true'], [data-slot='composer'] textarea, [data-slot='composer'] [contenteditable='true'], form .ProseMirror[contenteditable='true'], textarea[placeholder*='message' i]";
            case "Antigravity":
                return "[contenteditable='true'], textarea";
        }
        return "[contenteditable='true'], textarea";
    }

    static string ReplyJs(string site) {
        string sels;
        switch (site) {
            case "ChatGPT":
                sels = "[data-message-author-role='assistant'], [data-turn-key]";
                break;
            case "Claude":
            case "Claude Web":
                sels = ".font-claude-response, .font-claude-message, [data-is-streaming='false'] .font-claude-message";
                break;
            case "Gemini":
                sels = "model-response, message-content, [data-test-id*='model-response'], .model-response-text";
                break;
            case "DeepSeek":
                sels = ".ds-message .ds-assistant-message-main-content, .ds-message .ds-markdown, .ds-markdown";
                break;
            case "Devin":
                sels = "[data-message-author='devin'] .prose-main, [data-message-author='devin'], [data-slot='message']";
                break;
            default:
                sels = "model-response, message-content, [data-slot='message'], .ds-markdown, [data-message-author-role='assistant'], article";
                break;
        }
        // Clone the last match and strip chrome/reasoning/logs before reading.
        return "(function(){var els=document.querySelectorAll(" + Json(sels) +
            ");if(!els.length)return '';var c=els[els.length-1].cloneNode(true);" +
            "var rm=c.querySelectorAll('button,[role=button],[role=toolbar],[role=log],[role=status],aside,nav,pre,.sr-only,model-thoughts,.ds-think-content,.ds-markdown-thinking,.tool-output,.execution-log,.thinking,.reasoning');" +
            "for(var i=0;i<rm.length;i++)rm[i].remove();" +
            "return (c.innerText||c.textContent||'').slice(-200000);})()";
    }

    static string Json(string s) {
        return "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
    }

    // Read the composer's current content (for draft guard + verify).
    static string ReadComposerJs(string site) {
        return "(function(){var el=document.querySelector(" + Json(ComposerJs(site)) +
            ");if(!el)return null;return el.value!==undefined?el.value:(el.innerText||el.textContent||'');})()";
    }

    static string FocusComposerJs(string site) {
        return "(function(){var el=document.querySelector(" + Json(ComposerJs(site)) +
            ");if(!el)return 'no-composer';try{el.focus();if(el.click)el.click();" +
            "return 'ok';}catch(e){return 'focus-fail';}})()";
    }

    // ---- WebSocket JSON-RPC session ----
    sealed class Session : IDisposable {
        readonly ClientWebSocket ws = new ClientWebSocket();
        int nextId;
        public async Task Connect(string wsUrl) {
            var uri = new Uri(wsUrl);
            await ws.ConnectAsync(uri, CancellationToken.None);
        }
        public async Task<object> Call(string method, object parameters) {
            int id = ++nextId;
            var msg = new Dictionary<string, object> {
                { "id", id }, { "method", method },
            };
            if (parameters != null) msg["params"] = parameters;
            var json = new JavaScriptSerializer().Serialize(msg);
            var bytes = Encoding.UTF8.GetBytes(json);
            await ws.SendAsync(new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text, true, CancellationToken.None);
            // CDP also emits events/notifications without an id — keep
            // reading until the response for our id arrives.
            while (true) {
                var buf = new byte[64 * 1024];
                var ms = new MemoryStream();
                while (true) {
                    var res = await ws.ReceiveAsync(new ArraySegment<byte>(buf),
                        CancellationToken.None);
                    if (res.MessageType == WebSocketMessageType.Close) return null;
                    ms.Write(buf, 0, res.Count);
                    if (res.EndOfMessage) break;
                }
                object parsed;
                try {
                    parsed = new JavaScriptSerializer().DeserializeObject(
                        Encoding.UTF8.GetString(ms.ToArray()));
                } catch { continue; }
                var d = parsed as Dictionary<string, object>;
                if (d == null || !d.ContainsKey("id") ||
                    Convert.ToInt32(d["id"]) != id) continue;
                if (d.ContainsKey("error")) return null;
                return d.ContainsKey("result") ? d["result"] : null;
            }
        }
        public void Dispose() { try { ws.Dispose(); } catch { } }
    }

    static object EvalResult(object result) {
        var d = result as Dictionary<string, object>;
        if (d == null) return null;
        object r;
        if (!d.TryGetValue("result", out r) || r == null) return null;
        var rd = r as Dictionary<string, object>;
        if (rd == null) return null;
        object v;
        return rd.TryGetValue("value", out v) ? v : null;
    }

    async Task<string> Evaluate(Session s, string expression) {
        var result = await s.Call("Runtime.evaluate", new Dictionary<string, object> {
            { "expression", expression },
            { "returnByValue", true },
        });
        var v = EvalResult(result);
        return v == null ? null : v.ToString();
    }

    // Find this site's page target and open a session to it.
    async Task<Session> OpenPage() {
        string list = GetJson(BaseUrl + "/json/list", 1200);
        string wsUrl = MatchPageTarget(list, Site);
        if (String.IsNullOrEmpty(wsUrl)) return null;
        var s = new Session();
        try { await s.Connect(wsUrl); return s; }
        catch { s.Dispose(); return null; }
    }

    static string Normalize(string t) {
        return Theme.NormalizeNewlines(t ?? "");
    }

    // Last assistant reply text via Runtime.evaluate. Read-only.
    public async Task<string> LastReply() {
        using (var s = await OpenPage()) {
            if (s == null) return null;
            var text = await Evaluate(s, ReplyJs(Site));
            return String.IsNullOrWhiteSpace(text) ? null : text;
        }
    }

    // Paste + submit over CDP: focus composer, Input.insertText,
    // verify readback, one Enter via Input.dispatchKeyEvent.
    // Returns a status line; throws on hard failure (caller falls back).
    public async Task<string> Deliver(string text, Action<string> status) {
        text = Normalize(text);
        using (var s = await OpenPage()) {
            if (s == null) throw new Exception("No CDP page target for " + Site);
            var focus = await Evaluate(s, FocusComposerJs(Site));
            if (focus != "ok") throw new Exception("Composer not found over CDP");
            // Refuse to clobber an existing draft.
            var existing = await Evaluate(s, ReadComposerJs(Site));
            if (!String.IsNullOrEmpty(existing) &&
                !String.IsNullOrWhiteSpace(existing))
                return Transfer.UnsentDraft + " [CDP]";
            // Once input starts, a lost acknowledgement is ambiguous.
            // Never fall through to a second transport after that point.
            try {
                await s.Call("Input.insertText",
                    new Dictionary<string, object> { { "text", text } });
                if (status != null) status("Checking the complete message…");
                // Verify readback — length first, then content.
                string want = Normalize(text);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                bool matched = false;
                for (int i = 0; i < 30 && clock.ElapsedMilliseconds < 12000; i++) {
                    await Task.Delay(i == 0 ? 120 : matched ? 200 : 350);
                    var cur = await Evaluate(s, ReadComposerJs(Site));
                    if (cur == null) throw new Exception("Composer unreadable over CDP");
                    var normCur = Normalize(cur);
                    if (normCur == want) {
                        if (matched) {
                            // Second consecutive match — press Enter once.
                            await Enter(s);
                            return "Submitted in " + Site + " (CDP).";
                        }
                        matched = true;
                    } else {
                        matched = false;
                        // Fast-fail obvious truncation: editor holds less
                        // than the pasted payload after settling.
                        if (i > 8 && normCur.Length > 0 &&
                            normCur.Length < want.Length * 0.9)
                            throw new Exception("paste_incomplete");
                    }
                }
                throw new Exception(Transfer.Incomplete);
            } catch (Exception) {
                return "Check "+Site+". Transfer unconfirmed. No retry. [CDP]";
            }
        }
    }

    static async Task Enter(Session s) {
        var down = new Dictionary<string, object> {
            { "type", "rawKeyDown" }, { "key", "Enter" }, { "code", "Enter" },
            { "windowsVirtualKeyCode", 13 }, { "nativeVirtualKeyCode", 13 },
        };
        var up = new Dictionary<string, object> {
            { "type", "keyUp" }, { "key", "Enter" }, { "code", "Enter" },
            { "windowsVirtualKeyCode", 13 }, { "nativeVirtualKeyCode", 13 },
        };
        await s.Call("Input.dispatchKeyEvent", down);
        await s.Call("Input.dispatchKeyEvent", up);
    }
}
