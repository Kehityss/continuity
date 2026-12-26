using System;
using System.IO;
using System.Threading.Tasks;
using System.Linq;
using System.Collections.Generic;

// In-memory editors. No clipboard writes, keystrokes, real chat data or accounts.
internal static class TransferChecks {
    static int passed;
    static void Assert(bool condition,string name){
        if(!condition) throw new Exception("Failed: "+name);
        passed++;
    }
    static RawNode MkNode(string role,string name,string value,params RawNode[] kids){
        var n=new RawNode{Role=role,Name=name,Value=value};
        if(kids!=null) n.Children.AddRange(kids);
        return n;
    }
    static string Source(string mode,string selection,string copy,string draft){
        return Transfer.Choose(mode,()=>selection,()=>copy,()=>draft,
            ()=>Task.FromResult("answer"),s=>{}).GetAwaiter().GetResult();
    }
    sealed class Composer {
        internal string input="";
        internal int pastes, enters, polls;
        internal bool verified=true;
        internal string Run(string text, string paste, Action<Composer> tick=null, bool unconfirmed=false) {
            return Transfer.Submit("Test",text,()=>verified,()=>input,()=>{
                pastes++; input=paste;
            },()=>{
                enters++;
                if(!unconfirmed) input="";
            },delay=>{
                polls++;
                if(tick!=null) tick(this);
                return Task.FromResult(0);
            },s=>{}).GetAwaiter().GetResult();
        }
    }
    public static void Main(){
        Bridge.Test();
        const string tip="\ufeff\nTip: Hide or show the sidebar (\nCtrl\nB\n)";
        Assert(Bridge.CleanEditor(tip,"Devin")=="","Devin placeholder");
        Assert(Bridge.CleanEditor("\n","ChatGPT")=="" && Bridge.CleanEditor("\r\n","ChatGPT")=="","ChatGPT empty paragraph");
        Assert(Bridge.CleanEditor("draft\n","ChatGPT")=="draft\n","ChatGPT real draft preserved");
        Assert(Bridge.CleanEditor("\n\n","ChatGPT")=="\n\n","ChatGPT extra blank lines preserved");
        Assert(Bridge.CleanEditor("\n","Devin Web")=="","Devin Web placeholder still empty");
        Assert(Bridge.CleanEditor("\n","Antigravity")=="\n","ChatGPT fix limited to desktop composer");
        Assert(Bridge.CleanEditor("real draft","Devin")=="real draft","draft retained");
        Assert(Bridge.CleanEditor(@"\","Devin")==@"\","literal slash retained");
        Assert(Bridge.Explanation(tip)=="","tip rejected");
        Assert(Bridge.Explanation("Fixed the issue.\n~~~diff\nnoise\n~~~\nTests passed.")=="Fixed the issue.\nTests passed.","skip diff");
        Assert(Bridge.Explanation("Thinking...\nwork in progress")=="","unfinished");
        Assert(Bridge.CopyIndex("Antigravity",new[]{"Copy","Good response","Copy"})<0,"newer prompt");
        Assert(Bridge.CopyIndex("Antigravity",new[]{"Copy","Good response"})==0,"Antigravity feedback");
        Assert(Bridge.CopyIndex("Antigravity",new[]{"More actions","Copy","Copy","Good response","Bad response"})==2,"Antigravity current feedback row");
        Assert(Bridge.CopyIndex("Antigravity",new[]{"Copy","Good response","Bad response","Copy","Copy","Good response","Bad response"})==4,"latest Antigravity response");
        Assert(Bridge.CopyIndex("Antigravity",new[]{"Copy","Good response","Bad response","Copy"})<0,"later Antigravity prompt");
        Assert(Bridge.CopyIndex("Antigravity",new[]{"Copy","Good response","Bad response","Stop"})<0,"Antigravity still generating");
        Assert(Bridge.CopyIndex("Gemini",new[]{"Good response","Copy","Copy prompt"})<0,"new Gemini prompt");
        Assert(Bridge.CopyIndex("ChatGPT",new[]{"Copy","Read aloud"})==0,"ChatGPT response");
        Assert(Bridge.CopyIndex("ChatGPT Web",new[]{"Copy","Read aloud"})==0,"ChatGPT Web response");
        Assert(Bridge.Web("ChatGPT Web") && !Bridge.Web("ChatGPT"),"ChatGPT Web vs desktop");
        Assert(Bridge.ChatKey("ChatGPT Web","chatgpt.com/c/abc")=="ChatGPT Web|chatgpt.com/c/abc","ChatGPT Web chat key");
        Assert(Bridge.ChatKey("ChatGPT Web","chat.openai.com/c/abc")=="ChatGPT Web|chat.openai.com/c/abc","OpenAI Web chat key");
        Assert(Bridge.ChatKey("ChatGPT Web","chatgpt.com.example.org/c/abc")==null,"reject spoofed ChatGPT host");
        Assert(Bridge.CopyIndex("Devin",new[]{"Copy","Good response"})<0,"no unscoped Devin copy");
        Assert(Bridge.CopyIndex("Devin Web",new[]{"Copy response"})==0,"Devin web action");
        Assert(Source("Auto","selected","copied","draft")=="selected","selection priority");
        Assert(Source("Auto",null,"copied","draft")=="copied","copy priority");
        Assert(Source("Auto",null,null,"draft")=="answer","Auto skips placeholder and draft");
        Assert(Source("Auto",null,null,null)=="answer","reply fallback");
        Assert(Source("Clipboard","selection","copy","draft")=="copy","clipboard override");
        Assert(Source("Reply","selected","copy","draft")=="answer","explicit reply");
        Assert(Source("Prompt","selected","copy","draft")=="draft","explicit draft");
        Assert(Source("Selection","  indented\n","copy","draft")=="  indented\n","exact selected text");
        bool blocked=false;
        try{Source("Selection",null,"copy","draft");}catch{blocked=true;}
        Assert(blocked,"missing selection fails closed");
        var state=new RecentCopy();
        IntPtr source=(IntPtr)42;
        var visible=new OverlayVisibility();
        Assert(!visible.ShouldShow(source,null),"hidden outside chat apps");
        Assert(visible.ShouldShow(source,"Devin"),"auto on in Devin");
        visible.CloseVisit(source,"Devin");
        Assert(!visible.ShouldShow(source,"Devin"),"close hides current visit");
        Assert(visible.ShouldShow(source,"Gemini"),"switch opens other chat");
        Assert(!visible.ShouldShow(source,"Devin"),"returning to closed chat keeps it hidden");
        visible.Toggle();
        Assert(!visible.ShouldShow(source,"ChatGPT"),"manual off overrides automatic detection");
        visible.Toggle();
        Assert(visible.ShouldShow(source,"ChatGPT"),"manual enable resumes detection");
        visible.CloseVisit(source,"Gemini");
        visible.Enable();
        Assert(visible.ShouldShow(source,"Gemini"),"Enable clears dismissed visit");
        visible.Disable();
        Assert(!visible.ShouldShow(source,"Gemini"),"Disable hides overlay");
        var firstChat=Bridge.ChatKey("Gemini","gemini.google.com/app/one");
        var secondChat=Bridge.ChatKey("Gemini","gemini.google.com/app/two");
        Assert(firstChat!=null && secondChat!=null && firstChat!=secondChat,"same site separate conversations");
        Assert(Bridge.ChatKey("Gemini","gemini.google.com.example.org/app")==null,"reject unrelated address");
        state.Forget(10);
        state.Observe(11,source,firstChat,true,100);
        Assert(state.Ready(11,source,firstChat,110),"copy in current conversation");
        state.Observe(11,source,secondChat,true,120);
        Assert(!state.Ready(11,source,secondChat,121),"same site clipboard cannot follow a different conversation");
        Assert(!state.Ready(11,source,firstChat,122),"switching back does not revive old copy");
        state.Forget(1);
        state.Observe(1,source,"ChatGPT",true,0);
        Assert(!state.Ready(1,source,"ChatGPT",0),"preexisting clipboard");
        state.Observe(2,source,"ChatGPT",true,1);
        Assert(state.Ready(2,source,"ChatGPT",100),"fresh clipboard");
        Assert(!state.Ready(2,source,"ChatGPT",121000),"expired clipboard");
        state.Observe(2,source,"Devin",true,2);
        Assert(!state.Ready(2,source,"ChatGPT",3),"changed chat");
        state.Observe(3,source,"Devin",false,4);
        Assert(!state.Ready(3,source,"Devin",5),"foreign clipboard");
        state.Forget(4);
        Assert(!state.Ready(4,source,"Devin",6),"self copy");
        foreach(int size in new[]{49999,50000,50001,100000,1000000,5000000}) {
            var text=new string('a',size)+"🌿 हिंदी\n  def example():\n    return 12\n";
            var ok=new Composer();
            ok.Run(text,text.Replace("\n","\r\n"));
            Assert(ok.enters==1 && ok.pastes==1,"full text "+size);
            var partial=new Composer();
            partial.Run(text,text.Substring(0,size-1));
            Assert(partial.enters==0 && partial.pastes==1,"incomplete paste "+size);
        }
        var draft=new Composer{input="existing"};
        draft.Run("new","new");
        Assert(draft.pastes==0 && draft.enters==0 && draft.input=="existing","draft preserved");
        var missing=new Composer{input=null};
        missing.Run("new","new");
        Assert(missing.pastes==0 && missing.enters==0,"unreadable draft");
        var changed=new Composer();
        changed.Run("real","real",c=>{if(c.polls==2)c.input="real+";});
        Assert(changed.enters==0,"late editor change");
        var focus=new Composer();
        focus.Run("x","x",c=>c.verified=false);
        Assert(focus.enters==0,"focus/clipboard change");
        var slow=new Composer();
        slow.Run("all","a",c=>{if(c.polls==9)c.input="all";});
        Assert(slow.enters==1 && slow.pastes==1,"slow editor");
        var uncertain=new Composer();
        uncertain.Run("x","x",null,true);
        Assert(uncertain.enters==1 && uncertain.pastes==1,"no duplicate Enter");
        foreach(string text in new[]{"","  ","a\0b","token=example","api_key=example"}) {
            var denied=new Composer(); blocked=false;
            try{denied.Run(text,text);}catch{blocked=true;}
            Assert(blocked && denied.enters==0 && denied.pastes==0,"unsafe or empty input");
        }

        // ---- smart extraction checks (pure logic, no UIA) ----
        var rules=ExtractionRules.Default;
        string longText=new string('x',60);
        Func<string,string,string,string,ReplyCandidate> candK=(n,c,k,t)=>
            new ReplyCandidate{Name=n,ClassName=c,Kind=k,Text=t};

        // completion tracker: not-started / streaming / completed / timeout
        var ct=new CompletionTracker(30000,2);
        Assert(ct.Observe(false,"",0)==CompletionState.Waiting,"empty signal waits");
        Assert(ct.Observe(true,"x",500)==CompletionState.Waiting,"stop visible waits");
        Assert(ct.Observe(false,"",1000)==CompletionState.Waiting,"empty after stop waits");
        ct=new CompletionTracker(30000,2);
        ct.Observe(false,"reply text here",0);
        Assert(ct.Observe(false,"reply text here",500)==CompletionState.Waiting,"one stable poll not enough");
        Assert(ct.Observe(false,"reply text here",1000)==CompletionState.Done,"stable signal done");
        ct=new CompletionTracker(30000,2);
        ct.Observe(false,"a",0);ct.Observe(false,"ab",500);ct.Observe(false,"abc",1000);
        Assert(ct.Observe(false,"abcd",1500)==CompletionState.Waiting,"changing text waits");
        ct=new CompletionTracker(30000,2);
        ct.Observe(true,"x",0);
        ct.Observe(false,"final answer text",500);
        ct.Observe(false,"final answer text",1000);
        Assert(ct.Observe(false,"final answer text",1500)==CompletionState.Waiting,"post-stop settle");
        Assert(ct.Observe(false,"final answer text",2000)==CompletionState.Done,"post-stop done");
        ct=new CompletionTracker(1000,2);
        ct.Observe(false,"",0);
        Assert(ct.Observe(false,"",2000)==CompletionState.Timeout,"completion timeout");

        // ignore filtering: thinking + tool log + final answer
        var cands=new List<ReplyCandidate>{
            candK("Thought","think-block","","Let me think "+longText),
            candK("Exec","tool-log","","Running command "+longText),
            candK("Reply","ds-message","ds-message",longText)
        };
        var res=SmartExtract.Pick("DeepSeek",cands,rules);
        Assert(res.Ok && res.Text==longText,"final answer picked over chrome");
        Assert(res.Filtered.Count>=2,"intermediate blocks filtered");

        res=SmartExtract.Pick("DeepSeek",new List<ReplyCandidate>{
            candK("R","ds-message","ds-message","The filter excludes thinking/tool panels from the final text.")},rules);
        Assert(res.Ok,"ordinary final sentence mentioning thinking is allowed");
        res=SmartExtract.Pick("DeepSeek",new List<ReplyCandidate>{
            candK("R","ds-message","ds-message","Thinking... still constructing the answer.")},rules);
        Assert(!res.Ok,"literal pending indicator remains blocked");
        Assert(Bridge.Explanation("\ufffc\nFixed the issue and tested the change.\n\ufffc")=="Fixed the issue and tested the change.","remove accessibility object markers");
        // confidence failures
        res=SmartExtract.Pick("DeepSeek",new List<ReplyCandidate>{
            candK("R","ds-message","ds-message","Let me think step by step "+longText)},rules);
        Assert(!res.Ok && res.Error=="intermediate-markers","marker abort");
        res=SmartExtract.Pick("DeepSeek",new List<ReplyCandidate>{
            candK("R","ds-message","ds-message","short")},rules);
        Assert(!res.Ok && res.Error=="too-short","short abort");
        res=SmartExtract.Pick("DeepSeek",new List<ReplyCandidate>{
            candK("R","ds-message","ds-message","")},rules);
        Assert(!res.Ok && res.Error=="empty","empty abort");
        res=SmartExtract.Pick("ChatGPT",new List<ReplyCandidate>{
            candK("A","msg","","aaa"+longText),candK("B","msg","","bbb"+longText)},rules);
        Assert(!res.Ok && res.Error=="multiple-candidates","ambiguous abort");
        res=SmartExtract.Pick("ChatGPT",new List<ReplyCandidate>{
            candK("copy","btn","clipboard-copy",longText)},rules);
        Assert(res.Ok,"single candidate passes");

        // config load: example json parses; missing app -> defaults; missing file -> defaults
        string jpath=Path.Combine(Path.GetTempPath(),"aicont-rules-test.json");
        File.WriteAllText(jpath,
            "{\"defaults\":{\"min_chars\":5},\"apps\":{\"TestApp\":{\"final_answer_patterns\":[\"final\"]}}}");
        var loaded=ExtractionRules.Load(jpath);
        File.Delete(jpath);
        Assert(loaded.MinChars==5,"config min_chars parsed");
        Assert(loaded.For("TestApp")!=null,"config app entry parsed");
        Assert(loaded.For("NoSuchApp")==null,"missing app falls back");
        Assert(ExtractionRules.Load(jpath).MinChars==20,"missing file -> defaults");
        res=SmartExtract.Pick("TestApp",new List<ReplyCandidate>{
            candK("x","other","","ccc"+longText),
            candK("y","final-block","","ddd"+longText)},loaded);
        Assert(res.Ok && res.Picked.Contains("final-block"),"app final pattern wins");

        // ---- snapshot -> ref -> generation checks (in-memory fakes) ----
        var tree=MkNode("Window","chat","",
            MkNode("Group","thread","",
                MkNode("Text","user msg",""),
                MkNode("Group","answer","",
                    MkNode("Text","thinking","Let me think "+longText),
                    MkNode("Button","Copy",""),
                    MkNode("Text","final","The answer is "+longText))));
        var snap1=Snapshot.Build(tree,500,7);
        Assert(snap1.Generation==7 && snap1.Nodes.Count>0,"snapshot built");
        Assert(!snap1.Partial,"full snapshot not partial");
        var r1=snap1.Nodes.First(n=>n.Name=="final").Ref;
        Assert(r1.StartsWith("w7e"),"ref embeds generation");
        SnapNode resolved; string err;
        Assert(snap1.TryResolve(r1,out resolved,out err) && resolved.Name=="final","ref resolves");
        // rebuild bumps generation -> old ref is stale, never re-resolved
        var snap2=Snapshot.Build(tree,500,8);
        Assert(snap2.Generation==8,"generation bumps on rebuild");
        Assert(!snap2.TryResolve(r1,out resolved,out err) && err=="stale_ref","stale ref rejected");
        // scoped drill-down keeps generation + parent refs valid
        var sub=MkNode("Group","answer2","",MkNode("Text","final2","new text "+longText));
        var rootRef=snap2.Nodes.First(n=>n.Name=="answer").Ref;
        Assert(snap2.Scope(sub,rootRef,out err),"scope accepted");
        Assert(snap2.Generation==8,"scope keeps generation");
        Assert(snap2.Find(rootRef)==null,"old subtree root dropped");
        var survivor=snap2.Nodes.FirstOrDefault(n=>n.Name=="user msg");
        Assert(survivor!=null,"sibling refs survive scope");
        Assert(snap2.TryResolve(survivor.Ref,out resolved,out err),"survivor ref still valid");
        var newNode=snap2.Nodes.First(n=>n.Name=="final2");
        Assert(snap2.TryResolve(newNode.Ref,out resolved,out err),"new drill ref resolves");
        // budget cut -> PARTIAL + truncation marker
        var wide=MkNode("Group","wide","",
            MkNode("Text","a","1"),MkNode("Text","b","2"),MkNode("Text","c","3"),
            MkNode("Text","d","4"),MkNode("Text","e","5"));
        var tight=Snapshot.Build(wide,3,1);
        Assert(tight.Partial,"budget cut marks PARTIAL");
        var cut=tight.Nodes.FirstOrDefault(n=>n.Truncated);
        Assert(cut!=null && cut.OmittedChildren>0,"truncated node counted");
        Assert(cut.DisplayName.Contains("truncated"),"truncation marker present");
        // empty snapshot -> confidence failure path (Pick gets no candidates)
        var emptyRes=SmartExtract.Pick("ChatGPT",new List<ReplyCandidate>(),rules);
        Assert(!emptyRes.Ok,"empty candidates abort");
        // role/name filtering drops chrome candidates
        var chrome=new List<ReplyCandidate>{
            candK("Copy","btn","uia:Button","Copy"),
            candK("Copy","x","uia:Text","Copy"),
            candK("reply","","uia:Text",longText)};
        var filt=SmartExtract.Pick("ChatGPT",chrome,ExtractionRules.Default);
        Assert(filt.Ok && filt.Text==longText,"chrome filtered, reply kept");
        Assert(filt.Filtered.Count>=2,"chrome rows reported");
        // diff: cross-generation rebuild -> everything is added+removed
        var d=snap2.Diff(snap1);
        Assert(d.Added.Count==snap2.Nodes.Count && d.Removed.Count==snap1.Nodes.Count,
            "diff reports added/removed across generations");

        // ---- v0.6 parity checks ----
        // theme resolution: registry 0 -> dark, 1 -> light, pref overrides
        Assert(Theme.FromSystem(0)==AppTheme.Dark,"system dark -> dark");
        Assert(Theme.FromSystem(1)==AppTheme.Light,"system light -> light");
        Assert(Theme.Resolve("dark",1)==AppTheme.Dark,"pref dark wins");
        Assert(Theme.Resolve("light",0)==AppTheme.Light,"pref light wins");
        Assert(Theme.Resolve("auto",0)==AppTheme.Dark,"auto follows system");
        Assert(Theme.Resolve("bogus",1)==AppTheme.Light,"bad pref -> auto");
        // newline normalization: one convention end-to-end
        Assert(Theme.NormalizeNewlines("a\r\nb\rc")=="a\nb\nc","newlines normalized");
        Assert(Transfer.Matches("a\nb","a\r\nb"),"clipboard newline round-trip");
        // paste_incomplete aborts before Enter; unsent_draft aborts before paste
        var incRun=new Composer();
        var incResult=incRun.Run("payload","partial");
        Assert(incResult.StartsWith("paste_incomplete") && incRun.enters==0 && incRun.pastes==1,
            "paste_incomplete before Enter");
        var draftRun=new Composer{input="existing draft"};
        var draftResult=draftRun.Run("new","new");
        Assert(draftResult.StartsWith("unsent_draft") && draftRun.pastes==0 && draftRun.enters==0,
            "unsent_draft before paste");
        // CDP /json/list target matching
        string list="[{\"type\":\"page\",\"url\":\"https://chatgpt.com/c/1\",\"webSocketDebuggerUrl\":\"ws://x/page1\"},"+
            "{\"type\":\"page\",\"url\":\"https://chat.deepseek.com/\",\"webSocketDebuggerUrl\":\"ws://x/ds\"},"+
            "{\"type\":\"browser\",\"url\":\"devtools://x\"}]";
        Assert(Cdp.MatchPageTarget(list,"ChatGPT")=="ws://x/page1","cdp chatgpt target");
        Assert(Cdp.MatchPageTarget(list,"DeepSeek")=="ws://x/ds","cdp deepseek target");
        Assert(Cdp.MatchPageTarget(list,"Devin")==null,"cdp miss -> null");
        Assert(Cdp.MatchPageTarget("not json","ChatGPT")==null,"cdp bad json -> null");
        Assert(Cdp.SiteOf("https://app.devin.ai/x")=="Devin","cdp site map devin");
        Assert(Cdp.SiteOf("https://chat.openai.com/c/2")=="ChatGPT","cdp site map openai");
        // missing extraction_rules.json -> safe defaults incl. cdp ports
        string missingPath=Path.Combine(Path.GetTempPath(),"aicont-no-such-rules.json");
        var def=ExtractionRules.Load(missingPath);
        Assert(def.MinChars==20,"missing rules -> min_chars default");
        Assert(def.CdpPorts!=null && def.CdpPorts.ContainsKey("ChatGPT") &&
            def.CdpPorts["ChatGPT"]==9229,"missing rules -> cdp port defaults");
        Assert(def.StablePolls>=1 && def.PollMs>=100,"completion defaults present");

        // ---- Universal relay regression checks ----
        Assert(Bridge.CopyIndex("ChatGPT",new[]{"Copy","Feedback","Read aloud","More actions"})==0,"ChatGPT Copy with trailing actions");
        Assert(Bridge.CopyIndex("ChatGPT",new[]{"Copied","Read aloud","More actions"})==0,"ChatGPT Copied state right after click");
        Assert(Bridge.CopyIndex("ChatGPT",new[]{"Copy","Read aloud","Edit message"})<0,"ChatGPT newer prompt rejected");
        Assert(Bridge.Explanation("Go to file\nShow all commands\nFind in files\nAsk Devin\nReview captured text\nFixed the real root cause cleanly.")=="Fixed the real root cause cleanly.","chrome labels stripped from Explanation");
        bool sawP2; int rem2;
        Assert(OcrValidator.FilterChrome("Go to file\nReview captured text\nClean explanation text here.",out sawP2,out rem2)=="Clean explanation text here." && !sawP2 && rem2==2,"ocr filters Review captured text");
        int selfPid=System.Diagnostics.Process.GetCurrentProcess().Id;
        Assert(Bridge.BelongsToApp(selfPid,selfPid),"BelongsToApp accepts self PID");
        Assert(!Bridge.BelongsToApp(999999,selfPid),"BelongsToApp rejects foreign PID");
        int pairCount=0;
        foreach(var sx in Bridge.Names) foreach(var sy in Bridge.Names.Where(n=>n!=sx)) {
            var p=new Pair{Left=sx,Right=sy}; p.Follow(sy);
            Assert(p.Left==sy && p.Right==sx,"pair reverse "+sx+"->"+sy);
            pairCount++;
        }
        Assert(pairCount==72,"all 72 ordered pairs verified");

        // ---- v0.7.0 Prompt Protocol, Marker Parser & Hover Gesture checks ----
        string genPrompt=PromptProtocol.Build("Universal","Devin","", "AICONT-TEST01");
        Assert(PromptProtocol.IsSetupPromptText(genPrompt),"generated prompt identified as setup prompt");
        var mpSetup=PromptProtocol.Extract(genPrompt);
        Assert(mpSetup.IsSetupPrompt && !mpSetup.Ok,"setup prompt never extracted as AI result");

        string validMarked="Here is extra intro.\nAICONTINUITY RESULT START\nSTATUS\nCompleted\n\nSUMMARY\nFixed marker extraction cleanly.\n\nNEXT ACTION\nDeploy v0.7.0.\nAICONTINUITY RESULT END\nDone.";
        var mpOk=PromptProtocol.Extract(validMarked,false);
        Assert(mpOk.FoundMarkers && mpOk.Ok && !mpOk.Extracted.Contains("AICONTINUITY RESULT START") && mpOk.Extracted.Contains("Fixed marker extraction cleanly."),"valid marker extraction strips markers");
        var mpKeep=PromptProtocol.Extract(validMarked,true);
        Assert(mpKeep.Ok && mpKeep.Extracted.StartsWith("AICONTINUITY RESULT START"),"preserve markers option keeps markers");

        Assert(!PromptProtocol.Extract("AICONTINUITY RESULT START\npartial unfinished").Ok,"missing end marker rejected");
        Assert(!PromptProtocol.Extract("tail only\nAICONTINUITY RESULT END").Ok,"missing start marker rejected");
        Assert(!PromptProtocol.Extract("AICONTINUITY RESULT START\na\nAICONTINUITY RESULT END\nAICONTINUITY RESULT START\nb\nAICONTINUITY RESULT END").Ok,"multiple marker pairs rejected");
        var mpQuoted=PromptProtocol.Extract("Example:\n> AICONTINUITY RESULT START\n> sample\n> AICONTINUITY RESULT END");
        Assert(!mpQuoted.FoundMarkers && !mpQuoted.Ok,"quoted marker example ignored");
        var mpFenced=PromptProtocol.Extract("```\nAICONTINUITY RESULT START\nfake\nAICONTINUITY RESULT END\n```");
        Assert(!mpFenced.FoundMarkers,"fenced code marker ignored");
        var mpDamaged=PromptProtocol.Extract("A1CONTINUITY RESULT START\ntext\nAICONTINUITY RESULT END");
        Assert(mpDamaged.Uncertain && !mpDamaged.Ok,"OCR-damaged marker flagged uncertain");

        // Hover widgetGesture port: <4px click, >=4px drag suppresses click
        var wg=new WidgetGesture();
        System.Drawing.Point movedOrigin;
        wg.Down(new System.Drawing.Point(100,100),new System.Drawing.Point(80,80));
        Assert(!wg.Move(new System.Drawing.Point(102,101),out movedOrigin),"small jitter does not drag");
        Assert(wg.Up(),"stationary press is click");
        wg.Down(new System.Drawing.Point(100,100),new System.Drawing.Point(80,80));
        Assert(wg.Move(new System.Drawing.Point(110,100),out movedOrigin) && movedOrigin.X==90,"drag >=4px moves widget");
        Assert(!wg.Up(),"drag release suppresses click");

        // Anchoring stays inside working area on both edges
        var wa=new System.Drawing.Rectangle(0,0,1280,720);
        var tb=HoverLayout.AnchorToolbar(new System.Drawing.Rectangle(1220,100,48,48),new System.Drawing.Size(486,96),wa);
        Assert(wa.Contains(new System.Drawing.Rectangle(tb,new System.Drawing.Size(486,96))),"toolbar expands left inside right edge");
        var cn=HoverLayout.AnchorConsole(new System.Drawing.Rectangle(1220,660,48,48),new System.Drawing.Size(560,620),wa);
        Assert(wa.Contains(new System.Drawing.Rectangle(cn,new System.Drawing.Size(560,620))),"console flips above bottom edge");

        // ---- Hybrid OCR & Scroll-Stitch checks (synthetic in-memory bitmaps) ----
        // 1. Preprocessor: dark detection, light detection, adaptive scale, maxDim clamp, min padding
        using(var darkBmp=new System.Drawing.Bitmap(200,80)){
            using(var g=System.Drawing.Graphics.FromImage(darkBmp)) g.Clear(System.Drawing.Color.FromArgb(18,22,30));
            Assert(OcrPreprocessor.IsDarkBackground(darkBmp),"dark background detected");
            using(var prep=OcrPreprocessor.PrepareForTesseract(darkBmp,1.5,10000)){
                Assert(prep.Width==300 && prep.Height==120,"tesseract 1.5x upscale");
                var px=prep.GetPixel(10,10);
                Assert(px.R>200 && px.G>200 && px.B>200,"dark background inverted to light");
            }
        }
        using(var lightBmp=new System.Drawing.Bitmap(200,80)){
            using(var g=System.Drawing.Graphics.FromImage(lightBmp)) g.Clear(System.Drawing.Color.White);
            Assert(!OcrPreprocessor.IsDarkBackground(lightBmp),"light background detected");
            using(var prep=OcrPreprocessor.PrepareForWindowsOcr(lightBmp,1.5,10000)){
                Assert(prep.Width==300 && prep.Height==120,"win ocr 1.5x upscale");
            }
        }
        using(var tinyBmp=new System.Drawing.Bitmap(24,18)){
            using(var g=System.Drawing.Graphics.FromImage(tinyBmp)) g.Clear(System.Drawing.Color.White);
            using(var prep=OcrPreprocessor.PrepareForWindowsOcr(tinyBmp,1.5,10000)){
                Assert(prep.Width>=OcrPreprocessor.MinimumDimension && prep.Height>=OcrPreprocessor.MinimumDimension,"tiny crop padded");
            }
        }
        Assert(OcrPreprocessor.ChooseScale(new System.Drawing.Size(8000,2000),1.5,10000)<=1.0,"maxDim clamps scale");

        // 2. Chrome / tip / pending marker filtering
        bool sawPend; int rem;
        string filtered=OcrValidator.FilterChrome(
            "Tip: Hide or show the sidebar (Ctrl B)\nFixed the reply extraction bug safely.\nDevin is awaiting instructions\nGood response",
            out sawPend,out rem);
        Assert(!sawPend && rem==3 && filtered=="Fixed the reply extraction bug safely.","ocr strips sidebar tip and chrome");
        string pendText=OcrValidator.FilterChrome("Thinking...\nworking on edits",out sawPend,out rem);
        Assert(sawPend && pendText=="","ocr blocks pending thinking");

        // Strict background-only call with missing target must never start a browser, write clipboard or type into the active app.
        var noTarget=Bridge.Deliver("Devin","Public sample message",msg=>{},null,System.Threading.CancellationToken.None,true,IntPtr.Zero,false).GetAwaiter().GetResult();
        Assert(noTarget=="Open a Devin chat","local Devin has no foreground or browser fallback when disabled");
        bool blockedDevin=false;
        try{Bridge.Deliver("Devin","password=example",msg=>{},null,System.Threading.CancellationToken.None).GetAwaiter().GetResult();}
        catch(Exception ex){blockedDevin=ex.Message.StartsWith("Possible credential");}
        Assert(blockedDevin,"background route checks secrets first");
        string localDraft="";
        int clicks=0;
        var submitted=Transfer.Submit("Devin","first line\nsecond line",()=>true,()=>localDraft,
            ()=>localDraft="first line\r\nsecond line",()=>{clicks++;localDraft="";},ms=>Task.FromResult(0),msg=>{}).GetAwaiter().GetResult();
        Assert(clicks==1 && submitted=="Submitted in Devin.","single background button invocation after readback");

        // 3. Validator: never invents WinOCR confidence; flags code, secrets, empty, symbol noise
        var winOnly=new OcrOutput{Engine=OcrEngineKind.WindowsOcr,Text="Implemented the Hybrid OCR pipeline and verified all tests cleanly."};
        var vrWin=OcrValidator.Evaluate("Devin",winOnly,null,ExtractionRules.Default);
        Assert(vrWin.Ok && !vrWin.AvgWordConfidence.HasValue && vrWin.CanSend,"clean OCR goes straight to send");
        var noise=OcrValidator.FilterChrome("Go to file\nShow all commands\nFind in files\nAsk Devin\nFixed the overlay.",out sawPend,out rem);
        Assert(noise=="Fixed the overlay." && rem==4,"Devin sidebar excluded");
        var mixed=new OcrOutput{Text="Review captured text (820 chars)\nAn older reply was mixed into this capture."};
        Assert(!OcrValidator.Evaluate("Devin",mixed,null,ExtractionRules.Default).CanSend,"reject review window contamination");
        var rect=new System.Drawing.Rectangle(100,100,200,100);
        Assert(Bridge.OcrBoundsSafe(rect,rect,System.Drawing.Rectangle.Empty),"whole visible reply");
        Assert(!Bridge.OcrBoundsSafe(rect,rect,rect),"no overlay crop");
        Assert(!Bridge.OcrBoundsSafe(rect,new System.Drawing.Rectangle(110,100,190,100),System.Drawing.Rectangle.Empty),"no clipped reply");

        var codeOut=new OcrOutput{Engine=OcrEngineKind.WindowsOcr,Text="def sum_items(xs):\n    return sum(xs)\nclass Runner:\n    pass"};
        var vrCode=OcrValidator.Evaluate("Devin",codeOut,null,ExtractionRules.Default);
        Assert(!vrCode.CanSend && vrCode.CodeLike && vrCode.NeedsTesseract,"code-like triggers review and tesseract");

        var emptyOut=new OcrOutput{Engine=OcrEngineKind.WindowsOcr,Text=""};
        Assert(!OcrValidator.Evaluate("Devin",emptyOut,null,ExtractionRules.Default).Ok,"empty ocr fails closed");

        var noiseOut=new OcrOutput{Engine=OcrEngineKind.WindowsOcr,Text="### !!! @@@\n$$$ %%% ^^^\n*** &&& ~~~"};
        Assert(!OcrValidator.Evaluate("Devin",noiseOut,null,ExtractionRules.Default).Ok,"symbol noise rejected");

        // 4. TSV parser (word positions + real confidence)
        string sampleTsv="level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\n"+
            "5\t1\t1\t1\t1\t1\t10\t20\t40\t16\t96.5\tHello\n"+
            "5\t1\t1\t1\t1\t2\t55\t20\t42\t16\t92.0\tworld\n"+
            "5\t1\t1\t1\t2\t1\t10\t44\t50\t16\t45.0\tcheck\n";
        var parsed=TesseractAdapter.ParseTsv(sampleTsv,12);
        Assert(parsed.Ok && parsed.Text=="Hello world\ncheck","tesseract tsv line reconstruction");
        Assert(parsed.Words.Count==3 && parsed.LowConfidenceCount(70.0)==1,"tesseract tsv word confidence parsed");

        // 5. Token agreement & disagreement check
        Assert(OcrValidator.TokenAgreement("Fixed the overlay bug","Fixed the overlay bug")==1.0,"identical token agreement");
        Assert(OcrValidator.TokenAgreement("alpha beta gamma","delta epsilon zeta")==0.0,"disjoint token agreement");

        // 6. ReplyRegion geometry excludes sidebar, composer, and overlay bar
        var computed=ReplyRegion.ComputeRegion(
            new System.Drawing.Rectangle(0,0,1280,720),
            System.Drawing.Rectangle.Empty,
            new System.Drawing.Rectangle(260,600,760,80),
            System.Drawing.Rectangle.Empty,
            new System.Drawing.Rectangle(800,120,440,96),
            OcrRegionProfile.For("DeepSeek"));
        Assert(!computed.IsEmpty && computed.Bottom<=588 && computed.Left>=200,"region excludes sidebar and composer");
        Assert(!computed.IntersectsWith(new System.Drawing.Rectangle(800,120,440,96)),"region excludes overlay bar");

        // 7. Scroll stitch deduplicates overlaps while preserving legitimate repeats
        string stitched=LongReplyStitcher.Stitch(new[]{
            "First paragraph explains the fix.\nSecond distinctive overlapping line here.",
            "Second distinctive overlapping line here.\nThird paragraph confirms tests passed."
        });
        Assert(stitched=="First paragraph explains the fix.\nSecond distinctive overlapping line here.\nThird paragraph confirms tests passed.","scroll stitch deduplicates overlap");
        string repeatedKeep=LongReplyStitcher.Stitch(new[]{
            "ok\nok\nUnique ending line number one here."
        });
        Assert(repeatedKeep=="ok\nok\nUnique ending line number one here.","legitimate repeats preserved inside chunk");
        Assert(LongReplyStitcher.SameFrame("same frame text","  same   frame text  "),"same frame detected");

        // 8. Live Windows.Media.Ocr synthetic smoke test (dark + light + Unicode + credential guard)
        if(WinOcrEngine.IsAvailable){
            using(var bmp=new System.Drawing.Bitmap(760,120)){
                bmp.SetResolution(96,96);
                using(var g=System.Drawing.Graphics.FromImage(bmp)){
                    g.Clear(System.Drawing.Color.FromArgb(20,24,33));
                    g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                    using(var f=new System.Drawing.Font("Segoe UI",18f,System.Drawing.FontStyle.Regular,System.Drawing.GraphicsUnit.Pixel))
                    using(var br=new System.Drawing.SolidBrush(System.Drawing.Color.White))
                        g.DrawString("Hybrid OCR verification passed cleanly in memory.",f,br,new System.Drawing.RectangleF(20,36,720,60));
                }
                var liveWin=WinOcrEngine.RecognizeAsync(bmp,1.5,System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                Assert(liveWin.Ok && liveWin.Text.IndexOf("Hybrid",StringComparison.OrdinalIgnoreCase)>=0 &&
                    liveWin.Text.IndexOf("verification",StringComparison.OrdinalIgnoreCase)>=0,"live win ocr dark synthetic text");
            }
            using(var secBmp=new System.Drawing.Bitmap(760,100)){
                using(var g=System.Drawing.Graphics.FromImage(secBmp)){
                    g.Clear(System.Drawing.Color.White);
                    using(var f=new System.Drawing.Font("Segoe UI",18f,System.Drawing.FontStyle.Regular,System.Drawing.GraphicsUnit.Pixel))
                    using(var br=new System.Drawing.SolidBrush(System.Drawing.Color.Black))
                        g.DrawString("api_key=example_secret_value_12345",f,br,new System.Drawing.RectangleF(20,30,720,50));
                }
                var secWin=WinOcrEngine.RecognizeAsync(secBmp,1.5,System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                bool secBlocked=false;
                try{Bridge.Guard(secWin.Text);}catch{secBlocked=true;}
                Assert(secBlocked,"credential-like OCR text blocked by Bridge.Guard");
            }
        }

        // 9. Live Tesseract synthetic smoke test (when installed)
        if(TesseractAdapter.IsAvailable){
            using(var bmp=new System.Drawing.Bitmap(760,120)){
                using(var g=System.Drawing.Graphics.FromImage(bmp)){
                    g.Clear(System.Drawing.Color.FromArgb(20,24,33));
                    g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                    using(var f=new System.Drawing.Font("Segoe UI",18f,System.Drawing.FontStyle.Regular,System.Drawing.GraphicsUnit.Pixel))
                    using(var br=new System.Drawing.SolidBrush(System.Drawing.Color.White))
                        g.DrawString("Tesseract fallback check passed cleanly.",f,br,new System.Drawing.RectangleF(20,36,720,60));
                }
                var liveTess=TesseractAdapter.RecognizeAsync(bmp,6,5000,System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                Assert(liveTess.Ok && liveTess.Text.IndexOf("Tesseract",StringComparison.OrdinalIgnoreCase)>=0 &&
                    liveTess.AverageConfidence.HasValue,"live tesseract dark synthetic text and confidence");
            }
        }

        // 10. ExtractionRules OCR defaults + custom JSON merge
        string ocrJson=Path.Combine(Path.GetTempPath(),"aicont-ocr-rules-test.json");
        File.WriteAllText(ocrJson,"{\"ocr\":{\"enabled\":false,\"scale\":2.0,\"tesseract_psm\":11,\"max_scroll_steps\":3}}");
        var ocrLoaded=ExtractionRules.Load(ocrJson);
        File.Delete(ocrJson);
        Assert(!ocrLoaded.OcrEnabled && ocrLoaded.OcrScale==2.0 && ocrLoaded.TesseractPsm==11 && ocrLoaded.OcrMaxScrollSteps==3,"ocr json config parsed");

        // 11. v0.7.1 — 9 apps, 72 ordered pairs, Claude Desktop & Claude Web, 44x44 logo
        Assert(Bridge.Names.Length==9,"9 supported apps in registry");
        int pairCount72=0;
        foreach(string a in Bridge.Names) foreach(string b in Bridge.Names) {
            if(a==b) continue;
            pairCount72++;
            var p72=new Pair{Left=a,Right=b};
            p72.Follow(b);
            Assert(p72.Left==b && p72.Right==a,"pair reverse "+a+"<->"+b);
        }
        Assert(pairCount72==72,"72 ordered source-destination pairs verified");
        Assert(Bridge.Web("Claude Web") && !Bridge.Web("Claude"),"claude web vs desktop platform");
        Assert(Bridge.CleanEditor("\n","Claude")=="" && Bridge.CleanEditor("\r\n","Claude Web")=="","claude empty ProseMirror paragraph normalized");
        Assert(Bridge.CleanEditor("draft text","Claude")=="draft text","claude real draft preserved");
        Assert(Bridge.CopyIndex("Claude",new[]{"Copy","Retry","Good response"})==0,"claude response copy with Retry+Good");
        Assert(Bridge.CopyIndex("Claude Web",new[]{"Copied","Good response","Bad response"})==0,"claude copied rename allowed");
        Assert(Bridge.CopyIndex("Claude",new[]{"Copy"})==-1,"claude bare trailing code copy rejected");
        Assert(Bridge.CopyIndex("Claude",new[]{"Copy","Retry","Edit message"})==-1,"claude newer user prompt rejects older reply");
        Assert(Bridge.CopyIndex("Claude Web",new[]{"Retry","Copy"})==1,"claude retry then copy fallback");
        var claudeExpl=Bridge.Explanation("Claude can make mistakes\nView artifact\nSearched the web\nFinal verified answer.");
        Assert(claudeExpl=="Final verified answer.","claude chrome stripped from explanation");
        Assert(OcrRegionProfile.For("Claude").LeftRatio>=0.19 && OcrRegionProfile.For("Claude Web").BottomRatio<=0.85,"claude ocr region excludes sidebar and composer");
        Assert(Cdp.SiteOf("https://claude.ai/chat/123")=="Claude Web","cdp recognizes claude.ai");
        var claudePrompt=PromptProtocol.Build("Project Continuation","Claude","", "");
        Assert(claudePrompt.Contains("Claude-specific rules") && claudePrompt.Contains("artifact controls"),"claude-specific prompt template rules");
        Assert(PromptProtocol.Variants.Contains("Code Review") && PromptProtocol.Variants.Contains("Project Continuation") && PromptProtocol.Variants.Contains("Detailed Handoff"),"claude prompt variants present");
        Assert(HoverLayout.LogoSize==44,"floating logo size is 44px");
        Assert(Bridge.ChatKey("Claude Web","https://claude.ai/chat/abc")=="Claude Web|https://claude.ai/chat/abc","claude web chat key pinned");
        Assert(Bridge.ChatKey("Claude Web","http://claude.ai/chat/abc")==null,"claude web rejects http");
        Assert(Bridge.ChatKey("Claude Web","https://claude.ai.evil.org/chat/abc")==null,"claude web rejects lookalike host");

        Console.WriteLine(passed+" checks passed. No live sends.");
    }
}
