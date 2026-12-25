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

async function init() {
  const defaults = await loadDefaults();
  const stored = await chrome.storage.local.get([STORE_KEY, OVERLAY_KEY]);
  const effective = effectiveSelectors(defaults, stored[STORE_KEY]);

  for (const site of SITES) {
    document.getElementById('sel-' + site).value =
      JSON.stringify(effective[site], null, 2);
    document.getElementById('overlay-' + site).checked =
      (stored[OVERLAY_KEY] || {})[site] !== false;
  }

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
    await chrome.storage.local.remove([STORE_KEY, OVERLAY_KEY]);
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
    await chrome.storage.local.set({
      [STORE_KEY]: selectors,
      [OVERLAY_KEY]: overlay,
    });
    setStatus('Saved — open chat tabs pick it up automatically.');
  });
}

init();
