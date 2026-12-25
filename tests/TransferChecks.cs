using System;
using System.Threading.Tasks;
using System.Linq;

// In-memory editors. No clipboard writes, keystrokes, real chat data or accounts.
internal static class TransferChecks {
    static int passed;
    static void Assert(bool condition,string name){
        if(!condition) throw new Exception("Failed: "+name);
        passed++;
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
        Console.WriteLine(passed+" transfer checks passed. No live sends.");
    }
}
