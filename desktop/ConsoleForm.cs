using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

// Integrated Hover-inspired AI-Continuity Console control panel.
// Layout & palette tokens adapted from promptadvisers/hover (MIT License,
// public/console.js & public/theme.css). Uses AI-Continuity's original green logo.
internal sealed class ConsoleForm : Form {
    internal interface IHost {
        string SourceName { get; }
        string DestName { get; }
        string CaptureMode { get; }
        string LastStatus { get; }
        long LastElapsedMs { get; }
        string HotkeySummary { get; }
        bool DarkMode { get; }
        bool BackgroundDelivery { get; set; }
        bool YieldToChrome { get; set; }
        bool StartWithWindows { get; set; }
        bool PreserveMarkers { get; set; }
        bool SendWhenReadyEnabled { get; set; }
        bool OcrFallbackEnabled { get; set; }
        bool IsAppEnabled(string site);
        void SetAppEnabled(string site, bool enabled);
        void TriggerSend();
        void TriggerCopy();
        void TriggerRegionOcr();
        void ResetPosition();
        void IgnoreClipboardSelf();
        Rectangle AnchorWidgetBounds { get; }
    }

    static readonly string[] NavItems = {
        "Overview",
        "AI Applications",
        "Create AI Prompt",
        "Capture & OCR",
        "Transfer History",
        "Automation",
        "Diagnostics",
        "Settings"
    };

    readonly IHost host;
    readonly Bitmap logo;
    readonly Panel header = new Panel();
    readonly Panel nav = new Panel();
    readonly Panel body = new Panel();
    readonly Label titleLbl = new Label();
    readonly Label statusLbl = new Label();
    readonly List<Button> navBtns = new List<Button>();
    string currentPage = "Overview";
    bool dark;

    // Create AI Prompt state
    ComboBox promptApp, promptVariant;
    TextBox promptCustom, promptOutput;
    CheckBox promptRefCheck;
    string promptRefId = "";

    public ConsoleForm(IHost host, Bitmap logoBitmap) {
        this.host = host;
        this.logo = logoBitmap;
        dark = host.DarkMode;

        Text = "AI-Continuity Console";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(640, 660);
        MinimumSize = new Size(560, 520);
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);

        BuildChrome();
        ApplyPalette();
        PositionNearWidget();
        SelectPage("Overview");
    }

    protected override CreateParams CreateParams {
        get {
            var cp = base.CreateParams;
            cp.Style |= 0x00040000; // WS_THICKFRAME (resizable)
            return cp;
        }
    }

    void BuildChrome() {
        header.Dock = DockStyle.Top;
        header.Height = 52;
        header.Padding = new Padding(14, 8, 10, 8);
        header.Paint += (s, e) => {
            using (var p = new Pen(HoverPalette.Line(dark)))
                e.Graphics.DrawLine(p, 0, header.Height - 1, header.Width, header.Height - 1);
        };

        var pic = new PictureBox {
            Bounds = new Rectangle(12, 11, 28, 28),
            SizeMode = PictureBoxSizeMode.Zoom,
            Image = logo,
            BackColor = Color.Transparent
        };
        header.Controls.Add(pic);

        titleLbl.Text = "AI-Continuity";
        titleLbl.Bounds = new Rectangle(48, 8, 220, 20);
        titleLbl.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
        header.Controls.Add(titleLbl);

        statusLbl.Text = "● Connected";
        statusLbl.Bounds = new Rectangle(48, 28, 260, 16);
        statusLbl.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
        header.Controls.Add(statusLbl);

        var btnClose = MakeFlatBtn("×", 28, 28);
        btnClose.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnClose.Location = new Point(header.Width - 38, 12);
        btnClose.Click += (s, e) => Hide();
        header.Controls.Add(btnClose);

        var btnMin = MakeFlatBtn("−", 28, 28);
        btnMin.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnMin.Location = new Point(header.Width - 70, 12);
        btnMin.Click += (s, e) => Hide();
        header.Controls.Add(btnMin);

        // Allow dragging Console by header bar.
        Point dragOffset = Point.Empty;
        bool dragging = false;
        header.MouseDown += (s, e) => {
            if (e.Button == MouseButtons.Left) {
                dragging = true;
                dragOffset = new Point(Cursor.Position.X - Left, Cursor.Position.Y - Top);
            }
        };
        header.MouseMove += (s, e) => {
            if (dragging) Location = new Point(Cursor.Position.X - dragOffset.X, Cursor.Position.Y - dragOffset.Y);
        };
        header.MouseUp += (s, e) => { dragging = false; };

        nav.Dock = DockStyle.Left;
        nav.Width = 148;
        nav.Padding = new Padding(8, 10, 8, 10);
        nav.Paint += (s, e) => {
            using (var p = new Pen(HoverPalette.Line(dark)))
                e.Graphics.DrawLine(p, nav.Width - 1, 0, nav.Width - 1, nav.Height);
        };

        int ny = 10;
        foreach (var name in NavItems) {
            var b = new Button {
                Text = name,
                TextAlign = ContentAlignment.MiddleLeft,
                FlatStyle = FlatStyle.Flat,
                Bounds = new Rectangle(8, ny, 132, 32),
                Font = new Font("Segoe UI", 9.2f, FontStyle.Regular),
                Padding = new Padding(8, 0, 0, 0),
                Cursor = Cursors.Hand,
                TabStop = false,
                UseMnemonic = false,
                Tag = name
            };
            b.FlatAppearance.BorderSize = 0;
            string page = name;
            b.Click += (s, e) => SelectPage(page);
            nav.Controls.Add(b);
            navBtns.Add(b);
            ny += 36;
        }

        body.Dock = DockStyle.Fill;
        body.AutoScroll = true;
        body.Padding = new Padding(14, 12, 14, 14);

        Controls.Add(body);
        Controls.Add(nav);
        Controls.Add(header);

        KeyPreview = true;
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
    }

    Button MakeFlatBtn(string text, int w, int h) {
        var b = new Button {
            Text = text,
            Size = new Size(w, h),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            TabStop = false,
            Font = new Font("Segoe UI", 10f, FontStyle.Bold)
        };
        b.FlatAppearance.BorderSize = 0;
        return b;
    }

    Button MakeActionBtn(string text, bool accent, EventHandler onClick) {
        var b = new Button {
            Text = text,
            AutoSize = true,
            MinimumSize = new Size(92, 30),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            TabStop = false,
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 0, 8, 8),
            BackColor = accent ? HoverPalette.BrandGreen : HoverPalette.Raised(dark),
            ForeColor = accent ? Color.White : HoverPalette.Ink(dark),
            Font = new Font("Segoe UI", 9f, accent ? FontStyle.Bold : FontStyle.Regular)
        };
        b.FlatAppearance.BorderSize = accent ? 0 : 1;
        b.FlatAppearance.BorderColor = HoverPalette.Line(dark);
        if (onClick != null) b.Click += onClick;
        return b;
    }

    Panel MakeCard(int width, int height) {
        var p = new Panel {
            Width = width,
            Height = height,
            BackColor = HoverPalette.PanelHi(dark),
            Padding = new Padding(10),
            Margin = new Padding(0, 0, 0, 8)
        };
        p.Paint += (s, e) => {
            using (var pen = new Pen(HoverPalette.Line(dark)))
                e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
        };
        return p;
    }

    Label MakeHeading(string text, int y) {
        return new Label {
            Text = text,
            Location = new Point(14, y),
            AutoSize = true,
            Font = new Font("Segoe UI", 12f, FontStyle.Bold),
            ForeColor = HoverPalette.Ink(dark)
        };
    }

    Label MakeSub(string text, int x, int y, Color? color = null) {
        return new Label {
            Text = text,
            Location = new Point(x, y),
            AutoSize = true,
            UseMnemonic = false,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular),
            ForeColor = color ?? HoverPalette.Muted(dark)
        };
    }

    public void PositionNearWidget() {
        var w = host.AnchorWidgetBounds;
        var area = Screen.FromRectangle(w.IsEmpty ? Bounds : w).WorkingArea;
        Location = HoverLayout.AnchorConsole(w.IsEmpty ? new Rectangle(area.Right - 60, area.Top + 120, 48, 48) : w, Size, area);
    }

    public void RefreshTheme() {
        dark = host.DarkMode;
        ApplyPalette();
        SelectPage(currentPage);
    }

    void ApplyPalette() {
        BackColor = HoverPalette.Bg(dark);
        ForeColor = HoverPalette.Ink(dark);
        header.BackColor = HoverPalette.PanelHi(dark);
        nav.BackColor = HoverPalette.PanelHi(dark);
        body.BackColor = HoverPalette.Bg(dark);
        titleLbl.ForeColor = HoverPalette.Ink(dark);
        statusLbl.ForeColor = HoverPalette.Green(dark);
        foreach (Control c in header.Controls) {
            if (c is Button) {
                c.BackColor = HoverPalette.PanelHi(dark);
                c.ForeColor = HoverPalette.Muted(dark);
            }
        }
        UpdateNavStyles();
    }

    void UpdateNavStyles() {
        foreach (var b in navBtns) {
            bool active = (string)b.Tag == currentPage;
            b.BackColor = active ? HoverPalette.Raised(dark) : HoverPalette.PanelHi(dark);
            b.ForeColor = active ? HoverPalette.Ink(dark) : HoverPalette.Muted(dark);
            b.Font = new Font("Segoe UI", 9.2f, active ? FontStyle.Bold : FontStyle.Regular);
        }
    }

    public void SelectPage(string name) {
        currentPage = name;
        UpdateNavStyles();
        body.SuspendLayout();
        body.Controls.Clear();
        body.AutoScrollPosition = new Point(0, 0);
        int cw = Math.Max(360, body.ClientSize.Width - 46);
        switch (name) {
            case "Overview": BuildOverview(cw); break;
            case "AI Applications": BuildApps(cw); break;
            case "Create AI Prompt": BuildPromptGenerator(cw); break;
            case "Capture & OCR": BuildCaptureOcr(cw); break;
            case "Transfer History": BuildHistory(cw); break;
            case "Automation": BuildAutomation(cw); break;
            case "Diagnostics": BuildDiagnostics(cw); break;
            case "Settings": BuildSettings(cw); break;
        }
        body.ResumeLayout();
    }

    void BuildOverview(int cw) {
        body.Controls.Add(MakeHeading("Overview", 10));
        var card = MakeCard(cw, 224);
        card.Location = new Point(14, 42);
        string[] rows = {
            "Active source:  " + host.SourceName,
            "Destination:  " + host.DestName,
            "Capture mode:  " + host.CaptureMode,
            "Last status:  " + host.LastStatus + (host.LastElapsedMs > 0 ? " (" + host.LastElapsedMs + " ms)" : ""),
            "Windows OCR:  " + (WinOcrEngine.IsAvailable ? "Available (" + WinOcrEngine.LanguageTag + ")" : "Unavailable"),
            "Tesseract OCR:  " + (TesseractAdapter.IsAvailable ? TesseractAdapter.Version : "Not installed"),
            "Background delivery:  " + (host.BackgroundDelivery ? "Enabled" : "Off"),
            "Hotkeys:  " + host.HotkeySummary
        };
        int ry = 12;
        foreach (var line in rows) {
            card.Controls.Add(MakeSub(line, 12, ry, HoverPalette.Ink(dark)));
            ry += 24;
        }
        body.Controls.Add(card);

        var actions = new FlowLayoutPanel { Location = new Point(14, 278), Width = cw, AutoSize = true, WrapContents = true, MaximumSize = new Size(cw, 0) };
        actions.Controls.Add(MakeActionBtn("Send latest reply", true, (s, e) => host.TriggerSend()));
        actions.Controls.Add(MakeActionBtn("Copy latest reply", false, (s, e) => host.TriggerCopy()));
        actions.Controls.Add(MakeActionBtn("Create AI Prompt", false, (s, e) => SelectPage("Create AI Prompt")));
        actions.Controls.Add(MakeActionBtn("Check connections", false, (s, e) => SelectPage("AI Applications")));
        actions.Controls.Add(MakeActionBtn("Test detection", false, (s, e) => SelectPage("Diagnostics")));
        body.Controls.Add(actions);
    }

    void BuildApps(int cw) {
        body.Controls.Add(MakeHeading("AI Applications", 10));
        var statusList = new Label { Location = new Point(14, 38), AutoSize = true, Text = "Live status (click Refresh to re-scan):", ForeColor = HoverPalette.Muted(dark) };
        body.Controls.Add(statusList);

        int y = 62;
        foreach (var site in Bridge.Names) {
            var snap = Bridge.InspectApp(site);
            var card = MakeCard(cw, 68);
            card.Location = new Point(14, y);
            var chk = new CheckBox {
                Text = site,
                Checked = host.IsAppEnabled(site),
                Location = new Point(10, 8),
                AutoSize = true,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                ForeColor = HoverPalette.Ink(dark)
            };
            string capturedSite = site;
            chk.CheckedChanged += (s, e) => host.SetAppEnabled(capturedSite, chk.Checked);
            card.Controls.Add(chk);

            Color dotColor = !snap.Open ? HoverPalette.Muted(dark)
                : snap.Busy ? HoverPalette.Amber(dark)
                : snap.ReplyAvailable ? HoverPalette.Green(dark)
                : HoverPalette.Accent(dark);
            string flags = (snap.Open ? "Open · " + snap.Detail : "Closed")
                + (snap.ComposerDetected ? " · Composer" : "")
                + (snap.BackgroundSupported ? " · BG" : "")
                + (WinOcrEngine.IsAvailable ? " · OCR" : "");
            var flagLbl = MakeSub(flags, 14, 36, dotColor);
            flagLbl.MaximumSize = new Size(Math.Max(200, cw - 92), 24);
            card.Controls.Add(flagLbl);

            var testBtn = MakeActionBtn("Test", false, (s, e) => {
                var re = Bridge.InspectApp(capturedSite);
                MessageBox.Show(capturedSite + ": " + re.Detail +
                    "\nOpen: " + re.Open + "\nComposer: " + re.ComposerDetected +
                    "\nReply available: " + re.ReplyAvailable + "\nBusy: " + re.Busy,
                    "AI-Continuity — App Test", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
            testBtn.AutoSize = false;
            testBtn.MinimumSize = Size.Empty;
            testBtn.Padding = Padding.Empty;
            testBtn.Size = new Size(60, 28);
            testBtn.Location = new Point(cw - 74, 20);
            card.Controls.Add(testBtn);

            body.Controls.Add(card);
            y += 76;
        }
        var refresh = MakeActionBtn("Refresh status", false, (s, e) => SelectPage("AI Applications"));
        refresh.Location = new Point(14, y + 2);
        body.Controls.Add(refresh);
    }

    void BuildPromptGenerator(int cw) {
        body.Controls.Add(MakeHeading("Create AI Prompt", 10));
        var psub = MakeSub("Copy and paste into any AI chat so replies include exact extractable markers.", 14, 36);
        psub.MaximumSize = new Size(cw, 0);
        body.Controls.Add(psub);

        var row = new FlowLayoutPanel { Location = new Point(14, 64), Width = cw, Height = 34, WrapContents = true, AutoSize = true, MaximumSize = new Size(cw, 0) };
        promptApp = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
        promptApp.Items.Add("Any AI");
        foreach (var n in Bridge.Names) promptApp.Items.Add(n);
        promptApp.SelectedIndex = 0;

        promptVariant = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 132 };
        foreach (var v in PromptProtocol.Variants) promptVariant.Items.Add(v);
        promptVariant.SelectedIndex = 0;

        promptRefCheck = new CheckBox { Text = "Ref ID", AutoSize = true, ForeColor = HoverPalette.Ink(dark), Padding = new Padding(6, 4, 0, 0) };
        row.Controls.Add(promptApp);
        row.Controls.Add(promptVariant);
        row.Controls.Add(promptRefCheck);
        body.Controls.Add(row);

        body.Controls.Add(MakeSub("Custom instruction (optional):", 14, 98));
        promptCustom = new TextBox {
            Location = new Point(14, 118),
            Width = cw,
            BackColor = HoverPalette.PanelHi(dark),
            ForeColor = HoverPalette.Ink(dark),
            BorderStyle = BorderStyle.FixedSingle
        };
        body.Controls.Add(promptCustom);

        promptOutput = new TextBox {
            Location = new Point(14, 150),
            Size = new Size(cw, 290),
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = HoverPalette.PanelHi(dark),
            ForeColor = HoverPalette.Ink(dark),
            Font = new Font("Consolas", 8.8f),
            BorderStyle = BorderStyle.FixedSingle
        };
        body.Controls.Add(promptOutput);

        var regenerate = (Action)(() => {
            promptRefId = promptRefCheck.Checked ? PromptProtocol.GenerateRefId() : "";
            promptOutput.Text = PromptProtocol.Build(
                promptVariant.SelectedItem.ToString(),
                promptApp.SelectedItem.ToString(),
                promptCustom.Text,
                promptRefId).Replace("\n", "\r\n");
        });
        promptVariant.SelectedIndexChanged += (s, e) => regenerate();
        promptApp.SelectedIndexChanged += (s, e) => regenerate();
        promptRefCheck.CheckedChanged += (s, e) => regenerate();
        regenerate();

        var btns = new FlowLayoutPanel { Location = new Point(14, 450), Width = cw, AutoSize = true, WrapContents = true, MaximumSize = new Size(cw, 0) };
        btns.Controls.Add(MakeActionBtn("Copy Prompt", true, (s, e) => {
            if (!String.IsNullOrEmpty(promptOutput.Text)) {
                Clipboard.SetText(promptOutput.Text, TextDataFormat.UnicodeText);
                host.IgnoreClipboardSelf(); // Never let Auto mode forward this setup prompt.
                statusLbl.Text = "● Prompt copied (ignored by Auto)";
            }
        }));
        btns.Controls.Add(MakeActionBtn("Generate", false, (s, e) => regenerate()));
        btns.Controls.Add(MakeActionBtn("Reset", false, (s, e) => {
            promptCustom.Text = "";
            promptVariant.SelectedIndex = 0;
            promptApp.SelectedIndex = 0;
            promptRefCheck.Checked = false;
            regenerate();
        }));
        btns.Controls.Add(MakeActionBtn("Save Template", false, (s, e) => {
            string name = promptVariant.SelectedItem + " (" + promptApp.SelectedItem + ")";
            PromptProtocol.SaveCustom(new PromptTemplate { Name = name, Kind = promptVariant.SelectedItem.ToString(), Body = promptOutput.Text });
            statusLbl.Text = "● Template saved locally";
        }));
        body.Controls.Add(btns);
    }

    void BuildCaptureOcr(int cw) {
        body.Controls.Add(MakeHeading("Capture & OCR", 10));
        var card = MakeCard(cw, 150);
        card.Location = new Point(14, 42);
        card.Controls.Add(MakeSub("Windows.Media.Ocr:  " + (WinOcrEngine.IsAvailable ? "Ready (" + WinOcrEngine.LanguageTag + ", max " + WinOcrEngine.MaxDimension + "px)" : "Unavailable"), 12, 12, HoverPalette.Ink(dark)));
        card.Controls.Add(MakeSub("Tesseract 5 LSTM:  " + (TesseractAdapter.IsAvailable ? TesseractAdapter.Version : "Not installed"), 12, 36, HoverPalette.Ink(dark)));
        var prio = MakeSub("Priority: Selection → Fresh Copy → Marked Reply → Native → Copy btn → WinOCR → Tesseract", 12, 62);
        prio.MaximumSize = new Size(Math.Max(260, cw - 24), 0);
        card.Controls.Add(prio);

        var chkOcr = new CheckBox {
            Text = "Enable automatic OCR fallback in Auto mode",
            Checked = host.OcrFallbackEnabled,
            Location = new Point(12, 88),
            AutoSize = true,
            ForeColor = HoverPalette.Ink(dark)
        };
        chkOcr.CheckedChanged += (s, e) => host.OcrFallbackEnabled = chkOcr.Checked;
        card.Controls.Add(chkOcr);

        var chkMarkers = new CheckBox {
            Text = "Keep AICONTINUITY markers when forwarding",
            Checked = host.PreserveMarkers,
            Location = new Point(12, 114),
            AutoSize = true,
            ForeColor = HoverPalette.Ink(dark)
        };
        chkMarkers.CheckedChanged += (s, e) => host.PreserveMarkers = chkMarkers.Checked;
        card.Controls.Add(chkMarkers);
        body.Controls.Add(card);

        var btns = new FlowLayoutPanel { Location = new Point(14, 206), Width = cw, AutoSize = true, WrapContents = true, MaximumSize = new Size(cw, 0) };
        btns.Controls.Add(MakeActionBtn("Select reply area (Ctrl+Alt+O)", true, (s, e) => {
            Hide();
            host.TriggerRegionOcr();
        }));
        body.Controls.Add(btns);
    }

    void BuildHistory(int cw) {
        body.Controls.Add(MakeHeading("Transfer History", 10));
        body.Controls.Add(MakeSub("Metadata only — message content is never stored.", 14, 36));
        var box = new TextBox {
            Location = new Point(14, 60),
            Size = new Size(cw, 370),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = HoverPalette.PanelHi(dark),
            ForeColor = HoverPalette.Ink(dark),
            Font = new Font("Consolas", 8.5f),
            BorderStyle = BorderStyle.FixedSingle
        };
        var entries = HistoryStore.Load().Reverse<HistoryEntry>().ToList();
        box.Text = entries.Count == 0
            ? "No transfers recorded yet."
            : String.Join("\r\n", entries.Select(h =>
                String.Format("{0} | {1} -> {2} | {3}/{4} | {5} chars | {6}ms | {7}{8}",
                    h.Timestamp, h.Source, h.Destination, h.CaptureMethod, h.DeliveryMethod,
                    h.Chars, h.ElapsedMs, h.Status,
                    String.IsNullOrEmpty(h.ErrorCategory) ? "" : " [" + h.ErrorCategory + "]")));
        body.Controls.Add(box);

        var btns = new FlowLayoutPanel { Location = new Point(14, 442), Width = cw, Height = 40 };
        btns.Controls.Add(MakeActionBtn("Refresh", false, (s, e) => SelectPage("Transfer History")));
        btns.Controls.Add(MakeActionBtn("Clear history", false, (s, e) => { HistoryStore.Clear(); SelectPage("Transfer History"); }));
        body.Controls.Add(btns);
    }

    void BuildAutomation(int cw) {
        body.Controls.Add(MakeHeading("Automation", 10));
        var card = MakeCard(cw, 170);
        card.Location = new Point(14, 42);
        card.Controls.Add(MakeSub("Manual Send (Default): Send runs only when you click or press Ctrl+Alt+S.", 12, 12, HoverPalette.Ink(dark)));
        var chkSwr = new CheckBox {
            Text = "Send when ready (wait if AI is still generating, send once when finished)",
            Checked = host.SendWhenReadyEnabled,
            Location = new Point(12, 42),
            AutoSize = true,
            ForeColor = HoverPalette.Ink(dark)
        };
        chkSwr.CheckedChanged += (s, e) => host.SendWhenReadyEnabled = chkSwr.Checked;
        card.Controls.Add(chkSwr);
        card.Controls.Add(MakeSub("One-way / Two-way autonomous relay: Disabled by default.\r\nRequires explicit opt-in via authorized zero-cost APIs in aicont/.\r\nTransferred messages are never executed automatically.", 12, 82));
        body.Controls.Add(card);
    }

    void BuildDiagnostics(int cw) {
        body.Controls.Add(MakeHeading("Diagnostics", 10));
        var outBox = new TextBox {
            Location = new Point(14, 96),
            Size = new Size(cw, 360),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = HoverPalette.PanelHi(dark),
            ForeColor = HoverPalette.Ink(dark),
            Font = new Font("Consolas", 8.5f),
            BorderStyle = BorderStyle.FixedSingle,
            Text = "Click 'Run self-test' to inspect Windows OCR, Tesseract 5, global hotkeys, and all " + Bridge.Names.Length + " AI applications.\r\n\r\nWindows OCR: " + (WinOcrEngine.IsAvailable ? "OK (" + WinOcrEngine.LanguageTag + ")" : "Unavailable") + "\r\nTesseract 5: " + (TesseractAdapter.IsAvailable ? "OK (" + TesseractAdapter.Version + ")" : "Not installed") + "\r\nHotkeys: " + host.HotkeySummary
        };
        var btns = new FlowLayoutPanel { Location = new Point(14, 42), Width = cw, AutoSize = true, WrapContents = true, MaximumSize = new Size(cw, 0) };
        btns.Controls.Add(MakeActionBtn("Run self-test", true, (s, e) => {
            var lines = new List<string>();
            lines.Add("Windows OCR: " + (WinOcrEngine.IsAvailable ? "OK (" + WinOcrEngine.LanguageTag + ")" : "Unavailable"));
            lines.Add("Tesseract 5: " + (TesseractAdapter.IsAvailable ? "OK (" + TesseractAdapter.Version + ")" : "Not installed"));
            lines.Add("Hotkeys: " + host.HotkeySummary);
            foreach (var n in Bridge.Names) {
                var sp = Bridge.InspectApp(n);
                lines.Add(n + ": " + sp.Detail + " (composer=" + sp.ComposerDetected + ", reply=" + sp.ReplyAvailable + ")");
            }
            outBox.Text = String.Join("\r\n", lines);
        }));
        btns.Controls.Add(MakeActionBtn("Copy report", false, (s, e) => {
            var apps = Bridge.Names.Select(n => {
                var sp = Bridge.InspectApp(n);
                return n + ": " + sp.Detail;
            }).ToList();
            string rep = HistoryStore.SanitizedDiagnosticReport("v0.7.1", WinOcrEngine.IsAvailable, TesseractAdapter.IsAvailable, TesseractAdapter.Version, host.HotkeySummary, apps);
            Clipboard.SetText(rep, TextDataFormat.UnicodeText);
            host.IgnoreClipboardSelf();
            statusLbl.Text = "● Diagnostic report copied";
        }));
        btns.Controls.Add(MakeActionBtn("Open log", false, (s, e) => {
            string p = Path.Combine(Bridge.Local, "AI-Continuity", "diagnostics.log");
            try { if (File.Exists(p)) System.Diagnostics.Process.Start("notepad.exe", p); } catch {}
        }));
        outBox.Select(0, 0);
        body.Controls.Add(btns);
        body.Controls.Add(outBox);
    }

    void BuildSettings(int cw) {
        body.Controls.Add(MakeHeading("Settings", 10));
        var card = MakeCard(cw, 220);
        card.Location = new Point(14, 42);

        var c1 = new CheckBox { Text = "Background delivery (Devin Local, falls back cleanly if needed)", Checked = host.BackgroundDelivery, Location = new Point(12, 14), AutoSize = true, MaximumSize = new Size(Math.Max(260, cw - 24), 0), ForeColor = HoverPalette.Ink(dark) };
        c1.CheckedChanged += (s, e) => host.BackgroundDelivery = c1.Checked;
        var c2 = new CheckBox { Text = "Hide desktop overlay when Chrome bar is visible", Checked = host.YieldToChrome, Location = new Point(12, 46), AutoSize = true, MaximumSize = new Size(Math.Max(260, cw - 24), 0), ForeColor = HoverPalette.Ink(dark) };
        c2.CheckedChanged += (s, e) => host.YieldToChrome = c2.Checked;
        var c3 = new CheckBox { Text = "Start AI-Continuity with Windows", Checked = host.StartWithWindows, Location = new Point(12, 78), AutoSize = true, ForeColor = HoverPalette.Ink(dark) };
        c3.CheckedChanged += (s, e) => host.StartWithWindows = c3.Checked;
        var c4 = new CheckBox { Text = "Keep AICONTINUITY markers when forwarding", Checked = host.PreserveMarkers, Location = new Point(12, 110), AutoSize = true, ForeColor = HoverPalette.Ink(dark) };
        c4.CheckedChanged += (s, e) => host.PreserveMarkers = c4.Checked;

        card.Controls.Add(c1);
        card.Controls.Add(c2);
        card.Controls.Add(c3);
        card.Controls.Add(c4);
        card.Controls.Add(MakeSub("Global shortcuts:  Ctrl+Alt+Space (toggle)  ·  Ctrl+Alt+S (Send)\r\nCtrl+Alt+O (OCR region)  ·  Ctrl+Alt+C (Console)  ·  Esc (cancel/collapse)", 12, 148));
        body.Controls.Add(card);

        var resetBtn = MakeActionBtn("Reset widget position", false, (s, e) => host.ResetPosition());
        resetBtn.Location = new Point(14, 278);
        body.Controls.Add(resetBtn);
    }

    public void SavePreview(string path, string pageName, bool darkMode) {
        dark = darkMode;
        ApplyPalette();
        SelectPage(pageName);
        Location = new Point(-30000, -30000);
        Show();
        Application.DoEvents();
        using (var bmp = new Bitmap(Width, Height)) {
            DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
            bmp.Save(path);
        }
        Hide();
    }
}
