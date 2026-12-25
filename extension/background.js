'use strict';

const SITE_PATTERNS = {
  devin: ['https://app.devin.ai/*'],
  deepseek: ['https://chat.deepseek.com/*'],
  gemini: ['https://gemini.google.com/*'],
};
const SITES = Object.keys(SITE_PATTERNS);
const LABEL = { devin: 'Devin', deepseek: 'DeepSeek', gemini: 'Gemini' };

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

    await chrome.tabs.update(target.id, {
      active: true,
      windowId: target.windowId,
    });

    const note = found.multiple
      ? ` (${found.count} ${LABEL[toSite]} tabs — used most recently active)`
      : '';
    const safeSend = (tabId, payload) =>
      chrome.tabs.sendMessage(tabId, payload).catch(() => {});
    safeSend(fromTab.id, {
      type: 'aicont-status',
      line: `sent ✓ — switched to ${LABEL[toSite]}${note}`,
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
