'use strict';

// AX-tree extraction lives in ax-extract.js (chrome.debugger is only
// available in the service worker, not content scripts).
try { importScripts('ax-extract.js'); } catch (e) { /* AX unavailable */ }

const SITE_PATTERNS = {
  devin: ['https://app.devin.ai/*'],
  deepseek: ['https://chat.deepseek.com/*'],
  gemini: ['https://gemini.google.com/*'],
  chatgpt: ['https://chatgpt.com/*', 'https://chat.openai.com/*'],
  claude: ['https://claude.ai/*'],
};
const SITES = Object.keys(SITE_PATTERNS);
const LABEL = { devin: 'Devin', deepseek: 'DeepSeek', gemini: 'Gemini', chatgpt: 'ChatGPT', claude: 'Claude' };
const KEEPALIVE_ALARM = 'aicont-bounce-keepalive';
const BOUNCE_SESSION_KEY = 'aicont_bounce_state';
const MAX_BOUNCE_ROUNDS = 10;

let bounce = null; // {active, abort, originTabId, targetTabId}

function siteOfUrl(url) {
  try {
    const u = new URL(url);
    if (u.protocol !== "https:" || u.port || u.username || u.password) return null;
    if (u.hostname === 'chat.deepseek.com') return 'deepseek';
    if (u.hostname === 'gemini.google.com') return 'gemini';
    if (u.hostname === 'app.devin.ai') return 'devin';
    if (u.hostname === 'chatgpt.com' || u.hostname === 'chat.openai.com') return 'chatgpt';
    if (u.hostname === 'claude.ai') return 'claude';
  } catch (e) { /* not a URL */ }
  return null;
}

async function saveBounceSession(state) {
  try {
    if (chrome.storage && chrome.storage.session) {
      if (state) await chrome.storage.session.set({ [BOUNCE_SESSION_KEY]: state });
      else await chrome.storage.session.remove(BOUNCE_SESSION_KEY);
    }
  } catch { /* ignore */ }
}

async function tabsForSite(site) {
  return chrome.tabs.query({ url: SITE_PATTERNS[site] });
}

async function findTargetTab(toSite, sourceTab) {
  const tabs = await tabsForSite(toSite);
  if (!tabs.length) {
    return {
      errorCode: 'target_tab_not_open',
      detail: `Open ${LABEL[toSite]} in another tab and retry`,
    };
  }
  let target = tabs[0];
  let multiple = false;
  if (tabs.length > 1) {
    multiple = true;
    target = tabs.reduce((a, b) =>
      ((b.lastAccessed || 0) > (a.lastAccessed || 0) ? b : a)
    );
  }
  if (sourceTab && target.id === sourceTab.id) {
    return {
      errorCode: 'same_tab',
      detail: 'Source and target are the same tab',
    };
  }
  if (siteOfUrl(target.url) !== toSite) {
    return {
      errorCode: 'target_url_not_supported',
      detail: `Tab ${target.id} is not a ${LABEL[toSite]} chat`,
    };
  }
  return { tab: target, multiple, count: tabs.length, pickedTabId: target.id };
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
const EXT_VERSION = chrome.runtime.getManifest().version;

const CONTENT_FILES = {
  chatgpt:  ['content-chatgpt.js', 'extractors.js', 'content-common.js'],
  gemini:   ['content-gemini.js',  'extractors.js', 'content-common.js'],
  deepseek: ['content-deepseek.js', 'extractors.js', 'content-common.js'],
  devin:    ['content-devin.js',   'extractors.js', 'content-common.js'],
  claude:   ['content-claude.js',  'extractors.js', 'content-common.js'],
};
const CONTENT_CSS = ['overlay.css'];

async function pingContent(tabId) {
  try {
    const res = await Promise.race([
      chrome.tabs.sendMessage(tabId, { type: 'aicont-ping' }),
      new Promise((r) => setTimeout(() => r(null), 700)),
    ]);
    return res && res.ok ? res : null;
  } catch (e) {
    return null;
  }
}

async function waitForTabComplete(tabId, timeoutMs = 8000) {
  return new Promise((resolve) => {
    let done = false;
    const finish = (v) => { if (done) return; done = true; cleanup(); resolve(v); };
    const onUpdated = (id, info) => {
      if (id === tabId && info.status === 'complete') finish(true);
    };
    const timer = setTimeout(() => finish(false), timeoutMs);
    const cleanup = () => {
      clearTimeout(timer);
      chrome.tabs.onUpdated.removeListener(onUpdated);
    };
    chrome.tabs.onUpdated.addListener(onUpdated);
  });
}

async function ensureContentScript(tabId, site) {
  const pong = await pingContent(tabId);
  if (pong && pong.site !== site) return {ok:false,errorCode:'target_changed'};
  if (pong && pong.version === EXT_VERSION) {
    return { ok: true, injected: false };
  }
  if (pong && pong.version !== EXT_VERSION) {
    return {
      ok: false,
      errorCode: 'content_script_outdated',
      detail: `Reload the target tab once to activate v${EXT_VERSION}`,
    };
  }

  let tab = await chrome.tabs.get(tabId).catch(() => null);
  if (!tab) return { ok: false, errorCode: 'target_tab_not_open' };
  if (siteOfUrl(tab.url) !== site) return {ok:false,errorCode:'target_changed'};
  if (tab.discarded || tab.status === 'unloaded') {
    await chrome.tabs.reload(tabId);
    const complete = await waitForTabComplete(tabId, 8000);
    if (!complete) {
      return {
        ok: false,
        errorCode: 'target_tab_discarded',
        detail: 'Target tab did not reload in time. Reload it manually.',
      };
    }
    tab = await chrome.tabs.get(tabId).catch(() => null);
    if (!tab) return { ok: false, errorCode: 'target_tab_not_open' };
    if (siteOfUrl(tab.url) !== site) return {ok:false,errorCode:'target_changed'};
  }

  try {
    await chrome.scripting.executeScript({
      target: { tabId },
      files: CONTENT_FILES[site],
    });
    try {
      await chrome.scripting.insertCSS({
        target: { tabId },
        files: CONTENT_CSS,
      });
    } catch (e) {
      /* CSS may already be injected; not fatal */
    }
  } catch (e) {
    return {
      ok: false,
      errorCode: 'content_script_injection_failed',
      detail: String(e && e.message ? e.message : e),
    };
  }

  const after = await pingContent(tabId);
  if (!after || after.site !== site || after.version !== EXT_VERSION) {
    return {
      ok: false,
      errorCode: 'content_script_injection_failed',
      detail: 'Injected files but content script did not answer ping',
    };
  }
  return { ok: true, injected: true };
}

// Repair the connection using only a ping. A rejected payload may already
// have been submitted by the receiving chat, so never replay it.
async function sendToTab(target, site, msg) {
  try {
    const ready = await ensureContentScript(target.id, site);
    if (!ready.ok) return ready;
    const current = await chrome.tabs.get(target.id);
    if (current.url !== target.url || current.pendingUrl || siteOfUrl(current.url) !== site)
      return {ok:false, errorCode:'target_changed'};
  } catch {
    return {ok:false, errorCode:'target_tab_not_open'};
  }
  try {
    const result = await chrome.tabs.sendMessage(target.id, {
      ...msg, expectedSite:site, expectedUrl:target.url
    });
    if (result && typeof result.ok === 'boolean') return result;
  } catch { /* Delivery is uncertain. Do not resend. */ }
  return {ok:false, errorCode:'delivery_unconfirmed'};
}

const MAX_HISTORY = 10;

async function recordHistory(entry) {
  try {
    const stored = await chrome.storage.local.get('aicont_history');
    const prev = Array.isArray(stored.aicont_history) ? stored.aicont_history : [];
    const next = [{ ts: Date.now(), ...entry }, ...prev].slice(0, MAX_HISTORY);
    await chrome.storage.local.set({ aicont_history: next });
  } catch { /* non-fatal */ }
}

let notifyTargetsTimer = null;
function scheduleTargetsRefresh() {
  if (notifyTargetsTimer) clearTimeout(notifyTargetsTimer);
  notifyTargetsTimer = setTimeout(async () => {
    notifyTargetsTimer = null;
    for (const site of SITES) {
      try {
        const tabs = await tabsForSite(site);
        for (const t of tabs) {
          if (t && t.id) safeSend(t.id, { type: 'aicont-targets-changed' });
        }
      } catch { /* ignore */ }
    }
  }, 150);
}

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
  return sendToTab(tab, toSite, {
    type: 'aicont-bounce-leg',
    text: text,
    meta: meta,
  });
}

async function sameChat(tab) {
  const current = await chrome.tabs.get(tab.id).catch(() => null);
  return current && !current.pendingUrl && current.url === tab.url;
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
      const [originReady, targetReady] = await Promise.all([
        sameChat(originTab),
        sameChat(targetTab),
      ]);
      if (!originReady || !targetReady) {
        bounceStatus('Auto stopped because a chat changed.', 'error');
        return;
      }
      if (bounce.abort) return;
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
        const err = (res && (res.errorCode || res.error)) || 'paste_failed';
        bounceStatus(`auto-bounce stopped: ${err}`, 'error');
        await recordHistory({
          from: originSite, to: targetSite, chars: (payload || '').length,
          mode: 'auto', ok: false, errorCode: err,
        });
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
    await recordHistory({ from: originSite, to: targetSite, chars: (payload || '').length, mode: 'auto', ok: true, rounds });
    bounceStatus(`Round ${rounds}/${rounds} done ✓ — auto-bounce complete`, 'ok');
  } catch (e) {
    bounceStatus(`auto-bounce stopped: ${e && e.message ? e.message : String(e)}`, 'error');
  } finally {
    const tabs = bounce
      ? [bounce.originTabId, bounce.targetTabId]
      : [];
    bounce = null;
    stopKeepalive();
    void saveBounceSession(null);
    for (const tabId of tabs) {
      safeSend(tabId, { type: 'aicont-bounce-state', active: false });
    }
  }
}

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (!msg || typeof msg !== 'object') return false;

  // Overlay or popup asks which other sites currently have open tabs.
  if (msg.type === 'aicont-ensure-tab') {
    (async () => {
      const tabId = msg.tabId || (sender.tab && sender.tab.id);
      if (!tabId) { sendResponse({ ok: false, errorCode: 'target_tab_not_open' }); return; }
      const tab = await chrome.tabs.get(tabId).catch(() => null);
      const site = tab && siteOfUrl(tab.url);
      if (!site) { sendResponse({ ok: false, errorCode: 'target_url_not_supported' }); return; }
      sendResponse(await ensureContentScript(tabId, site));
    })();
    return true;
  }

  if (msg.type === 'aicont-targets') {
    (async () => {
      const fromSite = siteOfUrl(sender.tab && sender.tab.url);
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
        if (chrome.permissions && chrome.permissions.contains) {
          const granted = await chrome.permissions.contains({ permissions: ['debugger'] });
          if (!granted) {
            sendResponse({ ok: false, error: 'ax_permission_required' });
            return;
          }
        }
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
    if (bounce && bounce.active) {
      bounce.abort = true;
      setBounceUi(false);
    } else if (chrome.storage && chrome.storage.session) {
      chrome.storage.session.get(BOUNCE_SESSION_KEY).then((d) => {
        const s = d && d[BOUNCE_SESSION_KEY];
        if (s) {
          for (const id of [s.originTabId, s.targetTabId]) {
            if (id) safeSend(id, { type: 'aicont-bounce-state', active: false });
          }
          void saveBounceSession(null);
        }
      }).catch(() => {});
    }
    sendResponse({ ok: true });
    return false;
  }

  if (msg.type === 'aicont-bounce') {
    (async () => {
      const fromTab = sender.tab;
      if (!fromTab || !fromTab.id) {
        sendResponse({ ok: false, errorCode: 'target_tab_not_open', error: 'source tab not open' });
        return;
      }
      if (bounce && bounce.active) {
        sendResponse({ ok: false, errorCode: 'bounce_busy', error: 'auto-bounce already running' });
        return;
      }
      const fromSite = siteOfUrl(fromTab.url);
      if (!fromSite || !SITE_PATTERNS[fromSite]) {
        sendResponse({ ok: false, errorCode: 'target_url_not_supported', error: 'origin not in host_permissions' });
        return;
      }
      const toSite = msg.target;
      if (!toSite || !SITE_PATTERNS[toSite]) {
        sendResponse({ ok: false, errorCode: 'target_url_not_supported', error: 'invalid_target' });
        return;
      }
      if (toSite === fromSite) {
        sendResponse({ ok: false, errorCode: 'same_tab', error: 'same_tab' });
        return;
      }
      const text = typeof msg.text === 'string' ? msg.text : '';
      if (!text) {
        sendResponse({ ok: false, errorCode: 'empty_message', error: 'empty_message' });
        return;
      }
      const found = await findTargetTab(toSite, fromTab);
      if (found.errorCode) {
        sendResponse({ ok: false, errorCode: found.errorCode, error: found.errorCode, detail: found.detail });
        return;
      }

      // Another request may have started the loop while the tab lookup ran.
      if (bounce && bounce.active) {
        sendResponse({ ok: false, errorCode: 'bounce_busy', error: 'auto-bounce already running' });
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
      void saveBounceSession({ active: true, originTabId: fromTab.id, targetTabId: found.tab.id });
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
      sendResponse({ ok: false, errorCode: 'target_tab_not_open', error: 'source tab not open' });
      return;
    }
    const fromSite = siteOfUrl(fromTab.url);
    if (!fromSite || !SITE_PATTERNS[fromSite]) {
      sendResponse({ ok: false, errorCode: 'target_url_not_supported', error: 'origin not in host_permissions' });
      return;
    }
    const toSite = msg.target;
    if (!toSite || !SITE_PATTERNS[toSite]) {
      sendResponse({ ok: false, errorCode: 'target_url_not_supported', error: 'invalid_target' });
      return;
    }
    if (toSite === fromSite) {
      sendResponse({ ok: false, errorCode: 'same_tab', error: 'same_tab' });
      return;
    }
    const text = typeof msg.text === 'string' ? msg.text : '';
    if (!text) {
      sendResponse({ ok: false, errorCode: 'empty_message', error: 'empty_message' });
      return;
    }

    const found = await findTargetTab(toSite, fromTab);
    if (found.errorCode) {
      sendResponse({ ok: false, errorCode: found.errorCode, error: found.errorCode, detail: found.detail });
      return;
    }
    const target = found.tab;
    if (msg.targetTabId != null && msg.targetTabId !== target.id) {
      sendResponse({ok:false, errorCode:'target_changed', error:'target_changed'});
      return;
    }

    const res = await sendToTab(target, toSite, {
      type: 'aicont-paste',
      text: text,
    });
    if (!res || !res.ok) {
      sendResponse({
        ok: false,
        errorCode: (res && res.errorCode) || 'paste_failed',
        error: (res && (res.errorCode || res.error)) || 'paste_failed',
        detail: res && res.detail,
      });
      await recordHistory({
        from: fromSite, to: toSite, chars: text.length,
        mode: 'manual', ok: false,
        errorCode: (res && res.errorCode) || 'paste_failed',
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

    await recordHistory({ from: fromSite, to: toSite, chars: text.length, mode: 'manual', ok: true });
    sendResponse({ ok: true, pickedTabId: target.id });
  })();

  return true; // async sendResponse
});

// Keepalive alarm: waking periodically resets the MV3 service-worker
// idle timer so long bounce loops are not killed mid-round.
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm && alarm.name === KEEPALIVE_ALARM) { /* no-op wake */ }
});

if (chrome.tabs && chrome.tabs.onActivated) {
  chrome.tabs.onActivated.addListener((activeInfo) => {
    if (activeInfo && activeInfo.tabId) {
      safeSend(activeInfo.tabId, { type: 'aicont-targets-changed' });
    }
  });
}

chrome.tabs.onCreated.addListener((tab) => {
  if (siteOfUrl(tab && tab.url)) scheduleTargetsRefresh();
});

chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  if (changeInfo.url || changeInfo.status === 'complete') {
    if (siteOfUrl(changeInfo.url || (tab && tab.url))) scheduleTargetsRefresh();
  }
});

chrome.tabs.onRemoved.addListener((tabId) => {
  if (bounce && bounce.active && (bounce.originTabId === tabId || bounce.targetTabId === tabId)) {
    bounce.abort = true;
    bounceStatus('auto-bounce stopped: chat tab closed', 'error');
    stopKeepalive();
  }
  scheduleTargetsRefresh();
});
