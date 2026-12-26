'use strict';

const $ = id => document.getElementById(id);
const sites = {
  devin: ['Devin', ['app.devin.ai'], '#194990', '#e5efff', 'M4 5h11a6 6 0 0 1 6 6v4a5 5 0 0 1-5 5H8l-5 3V9a4 4 0 0 1 1-4Zm4 5v5h2v-5Zm6 0v5h2v-5Z', false],
  deepseek: ['DeepSeek', ['chat.deepseek.com'], '#365ff2', '#edf1ff', 'M2 10q5-5 11 1 5 4 6-3l-3-3q4-1 5 2l3-1-2 5q-2 10-12 8Q3 18 2 10Zm3 1q3 6 10 5Q9 10 5 11Z', false],
  gemini: ['Gemini', ['gemini.google.com'], '#7554dc', '#f1ecff', 'M12 0Q13 11 24 12Q13 13 12 24Q11 13 0 12Q11 11 12 0Z', false],
  chatgpt: ['ChatGPT', ['chatgpt.com', 'chat.openai.com'], '#10a37f', '#e7f7f2', 'M12 2a5 5 0 0 1 4.6 3.1A5 5 0 0 1 20 12a5 5 0 0 1-3.4 4.7A5 5 0 0 1 12 22a5 5 0 0 1-4.6-3.1A5 5 0 0 1 4 12a5 5 0 0 1 3.4-4.7A5 5 0 0 1 12 2Zm0 4.5A5.5 5.5 0 1 0 17.5 12 5.5 5.5 0 0 0 12 6.5Z', true],
  claude: ['Claude', ['claude.ai'], '#c96442', '#fdf0eb', 'M12 2l2.1 6.4L20.5 10l-6.4 2.1L12 18.5l-2.1-6.4L3.5 10l6.4-2.1L12 2Z', false],
};
const keys = Object.keys(sites);
const nameOf = site => sites[site][0];
const primaryHost = site => sites[site][1][0];
const siteOf = tab => keys.find(key => sites[key][1].some(h => tab?.url?.startsWith('https://' + h + '/')));
function badge(site) {
  const [, , ink, bg, path] = sites[site];
  return `<span aria-hidden="true" class="badge" style="--ink:${ink};--bg:${bg}"><svg viewBox="0 0 24 24"><path fill-rule="evenodd" d="${path}"/></svg></span>`;
}

function notice(text, error = false) {
  $('notice').textContent = text;
  $('notice').classList.toggle('err', error);
}

let pending = false;
async function home() {
  const [tab] = await chrome.tabs.query({active:true, currentWindow:true});
  const from = siteOf(tab);
  const tabs = await chrome.tabs.query({url: keys.flatMap(k => sites[k][1].map(h => 'https://' + h + '/*'))});
  const open = site => tabs.filter(t => siteOf(t) === site).sort((a,b) => (b.lastAccessed || 0) - (a.lastAccessed || 0));
  const choices = keys.filter(k => k !== from && (!sites[k][5] || open(k).length));
  const {last_target_site:last} = await chrome.storage.local.get('last_target_site');
  let selected = choices.find(k => k === last && open(k).length) || choices.find(k => open(k).length);
  let reply;
  $('headline').textContent = from ? 'Share a reply' : 'Open a chat';
  $('hint').textContent = from ? 'Send the latest answer to another chat.' : 'Start with one assistant, then open a second chat to share replies between them.';
  $('source').hidden = $('to').hidden = !from;
  $('send').hidden = !from || !selected;
  $('send').disabled = true;
  if (from) {
    $('from').innerHTML = badge(from) + nameOf(from) + ' · Latest reply';
    try { reply = await chrome.tabs.sendMessage(tab.id, {type:'aicont-preview'}); }
    catch {
      const ens = await chrome.runtime.sendMessage({type:'aicont-ensure-tab', tabId: tab.id}).catch(() => null);
      if (ens?.ok) {
        try { reply = await chrome.tabs.sendMessage(tab.id, {type:'aicont-preview'}); } catch { /* ignore */ }
      }
    }
    $('preview').textContent = !reply ? 'Reload this chat tab to connect it.' :
      reply.preview || 'Wait for an answer, then press refresh.';
    const txt = reply?.preview || '';
    const wc = txt ? (txt.match(/\S+/g) || []).length : 0;
    $('preview-meta').textContent = txt ? `${wc}w · ${txt.length}c` : '';
    $('copy-preview').disabled = !txt;
  }
  await renderHistory();
  function choose(site) {
    selected = site;
    for (const row of $('chats').querySelectorAll('[aria-pressed]')) {
      row.setAttribute('aria-pressed', String(row.dataset.site === selected));
    }
    $('send').querySelector('span').textContent = 'Send to ' + nameOf(site);
    $('send').disabled = !reply?.preview || pending;
    notice(open(site).length > 1 ? 'Uses the most recently active ' + nameOf(site) + ' tab.' :
      'Sends one reply. Your chat history stays here.');
  }
  $('chats').replaceChildren();
  for (const site of choices) {
    const matches = open(site);
    const pick = from && matches.length;
    const row = document.createElement('button');
    row.className = site === 'chatgpt' ? 'chatgpt-site-row' : 'chat';
    row.dataset.site = site;
    const detail = !matches.length ? 'Open in a new tab' :
      matches.length === 1 ? 'Tab open' : matches.length + ' tabs open';
    row.innerHTML = badge(site) + '<span class="name">' + nameOf(site) + '<small>' + detail +
      '</small></span>' + (pick ? '<span class="tick"></span>' :
      '<span class="action">' + (matches.length ? 'Go to →' : 'Open ↗') + '</span>');
    if (pick) row.setAttribute('aria-pressed', 'false');
    row.onclick = async () => {
      if (pending) return;
      if (pick) return choose(site);
      if (matches.length) {
        await chrome.tabs.update(matches[0].id, {active:true});
        await chrome.windows.update(matches[0].windowId, {focused:true});
      } else {
        await chrome.tabs.create({url:'https://' + primaryHost(site) + '/'});
      }
    };
    $('chats').append(row);
  }
  if (from && selected) choose(selected);
  else notice(from ? 'Open a second chat, then return here.' : '');
  $('send').onclick = async () => {
    if (pending || !selected || !reply?.preview) return;
    pending = true;
    $('send').disabled = true;
    notice('Sending…');
    try {
      const result = await chrome.tabs.sendMessage(tab.id, {
        type:'aicont-share', target:selected, targetTabId:open(selected)[0].id, revision:reply.revision
      });
      notice(result?.ok ? 'Sent to ' + nameOf(selected) + '.' :
        result?.message || 'Send failed. Click Check this tab.', !result?.ok);
    } catch (e) {
      notice('Relay unavailable: reload this chat tab (' + String(e?.message || e) + ').', true);
    } finally {
      pending = false;
    }
  };
}

const fields = {
  rounds: ['auto_bounce_rounds', 3, 1],
  delay: ['auto_bounce_delay_ms', 1000, 1000],
  timeout: ['streaming_timeout_ms', 60000, 1000]
};
async function renderHistory() {
  const box = $('history-list');
  const cnt = $('history-count');
  if (!box) return;
  try {
    const { aicont_history: items = [] } = await chrome.storage.local.get('aicont_history');
    cnt.textContent = items.length ? `(${items.length})` : '';
    if (!items.length) { box.innerHTML = '<div class="history-row"><span>No transfers yet.</span></div>'; return; }
    box.replaceChildren();
    for (const h of items.slice(0, 8)) {
      const row = document.createElement('div');
      row.className = 'history-row';
      const t = new Date(h.ts).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
      const left = document.createElement('span');
      left.textContent = `${nameOf(h.from) || h.from} → ${nameOf(h.to) || h.to} (${h.mode === 'auto' ? 'Auto' : 'Manual'})`;
      const right = document.createElement('span');
      right.textContent = `${h.chars}c · ${t}`;
      row.append(left, right);
      box.append(row);
    }
  } catch { /* ignore */ }
}
function describeRounds() {
  const n = $('ab-rounds').valueAsNumber;
  $('roundHint').textContent = $('ab-rounds').checkValidity() ?
    'Up to ' + n*2 + ' messages. Starts only when you choose Auto in a chat.' :
    'Choose 1 to 10 rounds.';
}
async function init() {
  const defaults = await (await fetch(chrome.runtime.getURL('selectors.json'))).json();
  const master = $('overlay-enabled');
  master.checked = (await chrome.storage.local.get('aicont_enabled')).aicont_enabled !== false;
  master.disabled = false;
  master.onchange = async () => {
    master.disabled = true;
    try {
      await chrome.storage.local.set({aicont_enabled:master.checked});
    } catch {
      master.checked = !master.checked;
      notice('Could not save the overlay setting.', true);
    } finally {master.disabled = false;}
  };
  const stored = await chrome.storage.local.get(['aicont_selectors','aicont_overlay', ...Object.values(fields).map(f => f[0])]);
  for (const site of keys) {
    $('switches').insertAdjacentHTML('beforeend', `<label>${badge(site)}${nameOf(site)}<input type="checkbox" id="overlay-${site}"></label>`);
    $('editors').insertAdjacentHTML('beforeend', `<h2><label for="sel-${site}">${nameOf(site)}</label></h2><textarea id="sel-${site}" rows="6" spellcheck="false"></textarea><button id="reset-${site}">Reset ${nameOf(site)}</button>`);
    $('reset-'+site).onclick = () => { $('sel-'+site).value = JSON.stringify(defaults[site], null, 2); };
  }
  function fill(data) {
    for (const site of keys) {
      $('overlay-'+site).checked = data.aicont_overlay?.[site] !== false;
      $('sel-'+site).value = JSON.stringify({...defaults[site], ...data.aicont_selectors?.[site]}, null, 2);
    }
    for (const [field,[key, fallback, factor]] of Object.entries(fields)) {
      $('ab-'+field).value = (data[key] ?? fallback)/factor;
    }
    describeRounds();
  }
  fill(stored);
  $('ab-rounds').oninput = describeRounds;
  function showOptions(show) {
    $('home').hidden = show;
    $('options').hidden = !show;
    $('settings').textContent = show ? '← Back' : 'Settings';
    $('settings').setAttribute('aria-label', show ? 'Back' : 'Settings');
    $('settings').title = show ? 'Back' : 'Settings';
    window.scrollTo(0,0);
  }
  $('settings').onclick = () => showOptions($('options').hidden);
  $('reset-all').onclick = () => {
    fill({});
    $('status').textContent = 'Press Save settings to apply defaults.';
  };
  $('save').onclick = async () => {
    const changes = {aicont_overlay:{}};
    const selectors = {};
    for (const [field,[key,,factor]] of Object.entries(fields)) {
      const input = $('ab-'+field);
      if (!input.checkValidity()) {
        if (input.closest('details')) input.closest('details').open = true;
        input.reportValidity();
        return;
      }
      changes[key] = Math.round(input.valueAsNumber*factor);
    }
    for (const site of keys) {
      changes.aicont_overlay[site] = $('overlay-'+site).checked;
      try {
        const data = JSON.parse($('sel-'+site).value);
        if (!data || typeof data !== 'object' || Array.isArray(data)) throw Error();
        selectors[site] = data;
      } catch {
        $('status').textContent = 'Check the rules for ' + nameOf(site) + ' or reset them.';
        return;
      }
    }
    changes.aicont_selectors = selectors;
    try { await chrome.storage.local.set(changes); }
    catch { $('status').textContent = 'Could not save. Try again.'; return; }
    $('status').textContent = '';
    showOptions(false);
    await home();
    notice('Settings saved.');
  };
  $('test-selectors').onclick = async () => {
    const out = $('selftest-results');
    out.textContent = 'Checking…';
    try {
      const [tab] = await chrome.tabs.query({active:true,currentWindow:true});
      const res = await chrome.tabs.sendMessage(tab.id, {type:'aicont-selftest'});
      if (!res?.rows?.length) throw Error();
      out.replaceChildren();
      for (const item of res.rows) {
        const row = document.createElement('div');
        const invalid = item.error && item.error !== 'no matches';
        row.className = 'row-line ' + (invalid ? 'bad' : item.matches ? 'ok' : '');
        row.textContent = item.name.replaceAll('_',' ') + ' · ' +
          (invalid ? 'Check selector' : item.matches ? 'Found ' + item.matches : 'Not visible');
        if (item.name === 'last_assistant_message' && item.preview) {
          row.textContent += ' · ' + item.preview;
        }
        out.append(row);
      }
    } catch { out.textContent = 'Open or reload a supported chat first.'; }
  };
  $('copy-preview').onclick = async () => {
    const txt = $('preview').textContent || '';
    if (!txt) return;
    try { await navigator.clipboard.writeText(txt); notice('Copied reply to clipboard.'); }
    catch { notice('Copy failed.', true); }
  };
  const EXPORT_KEYS = ['aicont_selectors', 'aicont_overlay', 'aicont_pos',
    'last_target_site', 'auto_bounce_rounds', 'auto_bounce_delay_ms',
    'streaming_timeout_ms', 'aicont_history'];
  $('export-cfg').onclick = async () => {
    const settings = await chrome.storage.local.get(EXPORT_KEYS);
    const payload = {
      schema: 1,
      version: chrome.runtime.getManifest().version,
      exportedAt: new Date().toISOString(),
      settings,
    };
    const a = document.createElement('a');
    a.href = URL.createObjectURL(new Blob([JSON.stringify(payload, null, 2)], { type: 'application/json' }));
    a.download = 'ai-continuity-settings.json';
    a.click();
    setTimeout(() => URL.revokeObjectURL(a.href), 1000);
  };
  $('import-cfg').onclick = () => $('import-file').click();
  $('import-file').onchange = async (e) => {
    const f = e.target.files?.[0];
    if (!f) return;
    try {
      const parsed = JSON.parse(await f.text());
      let settings = null;
      if (parsed && parsed.schema === 1 && parsed.settings && typeof parsed.settings === 'object') {
        settings = parsed.settings;
      } else if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        settings = parsed; // legacy flat export
      }
      if (!settings) throw Error();
      const clean = {};
      for (const k of EXPORT_KEYS) {
        if (settings[k] !== undefined) clean[k] = settings[k];
      }
      await chrome.storage.local.set(clean);
      fill(await chrome.storage.local.get(['aicont_selectors', 'aicont_overlay', ...Object.values(fields).map(f2 => f2[0])]));
      $('status').textContent = 'Settings imported.';
      await home();
    } catch { $('status').textContent = 'Invalid settings file.'; }
    e.target.value = '';
  };
  $('history-toggle').onclick = () => {
    const list = $('history-list');
    const open = list.hidden;
    list.hidden = !open;
    $('history-toggle').setAttribute('aria-expanded', String(open));
  };
  $('refresh').onclick = () => { if (!pending) home(); };
  await home();
}
init().catch(() => notice('Reopen the extension to reconnect.', true));
