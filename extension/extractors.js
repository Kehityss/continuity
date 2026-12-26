/* global AICONT_SITE */
'use strict';

// Per-site extraction registry. Extractors query the live document or a test
// snapshot and only modify a clone of the selected answer,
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
    if (!el || el.closest('aside,nav,[role="navigation"],[role="complementary"],[hidden],[inert],[aria-hidden="true"]')) return false;
    if (el.ownerDocument.defaultView && (getComputedStyle(el).visibility === 'hidden' ||
        (!el.getClientRects().length && getComputedStyle(el).display !== 'contents'))) return false;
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
    if (/^(?:Tip:|Thinking\.\.\.|Running command|Calling tool|Reasoning:|Tool output:|<think>|Devin is awaiting instructions)/im.test(clean) || clean.length < MIN_TEXT) {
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
    if (el.ownerDocument.defaultView) {
      const originals = el.querySelectorAll('*');
      const copies = clone.querySelectorAll('*');
      originals.forEach((node, i) => {
        const style = getComputedStyle(node);
        if (style.display === 'none' || style.visibility === 'hidden') copies[i].remove();
      });
    }
    currentIgnores = noiseOf(spec).concat([
      '.sr-only, button, [role=button], [role=toolbar], [role=log], [role=status], aside, nav, pre, code-block, script, style, svg',
      '[hidden], [inert], [aria-hidden=true], [style*="display: none"], [style*="display:none"]',
      'model-thoughts, .ds-think-content, .ds-markdown-thinking, [data-role=tool], [data-role=reasoning], [data-role=thinking]',
      '[data-testid*="tool-call"], [data-testid*="reasoning"], [data-testid*="thought"], [class*="thought" i], .tool-output, .execution-log, .thinking, .reasoning, .file-diff'
    ]);
    for (const sel of extraRemovals || []) {
      for (const n of queryAll(clone, sel)) n.remove();
    }
    for (const ns of currentIgnores) {
      for (const n of queryAll(clone, ns)) n.remove();
    }
    return serialize(clone)
      .replace(/^```[^\n]*\n[\s\S]*?^```\s*$/gm, '')
      .replace(/^(?:\[(?:DEBUG|TRACE|INFO|WARN|ERROR)\]|PS [A-Z]:\\|diff --git |@@ ).*$/gmi, '').trim();
  }

  function last(root, selector) {
    return Array.from(root.querySelectorAll(selector)).filter(visibleish).at(-1);
  }

  // Resolve the newest turn first. A newer prompt, blank answer, or tool-only
  // turn must never cause a search backwards through older messages.
  function answer(el, spec, label) {
    if (!el || el.closest('[aria-busy=true],[data-streaming=true],[data-state=streaming]') ||
        el.querySelector('[aria-busy=true],[data-streaming=true],[data-state=streaming]')) return finish('');
    return finish(cleanClone(el, spec, ['[data-conversation-role]', 'user-query']), [label]);
  }

  function chatgpt(doc, spec) {
    const el = last(doc, '[data-turn-key],[data-message-author-role]');
    if (!el || !(el.matches('[data-message-author-role=assistant]') ||
        el.querySelector('[data-conversation-role=assistant]'))) return finish('');
    return answer(el, spec, 'assistant');
  }

  function gemini(doc, spec) {
    const el = last(doc, 'model-response,user-query,[data-test-id=model-response],[data-test-id=user-query],.model-response-text');
    if (!el || el.matches('user-query,[data-test-id=user-query]')) return finish('');
    return answer(el, spec, 'model-response');
  }

  function deepseek(doc, spec) {
    const el = last(doc, '.ds-message');
    if (!el || el.matches('.d29f3d7d,[data-role=user]')) return finish('');
    const main = last(el, '.ds-assistant-message-main-content') ||
      Array.from(el.querySelectorAll('.ds-markdown')).filter(n => visibleish(n) &&
        !n.closest('.ds-think-content,.ds-markdown-thinking,[data-role=reasoning]')).at(-1);
    if (el.closest('.ds-virtual-list-visible-items') &&
        !(el.nextElementSibling?.querySelectorAll('.ds-button').length >= 3)) return finish('');
    return answer(main, spec, 'ds-message');
  }

  function devin(doc, spec) {
    const el = last(doc, '[data-message-author],[data-message-author-role],[data-role=assistant],[data-role=user],[data-slot=message]');
    if (!el || el.matches('[data-role=user],[data-message-author=user],[data-message-author-role=user]') ||
        !el.closest('[data-message-author=devin],[data-message-author=assistant],[data-role=assistant],[data-message-author-role=assistant]')) return finish('');
    return answer(last(el, '.prose-main') || el, spec, 'devin');
  }

  function claude(doc, spec) {
    const el = last(doc, '[data-testid="user-message"],.font-claude-response,.font-claude-message');
    if (!el || el.matches('[data-testid="user-message"]')) return finish('');
    if (el.closest('[data-is-streaming=true]')) return finish('');
    return answer(el, spec, 'claude');
  }

  window.AIContExtractors = {
    version: 1,
    chatgpt,
    gemini,
    deepseek,
    devin,
    claude,
  };
})();
