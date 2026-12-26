using System;
using System.Diagnostics;
using System.Threading.Tasks;

// Clipboard provenance only. No clipboard text is read in the background.
internal sealed class RecentCopy {
    uint seen;
    IntPtr window;
    string app;
    long when;
    public void Forget(uint sequence) { seen=sequence; window=IntPtr.Zero; app=null; }
    public void Observe(uint sequence,IntPtr active,string name,bool owned,long now) {
        if(sequence!=seen) {
            Forget(sequence);
            if(owned && name!=null) {window=active;app=name;when=now;}
        }
        if(window!=active || app!=name) Forget(sequence);
    }
    public bool Ready(uint sequence,IntPtr active,string name,long now) {
        return window!=IntPtr.Zero && active==window && app==name && sequence==seen &&
            now>=when && now-when<=120000;
    }
}

// Manual Off survives a restart. Closing the bar dismisses that chat visit until toggled or restarted.
internal sealed class OverlayVisibility {
    public bool Enabled=true;
    readonly System.Collections.Generic.HashSet<string> dismissed=new System.Collections.Generic.HashSet<string>();
    static string Key(IntPtr window,string key){return window.ToInt64()+"|"+(key??"");}
    public void CloseVisit(IntPtr window,string key){if(window!=IntPtr.Zero && key!=null) dismissed.Add(Key(window,key));}
    public void Enable(){Enabled=true;dismissed.Clear();}
    public void Disable(){Enabled=false;dismissed.Clear();}
    public void Toggle(){Enabled=!Enabled;dismissed.Clear();}
    public bool ShouldShow(IntPtr window,string key){
        if(!Enabled || key==null || window==IntPtr.Zero) return false;
        return !dismissed.Contains(Key(window,key));
    }
}

internal static class Transfer {
    public const string Incomplete = "paste_incomplete: Incomplete paste. Not sent.";
    public const string UnsentDraft = "unsent_draft: Draft kept. Not sent.";
    // Explicit choices never silently substitute a different source.
    public static async Task<string> Choose(string mode,Func<string> selection,Func<string> copied,
                                Func<string> draft,Func<Task<string>> reply,Action<string> status) {
        var kinds=new[]{"Selection","Clipboard","Prompt","Reply"};
        var readers=new[]{selection,copied,draft};
        for(int i=0;i<kinds.Length;i++) {
            if(mode=="Auto" ? kinds[i]=="Prompt" : mode!=kinds[i]) continue;
            var text=i==3 ? await reply() : readers[i]();
            if(String.IsNullOrWhiteSpace(text)) continue;
            Bridge.Guard(text);
            status(kinds[i]+" · "+text.Length.ToString("N0")+" characters");
            return text;
        }
        throw new Exception(mode=="Auto"?"No text found. Select or copy a message.":"No "+mode.ToLowerInvariant()+" text found.");
    }
    static string Lines(string text) {
        return text.Replace("\r\n","\n").Replace('\r','\n');
    }
    public static bool Matches(string actual,string expected) {
        return actual!=null && !String.IsNullOrWhiteSpace(expected) && Lines(actual)==Lines(expected);
    }

    // Paste one complete message. Re-read after the editor has settled.
    // Never retry an Enter, even if a provider takes a long time to respond.
    public static async Task<string> Submit(string site,string text,Func<bool> ready,
        Func<string> read,Action paste,Action enter,Func<int,Task> wait,Action<string> status) {
        Bridge.Guard(text);
        const string changed="Focus changed. Submission stopped.";
        if(!ready()) return changed;
        string initial=read();
        if(initial==null) return "Can't verify the chat box. Not sent.";
        if(initial.Length!=0) return UnsentDraft;
        if(!ready()) return changed;
        paste();
        status("Checking the complete message…");
        bool matched=false;
        var clock=Stopwatch.StartNew();
        for(int i=0;i<36 && clock.ElapsedMilliseconds<20000;i++){
            await wait(i==0?140:matched?220:Math.Min(600,100+i*55));
            if(!ready()) return changed;
            if(!Matches(read(),text)){ matched=false;continue; }
            if(!matched){matched=true;continue;}
            if(!ready()) return changed;
            enter();
            for(int j=0;j<12;j++){
                await wait(200);
                if(!ready()) break;
                if(read()=="") return "Submitted in "+site+".";
            }
            return "Enter pressed once. Check "+site+".";
        }
        return Incomplete;
    }
}
