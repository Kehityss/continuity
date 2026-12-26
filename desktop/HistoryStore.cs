using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

// Metadata-only transfer history. Never stores private message bodies or
// credentials. Keeps the newest 100 entries locally in history.json.
internal sealed class HistoryEntry {
    public string Timestamp = "";
    public string Source = "";
    public string Destination = "";
    public string CaptureMethod = "";
    public int Chars;
    public string DeliveryMethod = "";
    public long ElapsedMs;
    public string Status = "";
    public string ErrorCategory = "";
}

internal static class HistoryStore {
    static readonly object gate = new object();
    static readonly int MaxEntries = 100;
    static string FilePath {
        get { return Path.Combine(Bridge.Local, "AI-Continuity", "history.json"); }
    }

    public static List<HistoryEntry> Load() {
        lock (gate) {
            try {
                if (!File.Exists(FilePath)) return new List<HistoryEntry>();
                var list = new JavaScriptSerializer().Deserialize<List<HistoryEntry>>(File.ReadAllText(FilePath));
                return list ?? new List<HistoryEntry>();
            } catch { return new List<HistoryEntry>(); }
        }
    }

    public static void Record(HistoryEntry entry) {
        if (entry == null) return;
        lock (gate) {
            try {
                var list = Load();
                if (String.IsNullOrEmpty(entry.Timestamp))
                    entry.Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                list.Add(entry);
                if (list.Count > MaxEntries)
                    list = list.Skip(list.Count - MaxEntries).ToList();
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(list));
            } catch {}
        }
    }

    public static void Clear() {
        lock (gate) {
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch {}
        }
    }

    public static string SanitizedDiagnosticReport(string version, bool winOcr, bool tess, string tessVer, string hotkeys, List<string> appLines) {
        var sb = new StringBuilder();
        sb.AppendLine("AI-Continuity Relay " + version + " — Sanitized Diagnostic Report");
        sb.AppendLine("Time: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("Windows OCR: " + (winOcr ? "Available" : "Unavailable"));
        sb.AppendLine("Tesseract OCR: " + (tess ? tessVer : "Not installed"));
        sb.AppendLine("Hotkeys: " + hotkeys);
        sb.AppendLine("Applications:");
        foreach (var l in appLines ?? new List<string>()) sb.AppendLine("  " + l);
        var recent = Load().Reverse<HistoryEntry>().Take(8).ToList();
        sb.AppendLine("Recent transfers (metadata only):");
        if (recent.Count == 0) sb.AppendLine("  (none)");
        foreach (var h in recent) {
            sb.AppendLine(String.Format("  {0} | {1} -> {2} | {3}/{4} | {5} chars | {6}ms | {7}{8}",
                h.Timestamp, h.Source, h.Destination, h.CaptureMethod, h.DeliveryMethod,
                h.Chars, h.ElapsedMs, h.Status,
                String.IsNullOrEmpty(h.ErrorCategory) ? "" : " (" + h.ErrorCategory + ")"));
        }
        return sb.ToString();
    }
}
