/* global chrome */
'use strict';
// AX-tree reply extraction via the Chrome DevTools Protocol.
// Runs in the BACKGROUND service worker (chrome.debugger is not
// exposed to content scripts). Loaded by background.js via
// importScripts — exposes globalThis.AICONT_AX.
//
// Inspired by chrome-devtools-mcp's snapshot -> uid -> act model:
// we take one Accessibility.getFullAXTree snapshot, normalize it,
// filter to message-content nodes, and pick the LAST candidate.
// Refs are never reused across calls — every extraction is a fresh
// snapshot, so there is no stale-ref problem by construction.
//
// The debugger attach shows Chrome's "is debugging this tab" banner;
// we detach in a finally block so it never stays on. AX extraction is
// opt-in per site (selectors.json "use_ax_tree") for that reason.

const AX_CMD_TIMEOUT_MS = 5000;
const AX_MAX_DEPTH = 64;
const AX_MAX_NODES = 20000;
const AX_CONTAINER_MAX_NODES = 60000;

const AX_DEFAULTS = {
  ax_message_roles: ['paragraph', 'StaticText', 'text', 'div'],
  ax_ignore_roles: ['button', 'toolbar', 'banner', 'navigation',
                    'complementary', 'alert', 'Iframe'],
  ax_ignore_names: ['stop generating', 'stop', 'copy', 'regenerate',
                    'share', 'good response', 'read aloud',
                    'thumbs up', 'thumbs down', 'edit', 'timestamp'],
  ax_container_hint: '',
  ax_min_chars: 20,
};

const AX_MARKERS = [
  'let me think', 'i need to think', 'thinking...', 'analyzing',
  'calling tool', 'tool call', 'running ', 'chain-of-thought',
  'reasoning:', 'step-by-step thinking',
];

function axNormList(v, fallback) {
  return Array.isArray(v) && v.length ? v : fallback;
}

function axSpec(spec) {
  const s = spec || {};
  return {
    messageRoles: new Set(
      axNormList(s.ax_message_roles, AX_DEFAULTS.ax_message_roles)
        .map((r) => String(r).toLowerCase())),
    ignoreRoles: new Set(
      axNormList(s.ax_ignore_roles, AX_DEFAULTS.ax_ignore_roles)
        .map((r) => String(r).toLowerCase())),
    ignoreNames: axNormList(s.ax_ignore_names, AX_DEFAULTS.ax_ignore_names)
      .map((n) => String(n).toLowerCase()),
    containerHint: typeof s.ax_container_hint === 'string'
      ? s.ax_container_hint : '',
    minChars: Number.isFinite(s.ax_min_chars) ? s.ax_min_chars
      : AX_DEFAULTS.ax_min_chars,
  };
}

function axNodeText(node) {
  const parts = [];
  const name = node && node.name && node.name.value;
  const value = node && node.value && node.value.value;
  const desc = node && node.description && node.description.value;
  for (const p of [name, value, desc]) {
    if (typeof p === 'string' && p.trim()) parts.push(p);
  }
  return parts.join('\n').trim();
}

// Order nodes by tree position: walk childIds from the root so "last"
// means document order, not whatever order CDP happened to emit.
function axOrdered(nodes) {
  const byId = new Map();
  let root = null;
  for (const n of nodes) {
    byId.set(n.nodeId, n);
    if (n.parentId === -1) root = n; // parentId -1 marks the AX root
  }
  if (!root) {
    // Fallback: first node with no known parent.
    const childIds = new Set();
    for (const n of nodes) for (const c of n.childIds || []) childIds.add(c);
    root = nodes.find((n) => !childIds.has(n.nodeId)) || nodes[0];
  }
  const out = [];
  const stack = [root];
  let guard = 0;
  while (stack.length && guard++ < AX_MAX_NODES) {
    const n = stack.pop();
    if (!n) continue;
    out.push(n);
    const kids = (n.childIds || []).slice().reverse();
    for (const k of kids) {
      const c = byId.get(k);
      if (c) stack.push(c);
    }
  }
  // Any nodes unreachable from the root (detached/ignored subtrees)
  // still get considered, appended in CDP order.
  if (out.length < nodes.length) {
    const seen = new Set(out.map((n) => n.nodeId));
    for (const n of nodes) if (!seen.has(n.nodeId)) out.push(n);
  }
  return out;
}

async function axSend(tabId, method, params) {
  const p = chrome.debugger.sendCommand({ tabId }, method, params || {});
  let timer;
  const timeout = new Promise((_, rej) => {
    timer = setTimeout(() => rej(new Error('cdp_timeout')), AX_CMD_TIMEOUT_MS);
  });
  try {
    return await Promise.race([p, timeout]);
  } finally {
    clearTimeout(timer);
  }
}

// Best-effort: restrict candidates to AX nodes whose backendDOMNodeId
// sits inside the element matching spec.ax_container_hint. DOM.getDocument
// with depth:-1 returns the whole tree in one call, so containment is a
// single in-memory walk — no per-node CDP round-trips.
// Returns {set: Set|null, note: string|null} — null set means "unscoped".
async function axContainerBackendIds(tabId, hint) {
  try {
    const doc = await axSend(tabId, 'DOM.getDocument',
      { depth: -1, pierce: true });
    const root = doc && doc.root;
    if (!root) return { set: null, note: 'container_scope_unavailable' };
    const q = await axSend(tabId, 'DOM.querySelector',
      { nodeId: root.nodeId, selector: hint });
    if (!q || !q.nodeId) return { set: null, note: 'container_not_found' };

    // Index every node by nodeId, then find the container and collect
    // backendNodeIds of its whole subtree.
    const byId = new Map();
    const stack = [root];
    let scanned = 0;
    while (stack.length && scanned < AX_CONTAINER_MAX_NODES) {
      const n = stack.pop();
      scanned++;
      byId.set(n.nodeId, n);
      for (const c of n.children || []) stack.push(c);
      for (const c of n.contentDocument ? [n.contentDocument] : []) stack.push(c);
      for (const s of n.shadowRoots || []) stack.push(s);
      if (n.templateContent) stack.push(n.templateContent);
      if (n.pseudoElements) for (const p of n.pseudoElements) stack.push(p);
    }
    const container = byId.get(q.nodeId);
    if (!container) return { set: null, note: 'container_scope_unavailable' };

    const wanted = new Set();
    const walk = [container];
    let seen = 0;
    while (walk.length && seen < AX_CONTAINER_MAX_NODES) {
      const n = walk.pop();
      seen++;
      if (n.backendNodeId) wanted.add(n.backendNodeId);
      for (const c of n.children || []) walk.push(c);
      for (const c of n.contentDocument ? [n.contentDocument] : []) walk.push(c);
      for (const s of n.shadowRoots || []) walk.push(s);
      if (n.templateContent) walk.push(n.templateContent);
      if (n.pseudoElements) for (const p of n.pseudoElements) walk.push(p);
    }
    if (!wanted.size) return { set: null, note: 'container_scope_unavailable' };
    return { set: wanted, note: null };
  } catch (e) {
    return { set: null, note: 'container_scope_unavailable' };
  }
}

// spec comes from the content script's merged selectors.json entry.
// Returns {ok:true,text,candidates,filtered,note} or
// {ok:false,error:'ax_unavailable'|'ax_ambiguous',...}.
async function axExtract(tabId, spec) {
  const cfg = axSpec(spec);
  let attached = false;
  try {
    await chrome.debugger.attach({ tabId }, '1.3');
    attached = true;
    await axSend(tabId, 'Accessibility.enable');
    const tree = await axSend(tabId, 'Accessibility.getFullAXTree');
    const nodes = (tree && tree.nodes) || [];
    if (!nodes.length) {
      return { ok: false, error: 'ax_ambiguous', candidates: 0,
               filtered: [], note: 'empty_ax_tree' };
    }

    // Optional container scoping (best-effort).
    let scope = { set: null, note: null };
    if (cfg.containerHint) {
      scope = await axContainerBackendIds(tabId, cfg.containerHint);
    }

    const ordered = axOrdered(nodes);
    const candidates = [];
    const filtered = [];
    for (const n of ordered) {
      if (n.ignored) continue;
      const role = String((n.role && n.role.value) || '').toLowerCase();
      const hay = ((n.name && n.name.value) || '') + ' ' +
                  ((n.className && n.className.value) || '');
      if (cfg.ignoreRoles.has(role)) {
        filtered.push({ role, reason: 'ignore_role' });
        continue;
      }
      const lname = String((n.name && n.name.value) || '').toLowerCase();
      if (cfg.ignoreNames.some((p) => lname.includes(p))) {
        filtered.push({ role, reason: 'ignore_name' });
        continue;
      }
      if (scope.set) {
        if (!n.backendDOMNodeId || !scope.set.has(n.backendDOMNodeId)) {
          filtered.push({ role, reason: 'outside_container' });
          continue;
        }
      }
      if (!cfg.messageRoles.has(role)) {
        filtered.push({ role, reason: 'not_message_role' });
        continue;
      }
      const text = axNodeText(n);
      if (!text) continue;
      candidates.push({ role, name: lname.slice(0, 80), text });
    }

    if (!candidates.length) {
      return { ok: false, error: 'ax_ambiguous', candidates: 0,
               filtered: filtered.slice(0, 40),
               note: scope.note || null };
    }

    // The last candidate in tree order is the newest message. If the
    // two newest are identical we cannot tell which is the reply —
    // refuse rather than guess (self-healing error, per
    // chrome-devtools-mcp).
    const last = candidates[candidates.length - 1];
    const prev = candidates[candidates.length - 2];
    if (prev && prev.text === last.text && prev.role === last.role) {
      return { ok: false, error: 'ax_ambiguous',
               candidates: candidates.length,
               filtered: filtered.slice(0, 40),
               note: 'duplicate_last_candidates' };
    }

    const lower = last.text.toLowerCase();
    if (last.text.length < cfg.minChars ||
        AX_MARKERS.some((m) => lower.includes(m))) {
      return { ok: false, error: 'ax_ambiguous',
               candidates: candidates.length,
               filtered: filtered.slice(0, 40),
               note: last.text.length < cfg.minChars
                 ? 'too_short' : 'intermediate_marker',
               preview: last.text.slice(0, 80) };
    }

    return {
      ok: true,
      text: last.text,
      candidates: candidates.length,
      filtered: filtered.slice(0, 40),
      picked: { role: last.role, preview: last.text.slice(0, 80) },
      note: scope.note || null,
    };
  } catch (e) {
    const msg = String(e && e.message ? e.message : e);
    if (/debugger|attach/i.test(msg)) {
      return { ok: false, error: 'ax_unavailable',
               detail: 'debugger_attach_denied' };
    }
    return { ok: false, error: 'ax_unavailable', detail: msg.slice(0, 120) };
  } finally {
    if (attached) {
      try { await chrome.debugger.detach({ tabId }); } catch (e) { /* gone */ }
    }
  }
}

globalThis.AICONT_AX = { extract: axExtract };
