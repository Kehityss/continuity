using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;
using E = System.Windows.Automation.AutomationElement;
using C = System.Windows.Automation.ControlType;

internal sealed class Pair {
    public string Left = "DeepSeek", Right = "Devin";
    public void Follow(string next) {
        if (next == null || next == Left) return;
        if (next == Right) Right = Left;
        Left = next;
    }
}

internal static class Bridge {
    public static readonly string[] Names = {"DeepSeek","Gemini","ChatGPT","Antigravity","Devin"};
    public static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static readonly string Chrome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        @"Google\Chrome\Application\chrome.exe");
    public static string DesktopPath(string name) {
        return Path.Combine(Local, "Programs", name, name + ".exe");
    }
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out int pid);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd,int mode);
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] static extern IntPtr GetClipboardOwner();

    static int Pid(IntPtr hwnd) { int pid; GetWindowThreadProcessId(hwnd,out pid); return pid; }
    public static bool Web(string name) {return name=="DeepSeek" || name=="Gemini";}
    static string Site(string address) {
        if (String.IsNullOrWhiteSpace(address)) return null;
        Uri u;
        if (!Uri.TryCreate(address.Contains("://") ? address : "https://"+address, UriKind.Absolute, out u)
            || u.Scheme!="https" || !u.IsDefaultPort || u.UserInfo!="") return null;
        if (u.Host=="chat.deepseek.com") return "DeepSeek";
        if (u.Host=="gemini.google.com") return "Gemini";
        return null;
    }
    static string Program(IntPtr hwnd) {
        if (hwnd==IntPtr.Zero) return null;
        using(var p=Process.GetProcessById(Pid(hwnd))) {
            string n=p.ProcessName;
            if (!new[]{"chrome","Devin","Antigravity","ChatGPT"}.Contains(n,StringComparer.OrdinalIgnoreCase)) return null;
            string path=p.MainModule.FileName;
            if (String.Equals(path,Chrome,StringComparison.OrdinalIgnoreCase)) return "chrome";
            if (n=="ChatGPT" && path.IndexOf(@"\WindowsApps\OpenAI.",StringComparison.OrdinalIgnoreCase)>=0) return "ChatGPT";
            foreach(string name in new[]{"Devin","Antigravity"})
                if (String.Equals(path,DesktopPath(name),StringComparison.OrdinalIgnoreCase)) return name;
        }
        return null;
    }
    static Condition Type(C type){ return new PropertyCondition(E.ControlTypeProperty,type); }
    static E[] Find(E root,Condition filter) {
        if(root==null) return new E[0];
        return root.FindAll(TreeScope.Descendants,filter).Cast<E>().ToArray();
    }
    static string Value(E el) {
        object pat;
        if(el!=null && el.TryGetCurrentPattern(ValuePattern.Pattern,out pat))
            return ((ValuePattern)pat).Current.Value;
        if(el!=null && el.TryGetCurrentPattern(TextPattern.Pattern,out pat))
            return ((TextPattern)pat).DocumentRange.GetText(-1);
        return null;
    }
    // Follow Chrome's own address field. Do not read page text while tracking tabs.
    static readonly Dictionary<IntPtr,E> address = new Dictionary<IntPtr,E>();
    static E Address(IntPtr hwnd) {
        lock(address) {
            E a;
            if(address.TryGetValue(hwnd,out a)) {
                try {if(a.Current.ProcessId==Pid(hwnd)) return a;} catch {}
                address.Remove(hwnd);
            }
            a=E.FromHandle(hwnd).FindFirst(TreeScope.Descendants,
                new PropertyCondition(E.ClassNameProperty,"OmniboxViewViews"));
            if(a!=null) address[hwnd]=a;
            return a;
        }
    }
    public static string Identify(IntPtr hwnd) {
        try {
            string program=Program(hwnd);
            if(program!="chrome") return program;
            E a=Address(hwnd);
            return a==null || a.Current.HasKeyboardFocus ? null : Site(Value(a));
        } catch { return null; }
    }
    static E Root(IntPtr hwnd,string site) {
        if(Identify(hwnd)!=site) return null;
        E root=E.FromHandle(hwnd);
        if(!Web(site)) return root;
        return Find(root,Type(C.Document)).FirstOrDefault(d=>Site(Value(d))==site);
    }
    static E Editor(E root,string site) {
        var edits=Find(root,Type(C.Edit)).Where(el=>{
            string cls=el.Current.ClassName ?? "";
            if(el.Current.IsOffscreen || !el.Current.IsEnabled || !el.Current.IsKeyboardFocusable) return false;
            switch(site){
                case "ChatGPT": return cls.Contains("ProseMirror");
                case "Devin": return cls.Contains("data-slate-placeholder") || cls.Contains("slate-editor");
                case "Antigravity": return Regex.IsMatch(cls,"lexical|ProseMirror|chat-input|input-editor|tiptap",RegexOptions.IgnoreCase);
                case "Gemini": return cls.Contains("ql-editor") || cls.Contains("rich-textarea");
                case "DeepSeek": return el.Current.AutomationId=="chat-input" || cls.Contains("ds-scroll-area");
            }
            return false;
        }).Take(2).ToArray();
        return edits.Length==1 ? edits[0] : null;
    }
    static E[] Actions(E root) {
        string[] names={"Copy","Copy response","Copy answer","Copy message","Read aloud","Good response","Edit message","Copy last response","Copy prompt","Stop","Stop generating"};
        return Find(root,new AndCondition(Type(C.Button),new OrCondition(names.Select(n=>
            (Condition)new PropertyCondition(E.NameProperty,n,PropertyConditionFlags.IgnoreCase)).ToArray())));
    }
    static E ReplyButton(E root,string site) {
        var buttons=Actions(root);
        if(StopVisible(root))
            return null;
        if(site=="Devin" || site=="ChatGPT") {
            string marker=site=="Devin"?"Good response":"Read aloud";
            int end=Array.FindLastIndex(buttons,b=>b.Current.Name==marker);
            if(end>0 && buttons[end-1].Current.Name=="Copy") return buttons[end-1];
        }
        if(site=="Gemini") {
            // Gemini labels prompt and code copies separately. The response
            // action is the plain Copy button following the feedback buttons.
            int end=Array.FindLastIndex(buttons,b=>b.Current.Name=="Good response");
            if(end>=0 && end+1<buttons.Length && buttons[end+1].Current.Name=="Copy")
                return buttons[end+1];
        }
        return buttons.LastOrDefault(b=>Regex.IsMatch(b.Current.Name,"^Copy (response|answer|last response)$",RegexOptions.IgnoreCase));
    }
    // DeepSeek exposes answer blocks as message groups with a row of actions.
    // Returns ALL assistant message blocks in document order (oldest -> newest);
    // the last element is the latest reply.
    static E[] DeepSeekAnswerBlocks(E doc) {
        var walker=TreeWalker.ControlViewWalker;
        var hits=new List<E>();
        foreach(var el in Find(doc,Type(C.Group)).Reverse()) {
            if(!Regex.IsMatch(el.Current.ClassName??"",@"\bds-message\b")) continue;
            var sibling=walker.GetNextSibling(el);
            int count=0;
            while(sibling!=null && sibling.Current.ControlType==C.Button &&
                  sibling.Current.ClassName.Contains("ds-button")) {
                count++; sibling=walker.GetNextSibling(sibling);
            }
            if(count>=3) hits.Add(el);
        }
        hits.Reverse();
        return hits.ToArray();
    }
    static E DeepSeekAnswer(E doc) {
        var blocks=DeepSeekAnswerBlocks(doc);
        return blocks.Length==0 ? null : blocks[blocks.Length-1];
    }
    // A visible Stop/Stop-generating button means the provider is still
    // streaming. Used by both the reply-button lookup and completion wait.
    static bool StopVisible(E root) {
        return Actions(root).Any(b=>Regex.IsMatch(b.Current.Name,"^Stop( generating)?$",
            RegexOptions.IgnoreCase) && !b.Current.IsOffscreen);
    }
    internal static void Guard(string text) {
        if(String.IsNullOrWhiteSpace(text)) throw new Exception("No message found.");
        if(text.IndexOf('\0')>=0) throw new Exception("Unsupported text. Nothing shared.");
        if(Regex.IsMatch(text,@"(?i)-----BEGIN [^-\r\n]*PRIVATE KEY|(?:password|secret|token|api[_ -]?key)\s*[:=]\s*\S+|bearer\s+\S+|(?:sk-|ghp_|github_pat_|AIza|nvapi-)[\w-]{10,}"))
            throw new Exception("Possible credential. Nothing shared.");
    }
    static readonly RecentCopy recent=new RecentCopy();
    static readonly Stopwatch uptime=Stopwatch.StartNew();
    public static void IgnoreClipboard(){recent.Forget(GetClipboardSequenceNumber());}
    static uint exportStamp;
    public static bool CanExport() {return exportStamp!=0 && GetClipboardSequenceNumber()==exportStamp;}
    public static void Export(string path) {
        if(!CanExport()) throw new Exception("Clipboard changed. Nothing saved.");
        var message=ReadClipboard(exportStamp);
        Guard(message);
        using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        using(var writer=new StreamWriter(file,new System.Text.UTF8Encoding(false))) writer.Write(message);
        exportStamp=0;
    }
    public static bool ObserveClipboard(IntPtr hwnd,string site) {
        uint sequence=GetClipboardSequenceNumber();
        recent.Observe(sequence,hwnd,site,site!=null && Pid(GetClipboardOwner())==Pid(hwnd),uptime.ElapsedMilliseconds);
        return recent.Ready(sequence,hwnd,site,uptime.ElapsedMilliseconds);
    }
    static string ReadClipboard(uint expected) {
        if(expected!=GetClipboardSequenceNumber() || !Clipboard.ContainsText())
            throw new Exception("Copy plain text and try again.");
        string text=Clipboard.GetText(TextDataFormat.UnicodeText);
        if(expected!=GetClipboardSequenceNumber() || String.IsNullOrWhiteSpace(text))
            throw new Exception("Clipboard changed. Copy again.");
        return text;
    }
    static string SelectedText(E root) {
        // Only ask for non-collapsed selections in this application's document.
        var focused=E.FocusedElement;
        var elements=new List<E>();
        var cursor=focused;
        for(int i=0;cursor!=null && i<40;i++){
            if(cursor.Current.IsPassword) throw new Exception("Protected input. Nothing shared.");
            if(cursor.Current.ControlType==C.Edit || cursor.Current.ControlType==C.Document)
                elements.Add(cursor);
            if(E.Equals(cursor,root)) break;
            cursor=TreeWalker.ControlViewWalker.GetParent(cursor);
        }
        if(cursor==null || !E.Equals(cursor,root)) elements.Clear();
        if(root.Current.ControlType==C.Document) elements.Add(root);
        else elements.AddRange(Find(root,Type(C.Document)).Where(d=>!d.Current.IsOffscreen));
        foreach(E el in elements.Distinct()){
            object p;
            if(!el.TryGetCurrentPattern(TextPattern.Pattern,out p)) continue;
            var pattern=(TextPattern)p;
            if(pattern.SupportedTextSelection==SupportedTextSelection.None) continue;
            var ranges=pattern.GetSelection();
            if(ranges==null) continue;
            var parts=ranges.Where(r=>r.CompareEndpoints(
                System.Windows.Automation.Text.TextPatternRangeEndpoint.Start,r,
                System.Windows.Automation.Text.TextPatternRangeEndpoint.End)!=0)
                .Select(r=>r.GetText(-1)).ToArray();
            if(parts.Length>0) {
                string result=String.Join(Environment.NewLine,parts);
                if(String.IsNullOrWhiteSpace(result)) throw new Exception("Select some text first.");
                return result;
            }
        }
        return null;
    }
    // Called only on an explicit Send. Clipboard mode also accepts external copies.
    public static async Task<string> Capture(IntPtr source,string site,string mode,Action<string> status) {
        E root=Root(source,site);
        if(root==null) throw new Exception("Open the source chat again.");
        uint sequence=GetClipboardSequenceNumber();
        var fresh=ObserveClipboard(source,site);
        if(sequence!=GetClipboardSequenceNumber()) throw new Exception("Clipboard changed. Try again.");
        string input=await Transfer.Choose(mode,()=>SelectedText(root),
            ()=>mode=="Clipboard" || fresh ? ReadClipboard(sequence) : null,
            ()=>Value(Editor(root,site)),()=>CaptureReply(root,source,site),status);
        return input;
    }
    // ---- smart reply extraction (completion wait + candidate filter) ----
    static ExtractionRules rules;
    static ExtractionRules Rules(){
        if(rules!=null) return rules;
        var exe=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"extraction_rules.json");
        var local=Path.Combine(Local,"AI-Continuity","extraction_rules.json");
        rules=File.Exists(exe)?ExtractionRules.Load(exe)
            :File.Exists(local)?ExtractionRules.Load(local)
            :ExtractionRules.Default;
        return rules;
    }

    // A cheap per-poll "is there a finished reply yet" signal.
    // DeepSeek: the latest answer block's text (grows while streaming).
    // Other apps: whether the copy/reply button exists yet.
    static string PeekReplySignal(E root,string site){
        if(site=="DeepSeek"){
            var blocks=DeepSeekAnswerBlocks(root);
            if(blocks.Length==0) return "";
            object pattern;
            if(root.TryGetCurrentPattern(TextPattern.Pattern,out pattern))
                return ((TextPattern)pattern).RangeFromChild(blocks[blocks.Length-1]).GetText(-1) ?? "";
            return "";
        }
        return ReplyButton(root,site)!=null ? "ready" : "";
    }

    // Wait until the provider finishes generating. Returns false on
    // timeout — the caller must NOT send in that case.
    static async Task<bool> WaitForReplyDone(E root,string site,Action<string> status){
        var r=Rules();
        var tracker=new CompletionTracker(r.TimeoutMs,r.StablePolls);
        var clock=Stopwatch.StartNew();
        bool noted=false;
        while(true){
            var state=tracker.Observe(StopVisible(root),PeekReplySignal(root,site),clock.ElapsedMilliseconds);
            if(state==CompletionState.Done) return true;
            if(state==CompletionState.Timeout){
                if(status!=null) status("Reply still generating — not sent.");
                return false;
            }
            if(!noted && clock.ElapsedMilliseconds>1500 && status!=null){
                status("Waiting for reply to finish…");noted=true;
            }
            await Task.Delay(r.PollMs);
        }
    }

    // ---- snapshot -> ref -> generation candidate source ----
    // Mirrors the desktop-MCP contract: one bounded UIA walk becomes a
    // flat Snapshot with w<gen>e<n> refs; SmartExtract.Pick still decides
    // what is the final answer. Snapshot.cs is UIA-free and unit-tested.
    static int snapGeneration;
    static Snapshot lastSnapshot;
    const int SNAP_BUDGET = 1500;
    const int SNAP_MAX_DEPTH = 24;

    static string RoleName(C type) {
        var n = type.ProgrammaticName ?? "";
        return n.StartsWith("ControlType.") ? n.Substring(12) : n;
    }

    static RawNode UiaRaw(E el, int depth, ref int used) {
        if (el == null || depth > SNAP_MAX_DEPTH || used >= SNAP_BUDGET + 200)
            return null;
        used++;
        var raw = new RawNode {
            Role = RoleName(el.Current.ControlType),
            Name = el.Current.Name ?? "",
            ClassName = el.Current.ClassName ?? "",
        };
        object pat;
        // ValuePattern only — TextPattern on containers would duplicate
        // whole subtrees into every ancestor.
        if (el.TryGetCurrentPattern(ValuePattern.Pattern, out pat))
            raw.Value = ((ValuePattern)pat).Current.Value ?? "";
        if (!el.Current.IsEnabled) raw.State.Add("disabled");
        if (el.Current.IsOffscreen) raw.State.Add("offscreen");
        if (el.Current.HasKeyboardFocus) raw.State.Add("focused");
        var walker = TreeWalker.ControlViewWalker;
        for (var kid = walker.GetFirstChild(el); kid != null;
             kid = walker.GetNextSibling(kid)) {
            var child = UiaRaw(kid, depth + 1, ref used);
            if (child != null) raw.Children.Add(child);
        }
        return raw;
    }

    static Snapshot SnapshotChat(E root) {
        int used = 0;
        var raw = UiaRaw(root, 0, ref used);
        var snap = Snapshot.Build(raw, SNAP_BUDGET, ++snapGeneration);
        lastSnapshot = snap;
        return snap;
    }

    // Container roles never carry reply text; skip them so a Document's
    // aggregate value cannot out-vote the real message leaves.
    static readonly HashSet<string> SNAP_SKIP_ROLES = new HashSet<string>(
        StringComparer.OrdinalIgnoreCase) {
        "Document", "Edit", "Window", "Pane", "Group", "Browser", "Chrome",
    };

    static List<ReplyCandidate> SnapshotCandidates(Snapshot snap) {
        var list = new List<ReplyCandidate>();
        if (snap == null) return list;
        var hasKids = new HashSet<string>();
        foreach (var n in snap.Nodes)
            if (n.ParentRef != "") hasKids.Add(n.ParentRef);
        foreach (var n in snap.Nodes) {
            if (SNAP_SKIP_ROLES.Contains(n.Role)) continue;
            string text = null;
            if (!String.IsNullOrEmpty(n.Value)) text = n.Value;
            else if (!String.IsNullOrEmpty(n.Name) && !hasKids.Contains(n.Ref))
                text = n.Name;
            if (String.IsNullOrEmpty(text)) continue;
            if (text.Length > 50000) text = text.Substring(0, 50000);
            list.Add(new ReplyCandidate {
                Name = n.Name ?? "", ClassName = n.ClassName ?? "",
                Kind = "uia:" + n.Role, Text = text });
        }
        return list;
    }

    // Collect candidate reply blocks for SmartExtract.Pick.
    // Every call first records a UIA snapshot (stats + fallback
    // candidates). DeepSeek keeps its proven ds-message/TextPattern
    // path; other apps prefer the app's own Copy button, with snapshot
    // candidates as the fallback pool — Pick decides, fail-safe.
    static async Task<List<ReplyCandidate>> ReplyCandidates(E root,IntPtr source,string site){
        var snap = SnapshotChat(root);
        var list = SnapshotCandidates(snap);
        if(site=="DeepSeek"){
            object pattern;
            bool has=root.TryGetCurrentPattern(TextPattern.Pattern,out pattern);
            foreach(var block in DeepSeekAnswerBlocks(root)){
                string text="";
                if(has) text=((TextPattern)pattern).RangeFromChild(block).GetText(-1) ?? "";
                list.Add(new ReplyCandidate{
                    Name=block.Current.Name??"",ClassName=block.Current.ClassName??"",
                    Kind="ds-message",Text=text});
            }
            return list;
        }
        var copy=ReplyButton(root,site);
        if(copy!=null && GetForegroundWindow()==source && Identify(source)==site){
            try {
                uint before=GetClipboardSequenceNumber();
                ((InvokePattern)copy.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                for(int i=0;i<25 && before==GetClipboardSequenceNumber();i++) await Task.Delay(40);
                if(before!=GetClipboardSequenceNumber() && Pid(GetClipboardOwner())==Pid(source)){
                    string reply=ReadClipboard(GetClipboardSequenceNumber());
                    list.Add(new ReplyCandidate{
                        Name="clipboard reply",ClassName=copy.Current.ClassName??"",
                        Kind="clipboard-copy",Text=reply});
                }
            } catch { /* snapshot candidates remain */ }
        }
        if(list.Count==0)
            throw new Exception("No finished reply detected. Try Prompt.");
        return list;
    }

    // Read-only preview for the overlay's "Preview reply" menu item.
    // Never sends; may invoke the app's Copy button (clipboard side effect
    // only — same mechanism Send already uses).
    public static async Task<string> PreviewReply(IntPtr source,string site){
        E root=Root(source,site);
        if(root==null) throw new Exception("Open the source chat again.");
        bool generating=StopVisible(root);
        var candidates=await ReplyCandidates(root,source,site);
        var result=SmartExtract.Pick(site,candidates,Rules());
        var sb=new System.Text.StringBuilder();
        sb.AppendLine("Site: "+site+(generating?"  [stop button visible — still generating]":""));
        sb.AppendLine("Candidates: "+candidates.Count);
        if(lastSnapshot!=null)
            sb.AppendLine("Snapshot: "+lastSnapshot.Nodes.Count+" nodes, gen "+
                lastSnapshot.Generation+(lastSnapshot.Partial?", PARTIAL":""));
        if(result.Ok){
            sb.AppendLine("PICKED: "+result.Picked);
            sb.AppendLine("---");
            sb.AppendLine(result.Text);
        } else {
            sb.AppendLine("NOT CONFIDENT: "+result.Error);
            sb.AppendLine(SmartExtract.ConfidenceMessage);
        }
        if(result.Notes.Count>0){
            sb.AppendLine("--- notes ---");
            foreach(var n in result.Notes) sb.AppendLine(n);
        }
        if(result.Filtered.Count>0){
            sb.AppendLine("--- filtered out ("+result.Filtered.Count+") ---");
            var byReason=new Dictionary<string,int>();
            foreach(var f in result.Filtered){
                var reason=f.Contains(" — ")?f.Substring(f.LastIndexOf(" — ")+3):"other";
                int n; byReason[reason]=byReason.TryGetValue(reason,out n)?n+1:1;
            }
            foreach(var kv in byReason.OrderByDescending(k=>k.Value))
                sb.AppendLine("  "+kv.Value+" × "+kv.Key);
            foreach(var f in result.Filtered.GetRange(0,Math.Min(15,result.Filtered.Count)))
                sb.AppendLine("  "+f);
        }
        return sb.ToString();
    }

    // Tier 4 of Auto (and explicit Reply mode): wait for completion,
    // gather candidates, keep only the confident final answer.
    // Tier order is unchanged — Selection > Clipboard > Prompt > Reply.
    static async Task<string> CaptureReply(E root,IntPtr source,string site) {
        if(!await WaitForReplyDone(root,site,null))
            throw new Exception("Reply did not finish in time. Try Prompt or select manually.");
        var candidates=await ReplyCandidates(root,source,site);
        var result=SmartExtract.Pick(site,candidates,Rules());
        if(!result.Ok) throw new Exception(SmartExtract.ConfidenceMessage);
        var reply=result.Text;
        Guard(reply);
        return reply;
    }
    static IEnumerable<IntPtr> Windows(string name) {
        foreach(var p in Process.GetProcessesByName(name)) {
            IntPtr hwnd=IntPtr.Zero;
            using(p) {try { hwnd=p.MainWindowHandle; } catch {}}
            if(hwnd!=IntPtr.Zero && Program(hwnd)==name) yield return hwnd;
        }
    }
    static E BrowserTab(IntPtr hwnd,string name,bool requireUnique=false) {
        E strip=E.FromHandle(hwnd).FindFirst(TreeScope.Descendants,
            new AndCondition(Type(C.Tab),new PropertyCondition(E.ClassNameProperty,"TabContainer")));
        var matches=Find(strip,Type(C.TabItem)).Where(t=>
            Regex.IsMatch(t.Current.Name,@"\b"+name+@"\b",RegexOptions.IgnoreCase)).ToArray();
        if(requireUnique && matches.Length>1) throw new Exception("Keep one "+name+" tab open.");
        return matches.FirstOrDefault();
    }
    public static void Activate(string site) {
        if(Web(site)) {
            foreach(IntPtr hwnd in Windows("chrome")) {
                var tab=BrowserTab(hwnd,site,true);
                if(tab==null && Identify(hwnd)!=site) continue;
                if(IsIconic(hwnd)) ShowWindow(hwnd,9);
                SetForegroundWindow(hwnd);
                if(tab!=null) ((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                return;
            }
            Process.Start(Chrome,site=="Gemini"?"https://gemini.google.com/app":"https://chat.deepseek.com/");
        } else {
            var hwnd=Windows(site).FirstOrDefault();
            if(hwnd!=IntPtr.Zero) {
                if(IsIconic(hwnd)) ShowWindow(hwnd,9);
                SetForegroundWindow(hwnd);
            } else if(site=="ChatGPT") Process.Start("explorer.exe",@"shell:AppsFolder\OpenAI.Codex_2p2nqsd0c76g0!App");
            else Process.Start(DesktopPath(site));
        }
    }
    static bool StillFocused(IntPtr hwnd,string site,E editor,uint stamp){
        return stamp==GetClipboardSequenceNumber() && GetForegroundWindow()==hwnd &&
            Control.ModifierKeys==Keys.None && Identify(hwnd)==site &&
            editor.Current.IsEnabled && !editor.Current.IsOffscreen &&
            editor.Current.HasKeyboardFocus && GetForegroundWindow()==hwnd;
    }
    public static async Task<string> Deliver(string site,string text,Action<string> status) {
        Guard(text);
        text=Theme.NormalizeNewlines(text);
        exportStamp=0;
        // CDP transport first when configured for this site (Electron /
        // Chromium apps with shallow UIA). Any failure falls back to UIA.
        var cdp=Cdp.For(site,Rules());
        if(cdp!=null){
            try {
                return await cdp.Deliver(text,status);
            } catch(Exception ex) {
                if(status!=null) status("CDP unavailable ("+ex.Message+") — using UIA.");
            }
        }
        Clipboard.SetText(text);
        uint stamp=GetClipboardSequenceNumber();
        if(ReadClipboard(stamp)!=text) return "Clipboard changed. Not sent. [clipboard]";
        Activate(site);
        for(int attempt=0;attempt<18;attempt++) {
            await Task.Delay(attempt<3?100:250);
            var hwnd=GetForegroundWindow();
            if(Identify(hwnd)!=site) continue;
            E editor=Editor(Root(hwnd,site),site);
            if(editor==null) continue;
            var current=Value(editor);
            if(current==null) break;
            if(current!="") return Transfer.UnsentDraft+" Message copied. [UIA]";
            if(GetForegroundWindow()!=hwnd || Identify(hwnd)!=site) break;
            editor.SetFocus();
            await Task.Delay(100);
            string outcome=await Transfer.Submit(site,text,()=>StillFocused(hwnd,site,editor,stamp),
                ()=>Value(editor),()=>SendKeys.SendWait("^v"),
                ()=>SendKeys.SendWait("{ENTER}"),Task.Delay,status);
            if(outcome==Transfer.Incomplete) exportStamp=stamp;
            return outcome+" [UIA]";
        }
        return "Chat unavailable. Not sent. Text copied. [clipboard]";
    }
    public static string Diagnose() {
        var rows=new List<string>();
        foreach(string p in new[]{"chrome","ChatGPT","Devin","Antigravity"}) {
            foreach(var hwnd in Windows(p)) {
                string site=Identify(hwnd);
                if(p=="chrome") foreach(string web in Names.Where(Web))
                    rows.Add(web+" tab="+(BrowserTab(hwnd,web)!=null));
                if(site==null) continue;
                E root=Root(hwnd,site);
                rows.Add(site+" composer="+(Editor(root,site)!=null)+" answerControl="+
                    (ReplyButton(root,site)!=null || (site=="DeepSeek" && DeepSeekAnswer(root)!=null)));
            }
        }
        return String.Join(Environment.NewLine,rows);
    }
    // ---- UIA probe (--probe): read-only tree dumps, never sends ----
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h,System.Text.StringBuilder s,int n);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h,System.Text.StringBuilder s,int n);

    static void ProbeWalk(E el,int depth,int maxDepth,ref int count,System.Text.StringBuilder sb){
        if(el==null || depth>maxDepth || count>=400) return;
        count++;
        var cur=el.Current;
        var pats=el.GetSupportedPatterns();
        var names=String.Join(",",pats.Select(p=>{
            var n=p.ProgrammaticName??"";
            return n.StartsWith("PatternIdentifiers.")?n.Substring(19):n;
        }));
        sb.Append(' ',depth*2)
          .Append(cur.ControlType.ProgrammaticName.Replace("ControlType.",""))
          .Append(" | name=").Append(cur.Name??"")
          .Append(" | aid=").Append(cur.AutomationId??"")
          .Append(" | class=").Append(cur.ClassName??"")
          .Append(" | patterns=").Append(names).Append('\n');
        var walker=TreeWalker.RawViewWalker;
        for(var kid=walker.GetFirstChild(el);kid!=null;kid=walker.GetNextSibling(kid))
            ProbeWalk(kid,depth+1,maxDepth,ref count,sb);
    }

    // Enumerate top-level windows of the probe apps and dump the first
    // 400 UIA nodes (depth 6) per window to dist/uia_probe_<app>.txt.
    public static int Probe(){
        var dir=AppDomain.CurrentDomain.BaseDirectory;
        foreach(string proc in new[]{"chrome","ChatGPT","Devin","Antigravity"}){
            var sb=new System.Text.StringBuilder();
            sb.AppendLine("# uia probe "+proc+" "+DateTime.Now.ToString("s"));
            int wins=0;
            foreach(var hwnd in Windows(proc)){
                wins++;
                var cls=new System.Text.StringBuilder(256);GetClassName(hwnd,cls,256);
                var ttl=new System.Text.StringBuilder(512);GetWindowText(hwnd,ttl,512);
                sb.AppendLine("== window class="+cls+" name="+ttl+" pid="+Pid(hwnd)+" ==");
                int count=0;
                try{
                    var root=E.FromHandle(hwnd);
                    ProbeWalk(root,0,6,ref count,sb);
                }catch(Exception ex){sb.AppendLine("  <uia error: "+ex.Message+">");}
                sb.AppendLine("-- nodes="+count);
                if(count<20)
                    sb.AppendLine("SHALLOW — needs --force-renderer-accessibility or CDP");
            }
            if(wins==0) sb.AppendLine("(no windows)");
            File.WriteAllText(Path.Combine(dir,"uia_probe_"+proc.ToLowerInvariant()+".txt"),sb.ToString());
        }
        return 0;
    }

    public static void Test() {
        foreach(string x in Names) foreach(string y in Names.Where(n=>n!=x)) {
            var pair=new Pair{Left=x,Right=y};
            pair.Follow(null); pair.Follow(x);
            if(pair.Left!=x || pair.Right!=y) throw new Exception("Failed stable pair");
            pair.Follow(y); if(pair.Left!=y || pair.Right!=x) throw new Exception("Failed switch");
            pair.Follow(x); if(pair.Left!=x || pair.Right!=y) throw new Exception("Failed reverse");
        }
        if(Site("chat.deepseek.com/a")!="DeepSeek" || Site("https://gemini.google.com/app")!="Gemini" ||
           Site("https://gemini.google.com.example.org")== "Gemini" || Site("http://chat.deepseek.com")!=null)
            throw new Exception("Origin check");
        bool blocked=false;
        try {Guard("api_key=example");} catch {blocked=true;}
        if(!blocked) throw new Exception("Credential check");
    }
}
