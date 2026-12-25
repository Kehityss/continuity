/* global AICONT_SITE */
'use strict';
// Per-site extractor registry — the Obsidian Clipper _conversation.ts
// pattern: an ordered list of (hostPattern, extractorFn) pairs plus a
// shared conversation helper. Extractor functions receive a DOMParser
// SNAPSHOT clone, never the live document (Clipper PR #773: live-DOM
// traversal can mutate shadow roots on some pages).
//
// Loaded as a content script before content-common.js on the three
// relay origins. Exposes window.AICONT_EXTRACT.

(function () {
  const SKIP_TAGS = new Set(['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE',
                             'SVG', 'PATH', 'CANVAS', 'IFRAME']);
  const STRICT_IGNORE = [
    'think', 'reason', 'chain-of-thought', 'cot-', 'tool', 'execut',
    'trace', 'spinner', 'copied', 'timestamp', 'you said',
    'assistant said', 'regenerate', 'thumb', 'citation', 'source',
    'draft', 'sidebar', 'tip', 'analyzing', 'stop generating',
  ];
  const INTERMEDIATE = [
    'let me think', 'i need to think', 'thinking...', 'analyzing',
    'calling tool', 'tool call', 'running ', 'chain-of-thought',
    'reasoning:', 'step-by-step thinking',
  ];

  function words(s) {
    return (String(s).match(/\S+/g) || []).length;
  }

  function matchesAny(list, hay) {
    hay = String(hay || '').toLowerCase();
    return list.some((p) => hay.includes(String(p).toLowerCase()));
  }

  // Serialize a node to plain text that keeps code blocks and tables
  // readable: <pre>/<code> keep their text verbatim, <br> and block
  // boundaries become newlines, table cells become tabs.
  function serialize(node, doc, aggressive) {
    const out = [];
    const walk = (el) => {
      for (const child of el.childNodes) {
        if (child.nodeType === 3) { // text
          out.push(child.nodeValue);
          continue;
        }
        if (child.nodeType !== 1) continue;
        const tag = child.tagName;
        if (SKIP_TAGS.has(tag)) continue;
        const cls = String(child.className || '').toLowerCase();
        const id = String(child.id || '').toLowerCase();
        const hay = cls + ' ' + id + ' ' + String(child.getAttribute('data-testid') || '');
        // Noise selectors from settings apply to the snapshot too.
        if (currentIgnores.some((sel) => {
          try { return child.matches(sel); } catch { return false; }
        })) continue;
        // Aggressive class/id ignores are skipped on the relaxed pass.
        if (aggressive && STRICT_IGNORE.some((p) => hay.includes(p))) continue;
        if (tag === 'BR') { out.push('\n'); continue; }
        if (tag === 'PRE' || tag === 'CODE') {
          out.push('\n', child.textContent || '', '\n');
          continue;
        }
        if (tag === 'TD' || tag === 'TH') { walk(child); out.push('\t'); continue; }
        if (tag === 'TR') { out.push('\n'); walk(child); out.push('\n'); continue; }
        const block = /^(P|DIV|LI|UL|OL|H[1-6]|BLOCKQUOTE|SECTION|ARTICLE|HEADER|FOOTER|FIGCAPTION|DETAILS|SUMMARY)$/.test(tag);
        if (block) out.push('\n');
        walk(child);
        if (block) out.push('\n');
      }
    };
    walk(node);
    return out.join('')
      .replace(/\u00a0/g, ' ')
      .replace(/[ \t]+\n/g, '\n')
      .replace(/\n{3,}/g, '\n\n')
      .trim();
  }

  // Shared conversation base (Clipper _conversation.ts analogue):
  // locate the last assistant turn inside the snapshot, strip noise,
  // serialize, gate on confidence. `spec` is the site's merged
  // selectors.json entry; `strict` toggles the relaxed retry.
  let currentIgnores = [];
  function conversationExtractor(siteKey) {
    return function (pageDoc, spec, opts) {
      const s = spec || {};
      const relaxed = !!(opts && opts.relaxed);
      // Relaxed pass keeps only structural noise (buttons/svgs), drops
      // the aggressive class-name ignores so borderline replies extract.
      currentIgnores = (s.noise_selectors || []).concat(
        relaxed ? [] : STRICT_IGNORE.map((p) => `[class*='${p}' i]`));
      const sel = s.last_assistant_message;
      if (!sel) return { text: '', confidence: 'none', filtered: [] };
      let els;
      try {
        els = Array.from(pageDoc.querySelectorAll(sel));
      } catch (e) {
        return { text: '', confidence: 'none', filtered: ['bad_selector'] };
      }
      if (!els.length) return { text: '', confidence: 'none', filtered: [] };
      const el = els[els.length - 1];
      const filtered = [];
      const before = serialize(el, pageDoc, !relaxed);
      const lower = before.toLowerCase();
      if (INTERMEDIATE.some((m) => lower.includes(m))) {
        return { text: '', confidence: 'none',
                 filtered: ['intermediate_marker'] };
      }
      const text = before;
      if (!text || words(text) < 3) {
        return { text: '', confidence: 'none', filtered: ['too_short'] };
      }
      return {
        text,
        confidence: words(text) >= 50 ? 'high' : 'low',
        filtered,
        words: words(text),
      };
    };
  }
  // Ordered registry: first host match wins. DeepSeek/Devin/Gemini use
  // the shared conversation base with their own selector spec — a UI
  // change is a selectors.json edit, not a code change.
  const EXTRACTORS = [
    { host: /^app\.devin\.ai$/, key: 'devin',
      fn: conversationExtractor('devin') },
    { host: /^chat\.deepseek\.com$/, key: 'deepseek',
      fn: conversationExtractor('deepseek') },
    { host: /^gemini\.google\.com$/, key: 'gemini',
      fn: conversationExtractor('gemini') },
  ];

  function snapshot() {
    // DOMParser clone — NEVER the live document (shadow-root mutation).
    try {
      return new DOMParser().parseFromString(
        document.documentElement.outerHTML, 'text/html');
    } catch (e) {
      return null;
    }
  }

  // run(hostname, spec) -> {text, confidence, filtered, relaxed, source}
  // or null when no registry entry matches.
  function run(hostname, spec) {
    const entry = EXTRACTORS.find((e) => e.host.test(hostname));
    if (!entry) return null;
    const doc = snapshot();
    if (!doc) return { text: '', confidence: 'none',
                       filtered: ['snapshot_failed'], relaxed: false,
                       source: entry.key };
    let res = entry.fn(doc, spec, { relaxed: false });
    let relaxed = false;
    // Progressive relaxation: strict pass under 50 words -> retry once
    // with relaxed ignores, and say so in the result.
    if (res && res.text && (res.words || words(res.text)) < 50) {
      const res2 = entry.fn(doc, spec, { relaxed: true });
      if (res2 && res2.text && words(res2.text) > words(res.text || '')) {
        res = res2;
        relaxed = true;
      }
    }
    if (!res || !res.text) {
      return { text: '', confidence: 'none',
               filtered: (res && res.filtered) || [], relaxed,
               source: entry.key };
    }
    return { text: res.text, confidence: res.confidence || 'low',
             filtered: res.filtered || [], relaxed, source: entry.key,
             words: res.words || words(res.text) };
  }

  window.AICONT_EXTRACT = { run, EXTRACTORS };
})();
