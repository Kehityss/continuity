using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;

// Pure OCR models, validation, hybrid comparison, and overlapping scroll-stitch
// deduplication. Zero WinRT / UIA / clipboard / process dependencies so every
// rule is fully unit-testable in TransferChecks.cs.

internal enum OcrEngineKind { None, WindowsOcr, Tesseract }

internal sealed class OcrWord {
    public string Text = "";
    public double? Confidence; // null for Windows.Media.Ocr (never invent scores).
    public Rectangle Bounds;
}

internal sealed class OcrOutput {
    public OcrEngineKind Engine = OcrEngineKind.None;
    public string Text = "";
    public readonly List<OcrWord> Words = new List<OcrWord>();
    public long ElapsedMs;
    public string Error = "";
    public string LanguageTag = "";
    public bool Ok { get { return String.IsNullOrEmpty(Error) && !String.IsNullOrWhiteSpace(Text); } }

    public double? AverageConfidence {
        get {
            var scored = Words.Where(w => w.Confidence.HasValue && w.Confidence.Value >= 0).ToList();
            if (scored.Count == 0) return null;
            return scored.Average(w => w.Confidence.Value);
        }
    }

    public int LowConfidenceCount(double threshold) {
        return Words.Count(w => w.Confidence.HasValue && w.Confidence.Value >= 0 && w.Confidence.Value < threshold);
    }
}

internal sealed class OcrValidationResult {
    public bool Ok;
    public bool NeedsTesseract;
    public bool NeedsManualRegion;
    public bool CanSend {
        get { return Ok && !CodeLike && !String.IsNullOrWhiteSpace(CleanText)
            && Flags.All(f => f.StartsWith("chrome-stripped:",StringComparison.Ordinal)); }
    }
    public bool CodeLike;
    public string CleanText = "";
    public string Reason = "";
    public double? AgreementScore;
    public double? AvgWordConfidence;
    public int LowConfidenceWords;
    public readonly List<string> Flags = new List<string>();
}

internal static class OcrValidator {
    public const double DefaultMinWordConfidence = 70.0;
    public const double DefaultMinAvgConfidence = 78.0;

    static readonly Regex ChromeLineRe = new Regex(
        @"(?i)^(?:" +
        @"Tip:\s*Hide or show the sidebar.*|" +
        @"Devin is awaiting instructions.*|" +
        @"Go to file|Show all commands|Find in files|Ask Devin|Worked for [0-9.]+s|Review captured text|" +
        @"Copy code|Good response|Bad response|Read aloud|Regenerate|Edit message|" +
        @"Share|New chat|Ask anything.*|Message DeepSeek|Ask ChatGPT|Ask Gemini|" +
        @"Found \d+ web pages|\d+ web pages|" +
        @"Selection\s*[\u00b7.]\s*Copy\s*[\u00b7.]\s*Reply|" +
        @"Send\s*\u2192|Auto\s*\u25be|" +
        @"PS [A-Z]:\\.*|diff --git .*|@@ .*|" +
        @"(?:INFO|DEBUG|TRACE|WARN|ERROR)\s*[:\[]" +
        @")$");

    static readonly Regex PendingRe = new Regex(
        @"(?i)(?:^\s*(?:thinking(?:\.\.\.|\u2026)|analyzing(?:\.\.\.|\u2026)|let me think|i need to think|calling tool|running command|reasoning:|tool output:|<think>|<analysis>))",
        RegexOptions.Multiline);

    static readonly Regex CodeLineRe = new Regex(
        @"(?:^\s*(?:def |class |function |const |let |var |import |from |using |public |private |internal |static |SELECT |INSERT |UPDATE |DELETE |git |python |node |npm |pip |cargo |docker |curl )|[;{}]\s*$|=>|::|->|\b[A-Za-z]:\\|/(?:usr|etc|var|home|Users)/)");

    static readonly Regex ControlNoiseRe = new Regex(@"[\x00-\x08\x0B\x0C\x0E-\x1F\uFFFD\uFFFC]");

    public static string FilterChrome(string raw, out bool sawPending, out int removedLines) {
        sawPending = false;
        removedLines = 0;
        if (String.IsNullOrEmpty(raw)) return "";
        string norm = Theme.NormalizeNewlines(raw);
        var kept = new List<string>();
        foreach (var line in norm.Split('\n')) {
            string t = line.Trim().TrimStart('\u200b', '\ufeff', '\ufffc').Trim();
            if (t.Length == 0) {
                if (kept.Count > 0 && kept[kept.Count - 1].Length > 0) kept.Add("");
                continue;
            }
            if (PendingRe.IsMatch(t)) {
                sawPending = true;
                return "";
            }
            if (ChromeLineRe.IsMatch(t)) {
                removedLines++;
                continue;
            }
            kept.Add(ControlNoiseRe.Replace(line, "").TrimEnd());
        }
        while (kept.Count > 0 && kept[kept.Count - 1].Length == 0) kept.RemoveAt(kept.Count - 1);
        return String.Join("\n", kept).Trim();
    }

    public static bool LooksCodeLike(string text) {
        if (String.IsNullOrWhiteSpace(text)) return false;
        var lines = Theme.NormalizeNewlines(text).Split('\n')
            .Where(l => !String.IsNullOrWhiteSpace(l)).ToList();
        if (lines.Count == 0) return false;
        int hits = lines.Count(l => CodeLineRe.IsMatch(l) || l.StartsWith("    ") || l.StartsWith("\t"));
        return hits >= 2 || (lines.Count <= 3 && hits >= 1) || text.Contains("```");
    }

    static HashSet<string> Tokens(string text) {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (String.IsNullOrWhiteSpace(text)) return set;
        foreach (Match m in Regex.Matches(text, @"[\p{L}\p{N}_]+")) {
            if (m.Value.Length > 0) set.Add(m.Value);
        }
        return set;
    }

    // Normalized token overlap (Jaccard). High agreement is informative, NOT proof
    // of correctness because both engines can share a font/contrast error.
    public static double TokenAgreement(string a, string b) {
        var sa = Tokens(a);
        var sb = Tokens(b);
        if (sa.Count == 0 && sb.Count == 0) return 1.0;
        if (sa.Count == 0 || sb.Count == 0) return 0.0;
        int common = sa.Count(t => sb.Contains(t));
        int union = sa.Count + sb.Count - common;
        return union == 0 ? 0.0 : (double)common / union;
    }

    static bool HasSuspiciousSubstitutions(string text) {
        if (String.IsNullOrEmpty(text)) return false;
        // Flag obvious OCR artifacts like pipe standing in for I/l inside words
        // or digits jammed inside common lowercase English words.
        int hits = 0;
        foreach (Match m in Regex.Matches(text, @"\b[A-Za-z]+\|[A-Za-z]+\b|\b[a-z]{2,}[01][a-z]{2,}\b")) {
            hits++;
            if (hits >= 2) return true;
        }
        return false;
    }

    static bool HasGarbageRuns(string text) {
        if (String.IsNullOrEmpty(text)) return false;
        var lines = text.Split('\n').Where(l => !String.IsNullOrWhiteSpace(l)).ToList();
        if (lines.Count == 0) return false;
        int weird = lines.Count(l => {
            string t = l.Trim();
            if (t.Length < 2) return false;
            int alnum = t.Count(c => Char.IsLetterOrDigit(c));
            return (double)alnum / t.Length < 0.25 && !t.StartsWith("-") && !t.StartsWith("*");
        });
        return weird >= 2 && (double)weird / lines.Count > 0.35;
    }

    static bool LooksTruncated(string text) {
        if (String.IsNullOrWhiteSpace(text)) return true;
        string t = text.TrimEnd();
        if (t.Length < 20) return false;
        int opens = t.Count(c => c == '(') - t.Count(c => c == ')');
        int braces = t.Count(c => c == '{') - t.Count(c => c == '}');
        if (opens > 1 || braces > 1) return true;
        if (t.EndsWith("-") && !t.EndsWith("--")) return true;
        return false;
    }

    static bool HasExcessiveDuplicates(string text) {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length >= 18).ToList();
        if (lines.Count < 4) return false;
        int repeats = 0;
        for (int i = 1; i < lines.Count; i++) {
            if (lines[i] == lines[i - 1]) repeats++;
        }
        return repeats >= 2 && (double)repeats / lines.Count > 0.4;
    }

    public static OcrValidationResult Evaluate(string site, OcrOutput winOcr, OcrOutput tessOcr, ExtractionRules rules) {
        var r = new OcrValidationResult();
        rules = rules ?? ExtractionRules.Default;
        var app = rules.For(site);
        int minChars = app != null && app.MinChars.HasValue ? app.MinChars.Value : rules.MinChars;

        OcrOutput primary = (winOcr != null && winOcr.Ok) ? winOcr
            : (tessOcr != null && tessOcr.Ok) ? tessOcr : null;

        if (primary == null) {
            r.Ok = false;
            r.NeedsTesseract = (winOcr == null || !winOcr.Ok) && tessOcr == null;
            r.NeedsManualRegion = tessOcr != null;
            r.Reason = "No readable text found.";
            r.Flags.Add("empty-ocr");
            return r;
        }

        // If Tesseract ran and produced valid confidence, prefer it only when
        // Windows OCR failed or produced noticeably weaker output.
        OcrOutput chosen = primary;
        if (winOcr != null && winOcr.Ok && tessOcr != null && tessOcr.Ok) {
            r.AgreementScore = TokenAgreement(winOcr.Text, tessOcr.Text);
            if (r.AgreementScore.Value < 0.72) r.Flags.Add("engine-disagreement");
        }

        if (Regex.IsMatch(chosen.Text, @"(?im)review captured text|^\s*(?:select region|retry\s+select region)\s*$")) {
            r.Flags.Add("overlay-content");
            r.Reason = "Select or copy reply";
            return r;
        }
        bool sawPending;
        int removedChrome;
        string cleaned = FilterChrome(chosen.Text, out sawPending, out removedChrome);
        if (sawPending) {
            r.Ok = false;
            r.NeedsManualRegion = false;
            r.Reason = "Still generating…";
            r.Flags.Add("intermediate-markers");
            return r;
        }
        if (removedChrome > 0) r.Flags.Add("chrome-stripped:" + removedChrome);

        if (String.IsNullOrWhiteSpace(cleaned)) {
            r.Ok = false;
            r.NeedsTesseract = tessOcr == null;
            r.NeedsManualRegion = tessOcr != null;
            r.Reason = "Only interface labels captured.";
            r.Flags.Add("chrome-only");
            return r;
        }

        if (cleaned.Length < minChars) {
            r.Ok = false;
            r.NeedsTesseract = tessOcr == null;
            r.NeedsManualRegion = true;
            r.Reason = "Captured text is too short.";
            r.Flags.Add("too-short");
            r.CleanText = cleaned;
            return r;
        }

        // Do not invent confidence scores for Windows OCR.
        if (tessOcr != null && tessOcr.Ok) {
            r.AvgWordConfidence = tessOcr.AverageConfidence;
            r.LowConfidenceWords = tessOcr.LowConfidenceCount(DefaultMinWordConfidence);
            if (r.AvgWordConfidence.HasValue && r.AvgWordConfidence.Value < DefaultMinAvgConfidence) {
                r.Flags.Add("low-avg-confidence");
            }
            if (r.LowConfidenceWords >= 3) {
                r.Flags.Add("low-confidence-words:" + r.LowConfidenceWords);
            }
        }

        if (HasSuspiciousSubstitutions(cleaned)) r.Flags.Add("suspicious-substitution");
        if (HasGarbageRuns(cleaned)) r.Flags.Add("symbol-noise");
        if (LooksTruncated(cleaned)) r.Flags.Add("possible-truncation");
        if (HasExcessiveDuplicates(cleaned)) r.Flags.Add("repeated-lines");
        r.CodeLike = LooksCodeLike(cleaned);
        if (r.CodeLike) r.Flags.Add("code-like-review");

        // Decide whether to escalate to Tesseract when only Windows OCR has run.
        bool uncertain = r.Flags.Contains("suspicious-substitution")
            || r.Flags.Contains("symbol-noise")
            || r.Flags.Contains("possible-truncation")
            || r.Flags.Contains("repeated-lines")
            || r.Flags.Contains("low-avg-confidence")
            || r.Flags.Contains("engine-disagreement");

        if (tessOcr == null && (uncertain || r.CodeLike)) {
            r.NeedsTesseract = true;
        }

        // If Tesseract confirms serious quality issues, ask user to review or select region.
        bool severe = r.Flags.Contains("symbol-noise")
            || (r.AvgWordConfidence.HasValue && r.AvgWordConfidence.Value < 55.0);

        r.CleanText = cleaned;
        r.Ok = !severe;
        r.NeedsManualRegion = severe;
        r.Reason = r.CanSend ? "" : "Select or copy reply";
        return r;
    }
}

// Pure overlapping-region line stitcher for bounded scroll-and-stitch capture.
internal static class LongReplyStitcher {
    static string Norm(string line) {
        return Regex.Replace((line ?? "").Trim(), @"\s+", " ");
    }

    public static bool SameFrame(string a, string b) {
        return Norm(a).Length > 0 && Norm(a) == Norm(b);
    }

    // Merge consecutive viewport captures by finding the longest overlapping
    // suffix/prefix line sequence (minimum 1 non-empty line match for unique
    // long lines, or 2 consecutive lines for short/repeated lines).
    // Preserves legitimate repeated lines inside each single capture.
    public static string Stitch(IList<string> chunks) {
        if (chunks == null || chunks.Count == 0) return "";
        var merged = new List<string>();
        foreach (var raw in chunks) {
            if (String.IsNullOrWhiteSpace(raw)) continue;
            var cur = Theme.NormalizeNewlines(raw).Split('\n').ToList();
            while (cur.Count > 0 && cur[0].Trim().Length == 0) cur.RemoveAt(0);
            while (cur.Count > 0 && cur[cur.Count - 1].Trim().Length == 0) cur.RemoveAt(cur.Count - 1);
            if (cur.Count == 0) continue;

            if (merged.Count == 0) {
                merged.AddRange(cur);
                continue;
            }

            int maxOverlap = Math.Min(merged.Count, cur.Count);
            int overlap = 0;
            for (int k = maxOverlap; k >= 1; k--) {
                bool match = true;
                int nonEmpty = 0;
                for (int i = 0; i < k; i++) {
                    string a = Norm(merged[merged.Count - k + i]);
                    string b = Norm(cur[i]);
                    if (a != b) { match = false; break; }
                    if (a.Length > 0) nonEmpty++;
                }
                if (!match || nonEmpty == 0) continue;
                // A 1-line overlap requires a distinctive line (>= 20 chars) so
                // short headings/braces aren't accidentally collapsed.
                if (k == 1 && Norm(cur[0]).Length < 20) continue;
                overlap = k;
                break;
            }

            if (overlap == cur.Count) continue; // completely redundant viewport
            for (int i = overlap; i < cur.Count; i++) merged.Add(cur[i]);
        }
        return String.Join("\n", merged).Trim();
    }
}
