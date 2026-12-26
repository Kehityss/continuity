using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// Fast in-memory bitmap preparation modeled on PowerToys PowerOCR
// (1.5x upscale, min 64px, +8px pad, bounded by OcrEngine.MaxImageDimension).
// Adds fast edge-luma dark-mode detection and grayscale inversion for Tesseract.
internal static class OcrPreprocessor {
    public const double DefaultScale = 1.5;
    public const int MinimumDimension = 64;
    public const int Padding = 8;

    public static bool IsDarkBackground(Bitmap source) {
        if (source == null || source.Width == 0 || source.Height == 0) return false;
        int w = source.Width, h = source.Height;
        Point[] samples = {
            new Point(1, 1), new Point(w / 2, 1), new Point(Math.Max(0, w - 2), 1),
            new Point(1, h / 2), new Point(Math.Max(0, w - 2), h / 2),
            new Point(1, Math.Max(0, h - 2)), new Point(w / 2, Math.Max(0, h - 2)),
            new Point(Math.Max(0, w - 2), Math.Max(0, h - 2)),
            new Point(w / 2, h / 2)
        };
        double sum = 0;
        int count = 0;
        foreach (var p in samples) {
            int x = Math.Max(0, Math.Min(w - 1, p.X));
            int y = Math.Max(0, Math.Min(h - 1, p.Y));
            Color c = source.GetPixel(x, y);
            sum += 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
            count++;
        }
        return count > 0 && (sum / count) < 128.0;
    }

    public static double ChooseScale(Size size, double preferredScale, int maxDimension) {
        if (size.Width <= 0 || size.Height <= 0) return 1.0;
        int maxDim = maxDimension > 0 ? maxDimension : 4096;
        double scale = preferredScale > 0 ? preferredScale : DefaultScale;
        if (size.Width * scale > maxDim || size.Height * scale > maxDim) {
            scale = Math.Min(1.0, Math.Min((double)maxDim / size.Width, (double)maxDim / size.Height));
        }
        // Keep tiny single-line crops sharp without exceeding maxDim.
        if (size.Height < 28 && size.Height * 2.0 <= maxDim && size.Width * 2.0 <= maxDim) {
            scale = Math.Max(scale, 2.0);
        }
        return Math.Max(0.1, scale);
    }

    public static Bitmap PrepareForWindowsOcr(Bitmap source, double preferredScale, int maxDimension) {
        if (source == null) throw new ArgumentNullException("source");
        double scale = ChooseScale(source.Size, preferredScale, maxDimension);
        int sw = Math.Max(1, (int)Math.Round(source.Width * scale));
        int sh = Math.Max(1, (int)Math.Round(source.Height * scale));
        bool padX = sw < MinimumDimension;
        bool padY = sh < MinimumDimension;
        int ow = padX ? Math.Max(sw + Padding * 2, MinimumDimension + Padding * 2) : sw;
        int oh = padY ? Math.Max(sh + Padding * 2, MinimumDimension + Padding * 2) : sh;
        int maxDim = maxDimension > 0 ? maxDimension : 4096;
        ow = Math.Min(ow, maxDim);
        oh = Math.Min(oh, maxDim);
        int ox = padX ? Padding : 0;
        int oy = padY ? Padding : 0;

        var dest = new Bitmap(ow, oh, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(dest)) {
            g.Clear(source.GetPixel(0, 0));
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.DrawImage(source, new Rectangle(ox, oy, sw, sh),
                new Rectangle(0, 0, source.Width, source.Height), GraphicsUnit.Pixel);
        }
        return dest;
    }

    // Prepare grayscale black-on-white image with gentle contrast stretch for
    // Tesseract LSTM (--oem 1). Avoids unsafe blocks so csc compiles cleanly.
    public static Bitmap PrepareForTesseract(Bitmap source, double preferredScale, int maxDimension) {
        bool dark = IsDarkBackground(source);
        var scaled = PrepareForWindowsOcr(source, Math.Max(preferredScale, 1.5), maxDimension);
        try {
            var rect = new Rectangle(0, 0, scaled.Width, scaled.Height);
            var data = scaled.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try {
                int bytes = Math.Abs(data.Stride) * data.Height;
                byte[] buf = new byte[bytes];
                Marshal.Copy(data.Scan0, buf, 0, bytes);

                int minL = 255, maxL = 0;
                for (int y = 0; y < data.Height; y++) {
                    int row = y * data.Stride;
                    for (int x = 0; x < data.Width; x++) {
                        int i = row + x * 4;
                        int luma = (int)(0.299 * buf[i + 2] + 0.587 * buf[i + 1] + 0.114 * buf[i]);
                        if (dark) luma = 255 - luma;
                        buf[i] = buf[i + 1] = buf[i + 2] = (byte)luma;
                        buf[i + 3] = 255;
                        if (luma < minL) minL = luma;
                        if (luma > maxL) maxL = luma;
                    }
                }

                // Stretch contrast only if image isn't already high-contrast or flat.
                int span = maxL - minL;
                if (span > 25 && span < 220) {
                    for (int y = 0; y < data.Height; y++) {
                        int row = y * data.Stride;
                        for (int x = 0; x < data.Width; x++) {
                            int i = row + x * 4;
                            int v = (buf[i] - minL) * 255 / span;
                            if (v < 0) v = 0; else if (v > 255) v = 255;
                            buf[i] = buf[i + 1] = buf[i + 2] = (byte)v;
                        }
                    }
                }
                Marshal.Copy(buf, 0, data.Scan0, bytes);
            } finally {
                scaled.UnlockBits(data);
            }
            return scaled;
        } catch {
            scaled.Dispose();
            throw;
        }
    }
}
