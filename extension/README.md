# AI-Continuity Relay (browser extension)

The Chrome extension supports Gemini, DeepSeek, Devin Web and ChatGPT. Use the Windows overlay for installed apps.

**Send** uses highlighted text first, then a recent selection copied in this tab, then the latest finished answer. A browser copy expires after two minutes, leaving the tab or a send attempt. The extension never reads the system clipboard. Use the desktop Clipboard mode for an external copy.

Automatic extraction uses the newest recognized turn, skips code blocks and hidden controls, and checks that the answer stays stable. It stops on a visible generation control or an uncertain result. A reply under 20 characters needs manual selection. Preview before sharing sensitive material. UI changes and unmarked logs can affect detection.

## Visibility

Open the extension popup and switch **Show overlay automatically** on or off. The choice persists and applies immediately in connected tabs. **Settings** retains individual site exceptions. The X hides the shortcut for the current visit only. Switch tabs and return or refresh to bring it back. This controls the Chrome toolbar independently of the Windows tray switch.

The relay checks the destination before sending. If delivery cannot be confirmed, check the receiving conversation before retrying. Automatic exchanges stop if the chat address changes.

## Compact toolbar

The source follows the active chat. Choose the destination on the right and click **Send**. **Copy** reads the final answer without sending. **Auto** starts a separate, confirmed multi-round exchange. The three dots show history and diagnostics. Colors follow the page automatically. The toolbar respects reduced transparency, motion and high contrast preferences.

Devin Web requires an enabled chat editor. Search and command fields are excluded even with older saved selectors. If its chat is unavailable, use the desktop overlay with Devin Local.

## Share a reply

1. Open the two chats you want to use. Keep one tab per service if possible.
2. On the chat you want to share from, click the green AI Continuity icon.
3. Read the preview. Scroll inside it for longer answers. Refresh if the answer changes.
4. Choose the other chat and click **Send**. Only the displayed reply is sent.

Opening the popup never sends a message. If the other service has multiple tabs, the most recently used one receives the reply. Check the destination first. If its composer already contains a draft, the extension stops. The extension cannot verify account charges. Use only chats with confirmed included usage and check that the text is safe to share.

## Install (Load unpacked)

1. Open `chrome://extensions`.
2. Enable **Developer mode** (top-right toggle).
3. Click **Load unpacked** and select this `extension/` directory.
4. Open one chat tab per site you want to relay between. Each gets a
   small overlay, bottom-right.

## In-chat shortcut

Choose the other service and press **Send** for a quick send without a preview.
Drag the title to move the shortcut. Use the minus button to shrink it and the plus button to expand it.
The close button hides the shortcut on this service. Restore it from **Settings** and press **Save settings**.
If no destination is available, open another chat from the extension and return to the first tab.

## Extraction rules (source side)

- Uses **only** the `last_assistant_message` selector's `textContent`
  (last match in document order). Never `body.textContent`, never
  `innerHTML`.
- Child elements matching every `noise_selectors` entry are stripped
  from a clone first (copy buttons, timestamps, action bars, etc.).
- The extension keeps the extracted text intact and checks the receiving
  field before submitting. Browser and provider limits still apply.
- An empty response cannot be sent.

## Paste rules (target side)

- Sets the `input_box` value to the exact text (works for both
  `<textarea>`/`<input>` and `contenteditable` editors, dispatching
  bubbling `input`/`change` events).
- Never appends, never adds greetings, prefixes, suffixes, or quotes.
- Waits 100ms, then polls the `send_button` for up to 2s until enabled;
  still disabled → `send_button_disabled`, aborts **without**
  switching tabs.

### Gemini paste (contenteditable fallback)

Gemini's composer is a `contenteditable` div (Quill-based), and
setting `textContent` does not always fire the editor's change
handlers. The paste path therefore works in two steps:

1. Set `textContent`/`value` + dispatch bubbling `input`/`change`
   events (works for Devin and DeepSeek).
2. If the send button is still disabled ~500ms into the poll **and**
   the input is contenteditable, retry once via
   `document.execCommand('insertText', …)` after clearing — this goes
   through the editor's own input pipeline. Polling continues to the
   2s cap; still disabled → `send_button_disabled`.

The clipboard API is deliberately not used (it requires a user gesture
the extension does not have).

## Gemini notes

- **Selectors are best-effort defaults and WILL need fixing on first
  use.** Gemini's DOM uses custom elements (`<model-response>`) and
  hashed classes; expect to inspect and update selectors via the
  popup.
- `last_assistant_message` defaults to `model-response` (last match =
  latest reply). If Gemini's "multiple drafts" feature is on, the
  extracted text is whatever the currently rendered response
  container holds — best-effort.
- `noise_selectors` defaults strip action chrome inside responses:
  copy/regenerate/share/thumbs buttons, citation and source chips,
  draft toggles, timestamps. Extend the list in the popup if new
  chrome appears.
- **Rate limits:** Gemini's free tier is aggressively rate-limited.
  Each relay is one send; back off if you see errors or empty
  responses.

## Check a chat

Open **Settings > Advanced settings > Check this tab**. This checks the active chat without sending anything. The input and send button should be found. Some controls are only visible while the chat is generating an answer. If needed, change the rules under **Edit site selectors**, save, then check again.

## Auto-bounce (hands-off relay rounds)

For a DeepSeek exchange, open the intended DeepSeek conversation and a second
supported chat in Chrome. Pick the destination in the Relay bar, click **Auto**,
and confirm the round count. Each round sends a completed reply in each
direction. The exchange stops if either conversation changes or a completed
reply cannot be verified. Press Escape to stop future transfers.

The overlay's **Auto** button asks for confirmation before starting the selected rounds between
the current tab's site and the picked target — confirm the message count before starting:

- Each round is a **there-and-back pair**: your message goes to the
  target, its reply is extracted after streaming completes and sent
  back, and that reply is extracted for the next round. (So N rounds
  = 2N sends — remember this for rate limits.)
- While running, the button becomes **Stop** (either tab can stop
  it; pressing **Esc** in either chat tab also aborts). Send and the
  target picker are disabled until the loop ends or stops.
- Status lines show the pair and phase:
  `Round 2/3 — sending to DeepSeek…` →
  `Round 2/3 — waiting for DeepSeek response…` →
  `Round 2/3 — sending back to Devin…` → `Round 2/3 done ✓`.
- On any round error (`input_box not found`, `send_button_disabled`,
  `streaming_timeout`, `empty_message`, rate-limit empty replies)
  the loop **stops** and the error shows on both tabs' overlays. It
  never auto-retries — back off manually.
- When all rounds finish, focus returns to the tab you started on.

### Configuration (Settings)

| Setting | Default | Notes |
|---|---|---|
| Rounds | 3 | clamped to 1–10; higher values are clamped and noted |
| Delay after each response | 1 second | settle pause between legs |
| Streaming timeout | 60 seconds | per-response wait cap |

Streaming completion is detected by whichever fires first: the
`stop_generating` indicator disappearing after having been seen, or
the last assistant message's text being unchanged across consecutive
500 ms polls (and different from the pre-send message). Extraction
after completion uses the same strict rules as single-press relay.

### Gemini caveats for auto-bounce

- Gemini streams in phases (sometimes reasoning → answer). The
  "unchanged for 2 polls" rule can false-trigger between phases,
  yielding a truncated reply — if you see that, raise the delay and/or
  timeout in the popup.
- Gemini's "Show drafts" picker: extraction uses the currently
  selected draft's container. Auto-bounce with drafts enabled is
  best-effort — disable drafts for reliable loops.
- Gemini's free tier is aggressively rate-limited. N rounds = 2N
  sends; on a 429 or "try again later" reply the loop stops with an
  error — back off and retry later.

## Settings

Click **Settings** to show or hide shortcuts and choose how many rounds Auto runs.
**Advanced settings** contains timing in seconds, chat checks, site rules and a reset option.
Choose **Save settings** to apply changes to open chats. Settings stay in local Chrome storage.

## Local browser test

With Playwright and Chromium installed, run `node scripts/test_extension.cjs` from the project root.
The test runs in a disposable profile using intercepted mock chat pages. It does not contact a provider.

## Files

| File | Role |
|---|---|
| `manifest.json` | MV3 manifest: `tabs`, `scripting`, `storage`; host permissions for the three chat origins; content scripts per site; background service worker; popup. |
| `selectors.json` | Default selectors per site. Loaded at runtime; overrides live in `chrome.storage.local`, so edits never require a rebuild. |
| `overlay.css` | Overlay styling (movable, collapsible shortcut). |
| `content-devin.js` / `content-deepseek.js` / `content-gemini.js` | One-line site shims (`AICONT_SITE`). |
| `content-common.js` | Shared content script: settings load, overlay + target picker, strict extract, strict paste+send (with contenteditable fallback). |
| `background.js` | Orchestrator: target discovery (`aicont-targets`), find most-recently-active tab, relay message, switch focus, report status. |
| `popup.html` / `popup.js` | Chat picker, preview, sharing and settings. Styled by popup.css. |

## Warnings

- **Terms of service.** All three providers' ToS may restrict
  automated interaction with their chat UIs. This extension automates
  your own browser session; use at your own risk. Three sites means
  three ToS exposures.
- **Selector fragility.** These UIs change without notice;
  selectors will break — Gemini's especially, since its defaults are
  unverified best-effort. Use the chat check in the popup to diagnose problems.
- **No guarantees.** Best-effort DOM automation — verify the paste
  landed before assuming the send happened.
