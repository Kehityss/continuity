using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using E = System.Windows.Automation.AutomationElement;

// Application-specific reply region detection and safe bounded scroll-and-stitch
// capture across Devin, Devin Web, Antigravity, ChatGPT, ChatGPT Web, DeepSeek,
// and Gemini. Excludes sidebars, top headers, composers, and the overlay itself.
internal sealed class OcrRegionProfile {
    public double LeftRatio = 0.18;
    public double TopRatio = 0.10;
    public double RightRatio = 0.98;
    public double BottomRatio = 0.84;
    public int DefaultPsm = 6;

    public static OcrRegionProfile For(string site) {
        switch (site) {
            case "Devin":
            case "Devin Web":
                // Exclude left sidebar + right preview/panel chrome + bottom composer.
                return new OcrRegionProfile { LeftRatio = 0.16, TopRatio = 0.10, RightRatio = 0.96, BottomRatio = 0.82, DefaultPsm = 6 };
            case "Antigravity":
                // Chat pane sits centered/right; exclude explorer rail and composer.
                return new OcrRegionProfile { LeftRatio = 0.22, TopRatio = 0.10, RightRatio = 0.97, BottomRatio = 0.84, DefaultPsm = 6 };
            case "ChatGPT":
            case "ChatGPT Web":
                return new OcrRegionProfile { LeftRatio = 0.19, TopRatio = 0.10, RightRatio = 0.96, BottomRatio = 0.82, DefaultPsm = 6 };
            case "Claude":
            case "Claude Web":
                // Exclude left sidebar, project nav, header, composer, and artifact panel.
                return new OcrRegionProfile { LeftRatio = 0.20, TopRatio = 0.08, RightRatio = 0.96, BottomRatio = 0.83, DefaultPsm = 6 };
            case "DeepSeek":
                return new OcrRegionProfile { LeftRatio = 0.19, TopRatio = 0.10, RightRatio = 0.96, BottomRatio = 0.82, DefaultPsm = 6 };
            case "Gemini":
                return new OcrRegionProfile { LeftRatio = 0.19, TopRatio = 0.10, RightRatio = 0.96, BottomRatio = 0.82, DefaultPsm = 6 };
            default:
                return new OcrRegionProfile();
        }
    }
}

internal static class ReplyRegion {
    [DllImport("user32.dll")] static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, UIntPtr dwExtraInfo);
    const uint MOUSEEVENTF_WHEEL = 0x0800;

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    // Pure geometry helper so bounds math is unit-testable without live windows.
    public static Rectangle ComputeRegion(
        Rectangle windowBounds,
        Rectangle documentBounds,
        Rectangle editorBounds,
        Rectangle latestBlockBounds,
        Rectangle overlayBounds,
        OcrRegionProfile profile) {
        if (windowBounds.IsEmpty || windowBounds.Width < 120 || windowBounds.Height < 120)
            return Rectangle.Empty;

        profile = profile ?? new OcrRegionProfile();
        Rectangle baseRect = (!documentBounds.IsEmpty && documentBounds.Width >= 200 && documentBounds.Height >= 150)
            ? Rectangle.Intersect(windowBounds, documentBounds)
            : windowBounds;
        if (baseRect.IsEmpty) baseRect = windowBounds;

        // If UIA gave us an exact latest answer block inside the window, prefer it.
        Rectangle region;
        if (!latestBlockBounds.IsEmpty && latestBlockBounds.Width >= 80 && latestBlockBounds.Height >= 24) {
            region = Rectangle.Intersect(baseRect, Rectangle.Inflate(latestBlockBounds, 6, 4));
        } else {
            int left = baseRect.Left + (int)Math.Round(baseRect.Width * profile.LeftRatio);
            int top = baseRect.Top + (int)Math.Round(baseRect.Height * profile.TopRatio);
            int right = baseRect.Left + (int)Math.Round(baseRect.Width * profile.RightRatio);
            int bottom = baseRect.Top + (int)Math.Round(baseRect.Height * profile.BottomRatio);

            // Clamp bottom cleanly above the composer editor when UIA exposes it.
            if (!editorBounds.IsEmpty && editorBounds.Top > top + 80 && editorBounds.Top < baseRect.Bottom) {
                bottom = Math.Min(bottom, editorBounds.Top - 12);
            }
            region = Rectangle.FromLTRB(left, top, right, bottom);
        }

        // Never OCR our own floating overlay bar.
        if (!overlayBounds.IsEmpty && region.IntersectsWith(overlayBounds)) {
            if (overlayBounds.Top > region.Top + 120 && overlayBounds.Left > region.Left + 80) {
                // Trim horizontally or vertically depending on which loses less area.
                int trimRightWidth = Math.Max(0, overlayBounds.Left - 8 - region.Left);
                int trimTopHeight = Math.Max(0, region.Bottom - (overlayBounds.Bottom + 8));
                if ((long)trimRightWidth * region.Height >= (long)region.Width * trimTopHeight) {
                    region = Rectangle.FromLTRB(region.Left, region.Top, overlayBounds.Left - 8, region.Bottom);
                } else {
                    region = Rectangle.FromLTRB(region.Left, overlayBounds.Bottom + 8, region.Right, region.Bottom);
                }
            } else if (overlayBounds.Bottom < region.Bottom - 80) {
                region = Rectangle.FromLTRB(region.Left, Math.Max(region.Top, overlayBounds.Bottom + 8), region.Right, region.Bottom);
            }
        }

        if (region.Width < 80 || region.Height < 40) return Rectangle.Empty;
        return region;
    }

    static Rectangle ToRect(System.Windows.Rect r) {
        if (r.IsEmpty || double.IsInfinity(r.Left) || double.IsNaN(r.Left) || r.Width <= 0 || r.Height <= 0)
            return Rectangle.Empty;
        return Rectangle.FromLTRB((int)Math.Floor(r.Left), (int)Math.Floor(r.Top),
            (int)Math.Ceiling(r.Right), (int)Math.Ceiling(r.Bottom));
    }

    public static Rectangle SafeElementRect(E el) {
        if (el == null) return Rectangle.Empty;
        try {
            if (el.Current.IsOffscreen) return Rectangle.Empty;
            return ToRect(el.Current.BoundingRectangle);
        } catch { return Rectangle.Empty; }
    }

    // Bounded scroll-and-stitch capture (max 6 frames, max 6s). Aborts on any
    // foreground/conversation change and restores the original scroll position.
    public static async Task<string> CaptureWithScrollStitchAsync(
        IntPtr hwnd,
        string site,
        string expectedContextKey,
        Rectangle region,
        int maxSteps,
        CancellationToken ct,
        Func<Bitmap, CancellationToken, Task<OcrOutput>> recognize,
        Action<string> status) {
        var chunks = new List<string>();
        int steps = Math.Max(1, Math.Min(6, maxSteps));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        POINT origCursor;
        GetCursorPos(out origCursor);
        int scrollApplied = 0;

        int cx = region.Left + region.Width / 2;
        int cy = region.Top + region.Height / 2;
        try {
            string lastText = null;
            for (int step = 0; step < steps && clock.ElapsedMilliseconds < 6000; step++) {
                ct.ThrowIfCancellationRequested();
                if (Bridge.GetForegroundWindow() != hwnd || Bridge.ContextKey(hwnd, site) != expectedContextKey)
                    throw new Exception("Source changed. Nothing shared.");

                OcrOutput o;
                using (var bmp = ScreenCapture.CaptureRegion(region)) {
                    o = await recognize(bmp, ct).ConfigureAwait(false);
                }
                if (o == null || !o.Ok) break;
                if (lastText != null && LongReplyStitcher.SameFrame(lastText, o.Text)) break;
                chunks.Add(o.Text);
                lastText = o.Text;

                if (step + 1 >= steps) break;
                if (status != null) status("Reading screen…");
                SetCursorPos(cx, cy);
                int delta = -360; // scroll down slightly less than a viewport for overlap
                mouse_event(MOUSEEVENTF_WHEEL, 0, 0, delta, UIntPtr.Zero);
                scrollApplied += delta;
                await Task.Delay(220, ct).ConfigureAwait(false);
            }
        } finally {
            if (scrollApplied != 0) {
                try {
                    SetCursorPos(cx, cy);
                    mouse_event(MOUSEEVENTF_WHEEL, 0, 0, -scrollApplied, UIntPtr.Zero);
                    SetCursorPos(origCursor.X, origCursor.Y);
                } catch {}
            }
        }
        return LongReplyStitcher.Stitch(chunks);
    }
}
