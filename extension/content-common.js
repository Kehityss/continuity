/* global AICONT_SITE */
(function () {
  'use strict';

  const SITE = window.AICONT_SITE; // 'devin' | 'deepseek' (set by site shim)
  const OTHER = SITE === 'devin' ? 'deepseek' : 'devin';
  const OTHER_LABEL = OTHER === 'deepseek' ? 'DeepSeek' : 'Devin';
  const MAX_CHARS = 50000;
  const SEND_WAIT_MS = 2000;
  const PASTE_SETTLE_MS = 100;

  let settings = { selectors: {}, overlay: {} };
  let overlayEl = null;
  let statusEl = null;
  let btnEl = null;

  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

  // ---------- settings ----------

  async function fetchDefaults() {
    try {
      const res = await fetch(chrome.runtime.getURL('selectors.json'));
      return await res.json();
    } catch (e) {
      return {};
    }
  }

  async function loadSettings() {
    const stored = await chrome.storage.local.get([
      'aicont_selectors',
      'aicont_overlay',
      'aicont_pos',
    ]);
    const defaults = await fetchDefaults();
    const saved = (stored.aicont_selectors) || {};
    const selectors = {};
    for (const site of ['devin', 'deepseek']) {
      selectors[site] = Object.assign(
        {},
        defaults[site] || {},
        saved[site] || {}
      );
    }
    settings = {
      selectors,
      overlay: Object.assign(
        { devin: true, deepseek: true },
        stored.aicont_overlay || {}
      ),
      pos: stored.aicont_pos || {},
    };
  }

  // ---------- DOM helpers ----------

  function queryAllSafe(root, sel) {
    if (!sel) return [];
    try {
      return Array.from(root.querySelectorAll(sel));
    } catch (e) {
      // One bad selector in a comma list kills the whole query;
      // retry each part separately.
      const out = [];
      for (const part of sel.split(',')) {
        try {
          out.push(...root.querySelectorAll(part.trim()));
        } catch (e2) { /* skip bad part */ }
      }
      return out;
    }
  }

  function queryFirstSafe(sel) {
    return queryAllSafe(document, sel)[0] || null;
  }

  function isEnabled(el) {
    if (!el) return false;
    if (el.disabled) return false;
    if (el.getAttribute && el.getAttribute('aria-disabled') === 'true') {
      return false;
    }
    return true;
  }

  // ---------- extraction (source side) ----------

  function extractMessage() {
    const spec = settings.selectors[SITE] || {};
    const sel = spec.last_assistant_message;
    const els = queryAllSafe(document, sel);
    if (!els.length) return '';
    const el = els[els.length - 1]; // most recent assistant message

    const clone = el.cloneNode(true);
    for (const ns of spec.noise_selectors || []) {
      for (const n of queryAllSafe(clone, ns)) n.remove();
    }

    let text = clone.textContent || '';
    text = text.replace(/[\u200B-\u200D\uFEFF\u2060]/g, ''); // zero-width chars
    text = text.replace(/\n{3,}/g, '\n\n');
    text = text.trim();
    if (text.length > MAX_CHARS) {
      text = text.slice(0, MAX_CHARS) + '\n…[truncated at 50000 chars]';
    }
    return text;
  }

  // ---------- paste + send (target side) ----------

  async function pasteAndSend(text) {
    const spec = settings.selectors[SITE] || {};

    const input = queryFirstSafe(spec.input_box);
    if (!input) {
      return { ok: false, error: `input_box not found (${spec.input_box})` };
    }
    const sendBtn = queryFirstSafe(spec.send_button);
    if (!sendBtn) {
      return { ok: false, error: `send_button not found (${spec.send_button})` };
    }

    input.focus();
    if (input.isContentEditable) {
      input.textContent = text;
    } else {
      input.value = text;
    }
    const ev = new InputEvent('input', {
      bubbles: true,
      inputType: 'insertText',
      data: text,
    });
    input.dispatchEvent(ev);
    input.dispatchEvent(new Event('change', { bubbles: true }));

    await sleep(PASTE_SETTLE_MS);

    // Send button may be disabled until the UI registers the input.
    const deadline = Date.now() + SEND_WAIT_MS;
    let btn = queryFirstSafe(spec.send_button) || sendBtn;
    while (!isEnabled(btn) && Date.now() < deadline) {
      await sleep(50);
      btn = queryFirstSafe(spec.send_button) || btn;
    }
    if (!isEnabled(btn)) {
      return { ok: false, error: 'send_button_disabled' };
    }
    btn.click();
    return { ok: true };
  }

  // ---------- overlay ----------

  function setStatus(line, kind) {
    if (!statusEl) return;
    statusEl.textContent = line;
    overlayEl.classList.remove('aicont-error', 'aicont-ok');
    if (kind === 'error') overlayEl.classList.add('aicont-error');
    if (kind === 'ok') overlayEl.classList.add('aicont-ok');
  }

  function buildOverlay() {
    overlayEl = document.createElement('div');
    overlayEl.id = 'aicont-relay';

    const top = document.createElement('div');
    top.className = 'aicont-top';

    const grip = document.createElement('div');
    grip.className = 'aicont-grip';
    grip.textContent = '⋮⋮';
    grip.title = 'drag';

    const hide = document.createElement('button');
    hide.className = 'aicont-hide';
    hide.textContent = '×';
    hide.title = 'hide overlay (re-enable in extension popup)';

    btnEl = document.createElement('button');
    btnEl.className = 'aicont-btn';
    btnEl.textContent = `Send to ${OTHER_LABEL} ➜`;

    statusEl = document.createElement('div');
    statusEl.className = 'aicont-status';

    top.appendChild(grip);
    top.appendChild(hide);
    overlayEl.appendChild(top);
    overlayEl.appendChild(btnEl);
    overlayEl.appendChild(statusEl);
    document.documentElement.appendChild(overlayEl);

    // Restore saved position.
    const pos = settings.pos[SITE];
    if (pos) {
      overlayEl.style.right = 'auto';
      overlayEl.style.bottom = 'auto';
      overlayEl.style.left = pos.left + 'px';
      overlayEl.style.top = pos.top + 'px';
    }

    // Drag via the grip only (the rest stays pointer-events:none).
    grip.addEventListener('pointerdown', (e) => {
      e.preventDefault();
      const startX = e.clientX;
      const startY = e.clientY;
      const rect = overlayEl.getBoundingClientRect();
      const offX = startX - rect.left;
      const offY = startY - rect.top;
      const move = (ev) => {
        overlayEl.style.right = 'auto';
        overlayEl.style.bottom = 'auto';
        overlayEl.style.left = Math.max(0, ev.clientX - offX) + 'px';
        overlayEl.style.top = Math.max(0, ev.clientY - offY) + 'px';
      };
      const up = () => {
        document.removeEventListener('pointermove', move);
        document.removeEventListener('pointerup', up);
        const r = overlayEl.getBoundingClientRect();
        chrome.storage.local.get('aicont_pos', (stored) => {
          const all = (stored && stored.aicont_pos) || {};
          all[SITE] = { left: r.left, top: r.top };
          chrome.storage.local.set({ aicont_pos: all });
        });
      };
      document.addEventListener('pointermove', move);
      document.addEventListener('pointerup', up);
    });

    hide.addEventListener('click', () => {
      overlayEl.remove();
      overlayEl = null;
      chrome.storage.local.get('aicont_overlay', (stored) => {
        const all = (stored && stored.aicont_overlay) || {};
        all[SITE] = false;
        chrome.storage.local.set({ aicont_overlay: all });
      });
    });

    btnEl.addEventListener('click', onSendClick);
  }

  function ensureOverlay() {
    if (!settings.overlay[SITE]) {
      if (overlayEl) { overlayEl.remove(); overlayEl = null; }
      return;
    }
    if (!overlayEl && document.documentElement) buildOverlay();
  }

  // ---------- single-press flow ----------

  async function onSendClick() {
    if (!btnEl) return;
    btnEl.disabled = true;
    setStatus('reading…');
    try {
      const text = extractMessage();
      if (!text) {
        setStatus('error: empty message', 'error');
        return;
      }
      setStatus(`sending to ${OTHER_LABEL}…`);
      const res = await chrome.runtime.sendMessage({
        type: 'aicont-relay',
        site: SITE,
        text: text,
      });
      if (res && res.ok) {
        // Final status arrives via 'aicont-status' from background;
        // show a fallback in case it doesn't.
        setStatus(`sent ✓ — switched to ${OTHER_LABEL}`, 'ok');
      } else {
        setStatus('error: ' + ((res && res.error) || 'unknown'), 'error');
      }
    } catch (e) {
      setStatus('error: ' + (e && e.message ? e.message : String(e)), 'error');
    } finally {
      btnEl.disabled = false;
    }
  }

  // ---------- messages from background ----------

  chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
    if (!msg || typeof msg !== 'object') return;
    if (msg.type === 'aicont-paste') {
      pasteAndSend(msg.text || '')
        .then(sendResponse)
        .catch((e) => sendResponse({ ok: false, error: String(e) }));
      return true; // async response
    }
    if (msg.type === 'aicont-status') {
      setStatus(msg.line || '', msg.kind);
      sendResponse({ ok: true });
      return false;
    }
    return false;
  });

  // ---------- boot ----------

  (async () => {
    await loadSettings();
    if (document.readyState === 'loading') {
      document.addEventListener('DOMContentLoaded', ensureOverlay);
    } else {
      ensureOverlay();
    }
  })();

  chrome.storage.onChanged.addListener(() => {
    loadSettings().then(ensureOverlay);
  });
})();
