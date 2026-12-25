'use strict';

// AX-tree extraction lives in ax-extract.js (chrome.debugger is only
// available in the service worker, not content scripts).
try { importScripts('ax-extract.js'); } catch (e) { /* AX unavailable */ }

const SITE_PATTERNS = {
  devin: ['https://app.devin.ai/*'],
  deepseek: ['https://chat.deepseek.com/*'],
  gemini: ['https://gemini.google.com/*'],
};
const SITES = Object.keys(SITE_PATTERNS);
const LABEL = { devin: 'Devin', deepseek: 'DeepSeek', gemini: 'Gemini' };
const KEEPALIVE_ALARM = 'aicont-bounce-keepalive';
const MAX_BOUNCE_ROUNDS = 10;

let bounce = null; // {active, abort, originTabId, targetTabId}

function siteOfUrl(url) {
  try {
    const u = new URL(url);
    if (u.hostname === 'chat.deepseek.com') return 'deepseek';
    if (u.hostname === 'gemini.google.com') return 'gemini';
    if (u.hostname === 'app.devin.ai' || u.hostname.endsWith('.devin.ai')) {
      return 'devin';
    }
  } catch (e) { /* not a URL */ }
  return null;
}

async function tabsForSite(site) {
  return chrome.tabs.query({ url: SITE_PATTERNS[site] });
}

async function findTargetTab(toSite) {
  const tabs = await tabsForSite(toSite);
  if (!tabs.length) {
    return { error: `target tab not open — open ${LABEL[toSite]} in another tab and retry` };
  }
  let target = tabs[0];
  let multiple = false;
  if (tabs.length > 1) {
    multiple = true;
    target = tabs.reduce((a, b) =>
      ((b.lastAccessed || 0) > (a.lastAccessed || 0) ? b : a)
    );
  }
  return { tab: target, multiple, count: tabs.length };
}

function safeSend(tabId, payload) {
  return chrome.tabs.sendMessage(tabId, payload).catch(() => {});
}

function bounceStatus(line, kind) {
  if (!bounce) return;
  for (const tabId of [bounce.originTabId, bounce.targetTabId]) {
    safeSend(tabId, { type: 'aicont-status', line, kind });
  }
}

function setBounceUi(active) {
  if (!bounce) return;
  for (const tabId of [bounce.originTabId, bounce.targetTabId]) {
    safeSend(tabId, { type: 'aicont-bounce-state', active });
  }
}

function startKeepalive() {
  try {
    chrome.alarms.create(KEEPALIVE_ALARM, { periodInMinutes: 0.5 });
  } catch (e) { /* alarms unavailable — loop still tries */ }
}

function stopKeepalive() {
  try { chrome.alarms.clear(KEEPALIVE_ALARM); } catch (e) { /* ignore */ }
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function bounceSettings() {
  const stored = await chrome.storage.local.get([
    'auto_bounce_rounds',
    'auto_bounce_delay_ms',
  ]);
  let rounds = parseInt(stored.auto_bounce_rounds, 10);
  if (!Number.isFinite(rounds) || rounds < 1) rounds = 3;
  let clamped = false;
  if (rounds > MAX_BOUNCE_ROUNDS) { rounds = MAX_BOUNCE_ROUNDS; clamped = true; }
  let delay = parseInt(stored.auto_bounce_delay_ms, 10);
  if (!Number.isFinite(delay) || delay < 0) delay = 1000;
  delay = Math.min(delay, 60000);
  return { rounds, delay, clamped };
}

// One leg: send `text` to `tab`, which pastes, sends, waits for the
// response to finish streaming, extracts it, and returns the text.
async function bounceLeg(tab, toSite, text, meta) {
  return chrome.tabs.sendMessage(tab.id, {
    type: 'aicont-bounce-leg',
    text: text,
    meta: meta,
  });
}

async function runBounce(originTab, originSite, targetTab, targetSite, firstText) {
  const cfg = await bounceSettings();
  const { rounds, delay, clamped } = cfg;
  if (clamped) {
    bounceStatus(`auto-bounce rounds clamped to ${MAX_BOUNCE_ROUNDS}`, 'error');
  }

  // Leg order per round: origin -> target, then target -> origin.
  const legs = [];
  for (let r = 1; r <= rounds; r++) {
    legs.push({ tab: targetTab, site: targetSite, round: r, phase: 'out' });
    legs.push({ tab: originTab, site: originSite, round: r, phase: 'back' });
  }

  let payload = firstText;
  let legNo = 0;
  try {
    for (const leg of legs) {
      if (bounce.abort) {
        bounceStatus('auto-bounce stopped', 'error');
        return;
      }
      legNo += 1;
      const dir =
        leg.phase === 'out'
          ? `Round ${leg.round}/${rounds} — sending to ${LABEL[leg.site]}…`
          : `Round ${leg.round}/${rounds} — sending back to ${LABEL[leg.site]}…`;
      bounceStatus(dir);

      const res = await bounceLeg(leg.tab, leg.site, payload, {
        round: leg.round,
        rounds: rounds,
      });
      if (bounce.abort) {
        bounceStatus('auto-bounce stopped', 'error');
        return;
      }
      if (!res || !res.ok) {
        const err = (res && res.error) || 'paste_failed';
        bounceStatus(`auto-bounce stopped: ${err}`, 'error');
        return;
      }
      payload = res.text;
      if (!payload) {
        bounceStatus('auto-bounce stopped: empty_message', 'error');
        return;
      }
      bounceStatus(`Round ${leg.round}/${rounds} done ✓`);
      if (delay && legNo < legs.length) await sleep(delay);
    }

    // All rounds complete — return focus to the starting tab.
    try {
      await chrome.tabs.update(originTab.id, {active: true});
    } catch (e) { /* tab may be gone */ }
    bounceStatus(`Round ${rounds}/${rounds} done ✓ — auto-bounce complete`, 'ok');
  } catch (e) {
    bounceStatus(`auto-bounce stopped: ${e && e.message ? e.message : String(e)}`, 'error');
  } finally {
    const tabs = bounce
      ? [bounce.originTabId, bounce.targetTabId]
      : [];
    bounce = null;
    stopKeepalive();
    for (const tabId of tabs) {
      safeSend(tabId, { type: 'aicont-bounce-state', active: false });
    }
  }
}

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (!msg || typeof msg !== 'object') return false;

  // Overlay asks which other sites currently have open tabs.
  if (msg.type === 'aicont-targets') {
    (async () => {
      const fromSite = msg.site || siteOfUrl(sender.tab && sender.tab.url);
      const targets = [];
      for (const site of SITES) {
        if (site === fromSite) continue;
        try {
          const tabs = await tabsForSite(site);
          if (tabs.length) targets.push({ site, count: tabs.length });
        } catch (e) { /* site not queryable — skip */ }
      }
      sendResponse({ ok: true, targets });
    })();
    return true;
  }

  // Content script asks for AX-tree extraction on ITS OWN tab only —
  // sender.tab.id is authoritative; any tabId in the payload is ignored.
  if (msg.type === 'aicont-ax-extract') {
    (async () => {
      const tab = sender.tab;
      if (!tab || !tab.id || !globalThis.AICONT_AX) {
        sendResponse({ ok: false, error: 'ax_unavailable' });
        return;
      }
      try {
        const res = await globalThis.AICONT_AX.extract(tab.id, msg.spec || {});
        sendResponse(res);
      } catch (e) {
        sendResponse({ ok: false, error: 'ax_unavailable',
                       detail: String(e && e.message ? e.message : e).slice(0, 120) });
      }
    })();
    return true;
  }

  // Content script reports it is now waiting on a streaming response.
  if (msg.type === 'aicont-bounce-progress') {
    if (bounce && bounce.active) bounceStatus(msg.line || 'waiting…');
    sendResponse({ ok: true });
    return false;
  }

  if (msg.type === 'aicont-bounce-stop') {
    if (bounce && bounce.active) bounce.abort = true;
    sendResponse({ ok: true });
    return false;
  }

  if (msg.type === 'aicont-bounce') {
    (async () => {
      const fromTab = sender.tab;
      if (!fromTab || !fromTab.id) {
        sendResponse({ ok: false, error: 'source tab not open' });
        return;
      }
      if (bounce && bounce.active) {
        sendResponse({ ok: false, error: 'auto-bounce already running' });
        return;
      }
      const fromSite = msg.site || siteOfUrl(fromTab.url);
      if (!fromSite || !SITE_PATTERNS[fromSite]) {
        sendResponse({ ok: false, error: 'origin not in host_permissions' });
        return;
      }
      const toSite = msg.target;
      if (!toSite || !SITE_PATTERNS[toSite] || toSite === fromSite) {
        sendResponse({ ok: false, error: 'invalid_target' });
        return;
      }
      const text = typeof msg.text === 'string' ? msg.text : '';
      if (!text) {
        sendResponse({ ok: false, error: 'empty_message' });
        return;
      }
      const found = await findTargetTab(toSite);
      if (found.error) {
        sendResponse({ ok: false, error: found.error });
        return;
      }

      bounce = {
        active: true,
        abort: false,
        originTabId: fromTab.id,
        targetTabId: found.tab.id,
        originTab: fromTab,
        targetTab: found.tab,
      };
      startKeepalive();
      setBounceUi(true);
      sendResponse({ ok: true });

      // Run the loop after responding; it reports via statuses.
      runBounce(fromTab, fromSite, found.tab, toSite, text);
    })();
    return true;
  }

  if (msg.type !== 'aicont-relay') return false;

  (async () => {
    const fromTab = sender.tab;
    if (!fromTab || !fromTab.id) {
      sendResponse({ ok: false, error: 'source tab not open' });
      return;
    }
    const fromSite = msg.site || siteOfUrl(fromTab.url);
    if (!fromSite || !SITE_PATTERNS[fromSite]) {
      sendResponse({ ok: false, error: 'origin not in host_permissions' });
      return;
    }
    const toSite = msg.target;
    if (!toSite || !SITE_PATTERNS[toSite] || toSite === fromSite) {
      sendResponse({ ok: false, error: 'invalid_target' });
      return;
    }
    const text = typeof msg.text === 'string' ? msg.text : '';
    if (!text) {
      sendResponse({ ok: false, error: 'empty_message' });
      return;
    }

    const found = await findTargetTab(toSite);
    if (found.error) {
      sendResponse({ ok: false, error: found.error });
      return;
    }
    const target = found.tab;
    if (msg.targetTabId != null && msg.targetTabId !== target.id) {
      sendResponse({ok:false, error:'target_changed'});
      return;
    }

    let res;
    try {
      res = await chrome.tabs.sendMessage(target.id, {
        type: 'aicont-paste',
        text: text,
      });
    } catch (e) {
      sendResponse({
        ok: false,
        error: `${LABEL[toSite]} tab not reachable (${e.message})`,
      });
      return;
    }
    if (!res || !res.ok) {
      sendResponse({
        ok: false,
        error: (res && res.error) || 'paste_failed',
      });
      return;
    }

    // A focus failure must never turn a completed send into a retry.
    try {
      await chrome.tabs.update(target.id, {active: true});
      if (target.windowId !== fromTab.windowId) {
        await chrome.windows.update(target.windowId, {focused: true});
      }
    } catch { /* already sent */ }

    const note = found.multiple
      ? ` (${found.count} ${LABEL[toSite]} tabs — used most recently active)`
      : '';
    safeSend(fromTab.id, {
      type: 'aicont-status',
      line: `Sent to ${LABEL[toSite]}${note}`,
      kind: 'ok',
    });
    safeSend(target.id, {
      type: 'aicont-status',
      line: `received ${text.length} chars ✓${note}`,
      kind: 'ok',
    });

    sendResponse({ ok: true });
  })();

  return true; // async sendResponse
});

// Keepalive alarm: waking periodically resets the MV3 service-worker
// idle timer so long bounce loops are not killed mid-round.
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm && alarm.name === KEEPALIVE_ALARM) { /* no-op wake */ }
});
