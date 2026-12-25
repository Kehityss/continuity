/* global AICONT_SITE */
'use strict';

// Per-site extraction registry. Every extractor receives a DOMParser
// snapshot document (never the live DOM) plus that site's selector spec,
// and returns {ok:true,text,confidence,filtered} or
// {ok:false,errorCode:'extractor_empty'}.
(function () {
  const SKIP_TAGS = new Set(['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE',
                             'SVG', 'PATH', 'CANVAS', 'IFRAME']);
  const MIN_TEXT = 20;

  function words(s) {
    return (String(s).match(/\S+/g) || []).length;
  }

  function toSelectorList(sel) {
    if (Array.isArray(sel)) return sel;
    return sel ? [sel] : [];
  }

  // Snapshot documents have no layout — treat an element as visible unless
  // it is explicitly hidden.
  function visibleish(el) {
    if (!el) return false;
    if (el.hidden) return false;
    if (el.getAttribute && el.getAttribute('aria-hidden') === 'true') return false;
    if (el.closest && el.closest('[hidden], [aria-hidden="true"]')) return false;
    return true;
  }

  function splitSelectorAlternatives(sel) {
    const parts = [];
    let cur = '';
    let quote = null;
    let bracket = 0;
    let paren = 0;
    for (const ch of String(sel || '')) {
      if (quote) { cur += ch; if (ch === quote) quote = null; continue; }
      if (ch === '\'' || ch === '"') { quote = ch; cur += ch; continue; }
      if (ch === '[') { bracket += 1; cur += ch; continue; }
      if (ch === ']' && bracket > 0) { bracket -= 1; cur += ch; continue; }
      if (ch === '(') { paren += 1; cur += ch; continue; }
      if (ch === ')' && paren > 0) { paren -= 1; cur += ch; continue; }
      if (ch === ',' && bracket === 0 && paren === 0) {
        if (cur.trim()) parts.push(cur.trim());
        cur = '';
        continue;
      }
      cur += ch;
    }
    if (cur.trim()) parts.push(cur.trim());
    return parts;
  }

  // Union of matches for every selector in the list (arrays allowed).
  function queryAll(doc, sel) {
    const out = [];
    const seen = new Set();
    for (const s of toSelectorList(sel)) {
      for (const part of splitSelectorAlternatives(s)) {
        let list;
        try { list = doc.querySelectorAll(part); }
        catch (e) { continue; }
        for (const el of list) {
          if (!seen.has(el)) { seen.add(el); out.push(el); }
        }
      }
    }
    return out;
  }

  // First selector (priority order) that yields matches; returns its
  // elements in document order.
  function queryFirstGroup(doc, sel) {
    for (const s of toSelectorList(sel)) {
      for (const part of splitSelectorAlternatives(s)) {
        let list;
        try { list = Array.from(doc.querySelectorAll(part)); }
        catch (e) { continue; }
        if (list.length) return list;
      }
    }
    return [];
  }

  let currentIgnores = [];
  function serialize(node) {
    const out = [];
    const walk = (el) => {
      for (const child of el.childNodes) {
        if (child.nodeType === 3) {
          out.push(child.nodeValue);
          continue;
        }
        if (child.nodeType !== 1) continue;
        const tag = String(child.tagName || '').toUpperCase();
        if (SKIP_TAGS.has(tag)) continue;
        if (currentIgnores.length) {
          let skip = false;
          for (const sel of currentIgnores) {
            try { if (child.matches(sel)) { skip = true; break; } }
            catch (e) { /* invalid noise selector — ignore */ }
          }
          if (skip) continue;
        }
        if (tag === 'BR') { out.push('\n'); continue; }
        if (tag === 'PRE') {
          out.push('\n', child.textContent || '', '\n');
          continue;
        }
        if (tag === 'CODE') {
          out.push(child.textContent || '');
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
      .replace(/ /g, ' ')
      .replace(/[ \t]+\n/g, '\n')
      .replace(/\n{3,}/g, '\n\n')
      .trim();
  }

  function finish(text, filtered) {
    const clean = String(text || '')
      .replace(/[\u200B-\u200D\uFEFF]/g, '')
      .replace(/\r\n?/g, '\n')
      .replace(/\n{3,}/g, '\n\n')
      .trim();
    if (clean.length < MIN_TEXT) {
      return { ok: false, errorCode: 'extractor_empty', filtered: filtered || [] };
    }
    const w = words(clean);
    return {
      ok: true,
      text: clean,
      confidence: w >= 50 ? 0.9 : w >= 20 ? 0.7 : 0.5,
      filtered: filtered || [],
    };
  }

  function noiseOf(spec) {
    return toSelectorList(spec && spec.noise_selectors);
  }

  function cleanClone(el, spec, extraRemovals) {
    const clone = el.cloneNode(true);
    currentIgnores = noiseOf(spec).slice();
    for (const sel of extraRemovals || []) {
      for (const n of queryAll(clone, sel)) n.remove();
    }
    for (const ns of currentIgnores) {
      for (const n of queryAll(clone, ns)) n.remove();
    }
    return serialize(clone);
  }

  function lastVisible(els) {
    for (let i = els.length - 1; i >= 0; i--) {
      if (visibleish(els[i])) return els[i];
    }
    return els.length ? els[els.length - 1] : null;
  }

  // ---- ChatGPT: the thread can render twice; dedupe by data-turn-key.
  // Prefer a turn containing h4[data-conversation-role="assistant"]
  // (the h4 itself is a label, removed before reading). Fallback:
  // [data-message-author-role="assistant"], then spec selectors.
  function chatgpt(doc, spec) {
    const s = spec || {};
    const filtered = [];

    const turns = queryAll(doc, '[data-turn-key]');
    if (turns.length) {
      const groups = new Map();
      for (const el of turns) {
        const key = el.getAttribute('data-turn-key') || '';
        if (!groups.has(key)) groups.set(key, []);
        groups.get(key).push(el);
      }
      const keys = Array.from(groups.keys());
      const lastKey = keys[keys.length - 1];
      const group = groups.get(lastKey) || [];
      let pick = null;
      for (const el of group) {
        if (el.querySelector && el.querySelector('h4[data-conversation-role="assistant"]')) {
          pick = el;
          break;
        }
      }
      if (!pick) pick = lastVisible(group) || group[group.length - 1];
      if (pick) {
        const text = cleanClone(pick, s,
          ["h4[data-conversation-role='assistant']",
           'h4[data-conversation-role="assistant"]']);
        if (text.length >= MIN_TEXT) {
          filtered.push('data-turn-key dedupe');
          return finish(text, filtered);
        }
      }
    }

    const roleEls = queryAll(doc, "[data-message-author-role='assistant']");
    const el = lastVisible(roleEls);
    if (el) {
      const text = cleanClone(el, s);
      if (text.length >= MIN_TEXT) return finish(text, filtered);
    }

    const specEls = queryFirstGroup(doc, s.last_assistant_message);
    const specEl = lastVisible(specEls);
    if (specEl) {
      const text = cleanClone(specEl, s);
      if (text.length >= MIN_TEXT) return finish(text, filtered);
    }
    return { ok: false, errorCode: 'extractor_empty', filtered };
  }

  // ---- Gemini: last visible model-response / message-content /
  // data-test-id*="model-response" / .model-response-text.
  function gemini(doc, spec) {
    const s = spec || {};
    const sels = [
      'model-response',
      'message-content',
      '[data-test-id*=\'model-response\']',
      '.model-response-text',
    ];
    sels.push(...toSelectorList(s.last_assistant_message));
    for (const sel of sels) {
      const els = queryAll(doc, sel);
      const el = lastVisible(els);
      if (!el) continue;
      const text = cleanClone(el, s);
      if (text.length >= MIN_TEXT) return finish(text, ['gemini:' + sel]);
    }
    return { ok: false, errorCode: 'extractor_empty', filtered: [] };
  }

  // ---- DeepSeek: last .ds-message containing .ds-markdown; strip
  // thinking blocks first. Fallback: last .ds-markdown.
  function deepseek(doc, spec) {
    const s = spec || {};
    const msgs = queryAll(doc, '.ds-message');
    for (let i = msgs.length - 1; i >= 0; i--) {
      const md = msgs[i].querySelector('.ds-markdown');
      if (!md || !visibleish(md)) continue;
      const text = cleanClone(md, s,
        ['.ds-think-content', '.ds-markdown-thinking']);
      if (text.length >= MIN_TEXT) return finish(text, ['ds-message']);
    }
    const mds = queryAll(doc, '.ds-markdown');
    const el = lastVisible(mds);
    if (el) {
      const text = cleanClone(el, s,
        ['.ds-think-content', '.ds-markdown-thinking']);
      if (text.length >= MIN_TEXT) return finish(text, ['ds-markdown fallback']);
    }
    return { ok: false, errorCode: 'extractor_empty', filtered: [] };
  }

  // ---- Devin: live app.devin.ai turns plus [data-slot] fallback.
  function devin(doc, spec) {
    const s = spec || {};
    const sels = [
      "[data-message-author='devin'] .prose-main",
      "[data-message-author='devin']",
      '.prose-main',
      "[data-role='assistant']",
      '[data-slot=\'message\']',
      '[data-slot=\'thread-column\'] > *',
    ];
    sels.push(...toSelectorList(s.last_assistant_message));
    for (const sel of sels) {
      const els = queryAll(doc, sel);
      const el = lastVisible(els);
      if (!el) continue;
      const text = cleanClone(el, s);
      if (text.length >= MIN_TEXT) return finish(text, ['devin:' + sel]);
    }
    return { ok: false, errorCode: 'extractor_empty', filtered: [] };
  }

  window.AIContExtractors = {
    version: 1,
    chatgpt,
    gemini,
    deepseek,
    devin,
  };
})();
