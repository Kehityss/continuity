using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Optional secondary OCR engine (Tesseract 5 LSTM, --oem 1, TSV word confidence).
// Uses stdin -> stdout with zero temp image files written to disk.
// Fails gracefully if Tesseract is missing or times out — never breaks Windows OCR
// or normal UIA/CDP relay.
internal static class TesseractAdapter {
    static readonly object gate = new object();
    static bool resolved;
    static string exePath;
    static string tessdataDir;
    static string versionText = "";

    public static string ExecutablePath { get { Resolve(); return exePath; } }
    public static string TessdataDir { get { Resolve(); return tessdataDir; } }
    public static string Version { get { Resolve(); return versionText; } }
    public static bool IsAvailable { get { Resolve(); return !String.IsNullOrEmpty(exePath); } }

    public static void ResetCache() {
        lock (gate) {
            resolved = false;
            exePath = null;
            tessdataDir = null;
            versionText = "";
        }
    }

    static void Resolve() {
        lock (gate) {
            if (resolved) return;
            resolved = true;
            var candidates = new List<string> {
                Path.Combine(Bridge.Local, "AI-Continuity", "tesseract", "tesseract.exe"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tesseract", "tesseract.exe"),
                @"C:\Program Files\Tesseract-OCR\tesseract.exe",
                @"C:\Program Files (x86)\Tesseract-OCR\tesseract.exe"
            };
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(';')) {
                if (!String.IsNullOrWhiteSpace(dir)) {
                    try { candidates.Add(Path.Combine(dir.Trim(), "tesseract.exe")); } catch {}
                }
            }
            foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase)) {
                try {
                    if (!File.Exists(c)) continue;
                    string baseDir = Path.GetDirectoryName(c);
                    string td = Path.Combine(baseDir, "tessdata");
                    if (!File.Exists(Path.Combine(td, "eng.traineddata"))) continue;
                    exePath = c;
                    tessdataDir = td;
                    versionText = ProbeVersion(c);
                    return;
                } catch {}
            }
        }
    }

    static string ProbeVersion(string path) {
        try {
            var psi = new ProcessStartInfo(path, "--version") {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using (var p = Process.Start(psi)) {
                if (p == null) return "";
                string line = p.StandardOutput.ReadLine() ?? "";
                p.WaitForExit(1500);
                return line.Trim();
            }
        } catch { return ""; }
    }

    // Parse Tesseract TSV output into structured words + line-grouped text.
    // Pure — unit-testable in TransferChecks.cs.
    internal static OcrOutput ParseTsv(string tsv, long elapsedMs) {
        var output = new OcrOutput {
            Engine = OcrEngineKind.Tesseract,
            LanguageTag = "eng",
            ElapsedMs = elapsedMs
        };
        if (String.IsNullOrWhiteSpace(tsv)) return output;

        var linesByKey = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        var rows = Theme.NormalizeNewlines(tsv).Split('\n');
        for (int i = 1; i < rows.Length; i++) {
            string row = rows[i];
            if (String.IsNullOrWhiteSpace(row)) continue;
            var cols = row.Split('\t');
            if (cols.Length < 12) continue;
            if (cols[0] != "5") continue; // level 5 = word
            string text = cols[11].Trim();
            if (text.Length == 0) continue;

            int left = 0, top = 0, width = 0, height = 0;
            double conf = -1;
            int.TryParse(cols[6], out left);
            int.TryParse(cols[7], out top);
            int.TryParse(cols[8], out width);
            int.TryParse(cols[9], out height);
            double.TryParse(cols[10], NumberStyles.Float, CultureInfo.InvariantCulture, out conf);

            output.Words.Add(new OcrWord {
                Text = text,
                Confidence = conf >= 0 ? (double?)conf : null,
                Bounds = new Rectangle(left, top, width, height)
            });

            int blk = 0, par = 0, ln = 0;
            int.TryParse(cols[2], out blk);
            int.TryParse(cols[3], out par);
            int.TryParse(cols[4], out ln);
            string key = blk.ToString("D4") + ":" + par.ToString("D4") + ":" + ln.ToString("D4");
            List<string> words;
            if (!linesByKey.TryGetValue(key, out words)) {
                words = new List<string>();
                linesByKey[key] = words;
            }
            words.Add(text);
        }

        output.Text = String.Join("\n", linesByKey.Values.Select(ws => String.Join(" ", ws))).Trim();
        return output;
    }

    public static Task<OcrOutput> RecognizeAsync(
        Bitmap source,
        int psm,
        int timeoutMs,
        CancellationToken ct,
        bool preprocess = true) {
        return Task.Run(() => RecognizeCore(source, psm, timeoutMs, ct, preprocess), ct);
    }

    static OcrOutput RecognizeCore(Bitmap source, int psm, int timeoutMs, CancellationToken ct, bool preprocess) {
        var output = new OcrOutput { Engine = OcrEngineKind.Tesseract, LanguageTag = "eng" };
        if (source == null) { output.Error = "No image provided."; return output; }
        Resolve();
        if (String.IsNullOrEmpty(exePath)) {
            output.Error = "Tesseract is not installed.";
            return output;
        }
        var sw = Stopwatch.StartNew();
        Bitmap prepared = null;
        try {
            ct.ThrowIfCancellationRequested();
            prepared = preprocess
                ? OcrPreprocessor.PrepareForTesseract(source, 1.5, 4096)
                : source;

            byte[] png;
            using (var ms = new MemoryStream()) {
                prepared.Save(ms, ImageFormat.Png);
                png = ms.ToArray();
            }

            string args = "stdin stdout -l eng --oem 1 --psm " + psm +
                " --dpi 150 --tessdata-dir \"" + tessdataDir + "\" tsv";
            var psi = new ProcessStartInfo(exePath, args) {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };

            // .NET Framework 4.x prepends Console.InputEncoding's preamble (EF BB BF
            // when a shell uses UTF-8 BOM) to child StandardInput pipes, corrupting PNG bytes.
            Process proc;
            lock (gate) {
                Encoding oldEnc = null;
                bool changedEnc = false;
                try {
                    if (Console.InputEncoding != null && Console.InputEncoding.GetPreamble().Length > 0) {
                        oldEnc = Console.InputEncoding;
                        Console.InputEncoding = new UTF8Encoding(false);
                        changedEnc = true;
                    }
                } catch {}
                try { proc = Process.Start(psi); }
                finally {
                    if (changedEnc && oldEnc != null) {
                        try { Console.InputEncoding = oldEnc; } catch {}
                    }
                }
            }
            using (proc) {
                if (proc == null) { output.Error = "Could not start Tesseract."; return output; }
                using (ct.Register(() => { try { if (!proc.HasExited) proc.Kill(); } catch {} })) {
                    var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                    var stderrTask = proc.StandardError.ReadToEndAsync();
                    proc.StandardInput.BaseStream.Write(png, 0, png.Length);
                    proc.StandardInput.BaseStream.Flush();
                    proc.StandardInput.Close();

                    int wait = timeoutMs > 0 ? timeoutMs : 5000;
                    if (!proc.WaitForExit(wait)) {
                        try { proc.Kill(); } catch {}
                        output.Error = "Tesseract timed out.";
                        return output;
                    }
                    ct.ThrowIfCancellationRequested();
                    string stdout = stdoutTask.Result;
                    string stderr = stderrTask.Result;
                    if (proc.ExitCode != 0) {
                        output.Error = String.IsNullOrWhiteSpace(stderr) ? "Tesseract failed." : stderr.Trim();
                        return output;
                    }
                    sw.Stop();
                    return ParseTsv(stdout, sw.ElapsedMilliseconds);
                }
            }
        } catch (OperationCanceledException) {
            output.Error = "Cancelled.";
        } catch (Exception ex) {
            output.Error = ex.Message;
        } finally {
            if (sw.IsRunning) sw.Stop();
            output.ElapsedMs = sw.ElapsedMilliseconds;
            if (preprocess && prepared != null && !Object.ReferenceEquals(prepared, source)) {
                prepared.Dispose();
            }
        }
        return output;
    }
}
