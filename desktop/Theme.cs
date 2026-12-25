using System;

// Theme resolution + text normalization. Pure logic — registry reads and
// WndProc live in Overlay.cs so this stays unit-testable.
internal enum AppTheme { Dark, Light }

internal static class Theme {
    // Windows "AppsUseLightTheme": 0 = dark, 1 = light. Anything else
    // (missing key, unexpected value) falls back to dark — the overlay
    // was designed dark-first and dark is the safer default on AI chats.
    public static AppTheme FromSystem(int appsUseLightTheme) {
        return appsUseLightTheme == 1 ? AppTheme.Light : AppTheme.Dark;
    }

    // overlay.json "theme": "dark" | "light" | "auto" (or missing).
    public static AppTheme Resolve(string pref, int appsUseLightTheme) {
        if (pref == "dark") return AppTheme.Dark;
        if (pref == "light") return AppTheme.Light;
        return FromSystem(appsUseLightTheme);
    }

    public static string NormalizePreference(string pref) {
        return pref == "dark" || pref == "light" ? pref : "auto";
    }

    // Clipboard + composer fidelity: one newline convention everywhere.
    public static string NormalizeNewlines(string text) {
        if (String.IsNullOrEmpty(text)) return text;
        return text.Replace("\r\n", "\n").Replace('\r', '\n');
    }
}
