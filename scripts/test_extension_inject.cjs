// Simulates the v0.6.0 content-script injection path (spec 7.7) by
// evaluating background.js in a vm context with a mocked chrome API.
// No browser, no live sends.
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const assert = require('node:assert/strict');

const dir = path.resolve(process.argv[2] || 'extension');
const src = fs.readFileSync(path.join(dir, 'background.js'), 'utf8');

function makeChrome(opts = {}) {
  const calls = { sendMessage: [], executeScript: [], insertCSS: [] };
  let injected = Boolean(opts.ready);
  let pingCount = 0;
  let relayCount = 0;

  const targetTab = {
    id: 77,
    url: 'https://gemini.google.com/app',
    windowId: 1,
    discarded: false,
    status: 'complete',
  };
  const sourceTab = {
    id: 12,
    url: 'https://app.devin.ai/sessions/x',
    windowId: 1,
  };

  const chrome = {
    runtime: {
      getManifest: () => ({ version: '0.6.0' }),
      onMessage: { addListener: (fn) => { chrome._listener = fn; } },
    },
    tabs: {
      query: async ({ url }) => {
        const pats = Array.isArray(url) ? url : [url];
        const u = targetTab.url;
        if (pats.some((p) => u.startsWith(p.replace('*', '')))) return [targetTab];
        return [];
      },
      get: async (id) => (id === targetTab.id ? { ...targetTab, url:opts.moved ? targetTab.url+"/other" : targetTab.url } : { ...sourceTab, id }),
      sendMessage: async (tabId, msg) => {
        calls.sendMessage.push({ tabId, type: msg && msg.type });
        if (msg && msg.type === 'aicont-ping') {
          pingCount += 1;
          if (!injected && pingCount === 1) {
            throw new Error('Could not establish connection. Receiving end does not exist.');
          }
          if (!injected) return null;
          return { ok: true, site: 'gemini', version: '0.6.0' };
        }
        // relay/bounce-leg payloads
        relayCount += 1;
        if (opts.lostAck && msg.type==='aicont-paste') throw new Error('Message port closed.');
        if (relayCount === 1 && !injected) {
          // first real send before injection also fails
          if (!opts.failFirstSend) {
            // allow ensureContentScript path: behave like missing receiver once
          }
          throw new Error('Could not establish connection. Receiving end does not exist.');
        }
        return { ok: true, method: 'click' };
      },
      update: async () => {},
      reload: async () => {},
      onUpdated: { addListener: () => {}, removeListener: () => {} },
      onCreated: { addListener: () => {} },
      onRemoved: { addListener: () => {} },
    },
    windows: { update: async () => {} },
    scripting: {
      executeScript: async (args) => {
        calls.executeScript.push(args);
        if (opts.executeScriptThrows) {
          throw new Error('Cannot access contents of the page');
        }
        injected = true;
        return [{}];
      },
      insertCSS: async (args) => { calls.insertCSS.push(args); },
    },
    storage: {
      local: {
        get: async () => ({}),
        set: async () => {},
      },
      session: {
        get: async () => ({}),
        set: async () => {},
        remove: async () => {},
      },
    },
    alarms: {
      create: () => {},
      clear: () => {},
      onAlarm: { addListener: () => {} },
    },
    permissions: { contains: async () => true },
  };
  return { chrome, calls, targetTab, sourceTab };
}

async function runRelay(opts) {
  const { chrome, calls } = makeChrome(opts);
  const sandbox = { chrome, console, URL, setTimeout, clearTimeout };
  vm.createContext(sandbox);
  vm.runInContext(src, sandbox);
  assert.ok(chrome._listener, 'message listener registered');

  const response = await new Promise((resolve) => {
    chrome._listener(
      { type: 'aicont-relay', site: 'devin', target: 'gemini', text: 'hello there' },
      { tab: { id: 12, url: 'https://app.devin.ai/sessions/x' } },
      resolve
    );
  });
  return { response, calls };
}

(async () => {
  // Repair a missing receiver before attempting the actual submission.
  {
    const { response, calls } = await runRelay({});
    assert.equal(response.ok, true, 'relay ok after injection: ' + JSON.stringify(response));
    assert.equal(calls.executeScript.length, 1, 'executeScript called once');
    assert.equal(JSON.stringify(calls.executeScript[0].files),
      JSON.stringify(['content-gemini.js', 'extractors.js', 'content-common.js']),
      'correct files for gemini');
    assert.equal(calls.insertCSS.length, 1, 'insertCSS called');
    const pings = calls.sendMessage.filter((c) => c.type === 'aicont-ping');
    assert.ok(pings.length >= 2, 'ping before and after injection');
    assert.equal(calls.sendMessage.filter(m=>m.type==='aicont-paste').length,1);
    console.log('PASS missing receiver repaired before sending once');
  }

  // Case 2: executeScript throws -> content_script_injection_failed with detail.
  {
    const { response, calls } = await runRelay({ executeScriptThrows: true });
    assert.equal(response.ok, false);
    assert.equal(response.errorCode, 'content_script_injection_failed');
    assert.ok(response.detail && response.detail.length > 0, 'detail present');
    console.log('PASS injection failure: ' + response.errorCode + ' (' + response.detail + ')');
  }

  {
    const {response,calls}=await runRelay({ready:true,lostAck:true});
    assert.equal(response.errorCode,'delivery_unconfirmed');
    assert.equal(calls.sendMessage.filter(m=>m.type==='aicont-paste').length,1);
    assert.equal(calls.executeScript.length,0);
  }
  {
    const {response,calls}=await runRelay({ready:true,moved:true});
    assert.equal(response.errorCode,'target_changed');
    assert.equal(calls.sendMessage.filter(m=>m.type==='aicont-paste').length,0);
  }
  console.log('PASS lost acknowledgement and changed chat guards');
})().catch((e) => { console.error(e); process.exitCode = 1; });
