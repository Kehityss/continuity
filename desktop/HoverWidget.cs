using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

// Adapted from promptadvisers/hover (MIT License, rev de6046f774b049f9bd3f4b0a071c3c3bdb0378a9):
//   - public/widget.js (widgetGesture 4px drag threshold + click suppression)
//   - public/theme.css (light & dark palette tokens)
// Branding uses AI-Continuity's original green logo (#007563, extension/icon128.png).

internal enum RelayStatusKind { Ready, Busy, Waiting, Error, Paused }

internal static class HoverPalette {
    public static readonly Color BrandGreen = Color.FromArgb(0, 117, 99);      // #007563 original AI-Continuity logo
    public static readonly Color BrandGreenHi = Color.FromArgb(14, 152, 128);

    // Tokens from Hover public/theme.css
    public static Color Bg(bool dark)      { return dark ? Color.FromArgb(15, 22, 34) : Color.FromArgb(255, 255, 255); }
    public static Color PanelHi(bool dark) { return dark ? Color.FromArgb(24, 34, 51) : Color.FromArgb(245, 248, 252); }
    public static Color Raised(bool dark)  { return dark ? Color.FromArgb(32, 46, 68) : Color.FromArgb(234, 241, 250); }
    public static Color Ink(bool dark)     { return dark ? Color.FromArgb(238, 243, 250) : Color.FromArgb(9, 16, 29); }
    public static Color Muted(bool dark)   { return dark ? Color.FromArgb(164, 179, 200) : Color.FromArgb(88, 102, 124); }
    public static Color Line(bool dark)    { return dark ? Color.FromArgb(46, 60, 82) : Color.FromArgb(218, 226, 238); }
    public static Color Accent(bool dark)  { return dark ? Color.FromArgb(106, 165, 238) : Color.FromArgb(36, 104, 181); }
    public static Color Green(bool dark)   { return dark ? Color.FromArgb(76, 195, 160) : Color.FromArgb(39, 131, 108); }
    public static Color Red(bool dark)     { return dark ? Color.FromArgb(240, 121, 109) : Color.FromArgb(181, 50, 38); }
    public static Color Amber(bool dark)   { return dark ? Color.FromArgb(233, 196, 126) : Color.FromArgb(178, 122, 24); }

    public static Color StatusColor(RelayStatusKind kind, bool dark) {
        switch (kind) {
            case RelayStatusKind.Ready:   return Green(dark);
            case RelayStatusKind.Busy:    return Accent(dark);
            case RelayStatusKind.Waiting: return Amber(dark);
            case RelayStatusKind.Error:   return Red(dark);
            default:                      return dark ? Color.FromArgb(128, 138, 152) : Color.FromArgb(148, 158, 172);
        }
    }
}

// Direct C# port of Hover's widgetGesture() (public/widget.js):
// stationary clicks (< 4px travel) trigger toggle; drags (>= 4px) move the
// widget and suppress the trailing click event. Pure — unit-testable.
internal sealed class WidgetGesture {
    public const double DragThreshold = 4.0;
    bool active;
    bool dragging;
    Point startScreen;
    Point grabOffset;

    public bool IsDragging { get { return dragging; } }

    public void Down(Point screenPoint, Point windowOrigin) {
        active = true;
        dragging = false;
        startScreen = screenPoint;
        grabOffset = new Point(screenPoint.X - windowOrigin.X, screenPoint.Y - windowOrigin.Y);
    }

    public bool Move(Point screenPoint, out Point newOrigin) {
        newOrigin = Point.Empty;
        if (!active) return false;
        double dx = screenPoint.X - startScreen.X;
        double dy = screenPoint.Y - startScreen.Y;
        if (!dragging && Math.Sqrt(dx * dx + dy * dy) < DragThreshold) return false;
        dragging = true;
        newOrigin = new Point(screenPoint.X - grabOffset.X, screenPoint.Y - grabOffset.Y);
        return true;
    }

    // Returns true if the gesture was a stationary click (should toggle/expand),
    // false if it was a drag (click suppressed).
    public bool Up() {
        bool wasClick = active && !dragging;
        active = false;
        dragging = false;
        return wasClick;
    }
}

internal static class HoverLayout {
    public const int LogoSize = 44;

    public static Bitmap LoadBrandLogo() {
        try {
            var asm = Assembly.GetExecutingAssembly();
            using (var s = asm.GetManifestResourceStream("aicont.icon128.png")) {
                if (s != null) return new Bitmap(s);
            }
        } catch {}
        try {
            string beside = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon128.png");
            if (File.Exists(beside)) return new Bitmap(beside);
        } catch {}
        // Clean vector fallback matching original AI-Continuity green branding.
        var fallback = new Bitmap(128, 128);
        using (var g = Graphics.FromImage(fallback)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (var br = new SolidBrush(HoverPalette.BrandGreen))
                g.FillEllipse(br, 4, 4, 120, 120);
            using (var p = new Pen(Color.White, 10f)) {
                p.StartCap = p.EndCap = LineCap.Round;
                g.DrawLine(p, 38, 64, 90, 64);
                g.DrawLine(p, 70, 44, 90, 64);
                g.DrawLine(p, 70, 84, 90, 64);
            }
        }
        return fallback;
    }

    // Clamp a rectangle inside the nearest monitor's working area.
    public static Point ClampToArea(Rectangle area, Rectangle rect) {
        int x = Math.Max(area.Left, Math.Min(rect.Left, area.Right - rect.Width));
        int y = Math.Max(area.Top, Math.Min(rect.Top, area.Bottom - rect.Height));
        return new Point(x, y);
    }

    // Expand toolbar from the logo anchor toward whichever direction fits.
    public static Point AnchorToolbar(Rectangle logoRect, Size toolbarSize, Rectangle workArea) {
        int x = logoRect.Right >= workArea.Left + toolbarSize.Width
            ? logoRect.Right - toolbarSize.Width
            : logoRect.Left;
        int y = logoRect.Top;
        return ClampToArea(workArea, new Rectangle(x, y, toolbarSize.Width, toolbarSize.Height));
    }

    // Anchor Console panel near the floating widget without leaving the screen.
    public static Point AnchorConsole(Rectangle widgetRect, Size consoleSize, Rectangle workArea) {
        int x = widgetRect.Right - consoleSize.Width;
        if (x < workArea.Left + 8) x = widgetRect.Left;
        int y = widgetRect.Bottom + 10;
        if (y + consoleSize.Height > workArea.Bottom - 8) {
            y = widgetRect.Top - consoleSize.Height - 10;
        }
        return ClampToArea(workArea, new Rectangle(x, y, consoleSize.Width, consoleSize.Height));
    }
}
