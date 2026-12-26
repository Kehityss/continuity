using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

// Local synthetic OCR benchmark & accuracy suite (--ocr-bench).
// Generates clean non-private test bitmaps in memory (light/dark, small font,
// prose, code, unicode, chrome/tip noise, duplicate lines). Measures cold +
// warm median and p95 latency per stage. Zero network calls, zero screenshots
// saved to disk.
internal static class OcrBench {
    sealed class Sample {
        public string Name;
        public string Text;
        public bool Dark;
        public float FontSize;
        public int Width;
        public int Height;
        public int Dpi;
        public bool SingleLine;
        public bool Sparse;
    }

    static Bitmap RenderSample(Sample s) {
        var bmp = new Bitmap(s.Width, s.Height, PixelFormat.Format32bppRgb);
        bmp.SetResolution(s.Dpi, s.Dpi);
        using (var g = Graphics.FromImage(bmp)) {
            g.Clear(s.Dark ? Color.FromArgb(20, 24, 33) : Color.White);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (var font = new Font("Segoe UI", s.FontSize, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(s.Dark ? Color.FromArgb(236, 240, 246) : Color.FromArgb(24, 30, 38))) {
                g.DrawString(s.Text, font, brush, new RectangleF(24, 20, s.Width - 48, s.Height - 40));
            }
        }
        return bmp;
    }

    static double Percentile(List<long> values, double p) {
        if (values == null || values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        double idx = (p / 100.0) * (sorted.Count - 1);
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        if (lo == hi) return sorted[lo];
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }

    static double WordRecall(string expected, string actual) {
        var exp = expected.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim('.', ',', ':', ';', '(', ')', '"', '\'').ToLowerInvariant())
            .Where(w => w.Length > 0).ToList();
        if (exp.Count == 0) return 1.0;
        var act = new HashSet<string>(
            (actual ?? "").Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => w.Trim('.', ',', ':', ';', '(', ')', '"', '\'').ToLowerInvariant()));
        int hits = exp.Count(w => act.Contains(w));
        return (double)hits / exp.Count;
    }

    public static int Run() {
        Console.WriteLine("# AI-Continuity Hybrid OCR Benchmark (Synthetic, In-Memory)");
        Console.WriteLine("os=" + Environment.OSVersion.VersionString);
        Console.WriteLine("win_ocr_available=" + WinOcrEngine.IsAvailable + " lang=" + WinOcrEngine.LanguageTag + " max_dim=" + WinOcrEngine.MaxDimension);
        Console.WriteLine("tesseract_available=" + TesseractAdapter.IsAvailable + " version=\"" + TesseractAdapter.Version + "\"");
        Console.WriteLine("working_set_mb=" + Math.Round(Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0), 1));
        Console.WriteLine("");

        var samples = new[] {
            new Sample { Name = "dark-prose", Dark = true, FontSize = 16f, Width = 780, Height = 190, Dpi = 96,
                Text = "Fixed the overlay visibility bug and verified all unit tests.\nRemaining task: test live switching across both browser windows." },
            new Sample { Name = "light-prose", Dark = false, FontSize = 16f, Width = 780, Height = 190, Dpi = 96,
                Text = "Build succeeded with zero warnings and 131 checks passed.\nNo credentials or temporary files were modified during deployment." },
            new Sample { Name = "small-font-11px", Dark = true, FontSize = 11f, Width = 760, Height = 150, Dpi = 96,
                Text = "Compact status readout: verified full message paste and single submission." },
            new Sample { Name = "high-dpi-144", Dark = false, FontSize = 20f, Width = 960, Height = 220, Dpi = 144,
                Text = "High DPI capture check: paragraphs, numbers 2026, and clean punctuation.\nAll checks completed locally with zero cloud calls." },
            new Sample { Name = "single-line", Dark = true, FontSize = 16f, Width = 760, Height = 76, Dpi = 96, SingleLine = true,
                Text = "The transfer finished cleanly with zero errors." },
            new Sample { Name = "code-snippet", Dark = true, FontSize = 15f, Width = 760, Height = 190, Dpi = 96,
                Text = "def add(a, b):\n    return a + b\nprint(add(12, 30))" },
            new Sample { Name = "sparse-layout", Dark = true, FontSize = 16f, Width = 760, Height = 220, Dpi = 96, Sparse = true,
                Text = "Status: Ready\n\n\nResult: Passed all checks" },
            new Sample { Name = "chrome-filtered", Dark = true, FontSize = 15f, Width = 780, Height = 220, Dpi = 96,
                Text = "Tip: Hide or show the sidebar (Ctrl B)\nImplemented the OCR fallback safely with secret checks.\nDevin is awaiting instructions" }
        };

        // 1. Measure cold + warm Windows OCR
        Console.WriteLine("## Windows.Media.Ocr (1.5x bicubic, in-memory)");
        var winPrepMs = new List<long>();
        var winOcrMs = new List<long>();
        var valMs = new List<long>();
        foreach (var s in samples) {
            using (var bmp = RenderSample(s)) {
                var cold = WinOcrEngine.RecognizeAsync(bmp, 1.5, CancellationToken.None).GetAwaiter().GetResult();
                var recall = WordRecall(s.Name == "chrome-filtered"
                    ? "Implemented the OCR fallback safely with secret checks." : s.Text, cold.Text);

                var swP = Stopwatch.StartNew();
                using (var p = OcrPreprocessor.PrepareForWindowsOcr(bmp, 1.5, WinOcrEngine.MaxDimension)) {
                    swP.Stop();
                    winPrepMs.Add(swP.ElapsedMilliseconds);
                }
                for (int r = 0; r < 5; r++) {
                    var warm = WinOcrEngine.RecognizeAsync(bmp, 1.5, CancellationToken.None).GetAwaiter().GetResult();
                    winOcrMs.Add(warm.ElapsedMs);
                }
                var swV = Stopwatch.StartNew();
                var vr = OcrValidator.Evaluate("Devin", cold, null, ExtractionRules.Default);
                swV.Stop();
                valMs.Add(swV.ElapsedMilliseconds);

                Console.WriteLine(String.Format("{0,-16} cold={1,4}ms recall={2,5:P0} valid={3,-5} flags=[{4}]",
                    s.Name, cold.ElapsedMs, recall, vr.Ok, String.Join(",", vr.Flags)));
            }
        }
        Console.WriteLine(String.Format("prep_ms: median={0:F1} p95={1:F1}", Percentile(winPrepMs, 50), Percentile(winPrepMs, 95)));
        Console.WriteLine(String.Format("win_ocr_warm_ms: median={0:F1} p95={1:F1}", Percentile(winOcrMs, 50), Percentile(winOcrMs, 95)));
        Console.WriteLine(String.Format("validate_ms: median={0:F1} p95={1:F1}", Percentile(valMs, 50), Percentile(valMs, 95)));
        Console.WriteLine("");

        // 2. Measure Tesseract --oem 1 across --psm 6, 7, 11
        if (TesseractAdapter.IsAvailable) {
            Console.WriteLine("## Tesseract 5 (--oem 1, stdin PNG -> stdout TSV)");
            foreach (int psm in new[] { 6, 7, 11 }) {
                var psmMs = new List<long>();
                var recalls = new List<double>();
                var confs = new List<double>();
                var chosenSamples = samples.Where(s =>
                    (psm == 7 ? s.SingleLine : psm == 11 ? (s.Sparse || s.Name == "dark-prose") : !s.SingleLine)).ToList();
                foreach (var s in chosenSamples) {
                    using (var bmp = RenderSample(s)) {
                        var tRes = TesseractAdapter.RecognizeAsync(bmp, psm, 5000, CancellationToken.None).GetAwaiter().GetResult();
                        psmMs.Add(tRes.ElapsedMs);
                        string target = s.Name == "chrome-filtered"
                            ? "Implemented the OCR fallback safely with secret checks." : s.Text;
                        double rec = WordRecall(target, tRes.Text);
                        recalls.Add(rec);
                        if (tRes.AverageConfidence.HasValue) confs.Add(tRes.AverageConfidence.Value);
                        Console.WriteLine(String.Format("psm={0,-2} {1,-16} ms={2,4} recall={3,5:P0} avgConf={4,5:F1} words={5}",
                            psm, s.Name, tRes.ElapsedMs, rec, tRes.AverageConfidence ?? -1, tRes.Words.Count));
                    }
                }
                Console.WriteLine(String.Format("psm={0,-2} summary: median={1:F1}ms p95={2:F1}ms avg_recall={3:P0} avg_conf={4:F1}",
                    psm, Percentile(psmMs, 50), Percentile(psmMs, 95),
                    recalls.Count > 0 ? recalls.Average() : 0,
                    confs.Count > 0 ? confs.Average() : -1));
            }
            Console.WriteLine("");

            // 3. Measure Tesseract preprocessing & dark-mode inversion
            var tessPrepMs = new List<long>();
            foreach (var s in samples.Take(4)) {
                using (var bmp = RenderSample(s)) {
                    var sw = Stopwatch.StartNew();
                    using (var p = OcrPreprocessor.PrepareForTesseract(bmp, 1.5, 4096)) {
                        sw.Stop();
                        tessPrepMs.Add(sw.ElapsedMilliseconds);
                    }
                }
            }
            Console.WriteLine(String.Format("tess_prep_ms: median={0:F1} p95={1:F1}", Percentile(tessPrepMs, 50), Percentile(tessPrepMs, 95)));
        } else {
            Console.WriteLine("## Tesseract 5: not installed (fallback skipped gracefully)");
        }
        Console.WriteLine("final_working_set_mb=" + Math.Round(Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0), 1));
        return 0;
    }
}
