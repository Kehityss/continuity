using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

// Smart "last AI reply" extraction. Pure logic — no UIA, no clipboard,
// no keystrokes — so it is fully unit-testable with fake candidates.
// The UIA side lives in ChatBridge.cs; this file only decides WHAT text
// is the final answer and WHETHER we are confident enough to send it.

internal sealed class ReplyCandidate {
    public string Name = "";
    public string ClassName = "";
    public string Kind = "";
    public string Text = "";
    public string Describe() {
        var id = (Name ?? "") + (ClassName == null || ClassName == "" ? "" : " ." + ClassName);
        return Kind == null || Kind == "" ? id : id + " <" + Kind + ">";
    }
}

internal sealed class ExtractionResult {
    public bool Ok;
    public string Text = "";
    public string Picked = "";
    public string Error = "";
    public readonly List<string> Filtered = new List<string>();
    public readonly List<string> Notes = new List<string>();
}

internal sealed class AppRules {
    public List<string> FinalAnswerPatterns;
    public List<string> IgnorePatterns;
    public List<string> IgnoreRoles;
    public List<string> IgnoreNames;
    public List<string> IntermediateMarkers;
    public int? MinChars;
}

internal sealed class ExtractionRules {
    public int MinChars = 20;
    public int PollMs = 500;
    public int TimeoutMs = 30000;
    public int StablePolls = 2;
    public bool OcrEnabled = true;
    public double OcrScale = 1.5;
    public int TesseractPsm = 6;
    public int TesseractTimeoutMs = 4000;
    public int OcrMaxScrollSteps = 4;
    public List<string> IntermediateMarkers = new List<string>();
    public List<string> IgnorePatterns = new List<string>();
    public List<string> IgnoreRoles = new List<string>();
    public List<string> IgnoreNames = new List<string>();
    public List<string> FinalAnswerPatterns = new List<string>();
    public Dictionary<string, int> CdpPorts;
    public readonly Dictionary<string, AppRules> Apps =
        new Dictionary<string, AppRules>(StringComparer.OrdinalIgnoreCase);

    public AppRules For(string site) {
        AppRules a;
        return Apps.TryGetValue(site ?? "", out a) ? a : null;
    }

    // ---- built-in defaults (used when no config file exists) ----
    static ExtractionRules Builtin() {
        var r = new ExtractionRules();
        r.IntermediateMarkers = new List<string> {
            "Let me think", "I need to think", "Thinking...", "Analyzing",
            "Calling tool", "tool call", "Running command", "Chain-of-thought",
            "Reasoning:", "Step-by-step thinking"
        };
        r.IgnorePatterns = new List<string> {
            @"think", @"reason", @"chain.of.thought", @"tool", @"execut",
            @"trace", @"spinner", @"copied", @"timestamp", @"you said",
            @"assistant said", @"sidebar", @"tip", @"draft", @"regenerate",
            @"share", @"thumb", @"citation", @"source"
        };
        // UIA/AX role names that are chrome, never message content.
        r.IgnoreRoles = new List<string> {
            @"button", @"toolbar", @"menu", @"menubar", @"menuitem", @"tab",
            @"tabitem", @"hyperlink", @"image", @"scrollbar", @"statusbar",
            @"titlebar", @"thumb", @"splitbutton", @"combobox", @"list",
            @"listitem", @"tree", @"treeitem", @"progressbar", @"animation",
            @"pager", @"header", @"footer", @"tooltip", @"appbar"
        };
        // Short UI labels that mark chrome. Only applied to candidate
        // names <= 60 chars so a real reply that happens to start with
        // "Copy this file..." is not filtered.
        r.IgnoreNames = new List<string> {
            "copy", "stop generating", "stop", "regenerate", "share",
            "good response", "read aloud", "edit", "timestamp",
            "new chat", "search", "settings", "upgrade", "you said",
            "assistant said"
        };
        r.FinalAnswerPatterns = new List<string>(); // none by default
        // CDP debug ports per app — only used when the matching env var
        // is unset; probing still required before any CDP use.
        r.CdpPorts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) {
            { "ChatGPT", 9229 }, { "Devin", 9222 }, { "Antigravity", 9224 }, { "Claude", 9226 }
        };
        r.Apps["DeepSeek"] = new AppRules {
            FinalAnswerPatterns = new List<string> { @"ds-message" },
            IgnorePatterns = null, IntermediateMarkers = null, MinChars = null
        };
        return r;
    }

    public static readonly ExtractionRules Default = Builtin();

    // Load extraction_rules.json and merge it over the built-in defaults.
    // Missing file / missing app entry / malformed JSON all fall back to
    // defaults — extraction must never break because config is absent.
    public static ExtractionRules Load(string path) {
        var r = Builtin();
        Dictionary<string, object> root;
        try {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return r;
            var json = File.ReadAllText(path);
            root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        } catch { return r; }
        if (root == null) return r;

        var top = AsDict(root, "defaults");
        ApplyScalars(r, top);
        // "completion" sub-object carries the same timing knobs.
        ApplyScalars(r, AsDict(root, "completion"));
        var ocr = AsDict(root, "ocr");
        if (ocr != null) {
            var oe = BoolOf(ocr, "enabled"); if (oe.HasValue) r.OcrEnabled = oe.Value;
            var os = DoubleOf(ocr, "scale"); if (os.HasValue && os.Value >= 0.5 && os.Value <= 4.0) r.OcrScale = os.Value;
            var psm = IntOf(ocr, "tesseract_psm"); if (psm.HasValue && psm.Value >= 0 && psm.Value <= 13) r.TesseractPsm = psm.Value;
            var tt = IntOf(ocr, "tesseract_timeout_ms"); if (tt.HasValue && tt.Value >= 500 && tt.Value <= 30000) r.TesseractTimeoutMs = tt.Value;
            var ms = IntOf(ocr, "max_scroll_steps"); if (ms.HasValue && ms.Value >= 1 && ms.Value <= 8) r.OcrMaxScrollSteps = ms.Value;
        }
        r.CdpPorts = MergePorts(r.CdpPorts, AsDict(root, "cdp_ports"));
        r.IntermediateMarkers = MergeList(r.IntermediateMarkers, ListOf(top, "intermediate_markers"));
        r.IgnorePatterns = MergeList(r.IgnorePatterns, ListOf(top, "ignore_patterns"));
        r.IgnoreRoles = MergeList(r.IgnoreRoles, ListOf(top, "ignore_roles"));
        r.IgnoreNames = MergeList(r.IgnoreNames, ListOf(top, "ignore_names"));
        r.FinalAnswerPatterns = MergeList(r.FinalAnswerPatterns, ListOf(top, "final_answer_patterns"));

        var apps = AsDict(root, "apps");
        if (apps != null) {
            foreach (var kv in apps) {
                var app = new AppRules();
                var ad = AsDict(apps, kv.Key);
                app.FinalAnswerPatterns = ListOf(ad, "final_answer_patterns");
                app.IgnorePatterns = ListOf(ad, "ignore_patterns");
                app.IgnoreRoles = ListOf(ad, "ignore_roles");
                app.IgnoreNames = ListOf(ad, "ignore_names");
                app.IntermediateMarkers = ListOf(ad, "intermediate_markers");
                var mc = IntOf(ad, "min_chars");
                app.MinChars = mc;
                r.Apps[kv.Key] = app;
            }
        }
        return r;
    }

    static void ApplyScalars(ExtractionRules r, Dictionary<string, object> d) {
        if (d == null) return;
        var mc = IntOf(d, "min_chars"); if (mc.HasValue) r.MinChars = mc.Value;
        var pm = IntOf(d, "poll_ms"); if (pm.HasValue) r.PollMs = pm.Value;
        var tm = IntOf(d, "timeout_ms"); if (tm.HasValue) r.TimeoutMs = tm.Value;
        var sp = IntOf(d, "stable_polls"); if (sp.HasValue) r.StablePolls = sp.Value;
    }

    static Dictionary<string, object> AsDict(Dictionary<string, object> d, string key) {
        object v;
        if (d == null || !d.TryGetValue(key, out v)) return null;
        return v as Dictionary<string, object>;
    }

    static List<string> ListOf(Dictionary<string, object> d, string key) {
        if (d == null) return null;
        object v;
        if (!d.TryGetValue(key, out v)) return null;
        var list = v as IEnumerable;
        if (list == null || v is string) return null;
        var outList = new List<string>();
        foreach (var item in list) if (item != null) outList.Add(item.ToString());
        return outList;
    }

    static int? IntOf(Dictionary<string, object> d, string key) {
        if (d == null) return null;
        object v;
        if (!d.TryGetValue(key, out v) || v == null) return null;
        try { return Convert.ToInt32(v); } catch { return null; }
    }

    static double? DoubleOf(Dictionary<string, object> d, string key) {
        if (d == null) return null;
        object v;
        if (!d.TryGetValue(key, out v) || v == null) return null;
        try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return null; }
    }

    static bool? BoolOf(Dictionary<string, object> d, string key) {
        if (d == null) return null;
        object v;
        if (!d.TryGetValue(key, out v) || v == null) return null;
        try { return Convert.ToBoolean(v); } catch { return null; }
    }

    static Dictionary<string, int> MergePorts(Dictionary<string, int> existing,
                                              Dictionary<string, object> extra) {
        var map = existing ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (extra != null) {
            foreach (var kv in extra) {
                try {
                    int port = Convert.ToInt32(kv.Value);
                    if (port > 0 && port < 65536) map[kv.Key] = port;
                } catch { /* skip bad port */ }
            }
        }
        return map;
    }

    static List<string> MergeList(List<string> existing, List<string> extra) {
        if (extra == null) return existing;
        var seen = new HashSet<string>(existing ?? new List<string>(),
            StringComparer.OrdinalIgnoreCase);
        foreach (var e in extra) if (seen.Add(e)) existing.Add(e);
        return existing;
    }
}

// Completion detection: caller polls Observe() every PollMs with the
// current stop-button visibility and a content "signal" (reply text for
// DeepSeek, a ready-marker for copy-button sites). Done when the signal
// is non-empty and unchanged for StablePolls consecutive observations;
// a visible stop indicator resets stability. TimeoutMs with no stable
// signal -> Timeout.
internal enum CompletionState { Waiting, Done, Timeout }

internal sealed class CompletionTracker {
    readonly int timeoutMs, stableNeeded;
    long startedAt = -1;
    string lastSignal;
    int stable;
    bool stopSeen;

    public CompletionTracker(int timeoutMs, int stableNeeded) {
        this.timeoutMs = timeoutMs;
        this.stableNeeded = stableNeeded;
    }

    public CompletionState Observe(bool stopVisible, string signal, long nowMs) {
        if (startedAt < 0) startedAt = nowMs;
        if (nowMs - startedAt > timeoutMs) return CompletionState.Timeout;
        if (stopVisible) {
            stopSeen = true;
            stable = 0;
            lastSignal = null;
            return CompletionState.Waiting;
        }
        var s = signal ?? "";
        if (s.Length == 0) { stable = 0; lastSignal = s; return CompletionState.Waiting; }
        if (s == lastSignal) stable += 1;
        else { stable = 0; lastSignal = s; }
        // Require a bit more settling right after a stop indicator goes
        // away, in case the provider is between streaming phases.
        int need = stopSeen ? stableNeeded + 1 : stableNeeded;
        return stable >= need ? CompletionState.Done : CompletionState.Waiting;
    }
}

internal static class SmartExtract {
    public const string ConfidenceMessage =
        "Could not confidently identify the final AI response — try selecting it manually.";

    static bool MatchAny(IEnumerable<string> patterns, string haystack) {
        if (patterns == null) return false;
        foreach (var p in patterns) {
            if (string.IsNullOrEmpty(p)) continue;
            try {
                if (Regex.IsMatch(haystack, p, RegexOptions.IgnoreCase)) return true;
            } catch {
                // Invalid regex in config -> literal substring fallback.
                if (haystack.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
        }
        return false;
    }

    // App-specific patterns UNION with the defaults (never replace them) —
    // an app entry can add chrome to ignore without losing the shared
    // thinking/tool/timestamp filters.
    static List<string> Combine(List<string> app, List<string> defs) {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outList = new List<string>();
        foreach (var p in (app ?? new List<string>()))
            if (seen.Add(p)) outList.Add(p);
        foreach (var p in (defs ?? new List<string>()))
            if (seen.Add(p)) outList.Add(p);
        return outList;
    }

    public static ExtractionResult Pick(string site, List<ReplyCandidate> candidates,
                                        ExtractionRules rules) {
        var res = new ExtractionResult();
        rules = rules ?? ExtractionRules.Default;
        var app = rules.For(site);
        var ignores = Combine(app != null ? app.IgnorePatterns : null, rules.IgnorePatterns);
        var finals = Combine(app != null ? app.FinalAnswerPatterns : null, rules.FinalAnswerPatterns);
        var markers = Combine(app != null ? app.IntermediateMarkers : null, rules.IntermediateMarkers);
        var ignoreRoles = Combine(app != null ? app.IgnoreRoles : null, rules.IgnoreRoles);
        var ignoreNames = Combine(app != null ? app.IgnoreNames : null, rules.IgnoreNames);
        int minChars = app != null && app.MinChars.HasValue ? app.MinChars.Value : rules.MinChars;

        var kept = new List<ReplyCandidate>();
        foreach (var c in candidates ?? new List<ReplyCandidate>()) {
            // The clipboard-copy candidate is the app's own curated reply
            // text — its Name is the Copy button's label, which legitimately
            // contains words like "copy". Ignore patterns target message
            // chrome, so they must not filter this candidate.
            if (c.Kind == "clipboard-copy") { kept.Add(c); continue; }
            // Role/name ignores target UI chrome (snapshot candidates):
            // buttons, toolbars, labels. Name ignores only fire on short
            // names so real reply text is never eaten.
            if (MatchAny(ignoreRoles, c.Kind ?? "")) {
                res.Filtered.Add(c.Describe() + " — ignore_role");
                continue;
            }
            var cName = c.Name ?? "";
            if (cName.Length <= 60 && MatchAny(ignoreNames, cName)) {
                res.Filtered.Add(c.Describe() + " — ignore_name");
                continue;
            }
            var hay = (c.Name ?? "") + " " + (c.ClassName ?? "") + " " + (c.Kind ?? "");
            if (MatchAny(ignores, hay)) {
                res.Filtered.Add(c.Describe() + " — ignore pattern");
                continue;
            }
            kept.Add(c);
        }

        ReplyCandidate pick = null;
        var finalHits = kept.Where(c =>
            MatchAny(finals, (c.Name ?? "") + " " + (c.ClassName ?? "") + " " + (c.Kind ?? ""))
        ).ToList();
        if (finalHits.Count > 0) {
            pick = finalHits[finalHits.Count - 1]; // most recent wins
            if (finalHits.Count > 1)
                res.Notes.Add(finalHits.Count + " final-answer candidates — used the latest");
        } else if (kept.Count == 1) {
            pick = kept[0];
        } else if (kept.Count == 0) {
            res.Error = "empty";
            return res;
        } else {
            res.Error = "multiple-candidates";
            foreach (var c in kept) res.Filtered.Add(c.Describe() + " — no final-answer match");
            return res;
        }

        var text = (pick.Text ?? "").Trim();
        if (text.Length == 0) { res.Error = "empty"; return res; }
        if (text.Length < minChars) {
            res.Error = "too-short";
            res.Picked = pick.Describe();
            return res;
        }
        // The shipped marker has three literal dots. Treating them as
        // regex wildcards rejected final prose such as "thinking/tool blocks".
        var checkedMarkers=markers.Select(m=>String.Equals(m,"Thinking...",StringComparison.OrdinalIgnoreCase)
            ? @"(?m)^\s*Thinking(?:\.\.\.|\u2026)" : m);
        if (MatchAny(checkedMarkers, text)) {
            res.Error = "intermediate-markers";
            res.Picked = pick.Describe();
            return res;
        }
        res.Ok = true;
        res.Text = text;
        res.Picked = pick.Describe();
        return res;
    }
}
