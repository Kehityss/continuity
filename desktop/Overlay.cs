using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;

internal sealed class Overlay : Form {
    static readonly Color Teal=Color.FromArgb(0,117,99), Ink=Color.FromArgb(23,48,54);
    // Dark-first palette (matches the v0.6 extension overlay).
    static readonly Color DarkBg=Color.FromArgb(17,24,39), DarkFg=Color.FromArgb(249,250,251),
        DarkMuted=Color.FromArgb(156,163,175), DarkBtn=Color.FromArgb(31,41,55),
        DarkBtnHover=Color.FromArgb(39,52,73), AccentDark=Color.FromArgb(59,130,246);
    static readonly Color LightBtnHover=Color.FromArgb(226,236,233);
    readonly Pair pair=new Pair();
    readonly Button left=new Button(), send=new Button(), right=new Button(), mode=new Button(), save=new Button(),
        themeBtn=new Button(), copyBtn=new Button();
    readonly List<Button> allButtons=new List<Button>();
    readonly Label status=new Label(), grip=new Label();
    readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer {Interval=180};
    readonly ToolTip tips=new ToolTip {InitialDelay=300, ReshowDelay=100};
    readonly NotifyIcon tray=new NotifyIcon();
    readonly string config=Path.Combine(Bridge.Local,"AI-Continuity","overlay.settings");
    readonly string themeConfig=Path.Combine(Bridge.Local,"AI-Continuity","overlay.json");
    readonly ContextMenuStrip menu=new ContextMenuStrip();
    IntPtr source;
    DateTime reset;
    bool busy, checking, paused, dragging, copied, saving;
    Point offset;
    string choice="Auto", lastText, themePref="auto";
    AppTheme theme=AppTheme.Dark;
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams {
        get {var cp=base.CreateParams; cp.ExStyle|=0x08000080; return cp;}
    }
    protected override void WndProc(ref Message m) {
        if(m.Msg==0x21){m.Result=(IntPtr)3;return;}
        if(m.Msg==0x1A){ApplyTheme();return;} // WM_SETTINGCHANGE — ImmersiveColorSet
        base.WndProc(ref m);
    }
    static Region Round(int w,int h,int r) {
        using(var path=new GraphicsPath()){
            path.AddArc(0,0,r,r,180,90); path.AddArc(w-r,0,r,r,270,90);
            path.AddArc(w-r,h-r,r,r,0,90); path.AddArc(0,h-r,r,r,90,90);
            path.CloseFigure(); return new Region(path);
        }
    }
    void AddButton(Button b,int x,int y,int w,int h,string text,string hint,EventHandler click){
        b.SetBounds(x,y,w,h); b.Text=text;
        b.BackColor=b==send?Teal:b==mode?Color.White:Color.FromArgb(237,245,243);
        b.ForeColor=b==send?Color.White:b==mode?Teal:Ink;
        b.Font=new Font("Segoe UI",b==mode?11:13,FontStyle.Bold,GraphicsUnit.Pixel);
        b.FlatStyle=FlatStyle.Flat;b.FlatAppearance.BorderSize=0;
        b.Region=Round(w,h,16);b.Cursor=Cursors.Hand;
        b.Click+=click;b.TabStop=false;
        Controls.Add(b);tips.SetToolTip(b,hint);allButtons.Add(b);
    }
    void Place(Point p) {
        var area=Screen.FromPoint(p).WorkingArea;
        Location=new Point(Math.Max(area.Left, Math.Min(p.X,area.Right-Width)),
                           Math.Max(area.Top,Math.Min(p.Y,area.Bottom-Height)));
    }
    public Overlay(){
        Bridge.IgnoreClipboard();
        Text="AI Continuity";FormBorderStyle=FormBorderStyle.None;
        ShowInTaskbar=false;TopMost=true;StartPosition=FormStartPosition.Manual;
        BackColor=Color.White;DoubleBuffered=true;AutoScaleMode=AutoScaleMode.None;
        ClientSize=new Size(422,82);Region=Round(422,82,30);
        var area=Screen.PrimaryScreen.WorkingArea;
        Place(new Point(area.Right-Width-30,area.Top+124));
        try{
            string[] saved=File.ReadAllLines(config);
            if(Bridge.Names.Contains(saved[0]) && Bridge.Names.Contains(saved[1]) && saved[0]!=saved[1]){
                pair.Left=saved[0];pair.Right=saved[1];
            }
            Place(new Point(int.Parse(saved[2]),int.Parse(saved[3])));
        }catch{}
        grip.SetBounds(0,8,25,43);grip.Text="⠿";grip.Cursor=Cursors.SizeAll;grip.ForeColor=Teal;
        grip.Font=new Font("Segoe UI Symbol",13);grip.TextAlign=ContentAlignment.MiddleCenter;
        Controls.Add(grip);tips.SetToolTip(grip,"Drag anywhere");
        grip.MouseDown+=(s,e)=>{offset=new Point(Cursor.Position.X-Left,Cursor.Position.Y-Top);dragging=true;};
        grip.MouseMove+=(s,e)=>{if(dragging) Place(new Point(Cursor.Position.X-offset.X,Cursor.Position.Y-offset.Y));};
        grip.MouseUp+=(s,e)=>{dragging=false;SavePair();};
        AddButton(left,25,10,127,37,"","Switch active chat",(s,e)=>Pick(left));
        AddButton(send,158,10,92,37,"Send  →","Paste, verify and submit once",Share);
        AddButton(right,256,10,104,37,"","Choose the other chat",(s,e)=>Pick(right));
        AddButton(new Button(),363,11,25,32,"×","Hide in the notification area",(s,e)=>Pause());
        AddButton(themeBtn,389,11,25,32,"◐","Cycle theme: auto / dark / light",(s,e)=>CycleTheme());
        AddButton(mode,9,51,93,23,"Auto  ▾","Selection, fresh copy, draft, then reply",(s,e)=>Pick(mode));
        AddButton(copyBtn,352,51,62,23,"Copy","Copy the reply without sending",(s,e)=>CopyReply());
        status.SetBounds(105,49,244,28);status.Font=new Font("Segoe UI",12,FontStyle.Regular,GraphicsUnit.Pixel);
        status.TextAlign=ContentAlignment.MiddleLeft;status.AutoEllipsis=true;
        Controls.Add(status);
        AddButton(save,9,51,93,23,"Save .txt","Save the complete prompt for attachment",SaveText);
        save.Hide();
        save.BringToFront();
        menu.Font=new Font("Segoe UI",10);menu.ShowImageMargin=false;
        tray.Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);tray.Text="AI Continuity — show or hide";
        tray.ContextMenuStrip=new ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("Show / hide",null,(s,e)=>Pause());
        tray.ContextMenuStrip.Items.Add("Exit",null,(s,e)=>Close());
        tray.MouseClick+=(s,e)=>{if(e.Button==MouseButtons.Left) Pause();};
        tray.Visible=true;
        FormClosed+=(s,e)=>{timer.Stop();tray.Visible=false;tray.Dispose();tips.Dispose();menu.Dispose();};
        timer.Tick+=Follow;
        LoadThemePref();ApplyTheme();
        Paint+=(s,e)=>e.Graphics.DrawLine(theme==AppTheme.Dark?Pens.DarkSlateGray:Pens.LightGray,25,48,387,48);
        UpdateLabels();Hint();Shown+=(s,e)=>{timer.Start();Follow(null,null);};
    }

    // ---- theme: overlay.json {"theme":"auto|dark|light"} + system ----
    void LoadThemePref(){
        try{
            if(!File.Exists(themeConfig)) return;
            var d=new System.Web.Script.Serialization.JavaScriptSerializer()
                .Deserialize<Dictionary<string,object>>(File.ReadAllText(themeConfig));
            object v;
            if(d!=null && d.TryGetValue("theme",out v) && v!=null)
                themePref=Theme.NormalizePreference(v.ToString());
        }catch{}
    }
    void SaveThemePref(){
        try{
            Directory.CreateDirectory(Path.GetDirectoryName(themeConfig));
            var d=new Dictionary<string,object>();
            try{
                if(File.Exists(themeConfig))
                    d=new System.Web.Script.Serialization.JavaScriptSerializer()
                        .Deserialize<Dictionary<string,object>>(File.ReadAllText(themeConfig))??d;
            }catch{}
            d["theme"]=themePref;
            File.WriteAllText(themeConfig,
                new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(d));
        }catch{}
    }
    static int SystemTheme(){
        try{
            object v=Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme",1);
            return v==null?1:Convert.ToInt32(v);
        }catch{return 1;}
    }
    void ApplyTheme(){
        theme=Theme.Resolve(themePref,SystemTheme());
        bool dark=theme==AppTheme.Dark;
        BackColor=dark?DarkBg:Color.White;
        status.ForeColor=dark?DarkMuted:Color.FromArgb(76,98,103);
        grip.ForeColor=dark?AccentDark:Teal;
        grip.BackColor=BackColor;
        foreach(var b in allButtons){
            if(b==send){b.BackColor=dark?AccentDark:Teal;b.ForeColor=Color.White;}
            else if(b==mode){b.BackColor=dark?DarkBtn:Color.White;b.ForeColor=dark?AccentDark:Teal;}
            else if(b==themeBtn){b.BackColor=dark?DarkBtn:Color.FromArgb(237,245,243);
                b.ForeColor=dark?DarkFg:Ink;
                b.Text=themePref=="auto"?"A":themePref=="dark"?"D":"L";}
            else {b.BackColor=dark?DarkBtn:Color.FromArgb(237,245,243);
                b.ForeColor=dark?DarkFg:Ink;}
        }
    }
    void CycleTheme(){
        themePref=themePref=="auto"?"dark":themePref=="dark"?"light":"auto";
        SaveThemePref();ApplyTheme();UpdateLabels();
        Feedback("Theme: "+themePref+(themePref=="auto"?" ("+(theme==AppTheme.Dark?"dark":"light")+")":""));
    }

    // Copy the last captured reply (or capture on demand). Never sends.
    async void CopyReply(){
        if(busy || saving)return;
        var hwnd=source;
        string from=pair.Left;
        if(hwnd==IntPtr.Zero || hwnd!=Bridge.GetForegroundWindow() ||
           Bridge.Identify(hwnd)!=from){
            Feedback("Select the source chat first.");return;
        }
        busy=true;UpdateLabels();
        try{
            string text=lastText;
            if(String.IsNullOrEmpty(text)){
                Feedback("Reading "+from+"…");
                text=await Bridge.Capture(hwnd,from,choice,Feedback);
                lastText=text;
            }
            if(String.IsNullOrWhiteSpace(text)){Feedback("Nothing to copy.");return;}
            Clipboard.SetText(Theme.NormalizeNewlines(text),TextDataFormat.UnicodeText);
            Feedback("Copied "+text.Length.ToString("N0")+" chars");
        }catch(Exception ex){Feedback(ex.Message);}
        finally{busy=false;UpdateLabels();Follow(null,null);}
    }
    void Pause(){if(busy)return;paused=!paused;if(paused) Hide();else{Show();Follow(null,null);}}
    void SaveText(object sender,EventArgs e){
        if(busy || saving)return;
        saving=true;
        try {
            using(var dialog=new SaveFileDialog{FileName="AI-prompt.txt",Filter="Text file|*.txt",DefaultExt="txt"}){
                if(dialog.ShowDialog()!=DialogResult.OK) return;
                if(File.Exists(dialog.FileName)) {Feedback("Choose a new filename.");return;}
                Bridge.Export(dialog.FileName);
                save.Hide();
                Feedback("Saved. Attach the file in your chat.");
            }
        } catch {Feedback("Could not save. Check clipboard and path.");}
        finally{saving=false;}
    }
    void SavePair(){
        try {Directory.CreateDirectory(Path.GetDirectoryName(config));
            File.WriteAllLines(config,new[]{pair.Left,pair.Right,Left.ToString(),Top.ToString()});
        }catch{}
    }
    void UpdateLabels(){
        left.Text=pair.Left+"  ▾";right.Text=pair.Right+"  ▾";mode.Text=choice+"  ▾";
        send.Enabled=!busy && source!=IntPtr.Zero;
    }
    void Hint(){
        status.ForeColor=Color.FromArgb(76,98,103);
        status.Text=choice=="Auto" ? (copied?"Fresh copy ready · Selection wins":"Selection → Copy → Draft → Reply") :
            choice=="Selection"?"Send highlighted text only.":
            choice=="Clipboard"?"Send current clipboard text.":
            choice=="Prompt"?"Send the current draft.":"Send the latest finished reply.";
    }
    void Feedback(string text){
        reset=DateTime.UtcNow.AddSeconds(6);status.Text=text;status.ForeColor=Teal;
    }
    void Pick(Button button){
        if(busy) return;
        menu.Items.Clear();
        foreach(var entry in button==mode ? new[]{"Auto","Selection","Clipboard","Prompt","Reply"} : Bridge.Names){
            var item=new ToolStripMenuItem(entry);
            item.Checked=entry==(button==mode?choice:button==left?pair.Left:pair.Right);
            item.Enabled=button!=right || entry!=pair.Left;
            item.Click+=(s,e)=>{
                if(button==mode){choice=entry;Hint();}
                else if(button==right){pair.Right=entry;SavePair();Hint();}
                else {try{Bridge.Activate(entry);}catch{Feedback("Open "+entry+" first.");}}
                UpdateLabels();
            };
            menu.Items.Add(item);
        }
        if(button==mode){
            var pv=new ToolStripMenuItem("Preview reply");
            pv.Click+=(s,e)=>PreviewReply();
            menu.Items.Add(pv);
        }
        menu.Show(button,new Point(0,button.Height+3));
    }
    // Read-only extraction preview: shows what the Reply tier WOULD send
    // and what it filtered. Never pastes, never sends.
    async void PreviewReply(){
        if(busy || source==IntPtr.Zero) return;
        var hwnd=source; string site=pair.Left;
        if(hwnd!=Bridge.GetForegroundWindow() || Bridge.Identify(hwnd)!=site){
            Feedback("Select the source chat first.");return;
        }
        busy=true;UpdateLabels();
        try{
            Feedback("Reading "+site+"…");
            string report=await Bridge.PreviewReply(hwnd,site);
            MessageBox.Show(report,"AI Continuity — extraction preview",
                MessageBoxButtons.OK,MessageBoxIcon.Information);
        }catch(Exception ex){
            Feedback(ex.Message);
        }finally{busy=false;send.Text="Send  →";UpdateLabels();Follow(null,null);}
    }
    async void Follow(object sender,EventArgs e){
        if(paused || busy || saving || checking || dragging || menu.Visible) return;
        if(save.Visible && (!Bridge.CanExport() || DateTime.UtcNow>=reset)) save.Hide();
        if(DateTime.UtcNow>=reset) Hint();
        var hwnd=Bridge.GetForegroundWindow();
        if(hwnd==Handle) return;
        checking=true;
        try{
            string active=await Task.Run(()=>Bridge.Identify(hwnd));
            if(busy || paused || menu.Visible || hwnd!=Bridge.GetForegroundWindow())return;
            copied=Bridge.ObserveClipboard(hwnd,active);
            if(active==null){
                source=IntPtr.Zero;
                if(Visible) Hide();
                return;
            }
            if (source==hwnd && pair.Left==active && Visible && send.Enabled) return;
            source=hwnd;
            if(pair.Left!=active){pair.Follow(active);SavePair();}
            UpdateLabels();
            if(!Visible) Show();
        } finally {checking=false;}
    }
    async void Share(object sender,EventArgs e){
        if(busy || saving || source==IntPtr.Zero)return;
        var hwnd=source;
        string from=pair.Left, dest=pair.Right;
        if(hwnd!=Bridge.GetForegroundWindow() || Bridge.Identify(hwnd)!=from){
            Feedback("Select the source chat first.");return;
        }
        busy=true;save.Hide();UpdateLabels();send.Text="…";
        try{
            Feedback("Checking "+from+"…");
            string text=await Bridge.Capture(hwnd,from,choice,Feedback);
            lastText=text;
            if(Bridge.GetForegroundWindow()!=hwnd || Bridge.Identify(hwnd)!=from) {
                Feedback("Chat changed. Nothing shared.");return;
            }
            Feedback("Opening "+dest+"…");
            string outcome=await Bridge.Deliver(dest,text,Feedback);
            Feedback(outcome);
            if(outcome.StartsWith(Transfer.Incomplete,StringComparison.Ordinal) && Bridge.CanExport()){
                save.Show();
                reset=DateTime.UtcNow.AddSeconds(30);
            }
        }catch(Exception ex){
            Feedback(ex.GetType()==typeof(Exception)?ex.Message:"Could not connect. Open both chats.");
        }finally{Bridge.IgnoreClipboard();copied=false;busy=false;send.Text="Send  →";UpdateLabels();Follow(null,null);}
    }
    [STAThread] static int Main(string[] args){
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        if(args.Length==1 && args[0]=="--check"){Bridge.Test();Console.WriteLine(Bridge.Diagnose());return 0;}
        if(args.Length==1 && args[0]=="--test"){Bridge.Test();return 0;}
        if(args.Length==1 && args[0]=="--probe") return Bridge.Probe();
        if(args.Length==1 && args[0]=="--preview"){
            using(var form=new Overlay())using(var b=new Bitmap(form.Width,form.Height)){
                form.Location=new Point(-30000,-30000);
                form.Shown+=(s,e)=>form.timer.Stop();
                form.Show();form.source=(IntPtr)1;form.UpdateLabels();form.DrawToBitmap(b,form.ClientRectangle);
                b.Save(Path.Combine(Path.GetTempPath(),"aicont-desktop-preview.png"));
            }
            return 0;
        }
        bool first;
        using(var mutex=new Mutex(true,@"Local\AIContinuityDesktopOverlay",out first)){
            if(!first)return 0;
            Application.Run(new Overlay());
        }
        return 0;
    }
}
