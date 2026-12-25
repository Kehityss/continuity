# AI-Continuity Relay (browser extension)

A Manifest V3 Chrome extension that relays the **last assistant
message** between a Devin chat tab (`app.devin.ai`) and a DeepSeek
chat tab (`chat.deepseek.com`) with **one button press per
direction**. It is a convenience wrapper around two chat UIs — it is
independent of the `aicont` Python core and shares no code with it.

## What one press does

1. The overlay button on the current tab extracts the last assistant
   message (strict extraction — see below).
2. The background worker finds the other site's most recently active
   tab.
3. It pastes the exact text into that tab's input, waits for the send
   button to enable (up to 2s), and clicks send.
4. It switches focus to that tab. The tab you left shows
   `sent ✓ — switched to …`; the tab you land on shows
   `received NNN chars ✓`.

There is no second press, no popup action, no manual tab switching,
and no streaming wait — after send, the job is done.

## Install (Load unpacked)

1. Open `chrome://extensions`.
2. Enable **Developer mode** (top-right toggle).
3. Click **Load unpacked** and select this `extension/` directory.
4. Open `https://app.devin.ai/…` and `https://chat.deepseek.com/` in
   two tabs. Each gets a small overlay, bottom-right.

## Overlay

- One primary button: **Send to DeepSeek ➜** on Devin,
  **Send to Devin ➜** on DeepSeek.
- Status line underneath (`reading…`, `sending to …`,
  `sent ✓ — switched to …`, `error: …`).
- `⋮⋮` grip drags the overlay (position is remembered); `×` hides it —
  re-enable it in the popup or via **Reset all to defaults**.
- The overlay container is `pointer-events: none`; only the buttons
  and grip receive clicks, so it never blocks the chat input.

## Extraction rules (source side)

- Uses **only** the `last_assistant_message` selector's `textContent`
  (last match in document order). Never `body.textContent`, never
  `innerHTML`.
- Child elements matching every `noise_selectors` entry are stripped
  from a clone first (copy buttons, timestamps, etc.).
- Whitespace is trimmed, 3+ newlines collapse to 2, zero-width
  characters are removed.
- Output is capped at 50,000 chars; longer text is truncated with a
  `…[truncated at 50000 chars]` marker.
- Empty extraction → `error: empty message`, nothing is sent.

## Paste rules (target side)

- Sets the `input_box` value to the exact text (works for both
  `<textarea>`/`<input>` and `contenteditable` React-style inputs,
  dispatching bubbling `input`/`change` events).
- Never appends, never adds greetings, prefixes, suffixes, or quotes.
- Waits 100ms, then polls the `send_button` for up to 2s until enabled;
  still disabled → `send_button_disabled`, aborts **without**
  switching tabs.

## Errors (shown on the overlay, never crash, never send)

`source tab not open` · `target tab not open — open DeepSeek in another
tab and retry` · `input_box not found (<selector>)` ·
`send_button not found (<selector>)` / `send_button_disabled` ·
`empty_message` · multiple target tabs → uses the most recently active
one and notes it · `origin not in host_permissions`.

## Settings (popup)

The toolbar popup is **settings only** — there is no action button
there by design.

- Per-site JSON editors for `input_box`, `send_button`,
  `last_assistant_message`, `stop_generating`, `noise_selectors`.
- Overlay on/off toggles per site.
- Per-site and full **Reset to defaults**.

Changes save to `chrome.storage.local` and open chat tabs pick them up
via `storage.onChanged` — no rebuild, no reload required.

### Fixing a selector after a UI change

1. On the chat page, DevTools (`F12`) → inspect the element you need
   (the message bubble, the input, the send button).
2. Right-click → **Copy → Copy selector** (or craft a more stable
   one).
3. Click the extension icon → paste into the matching field of the
   site's JSON → **Save**.

The overlay names the exact selector that failed
(`input_box not found (…)`), so you always know which field to fix.

## Files

| File | Role |
|---|---|
| `manifest.json` | MV3 manifest: `tabs`, `scripting`, `storage`; host permissions for the two chat origins; content scripts per site; background service worker; popup. |
| `selectors.json` | Default selectors per site. Loaded at runtime; overrides live in `chrome.storage.local`, so edits never require a rebuild. |
| `overlay.css` | Overlay styling (bottom-right, non-blocking). |
| `content-devin.js` / `content-deepseek.js` | One-line site shims (`AICONT_SITE`). |
| `content-common.js` | Shared content script: settings load, overlay, strict extract, strict paste+send. |
| `background.js` | Single-press orchestrator: find target tab, relay message, switch focus, report status. |
| `popup.html` / `popup.js` | Settings UI only. |

## Warnings

- **Terms of service.** Both providers' ToS may restrict automated
  interaction with their chat UIs. This extension automates your own
  browser session; use at your own risk.
- **Selector fragility.** These UIs change without notice; selectors
  will break. The overlay reports which selector failed, and the popup
  lets you fix it live.
- **No guarantees.** Best-effort DOM automation — verify the paste
  landed before assuming the send happened.
