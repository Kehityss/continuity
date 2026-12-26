# AI Continuity for Windows

Open **AI Continuity** from Windows Start, then open a supported chat. The floating bar follows the active chat. It hides outside supported apps.

**Visibility.** Click the power icon on the lower right to switch off the Windows bar. Click the AI Continuity icon in the Windows notification area to turn it back on. The tray menu shows the current state. Off persists across restarts. The upper X dismisses only this visit. Switch to another chat or leave and return to restore the bar. The Windows and Chrome controls are independent.

1. Choose the other chat on the right. The left side follows the current app.
2. Check the destination and your account allowance before pressing **Send**. For **Devin** on Windows, keep one chat open with an empty input. Send and Ctrl+Alt+S write directly into that chat in the background, verify the text twice and invoke its Send button once. If Devin cannot accept input, the overlay shows a status without switching windows or retrying. Other destinations may still need foreground focus. Send never launches a missing application or tab. There is no separate review step.
3. In **Auto**, the first available source wins. Highlighted text takes priority, followed by a fresh copy from the active chat app and finally the latest finished answer. Drafts require **Prompt**. Choose **Selection**, **Clipboard**, **Prompt** or **Reply** for a specific source. Clipboard mode can also use text copied outside the chat or before the overlay started.

Auto tracks clipboard changes by sequence number and owner process. It only reads the text on Send. A fresh copy expires after two minutes, a source change or a transfer attempt. Chrome tabs share a process, so check the active chat and use a specific mode if unsure. Never send credentials or unapproved project content.

The overlay has no fixed character cutoff. It preserves whitespace, normalizes line endings to `\n` before touching the clipboard, and checks the entire receiving field twice, allowing Windows line-ending differences. It stops if focus or clipboard changes, a draft already exists (`unsent_draft`), or the paste is incomplete (`paste_incomplete`). If the chat shortens the message or converts it to an attachment, **Save .txt** appears for 30 seconds while the full message is still on the clipboard. Save under a new name and attach it manually where supported. Provider and application limits still apply.

**Appearance.** The rounded bar follows Windows automatically. It uses subtle gradients on an opaque surface to keep background text out of the controls. High contrast and disabled transparency use a solid surface. Existing appearance preferences are left on disk. There is no theme button.

**Copy.** The **Copy** button puts a fresh capture from the current mode on the clipboard (`Clipboard.SetText`, Unicode) and reports "Copied N chars". It never sends.

**UIA probe.** Run `dist\AI-Continuity.exe --probe` to dump the RawViewWalker tree (depth 6, up to 400 nodes) of every Chrome, ChatGPT, Devin and Antigravity window to `dist\uia_probe_<app>.txt`. Windows exposing fewer than 20 nodes are marked `SHALLOW — needs --force-renderer-accessibility or CDP`. The probe never sends input; use it to update `extraction_rules.json` from real control names only.

**CDP fallback.** Electron/Chromium apps often expose only a shallow UIA tree. If `AICONT_<SITE>_CDP` is set (e.g. `AICONT_CHATGPT_CDP=http://127.0.0.1:9229`) or `cdp_ports` in `extraction_rules.json` has a live endpoint, the overlay can paste and submit over the Chrome DevTools Protocol WebSocket instead of UIA. CDP is tried first; a connection failure before input falls back to UIA and then the clipboard path, and the status line reports the transport used (`CDP`, `UIA`, `clipboard`).

If the overlay reports that Enter was pressed but does not see the input clear, check the other chat before resending. The helper never automatically retries submission. Clearing an input does not guarantee that the provider accepted the prompt or completed the work.

Switching into the right-hand chat reverses the two labels. The left menu also switches apps. Drag the dotted grip to move the bar. The × button hides it. Use the notification area icon to show it again or exit. The separate browser extension is optional. Close its old floating shortcut with × if both bars are visible.

Supported targets are ChatGPT for Windows, Devin Local, Antigravity, and the DeepSeek, Devin Web and Gemini sites in Chrome. Keep one chat open per service. The helper matches Chromium tabs by name and checks the site before pasting. Multiple tabs, a streaming answer or changes to app controls can prevent detection. The helper uses the model already selected in the destination and cannot independently verify its billing or quota.

**Privacy.** Send uses the Windows clipboard, which can be retained by clipboard history or sync. Do not use it for secrets or private project data. The helper stores only the pair and screen position in the local AI-Continuity folder. It does not install a service, open a network port, or start at login.

## Smart reply extraction

The **Reply** tier (and the last fallback in **Auto**) now does more than grab the newest answer:

- **Completion detection.** Before reading, it waits until the provider finishes. A visible Stop/Stop-generating button means streaming; the reply signal (answer text on DeepSeek, the reply button elsewhere) must stay unchanged for consecutive 500 ms polls. If nothing stabilises within 30 s, Send aborts — it never pastes a half-written reply.
- **Final answer.** Devin Local requires the response immediately beside its feedback buttons and the waiting indicator. DeepSeek requires the newest message with response actions. Other apps need recognized answer controls inside the composer document. The relay ignores unrelated app text and removes fenced code. This is a structural filter, so review mixed prose and logs with **Preview reply** or select the exact lines.
- **Confidence fail-safe.** Send refuses with "Could not confidently identify the final AI response — try selecting it manually." when the result is empty, under 20 characters, still streaming, ambiguous between multiple blocks, or contains intermediate markers ("Let me think", "Analyzing...", "Calling tool", ...).
- **Preview.** Choose **Auto** then **Preview reply** to inspect the current answer without submitting. Apps that require their Copy button may update the clipboard. Choose **Devin** for the installed app and **Devin Web** for Chrome.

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

Rules tune the minimum length, completion timing and filters. New application layouts may require adapter changes. The overlay refuses an uncertain match. Select the desired text and click **Send** if necessary.

## Developer checks

From the project root in PowerShell, run `.\scripts\build_overlay.ps1` to compile with the installed .NET Framework compiler and test all 30 ordered pairs plus the in-memory transfer/extraction checks. `.\scripts\build_overlay.ps1 -Check` additionally runs `--check` (live control detection, read-only). Run `dist\AI-Continuity.exe --check | Out-String` to report supported controls without printing or sending chat text, and `--probe` for the UIA tree dumps described above. Run the executable without flags to show the bar. The executable uses Windows UI Automation. Detection depends on the English labels and installed program locations in this setup.


## Hybrid OCR & Global Hotkeys

- **Hotkeys:**
  - `Ctrl + Alt + Space` — toggle overlay visibility (show/hide; pins on screen even outside recognized chats).
  - `Ctrl + Alt + S` — quick send from the active chat to the selected destination.
  - `Ctrl + Alt + O` — manual drag-to-select **Screen OCR** capture (`Esc` or right-click cancels).
- **Capture priority (`Auto`):** Selection → Fresh same-app Clipboard → Verified native reply / Copy control → **Windows OCR** (`Windows.Media.Ocr`, `1.5×` upscale) → **Tesseract 5** (`--oem 1`, optional fallback when Windows OCR is unavailable or uncertain) → Manual region selection.
- **Safety:** OCR never runs when native extraction succeeds and never bypasses `Bridge.Guard` credential blocks, source changes, streaming checks, or existing drafts. OCR-derived text always opens a compact review dialog (`Send →`, `Retry`, `Select Region`, `Cancel`); verified native captures remain one-click.
- **Benchmark:** Run `& .\dist\AI-Continuity.exe --ocr-bench | Out-String` to measure synthetic in-memory latency (median / p95) and recall. See `OCR_BENCHMARKS.md` for measured numbers and rollback commands.
- **Tray menu:** Right-click the notification-area icon for **Show overlay in chats**, **Hide when Chrome bar is visible**, **Start with Windows**, **Open diagnostics log**, and **Exit**.


## v0.7.0 — Floating Green Logo, Console & Prompt Protocol

- **Collapsed widget:** Floating `48×48` original green AI-Continuity logo with status dot (Green Ready, Blue running, Amber waiting, Red error, Grey paused). Single click expands; drag moves without expanding (4 px threshold); right-click opens quick menu; `Esc` collapses.
- **Console (`Ctrl+Alt+C` or `▣` button):** Integrated `640×660` panel with 8 sections — **Overview**, **AI Applications**, **Create AI Prompt**, **Capture & OCR**, **Transfer History** (metadata-only, no message bodies), **Automation** (`Send when ready`), **Diagnostics** (self-test & sanitized report), and **Settings**.
- **Create AI Prompt:** Generates standardized instructions using `AICONTINUITY RESULT START` / `AICONTINUITY RESULT END` markers (Universal, Coding Task, Research, Review & Debug, Short, Detailed, optional Ref ID, custom templates). Clicking **Copy Prompt** prevents `Auto` from accidentally forwarding the setup prompt.
- **Global shortcuts:**
  - `Ctrl+Alt+Space` — expand / collapse Relay widget
  - `Ctrl+Alt+S` — Send (same pipeline as clicking `Send →`)
  - `Ctrl+Alt+O` — manual drag-to-select Screen OCR region
  - `Ctrl+Alt+C` — open / close Console
  - `Escape` — cancel active capture/wait or collapse
- **Notices & rollback:** Reused Hover widget gesture and palette tokens (MIT License) are credited in `THIRD_PARTY_NOTICES.md`. Previous v0.6 build is backed up at `%LOCALAPPDATA%\AI-Continuity\backup-pre-v070\`.


## v0.7.1 — Claude Desktop & Claude Web (9 Apps / 72 Pairs)

- **Shared registry (`AppSpec` in `ChatBridge.cs`):** Supports **9** targets (`DeepSeek`, `Gemini`, `ChatGPT`, `ChatGPT Web`, `Claude`, `Claude Web`, `Antigravity`, `Devin`, `Devin Web`) and all **72 ordered source-destination pairs**.
- **Claude Desktop:** Discovered dynamically via MSIX path (`\WindowsApps\Claude_` + `__pzs8sxrjxfjjc`), excluding the `~/.local/bin/claude.exe` CLI. When launched without `--force-renderer-accessibility`, Claude exposes a shallow UIA tree; Console displays `OCR ready (accessibility off)` and uses the Claude OCR profile (`LeftRatio=0.20`, excludes sidebar/header/composer/artifacts). Optional CDP port `9226` (`AICONT_CLAUDE_CDP`).
- **Claude Web (`https://claude.ai/`):** Full HTTPS origin validation, ProseMirror composer detection (excluding search, rename, project settings, feedback, and artifact editors), response action bar matching, and optional Chrome extension support (`0.6.6`, `content-claude.js`).
- **Create AI Prompt:** Added Claude-specific rules (keep thinking sections, web search traces, tool logs, citations, and artifact controls outside markers) and 3 new variants (`Code Review`, `Project Continuation`, `Detailed Handoff`).
- **Floating logo:** Collapsed green AI-Continuity logo sized to **`44 × 44` px** (tight circular border, proportionally scaled status dot). Expanded toolbar (`486×96`) and Console (`640×660`) unchanged.
- **Rollback:** `%LOCALAPPDATA%\AI-Continuity\backup-pre-v071\`.
