# AI-Continuity Relay (browser extension)

A Manifest V3 Chrome extension that relays the **last assistant
message** between chat tabs on three supported sites — Devin
(`app.devin.ai`), DeepSeek (`chat.deepseek.com`), and Gemini
(`gemini.google.com`) — with **one button press per direction**. It
is a convenience wrapper around chat UIs — it is independent of the
`aicont` Python core and shares no code with it.

## What one press does

1. Pick a target in the overlay's dropdown (all other supported sites
   that currently have an open tab; the last-used target is the
   default and persists across tabs).
2. The button on the current tab extracts the last assistant message
   (strict extraction — see below).
3. The background worker finds the chosen site's most recently active
   tab.
4. It pastes the exact text into that tab's input, waits for the send
   button to enable (up to 2s), and clicks send.
5. It switches focus to that tab. The tab you left shows
   `sent ✓ — switched to …`; the tab you land on shows
   `received NNN chars ✓`.

There is no second press, no popup action, no manual tab switching,
and no streaming wait — after send, the job is done. Any pair works:
Devin→DeepSeek, Devin→Gemini, DeepSeek→Gemini, and back.

## Install (Load unpacked)

1. Open `chrome://extensions`.
2. Enable **Developer mode** (top-right toggle).
3. Click **Load unpacked** and select this `extension/` directory.
4. Open one chat tab per site you want to relay between. Each gets a
   small overlay, bottom-right.

## Overlay

- Target dropdown + one primary button whose label reflects the
  selection: **Send to DeepSeek ➜** / **Send to Gemini ➜** /
  **Send to Devin ➜**.
- The dropdown lists every *other* supported site with an open tab
  (`DeepSeek (2 tabs)` when a site has several — the most recently
  active tab is used). With only one other site open it effectively
  behaves like the old fixed "Send to …" button.
- No other site tab open → button disabled, status shows
  `no target tab open`.
- Status line underneath (`reading…`, `sending to …`,
  `sent ✓ — switched to …`, `error: …`).
- `⋮⋮` grip drags the overlay (position is remembered); `×` hides it —
  re-enable it in the popup or via **Reset all to defaults**.
- The overlay container is `pointer-events: none`; only the select,
  buttons, and grip receive clicks, so it never blocks the chat input.

## Extraction rules (source side)

- Uses **only** the `last_assistant_message` selector's `textContent`
  (last match in document order). Never `body.textContent`, never
  `innerHTML`.
- Child elements matching every `noise_selectors` entry are stripped
  from a clone first (copy buttons, timestamps, action bars, etc.).
- Whitespace is trimmed, 3+ newlines collapse to 2, zero-width
  characters are removed.
- Output is capped at 50,000 chars; longer text is truncated with a
  `…[truncated at 50000 chars]` marker.
- Empty extraction → `error: empty message`, nothing is sent.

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

## Errors (shown on the overlay, never crash, never send)

`source tab not open` · `target tab not open — open <Site> in another
tab and retry` · `invalid_target` · `input_box not found (<selector>)` ·
`send_button not found (<selector>)` / `send_button_disabled` ·
`empty_message` · multiple target tabs → uses the most recently active
one and notes it · `origin not in host_permissions` ·
`no target tab open` (picker state, not an error).

## Settings (popup)

The toolbar popup is **settings only** — there is no action button
there by design.

- Per-site JSON editors for `input_box`, `send_button`,
  `last_assistant_message`, `stop_generating`, `noise_selectors`
  (Devin, DeepSeek, and Gemini sections).
- Overlay on/off toggles per site.
- Per-site and full **Reset to defaults**.

Changes save to `chrome.storage.local` and open chat tabs pick them up
via `storage.onChanged` — no rebuild, no reload required.

### Fixing a selector after a UI change

1. On the chat page, DevTools (`F12`) → inspect the element you need
   (the message bubble, the input, the send button).
2. Right-click → **Copy → Copy selector** (or craft a more stable
   one).
3. Click the extension icon → paste into the matching field of that
   site's JSON → **Save**.

The overlay names the exact selector that failed
(`input_box not found (…)`), so you always know which field to fix.
Repeat per site — three sites means three sets of selectors to keep
alive.

## Files

| File | Role |
|---|---|
| `manifest.json` | MV3 manifest: `tabs`, `scripting`, `storage`; host permissions for the three chat origins; content scripts per site; background service worker; popup. |
| `selectors.json` | Default selectors per site. Loaded at runtime; overrides live in `chrome.storage.local`, so edits never require a rebuild. |
| `overlay.css` | Overlay styling (bottom-right, non-blocking, target picker). |
| `content-devin.js` / `content-deepseek.js` / `content-gemini.js` | One-line site shims (`AICONT_SITE`). |
| `content-common.js` | Shared content script: settings load, overlay + target picker, strict extract, strict paste+send (with contenteditable fallback). |
| `background.js` | Orchestrator: target discovery (`aicont-targets`), find most-recently-active tab, relay message, switch focus, report status. |
| `popup.html` / `popup.js` | Settings UI only (three site sections). |

## Warnings

- **Terms of service.** All three providers' ToS may restrict
  automated interaction with their chat UIs. This extension automates
  your own browser session; use at your own risk. Three sites means
  three ToS exposures.
- **Selector fragility.** These UIs change without notice;
  selectors will break — Gemini's especially, since its defaults are
  unverified best-effort. The overlay reports which selector failed,
  and the popup lets you fix it live.
- **No guarantees.** Best-effort DOM automation — verify the paste
  landed before assuming the send happened.
