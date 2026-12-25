/* global AICONT_SITE */
(function () {
  'use strict';

  const SITE = window.AICONT_SITE; // 'devin' | 'deepseek' | 'gemini'
  const SITES = ['devin', 'deepseek', 'gemini'];
  const LABEL = { devin: 'Devin', deepseek: 'DeepSeek', gemini: 'Gemini' };
  const SEND_WAIT_MS = 2000;
  const PASTE_SETTLE_MS = 100;
  const EXEC_FALLBACK_MS = 500;
  const STREAM_POLL_MS = 500;
  const STREAM_START_GRACE_MS = 400;

  let settings = { selectors: {}, overlay: {} };
  let overlayEl = null;
  let statusEl = null;
  let btnEl = null;
  let bounceBtnEl = null;
  let selectEl = null;
  let targets = []; // [{site, count}] — other sites with open tabs
  let bounceActive = false;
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

  async function loadSettings() {
    const stored = await chrome.storage.local.get([
      'aicont_selectors',
      'aicont_overlay',
      'aicont_pos',
      'last_target_site',
      'streaming_timeout_ms',
    ]);
    const defaults = await fetchDefaults();
    const saved = stored.aicont_selectors || {};
    const selectors = {};
    for (const site of SITES) {
      selectors[site] = Object.assign(
        {},
        defaults[site] || {},
        saved[site] || {}
      );
    }
    settings = {
      selectors,
      overlay: Object.assign(
        { devin: true, deepseek: true, gemini: true },
        stored.aicont_overlay || {}
      ),
      pos: stored.aicont_pos || {},
      lastTarget: stored.last_target_site || null,
      streamingTimeoutMs: stored.streaming_timeout_ms || 60000,
    };
  }

  // ---------- DOM helpers ----------

  function queryAllSafe(root, sel) {
    if (!sel) return [];
    try {
      return Array.from(root.querySelectorAll(sel)).filter(el => !overlayEl?.contains(el));
    } catch (e) {
      // One bad selector in a comma list kills the whole query;
      // retry each part separately.
      const out = [];
      for (const part of sel.split(',')) {
        try {
          out.push(...root.querySelectorAll(part.trim()));
        } catch (e2) { /* skip bad part */ }
      }
      return out.filter(el => !overlayEl?.contains(el));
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
    const spec = settings.selectors[SITE] || {};
    const els = queryAllSafe(document, spec.last_assistant_message);
    return els.length ? els[els.length - 1].textContent || '' : '';
  }

  // Uniform cleanup for every extraction path: strip zero-width chars,
  // normalize newlines, collapse runs, cap at 50k chars.
  const EXTRACT_CAP = 50000;
  function cleanExtracted(text) {
    return String(text || '')
      .replace(/[\u200B-\u200D\uFEFF]/g, '')
      .replace(/\r\n?/g, '\n')
      .replace(/\n{3,}/g, '\n\n')
      .trim()
      .slice(0, EXTRACT_CAP);
  }

  let axWarned = false;
  function warnAxFallback(res) {
    if (axWarned || !statusEl) return;
    axWarned = true;
    const why = res && res.error === 'ax_ambiguous'
      ? 'AX extraction uncertain'
      : 'AX extraction unavailable';
    setStatus(why + ' — used selector', 'error');
  }

  // Extraction order (documented in README):
  //   1. per-site extractor registry (extractors.js, DOMParser snapshot)
  //   2. AX tree via chrome.debugger (opt-in: spec.use_ax_tree)
  //   3. CSS selector (original path, last resort)
  async function extractMessage() {
    const spec = settings.selectors[SITE] || {};

    // 1. Registry extractor — cheapest, curated per host.
    try {
      if (window.AICONT_EXTRACT && window.AICONT_EXTRACT.run) {
        const r = window.AICONT_EXTRACT.run(location.hostname, spec);
        if (r && r.text) return cleanExtracted(r.text);
      }
    } catch (e) { /* fall through to AX/selector */ }

    // 2. AX tree — opt-in; a debugger attach shows Chrome's banner.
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
        if (res && res.ok && res.text) return cleanExtracted(res.text);
        warnAxFallback(res || { error: 'ax_unavailable' });
      } catch (e) {
        warnAxFallback({ error: 'ax_unavailable' });
      }
    }

    // 3. CSS selector — the original path.
    const els = queryAllSafe(document, spec.last_assistant_message);
    if (!els.length) return '';
    const el = els[els.length - 1]; // most recent assistant message

    const clone = el.cloneNode(true);
    for (const ns of spec.noise_selectors || []) {
      for (const n of queryAllSafe(clone, ns)) n.remove();
    }

    const text = clone.textContent || '';
    return text.trim() ? cleanExtracted(text) : '';
  }

  // ---------- paste + send (target side) ----------

  function dispatchInputEvents(input, text) {
    input.dispatchEvent(new InputEvent('input', {
      bubbles: true,
      inputType: 'insertText',
      data: text,
    }));
    input.dispatchEvent(new Event('change', { bubbles: true }));
  }

  async function pasteAndSend(text) {
    const spec = settings.selectors[SITE] || {};

    const input = queryFirstSafe(spec.input_box);
    if (!input) {
      return { ok: false, error: `input_box not found (${spec.input_box})` };
    }
    const draft = input.isContentEditable ? input.textContent : input.value;
    if (norm(draft)) return {ok: false, error: 'unsent_draft'};
    const lines = value => String(value).replace(/\r\n?/g, '\n');
    const matches = () => input.isConnected &&
      lines(input.isContentEditable ? input.textContent : input.value) === lines(text);
    const sendBtn = queryFirstSafe(spec.send_button);
    if (!sendBtn) {
      return { ok: false, error: `send_button not found (${spec.send_button})` };
    }

    // Step (a): direct value/textContent set + events.
    input.focus();
    if (input.isContentEditable) {
      input.textContent = text;
    } else {
      input.value = text;
    }
    dispatchInputEvents(input, text);
    await sleep(PASTE_SETTLE_MS);

    // Step (b): for contenteditable (e.g. Gemini's Quill editor), if the
    // send button is still disabled after ~500ms, retry via
    // execCommand('insertText') which fires the editor's own input
    // pipeline. Clipboard API is intentionally not used (needs a user
    // gesture the extension does not have).
    const started = Date.now();
    const deadline = started + SEND_WAIT_MS;
    let btn = queryFirstSafe(spec.send_button) || sendBtn;
    let execTried = false;
    while (Date.now() < deadline) {
      if (isEnabled(btn)) break;
      if (
        !execTried &&
        input.isContentEditable &&
        Date.now() - started >= EXEC_FALLBACK_MS
      ) {
        execTried = true;
        if (!matches()) return {ok:false, error:'paste_changed'};
        try {
          input.focus();
          input.textContent = '';
          document.execCommand('insertText', false, text);
          dispatchInputEvents(input, text);
        } catch (e) { /* execCommand unsupported — keep polling */ }
        btn = queryFirstSafe(spec.send_button) || btn;
        continue;
      }
      await sleep(50);
      btn = queryFirstSafe(spec.send_button) || btn;
    }
    if (!isEnabled(btn)) {
      return { ok: false, error: 'send_button_disabled' };
    }
    if (!matches() || !btn.isConnected) return {ok:false, error:'paste_changed'};
    if (!connected()) return {ok:false, error:'disconnected'};
    btn.click();
    return { ok: true };
  }

  // ---------- streaming-completion detection (bounce only) ----------

  // Wait until the in-flight response finishes. Done when EITHER:
  //  (a) the stop_generating indicator was seen and is now gone, with
  //      the message text settling for one poll, OR
  //  (b) last_assistant_message textContent is unchanged across 2
  //      consecutive 500ms polls, is non-empty, and differs from the
  //      pre-send baseline.
  // Timeout -> {ok:false, error:'streaming_timeout'}.
  async function waitForStreamDone(baselineRaw) {
    const spec = settings.selectors[SITE] || {};
    const timeout = settings.streamingTimeoutMs || 60000;
    const deadline = Date.now() + timeout;
    const baseNorm = norm(baselineRaw);
    let lastNorm = null;
    let stable = 0;
    let stopSeen = false;

    await sleep(STREAM_START_GRACE_MS);
    while (Date.now() < deadline) {
      await sleep(STREAM_POLL_MS);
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
      // Returns {els, anyInvalid}. Whole-selector query first (document
      // order); on throw, per-part union sorted by document position.
      try {
        return { els: Array.from(document.querySelectorAll(sel)), anyInvalid: false };
      } catch (e) {
        const seen = new Set();
        const els = [];
        let anyInvalid = false;
        for (const part of sel.split(',')) {
          const p = part.trim();
          if (!p) continue;
          try {
            for (const el of document.querySelectorAll(p)) {
              if (!seen.has(el)) { seen.add(el); els.push(el); }
            }
          } catch (e2) { anyInvalid = true; }
        }
        els.sort((a, b) =>
          a === b ? 0 :
          (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1)
        );
        return { els, anyInvalid };
      }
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
    else if (!prev && !bounceActive) setStatus('Shares only the latest reply.');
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
    bounceBtnEl.textContent = bounceActive ? 'Stop' : 'Auto';
    overlayEl.classList.toggle('aicont-running', bounceActive);
    if (bounceActive) overlayEl.classList.remove('aicont-mini');
  }

  function setBounceActive(on) {
    bounceActive = !!on;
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

  function buildOverlay() {
    overlayEl = document.createElement('div');
    overlayEl.id = 'aicont-relay';

    const top = document.createElement('div');
    top.className = 'aicont-top';

    const grip = document.createElement('div');
    grip.className = 'aicont-grip';
    grip.textContent = '⠿  AI Continuity';
    grip.title = 'Drag to move';
    const minimize = document.createElement('button');
    minimize.textContent = '−';
    minimize.className = 'aicont-hide';
    minimize.title = 'Minimize';
    minimize.onclick = () => {
      const mini = overlayEl.classList.toggle('aicont-mini');
      minimize.textContent = mini ? '+' : '−';
      minimize.title = mini ? 'Expand' : 'Minimize';
    };

    const hide = document.createElement('button');
    hide.className = 'aicont-hide';
    hide.textContent = '×';
    hide.title = 'Hide shortcut. Restore it in Settings.';

    const mid = document.createElement('div');
    mid.className = 'aicont-mid';

    selectEl = document.createElement('select');
    selectEl.className = 'aicont-target';
    selectEl.title = 'Destination';
    selectEl.setAttribute('aria-label', 'Destination');
    selectEl.addEventListener('change', updateControls);

    btnEl = document.createElement('button');
    btnEl.className = 'aicont-btn';
    btnEl.textContent = 'Send ➜';

    bounceBtnEl = document.createElement('button');
    bounceBtnEl.className = 'aicont-bounce-btn';
    bounceBtnEl.textContent = 'Auto-bounce ▶';
    bounceBtnEl.title = 'Exchange replies automatically';

    mid.appendChild(selectEl);
    mid.appendChild(btnEl);
    mid.appendChild(bounceBtnEl);

    statusEl = document.createElement('div');
    statusEl.className = 'aicont-status';
    statusEl.setAttribute('role','status');

    top.appendChild(grip);
    top.appendChild(minimize);
    top.appendChild(hide);
    overlayEl.appendChild(top);
    overlayEl.appendChild(mid);
    overlayEl.appendChild(statusEl);
    document.documentElement.appendChild(overlayEl);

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
      settings.overlay[SITE] = false;
      ensureOverlay();
      void savePreference('aicont_overlay', false, true);
    });

    btnEl.addEventListener('click', onSendClick);
    bounceBtnEl.addEventListener('click', onBounceClick);
  }

  function ensureOverlay() {
    if (!settings.overlay[SITE]) {
      if (overlayEl) {
        overlayEl.remove();
        overlayEl = null;
        btnEl = null;
        bounceBtnEl = null;
        selectEl = null;
        statusEl = null;
      }
      return;
    }
    if (!overlayEl && document.documentElement) {
      buildOverlay();
      refreshTargets();
    }
  }

  // ---------- single-press flow ----------

  function friendlyError(error) {
    const line = String(error);
    if (/unsent_draft/.test(line)) return 'The other chat has a draft. Save or clear it first.';
    if (/paste_changed/.test(line)) return 'The pasted text changed. Nothing sent.';
    if (/target_changed/.test(line)) return 'The other tab changed. Refresh the preview first.';
    if (/empty.message/.test(line)) return 'Wait for a reply before sending.';
    if (/not open|invalid_target/.test(line)) return 'Open the other chat and try again.';
    if (/already running/.test(line)) return 'Stop the automatic exchange first.';
    if (/disabled/.test(line)) return 'Check the other chat. Its send button is disabled.';
    if (/not reachable|not found/.test(line)) return 'Reload the other chat and check that you are signed in.';
    if (/stopped$/.test(line)) return 'Automatic replies stopped.';
    return 'Check both chats before trying again.';
  }

  async function sendReply(target, text, targetTabId) {
    if (sending || bounceActive || !text || target === SITE || !SITES.includes(target)) {
      return {ok:false, message:'Wait for the current exchange to finish.'};
    }
    sending = true;
    preview = null;
    updateControls();
    setStatus('Sending to ' + LABEL[target] + '…');
    try {
      const res = await chrome.runtime.sendMessage({type:'aicont-relay', site:SITE, target, text, targetTabId});
      if (!res?.ok) throw Error(res?.error);
      void savePreference('last_target_site', target);
      setStatus('Sent to ' + LABEL[target], 'ok');
      return {ok:true};
    } catch (error) {
      setStatus(error.message, 'error');
      return {ok:false, message:friendlyError(error.message)};
    } finally {
      sending = false;
      updateControls();
    }
  }

  async function onSendClick() {
    if (!btnEl || btnEl.disabled || bounceActive) return;
    const target = currentTarget();
    if (!target) {
      setStatus('no target tab open', 'error');
      return;
    }
    const text = await extractMessage();
    if (!text) return setStatus('empty_message', 'error');
    await sendReply(target, text);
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
      void notifyBackground({ type:'aicont-bounce-stop' });
    }
  });

  // ---------- bounce leg (target side) ----------

  async function handleBounceLeg(msg, sendResponse) {
    const baseline = lastMessageRaw(); // pre-send message text
    const res = await pasteAndSend(msg.text || '');
    if (!res.ok) { sendResponse(res); return; }
    const meta = msg.meta || {};
    void notifyBackground({
        type: 'aicont-bounce-progress',
        line: `Round ${meta.round}/${meta.rounds} — waiting for ${LABEL[SITE]} response…`,
    });
    const w = await waitForStreamDone(baseline);
    if (!w.ok) { sendResponse(w); return; }
    const out = await extractMessage();
    if (!out) { sendResponse({ ok: false, error: 'empty_message' }); return; }
    sendResponse({ ok: true, text: out });
  }

  // ---------- messages from background ----------

  chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
    if (!msg || typeof msg !== 'object') return;
    if (msg.type === 'aicont-preview') {
      extractMessage()
        .then((text) => {
          preview = {text, revision:crypto.randomUUID()};
          sendResponse({preview:text, revision:preview.revision});
        })
        .catch(() => sendResponse({preview:'', revision:null}));
      return true;
    }
    if (msg.type === 'aicont-share') {
      (async () => {
        const current = await extractMessage();
        if (!preview || preview.revision !== msg.revision || preview.text !== current) {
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
      (async () => {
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
        sendResponse(out);
      })().catch((e) => sendResponse({ site: SITE, rows: [], error: String(e) }));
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
    if (msg.type === 'aicont-status') {
      setStatus(msg.line || '', msg.kind);
      sendResponse({ ok: true });
      return false;
    }
    return false;
  });

  // ---------- boot ----------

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
      document.addEventListener('DOMContentLoaded', ensureOverlay);
    } else {
      ensureOverlay();
    }
  }

  void syncOverlay();
  chrome.storage.onChanged.addListener(syncOverlay);
  window.addEventListener('focus', () => {
    if (overlayEl && !bounceActive && !sending) refreshTargets();
  });
})();
