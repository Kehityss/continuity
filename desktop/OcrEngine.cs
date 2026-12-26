using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

// OS-native Windows.Media.Ocr wrapper. Reuses the initialized OcrEngine
// instance, operates purely in memory, disposes native bitmaps immediately,
// and never invents confidence scores (OcrWord.Confidence stays null).
internal static class WinOcrEngine {
    static readonly object gate = new object();
    static OcrEngine cached;
    static string cachedLang = "";
    static bool initAttempted;

    public static int MaxDimension {
        get {
            try { return (int)OcrEngine.MaxImageDimension; }
            catch { return 4096; }
        }
    }

    public static bool IsAvailable {
        get { return EnsureEngine() != null; }
    }

    public static string LanguageTag {
        get {
            EnsureEngine();
            return cachedLang;
        }
    }

    public static string[] AvailableLanguages() {
        try {
            return OcrEngine.AvailableRecognizerLanguages
                .Select(l => l.LanguageTag)
                .ToArray();
        } catch { return new string[0]; }
    }

    static OcrEngine EnsureEngine() {
        lock (gate) {
            if (initAttempted) return cached;
            initAttempted = true;
            try {
                // Prefer English if installed (matches desktop README), else user profile.
                var langs = OcrEngine.AvailableRecognizerLanguages;
                Language pick = langs.FirstOrDefault(l =>
                    String.Equals(l.LanguageTag, "en-US", StringComparison.OrdinalIgnoreCase))
                    ?? langs.FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                    ?? langs.FirstOrDefault();
                cached = pick != null
                    ? OcrEngine.TryCreateFromLanguage(pick)
                    : OcrEngine.TryCreateFromUserProfileLanguages();
                if (cached != null && cached.RecognizerLanguage != null)
                    cachedLang = cached.RecognizerLanguage.LanguageTag;
            } catch {
                cached = null;
                cachedLang = "";
            }
            return cached;
        }
    }

    public static async Task<OcrOutput> RecognizeAsync(
        Bitmap source,
        double preferredScale,
        CancellationToken ct,
        bool preprocess = true) {
        var output = new OcrOutput { Engine = OcrEngineKind.WindowsOcr };
        if (source == null) {
            output.Error = "No image provided.";
            return output;
        }
        var engine = EnsureEngine();
        if (engine == null) {
            output.Error = "Windows OCR is unavailable.";
            return output;
        }
        output.LanguageTag = cachedLang;
        var sw = Stopwatch.StartNew();
        Bitmap prepared = null;
        try {
            ct.ThrowIfCancellationRequested();
            prepared = preprocess
                ? OcrPreprocessor.PrepareForWindowsOcr(source, preferredScale, MaxDimension)
                : source;

            using (var ms = new MemoryStream()) {
                prepared.Save(ms, ImageFormat.Bmp);
                ms.Position = 0;
                using (var ras = ms.AsRandomAccessStream()) {
                    var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(ct).ConfigureAwait(false);
                    using (var sb = await decoder.GetSoftwareBitmapAsync().AsTask(ct).ConfigureAwait(false)) {
                        var result = await engine.RecognizeAsync(sb).AsTask(ct).ConfigureAwait(false);
                        var lines = new List<string>();
                        foreach (var line in result.Lines) {
                            lines.Add(line.Text);
                            foreach (var w in line.Words) {
                                var br = w.BoundingRect;
                                output.Words.Add(new OcrWord {
                                    Text = w.Text,
                                    Confidence = null, // Never invent confidence scores for Windows OCR.
                                    Bounds = new Rectangle((int)Math.Round(br.X), (int)Math.Round(br.Y),
                                        (int)Math.Round(br.Width), (int)Math.Round(br.Height))
                                });
                            }
                        }
                        output.Text = Theme.NormalizeNewlines(String.Join("\n", lines)).Trim();
                    }
                }
            }
        } catch (OperationCanceledException) {
            output.Error = "Cancelled.";
        } catch (Exception ex) {
            output.Error = ex.Message;
        } finally {
            sw.Stop();
            output.ElapsedMs = sw.ElapsedMilliseconds;
            if (preprocess && prepared != null && !Object.ReferenceEquals(prepared, source)) {
                prepared.Dispose();
            }
        }
        return output;
    }
}
