# AI Continuity for Windows

Open **AI Continuity** from Windows Start, then open a supported chat. The floating bar follows the active chat. It hides outside supported apps.

1. Choose the other chat on the right. The left side follows the current app.
2. Check the destination and your account allowance before pressing **Send**. Send now pastes the text and **presses Enter once** if the destination and complete text can be verified. There is no separate review step.
3. In **Auto**, the first available source wins. Highlighted text takes priority, followed by a fresh copy from the active chat app, the current draft and finally the latest finished answer. Choose **Selection**, **Clipboard**, **Prompt** or **Reply** for a specific source. Clipboard mode can also use text copied outside the chat or before the overlay started.

Auto tracks clipboard changes by sequence number and owner process. It only reads the text on Send. A fresh copy expires after two minutes, a source change or a transfer attempt. Chrome tabs share a process, so check the active chat and use a specific mode if unsure. Never send credentials or unapproved project content.

The overlay has no fixed character cutoff. It preserves whitespace, normalizes line endings to `\n` before touching the clipboard, and checks the entire receiving field twice, allowing Windows line-ending differences. It stops if focus or clipboard changes, a draft already exists (`unsent_draft`), or the paste is incomplete (`paste_incomplete`). If the chat shortens the message or converts it to an attachment, **Save .txt** appears for 30 seconds while the full message is still on the clipboard. Save under a new name and attach it manually where supported. Provider and application limits still apply.

**Theme.** The bar follows Windows' app theme (`AppsUseLightTheme`) and re-reads it when Windows broadcasts a theme change. The **A** button cycles auto → dark → light and persists the choice in `%LOCALAPPDATA%\AI-Continuity\overlay.json` (`{"theme":"auto|dark|light"}`). Dark is the default when the system is dark.

**Copy.** The **Copy** button puts the latest captured reply on the clipboard (`Clipboard.SetText`, Unicode) and reports "Copied N chars". It never sends.

**UIA probe.** Run `dist\AI-Continuity.exe --probe` to dump the RawViewWalker tree (depth 6, up to 400 nodes) of every Chrome, ChatGPT, Devin and Antigravity window to `dist\uia_probe_<app>.txt`. Windows exposing fewer than 20 nodes are marked `SHALLOW — needs --force-renderer-accessibility or CDP`. The probe never sends input; use it to update `extraction_rules.json` from real control names only.

**CDP fallback.** Electron/Chromium apps often expose only a shallow UIA tree. If `AICONT_<SITE>_CDP` is set (e.g. `AICONT_CHATGPT_CDP=http://127.0.0.1:9229`) or `cdp_ports` in `extraction_rules.json` has a live endpoint, the overlay can read the last reply and paste+submit over the Chrome DevTools Protocol WebSocket instead of UIA. CDP is tried first; any failure falls back to UIA and then the clipboard path, and the status line reports the transport used (`CDP`, `UIA`, `clipboard`).

If the overlay reports that Enter was pressed but does not see the input clear, check the other chat before resending. The helper never automatically retries submission. Clearing an input does not guarantee that the provider accepted the prompt or completed the work.

Switching into the right-hand chat reverses the two labels. The left menu also switches apps. Drag the dotted grip to move the bar. The × button hides it. Use the notification area icon to show it again or exit. The separate browser extension is optional. Close its old floating shortcut with × if both bars are visible.

Supported targets are ChatGPT for Windows, Devin Local, Antigravity, and the DeepSeek and Gemini sites in Chrome. Keep one chat open per service. The helper matches Chromium tabs by name and checks the site before pasting. Multiple tabs, a streaming answer or changes to app controls can prevent detection. The helper uses the model already selected in the destination and cannot independently verify its billing or quota.

**Privacy.** Send uses the Windows clipboard, which can be retained by clipboard history or sync. Do not use it for secrets or private project data. The helper stores only the pair and screen position in the local AI-Continuity folder. It does not install a service, open a network port, or start at login.

## Smart reply extraction

The **Reply** tier (and the last fallback in **Auto**) now does more than grab the newest answer:

- **Completion detection.** Before reading, it waits until the provider finishes. A visible Stop/Stop-generating button means streaming; the reply signal (answer text on DeepSeek, the reply button elsewhere) must stay unchanged for consecutive 500 ms polls. If nothing stabilises within 30 s, Send aborts — it never pastes a half-written reply.
- **Final-answer extraction.** Candidate blocks are filtered by per-app rules: thinking/reasoning blocks, tool-call and execution logs, copy/regenerate/share buttons, timestamps and sidebar tips are ignored. When a UI marks a final-answer container, the latest match wins. DeepSeek contributes every assistant `ds-message` block; other apps contribute the text from the app's own Copy button.
- **Confidence fail-safe.** Send refuses with "Could not confidently identify the final AI response — try selecting it manually." when the result is empty, under 20 characters, still streaming, ambiguous between multiple blocks, or contains intermediate markers ("Let me think", "Analyzing...", "Calling tool", ...).
- **Preview.** The mode menu's **Preview reply** item shows exactly what the Reply tier would send and what it filtered out — read-only, never sends.

Rules live in `extraction_rules.json` (copied next to the exe by the build; `%LOCALAPPDATA%\AI-Continuity\extraction_rules.json` overrides it). Format:

```json
{
  "defaults": { "min_chars": 20, "poll_ms": 500, "timeout_ms": 30000,
    "stable_polls": 2,
    "intermediate_markers": ["Let me think", "Analyzing"],
    "ignore_patterns": ["think", "tool", "timestamp"],
    "ignore_roles": [], "ignore_names": [],
    "final_answer_patterns": [] },
  "completion": { "poll_ms": 500, "timeout_ms": 30000, "stable_polls": 2 },
  "cdp_ports": { "chatgpt": 9229, "devin": 9222, "antigravity": 9224 },
  "apps": {
    "DeepSeek": { "final_answer_patterns": ["ds-message"],
                  "ignore_patterns": ["ds-button"] }
  }
}
```

Patterns are case-insensitive regexes matched against each block's UIA name/class/kind; app entries **add** to the defaults. Missing file or missing app entry falls back to built-in defaults — a UI change is a config edit, not a rebuild.

## Developer checks

From the project root in PowerShell, run `.\scripts\build_overlay.ps1` to compile with the installed .NET Framework compiler and test all 20 ordered pairs plus the in-memory transfer/extraction checks. `.\scripts\build_overlay.ps1 -Check` additionally runs `--check` (live control detection, read-only). Run `dist\AI-Continuity.exe --check | Out-String` to report supported controls without extracting replies or sending text, and `--probe` for the UIA tree dumps described above. Run the executable without flags to show the bar. The executable uses Windows UI Automation. Detection depends on the English labels and installed program locations in this setup.
