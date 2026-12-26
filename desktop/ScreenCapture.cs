using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Bounded, DPI-aware, multi-monitor in-memory screen region capture + lightweight
// drag-to-select overlay. Never captures continuously and never writes to disk.
internal static class ScreenCapture {
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    public static Rectangle WindowBounds(IntPtr hwnd) {
        if (hwnd == IntPtr.Zero) return Rectangle.Empty;
        RECT r;
        if (!GetWindowRect(hwnd, out r)) return Rectangle.Empty;
        if (r.Right <= r.Left || r.Bottom <= r.Top) return Rectangle.Empty;
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    public static Rectangle ClampToVirtualScreen(Rectangle region) {
        var vs = SystemInformation.VirtualScreen;
        var clamped = Rectangle.Intersect(vs, region);
        return clamped.Width >= 8 && clamped.Height >= 8 ? clamped : Rectangle.Empty;
    }

    public static Bitmap CaptureRegion(Rectangle region) {
        var rect = ClampToVirtualScreen(region);
        if (rect.IsEmpty) throw new ArgumentException("Capture region is outside the screen.");
        // Format32bppRgb matches PowerOCR NativeSelectionWindow so GDI zero-alpha
        // pixels never turn transparent during compositing or OCR encoding.
        var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppRgb);
        try {
            using (var g = Graphics.FromImage(bmp)) {
                g.CopyFromScreen(rect.Location, Point.Empty, rect.Size, CopyPixelOperation.SourceCopy);
            }
            return bmp;
        } catch {
            bmp.Dispose();
            throw;
        }
    }

    // Show a lightweight multi-monitor drag-selection surface. Returns the
    // selected screen rectangle, or Rectangle.Empty if cancelled with Escape / right-click.
    public static Rectangle SelectRegionInteractive(IWin32Window owner) {
        using (var picker = new RegionPickerForm()) {
            var dr = owner != null ? picker.ShowDialog(owner) : picker.ShowDialog();
            return dr == DialogResult.OK ? picker.SelectedScreenRect : Rectangle.Empty;
        }
    }

    sealed class RegionPickerForm : Form {
        public Rectangle SelectedScreenRect { get; private set; }
        Bitmap snapshot;
        Point start, current;
        bool dragging;
        readonly Rectangle bounds;

        public RegionPickerForm() {
            bounds = SystemInformation.VirtualScreen;
            SelectedScreenRect = Rectangle.Empty;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            Cursor = Cursors.Cross;
            KeyPreview = true;
            snapshot = CaptureRegion(bounds);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.KeyCode == Keys.Escape) {
                SelectedScreenRect = Rectangle.Empty;
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Right) {
                SelectedScreenRect = Rectangle.Empty;
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            if (e.Button == MouseButtons.Left) {
                start = current = e.Location;
                dragging = true;
                Invalidate();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            if (dragging) {
                current = e.Location;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            if (!dragging) return;
            dragging = false;
            var r = Normalize(start, e.Location);
            if (r.Width >= 12 && r.Height >= 12) {
                SelectedScreenRect = new Rectangle(bounds.X + r.X, bounds.Y + r.Y, r.Width, r.Height);
                DialogResult = DialogResult.OK;
            } else {
                SelectedScreenRect = Rectangle.Empty;
                DialogResult = DialogResult.Cancel;
            }
            Close();
        }

        static Rectangle Normalize(Point a, Point b) {
            int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
            return new Rectangle(x, y, Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            if (snapshot != null) g.DrawImageUnscaled(snapshot, 0, 0);
            using (var dim = new SolidBrush(Color.FromArgb(115, 10, 14, 22))) {
                if (dragging) {
                    var sel = Normalize(start, current);
                    using (var rgn = new Region(ClientRectangle)) {
                        rgn.Exclude(sel);
                        g.FillRegion(dim, rgn);
                    }
                    if (snapshot != null && sel.Width > 0 && sel.Height > 0)
                        g.DrawImage(snapshot, sel, sel, GraphicsUnit.Pixel);
                    using (var pen = new Pen(Color.FromArgb(56, 152, 255), 2f))
                        g.DrawRectangle(pen, sel);
                    string label = sel.Width + " × " + sel.Height;
                    using (var f = new Font("Segoe UI", 11f, FontStyle.Bold))
                    using (var bg = new SolidBrush(Color.FromArgb(210, 16, 24, 40)))
                    using (var fg = new SolidBrush(Color.White)) {
                        var sz = g.MeasureString(label, f);
                        int lx = sel.X;
                        int ly = sel.Y - (int)sz.Height - 8;
                        if (ly < 4) ly = sel.Bottom + 6;
                        g.FillRectangle(bg, lx, ly, sz.Width + 10, sz.Height + 4);
                        g.DrawString(label, f, fg, lx + 5, ly + 2);
                    }
                } else {
                    g.FillRectangle(dim, ClientRectangle);
                    string hint = "Drag over the AI reply area  ·  Esc to cancel";
                    using (var f = new Font("Segoe UI", 13f, FontStyle.Bold))
                    using (var bg = new SolidBrush(Color.FromArgb(210, 16, 24, 40)))
                    using (var fg = new SolidBrush(Color.White)) {
                        var sz = g.MeasureString(hint, f);
                        var area = Screen.FromPoint(Cursor.Position).Bounds;
                        int hx = (area.X - bounds.X) + (area.Width - (int)sz.Width - 24) / 2;
                        int hy = (area.Y - bounds.Y) + 36;
                        g.FillRectangle(bg, hx, hy, sz.Width + 24, sz.Height + 12);
                        g.DrawString(hint, f, fg, hx + 12, hy + 6);
                    }
                }
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing && snapshot != null) {
                snapshot.Dispose();
                snapshot = null;
            }
            base.Dispose(disposing);
        }
    }
}
