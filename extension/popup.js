'use strict';

const SITES = ['devin', 'deepseek', 'gemini'];
const STORE_KEY = 'aicont_selectors';
const OVERLAY_KEY = 'aicont_overlay';

async function loadDefaults() {
  const res = await fetch(chrome.runtime.getURL('selectors.json'));
  return res.json();
}

function effectiveSelectors(defaults, saved) {
  const out = {};
  for (const site of SITES) {
    out[site] = Object.assign({}, defaults[site] || {}, (saved || {})[site] || {});
  }
  return out;
}

function setStatus(msg, isErr) {
  const el = document.getElementById('status');
  el.textContent = msg;
  el.classList.toggle('err', !!isErr);
}

const BOUNCE_KEYS = {
  rounds: 'auto_bounce_rounds',
  delay: 'auto_bounce_delay_ms',
  timeout: 'streaming_timeout_ms',
};
const BOUNCE_DEFAULTS = { rounds: 3, delay: 1000, timeout: 60000 };

function esc(s) {
  return String(s).replace(/[&<>"']/g, (c) =>
    ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])
  );
}

async function init() {
  const defaults = await loadDefaults();
  const stored = await chrome.storage.local.get([
    STORE_KEY, OVERLAY_KEY,
    BOUNCE_KEYS.rounds, BOUNCE_KEYS.delay, BOUNCE_KEYS.timeout,
  ]);
  const effective = effectiveSelectors(defaults, stored[STORE_KEY]);

  for (const site of SITES) {
    document.getElementById('sel-' + site).value =
      JSON.stringify(effective[site], null, 2);
    document.getElementById('overlay-' + site).checked =
      (stored[OVERLAY_KEY] || {})[site] !== false;
  }
  document.getElementById('ab-rounds').value =
    stored[BOUNCE_KEYS.rounds] ?? BOUNCE_DEFAULTS.rounds;
  document.getElementById('ab-delay').value =
    stored[BOUNCE_KEYS.delay] ?? BOUNCE_DEFAULTS.delay;
  document.getElementById('ab-timeout').value =
    stored[BOUNCE_KEYS.timeout] ?? BOUNCE_DEFAULTS.timeout;

  document.getElementById('test-selectors').addEventListener('click', async () => {
    const out = document.getElementById('selftest-results');
    out.innerHTML = '<div class="row-line">testing…</div>';
    let tab;
    try {
      [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
    } catch (e) {
      out.innerHTML = '<div class="row-line bad">cannot query tabs</div>';
      return;
    }
    if (!tab) {
      out.innerHTML = '<div class="row-line bad">no active tab</div>';
      return;
    }
    let res;
    try {
      res = await chrome.tabs.sendMessage(tab.id, { type: 'aicont-selftest' });
    } catch (e) {
      out.innerHTML =
        '<div class="row-line bad">no relay content script on this tab ' +
        '(open a Devin / DeepSeek / Gemini chat page)</div>';
      return;
    }
    if (!res || res.error || !res.rows) {
      out.innerHTML = `<div class="row-line bad">self-test failed: ${esc((res && res.error) || 'no response')}</div>`;
      return;
    }
    const siteLabel = { devin: 'Devin', deepseek: 'DeepSeek', gemini: 'Gemini' }[res.site] || res.site;
    let html = `<div class="row-line"><b>${esc(siteLabel)}</b> — ${res.rows.length} selectors</div>`;
    for (const r of res.rows) {
      let cls, sym;
      if (r.error) { cls = 'bad'; sym = '✗'; }
      else if (r.matches === 1) { cls = 'ok'; sym = '✓'; }
      else { cls = 'warn'; sym = '⚠'; }
      let line = `<div class="row-line ${cls}">${sym} ${esc(r.name)} — ${r.matches} match${r.matches === 1 ? '' : 'es'}`;
      if (r.preview) line += ` <span class="pv">“${esc(r.preview)}”</span>`;
      if (r.error) line += ` <span class="pv">(${esc(r.error)})</span>`;
      line += '</div>';
      html += line;
    }
    out.innerHTML = html;
  });

  document.querySelectorAll('[data-reset]').forEach((btn) => {
    btn.addEventListener('click', () => {
      const site = btn.getAttribute('data-reset');
      document.getElementById('sel-' + site).value =
        JSON.stringify(defaults[site] || {}, null, 2);
    });
  });

  document.getElementById('reset-all').addEventListener('click', async () => {
    for (const site of SITES) {
      document.getElementById('sel-' + site).value =
        JSON.stringify(defaults[site] || {}, null, 2);
      document.getElementById('overlay-' + site).checked = true;
    }
    document.getElementById('ab-rounds').value = BOUNCE_DEFAULTS.rounds;
    document.getElementById('ab-delay').value = BOUNCE_DEFAULTS.delay;
    document.getElementById('ab-timeout').value = BOUNCE_DEFAULTS.timeout;
    await chrome.storage.local.remove([
      STORE_KEY, OVERLAY_KEY,
      BOUNCE_KEYS.rounds, BOUNCE_KEYS.delay, BOUNCE_KEYS.timeout,
    ]);
    setStatus('Reset to defaults — reload chat tabs to apply.');
  });

  document.getElementById('save').addEventListener('click', async () => {
    const selectors = {};
    for (const site of SITES) {
      const raw = document.getElementById('sel-' + site).value;
      try {
        const parsed = JSON.parse(raw);
        if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
          throw new Error('not an object');
        }
        selectors[site] = parsed;
      } catch (e) {
        setStatus(`${site}: invalid JSON — ${e.message}`, true);
        return;
      }
    }
    const overlay = {};
    for (const site of SITES) {
      overlay[site] = document.getElementById('overlay-' + site).checked;
    }
    const put = {
      [STORE_KEY]: selectors,
      [OVERLAY_KEY]: overlay,
    };
    for (const [field, key] of Object.entries(BOUNCE_KEYS)) {
      const id = { rounds: 'ab-rounds', delay: 'ab-delay', timeout: 'ab-timeout' }[field];
      const n = parseInt(document.getElementById(id).value, 10);
      if (Number.isFinite(n)) put[key] = n;
    }
    await chrome.storage.local.set(put);
    setStatus('Saved — open chat tabs pick it up automatically.');
  });
}

init();
