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

internal sealed class ReplyUnavailableException : Exception {
    public ReplyUnavailableException(string message) : base(message) {}
}

internal sealed class CaptureOutcome {
    public string Text = "";
    public bool UsedOcr;
    public bool NeedsManualRegion;
    public string SourceKind = ""; // Selection | Clipboard | Prompt | Reply | WindowsOcr | Tesseract | HybridOcr
    public string Message = "";
    public OcrValidationResult Validation;
}

internal sealed class AppSpec {
    public string Name;
    public bool IsWeb;
    public string Host;
    public string LaunchUrl;
    public string ProcessName;
    public string PackagePrefix;
    public string TabName;
    public bool BackgroundSupported;
}

internal static class Bridge {
    public static readonly AppSpec[] Registry = {
        new AppSpec { Name="DeepSeek",    IsWeb=true,  Host="chat.deepseek.com", LaunchUrl="https://chat.deepseek.com/",    TabName="DeepSeek" },
        new AppSpec { Name="Gemini",      IsWeb=true,  Host="gemini.google.com", LaunchUrl="https://gemini.google.com/app", TabName="Gemini" },
        new AppSpec { Name="ChatGPT",     IsWeb=false, ProcessName="ChatGPT",    PackagePrefix=@"\WindowsApps\OpenAI." },
        new AppSpec { Name="ChatGPT Web", IsWeb=true,  Host="chatgpt.com",       LaunchUrl="https://chatgpt.com/",          TabName="ChatGPT" },
        new AppSpec { Name="Claude",      IsWeb=false, ProcessName="claude",     PackagePrefix=@"\WindowsApps\Claude_" },
        new AppSpec { Name="Claude Web",  IsWeb=true,  Host="claude.ai",         LaunchUrl="https://claude.ai/",            TabName="Claude" },
        new AppSpec { Name="Antigravity", IsWeb=false, ProcessName="Antigravity" },
        new AppSpec { Name="Devin",       IsWeb=false, ProcessName="Devin",      BackgroundSupported=true },
        new AppSpec { Name="Devin Web",   IsWeb=true,  Host="app.devin.ai",      LaunchUrl="https://app.devin.ai/",         TabName="Devin" }
    };
    public static readonly string[] Names = Registry.Select(a => a.Name).ToArray();
    static AppSpec Spec(string name) { return Registry.FirstOrDefault(a => a.Name == name); }
    public static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static readonly string Chrome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        @"Google\Chrome\Application\chrome.exe");
    public static string DesktopPath(string name) {
        return Path.Combine(Local, "Programs", name, name + ".exe");
    }
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out int pid);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    internal static bool RestoreOverlaySource(IntPtr overlay,IntPtr source,string site){
        if(source==IntPtr.Zero || GetForegroundWindow()!=overlay || Identify(source)!=site) return false;
        return GetForegroundWindow()==overlay && SetForegroundWindow(source) && GetForegroundWindow()==source;
    }
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd,int mode);
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
    [DllImport("kernel32.dll")] static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);
    [DllImport("kernel32.dll")] static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr hObject);
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESSENTRY32 {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    static int ParentPid(int pid) {
        IntPtr snap = CreateToolhelp32Snapshot(2, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return 0;
        try {
            var pe = new PROCESSENTRY32();
            pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
            if (Process32First(snap, ref pe)) {
                do {
                    if ((int)pe.th32ProcessID == pid) return (int)pe.th32ParentProcessID;
                } while (Process32Next(snap, ref pe));
            }
        } catch {}
        finally { CloseHandle(snap); }
        return 0;
    }

    // Electron, WebView2 and Chrome apps can own the clipboard from a child
    // renderer/utility PID. Walk up to 4 parent links to recognize the same app.
    internal static bool BelongsToApp(int candidatePid, int rootPid) {
        if (candidatePid <= 0 || rootPid <= 0) return false;
        int cur = candidatePid;
        for (int i = 0; i < 4 && cur > 0; i++) {
            if (cur == rootPid) return true;
            cur = ParentPid(cur);
        }
        return false;
    }

    static bool AnyModifierDown() {
        return (GetAsyncKeyState(0x11) & 0x8000) != 0  // VK_CONTROL
            || (GetAsyncKeyState(0x12) & 0x8000) != 0  // VK_MENU (Alt)
            || (GetAsyncKeyState(0x10) & 0x8000) != 0; // VK_SHIFT
    }

    // When triggered by Ctrl+Alt+S, the user may still hold Ctrl/Alt for a moment.
    // Waiting avoids turning ^v into Ctrl+Alt+V or tripping modifier-key focus guards.
    static async Task<bool> WaitModifiersReleasedAsync(int timeoutMs, CancellationToken ct) {
        var sw = Stopwatch.StartNew();
        while (AnyModifierDown()) {
            if (sw.ElapsedMilliseconds >= timeoutMs) return false;
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
        return true;
    }

    static int Pid(IntPtr hwnd) { int pid; GetWindowThreadProcessId(hwnd,out pid); return pid; }
    public static bool Web(string name) { var s = Spec(name); return s != null && s.IsWeb; }
    static string Site(string address) {
        if (String.IsNullOrWhiteSpace(address)) return null;
        Uri u;
        if (!Uri.TryCreate(address.Contains("://") ? address : "https://"+address, UriKind.Absolute, out u)
            || u.Scheme!="https" || !u.IsDefaultPort || u.UserInfo!="") return null;
        if (u.Host=="chat.openai.com") return "ChatGPT Web";
        var hit = Registry.FirstOrDefault(a => a.IsWeb && u.Host==a.Host);
        return hit != null ? hit.Name : null;
    }
    static string Program(IntPtr hwnd) {
        if (hwnd==IntPtr.Zero) return null;
        using(var p=Process.GetProcessById(Pid(hwnd))) {
            string n=p.ProcessName;
            if (!new[]{"chrome","Devin","Antigravity","ChatGPT","claude"}.Contains(n,StringComparer.OrdinalIgnoreCase)) return null;
            string path=p.MainModule.FileName;
            if (String.Equals(path,Chrome,StringComparison.OrdinalIgnoreCase)) return "chrome";
            if (String.Equals(n,"ChatGPT",StringComparison.OrdinalIgnoreCase) && path.IndexOf(@"\WindowsApps\OpenAI.",StringComparison.OrdinalIgnoreCase)>=0) return "ChatGPT";
            // Dynamic MSIX discovery for Claude Desktop — excludes ~/.local/bin/claude.exe CLI and never hardcodes version.
            if (String.Equals(n,"claude",StringComparison.OrdinalIgnoreCase) && path.IndexOf(@"\WindowsApps\Claude_",StringComparison.OrdinalIgnoreCase)>=0 && path.IndexOf("__pzs8sxrjxfjjc",StringComparison.OrdinalIgnoreCase)>=0) return "Claude";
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
    // The main ChatGPT composer can sit inside the transcript. Its sibling
    // actions distinguish it from an inline edit or a temporary floating dock.
    static bool ComposerActions(E editor) {
        var action=walk.GetNextSibling(editor);
        for(int i=0;action!=null && i<14;i++,action=walk.GetNextSibling(action)){
            if(action.Current.ControlType!=C.Button) break;
            if(Has(action,"button-composer") ||
                Regex.IsMatch(action.Current.Name??"","^(Dictate|Voice mode|Start voice chat|Send message|Stop generating)$",RegexOptions.IgnoreCase))
                return true;
        }
        return false;
    }
    public static System.Drawing.Rectangle BrowserBar(IntPtr hwnd,string site){
        if(!Web(site)) return System.Drawing.Rectangle.Empty;
        try{
            var root=Root(hwnd,site);
            if(root==null) return System.Drawing.Rectangle.Empty;
            var relay=root.FindFirst(TreeScope.Descendants,new PropertyCondition(E.AutomationIdProperty,"aicont-relay"));
            if(relay!=null && !relay.Current.IsOffscreen){
                var rr=relay.Current.BoundingRectangle;
                if(!rr.IsEmpty && rr.Width>20 && rr.Height>20)
                    return System.Drawing.Rectangle.FromLTRB((int)rr.Left,(int)rr.Top,(int)rr.Right,(int)rr.Bottom);
            }
            var el=root.FindFirst(TreeScope.Descendants,new OrCondition(
                new PropertyCondition(E.AutomationIdProperty,"aicont-send"),
                new PropertyCondition(E.ClassNameProperty,"aicont-btn")));
            if(el!=null && !el.Current.IsOffscreen){
                var r=el.Current.BoundingRectangle;
                if(!r.IsEmpty && r.Width>=1 && r.Height>=1){
                    var scale=r.Height/40.0;
                    return System.Drawing.Rectangle.FromLTRB((int)(r.X+r.Width/2-230*scale),(int)(r.Top-16*scale),
                        (int)(r.X+r.Width/2+230*scale),(int)(r.Bottom+62*scale));
                }
            }
            var grip=root.FindFirst(TreeScope.Descendants,new PropertyCondition(E.AutomationIdProperty,"aicont-grip"));
            if(grip!=null && !grip.Current.IsOffscreen){
                var gr=grip.Current.BoundingRectangle;
                if(!gr.IsEmpty && gr.Width>=1 && gr.Height>=1){
                    var scale=gr.Height/28.0;
                    return System.Drawing.Rectangle.FromLTRB((int)(gr.Left-10*scale),(int)(gr.Top-10*scale),
                        (int)(gr.Left+204*scale),(int)(gr.Top+50*scale));
                }
            }
            return System.Drawing.Rectangle.Empty;
        }catch{return System.Drawing.Rectangle.Empty;}
    }
    static E Editor(E root,string site) {
        var edits=Find(root,site=="Antigravity" ? (Condition)new OrCondition(Type(C.Edit),Type(C.ComboBox)) : Type(C.Edit)).Where(el=>{
            string cls=el.Current.ClassName ?? "";
            string nm=el.Current.Name ?? "";
            if(el.Current.IsOffscreen || !el.Current.IsEnabled || !el.Current.IsKeyboardFocusable) return false;
            switch(site){
                case "ChatGPT":
                case "ChatGPT Web":
                    if(nm=="Start writing" || cls.Contains("content-xaiQhS")) return false;
                    return cls.Contains("ProseMirror") && (nm=="Work with ChatGPT" || ComposerActions(el));
                case "Claude":
                case "Claude Web":
                    // Exclude search, rename, project settings, artifact editors, and feedback boxes.
                    if(Regex.IsMatch(nm+" "+el.Current.AutomationId+" "+cls,@"(?i)\b(search|rename|project settings|feedback|artifact|title)\b")) return false;
                    return Regex.IsMatch(cls,@"ProseMirror|tiptap",RegexOptions.IgnoreCase) || el.Current.AutomationId=="chat-input";
                case "Devin Web": return Regex.IsMatch(cls,"ProseMirror|slate-editor|chat-input|tiptap|data-slate-placeholder");
                case "Devin": return cls.Contains("data-slate-placeholder") || cls.Contains("slate-editor");
                case "Antigravity": return Regex.IsMatch(cls,"cursor-text.*leading-6|lexical|ProseMirror|chat-input|input-editor|tiptap",RegexOptions.IgnoreCase);
                case "Gemini": return cls.Contains("ql-editor") || cls.Contains("rich-textarea");
                case "DeepSeek": return el.Current.AutomationId=="chat-input" || cls.Contains("ds-scroll-area");
            }
            return false;
        }).Take(2).ToArray();
        return edits.Length==1 ? edits[0] : null;
    }
    static E DocumentOf(E el) {
        for(int i=0;el!=null && i<48;i++,el=walk.GetParent(el))
            if(el.Current.ControlType==C.Document) return el;
        return null;
    }
    static E ChatRoot(E root,string site) {
        if(root==null || Web(site)) return root;
        return DocumentOf(Editor(root,site));
    }
    static E[] Actions(E root) {
        string[] names={"Copy","Copied","Copy response","Copy answer","Copy message","Read aloud","Good response","Bad response","Feedback","More actions","Edit message","Copy last response","Copy prompt","Retry","Stop","Stop generating","Stop response","Stop generation","Stop streaming","Stop agent","Stop response.","Edit prompt","Cancel generation"};
        if(root==null) return new E[0];
        var matches=Find(root,new AndCondition(Type(C.Button),new OrCondition(names.Select(n=>
            (Condition)new PropertyCondition(E.NameProperty,n,PropertyConditionFlags.IgnoreCase)).ToArray())));
        // Embedded browser panels have a different document, even inside
        // the same process. Limit the walk to recent controls.
        return matches.Reverse().Where(b=>root.Equals(DocumentOf(b))).Take(16).Reverse().ToArray();
    }
    static readonly TreeWalker walk=TreeWalker.ControlViewWalker;
    internal static string CleanEditor(string value,string site) {
        if(value==null) return null;
        // The desktop ProseMirror accessibility value of an empty paragraph is LF.
        // Never trim a real draft or normalize a multiline message here.
        if(site=="ChatGPT" && (value=="\n" || value=="\r\n")) return "";
        if((site=="Claude" || site=="Claude Web") && (value=="\n" || value=="\r\n")) return "";
        if(site=="Devin" || site=="Devin Web"){
            var hint=Regex.Replace(value,@"[\u200B\uFEFF\uFFFC\u2060\s]","");
            if(hint=="" || (value.StartsWith("\ufeff") && Regex.IsMatch(hint,@"(?i)^Tip:Hideorshowthesidebar\(Ctrl\+?B\)\.?$"))) return "";
        }
        return value;
    }
    static string EditorText(E editor,string site){return CleanEditor(Value(editor),site);}
    static bool StopVisible(E root) {
        var names=new[]{"Stop","Stop generating","Stop response","Stop generation","Stop streaming","Stop agent","Cancel generation"};
        return Find(root,new AndCondition(Type(C.Button), new OrCondition(names.Select(n=>
            (Condition)new PropertyCondition(E.NameProperty,n,PropertyConditionFlags.IgnoreCase)).ToArray())))
            .Any(b=>!b.Current.IsOffscreen && root.Equals(DocumentOf(b)));
    }
    static bool Has(E el,string cls){return el!=null && (el.Current.ClassName??"").Contains(cls);}
    static E LatestBlock(E root,string site) {
        if(site=="DeepSeek"){
            var block=Find(root,Type(C.Group)).LastOrDefault(g=>Regex.IsMatch(g.Current.ClassName??"",@"\bds-message\b"));
            if(block==null || Has(block,"d29f3d7d")) return null;
            var next=walk.GetNextSibling(block);
            int count=0;
            while(next!=null && next.Current.ControlType==C.Button && Has(next,"ds-button")){
                count++; next=walk.GetNextSibling(next);
            }
            if(count<3) return null;
            return Find(block,Type(C.Group)).LastOrDefault(g=>Has(g,"ds-assistant-message-main-content")) ?? block;
        }
        if(site!="Devin" && site!="Devin Web") return null;
        var good=Actions(root).LastOrDefault(b=>b.Current.Name=="Good response");
        if(good==null) return null;
        var msg=walk.GetPreviousSibling(good);
        if(!Has(msg,"group/message-wrapper")) return null;
        var nextAction=walk.GetNextSibling(good);
        if(nextAction==null || nextAction.Current.Name!="Bad response") return null;
        // Walk trailing action buttons after Bad response. Reject if a later
        // user turn follows (that means this Good response is from an older turn).
        for(int i=0;i<10 && nextAction!=null;i++,nextAction=walk.GetNextSibling(nextAction)){
            var nm=nextAction.Current.Name ?? "";
            var ct=nextAction.Current.ControlType;
            if(ct==C.Text && nm=="Devin is awaiting instructions")
                return msg;
            if(ct==C.Group && Regex.IsMatch(nm,@"^User message",RegexOptions.IgnoreCase))
                return null;
            if(ct==C.Button && Regex.IsMatch(nm,@"^(Bad response|View response statistics|Duplicate session|Other actions|Copy|Copy response)$",RegexOptions.IgnoreCase))
                continue;
            break;
        }
        return nextAction==null ? msg : null;
    }
    static string RangeText(E block){
        if(block==null) return "";
        var ancestor=walk.GetParent(block);
        for(int i=0;i<40 && ancestor!=null;i++,ancestor=walk.GetParent(ancestor)){
            object pattern;
            if(ancestor.Current.ControlType!=C.Document || !ancestor.TryGetCurrentPattern(TextPattern.Pattern,out pattern)) continue;
            var document=(TextPattern)pattern;
            var range=document.RangeFromChild(block);
            // Chromium can flatten the main Markdown into many sibling nodes.
            // Trim only the outer research/think panels, preserving the full
            // continuous range of paragraphs, lists, headings and inline text.
            if(Has(block,"ds-message") && !Has(block,"ds-assistant-message-main-content")){
                var first=walk.GetFirstChild(block);
                var last=walk.GetLastChild(block);
                while(first!=null && (Has(first,"_60aa7fb") || Has(first,"_245c867") ||
                      Has(first,"ds-think-content") || Has(first,"ds-markdown-thinking")))
                    first=walk.GetNextSibling(first);
                while(last!=null && Has(last,"f93f59e4")) last=walk.GetPreviousSibling(last);
                if(first==null || last==null) return "";
                var start=System.Windows.Automation.Text.TextPatternRangeEndpoint.Start;
                var end=System.Windows.Automation.Text.TextPatternRangeEndpoint.End;
                var left=document.RangeFromChild(first);
                var right=document.RangeFromChild(last);
                if(left.CompareEndpoints(start,right,end)>=0) return "";
                range.MoveEndpointByRange(start,left,start);
                range.MoveEndpointByRange(end,right,end);
            }
            return range.GetText(-1)??"";
        }
        return "";
    }
    internal static int CopyIndex(string site,string[] actions){
        int n=actions.Length;
        if(n==0) return -1;
        string last=actions[n-1];
        if(site=="Devin" || site=="DeepSeek") return -1;
        if(Regex.IsMatch(last,"^Copy (response|answer|last response)$",RegexOptions.IgnoreCase)) return n-1;
        if(n<2) return -1;
        // Antigravity exposes both feedback actions in current builds.
        // Only match the trailing row: a later Copy can belong to a user prompt.
        if(site=="Antigravity" && n>=3 && last=="Bad response" &&
           actions[n-2]=="Good response" && actions[n-3]=="Copy") return n-3;
        if(site=="Gemini" && last=="Copy" && actions[n-2]=="Good response") return n-1;
        if(site=="ChatGPT" || site=="ChatGPT Web"){
            // If a new user prompt sits after the actions, reject.
            if(last=="Edit message" || last=="Copy prompt") return -1;
            // Walk back up to 5 trailing reply buttons (e.g. Copy, Feedback, Read aloud, More actions).
            for(int i=n-1;i>=Math.Max(0,n-5);i--){
                if(actions[i]=="Copy" || actions[i]=="Copied"){
                    bool hasSibling=false;
                    for(int j=i+1;j<n;j++){
                        if(Regex.IsMatch(actions[j],@"^(Read aloud|Good response|Bad response|Feedback|More actions|Share|Regenerate)$",RegexOptions.IgnoreCase))
                            hasSibling=true;
                        else return -1;
                    }
                    if(hasSibling) return i;
                }
            }
        }
        if(site=="Claude" || site=="Claude Web"){
            if(last=="Edit message" || last=="Edit prompt" || last=="Copy prompt") return -1;
            // Associate Copy/Copied with the trailing assistant action bar (Retry / Good response / Bad response).
            // Never pick a bare trailing code-block Copy button.
            for(int i=n-1;i>=Math.Max(0,n-6);i--){
                if(actions[i]=="Copy" || actions[i]=="Copied"){
                    bool hasSibling=false;
                    for(int j=i+1;j<n;j++){
                        if(Regex.IsMatch(actions[j],@"^(Retry|Good response|Bad response|Feedback|More actions|Share)$",RegexOptions.IgnoreCase))
                            hasSibling=true;
                        else return -1;
                    }
                    if(hasSibling) return i;
                }
            }
            // Fallback when Retry precedes Copy inside the same response footer.
            if(n>=2 && (last=="Copy" || last=="Copied") &&
               Regex.IsMatch(actions[n-2],@"^(Retry|Good response|Bad response)$",RegexOptions.IgnoreCase)) return n-1;
            return -1;
        }
        if((site=="Antigravity" || site=="Devin Web") && last=="Good response" && actions[n-2]=="Copy") return n-2;
        return -1;
    }
    static E ReplyButton(E root,string site){
        var buttons=Actions(root);
        // Conversation-aware Antigravity lookup: locate the latest Good response
        // row (ignoring trailing code-block Copy buttons like "Copy Copy") and
        // return the agy-button Copy sharing that exact feedback container.
        if(site=="Antigravity"){
            int goodIdx=-1;
            for(int k=buttons.Length-1;k>=0;k--){
                string bn=buttons[k].Current.Name??"";
                if(String.Equals(bn,"Edit prompt",StringComparison.OrdinalIgnoreCase) ||
                   String.Equals(bn,"Copy prompt",StringComparison.OrdinalIgnoreCase)) break;
                if(String.Equals(bn,"Good response",StringComparison.OrdinalIgnoreCase)){
                    goodIdx=k; break;
                }
            }
            if(goodIdx>=0){
                var goodBtn=buttons[goodIdx];
                var row=walk.GetParent(goodBtn);
                if(row!=null){
                    for(int k=goodIdx-1;k>=0;k--){
                        var cand=buttons[k];
                        string cn=cand.Current.Name??"";
                        if((cn=="Copy" || cn=="Copied") && Has(cand,"agy-button") && row.Equals(walk.GetParent(cand))){
                            if(cand.Current.IsEnabled) return cand;
                        }
                    }
                    // Also check siblings inside the same parent row directly.
                    var rowKids=Find(row,new AndCondition(Type(C.Button),new OrCondition(
                        new PropertyCondition(E.NameProperty,"Copy"),
                        new PropertyCondition(E.NameProperty,"Copied"))));
                    var rowCopy=rowKids.FirstOrDefault(b=>Has(b,"agy-button") && b.Current.IsEnabled && !b.Current.IsOffscreen);
                    if(rowCopy!=null) return rowCopy;
                }
            }
        }
        int i=CopyIndex(site,buttons.Select(b=>b.Current.Name).ToArray());
        if(i<0) return null;
        var button=buttons[i];
        if(site=="Antigravity"){
            if(!Has(button,"agy-button")) return null;
            var row=walk.GetParent(button);
            if(row==null || buttons.Skip(i+1).Any(b=>!row.Equals(walk.GetParent(b)))) return null;
        }
        if((site=="ChatGPT" || site=="ChatGPT Web") && Has(button,"ds-button")) return null;
        if((site=="Claude" || site=="Claude Web") && Has(button,"ds-button")) return null;
        return button.Current.IsEnabled ? button : null;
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
    // Chrome shares a window and clipboard owner across conversations.
    // Keep the exact displayed address in memory only while that chat is active.
    internal static string ChatKey(string site,string addressValue){
        if(!Web(site)) return site;
        if(Site(addressValue)!=site) return null;
        return site+"|"+addressValue;
    }
    public static string ContextKey(IntPtr hwnd,string site){
        if(!Web(site)) return site;
        try {
            var field=Address(hwnd);
            return field==null || field.Current.HasKeyboardFocus ? null : ChatKey(site,Value(field));
        } catch { return null; }
    }
    public static bool ObserveClipboard(IntPtr hwnd,string site) {
        uint sequence=GetClipboardSequenceNumber();
        var key=ContextKey(hwnd,site);
        recent.Observe(sequence,hwnd,key,key!=null && BelongsToApp(Pid(GetClipboardOwner()),Pid(hwnd)),uptime.ElapsedMilliseconds);
        return recent.Ready(sequence,hwnd,key,uptime.ElapsedMilliseconds);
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
        if(root==null) return null;
        // Only ask for non-collapsed selections in this application's document.
        var focused=E.FocusedElement;
        var elements=new List<E>();
        var cursor=focused;
        for(int i=0;cursor!=null && i<40;i++){
            if(cursor.Current.ControlType==C.Document && !cursor.Equals(root)) return null;
            if(cursor.Current.IsPassword) throw new Exception("Protected input. Nothing shared.");
            if(cursor.Current.ControlType==C.Edit || cursor.Current.ControlType==C.Document)
                elements.Add(cursor);
            if(E.Equals(cursor,root)) break;
            cursor=TreeWalker.ControlViewWalker.GetParent(cursor);
        }
        if(cursor==null || !E.Equals(cursor,root)) elements.Clear();
        if(root.Current.ControlType==C.Document && !elements.Contains(root)) elements.Add(root);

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
        var chat=ContextKey(source,site);
        E root=Root(source,site);
        if(chat==null || root==null) throw new Exception("Open the source chat again.");
        uint sequence=GetClipboardSequenceNumber();
        var fresh=ObserveClipboard(source,site);
        if(sequence!=GetClipboardSequenceNumber()) throw new Exception("Clipboard changed. Try again.");
        string input=await Transfer.Choose(mode,()=>SelectedText(ChatRoot(root,site)),
            ()=>{
                if(mode!="Clipboard" && !fresh) return null;
                string clip=ReadClipboard(sequence);
                if(mode=="Auto" && PromptProtocol.IsSetupPromptText(clip)) return null;
                return clip;
            },
            ()=>EditorText(Editor(root,site),site),()=>CaptureReply(root,source,site,status),status);
        if(ContextKey(source,site)!=chat || !root.Equals(Root(source,site)))
            throw new Exception("Source changed. Nothing sent.");
        return input;
    }
    // ---- smart reply extraction (completion wait + candidate filter) ----
    static ExtractionRules rules;
    public static ExtractionRules Rules(){
        if(rules!=null) return rules;
        var exe=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"extraction_rules.json");
        var local=Path.Combine(Local,"AI-Continuity","extraction_rules.json");
        rules=File.Exists(exe)?ExtractionRules.Load(exe)
            :File.Exists(local)?ExtractionRules.Load(local)
            :ExtractionRules.Default;
        return rules;
    }

    internal static string Explanation(string text) {
        if(CleanEditor(text,"Devin")=="") return "";
        var lines=new List<string>();
        string fence=null;
        foreach(var line in (text??"").Replace("\r\n","\n").Replace('\r','\n').Split('\n')){
            string t=line.Trim().TrimStart('\u200b','\ufeff','\ufffc').Trim();
            if(t.Length==0 && line.IndexOf('\ufffc')>=0) continue;
            if(fence!=null){if(t.StartsWith(fence)) fence=null;continue;}
            if(t.StartsWith("~~~") || t.StartsWith("\x60\x60\x60")) {fence=t.Substring(0,3);continue;}
            if(Regex.IsMatch(t,@"(?i)^(Tip:|Devin is awaiting instructions|Go to file$|Show all commands$|Find in files$|Ask Devin$|Review captured text$|Worked for [0-9.]+s$|Copy code$|Good response$|Bad response$|Found \d+ web pages$|\d+ web pages$|Claude can make mistakes|View artifact$|Searched the web$|Searching the web$|Publish$|Download$|(?:INFO|DEBUG|TRACE|WARN|ERROR)\s*[:\[]|PS [A-Z]:\\|diff --git |@@ )")) continue;
            if(Regex.IsMatch(t,@"(?i)^(<think>|<analysis>|thinking\.\.\.|running command|calling tool|reasoning:|tool output:)")) return "";
            lines.Add(line.Replace("\ufffc",""));
        }
        return fence==null ? String.Join("\n",lines).Trim() : "";
    }
    public static bool PreserveMarkers;
    static string CheckedReply(string site,string text){
        // 1. Prefer verified AI-Continuity protocol markers when present.
        var mp=PromptProtocol.Extract(text,PreserveMarkers,null);
        if(mp.FoundMarkers){
            if(!mp.Ok) throw new Exception(mp.Error);
            Guard(mp.Extracted);
            return mp.Extracted;
        }
        var result=SmartExtract.Pick(site,new List<ReplyCandidate>{
            new ReplyCandidate{Kind="verified-answer",Name="final",ClassName="",Text=Explanation(text)}
        },Rules());
        if(!result.Ok) throw new Exception(SmartExtract.ConfidenceMessage);
        Guard(result.Text);
        return result.Text;
    }
    public static bool IsGenerating(IntPtr hwnd,string site){
        try {
            var doc=ChatRoot(Root(hwnd,site),site);
            return doc!=null && StopVisible(doc);
        } catch { return false; }
    }
    public static Task<string> PreviewReply(IntPtr source,string site){
        return CaptureReply(Root(source,site),source,site,null);
    }
    // Only examine the newest message boundary. Never rank arbitrary application
    // text or fall back to an earlier answer when the newest turn is incomplete.
    static async Task<string> CaptureReply(E root,IntPtr source,string site,Action<string> status){
        var chat=ContextKey(source,site);
        root=ChatRoot(root,site);
        if(chat==null || root==null) throw new Exception("Open the source chat again.");
        var r=Rules();
        var tracker=new CompletionTracker(r.TimeoutMs,r.StablePolls);
        var clock=Stopwatch.StartNew();
        while(true){
            if(GetForegroundWindow()!=source || ContextKey(source,site)!=chat || !root.Equals(ChatRoot(Root(source,site),site)))
                throw new Exception("Source changed. Nothing sent.");
            bool busy=StopVisible(root);
            var block=busy ? null : LatestBlock(root,site);
            var copy=busy || block!=null ? null : ReplyButton(root,site);
            if(!busy && block==null && copy==null && clock.ElapsedMilliseconds>250) throw new ReplyUnavailableException(SmartExtract.ConfidenceMessage);
            string raw=RangeText(block);
            if(block!=null && String.IsNullOrWhiteSpace(raw) && clock.ElapsedMilliseconds>250)
                throw new ReplyUnavailableException(SmartExtract.ConfidenceMessage);
            string signal=copy==null ? raw : String.Join(".",copy.GetRuntimeId());
            var state=tracker.Observe(busy,signal,clock.ElapsedMilliseconds);
            if(state==CompletionState.Timeout) throw new Exception("Still generating. Nothing sent.");
            if(state==CompletionState.Done){
                if(StopVisible(root)) throw new Exception("Still generating. Nothing sent.");
                if(block!=null) {
                    if(!block.Equals(LatestBlock(root,site)) || RangeText(block)!=raw || ContextKey(source,site)!=chat) throw new Exception("Reply changed. Nothing sent.");
                    return CheckedReply(site,raw);
                }
                if(!copy.Equals(ReplyButton(root,site))) throw new Exception("Reply changed. Nothing sent.");
                uint before=GetClipboardSequenceNumber();
                ((InvokePattern)copy.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                for(int i=0;i<35 && before==GetClipboardSequenceNumber();i++) await Task.Delay(30);
                uint after=GetClipboardSequenceNumber();
                // NOTE: Do NOT re-query ReplyButton(root, site) after Invoke() because
                // ChatGPT/Gemini rename "Copy" -> "Copied" right after a successful copy!
                if(before==after || !BelongsToApp(Pid(GetClipboardOwner()),Pid(source)) ||
                   GetForegroundWindow()!=source || ContextKey(source,site)!=chat ||
                   StopVisible(root) || !root.Equals(ChatRoot(Root(source,site),site)))
                    throw new Exception("Select or copy reply");
                string answer=ReadClipboard(after);
                IgnoreClipboard();
                return CheckedReply(site,answer);
            }
            if(status!=null) status(busy?"Still generating…":"Reading reply…");
            await Task.Delay(r.PollMs);
        }
    }
    // Hybrid OCR capture over an explicit rectangle or auto-detected reply region.
    // Revalidates source window & chat key; never bypasses Bridge.Guard.
    public static async Task<CaptureOutcome> CaptureOcrAsync(
        IntPtr source,
        string site,
        System.Drawing.Rectangle region,
        bool manualRegion,
        CancellationToken ct,
        Action<string> status) {
        var r = Rules();
        var chat = ContextKey(source, site);
        if (chat == null) throw new Exception("Source changed. Nothing shared.");
        if (region.IsEmpty || ScreenCapture.ClampToVirtualScreen(region)!=region || !ScreenCapture.WindowBounds(source).Contains(region)) {
            return new CaptureOutcome {
                NeedsManualRegion = true,
                Message = "Select or copy reply"
            };
        }
        if (status != null) status("Reading screen…");
        OcrOutput winOut;
        OcrOutput tessOut = null;
        using (var bmp = ScreenCapture.CaptureRegion(region)) {
            ct.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != source || ContextKey(source, site) != chat)
                throw new Exception("Source changed. Nothing shared.");
            winOut = await WinOcrEngine.RecognizeAsync(bmp, r.OcrScale, ct).ConfigureAwait(false);
            if (status != null) status("Checking text…");
            var firstCheck = OcrValidator.Evaluate(site, winOut, null, r);
            if (firstCheck.NeedsTesseract && TesseractAdapter.IsAvailable && !ct.IsCancellationRequested) {
                var prof = OcrRegionProfile.For(site);
                int psm = r.TesseractPsm > 0 ? r.TesseractPsm : prof.DefaultPsm;
                tessOut = await TesseractAdapter.RecognizeAsync(bmp, psm, r.TesseractTimeoutMs, ct).ConfigureAwait(false);
            }
        }
        if (GetForegroundWindow() != source || ContextKey(source, site) != chat)
            throw new Exception("Source changed. Nothing shared.");

        var vr = OcrValidator.Evaluate(site, winOut, tessOut, r);
        if (!vr.CanSend) {
            return new CaptureOutcome {
                UsedOcr = true,
                NeedsManualRegion = vr.NeedsManualRegion,
                Validation = vr,
                Message = vr.Reason
            };
        }
        ct.ThrowIfCancellationRequested();
        Guard(vr.CleanText);
        if (!manualRegion) vr.CleanText=CheckedReply(site,vr.CleanText);
        string srcKind = (winOut != null && winOut.Ok && tessOut != null && tessOut.Ok) ? "HybridOcr"
            : (winOut != null && winOut.Ok) ? "WindowsOcr" : "Tesseract";
        return new CaptureOutcome {
            Text = vr.CleanText,
            UsedOcr = true,
            NeedsManualRegion = false,
            SourceKind = srcKind,
            Validation = vr,
            Message = vr.Reason
        };
    }
    // Independent OCR fallback: prefer an isolated LatestBlock when available,
    // otherwise fall back to a bounded reply region (doc minus sidebar, composer,
    // and overlay bar) so OCR works even when LatestBlock returns null.
    static async Task<CaptureOutcome> CaptureBlock(IntPtr source,string site,System.Drawing.Rectangle overlay,CancellationToken ct,Action<string> status) {
        var root=Root(source,site);
        var doc=ChatRoot(root,site);
        if(doc==null || StopVisible(doc)) throw new Exception("Still generating. Nothing sent.");
        var block=LatestBlock(doc,site);
        var bounds=ReplyRegion.SafeElementRect(block);
        var visible=ReplyRegion.SafeElementRect(doc);
        if(block!=null && OcrBoundsSafe(bounds,visible,overlay)){
            var result=await CaptureOcrAsync(source,site,bounds,false,ct,status);
            var current=ChatRoot(Root(source,site),site);
            if(!doc.Equals(current) || StopVisible(current) || !block.Equals(LatestBlock(current,site))
                || ReplyRegion.SafeElementRect(block)!=bounds) throw new Exception("Reply changed. Nothing sent.");
            return result;
        }
        // Alternative bounded geometry region (excludes sidebar, composer, overlay).
        var win=ScreenCapture.WindowBounds(source);
        var edRect=ReplyRegion.SafeElementRect(Editor(root,site));
        var fallbackRect=ReplyRegion.ComputeRegion(win,visible,edRect,System.Drawing.Rectangle.Empty,overlay,OcrRegionProfile.For(site));
        if(fallbackRect.IsEmpty) return new CaptureOutcome { Message="Select or copy reply" };
        return await CaptureOcrAsync(source,site,fallbackRect,false,ct,status);
    }
    internal static bool OcrBoundsSafe(System.Drawing.Rectangle block,System.Drawing.Rectangle doc,System.Drawing.Rectangle overlay){
        return block.Width>=80 && block.Height>=16 && doc.Contains(block) && !overlay.IntersectsWith(block);
    }
    public static async Task<CaptureOutcome> CaptureSmartAsync(
        IntPtr source,
        string site,
        string mode,
        System.Drawing.Rectangle overlayBounds,
        CancellationToken ct,
        Action<string> status) {
        if (mode == "Screen OCR") {
            return await CaptureBlock(source,site,overlayBounds,ct,status);
        }
        bool fallbackToOcr = false;
        try {
            string text = await Capture(source, site, mode, status);
            return new CaptureOutcome { Text = text, UsedOcr = false, SourceKind = mode };
        } catch (ReplyUnavailableException) {
            // Only fall back to OCR in Auto mode when native extraction is simply unavailable.
            // Never bypass Guard failures, source changes, streaming, or draft conflicts.
            if (mode != "Auto" || !Rules().OcrEnabled) throw;
            fallbackToOcr = true;
        }
        if (fallbackToOcr) {
            if (status != null) status("Reading screen…");
            return await CaptureBlock(source,site,overlayBounds,ct,status);
        }
        throw new ReplyUnavailableException(SmartExtract.ConfidenceMessage);
    }
    static IEnumerable<IntPtr> Windows(string name) {
        string procName = name;
        var sp = Spec(name);
        if (sp != null && !String.IsNullOrEmpty(sp.ProcessName)) procName = sp.ProcessName;
        foreach(var p in Process.GetProcessesByName(procName)) {
            IntPtr hwnd=IntPtr.Zero;
            using(p) {try { hwnd=p.MainWindowHandle; } catch {}}
            if(hwnd!=IntPtr.Zero && (name=="chrome" ? Program(hwnd)=="chrome" : Program(hwnd)==name)) yield return hwnd;
        }
    }
    static E BrowserTab(IntPtr hwnd,string name,bool requireUnique=false) {
        var sp = Spec(name);
        string tabLabel = sp != null && !String.IsNullOrEmpty(sp.TabName) ? sp.TabName : name;
        E strip=E.FromHandle(hwnd).FindFirst(TreeScope.Descendants,
            new AndCondition(Type(C.Tab),new PropertyCondition(E.ClassNameProperty,"TabContainer")));
        var matches=Find(strip,Type(C.TabItem)).Where(t=>
            Regex.IsMatch(t.Current.Name,@"\b"+Regex.Escape(tabLabel)+@"\b",RegexOptions.IgnoreCase)).ToArray();
        if(requireUnique && matches.Length>1) throw new Exception("Keep one "+tabLabel+" tab open.");
        return matches.FirstOrDefault();
    }
    public static void Activate(string site,bool allowLaunch=true) {
        var sp = Spec(site);
        if(Web(site)) {
            foreach(IntPtr hwnd in Windows("chrome")) {
                var tab=BrowserTab(hwnd,site,true);
                if(tab==null && Identify(hwnd)!=site) continue;
                if(IsIconic(hwnd)) ShowWindow(hwnd,9);
                SetForegroundWindow(hwnd);
                if(tab!=null) ((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                return;
            }
            if(!allowLaunch) throw new Exception("Open "+site+" first.");
            Process.Start(Chrome, sp != null && !String.IsNullOrEmpty(sp.LaunchUrl) ? sp.LaunchUrl : "https://chat.deepseek.com/");
        } else {
            var hwnd=Windows(site).FirstOrDefault();
            if(hwnd!=IntPtr.Zero) {
                if(IsIconic(hwnd)) ShowWindow(hwnd,9);
                SetForegroundWindow(hwnd);
            } else if(!allowLaunch) throw new Exception("Open "+site+" first.");
            else if(site=="ChatGPT") Process.Start("explorer.exe",@"shell:AppsFolder\OpenAI.Codex_2p2nqsd0c76g0!App");
            else if(site=="Claude") Process.Start("explorer.exe",@"shell:AppsFolder\Claude_pzs8sxrjxfjjc!Claude");
            else Process.Start(DesktopPath(site));
        }
    }
    static bool StillFocused(IntPtr hwnd,string site,E editor,uint stamp){
        return stamp==GetClipboardSequenceNumber() && GetForegroundWindow()==hwnd &&
            Control.ModifierKeys==Keys.None && Identify(hwnd)==site &&
            editor.Current.IsEnabled && !editor.Current.IsOffscreen &&
            editor.Current.HasKeyboardFocus && GetForegroundWindow()==hwnd;
    }
    // Pin the local composer before capture when available. Returns null if not
    // pinnable so capture can still complete cleanly and fallback runs at delivery.
    internal sealed class DevinTarget {
        internal IntPtr Window;
        internal E Editor, Parent, Document;
        internal ValuePattern Writer;
    }
    public static DevinTarget PinDevin(string site){
        if(site!="Devin") return null;
        try {
            var windows=Windows("Devin").Distinct().Take(2).ToArray();
            if(windows.Length!=1) return null;
            var hwnd=windows[0];
            var editor=Editor(Root(hwnd,site),site);
            object value;
            if(editor==null || !editor.TryGetCurrentPattern(ValuePattern.Pattern,out value) || ((ValuePattern)value).Current.IsReadOnly)
                return null;
            var doc=DocumentOf(editor);
            var parent=walk.GetParent(editor);
            if(doc==null || parent==null || StopVisible(doc)) return null;
            if(EditorText(editor,site)!="") return null;
            return new DevinTarget{Window=hwnd,Editor=editor,Parent=parent,Document=doc,Writer=(ValuePattern)value};
        } catch { return null; }
    }
    static E DevinButton(DevinTarget target){
        var buttons=Find(target.Parent,new AndCondition(Type(C.Button),new PropertyCondition(E.NameProperty,"Send")));
        return buttons.Length==1 && !buttons[0].Current.IsOffscreen ? buttons[0] : null;
    }
    static E FindSubmitButton(E editor){
        if(editor==null) return null;
        var parent=walk.GetParent(editor);
        for(int up=0;up<2 && parent!=null;up++,parent=walk.GetParent(parent)){
            var btns=Find(parent,new AndCondition(Type(C.Button),new OrCondition(
                new PropertyCondition(E.NameProperty,"Send",PropertyConditionFlags.IgnoreCase),
                new PropertyCondition(E.NameProperty,"Send message",PropertyConditionFlags.IgnoreCase),
                new PropertyCondition(E.NameProperty,"Submit",PropertyConditionFlags.IgnoreCase))))
                .Where(b=>!b.Current.IsOffscreen && b.Current.IsEnabled).ToArray();
            if(btns.Length==1) return btns[0];
        }
        return null;
    }
    static async Task<string> TryDevinBackground(DevinTarget t,string text,Action<string> status,CancellationToken ct){
        if(t==null || DevinButton(t)==null) return null; // fall back to foreground
        var watch=Stopwatch.StartNew();
        bool started=false, invoked=false;
        try {
            Func<bool> same=()=>!ct.IsCancellationRequested && (invoked || watch.ElapsedMilliseconds<5000) && Identify(t.Window)=="Devin"
                && t.Editor.Current.IsEnabled && !t.Editor.Current.IsOffscreen
                && t.Parent.Equals(walk.GetParent(t.Editor)) && t.Document.Equals(DocumentOf(t.Editor));
            if(!same() || StopVisible(t.Document) || EditorText(t.Editor,"Devin")!="") return null;
            started=true;
            t.Writer.SetValue(text);
            if(status!=null) status("Checking…");
            // Slate/React editors may ignore UIA SetValue and keep Send disabled.
            // Wait up to 700ms for BOTH full text match AND enabled Send button.
            bool readyToSend=false;
            for(int i=0;i<10;i++){
                await Task.Delay(70,ct).ConfigureAwait(false);
                if(!same()) return null;
                var btn=DevinButton(t);
                if(btn!=null && btn.Current.IsEnabled && Transfer.Matches(EditorText(t.Editor,"Devin"),text)){
                    readyToSend=true;
                    break;
                }
            }
            if(!readyToSend){
                // Slate did NOT sync internal state. Clear only our unsubmitted text if
                // it matches exactly, then tell caller to use foreground paste fallback.
                try {
                    if(same() && Transfer.Matches(EditorText(t.Editor,"Devin"),text))
                        t.Writer.SetValue("");
                } catch {}
                return null;
            }
            var send=DevinButton(t);
            object pattern;
            if(send==null || !send.Current.IsEnabled || !send.TryGetCurrentPattern(InvokePattern.Pattern,out pattern)
                || StopVisible(t.Document) || !same() || !Transfer.Matches(EditorText(t.Editor,"Devin"),text))
                return null;
            invoked=true;
            ((InvokePattern)pattern).Invoke();
            for(int j=0;j<12;j++){
                await Task.Delay(180,ct).ConfigureAwait(false);
                if(EditorText(t.Editor,"Devin")=="") return "Submitted in Devin. [DevinBG]";
            }
            return "Check destination • sent once [DevinBG]";
        } catch {
            if(invoked) return "Check destination • no retry [DevinBG]";
            if(started){
                try { if(Transfer.Matches(EditorText(t.Editor,"Devin"),text)) t.Writer.SetValue(""); } catch {}
            }
            return null; // safe fallback before any Invoke occurred
        }
    }
    public static async Task<string> Deliver(string site,string text,Action<string> status,DevinTarget target,CancellationToken ct,bool backgroundPreferred=true,IntPtr restoreHwnd=default(IntPtr),bool allowForegroundFallback=true) {
        Guard(text);
        text=Theme.NormalizeNewlines(text);
        exportStamp=0;
        // 1. Optional background path for Devin Local (falls back cleanly if Slate ignores SetValue).
        if(site=="Devin" && backgroundPreferred){
            if(target!=null){
                string bgResult=await TryDevinBackground(target,text,status,ct);
                if(bgResult!=null) return bgResult;
            }
            if(!allowForegroundFallback) return "Open a Devin chat";
            if(target==null){
                var liveTarget=PinDevin(site);
                if(liveTarget!=null){
                    string bgResult=await TryDevinBackground(liveTarget,text,status,ct);
                    if(bgResult!=null) return bgResult;
                }
            }
        }
        // Never touch clipboard or focus if a desktop destination is not even open.
        if(!Web(site) && !Windows(site).Any()) return "Open "+site;
        if(!allowForegroundFallback && site=="Devin") return "Open a Devin chat";
        // 2. CDP transport when configured and live.
        var cdp=Cdp.For(site,Rules());
        if(cdp!=null){
            try {
                return await cdp.Deliver(text,status);
            } catch(Exception ex) {
                if(status!=null) status("Checking…");
                GC.KeepAlive(ex);
            }
        }
        // 3. Verified clipboard + foreground compatibility delivery (restores source window when safe).
        Clipboard.SetText(text);
        uint stamp=GetClipboardSequenceNumber();
        if(ReadClipboard(stamp)!=text) return "Clipboard changed. Not sent. [clipboard]";
        if(!await WaitModifiersReleasedAsync(650,ct))
            return "Release keys and try again. [keys]";
        Activate(site,false);
        for(int attempt=0;attempt<18;attempt++) {
            await Task.Delay(attempt<4?60:180,ct);
            var hwnd=GetForegroundWindow();
            if(Identify(hwnd)!=site) continue;
            var destination=ContextKey(hwnd,site);
            if(destination==null) continue;
            E editor=Editor(Root(hwnd,site),site);
            if(editor==null) continue;
            var current=EditorText(editor,site);
            if(current==null) break;
            if(StopVisible(DocumentOf(editor))) return "Still generating. Not sent.";
            if(current!="") return Transfer.UnsentDraft+" Message copied. [UIA]";
            if(GetForegroundWindow()!=hwnd || Identify(hwnd)!=site) break;
            editor.SetFocus();
            await Task.Delay(100,ct);
            string outcome=await Transfer.Submit(site,text,()=>StillFocused(hwnd,site,editor,stamp) && ContextKey(hwnd,site)==destination,
                ()=>EditorText(editor,site),()=>SendKeys.SendWait("^v"),
                ()=>{
                    var btn=FindSubmitButton(editor);
                    object pat;
                    if(btn!=null && btn.Current.IsEnabled && btn.TryGetCurrentPattern(InvokePattern.Pattern,out pat)){
                        ((InvokePattern)pat).Invoke();
                    } else {
                        SendKeys.SendWait("{ENTER}");
                    }
                },ms=>Task.Delay(ms,ct),status);
            if(outcome==Transfer.Incomplete) exportStamp=stamp;
            if(outcome.StartsWith("Submitted ",StringComparison.Ordinal) && restoreHwnd!=IntPtr.Zero && restoreHwnd!=hwnd){
                try { SetForegroundWindow(restoreHwnd); } catch {}
            }
            return outcome+" [UIA]";
        }
        return (site=="Antigravity" || site=="Claude")?"Connection unavailable — open with accessibility or copy [UIA]":"Open "+site+" [clipboard]";
    }
    internal sealed class AppStatusSnapshot {
        public string Site = "";
        public bool Open;
        public bool ChatDetected;
        public bool ComposerDetected;
        public bool ReplyAvailable;
        public bool Busy;
        public bool BackgroundSupported;
        public string Detail = "";
    }
    public static AppStatusSnapshot InspectApp(string site){
        var s=new AppStatusSnapshot{Site=site,BackgroundSupported=(site=="Devin")};
        try {
            if(Web(site)){
                foreach(var hwnd in Windows("chrome")){
                    var tab=BrowserTab(hwnd,site);
                    if(tab!=null || Identify(hwnd)==site){
                        s.Open=true;
                        if(Identify(hwnd)==site){
                            s.ChatDetected=true;
                            var root=Root(hwnd,site);
                            s.ComposerDetected=Editor(root,site)!=null;
                            var doc=ChatRoot(root,site);
                            s.Busy=doc!=null && StopVisible(doc);
                            s.ReplyAvailable=doc!=null && !s.Busy && (LatestBlock(doc,site)!=null || ReplyButton(doc,site)!=null);
                        } else {
                            s.Detail="Tab open (background)";
                        }
                        break;
                    }
                }
            } else {
                var hwnd=Windows(site).FirstOrDefault();
                if(hwnd!=IntPtr.Zero){
                    s.Open=true;
                    s.ChatDetected=true;
                    var root=Root(hwnd,site);
                    s.ComposerDetected=Editor(root,site)!=null;
                    var doc=ChatRoot(root,site);
                    s.Busy=doc!=null && StopVisible(doc);
                    s.ReplyAvailable=doc!=null && !s.Busy && (LatestBlock(doc,site)!=null || ReplyButton(doc,site)!=null);
                }
            }
            if(String.IsNullOrEmpty(s.Detail)){
                if(s.Open && !s.Busy && !s.ReplyAvailable && !s.ComposerDetected && !Web(site)){
                    s.Detail="OCR ready (accessibility off)";
                } else {
                    s.Detail=!s.Open?"Closed":s.Busy?(site.StartsWith("Claude")?"Claude is still writing":"Generating…"):s.ReplyAvailable?"Reply ready":s.ComposerDetected?"Composer ready":"Chat not detected";
                }
            }
        } catch(Exception ex) { s.Detail=ex.Message; }
        return s;
    }
    public static string Diagnose(bool compareBrowserCopy=false) {
        var rows=new List<string>();
        foreach(string p in new[]{"chrome","ChatGPT","Claude","Devin","Antigravity"}) {
            foreach(var hwnd in Windows(p)) {
                string site=Identify(hwnd);
                if(p=="chrome") foreach(string web in Names.Where(Web))
                    rows.Add(web+" tab="+(BrowserTab(hwnd,web)!=null));
                if(site==null) continue;
                E root=Root(hwnd,site);
                var composer=Editor(root,site);
                root=ChatRoot(root,site);
                var block=LatestBlock(root,site);
                string verified="";
                bool busy=StopVisible(root);
                if(block!=null && !busy) try {verified=CheckedReply(site,RangeText(block));} catch {}
                var bounds=BrowserBar(hwnd,site);
                string evidence=Web(site)?" browserBar="+!bounds.IsEmpty:"";
                if(compareBrowserCopy && site=="DeepSeek" && verified!="" &&
                   GetForegroundWindow()==hwnd && Pid(GetClipboardOwner())==Pid(hwnd)){
                    try{
                        var clipboard=ReadClipboard(GetClipboardSequenceNumber());
                        evidence+=" matchesBrowserCopy="+Transfer.Matches(clipboard,verified);
                    } catch {evidence+=" copyUnavailable";}
                }
                rows.Add(site+" composer="+(composer!=null)+" busy="+busy+
                    " verifiedRange="+(verified.Length>0)+" chars="+verified.Length+" copyControl="+(ReplyButton(root,site)!=null)+evidence);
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
        foreach(string proc in new[]{"chrome","ChatGPT","Claude","Devin","Antigravity"}){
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
        if(Site("https://app.devin.ai/chat")!="Devin Web" || Site("https://app.devin.ai.example.org")!=null || Site("chat.deepseek.com/a")!="DeepSeek" || Site("https://gemini.google.com/app")!="Gemini" ||
           Site("https://gemini.google.com.example.org")== "Gemini" || Site("http://chat.deepseek.com")!=null ||
           Site("https://chatgpt.com/c/1")!="ChatGPT Web" || Site("https://chat.openai.com/c/1")!="ChatGPT Web" || Site("https://chatgpt.com.example.org")!=null ||
           Site("https://claude.ai/chat/1")!="Claude Web" || Site("https://claude.ai/project/abc")!="Claude Web" ||
           Site("https://claude.ai.example.org")!=null || Site("http://claude.ai/chat/1")!=null)
            throw new Exception("Origin check");
        bool blocked=false;
        try {Guard("api_key=example");} catch {blocked=true;}
        if(!blocked) throw new Exception("Credential check");
    }
}
