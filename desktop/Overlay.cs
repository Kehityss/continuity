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

// AI-Continuity Relay v0.7.0 — Collapsible floating desktop widget + Console.
// Hover-inspired gesture/palette/layout adapted from promptadvisers/hover (MIT License).
internal sealed class Overlay : Form, ConsoleForm.IHost {
    const string AppVersion = "v0.7.1";
    static readonly Color Teal = Color.FromArgb(0, 75, 165), Ink = Color.FromArgb(19, 35, 58);

    // Compact expanded toolbar geometry
    const int BarWidth = 486, BarHeight = 96;
    const int LogoSize = HoverLayout.LogoSize; // 48x48 collapsed floating logo

    readonly Pair pair = new Pair();
    readonly Bitmap brandLogo = HoverLayout.LoadBrandLogo();
    readonly WidgetGesture logoGesture = new WidgetGesture();
    readonly LogoControl collapsedLogo = new LogoControl();
    readonly GlassButton left = new GlassButton(), send = new GlassButton(), right = new GlassButton(),
        mode = new GlassButton(), save = new GlassButton(), copyBtn = new GlassButton(),
        consoleBtn = new GlassButton(), collapseBtn = new GlassButton(), powerBtn = new GlassButton(),
        toolbarLogo = new GlassButton();
    readonly GlassStatus status = new GlassStatus();
    readonly List<GlassButton> allButtons = new List<GlassButton>();

    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 180 };
    readonly ToolTip tips = new ToolTip { InitialDelay = 300, ReshowDelay = 100 };
    readonly NotifyIcon tray = new NotifyIcon();
    readonly ContextMenuStrip menu = new ContextMenuStrip();

    readonly string dataDir = Path.Combine(Bridge.Local, "AI-Continuity");
    readonly string config;
    readonly string visibilityFile;
    readonly string yieldFile;
    readonly string backgroundFile;
    readonly string markersFile;
    readonly string swrFile;
    readonly string ocrFile;
    readonly string appsFile;
    readonly string diagFile;

    readonly OverlayVisibility visibility = new OverlayVisibility();
    readonly HashSet<string> disabledApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    IntPtr source;
    DateTime reset;
    DateTime lastHotkeyAction;
    bool busy, checking, dragging, copied, saving, expanded, pinned, waitingReply;
    bool yieldToWeb = true, backgroundDelivery = true, preserveMarkers = false, sendWhenReady = true, ocrFallback = true;
    bool hotkeyWanted, hkToggle, hkSend, hkOcr, hkConsole;
    Point preferred, dragOffset;
    DateTime nextBarCheck;
    Rectangle browserBar;
    IntPtr lastBarHwnd;
    string lastBarSite;
    string choice = "Auto";
    string lastStatusText = "Ready";
    long lastElapsedMs;
    AppTheme theme = AppTheme.Dark;
    RelayStatusKind statusKind = RelayStatusKind.Ready;
    CancellationTokenSource ocrCts, swrCts;
    ConsoleForm consoleForm;

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    const int WM_HOTKEY = 0x0312;
    const int HOTKEY_TOGGLE = 0xA1C0, HOTKEY_SEND = 0xA1C1, HOTKEY_OCR = 0xA1C2, HOTKEY_CONSOLE = 0xA1C3;
    const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_NOREPEAT = 0x4000;
    const uint VK_SPACE = 0x20, VK_S = 0x53, VK_O = 0x4F, VK_C = 0x43;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "AI-Continuity";

    readonly ToolStripMenuItem automatic = new ToolStripMenuItem("Show overlay (Ctrl+Alt+Space)");
    readonly ToolStripMenuItem openConsoleItem = new ToolStripMenuItem("Open Console (Ctrl+Alt+C)");
    readonly ToolStripMenuItem bgItem = new ToolStripMenuItem("Background delivery");
    readonly ToolStripMenuItem yieldItem = new ToolStripMenuItem("Hide when Chrome bar is visible");
    readonly ToolStripMenuItem startWinItem = new ToolStripMenuItem("Start with Windows");

    bool paused { get { return !visibility.Enabled; } }

    static void PaintGlassSurface(Graphics g, Rectangle rect, bool dark) {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        if (SystemInformation.HighContrast) { g.Clear(SystemColors.Window); return; }
        using (var glass = new LinearGradientBrush(rect,
            dark ? Color.FromArgb(24, 34, 51) : Color.FromArgb(250, 252, 255),
            dark ? Color.FromArgb(15, 22, 34) : Color.FromArgb(228, 236, 247), 73f))
            g.FillRectangle(glass, rect);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var rim = Capsule(new Rectangle(1, 1, rect.Width - 3, rect.Height - 3), 24))
        using (var pen = new Pen(dark ? Color.FromArgb(72, 255, 255, 255) : Color.FromArgb(220, 255, 255, 255), 1.2f))
            g.DrawPath(pen, rim);
    }

    static GraphicsPath Capsule(Rectangle r, int d) {
        var p = new GraphicsPath();
        d = Math.Min(d, Math.Min(r.Width, r.Height));
        if (d < 2) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static Region Round(int w, int h, int r) {
        using (var path = Capsule(new Rectangle(0, 0, w, h), r))
            return new Region(path);
    }

    sealed class LogoControl : Control {
        internal Bitmap Logo;
        internal bool Dark;
        internal RelayStatusKind Kind = RelayStatusKind.Ready;
        bool hover;
        public LogoControl() {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Cursor = Cursors.Hand;
        }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }
        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Dark ? HoverPalette.Bg(true) : Color.White);
            // Tight 44x44 footprint: crisp circular badge, thin border, proportionally scaled status dot.
            var circle = new Rectangle(1, 1, Width - 3, Height - 3);
            using (var bg = new SolidBrush(hover ? HoverPalette.BrandGreenHi : HoverPalette.BrandGreen))
                g.FillEllipse(bg, circle);
            if (Logo != null) {
                var imgRect = new Rectangle(2, 2, Width - 5, Height - 5);
                using (var clip = new GraphicsPath()) {
                    clip.AddEllipse(imgRect);
                    g.SetClip(clip);
                    g.DrawImage(Logo, imgRect);
                    g.ResetClip();
                }
            }
            using (var border = new Pen(hover ? Color.White : Color.FromArgb(145, 255, 255, 255), hover ? 1.5f : 1.0f))
                g.DrawEllipse(border, circle);
            // Proportionally scaled bottom-right status indicator dot.
            int dotOuter = Math.Max(8, Width / 4);
            int dotInner = Math.Max(5, dotOuter - 4);
            var dotRect = new Rectangle(Width - dotOuter - 1, Height - dotOuter - 1, dotOuter, dotOuter);
            using (var ring = new SolidBrush(Dark ? HoverPalette.Bg(true) : Color.White))
                g.FillEllipse(ring, dotRect);
            using (var dot = new SolidBrush(HoverPalette.StatusColor(Kind, Dark)))
                g.FillEllipse(dot, dotRect.X + (dotOuter - dotInner) / 2, dotRect.Y + (dotOuter - dotInner) / 2, dotInner, dotInner);
        }
    }

    sealed class GlassButton : Button {
        internal bool Accent, Dark, Quiet, Power, ConsoleIcon, CollapseIcon, LogoIcon;
        internal Bitmap Logo;
        bool hover, pressed;
        public GlassButton() {
            SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnPaintBackground(PaintEventArgs e) {}
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = true; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            var parentRect = Parent != null ? Parent.ClientRectangle : ClientRectangle;
            g.TranslateTransform(-Left, -Top);
            PaintGlassSurface(g, parentRect, Dark);
            g.ResetTransform();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            if (LogoIcon && Logo != null) {
                var lr = new Rectangle(2, 2, Width - 4, Height - 4);
                using (var clip = new GraphicsPath()) {
                    clip.AddEllipse(lr);
                    g.SetClip(clip);
                    g.DrawImage(Logo, lr);
                    g.ResetClip();
                }
                if (hover) {
                    using (var pen = new Pen(Color.FromArgb(190, Color.White), 1.4f)) g.DrawEllipse(pen, lr);
                }
                return;
            }

            var rect = new Rectangle(1, 1, Width - 3, Height - 3);
            bool contrast = SystemInformation.HighContrast;
            int light = pressed ? 12 : hover ? 56 : 30;
            Color hi = Accent ? HoverPalette.BrandGreenHi : Color.FromArgb(Dark ? light + 16 : light + 170, Color.White);
            Color lo = Accent ? HoverPalette.BrandGreen : Color.FromArgb(Dark ? light / 2 : light + 60, Color.White);
            if (contrast) hi = lo = Accent ? SystemColors.Highlight : SystemColors.Control;
            if (pressed && Accent) hi = lo = Color.FromArgb(0, 92, 78);

            if (!Quiet || hover || contrast) {
                using (var path = Capsule(rect, Math.Min(rect.Height, 16)))
                using (var brush = new LinearGradientBrush(rect, hi, lo, 90f))
                using (var edge = new Pen(contrast ? SystemColors.WindowText : Color.FromArgb(Dark ? 56 : 195, Color.White), 1)) {
                    g.FillPath(brush, path);
                    g.DrawPath(edge, path);
                }
            }
            var color = contrast ? (Accent ? SystemColors.HighlightText : SystemColors.ControlText) : ForeColor;
            if (pressed) rect.Offset(0, 1);

            if (Quiet && !contrast) {
                float x = Width / 2f, y = Height / 2f;
                using (var pen = new Pen(color, 1.5f)) {
                    pen.StartCap = pen.EndCap = LineCap.Round;
                    if (Power) {
                        g.DrawArc(pen, x - 5.5f, y - 5.5f, 11, 11, -55, 290);
                        g.DrawLine(pen, x, y - 6.5f, x, y - 1);
                    } else if (ConsoleIcon) {
                        g.DrawRectangle(pen, x - 6, y - 5.5f, 12, 11);
                        g.DrawLine(pen, x - 6, y - 1.5f, x + 6, y - 1.5f);
                        g.DrawLine(pen, x - 2, y - 1.5f, x - 2, y + 5.5f);
                    } else if (CollapseIcon) {
                        g.DrawLine(pen, x - 4.5f, y, x + 4.5f, y);
                    } else {
                        g.DrawLine(pen, x - 4, y - 4, x + 4, y + 4);
                        g.DrawLine(pen, x - 4, y + 4, x + 4, y - 4);
                    }
                }
                return;
            }
            TextRenderer.DrawText(g, Text, Font, rect, color, TextFormatFlags.HorizontalCenter |
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
    }

    sealed class GlassStatus : Control {
        internal bool Dark;
        internal RelayStatusKind Kind = RelayStatusKind.Ready;
        public GlassStatus() {
            SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
        protected override void OnForeColorChanged(EventArgs e) { base.OnForeColorChanged(e); Invalidate(); }
        protected override void OnPaintBackground(PaintEventArgs e) {}
        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            var parentRect = Parent != null ? Parent.ClientRectangle : ClientRectangle;
            g.TranslateTransform(-Left, -Top);
            PaintGlassSurface(g, parentRect, Dark);
            g.ResetTransform();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var sz = TextRenderer.MeasureText(Text, Font);
            int totalW = Math.Min(Width - 4, sz.Width + 13);
            int startX = (Width - totalW) / 2;
            using (var dot = new SolidBrush(HoverPalette.StatusColor(Kind, Dark)))
                g.FillEllipse(dot, startX, (Height - 7) / 2f, 7, 7);
            var textRect = new Rectangle(startX + 11, 0, Math.Max(0, Width - startX - 11), Height);
            TextRenderer.DrawText(g, Text, Font, textRect, ForeColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x08000080; return cp; } // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
    }
    protected override void WndProc(ref Message m) {
        if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; } // WM_MOUSEACTIVATE -> MA_NOACTIVATE
        if (m.Msg == 0x1A && IsHandleCreated) { ApplyTheme(); } // WM_SETTINGCHANGE
        if (m.Msg == WM_HOTKEY) {
            int id = m.WParam.ToInt32();
            if (id == HOTKEY_TOGGLE) { HotkeyToggle(); return; }
            if (id == HOTKEY_SEND) { HotkeySend(); return; }
            if (id == HOTKEY_OCR) { HotkeyRegionOcr(); return; }
            if (id == HOTKEY_CONSOLE) { ToggleConsole(); return; }
        }
        base.WndProc(ref m);
    }

    public Overlay(bool registerHotkey = false) {
        hotkeyWanted = registerHotkey;
        config = Path.Combine(dataDir, "overlay.settings");
        visibilityFile = Path.Combine(dataDir, "overlay.visibility");
        yieldFile = Path.Combine(dataDir, "overlay.yield");
        backgroundFile = Path.Combine(dataDir, "overlay.background");
        markersFile = Path.Combine(dataDir, "overlay.markers");
        swrFile = Path.Combine(dataDir, "overlay.swr");
        ocrFile = Path.Combine(dataDir, "overlay.ocr");
        appsFile = Path.Combine(dataDir, "overlay.apps");
        diagFile = Path.Combine(dataDir, "diagnostics.log");

        LoadPrefs();
        Bridge.IgnoreClipboard();
        Bridge.PreserveMarkers = preserveMarkers;

        Text = "AI-Continuity";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;

        var area = Screen.PrimaryScreen.WorkingArea;
        preferred = new Point(area.Right - LogoSize - 24, area.Top + 124);
        try {
            string[] saved = File.ReadAllLines(config);
            if (Bridge.Names.Contains(saved[0]) && Bridge.Names.Contains(saved[1]) && saved[0] != saved[1]) {
                pair.Left = saved[0]; pair.Right = saved[1];
            }
            preferred = new Point(int.Parse(saved[2]), int.Parse(saved[3]));
        } catch {}

        // Collapsed 44x44 original green floating logo (Hover gesture port: 4px threshold)
        collapsedLogo.Logo = brandLogo;
        collapsedLogo.Bounds = new Rectangle(0, 0, LogoSize, LogoSize);
        collapsedLogo.MouseDown += (s, e) => {
            if (e.Button == MouseButtons.Right) { ShowQuickMenu(collapsedLogo); return; }
            if (e.Button == MouseButtons.Left) {
                logoGesture.Down(Cursor.Position, Location);
                dragging = true;
            }
        };
        collapsedLogo.MouseMove += (s, e) => {
            if (!dragging) return;
            Point np;
            if (logoGesture.Move(Cursor.Position, out np)) Place(np);
        };
        collapsedLogo.MouseUp += (s, e) => {
            if (!dragging) return;
            dragging = false;
            bool wasClick = logoGesture.Up();
            if (wasClick) SetExpanded(true);
            else { preferred = Location; SavePair(); }
        };
        Controls.Add(collapsedLogo);
        tips.SetToolTip(collapsedLogo, "AI-Continuity — click to expand, drag to move (Ctrl+Alt+Space)");

        // Expanded toolbar controls
        AddBtn(toolbarLogo, 10, 12, 34, 34, "", "Collapse Relay (Ctrl+Alt+Space)", (s, e) => SetExpanded(false));
        toolbarLogo.LogoIcon = true; toolbarLogo.Logo = brandLogo;
        toolbarLogo.MouseDown += (s, e) => {
            if (e.Button == MouseButtons.Left) { dragOffset = new Point(Cursor.Position.X - Left, Cursor.Position.Y - Top); dragging = true; }
        };
        toolbarLogo.MouseMove += (s, e) => { if (dragging) Place(new Point(Cursor.Position.X - dragOffset.X, Cursor.Position.Y - dragOffset.Y)); };
        toolbarLogo.MouseUp += (s, e) => { dragging = false; preferred = Location; nextBarCheck = DateTime.MinValue; SavePair(); };

        AddBtn(left, 52, 10, 126, 38, "", "Source AI application", (s, e) => Pick(left));
        AddBtn(send, 186, 10, 96, 38, "Send →", "Send once (Ctrl+Alt+S)", Share);
        AddBtn(right, 290, 10, 126, 38, "", "Destination AI application", (s, e) => Pick(right));
        AddBtn(collapseBtn, 424, 15, 26, 28, "−", "Collapse to logo (Esc)", (s, e) => SetExpanded(false));
        collapseBtn.Quiet = true; collapseBtn.CollapseIcon = true;
        AddBtn(new GlassButton { Quiet = true }, 452, 15, 26, 28, "×", "Hide until you switch chats", (s, e) => Dismiss());

        AddBtn(mode, 52, 56, 86, 28, "Auto ▾", "Capture mode", (s, e) => Pick(mode));
        status.SetBounds(144, 56, 180, 28);
        status.Font = new Font("Segoe UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        Controls.Add(status);
        AddBtn(copyBtn, 330, 56, 62, 28, "Copy", "Copy without sending", (s, e) => CopyReply());
        AddBtn(consoleBtn, 398, 56, 28, 28, "", "Open Console (Ctrl+Alt+C)", (s, e) => ToggleConsole());
        consoleBtn.Quiet = true; consoleBtn.ConsoleIcon = true;
        AddBtn(powerBtn, 430, 56, 28, 28, "", "Pause/hide overlay (Ctrl+Alt+Space)", (s, e) => ToggleOverlay());
        powerBtn.Quiet = true; powerBtn.Power = true;
        AddBtn(save, 52, 56, 86, 28, "Save .txt", "Save full text to attach manually", SaveText);
        save.Hide(); save.BringToFront();

        menu.Font = new Font("Segoe UI", 9.5f); menu.ShowImageMargin = false;
        BuildTray();

        KeyDown += (s, e) => {
            if (e.KeyCode == Keys.Escape) {
                if (waitingReply || busy) CancelPending();
                else if (expanded) SetExpanded(false);
            }
        };

        timer.Tick += Follow;
        ApplyTheme();
        UpdateLabels();
        Hint();
        SetExpanded(false, true);
        Place(preferred);

        Shown += (s, e) => {
            timer.Start();
            if (paused) Hide();
            else Follow(null, null);
        };
        FormClosed += (s, e) => {
            CancelPending();
            timer.Stop();
            if (consoleForm != null) { try { consoleForm.Close(); consoleForm.Dispose(); } catch {} }
            tray.Visible = false; tray.Dispose(); tips.Dispose(); menu.Dispose(); brandLogo.Dispose();
        };
    }

    void AddBtn(GlassButton b, int x, int y, int w, int h, string text, string hint, EventHandler click) {
        b.SetBounds(x, y, w, h); b.Text = text;
        b.Accent = (b == send);
        b.Font = new Font("Segoe UI", h < 32 ? 11.5f : 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderSize = 0;
        b.Cursor = Cursors.Hand; b.TabStop = false; b.Click += click;
        Controls.Add(b); tips.SetToolTip(b, hint); allButtons.Add(b);
    }

    void BuildTray() {
        try { tray.Icon = Icon.FromHandle(brandLogo.GetHicon()); } catch { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        tray.ContextMenuStrip = new ContextMenuStrip();
        automatic.Click += (s, e) => ToggleOverlay();
        openConsoleItem.Click += (s, e) => ToggleConsole();
        bgItem.Checked = backgroundDelivery;
        bgItem.Click += (s, e) => BackgroundDelivery = !backgroundDelivery;
        yieldItem.Checked = yieldToWeb;
        yieldItem.Click += (s, e) => YieldToChrome = !yieldToWeb;
        startWinItem.Checked = IsAutoStart();
        startWinItem.Click += (s, e) => StartWithWindows = !IsAutoStart();

        tray.ContextMenuStrip.Items.Add(automatic);
        tray.ContextMenuStrip.Items.Add(openConsoleItem);
        tray.ContextMenuStrip.Items.Add(new ToolStripSeparator());
        tray.ContextMenuStrip.Items.Add(bgItem);
        tray.ContextMenuStrip.Items.Add(yieldItem);
        tray.ContextMenuStrip.Items.Add(startWinItem);
        tray.ContextMenuStrip.Items.Add("Open diagnostics log", null, (s, e) => {
            try { if (File.Exists(diagFile)) Process.Start("notepad.exe", diagFile); } catch {}
        });
        tray.ContextMenuStrip.Items.Add(new ToolStripSeparator());
        tray.ContextMenuStrip.Items.Add("Exit", null, (s, e) => Close());
        tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ToggleOverlay(); };
        tray.Visible = true;
        UpdateSwitch();
    }

    void ShowQuickMenu(Control anchor) {
        tray.ContextMenuStrip.Show(anchor, new Point(0, anchor.Height + 4));
    }

    void LoadPrefs() {
        try { visibility.Enabled = File.ReadAllText(visibilityFile).Trim() != "off"; } catch {}
        try { yieldToWeb = File.ReadAllText(yieldFile).Trim() != "off"; } catch {}
        try { backgroundDelivery = File.ReadAllText(backgroundFile).Trim() != "off"; } catch {}
        try { preserveMarkers = File.ReadAllText(markersFile).Trim() == "on"; } catch {}
        try { sendWhenReady = File.ReadAllText(swrFile).Trim() != "off"; } catch {}
        try { ocrFallback = File.ReadAllText(ocrFile).Trim() != "off"; } catch {}
        try {
            if (File.Exists(appsFile))
                foreach (var line in File.ReadAllLines(appsFile))
                    if (!String.IsNullOrWhiteSpace(line)) disabledApps.Add(line.Trim());
        } catch {}
    }

    void WritePref(string path, string val) {
        try { Directory.CreateDirectory(dataDir); File.WriteAllText(path, val); } catch {}
    }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        if (hotkeyWanted) {
            hkToggle = RegisterHotKey(Handle, HOTKEY_TOGGLE, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_SPACE);
            hkSend = RegisterHotKey(Handle, HOTKEY_SEND, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_S);
            hkOcr = RegisterHotKey(Handle, HOTKEY_OCR, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_O);
            hkConsole = RegisterHotKey(Handle, HOTKEY_CONSOLE, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_C);
            if (!hkToggle || !hkSend || !hkOcr || !hkConsole) {
                tray.ShowBalloonTip(4000, "AI-Continuity", "Hotkey conflict: " + HotkeySummary, ToolTipIcon.Warning);
            }
        }
    }

    protected override void OnHandleDestroyed(EventArgs e) {
        CancelPending();
        if (hkToggle) { try { UnregisterHotKey(Handle, HOTKEY_TOGGLE); } catch {} hkToggle = false; }
        if (hkSend) { try { UnregisterHotKey(Handle, HOTKEY_SEND); } catch {} hkSend = false; }
        if (hkOcr) { try { UnregisterHotKey(Handle, HOTKEY_OCR); } catch {} hkOcr = false; }
        if (hkConsole) { try { UnregisterHotKey(Handle, HOTKEY_CONSOLE); } catch {} hkConsole = false; }
        base.OnHandleDestroyed(e);
    }

    void SetExpanded(bool expand, bool instant = false) {
        expanded = expand;
        var area = Screen.FromPoint(Location).WorkingArea;
        if (expand) {
            collapsedLogo.Hide();
            foreach (Control c in Controls) if (c != collapsedLogo && c != save) c.Show();
            var anchor = new Rectangle(Location, new Size(LogoSize, LogoSize));
            var target = HoverLayout.AnchorToolbar(anchor, new Size(BarWidth, BarHeight), area);
            ClientSize = new Size(BarWidth, BarHeight);
            Region = Round(BarWidth, BarHeight, 24);
            Location = target;
        } else {
            foreach (Control c in Controls) if (c != collapsedLogo) c.Hide();
            var newLoc = new Point(Math.Min(area.Right - LogoSize, Left + Width - LogoSize), Top);
            ClientSize = new Size(LogoSize, LogoSize);
            Region = Round(LogoSize, LogoSize, LogoSize);
            Location = HoverLayout.ClampToArea(area, new Rectangle(newLoc, new Size(LogoSize, LogoSize)));
            collapsedLogo.Show();
        }
        preferred = Location;
        if (!instant) Invalidate(true);
    }

    void Place(Point p) {
        var area = Screen.FromPoint(p).WorkingArea;
        Location = HoverLayout.ClampToArea(area, new Rectangle(p, Size));
    }

    protected override void OnPaintBackground(PaintEventArgs e) {
        if (expanded) PaintGlassSurface(e.Graphics, ClientRectangle, theme == AppTheme.Dark);
        else e.Graphics.Clear(theme == AppTheme.Dark ? HoverPalette.Bg(true) : Color.White);
    }

    static int SystemTheme() {
        try {
            object v = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1);
            return v == null ? 1 : Convert.ToInt32(v);
        } catch { return 1; }
    }

    void ApplyTheme(int? system = null) {
        theme = Theme.FromSystem(system ?? SystemTheme());
        bool dark = theme == AppTheme.Dark;
        BackColor = HoverPalette.Bg(dark);
        collapsedLogo.Dark = status.Dark = dark;
        status.ForeColor = HoverPalette.Ink(dark);
        foreach (var b in allButtons) {
            b.Dark = dark;
            b.ForeColor = b == send || dark ? Color.White : HoverPalette.Ink(dark);
        }
        if (consoleForm != null && !consoleForm.IsDisposed) consoleForm.RefreshTheme();
        Invalidate(true);
    }

    void SetStatusKind(RelayStatusKind k) {
        statusKind = k;
        status.Kind = k;
        collapsedLogo.Kind = k;
        collapsedLogo.Invalidate();
        status.Invalidate();
    }

    void UpdateLabels() {
        left.Text = pair.Left + " ▾";
        right.Text = pair.Right + " ▾";
        mode.Text = choice + " ▾";
        send.Enabled = !busy && source != IntPtr.Zero;
    }

    void Hint() {
        SetStatusKind(paused ? RelayStatusKind.Paused : waitingReply ? RelayStatusKind.Waiting : RelayStatusKind.Ready);
        status.ForeColor = HoverPalette.Muted(theme == AppTheme.Dark);
        tips.SetToolTip(status, "");
        status.Text = waitingReply ? "Waiting for reply…"
            : choice == "Auto" ? (copied ? "Copy ready" : "Ready")
            : choice;
    }

    void Feedback(string text) {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired) { BeginInvoke(new Action<string>(Feedback), text); return; }
        reset = DateTime.UtcNow.AddSeconds(6);
        lastStatusText = text;
        string compact = text;
        if (text.StartsWith(Transfer.Incomplete)) compact = "Incomplete message";
        else if (text.StartsWith(Transfer.UnsentDraft)) compact = "Existing draft";
        else if (text == SmartExtract.ConfidenceMessage) compact = "No finished reply";
        else if (text.StartsWith("Could not verify")) compact = "Select or copy reply";
        else if (text.StartsWith("Chat unavailable")) compact = "Connection unavailable";
        else if (text.StartsWith("Checking the complete")) compact = "Checking…";
        else if (text.StartsWith("Submitted ")) compact = "Sent ✓";
        else if (text.StartsWith("Check ")) compact = "Submitted — unconfirmed";
        else if (text.StartsWith("Selection") || text.StartsWith("Clipboard") || text.StartsWith("Reply"))
            compact = text.Replace("characters", "chars");

        bool isError = text.StartsWith(Transfer.Incomplete) || text.StartsWith("Could not ") ||
            text.StartsWith("Chat unavailable") || text.StartsWith("Chat changed") ||
            text.StartsWith("Clipboard changed") || text.StartsWith("Focus changed") ||
            text.StartsWith("Select ") || text.StartsWith("Open ") ||
            text.StartsWith("Reply changed") || text.StartsWith("Source changed") ||
            text.StartsWith("No ") || text.StartsWith("Nothing ") ||
            text.StartsWith("Connection unavailable") || text.StartsWith("Release keys");
        bool isWarn = text.StartsWith(Transfer.UnsentDraft) || text.StartsWith("Still generating") ||
            text.StartsWith("Destination busy") || text.StartsWith("Check ") ||
            text.StartsWith("Waiting for reply") || text.StartsWith("Submitted —");
        bool isOk = text.StartsWith("Submitted in ") || text.StartsWith("Copied ") ||
            text.StartsWith("Saved.") || text == "Sent" || text == "Sent ✓";
        bool isBusy = text.StartsWith("Reading") || text.StartsWith("Sending") || text.StartsWith("Checking");

        bool dark = theme == AppTheme.Dark;
        SetStatusKind(isError ? RelayStatusKind.Error : isWarn ? RelayStatusKind.Waiting : isBusy ? RelayStatusKind.Busy : RelayStatusKind.Ready);
        status.ForeColor = isError ? HoverPalette.Red(dark)
            : isWarn ? HoverPalette.Amber(dark)
            : isOk ? HoverPalette.Green(dark)
            : isBusy ? HoverPalette.Accent(dark)
            : HoverPalette.Ink(dark);
        status.Text = compact;
        tips.SetToolTip(status, text);
        if (isError) LogDiagnostic(text, 0, choice);
    }

    void LogDiagnostic(string text, long elapsedMs = 0, string transport = "") {
        try {
            Directory.CreateDirectory(dataDir);
            string safe = text.Replace('\r', ' ').Replace('\n', ' ');
            if (safe.Length > 120) safe = safe.Substring(0, 120);
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | " + pair.Left + " -> " + pair.Right
                + (String.IsNullOrEmpty(transport) ? "" : " | " + transport)
                + (elapsedMs > 0 ? " | " + elapsedMs + "ms" : "") + " | " + safe;
            File.AppendAllLines(diagFile, new[] { line });
            var lines = File.ReadAllLines(diagFile);
            if (lines.Length > 150) File.WriteAllLines(diagFile, lines.Skip(lines.Length - 100));
        } catch {}
    }

    void Pick(Button button) {
        if (busy) return;
        menu.Items.Clear();
        var entries = button == mode
            ? new[] { "Auto", "Selection", "Clipboard", "Prompt", "Reply", "Screen OCR" }
            : Bridge.Names;
        foreach (var entry in entries) {
            var item = new ToolStripMenuItem(entry);
            item.Checked = entry == (button == mode ? choice : button == left ? pair.Left : pair.Right);
            item.Enabled = button != right || entry != pair.Left;
            item.Click += (s, e) => {
                if (button == mode) { choice = entry; Hint(); }
                else if (button == right) { pair.Right = entry; SavePair(); Hint(); }
                else { try { Bridge.Activate(entry, false); } catch { Feedback("Open " + entry); } }
                UpdateLabels();
            };
            menu.Items.Add(item);
        }
        if (button == mode) {
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Select reply area (Ctrl+Alt+O)", null, (s, e) => {
                if (source != IntPtr.Zero) RunRegionOcr(source, pair.Left, pair.Right);
                else Feedback("Open a supported chat first.");
            });
            menu.Items.Add("Open Console (Ctrl+Alt+C)", null, (s, e) => ToggleConsole());
        }
        menu.Show(button, new Point(0, button.Height + 3));
    }

    bool SyncSourceFromForeground() {
        var fg = Bridge.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == Handle || (consoleForm != null && fg == consoleForm.Handle))
            return source != IntPtr.Zero;
        string active = Bridge.Identify(fg);
        if (active == null || !IsAppEnabled(active)) return false;
        source = fg;
        if (pair.Left != active) { pair.Follow(active); SavePair(); }
        UpdateLabels();
        return true;
    }

    bool HotkeyDebounced() {
        var now = DateTime.UtcNow;
        if ((now - lastHotkeyAction).TotalMilliseconds < 350) return true;
        lastHotkeyAction = now;
        return false;
    }

    void HotkeyToggle() {
        if (busy || saving) return;
        if (paused) {
            visibility.Enable();
            UpdateSwitch();
            WritePref(visibilityFile, "auto");
            Show();
            SetExpanded(true);
            return;
        }
        if (!Visible) {
            Show();
            SetExpanded(true);
            return;
        }
        SetExpanded(!expanded);
    }

    void HotkeySend() {
        if (busy || saving || HotkeyDebounced()) return;
        if (!SyncSourceFromForeground()) { Feedback("Open a supported chat first."); return; }
        Share(null, EventArgs.Empty);
    }

    void HotkeyRegionOcr() {
        if (busy || saving || HotkeyDebounced()) return;
        if (!SyncSourceFromForeground()) { Feedback("Open a supported chat first."); return; }
        RunRegionOcr(source, pair.Left, pair.Right);
    }

    void ToggleConsole() {
        if (consoleForm == null || consoleForm.IsDisposed) {
            consoleForm = new ConsoleForm(this, brandLogo);
        }
        if (consoleForm.Visible) {
            consoleForm.Hide();
        } else {
            consoleForm.PositionNearWidget();
            consoleForm.RefreshTheme();
            consoleForm.Show();
            consoleForm.BringToFront();
        }
    }

    void CancelPending() {
        waitingReply = false;
        if (ocrCts != null) { try { ocrCts.Cancel(); ocrCts.Dispose(); } catch {} ocrCts = null; }
        if (swrCts != null) { try { swrCts.Cancel(); swrCts.Dispose(); } catch {} swrCts = null; }
        Hint();
    }

    void Dismiss() {
        if (busy || saving) return;
        CancelPending();
        pinned = false;
        visibility.CloseVisit(source, Bridge.ContextKey(source, pair.Left));
        Bridge.IgnoreClipboard();
        Hide();
    }

    void ToggleOverlay() {
        if (busy || saving) return;
        CancelPending();
        pinned = false;
        visibility.Toggle();
        UpdateSwitch();
        Bridge.IgnoreClipboard();
        WritePref(visibilityFile, paused ? "off" : "auto");
        if (paused) {
            SetStatusKind(RelayStatusKind.Paused);
            Hide();
            if (consoleForm != null && consoleForm.Visible) consoleForm.Hide();
        } else {
            Show();
            Follow(null, null);
        }
    }

    void UpdateSwitch() {
        automatic.Checked = visibility.Enabled;
        tray.Text = paused ? "AI-Continuity | Paused (Ctrl+Alt+Space)" : "AI-Continuity | Ready (Ctrl+Alt+Space)";
    }

    void SavePair() {
        try {
            Directory.CreateDirectory(dataDir);
            File.WriteAllLines(config, new[] { pair.Left, pair.Right, preferred.X.ToString(), preferred.Y.ToString() });
        } catch {}
    }

    void SaveText(object sender, EventArgs e) {
        if (busy || saving) return;
        saving = true;
        try {
            using (var dlg = new SaveFileDialog { FileName = "AI-prompt.txt", Filter = "Text file|*.txt", DefaultExt = "txt" }) {
                if (dlg.ShowDialog() != DialogResult.OK) return;
                if (File.Exists(dlg.FileName)) { Feedback("Choose a new filename."); return; }
                Bridge.Export(dlg.FileName);
                save.Hide();
                Feedback("Saved.");
            }
        } catch { Feedback("Could not save."); }
        finally { saving = false; }
    }

    async void CopyReply() {
        if (busy || saving) return;
        if (!SyncSourceFromForeground() || source == IntPtr.Zero) { Feedback("Open a supported chat first."); return; }
        var hwnd = source; string from = pair.Left;
        busy = true; UpdateLabels();
        try {
            Feedback("Reading reply…");
            var cap = await Bridge.CaptureSmartAsync(hwnd, from, choice, Visible ? Bounds : Rectangle.Empty, CancellationToken.None, Feedback);
            if (String.IsNullOrWhiteSpace(cap.Text)) { Feedback("No finished reply"); return; }
            Clipboard.SetText(Theme.NormalizeNewlines(cap.Text), TextDataFormat.UnicodeText);
            Bridge.IgnoreClipboard();
            Feedback("Copied " + cap.Text.Length.ToString("N0") + " chars");
        } catch (Exception ex) { Feedback(ex.Message); }
        finally { busy = false; UpdateLabels(); Follow(null, null); }
    }

    async void RunRegionOcr(IntPtr hwnd, string from, string dest) {
        if (busy || saving) return;
        busy = true; save.Hide(); UpdateLabels(); send.Text = "…";
        bool wasVisible = Visible;
        if (ocrCts != null) { try { ocrCts.Cancel(); ocrCts.Dispose(); } catch {} }
        ocrCts = new CancellationTokenSource();
        var ct = ocrCts.Token;
        var sw = Stopwatch.StartNew();
        try {
            string expectedChat = Bridge.ContextKey(hwnd, from);
            var target = backgroundDelivery ? Bridge.PinDevin(dest) : null;
            if (expectedChat == null) { Feedback("Nothing shared"); return; }
            if (wasVisible) Hide();
            await Task.Delay(80);
            var region = ScreenCapture.SelectRegionInteractive(null);
            if (region.IsEmpty) { Feedback("Nothing shared"); return; }
            if (Bridge.GetForegroundWindow() != hwnd || Bridge.ContextKey(hwnd, from) != expectedChat) {
                Feedback("Source changed."); return;
            }
            var capture = Bridge.CaptureOcrAsync(hwnd, from, region, true, ct, Feedback);
            if (wasVisible && !paused) Show();
            var outcome = await capture;
            await DeliverOutcome(outcome, from, dest, target, ct, hwnd, sw);
        } catch (OperationCanceledException) {
            Feedback("Nothing shared");
        } catch (Exception ex) {
            Feedback(ex.Message);
        } finally {
            if (wasVisible && !Visible && !paused) Show();
            Bridge.IgnoreClipboard(); copied = false; busy = false; send.Text = "Send →"; UpdateLabels(); Follow(null, null);
        }
    }

    async Task DeliverOutcome(CaptureOutcome outcome, string from, string dest, Bridge.DevinTarget target, CancellationToken ct, IntPtr restoreHwnd, Stopwatch sw) {
        ct.ThrowIfCancellationRequested();
        if (String.IsNullOrWhiteSpace(outcome.Text)) {
            Feedback(String.IsNullOrEmpty(outcome.Message) ? "No finished reply" : outcome.Message);
            return;
        }
        Bridge.Guard(outcome.Text);
        Feedback("Sending…");
        string result = await Bridge.Deliver(dest, outcome.Text, Feedback, target, ct, backgroundDelivery, restoreHwnd);
        sw.Stop();
        lastElapsedMs = sw.ElapsedMilliseconds;
        bool ok = result.StartsWith("Submitted ", StringComparison.Ordinal);
        string deliveryTag = result.Contains("[DevinBG]") ? "DevinBG" : result.Contains("(CDP)") ? "CDP" : "UIA";
        HistoryStore.Record(new HistoryEntry {
            Source = from,
            Destination = dest,
            CaptureMethod = outcome.SourceKind,
            Chars = outcome.Text.Length,
            DeliveryMethod = deliveryTag,
            ElapsedMs = sw.ElapsedMilliseconds,
            Status = ok ? "Sent" : result.StartsWith("Check ") ? "Unconfirmed" : "Blocked",
            ErrorCategory = ok ? "" : result
        });
        LogDiagnostic(ok ? "Sent" : result, sw.ElapsedMilliseconds, deliveryTag);
        Feedback(ok ? "Sent ✓" : result);
        if (result.StartsWith(Transfer.Incomplete, StringComparison.Ordinal) && Bridge.CanExport()) {
            save.Show();
            reset = DateTime.UtcNow.AddSeconds(30);
        }
    }

    async void ScheduleSendWhenReady(IntPtr hwnd, string from, string dest, string expectedChat) {
        if (waitingReply) return;
        waitingReply = true;
        swrCts = new CancellationTokenSource();
        var ct = swrCts.Token;
        Feedback("Waiting for reply…");
        try {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 90000) {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(750, ct);
                if (Bridge.ContextKey(hwnd, from) != expectedChat) { Feedback("Chat changed. Cancelled."); return; }
                if (!Bridge.IsGenerating(hwnd, from)) {
                    waitingReply = false;
                    Share(null, EventArgs.Empty);
                    return;
                }
            }
            Feedback("Still generating");
        } catch (OperationCanceledException) {
            Feedback("Nothing shared");
        } finally {
            waitingReply = false;
        }
    }

    async void Share(object sender, EventArgs e) {
        if (busy || saving) return;
        if (!SyncSourceFromForeground() || source == IntPtr.Zero) {
            Feedback("Open a supported chat first."); return;
        }
        var hwnd = source;
        string from = pair.Left, dest = pair.Right;
        string expectedChat = Bridge.ContextKey(hwnd, from);

        // Phase 11: Send when ready if AI is currently streaming.
        if (choice == "Auto" && sendWhenReady && Bridge.IsGenerating(hwnd, from)) {
            ScheduleSendWhenReady(hwnd, from, dest, expectedChat);
            return;
        }

        busy = true; save.Hide(); UpdateLabels(); send.Text = "…";
        if (ocrCts != null) { try { ocrCts.Cancel(); ocrCts.Dispose(); } catch {} }
        ocrCts = new CancellationTokenSource();
        var ct = ocrCts.Token;
        var sw = Stopwatch.StartNew();
        try {
            var target = backgroundDelivery ? Bridge.PinDevin(dest) : null;
            Feedback(choice == "Screen OCR" ? "Reading screen…" : "Reading reply…");
            var overlayRect = Visible ? new Rectangle(Location, Size) : Rectangle.Empty;
            var outcome = await Bridge.CaptureSmartAsync(hwnd, from, choice, overlayRect, ct, Feedback);
            if (Bridge.GetForegroundWindow() != hwnd || Bridge.Identify(hwnd) != from || Bridge.ContextKey(hwnd, from) != expectedChat) {
                Feedback("Chat changed."); return;
            }
            await DeliverOutcome(outcome, from, dest, target, ct, hwnd, sw);
        } catch (OperationCanceledException) {
            Feedback("Nothing shared");
        } catch (Exception ex) {
            if (ex.Message.StartsWith("Still generating", StringComparison.Ordinal) && sendWhenReady) {
                ScheduleSendWhenReady(hwnd, from, dest, expectedChat);
            } else {
                Feedback(ex.GetType() == typeof(Exception) || ex is ReplyUnavailableException ? ex.Message : "Connection unavailable");
            }
        } finally {
            Bridge.IgnoreClipboard(); copied = false; busy = false; send.Text = "Send →"; UpdateLabels(); Follow(null, null);
        }
    }

    async void Follow(object sender, EventArgs e) {
        if (paused || busy || saving || checking || dragging || menu.Visible) return;
        if (save.Visible && (!Bridge.CanExport() || DateTime.UtcNow >= reset)) save.Hide();
        if (DateTime.UtcNow >= reset && !waitingReply) Hint();
        var hwnd = Bridge.GetForegroundWindow();
        if (hwnd == Handle || (consoleForm != null && consoleForm.Visible && hwnd == consoleForm.Handle)) return;
        checking = true;
        try {
            string active = await Task.Run(() => Bridge.Identify(hwnd));
            if (busy || paused || menu.Visible || hwnd != Bridge.GetForegroundWindow()) return;
            if (active != null && !IsAppEnabled(active)) active = null;
            copied = Bridge.ObserveClipboard(hwnd, active);
            if (!visibility.ShouldShow(hwnd, Bridge.ContextKey(hwnd, active))) {
                if (pinned || (consoleForm != null && consoleForm.Visible)) {
                    if (!Visible) Show();
                    return;
                }
                source = IntPtr.Zero;
                if (Visible) Hide();
                return;
            }
            bool switched = source != hwnd || pair.Left != active;
            bool barProbe = lastBarHwnd != hwnd || lastBarSite != active || DateTime.UtcNow >= nextBarCheck;
            if (barProbe) {
                lastBarHwnd = hwnd; lastBarSite = active;
                nextBarCheck = DateTime.UtcNow.AddSeconds(1.5);
                browserBar = Bridge.Web(active) ? await Task.Run(() => Bridge.BrowserBar(hwnd, active)) : Rectangle.Empty;
                if (busy || paused || dragging || menu.Visible || hwnd != Bridge.GetForegroundWindow() || active != Bridge.Identify(hwnd)) return;
            }
            if (!pinned && yieldToWeb && Bridge.Web(active) && !browserBar.IsEmpty) {
                source = IntPtr.Zero;
                if (Visible) Hide();
                return;
            }
            if (pinned && (switched || !(yieldToWeb && Bridge.Web(active) && !browserBar.IsEmpty))) pinned = false;
            if (!switched && Visible && send.Enabled) return;
            source = hwnd;
            if (pair.Left != active) { pair.Follow(active); SavePair(); }
            UpdateLabels();
            if (!Visible) Show();
        } finally { checking = false; }
    }

    // ---- ConsoleForm.IHost implementation ----
    public string SourceName { get { return pair.Left; } }
    public string DestName { get { return pair.Right; } }
    public string CaptureMode { get { return choice; } }
    public string LastStatus { get { return lastStatusText; } }
    public long LastElapsedMs { get { return lastElapsedMs; } }
    public bool DarkMode { get { return theme == AppTheme.Dark; } }
    public Rectangle AnchorWidgetBounds { get { return Bounds; } }
    public string HotkeySummary {
        get {
            return "Space:" + (hkToggle ? "OK" : "!") + " S:" + (hkSend ? "OK" : "!")
                + " O:" + (hkOcr ? "OK" : "!") + " C:" + (hkConsole ? "OK" : "!");
        }
    }
    public bool BackgroundDelivery {
        get { return backgroundDelivery; }
        set { backgroundDelivery = value; bgItem.Checked = value; WritePref(backgroundFile, value ? "on" : "off"); }
    }
    public bool YieldToChrome {
        get { return yieldToWeb; }
        set { yieldToWeb = value; yieldItem.Checked = value; WritePref(yieldFile, value ? "on" : "off"); nextBarCheck = DateTime.MinValue; Follow(null, null); }
    }
    public bool StartWithWindows {
        get { return IsAutoStart(); }
        set { SetAutoStart(value); }
    }
    public bool PreserveMarkers {
        get { return preserveMarkers; }
        set { preserveMarkers = value; Bridge.PreserveMarkers = value; WritePref(markersFile, value ? "on" : "off"); }
    }
    public bool SendWhenReadyEnabled {
        get { return sendWhenReady; }
        set { sendWhenReady = value; WritePref(swrFile, value ? "on" : "off"); }
    }
    public bool OcrFallbackEnabled {
        get { return ocrFallback; }
        set { ocrFallback = value; Bridge.Rules().OcrEnabled = value; WritePref(ocrFile, value ? "on" : "off"); }
    }
    public bool IsAppEnabled(string site) { return !disabledApps.Contains(site); }
    public void SetAppEnabled(string site, bool enabled) {
        if (enabled) disabledApps.Remove(site); else disabledApps.Add(site);
        try { Directory.CreateDirectory(dataDir); File.WriteAllLines(appsFile, disabledApps.ToArray()); } catch {}
    }
    public void TriggerSend() { Share(null, EventArgs.Empty); }
    public void TriggerCopy() { CopyReply(); }
    public void TriggerRegionOcr() { if (source != IntPtr.Zero) RunRegionOcr(source, pair.Left, pair.Right); else Feedback("Open a supported chat first."); }
    public void ResetPosition() {
        var area = Screen.PrimaryScreen.WorkingArea;
        preferred = new Point(area.Right - Size.Width - 24, area.Top + 124);
        Place(preferred);
        SavePair();
    }
    public void IgnoreClipboardSelf() { Bridge.IgnoreClipboard(); }

    bool IsAutoStart() {
        try {
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, false)) {
                var v = k == null ? null : k.GetValue(RunName) as string;
                return !String.IsNullOrEmpty(v) && v.Trim('"').Equals(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);
            }
        } catch { return false; }
    }
    void SetAutoStart(bool enable) {
        try {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey)) {
                if (enable) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue(RunName, false);
            }
            startWinItem.Checked = IsAutoStart();
        } catch {}
    }

    internal static Point FreePosition(Rectangle area, Rectangle bar, Rectangle occupied) {
        var p = HoverLayout.ClampToArea(area, bar);
        if (occupied.IsEmpty || !new Rectangle(p, bar.Size).IntersectsWith(occupied)) return p;
        var alternatives = new[] {
            new Point(p.X, occupied.Top - bar.Height - 10),
            new Point(p.X, occupied.Bottom + 10),
            new Point(occupied.Left - bar.Width - 10, p.Y),
            new Point(occupied.Right + 10, p.Y)
        };
        return alternatives.Where(x => area.Contains(new Rectangle(x, bar.Size)))
            .OrderBy(x => Math.Abs(x.X - p.X) + Math.Abs(x.Y - p.Y)).DefaultIfEmpty(p).First();
    }

    [STAThread] static int Main(string[] args) {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length == 1 && (args[0] == "--check" || args[0] == "--check-copy")) {
            Bridge.Test(); Console.WriteLine(Bridge.Diagnose(args[0] == "--check-copy")); return 0;
        }
        if (args.Length == 1 && args[0] == "--test") {
            Bridge.Test();
            using (var form = new Overlay()) {
                if (form.Size.Width != LogoSize || form.Size.Height != LogoSize)
                    throw new Exception("Initial collapsed logo size failed");
                form.SetExpanded(true, true);
                if (form.Size.Width != BarWidth || form.Size.Height != BarHeight)
                    throw new Exception("Expanded toolbar size failed");
                if (form.left.Right >= form.send.Left || form.send.Right >= form.right.Left)
                    throw new Exception("Toolbar control overlap");
                form.SetExpanded(false, true);
                if (form.Size.Width != LogoSize)
                    throw new Exception("Collapse failed");
            }
            return 0;
        }
        if (args.Length == 1 && args[0] == "--probe") return Bridge.Probe();
        if (args.Length == 1 && args[0] == "--ocr-bench") return OcrBench.Run();
        if (args.Length == 1 && args[0].StartsWith("--preview")) {
            string mode = args[0];
            bool dark = !mode.Contains("light");
            string outPath = Path.Combine(Path.GetTempPath(), "aicont-desktop-preview.png");
            using (var form = new Overlay()) {
                form.ApplyTheme(dark ? 0 : 1);
                if (mode.StartsWith("--preview-console-")) {
                    string page = mode.EndsWith("prompt") ? "Create AI Prompt"
                        : mode.EndsWith("apps") ? "AI Applications"
                        : mode.EndsWith("diag") ? "Diagnostics"
                        : "Overview";
                    using (var cf = new ConsoleForm(form, form.brandLogo)) {
                        cf.SavePreview(outPath, page, dark);
                    }
                    return 0;
                }
                form.Location = new Point(-30000, -30000);
                form.Shown += (s, e) => form.timer.Stop();
                form.Show();
                bool isCollapsed = mode.Contains("collapsed");
                form.SetExpanded(!isCollapsed, true);
                form.source = (IntPtr)1; form.UpdateLabels(); form.Hint();
                using (var b = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(b, form.ClientRectangle);
                    b.Save(outPath);
                }
            }
            return 0;
        }
        bool first;
        using (var mutex = new Mutex(true, @"Local\AIContinuityDesktopOverlay", out first)) {
            if (!first) return 0;
            Application.Run(new Overlay(true));
        }
        return 0;
    }
}
