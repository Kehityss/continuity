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
        Assert(Source("Auto","selected","copied","draft")=="selected","selection priority");
        Assert(Source("Auto",null,"copied","draft")=="copied","copy priority");
        Assert(Source("Auto",null,null,"draft")=="draft","draft priority");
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

        Console.WriteLine(passed+" checks passed. No live sends.");
    }
}
