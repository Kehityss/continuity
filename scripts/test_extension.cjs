// Run with Node and Playwright Chromium. Only synthetic, intercepted pages are used.
const {chromium}=require('playwright'),path=require('path'),assert=require('node:assert/strict'),fs=require('node:fs');

// ---------- static spec checks (7.1-7.6, 7.8-source) ----------
const dir=path.resolve(process.argv[2] || 'extension');
const rd=f=>fs.readFileSync(path.join(dir,f),'utf8');
{
  const manifest=JSON.parse(rd('manifest.json'));
  assert.equal(manifest.version,'0.6.6','manifest version');
  for(const p of ['scripting','clipboardWrite']) assert.ok(manifest.permissions.includes(p),'perm '+p);
  for(const h of ['https://chatgpt.com/*','https://chat.openai.com/*','https://gemini.google.com/*','https://chat.deepseek.com/*','https://app.devin.ai/*','https://claude.ai/*'])
    assert.ok(manifest.host_permissions.includes(h),'host '+h);
  const cg=manifest.content_scripts.find(cs=>cs.matches.some(m=>m.includes('chatgpt')));
  assert.deepEqual(cg.js,['content-chatgpt.js','extractors.js','content-common.js']);
  for(const s of ['devin','deepseek','gemini','claude']){
    const cs=manifest.content_scripts.find(c=>c.matches.some(m=>m.includes(s==='devin'?'app.devin.ai':s==='deepseek'?'chat.deepseek':s==='claude'?'claude.ai':'gemini.google')));
    assert.deepEqual(cs.js,[`content-${s}.js`,'extractors.js','content-common.js'],s+' script order');
  }

  const sel=JSON.parse(rd('selectors.json'));
  for(const s of ['chatgpt','gemini','deepseek','devin','claude']) assert.ok(sel[s],s+' exists');
  for(const s of Object.keys(sel)) for(const k of ['input_box','send_button','last_assistant_message','stop_generating','noise_selectors'])
    assert.ok(Array.isArray(sel[s][k]),s+'.'+k+' is array');
  assert.ok(sel.chatgpt.input_box.some(x=>x.includes('prompt-textarea')),'chatgpt legacy');
  assert.ok(sel.chatgpt.input_box.some(x=>x.includes('ProseMirror')),'chatgpt redesign');
  assert.ok(!sel.gemini.send_button[0].includes('data-test-id'),'gemini first send is inner button');

  const popup=rd('popup.html');
  assert.ok(popup.includes('v0.6.5')||popup.includes('version-badge'),'version badge');
  for(const t of ['Copy','Check this tab','Export','Import']) assert.ok(popup.toLowerCase().includes(t.toLowerCase()),'popup has '+t);
  assert.ok(!/class="chatgpt-site-row"[^>]*class="chat"|class="chat"[^>]*chatgpt/.test(popup),'chatgpt row not .chat in html');

  assert.equal(rd('content-chatgpt.js').trim(),"window.AICONT_SITE = 'chatgpt';");

  const bg=rd('background.js');
  for(const t of ['ensureContentScript','chrome.scripting.executeScript','chrome.scripting.insertCSS','aicont-ping']) assert.ok(bg.includes(t),'bg '+t);
  assert.ok(!bg.includes('Check both chats before trying again.'),'bg no generic sentence');

  const cc=rd('content-common.js');
  for(const t of ['pasteProseMirror','pasteQuill','setNativeValue','normalizeClickable','friendlyError','aicont-ping']) assert.ok(cc.includes(t),'cc '+t);
  assert.ok(!cc.includes('Check both chats before trying again.'),'cc no generic sentence');

  const ex=rd('extractors.js');
  assert.ok(!ex.includes('innerText'),'extractors no innerText');
  assert.ok(!cc.includes('body.innerText'),'cc no body.innerText');
  assert.ok(cc.includes('pasteQuill')&&cc.includes("SITE === 'gemini'"),'gemini quill path');
  assert.ok(cc.includes('setNativeValue')&&cc.includes("SITE === 'deepseek'"),'deepseek native path');
  console.log('static spec checks passed');
}

(async()=>{
const ctx=await chromium.launchPersistentContext('',{channel:'chromium',headless:true,args:['--disable-background-timer-throttling','--disable-renderer-backgrounding','--disable-extensions-except='+dir,'--load-extension='+dir],viewport:{width:800,height:720}});
try{
ctx.setDefaultTimeout(10000);
const worker=ctx.serviceWorkers()[0]||await ctx.waitForEvent('serviceworker');
const base=worker.url().replace('background.js','');
const fixture=`<html><body>
<div data-slot="message" data-message-author="devin">DEVIN_MSG: The two recovery tests passed. Your changes are ready for a second review.</div>
<model-response>GEMINI_MSG: The two recovery tests passed. Your changes are ready for a second review.</model-response>
<div class="ds-message"><div class="ds-markdown">DEEPSEEK_MSG: The two recovery tests passed. Your changes are ready for a second review.</div></div>
<div data-turn-key="t1"><h4 data-conversation-role="assistant">ChatGPT</h4><div class="markdown prose">CHATGPT_MSG: The two recovery tests passed. Your changes are ready for a second review.</div></div>
<div id="prompt-textarea" contenteditable="true" role="textbox"></div>
<form><div class="ProseMirror" contenteditable="true" role="textbox"></div></form>
<div class="ql-editor" contenteditable="true"></div>
<textarea id="chat-input" placeholder="Ask DeepSeek"></textarea>
<button type="submit" data-testid="send-button" class="mat-mdc-icon-button ds-button--primary" aria-label="Send message"
 onclick="var s=document.querySelector('.ql-editor')?.textContent||document.querySelector('#chat-input')?.value||document.querySelector('#prompt-textarea')?.textContent||'';this.dataset.sent=s;var echo='ECHO_REPLY: '+s;document.querySelector('.ds-markdown').textContent=echo;document.querySelector('model-response').textContent=echo;document.querySelector('[data-slot=message]').textContent=echo;var pm=document.querySelector('[data-turn-key] .markdown');if(pm)pm.textContent=echo;">Send</button>
</body></html>`;
await ctx.route(/^https?:/,route=>route.fulfill({contentType:'text/html',body:fixture}));
const popup=ctx.pages()[0];
const errors=[];
ctx.on('page',page=>page.on('pageerror',e=>errors.push(e.message)));
popup.on('pageerror',e=>errors.push(e.message));
await popup.goto(base+'popup.html');
await popup.locator('.chat').first().waitFor();

const chat=async host=>{
 const p=await ctx.newPage();await p.goto('https://'+host+'/');await p.locator('#aicont-relay').waitFor();return p;
};
const target=await chat('gemini.google.com');
const other=await chat('chat.deepseek.com');
const source=await chat('app.devin.ai');
await source.bringToFront();
await popup.reload();
await popup.locator('#send:enabled').waitFor();

assert.equal(await popup.locator('#preview').innerText(), 'DEVIN_MSG: The two recovery tests passed. Your changes are ready for a second review.');
assert.equal(await popup.locator('.chat').count(),3);
assert.equal(await popup.locator('.chatgpt-site-row').count(),0);
assert.equal(await popup.locator('textarea:visible').count(),0);
await popup.click('#settings');
await popup.locator('summary').first().click();
await popup.click('#test-selectors');
await popup.locator('#selftest-results .row-line').first().waitFor();
await popup.locator('summary').first().click();
await popup.click('#overlay-deepseek');await popup.fill('#ab-rounds','2');await popup.click('#save');
await other.locator('#aicont-relay').waitFor({state:'detached'});
assert.equal(await worker.evaluate(async()=> (await chrome.storage.local.get('auto_bounce_rounds')).auto_bounce_rounds),2);
console.log('settings persisted');
const pick=async()=>popup.click('[data-site=gemini]');
await pick();
await source.locator('[data-slot=message]').evaluate(el=>el.textContent='Updated reply: The two recovery tests passed. Your changes are ready.');
await popup.click('#send');await popup.locator('#notice').filter({hasText:'changed'}).waitFor();
assert.equal(await target.locator('.ql-editor').textContent(),'');
await popup.click('#refresh');await popup.locator('#send:enabled').waitFor();await pick();
await target.fill('.ql-editor','keep my draft');await popup.click('#send');
await popup.locator('#notice').filter({hasText:'draft'}).waitFor();
assert.equal(await target.locator('.ql-editor').textContent(),'keep my draft');
await target.fill('.ql-editor','');await popup.click('#refresh');await popup.locator('#send:enabled').waitFor();await pick();
await popup.click('#send');await target.locator('[data-sent="Updated reply: The two recovery tests passed. Your changes are ready."]').waitFor();
console.log('stale preview, draft and send passed');
await source.click('[title="Minimize"]');await source.click('[title="Expand"]');
await source.selectOption('.aicont-target','deepseek');
const confirmation=source.waitForEvent('dialog').then(async dialog=>{await dialog.dismiss();return dialog.message()});
await source.click('.aicont-bounce-btn');assert.match(await confirmation,/4 messages/);await source.click('.aicont-btn');
await other.locator('[data-sent="Updated reply: The two recovery tests passed. Your changes are ready."]').waitFor();
await other.fill('textarea','');
// A selection beats the final response. A real browser copy survives deselection.
await source.bringToFront();
await source.fill('textarea','explicit selection');
await source.locator('textarea').selectText();
await source.click('.aicont-btn');
await other.locator('[data-sent="explicit selection"]').waitFor();
await other.fill('textarea','');
await source.bringToFront();
await source.locator('.aicont-btn:enabled').waitFor();
await source.fill('textarea','fresh copy');
await source.evaluate(()=>document.addEventListener('copy',e=>{document.body.dataset.copySeen=String(e.isTrusted);},{once:true}));
await source.locator('textarea').selectText();
await source.locator('textarea').press('Control+c');
assert.equal(await source.locator('body').getAttribute('data-copy-seen'),'true');
await source.fill('textarea','');
await source.click('.aicont-btn');
await other.locator('[data-sent="fresh copy"]').waitFor();
await other.fill('textarea','');
console.log('highlight and fresh copy passed');
await source.locator('[data-slot=message]').evaluate(el=>{
  el.textContent='Hello\n'.repeat(20000)+'END';
});
await source.click('.aicont-btn');
await other.locator('[data-sent$="END"]').waitFor();
assert.equal(await other.locator('[data-sent]').getAttribute('data-sent'),'Hello\n'.repeat(20000)+'END');
await other.fill('textarea','');
await other.locator('textarea').evaluate(el=>{
  el.addEventListener('input',()=>{el.value=el.value.slice(0,1000);},{once:true});
});
await source.click('.aicont-btn');
await source.locator('.aicont-status').filter({hasText:'Nothing sent'}).waitFor();
assert.equal(await other.locator('[data-sent]').getAttribute('data-sent'),'Hello\n'.repeat(20000)+'END');
console.log('long message and incomplete paste checks passed');

// ---------- 7.8 extraction checks (in-page, DOMParser snapshots) ----------
// Content scripts run in an isolated world — load extractors.js into a
// plain page's main world to exercise the registry directly.
const extPage=await ctx.newPage();
await extPage.goto('about:blank');
await extPage.addScriptTag({path:path.join(dir,'extractors.js')});
const extResults=await extPage.evaluate(()=>{
  const out={};
  const doc=(h)=>new DOMParser().parseFromString(h,'text/html');
  const long='This is a sufficiently long assistant reply for extraction tests.';
  // ChatGPT doubled thread: same data-turn-key rendered twice must not duplicate.
  const doubled=`<div data-turn-key="k1"><h4 data-conversation-role="assistant">A</h4><div class="markdown prose">${long} FIRST</div></div>
    <div data-turn-key="k1"><h4 data-conversation-role="assistant">A</h4><div class="markdown prose">${long} FIRST</div></div>
    <div data-turn-key="k2"><h4 data-conversation-role="assistant">A</h4><div class="markdown prose">${long} SECOND</div></div>`;
  const r1=window.AIContExtractors.chatgpt(doc(doubled),{});
  out.chatgpt_dedupe={ok:r1.ok,count:(r1.text||'').split('SECOND').length-1,hasFirst:(r1.text||'').includes('FIRST')};
  // Gemini extractor picks model-response.
  const r2=window.AIContExtractors.gemini(doc(`<model-response>${long} GEMINI</model-response>`),{});
  out.gemini={ok:r2.ok,has:!!(r2.text||'').includes('GEMINI')};
  // DeepSeek strips thinking content.
  const r3=window.AIContExtractors.deepseek(doc(`<div class="ds-message"><div class="ds-markdown"><div class="ds-think-content">secret reasoning</div>${long} DS</div></div>`),{});
  out.deepseek={ok:r3.ok,has:!!(r3.text||'').includes('DS'),noThink:!(r3.text||'').includes('secret')};
  // Devin best-effort.
  const r4=window.AIContExtractors.devin(doc(`<div data-slot="thread-column"><div data-slot="message" data-message-author="devin">${long} DEVIN</div></div>`),{});
  out.devin={ok:r4.ok,has:!!(r4.text||'').includes('DEVIN')};
  // Short text -> extractor_empty.
  const r5=window.AIContExtractors.chatgpt(doc(`<div data-message-author-role="assistant">hi</div>`),{});
  out.short_empty=r5.ok===false&&r5.errorCode==='extractor_empty';
  for (const [site, first, pending] of [
    ['devin','<div data-message-author="devin">'+long+'</div>', '<div data-message-author="user">'+long+'</div>'],
    ['deepseek','<div class="ds-message"><div class="ds-markdown">'+long+'</div></div>', '<div class="ds-message">new question</div>'],
    ['gemini','<model-response>'+long+'</model-response>', '<user-query>new question</user-query>'],
    ['chatgpt','<div data-message-author-role="assistant">'+long+'</div>', '<div data-message-author-role="user">'+long+'</div>']
  ]) {
    const extract = html => window.AIContExtractors[site](doc(html), {});
    const extra = '<pre>large diff</pre><div role="log">private output</div><button>Copy</button><div class="reasoning">thought</div>';
    if (extract(first + pending).ok || extract(first.replace(long, extra)).ok ||
        extract(first.replace(long, 'Tip: Hide or show the sidebar (Ctrl B)')).ok ||
        extract(first.replace(long, long+extra)).text !== long ||
        extract('<div aria-busy="true">'+first+'</div>').ok ||
        extract('<aside>'+first+'</aside>').ok) throw new Error('unsafe turn: '+site);
  }
  return out;
});
assert.equal(extResults.chatgpt_dedupe.ok,true,'chatgpt extractor ok');
assert.equal(extResults.chatgpt_dedupe.count,1,'chatgpt turn-key dedupe');
assert.equal(extResults.chatgpt_dedupe.hasFirst,false,'chatgpt picks last turn');
assert.equal(extResults.gemini.ok&&extResults.gemini.has,true,'gemini extract');
assert.equal(extResults.deepseek.ok&&extResults.deepseek.has&&extResults.deepseek.noThink,true,'deepseek extract+strip');
assert.equal(extResults.devin.ok&&extResults.devin.has,true,'devin extract');
assert.equal(extResults.short_empty,true,'short -> extractor_empty');
console.log('extraction checks passed');

assert.deepEqual(errors,[]);console.log('minimize, auto confirmation and shortcut passed');
}finally{await ctx.close()}
})().catch(e=>{console.error(e);process.exitCode=1});
