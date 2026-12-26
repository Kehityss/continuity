/* global AICONT_SITE */
(function () {
  'use strict';

  const SITE = window.AICONT_SITE; // 'devin' | 'deepseek' | 'gemini' | 'chatgpt' | 'claude'
  const SITES = ['devin', 'deepseek', 'gemini', 'chatgpt', 'claude'];
  const LABEL = { devin: 'Devin', deepseek: 'DeepSeek', gemini: 'Gemini', chatgpt: 'ChatGPT', claude: 'Claude' };
  const EXT_VERSION = chrome.runtime.getManifest().version;
  // A slow ping can cause Chrome to inject an existing content script again.
  // Keep exactly one handler per isolated document.
  if (window.__aicontRelayVersion === EXT_VERSION) return;
  window.__aicontRelayVersion = EXT_VERSION;
  const SEND_WAIT_MS = 2500;
  const STREAM_POLL_MS = 500;
  const STREAM_START_GRACE_MS = 400;

  let settings = { selectors: {}, overlay: {} };
  let overlayEl = null;
  let dismissed = false;
  let statusEl = null;
  let btnEl = null;
  let bounceBtnEl = null;
  let selectEl = null;
  let metaEl = null;
  let selftestEl = null;
  let historyListEl = null;
  let targets = []; // [{site, count}] — other sites with open tabs
  let bounceActive = false;
  let abortBounceWait = false;
  let sending = false;
  let preview = null;

  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
  const norm = (s) => (s || '').replace(/\s+/g, '');

  // ---------- settings ----------

  // Chrome can leave the old DOM and its listeners alive after an update.
  // A context can also disappear between an async read and its write.
  function connected() {
    try { return Boolean(chrome.runtime.id); }
    catch { return false; }
  }

  function showDisconnected() {
    if (!overlayEl) return;
    btnEl.disabled = bounceBtnEl.disabled = selectEl.disabled = true;
    overlayEl.classList.remove('aicont-running', 'aicont-ok');
    overlayEl.classList.add('aicont-error');
    statusEl.textContent = 'Extension updated. Refresh this tab to reconnect.';
  }

  async function savePreference(key, value, perSite = false) {
    try {
      if (!connected()) return showDisconnected();
      if (perSite) {
        const stored = await chrome.storage.local.get(key);
        if (!connected()) return showDisconnected();
        value = {...stored[key], [SITE]:value};
      }
      await chrome.storage.local.set({[key]:value});
    } catch {
      if (!connected()) showDisconnected();
      else if (statusEl) statusEl.textContent = 'Could not save this preference.';
    }
  }

  async function notifyBackground(message) {
    try {
      if (!connected()) return showDisconnected();
      await chrome.runtime.sendMessage(message);
    } catch {
      if (!connected()) showDisconnected();
      else if (statusEl) statusEl.textContent = 'Check the other chat. Relay unavailable.';
    }
  }

  async function fetchDefaults() {
    try {
      const res = await fetch(chrome.runtime.getURL('selectors.json'));
      return await res.json();
    } catch (e) {
      return {};
    }
  }

  function mergeSelectorSpec(defSpec, savedSpec) {
    const out = Object.assign({}, defSpec || {});
    for (const [k, v] of Object.entries(savedSpec || {})) {
      if (typeof v === 'boolean' || typeof v === 'number') { out[k] = v; continue; }
      const merged = [];
      for (const item of [...toSelectorList(v), ...toSelectorList(out[k])]) {
        if (item && !merged.includes(item)) merged.push(item);
      }
      out[k] = merged.length ? merged : out[k];
    }
    return out;
  }

  async function loadSettings() {
    const stored = await chrome.storage.local.get([
      'aicont_selectors',
      'aicont_overlay', 'aicont_enabled',
      'aicont_pos',
      'last_target_site',
      'streaming_timeout_ms',
    ]);
    const defaults = await fetchDefaults();
    const saved = stored.aicont_selectors || {};
    const selectors = {};
    for (const site of SITES) {
      selectors[site] = mergeSelectorSpec(defaults[site], saved[site]);
    }
    settings = {
      selectors,
      enabled: stored.aicont_enabled !== false,
      overlay: Object.assign(
        { devin: true, deepseek: true, gemini: true, chatgpt: true, claude: true },
        stored.aicont_overlay || {}
      ),
      pos: stored.aicont_pos || {},
      lastTarget: stored.last_target_site || null,
      streamingTimeoutMs: stored.streaming_timeout_ms || 60000,
    };
  }

  // ---------- DOM helpers ----------

  function splitSelectorAlternatives(sel) {
    const parts = [];
    let cur = '';
    let quote = null;
    let bracket = 0;
    let paren = 0;
    for (const ch of String(sel || '')) {
      if (quote) { cur += ch; if (ch === quote) quote = null; continue; }
      if (ch === '\'' || ch === '"') { quote = ch; cur += ch; continue; }
      if (ch === '[') { bracket += 1; cur += ch; continue; }
      if (ch === ']' && bracket > 0) { bracket -= 1; cur += ch; continue; }
      if (ch === '(') { paren += 1; cur += ch; continue; }
      if (ch === ')' && paren > 0) { paren -= 1; cur += ch; continue; }
      if (ch === ',' && bracket === 0 && paren === 0) {
        if (cur.trim()) parts.push(cur.trim());
        cur = '';
        continue;
      }
      cur += ch;
    }
    if (cur.trim()) parts.push(cur.trim());
    return parts;
  }

  function toSelectorList(sel) {
    if (Array.isArray(sel)) return sel;
    return sel ? [sel] : [];
  }

  // Union of matches across every selector (arrays and comma-lists).
  function queryAllSafe(root, sel) {
    const out = [];
    const seen = new Set();
    for (const s of toSelectorList(sel)) {
      for (const part of splitSelectorAlternatives(s)) {
        try {
          for (const el of root.querySelectorAll(part)) {
            if (seen.has(el) || overlayEl?.contains(el)) continue;
            seen.add(el);
            out.push(el);
          }
        } catch (e) { /* skip bad part */ }
      }
    }
    return out;
  }

  // First selector in priority order that yields a visible match
  // (falling back to first non-overlay match if none are visible).
  function queryFirstSafe(sel) {
    let fallback = null;
    for (const s of toSelectorList(sel)) {
      for (const part of splitSelectorAlternatives(s)) {
        try {
          for (const el of document.querySelectorAll(part)) {
            if (overlayEl?.contains(el)) continue;
            if (visibleEl(el)) return el;
            if (!fallback) fallback = el;
          }
        } catch (e) { /* skip bad part */ }
      }
    }
    return fallback;
  }

  // First non-empty selector group; returns its LAST visible element
  // (falling back to last match if none have layout rects).
  function queryLastSafe(sel) {
    for (const s of toSelectorList(sel)) {
      for (const part of splitSelectorAlternatives(s)) {
        let els;
        try { els = queryAllSafe(document, part); }
        catch (e) { continue; }
        if (els.length) {
          for (let i = els.length - 1; i >= 0; i--) {
            if (visibleEl(els[i])) return els[i];
          }
          return els[els.length - 1];
        }
      }
    }
    return null;
  }

  function normalizeClickable(el) {
    if (!el) return null;
    if (el.matches && el.matches("button,[role='button']")) return el;
    return (el.querySelector && el.querySelector("button,[role='button']")) || el;
  }

  function isEnabled(el) {
    const btn = normalizeClickable(el);
    if (!btn) return false;
    if (btn.disabled) return false;
    if (btn.getAttribute && btn.getAttribute('aria-disabled') === 'true') {
      return false;
    }
    const cls = btn.getAttribute && btn.getAttribute('class') || '';
    if (/\bdisabled\b/i.test(cls)) return false;
    try {
      const cs = getComputedStyle(btn);
      if (cs.pointerEvents === 'none') return false;
      if (parseFloat(cs.opacity) < 0.35) return false;
      if (cs.cursor === 'not-allowed') return false;
    } catch (e) { /* no computed style — treat as enabled */ }
    return true;
  }

  function visibleEl(el) {
    return !!(
      el &&
      el.getClientRects().length &&
      !el.hidden &&
      el.getAttribute('aria-hidden') !== 'true'
    );
  }

  // ---------- extraction (source side) ----------

  function lastMessageRaw() {
    // Compare the same verified final prose that would actually be sent.
    return latestReply();
  }

  // Read only turn boundaries and clone the chosen answer. Never substitute
  // the whole page or a broad CSS/AX guess after a confidence failure.
  function latestReply() {
    const spec = settings.selectors[SITE] || {};
    if (queryAllSafe(document, spec.stop_generating).some(visibleEl)) return '';
    const result = window.AIContExtractors?.[SITE]?.(document, spec);
    return result?.ok ? result.text : '';
  }

  function selected() {
    const el = document.activeElement;
    if (el?.matches('input[type=password]') || overlayEl?.contains(el)) return '';
    if (el?.matches('textarea,input') && el.selectionEnd > el.selectionStart)
      return el.value.slice(el.selectionStart, el.selectionEnd);
    const sel = window.getSelection();
    return sel && !sel.isCollapsed && !overlayEl?.contains(sel.anchorNode) ? sel.toString() : '';
  }

  // Only a real copy gesture in this chat qualifies. No global clipboard read.
  let copied = null;
  document.addEventListener('copy', e => {
    if (!e.isTrusted) return;
    const text = selected();
    copied = text.trim() ? {text, url:location.href, at:Date.now()} : null;
  }, true);
  document.addEventListener('visibilitychange', () => { if (document.hidden) copied = null; });

  function manualText() {
    const text = selected();
    if (text.trim()) return text;
    if (copied?.url === location.href && Date.now() - copied.at <= 120000) return copied.text;
    copied = null;
    return '';
  }

  async function extractMessage(manual = false) {
    let text = manual && manualText();
    if (!text) {
      const url = location.href;
      text = latestReply();
      for (let i = 0; text && i < 2; i++) {
        await sleep(250);
        if (url !== location.href || latestReply() !== text) text = '';
      }
    }
    if (/(?:-----BEGIN [^-\r\n]*PRIVATE KEY|(?:password|secret|token|api[_ -]?key)\s*[:=]\s*\S+|bearer\s+\S+|(?:sk-|ghp_|github_pat_|AIza|nvapi-)[\w-]{10,})/i.test(text)) {
      copied = null;
      text = '';
    }
    updateMeta(text);
    return text;
  }

  // ---------- paste + send (target side) ----------

  function setNativeValue(el, text) {
    try {
      const proto = el instanceof HTMLTextAreaElement
        ? HTMLTextAreaElement.prototype
        : HTMLInputElement.prototype;
      const setter = Object.getOwnPropertyDescriptor(proto, 'value').set;
      setter.call(el, text);
    } catch (e) {
      el.value = text;
    }
    dispatchInputEvents(el, text);
  }

  function dispatchInputEvents(input, text) {
    input.dispatchEvent(new InputEvent('input', {
      bubbles: true,
      inputType: 'insertText',
      data: text,
    }));
    input.dispatchEvent(new Event('change', { bubbles: true }));
  }

  function selectEditableEnd(el) {
    try {
      el.focus();
      const sel = window.getSelection();
      if (!sel) return;
      const range = document.createRange();
      range.selectNodeContents(el);
      range.collapse(false);
      sel.removeAllRanges();
      sel.addRange(range);
    } catch (e) { /* ignore */ }
  }

  async function pasteProseMirror(input, text) {
    selectEditableEnd(input);
    const dt = new DataTransfer();
    dt.setData('text/plain', text);
    input.dispatchEvent(new ClipboardEvent('paste', {
      bubbles: true,
      cancelable: true,
      clipboardData: dt,
    }));
    await sleep(100);
    if ((input.textContent || '').length > 0) return true;

    try {
      selectEditableEnd(input);
      document.execCommand('insertText', false, text);
      await sleep(100);
    } catch (e) { /* execCommand unsupported */ }
    if ((input.textContent || '').length > 0) return true;

    input.textContent = text;
    dispatchInputEvents(input, text);
    return (input.textContent || '').length > 0;
  }

  async function pasteQuill(input, text) {
    selectEditableEnd(input);
    const dt = new DataTransfer();
    dt.setData('text/plain', text);
    input.dispatchEvent(new ClipboardEvent('paste', {
      bubbles: true,
      cancelable: true,
      clipboardData: dt,
    }));
    await sleep(150);
    if ((input.textContent || '').length >= text.length * 0.8) return true;

    try {
      selectEditableEnd(input);
      document.execCommand('insertText', false, text);
      await sleep(100);
    } catch (e) { /* execCommand unsupported */ }
    if ((input.textContent || '').length >= text.length * 0.8) return true;

    // Last resort for Quill: build <p> lines and fire input.
    input.textContent = '';
    for (const line of text.split('\n')) {
      const p = document.createElement('p');
      p.textContent = line || '\u200b';
      input.appendChild(p);
    }
    dispatchInputEvents(input, text);
    return (input.textContent || '').length > 0;
  }

  function clearPastedInput(input) {
    if (input.hasAttribute('data-slate-editor')) return;
    try {
      if (input.isContentEditable) {
        input.textContent = '';
      } else {
        setNativeValue(input, '');
      }
      dispatchInputEvents(input, '');
    } catch (e) { /* ignore */ }
  }

  // Saved settings can contain legacy broad selectors. Never trust a match
  // without confirming the element is the site's editable chat composer.
  function chatInput(spec) {
    const allowed = {
      devin: '[data-slate-editor=true], [data-slot=composer] textarea, [data-slot=composer] [contenteditable=true], form .ProseMirror, textarea[placeholder*="message" i]',
      deepseek: 'textarea.ds-scroll-area, textarea#chat-input, textarea[placeholder*="DeepSeek" i]',
      gemini: '.ql-editor, rich-textarea [contenteditable=true]',
      chatgpt: '#prompt-textarea, form .ProseMirror',
      claude: 'fieldset div.ProseMirror[contenteditable=true], div[contenteditable=true].ProseMirror, [data-testid="chat-input"][contenteditable=true]',
    }[SITE];
    const editors = queryAllSafe(document, [allowed, ...toSelectorList(spec.input_box)]).filter(el =>
      visibleEl(el) && el.matches(allowed) && !el.closest('[aria-disabled=true],[inert],[role=search],aside,nav') &&
      !/search|command/i.test([el.placeholder, el.ariaLabel].join(' ')) &&
      (el.isContentEditable || (el instanceof HTMLTextAreaElement && !el.disabled && !el.readOnly)));
    if (SITE === 'devin' && document.querySelector('[data-slate-editor=true]')) {
      const slate = editors.filter(el => el.matches('[data-slate-editor=true]'));
      return slate.length === 1 ? slate[0] : null;
    }
    return editors.length === 1 ? editors[0] : null;
  }

  function sendControl(input, spec) {
    const allowed = {
      devin: 'button[aria-label="Send" i],button[aria-label="Send message" i],[data-slot=send] button',
      deepseek: '.ds-button--primary.ds-button--circle,button.ds-button--primary,[aria-label="Send" i],[aria-label="Send message" i]',
      claude: 'button[aria-label="Send message" i],button[aria-label="Send Message" i],button[aria-label*="Send" i]',
    }[SITE];
    const buttons = queryAllSafe(document, [allowed, ...toSelectorList(spec.send_button)].filter(Boolean))
      .map(normalizeClickable).filter(el => visibleEl(el) && (!allowed || el.matches(allowed)));
    for (let parent = input.parentElement; parent; parent = parent.parentElement) {
      const local = [...new Set(buttons.filter(el => parent.contains(el)))];
      if (local.length) return local.length === 1 ? local[0] : null;
    }
    return null;
  }

  function editorText(input) {
    if (!input.isContentEditable) return input.value;
    if (input.matches('[data-slate-editor=true]')) {
      const copy = input.cloneNode(true);
      copy.querySelectorAll('[data-slate-placeholder],[data-slate-zero-width]').forEach(n => n.remove());
      const blocks = Array.from(copy.children).filter(n => n.matches('[data-slate-node=element]'));
      if (blocks.length) return blocks.map(n => n.textContent).join('\n');
      return copy.textContent;
    }
    return input.innerText;
  }

  let delivering = false;
  async function pasteAndSend(text) {
    if (delivering || !text.trim()) return {ok:false,errorCode:'send_button_disabled'};
    delivering = true;
    try { return await deliverOnce(text); }
    finally { delivering = false; }
  }

  async function deliverOnce(text) {
    const spec = settings.selectors[SITE] || {};
    const url = location.href;
    const busy = () => queryAllSafe(document, spec.stop_generating).some(visibleEl);
    if (busy()) return { ok:false, errorCode:'send_button_disabled' };
    const input = chatInput(spec);
    if (!input) return { ok:false, errorCode:'input_box_not_found' };
    if (editorText(input).trim()) return { ok:false, errorCode:'unsent_draft' };
    const lines = v => String(v).replace(/\r\n?/g, '\n').replace(/\u00a0/g,' ');
    const matches = () => input.isConnected && chatInput(spec) === input &&
      lines(editorText(input)) === lines(text);

    // (c) focus and paste — exact sequence per site
    input.focus();
    let pasted = false;
    if (SITE === 'chatgpt' || SITE === 'claude') {
      pasted = await pasteProseMirror(input, text);
    } else if (SITE === 'gemini') {
      pasted = await pasteQuill(input, text);
    } else if (SITE === 'deepseek') {
      if (input instanceof HTMLTextAreaElement || input instanceof HTMLInputElement) {
        setNativeValue(input, text);
        pasted = true;
      } else {
        pasted = await pasteProseMirror(input, text);
      }
    } else { // devin
      if (input instanceof HTMLTextAreaElement || input instanceof HTMLInputElement) {
        setNativeValue(input, text);
        pasted = true;
      } else if (input.matches('[data-slate-editor=true]')) {
        const dt = new DataTransfer();
        dt.setData('text/plain', text);
        input.dispatchEvent(new ClipboardEvent('paste', {bubbles:true,cancelable:true,clipboardData:dt}));
        await sleep(160);
        // Slate owns its DOM. Never manufacture an apparent success by
        // writing textContent directly into the rendered editor.
        if (!matches()) return {ok:false,errorCode:'paste_changed'};
        pasted = true;
      } else {
        pasted = await pasteProseMirror(input, text);
        if (!pasted) {
          try {
            input.focus();
            document.execCommand('insertText', false, text);
            await sleep(100);
            pasted = (input.textContent || '').length > 0;
          } catch (e) { /* unsupported */ }
        }
      }
    }

    // (d) paste verification
    if (!pasted) {
      clearPastedInput(input);
      return { ok: false, errorCode: 'paste_failed' };
    }
    if (!matches()) {
      clearPastedInput(input);
      return { ok: false, errorCode: 'paste_changed' };
    }

    // (e) poll for an enabled send button
    const deadline = Date.now() + SEND_WAIT_MS;
    let btn = sendControl(input, spec);
    while (Date.now() < deadline) {
      if (btn && isEnabled(btn)) break;
      await sleep(50);
      btn = sendControl(input, spec);
    }

    await sleep(120);
    if (url !== location.href || busy() || !matches() || !connected() || sendControl(input, spec) !== btn)
      return { ok:false, errorCode:'paste_changed' };
    // (f) no enabled button — ChatGPT may submit with Enter
    if (!btn || !isEnabled(btn)) {
      if (SITE === 'chatgpt' || SITE === 'claude') {
        input.dispatchEvent(new KeyboardEvent('keydown', {
          key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true,
        }));
        return { ok: true, method: 'enter' };
      }
      clearPastedInput(input);
      return { ok: false, errorCode: 'send_button_disabled' };
    }

    if (!matches() || !btn.isConnected) {
      clearPastedInput(input);
      return { ok: false, errorCode: 'paste_changed' };
    }
    if (!connected()) {
      clearPastedInput(input);
      return { ok: false, errorCode: 'disconnected' };
    }

    // (g) click
    btn.click();
    await sleep(150);
    return { ok: true, method: 'click' };
  }

  // ---------- streaming-completion detection (bounce only) ----------

  // Wait until the in-flight response finishes. Done when EITHER:
  //  (a) the stop_generating indicator was seen and is now gone, with
  //      the message text settling for one poll, OR
  //  (b) last_assistant_message textContent is unchanged across 2
  //      consecutive 500ms polls, is non-empty, and differs from the
  //      pre-send baseline.
  // Timeout -> {ok:false, error:'streaming_timeout'}.
  async function waitForStreamDone(baselineRaw, startUrl) {
    const spec = settings.selectors[SITE] || {};
    const timeout = settings.streamingTimeoutMs || 60000;
    const deadline = Date.now() + timeout;
    const baseNorm = norm(baselineRaw);
    let lastNorm = null;
    let stable = 0;
    let stopSeen = false;

    await sleep(STREAM_START_GRACE_MS);
    while (Date.now() < deadline) {
      if (abortBounceWait) return { ok: false, error: 'auto-bounce stopped' };
      await sleep(STREAM_POLL_MS);
      if (abortBounceWait) return { ok: false, error: 'auto-bounce stopped' };
      if (location.href !== startUrl) return { ok: false, errorCode: 'target_changed' };
      const stops = spec.stop_generating
        ? queryAllSafe(document, spec.stop_generating).filter(visibleEl)
        : [];
      if (stops.length) {
        stopSeen = true;
        stable = 0;
        lastNorm = null;
        continue;
      }
      const curNorm = norm(lastMessageRaw());
      if (!curNorm || curNorm === baseNorm) {
        // Old message still showing (or nothing yet) — not done.
        stable = 0;
        lastNorm = curNorm || null;
        continue;
      }
      if (curNorm === lastNorm) stable += 1;
      else { stable = 0; lastNorm = curNorm; }
      if (stopSeen ? stable >= 1 : stable >= 2) return { ok: true };
    }
    return { ok: false, error: 'streaming_timeout' };
  }

  // ---------- selector self-test (read-only) ----------

  function selfTest() {
    const spec = settings.selectors[SITE] || {};
    const rows = [];

    const collect = (sel) => {
      // Returns {els, anyInvalid}. Accepts string or array of selectors;
      // unions matches across all of them in document order.
      const seen = new Set();
      const els = [];
      let anyInvalid = false;
      let anyValid = false;
      for (const s of toSelectorList(sel)) {
        for (const part of splitSelectorAlternatives(s)) {
          const p = part.trim();
          if (!p) continue;
          try {
            anyValid = true;
            for (const el of document.querySelectorAll(p)) {
              if (!seen.has(el)) { seen.add(el); els.push(el); }
            }
          } catch (e2) { anyInvalid = true; }
        }
      }
      els.sort((a, b) =>
        a === b ? 0 :
        (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1)
      );
      return { els, anyInvalid: anyInvalid && !anyValid };
    };

    const testSel = (name, sel, useLast) => {
      if (!sel) {
        rows.push({ name, matches: 0, preview: null, error: 'no matches' });
        return;
      }
      const { els, anyInvalid } = collect(sel);
      const matches = els.length;
      const pick = useLast ? els[els.length - 1] : els[0];
      const preview = pick
        ? (pick.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 80)
        : null;
      let error = null;
      if (matches === 0) error = anyInvalid ? 'invalid selector' : 'no matches';
      rows.push({ name, matches, preview, error });
    };

    testSel('input_box', spec.input_box, false);
    testSel('send_button', spec.send_button, false);
    testSel('last_assistant_message', spec.last_assistant_message, true);
    testSel('stop_generating', spec.stop_generating, false);
    (spec.noise_selectors || []).forEach((ns, i) =>
      testSel(`noise_selectors[${i}]`, ns, false)
    );
    return { site: SITE, rows };
  }

  // ---------- target discovery ----------

  async function refreshTargets() {
    if (!connected()) return showDisconnected();
    try {
      const res = await chrome.runtime.sendMessage({
        type: 'aicont-targets',
        site: SITE,
      });
      targets = (res && res.targets) || [];
    } catch (e) {
      targets = [];
    }
    if (!connected()) return showDisconnected();
    renderTargetPicker();
  }

  function renderTargetPicker() {
    if (!selectEl) return;
    const prev = selectEl.value;
    selectEl.innerHTML = '';
    if (!targets.length) selectEl.add(new Option('No other chat', ''));
    for (const t of targets) {
      const opt = document.createElement('option');
      opt.value = t.site;
      opt.textContent = LABEL[t.site] + (t.count > 1 ? ` (${t.count} tabs)` : '');
      selectEl.appendChild(opt);
    }
    const wanted =
      (prev && targets.some((t) => t.site === prev) && prev) ||
      (settings.lastTarget && targets.some((t) => t.site === settings.lastTarget)
        ? settings.lastTarget
        : targets.length ? targets[0].site : '');
    if (wanted) selectEl.value = wanted;
    if (!targets.length) setStatus('Open another chat from the extension.');
    else if (!prev && !bounceActive) setStatus('Selection  \u00b7  Copy  \u00b7  Reply');
    updateControls();
  }

  function currentTarget() {
    return selectEl ? selectEl.value : '';
  }

  function updateControls() {
    if (!btnEl) return;
    if (!connected()) return showDisconnected();
    const t = currentTarget();
    btnEl.disabled = selectEl.disabled = !t || bounceActive || sending;
    btnEl.textContent = sending ? 'Sending…' : 'Send →';
    bounceBtnEl.disabled = !bounceActive && (!t || sending);
    bounceBtnEl.textContent = bounceActive ? 'Stop ■' : 'Auto ▶';
    overlayEl.classList.toggle('aicont-running', bounceActive);
    if (bounceActive) overlayEl.classList.remove('aicont-mini');
  }

  function setBounceActive(on) {
    bounceActive = !!on;
    if (!bounceActive) abortBounceWait = true;
    else abortBounceWait = false;
    updateControls();
  }

  // ---------- overlay ----------

  function setStatus(line, kind) {
    if (!statusEl || !overlayEl || !overlayEl.isConnected) return;
    statusEl.textContent = kind === 'error' ? friendlyError(line) : line;
    overlayEl.classList.remove('aicont-error', 'aicont-ok');
    if (kind === 'error') overlayEl.classList.add('aicont-error');
    if (kind === 'ok') overlayEl.classList.add('aicont-ok');
  }

  function pageIsDark() {
    const el = document.body || document.documentElement;
    const bg = getComputedStyle(el).backgroundColor;
    const m = bg.match(/rgba?\((\d+),\s*(\d+),\s*(\d+)(?:,\s*([\d.]+))?/);
    if (!m) return matchMedia('(prefers-color-scheme: dark)').matches;
    if (m[4] !== undefined && parseFloat(m[4]) === 0) {
      return matchMedia('(prefers-color-scheme: dark)').matches;
    }
    const lum = (0.2126 * +m[1] + 0.7152 * +m[2] + 0.0722 * +m[3]) / 255;
    return lum < 0.5;
  }

  function updateMeta(text) {
    if (!metaEl) return;
    const chars = (text || '').length;
    const trimmed = (text || '').trim();
    const words = trimmed ? trimmed.split(/\s+/).length : 0;
    metaEl.textContent = `${chars.toLocaleString()} chars · ${words.toLocaleString()} words`;
  }

  async function copyLastReply() {
    const text = await extractMessage();
    if (!text) return setStatus('empty_message', 'error');
    try {
      await navigator.clipboard.writeText(text);
    } catch (e) {
      const ta = document.createElement('textarea');
      ta.value = text;
      document.body.appendChild(ta);
      ta.select();
      document.execCommand('copy');
      ta.remove();
    }
    setStatus(`Copied ${text.length} chars`, 'ok');
  }

  async function renderHistory() {
    if (!historyListEl) return;
    try {
      const stored = await chrome.storage.local.get('aicont_history');
      const items = Array.isArray(stored.aicont_history)
        ? stored.aicont_history.slice(0, 5) : [];
      historyListEl.replaceChildren();
      if (!items.length) {
        const li = document.createElement('li');
        li.className = 'aicont-history-empty';
        li.textContent = 'No relays yet';
        historyListEl.appendChild(li);
        return;
      }
      for (const h of items) {
        const li = document.createElement('li');
        const t = new Date(h.ts).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
        li.textContent = `${LABEL[h.from] || h.from} → ${LABEL[h.to] || h.to} · ${h.chars} chars · ${t}${h.ok ? '' : ' · failed'}`;
        historyListEl.appendChild(li);
      }
    } catch (e) { /* storage unavailable */ }
  }

  function renderSelfTestRows(rows) {
    if (!selftestEl) return;
    selftestEl.replaceChildren();
    for (const item of rows || []) {
      const row = document.createElement('div');
      row.className = 'aicont-test-row';
      const bad = item.error && item.error !== 'no matches';
      row.dataset.status = bad ? 'error' : item.matches ? 'ok' : 'warn';
      const name = document.createElement('span');
      name.className = 'aicont-test-name';
      name.textContent = item.name;
      const meta = document.createElement('span');
      meta.className = 'aicont-test-meta';
      meta.textContent = item.error
        ? (item.error === 'no matches' ? '0 matches' : item.error)
        : `${item.matches} match${item.matches === 1 ? '' : 'es'}`;
      const prev = document.createElement('span');
      prev.className = 'aicont-test-preview';
      prev.textContent = item.preview || '';
      row.append(name, meta, prev);
      selftestEl.appendChild(row);
    }
  }

  async function selfTestAll() {
    await loadSettings();
    const out = selfTest();
    // AX-tree row: only when the site opted in via use_ax_tree.
    const spec = settings.selectors[SITE] || {};
    if (spec.use_ax_tree) {
      try {
        const res = await chrome.runtime.sendMessage({
          type: 'aicont-ax-extract',
          spec: {
            ax_message_roles: spec.ax_message_roles,
            ax_ignore_roles: spec.ax_ignore_roles,
            ax_ignore_names: spec.ax_ignore_names,
            ax_container_hint: spec.ax_container_hint,
            ax_min_chars: spec.ax_min_chars,
          },
        });
        out.rows.push({
          name: 'ax_tree',
          matches: res && res.ok ? (res.candidates || 0) : 0,
          preview: res && res.ok && res.picked
            ? res.picked.preview : (res && res.preview) || null,
          error: res && res.ok ? null
            : (res && res.error) || 'ax_unavailable',
        });
      } catch (e) {
        out.rows.push({ name: 'ax_tree', matches: 0, preview: null,
                        error: 'ax_unavailable' });
      }
    }
    return out;
  }

  function buildOverlay() {
    overlayEl = document.createElement('div');
    // A previous extension reload can leave an inert bar in the page DOM.
    for (const stale of document.querySelectorAll('#aicont-relay')) {
      if (stale.querySelector('#aicont-send.aicont-btn')) stale.remove();
    }
    overlayEl.id = 'aicont-relay';

    const top = document.createElement('div');
    top.className = 'aicont-top';

    const grip = document.createElement('div');
    grip.id = 'aicont-grip';
    grip.className = 'aicont-grip';
    grip.textContent = '\u283f';
    grip.title = 'Drag to move';
    const verEl = document.createElement('span');
    verEl.id = 'aicont-version';
    verEl.className = 'aicont-version';
    verEl.textContent = 'v' + EXT_VERSION;
    const source = document.createElement('span');
    source.className = 'aicont-source';
    source.textContent = LABEL[SITE];
    source.title = 'Current chat';

    const minimize = document.createElement('button');
    minimize.textContent = '−';
    minimize.className = 'aicont-hide';
    minimize.title = 'Minimize';
    minimize.onclick = () => {
      const mini = overlayEl.classList.toggle('aicont-mini');
      if(mini) top.insertBefore(minimize,hide); else mid.prepend(minimize);
      minimize.textContent = mini ? '+' : '−';
      minimize.title = mini ? 'Expand' : 'Minimize';
    };

    const hide = document.createElement('button');
    hide.className = 'aicont-hide';
    hide.textContent = '×';
    hide.title = 'Hide on this tab until reload';

    const mid = document.createElement('div');
    mid.className = 'aicont-mid';

    selectEl = document.createElement('select');
    selectEl.id = 'aicont-target';
    selectEl.className = 'aicont-target';
    selectEl.title = 'Destination';
    selectEl.setAttribute('aria-label', 'Destination');
    selectEl.addEventListener('change', updateControls);

    btnEl = document.createElement('button');
    btnEl.id = 'aicont-send';
    btnEl.className = 'aicont-btn';
    btnEl.textContent = 'Send →';

    bounceBtnEl = document.createElement('button');
    bounceBtnEl.id = 'aicont-auto';
    bounceBtnEl.className = 'aicont-bounce-btn';
    bounceBtnEl.textContent = 'Auto ▶';
    bounceBtnEl.title = 'Exchange replies automatically';

    const copyBtn = document.createElement('button');
    copyBtn.id = 'aicont-copy';
    copyBtn.className = 'aicont-copy-btn';
    copyBtn.textContent = 'Copy';
    copyBtn.title = 'Copy latest reply';
    copyBtn.addEventListener('click', () => { void copyLastReply(); });

    const checkBtn = document.createElement('button');
    checkBtn.id = 'aicont-check';
    checkBtn.className = 'aicont-check-btn';
    checkBtn.textContent = 'Check this tab';
    checkBtn.title = 'Run selector self-test on this tab';
    checkBtn.addEventListener('click', async () => {
      checkBtn.disabled = true;
      try {
        const out = await selfTestAll();
        renderSelfTestRows(out.rows);
      } catch (e) {
        renderSelfTestRows([{ name: 'selftest', matches: 0,
          error: String(e && e.message ? e.message : e) }]);
      } finally {
        checkBtn.disabled = false;
      }
    });

    const more = document.createElement('button');
    more.className = 'aicont-more';
    more.textContent = '\u2022\u2022\u2022';
    more.title = 'History and tools';
    more.setAttribute('aria-expanded','false');
    const details = document.createElement('div');
    details.className = 'aicont-details';
    details.hidden = true;
    more.onclick = () => {
      details.hidden = !details.hidden;
      more.setAttribute('aria-expanded',String(!details.hidden));
      if (!details.hidden) {
        const bounds = overlayEl.getBoundingClientRect();
        if (bounds.bottom > innerHeight && overlayEl.style.top)
          overlayEl.style.top = Math.max(0,innerHeight - bounds.height - 8) + 'px';
      }
    };

    metaEl = document.createElement('span');
    metaEl.id = 'aicont-meta';
    metaEl.className = 'aicont-meta';

    statusEl = document.createElement('div');
    statusEl.id = 'aicont-status';
    statusEl.className = 'aicont-status';
    statusEl.setAttribute('role', 'status');

    selftestEl = document.createElement('div');
    selftestEl.id = 'aicont-selftest';
    selftestEl.className = 'aicont-selftest';

    const historySection = document.createElement('section');
    historySection.id = 'aicont-history';
    historySection.className = 'aicont-history';
    const histTitle = document.createElement('h4');
    histTitle.textContent = 'Recent relays';
    historyListEl = document.createElement('ul');
    historyListEl.className = 'aicont-history-list';
    historySection.append(histTitle, historyListEl);

    top.append(grip,source,btnEl,selectEl,hide);
    mid.append(minimize,bounceBtnEl,statusEl,copyBtn,more);
    details.append(checkBtn,verEl,metaEl,selftestEl,historySection);
    overlayEl.append(top,mid,details);
    document.documentElement.appendChild(overlayEl);
    overlayEl.dataset.theme = pageIsDark() ? 'dark' : 'light';
    void renderHistory();

    // A panel can grow when the status changes or the browser zooms.
    const panelBounds = overlayEl;
    const contain = () => {
      if (overlayEl !== panelBounds || !panelBounds.isConnected || !panelBounds.style.left) return;
      panelBounds.style.left = Math.max(0, Math.min(parseFloat(panelBounds.style.left), innerWidth-panelBounds.offsetWidth))+'px';
      panelBounds.style.top = Math.max(0, Math.min(parseFloat(panelBounds.style.top), innerHeight-panelBounds.offsetHeight))+'px';
    };
    const boundsObserver = new ResizeObserver(contain);
    boundsObserver.observe(panelBounds);
    boundsObserver.observe(document.documentElement);
    panelBounds.cleanupBounds = () => boundsObserver.disconnect();
    // Restore saved position.
    const pos = settings.pos[SITE];
    if (pos) {
      overlayEl.style.right = 'auto';
      overlayEl.style.bottom = 'auto';
      overlayEl.style.left = Math.max(0, Math.min(pos.left, innerWidth - overlayEl.offsetWidth)) + 'px';
      overlayEl.style.top = Math.max(0, Math.min(pos.top, innerHeight - overlayEl.offsetHeight)) + 'px';
    }

    // Drag via the grip only (the rest stays pointer-events:none).
    grip.addEventListener('pointerdown', (e) => {
      e.preventDefault();
      const startX = e.clientX;
      const startY = e.clientY;
      const panel = overlayEl;
      const rect = panel.getBoundingClientRect();
      const offX = startX - rect.left;
      const offY = startY - rect.top;
      const move = (ev) => {
        if (panel !== overlayEl) return;
        overlayEl.style.right = 'auto';
        overlayEl.style.bottom = 'auto';
        overlayEl.style.left = Math.max(0, Math.min(innerWidth - rect.width, ev.clientX - offX)) + 'px';
        overlayEl.style.top = Math.max(0, Math.min(innerHeight - rect.height, ev.clientY - offY)) + 'px';
      };
      const up = (event) => {
        document.removeEventListener('pointermove', move);
        document.removeEventListener('pointerup', up);
        document.removeEventListener('pointercancel', up);
        if (panel !== overlayEl || event.type === 'pointercancel') return;
        const r = panel.getBoundingClientRect();
        void savePreference('aicont_pos', {left:r.left, top:r.top}, true);
      };
      document.addEventListener('pointermove', move);
      document.addEventListener('pointerup', up);
      document.addEventListener('pointercancel', up);
    });

    hide.addEventListener('click', () => {
      dismissed = true;
      ensureOverlay();
    });

    btnEl.addEventListener('mousedown', e => e.preventDefault());
    btnEl.addEventListener('click', onSendClick);
    bounceBtnEl.addEventListener('click', onBounceClick);
  }

  function ensureOverlay() {
    if (dismissed || !settings.enabled || !settings.overlay[SITE]) {
      if (overlayEl) {
        overlayEl.cleanupBounds?.();
        overlayEl.remove();
        overlayEl = null;
        btnEl = null;
        bounceBtnEl = null;
        selectEl = null;
        statusEl = null;
        metaEl = null;
        selftestEl = null;
        historyListEl = null;
      }
      return;
    }
    if (overlayEl && !overlayEl.isConnected) {overlayEl.cleanupBounds?.(); overlayEl = null;}
    if (!overlayEl && document.documentElement) {
      buildOverlay();
      refreshTargets();
    }
  }

  // ---------- single-press flow ----------

  const ERROR_TEXT = {
    delivery_unconfirmed: 'Check the destination chat before sending again.',
    target_changed: 'The destination changed. Nothing sent.',
    receiving_end_missing: 'Target tab has no content script. Click Check this tab or reload the target tab.',
    content_script_injection_failed: 'Could not inject into target tab. Reload the target tab and retry.',
    content_script_outdated: 'Target tab is running an older content script. Reload it once.',
    target_tab_discarded: 'Target tab is asleep/discarded. Reload it and retry.',
    target_tab_not_open: 'Open the target chat in a tab first.',
    target_url_not_supported: 'This tab is not a supported chat site.',
    same_tab: 'Source and target are the same tab.',
    input_box_not_found: 'Input box not found on target. Click Check this tab.',
    send_button_disabled: 'Target send button is disabled. Clear any draft or wait for the reply to finish.',
    send_button_not_found: 'Send button not found on target. Click Check this tab.',
    unsent_draft: 'Target chat has an unsent draft. Clear it first.',
    empty_message: 'Wait for a finished reply or select text.',
    paste_failed: 'Paste did not land in target input. Click Check this tab.',
    streaming_timeout: 'Target reply did not finish in time.',
    extractor_empty: 'Could not confidently extract the last assistant reply.',
    // Internal codes kept for the in-page flows.
    paste_changed: 'The pasted text changed. Nothing sent.',
    disconnected: 'Extension updated. Refresh this tab to reconnect.',
  };

  function friendlyError(err) {
    if (err && typeof err === 'object' && err.errorCode) {
      const label = ERROR_TEXT[err.errorCode] || 'Unknown error';
      return `${err.errorCode}: ${label}${err.detail ? ' (' + err.detail + ')' : ''}`;
    }
    const raw = err && err.message ? err.message : String(err);
    if (/unsent_draft/.test(raw)) return ERROR_TEXT.unsent_draft;
    if (/paste_changed/.test(raw)) return ERROR_TEXT.paste_changed;
    if (/target_changed/.test(raw)) return ERROR_TEXT.target_changed;
    if (/empty.message/.test(raw)) return 'Wait for a reply before sending.';
    if (/not open|invalid_target/.test(raw)) return ERROR_TEXT.target_tab_not_open;
    if (/already running/.test(raw)) return 'Stop the automatic exchange first.';
    if (/disabled/.test(raw)) return ERROR_TEXT.send_button_disabled;
    if (/not reachable|not found/.test(raw)) return 'Reload the other chat and check that you are signed in.';
    if (/stopped$/.test(raw)) return 'Automatic replies stopped.';
    if (/Receiving end does not exist|Could not establish connection/i.test(raw)) {
      return `receiving_end_missing: ${ERROR_TEXT.receiving_end_missing}`;
    }
    return `Unexpected error: ${raw}`;
  }

  async function sendReply(target, text, targetTabId) {
    if (sending || bounceActive || !text || target === SITE || !SITES.includes(target)) {
      return {ok:false, message:'Wait for the current exchange to finish.'};
    }
    sending = true;
    updateControls();
    setStatus('Sending to ' + LABEL[target] + '…');
    try {
      copied = null;
      const res = await chrome.runtime.sendMessage({type:'aicont-relay', site:SITE, target, text, targetTabId});
      if (!res?.ok) {
        const e = new Error(res?.errorCode || res?.error || 'relay_failed');
        e.errorCode = res?.errorCode || null;
        e.detail = res?.detail || null;
        throw e;
      }
      preview = null;
      void savePreference('last_target_site', target);
      setStatus('Sent to ' + LABEL[target], 'ok');
      return {ok:true};
    } catch (error) {
      setStatus(error, 'error');
      return {ok:false, message:friendlyError(error)};
    } finally {
      sending = false;
      updateControls();
    }
  }

  let reading = false;
  async function onSendClick() {
    if (reading || sending) return;
    if (!btnEl || btnEl.disabled || bounceActive) return;
    const target = currentTarget();
    if (!target) {
      setStatus('no target tab open', 'error');
      return;
    }
    reading = true;
    try {
      const text = await extractMessage(true);
      if (!text) return setStatus('empty_message', 'error');
      if (target !== currentTarget()) return setStatus('Target changed. Nothing sent.', 'error');
      await sendReply(target, text);
    } finally { reading = false; }
  }

  // ---------- auto-bounce ----------

  async function onBounceClick() {
    if (bounceActive) {
      return notifyBackground({ type:'aicont-bounce-stop' });
    }
    const target = currentTarget();
    if (!target) {
      setStatus('no target tab open', 'error');
      return;
    }
    const text = await extractMessage();
    if (!text) {
      setStatus('error: empty message', 'error');
      return;
    }
    let data;
    try {
      if (!connected()) return showDisconnected();
      data = await chrome.storage.local.get('auto_bounce_rounds');
      if (!connected()) return showDisconnected();
    } catch {
      if (!connected()) return showDisconnected();
      return setStatus('Settings unavailable. Try again.');
    }
    const rounds = Math.min(10, Math.max(1, Number(data.auto_bounce_rounds) || 3));
    if (!confirm(`Exchange up to ${rounds * 2} messages between ${LABEL[SITE]} and ${LABEL[target]}? Both chats will receive replies and may use your allowance. Press Esc to stop.`)) return;
    setStatus('Starting automatic replies…');
    try {
      const res = await chrome.runtime.sendMessage({
        type: 'aicont-bounce',
        site: SITE,
        target: target,
        text: text,
      });
      if (res && res.ok) {
        void savePreference('last_target_site', target);
      } else {
        setStatus('error: ' + ((res && res.error) || 'unknown'), 'error');
      }
    } catch (e) {
      setStatus('error: ' + (e && e.message ? e.message : String(e)), 'error');
    }
  }

  // Escape aborts an in-flight bounce from this tab.
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape' && bounceActive) {
      abortBounceWait = true;
      void notifyBackground({ type:'aicont-bounce-stop' });
    }
  });

  // ---------- bounce leg (target side) ----------

  async function handleBounceLeg(msg, sendResponse) {
    const baseline = lastMessageRaw(); // pre-send message text
    const startUrl = location.href;
    const res = await pasteAndSend(msg.text || '');
    if (!res.ok) { sendResponse(res); return; }
    const meta = msg.meta || {};
    void notifyBackground({
        type: 'aicont-bounce-progress',
        line: `Round ${meta.round}/${meta.rounds} — waiting for ${LABEL[SITE]} response…`,
    });
    const w = await waitForStreamDone(baseline, startUrl);
    if (!w.ok) { sendResponse(w); return; }
    const out = await extractMessage();
    if (!out || norm(out) === norm(baseline) || startUrl !== location.href) {
      sendResponse({ok:false,error:'Reply changed or could not be verified.'}); return;
    }
    sendResponse({ ok: true, text: out });
  }

  // ---------- messages from background ----------

  chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
    if (!msg || typeof msg !== 'object') return;
    if ((msg.type === 'aicont-paste' || msg.type === 'aicont-bounce-leg') &&
        (msg.expectedSite !== SITE || msg.expectedUrl !== location.href)) {
      sendResponse({ok:false, errorCode:'target_changed'});
      return false;
    }
    if (msg.type === 'aicont-ping') {
      sendResponse({ ok: true, site: SITE, version: EXT_VERSION });
      return false;
    }
    if (msg.type === 'aicont-preview') {
      extractMessage(true)
        .then((text) => {
          preview = {text, url:location.href, revision:crypto.randomUUID()};
          sendResponse({preview:text, revision:preview.revision});
        })
        .catch(() => sendResponse({preview:'', revision:null}));
      return true;
    }
    if (msg.type === 'aicont-share') {
      (async () => {
        const current = await extractMessage(true);
        if (!preview || preview.url !== location.href || preview.revision !== msg.revision || preview.text !== current) {
          sendResponse({ok:false, message:'The reply changed. Refresh the preview first.'});
          return;
        }
        sendResponse(await sendReply(msg.target, preview.text, msg.targetTabId));
      })();
      return true;
    }
    if (msg.type === 'aicont-paste') {
      pasteAndSend(msg.text || '')
        .then(sendResponse)
        .catch((e) => sendResponse({ ok: false, error: String(e) }));
      return true; // async response
    }
    if (msg.type === 'aicont-bounce-leg') {
      handleBounceLeg(msg, sendResponse)
        .catch((e) => sendResponse({ ok: false, error: String(e) }));
      return true;
    }
    if (msg.type === 'aicont-selftest') {
      selfTestAll()
        .then(sendResponse)
        .catch((e) => sendResponse({ site: SITE, rows: [], error: String(e) }));
      return true;
    }
    if (msg.type === 'aicont-bounce-state') {
      setBounceActive(msg.active);
      sendResponse({ ok: true });
      return false;
    }
    if (msg.type === 'aicont-bounce-progress-relay') {
      // unused placeholder (progress goes via runtime message)
      sendResponse({ ok: true });
      return false;
    }
    if (msg.type === 'aicont-targets-changed') {
      if (overlayEl && !bounceActive && !sending) void refreshTargets();
      sendResponse({ ok: true });
      return false;
    }
    if (msg.type === 'aicont-status') {
      setStatus(msg.line || '', msg.kind);
      sendResponse({ ok: true });
      return false;
    }
    return false;
  });

  // ---------- boot ----------

  let domWaitHooked = false;
  async function syncOverlay() {
    try {
      if (!connected()) return showDisconnected();
      await loadSettings();
      if (!connected()) return showDisconnected();
    } catch {
      if (!connected()) return showDisconnected();
      return setStatus('Could not load settings. Refresh this tab.');
    }
    if (document.readyState === 'loading') {
      if (!domWaitHooked) {
        domWaitHooked = true;
        document.addEventListener('DOMContentLoaded', ensureOverlay, { once: true });
      }
    } else {
      ensureOverlay();
    }
  }

  void syncOverlay();
  chrome.storage.onChanged.addListener((changes, area) => {
    if (area && area !== 'local') return;
    if (changes.aicont_history) void renderHistory();
    if (changes.aicont_enabled || changes.aicont_overlay) dismissed = false;
    if (!changes || changes.aicont_enabled || changes.aicont_selectors || changes.aicont_overlay || changes.streaming_timeout_ms) {
      void syncOverlay();
    }
  });
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden && connected() && overlayEl && !bounceActive && !sending) {
      overlayEl.dataset.theme = pageIsDark() ? 'dark' : 'light';
      refreshTargets();
    }
  });
  window.addEventListener('pageshow', () => { if (connected()) ensureOverlay(); });
  window.addEventListener('focus', () => {
    if (overlayEl) overlayEl.dataset.theme = pageIsDark() ? 'dark' : 'light';
    if (overlayEl && !bounceActive && !sending) refreshTargets();
  });
})();
