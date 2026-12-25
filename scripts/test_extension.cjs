// Run with Node and Playwright Chromium. Only synthetic, intercepted pages are used.
const {chromium}=require('playwright'),path=require('path'),assert=require('node:assert/strict');
(async()=>{
const dir=path.resolve(process.argv[2] || 'extension');
const ctx=await chromium.launchPersistentContext('',{channel:'chromium',headless:true,args:['--disable-extensions-except='+dir,'--load-extension='+dir],viewport:{width:800,height:720}});
try{
ctx.setDefaultTimeout(7000);
const worker=ctx.serviceWorkers()[0]||await ctx.waitForEvent('serviceworker');
const base=worker.url().replace('background.js','');
await ctx.route(/^https?:/,route=>route.fulfill({contentType:'text/html',body:'<div data-role="assistant">The two recovery tests passed. Your changes are ready for a second review.</div><model-response>Hello</model-response><div class="ql-editor" contenteditable="true"></div><textarea id="chat-input"></textarea><button aria-label="Send" onclick="this.dataset.sent=document.querySelector(\'.ql-editor\').textContent||document.querySelector(\'textarea\').value">Send</button>'}));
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

assert.equal(await popup.locator('#preview').innerText(), 'The two recovery tests passed. Your changes are ready for a second review.');
assert.equal(await popup.locator('.chat').count(),2);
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
await source.locator('[data-role=assistant]').evaluate(el=>el.textContent='Updated reply');
await popup.click('#send');await popup.locator('#notice').filter({hasText:'changed'}).waitFor();
assert.equal(await target.locator('.ql-editor').textContent(),'');
await popup.click('#refresh');await popup.locator('#send:enabled').waitFor();await pick();
await target.fill('.ql-editor','keep my draft');await popup.click('#send');
await popup.locator('#notice').filter({hasText:'draft'}).waitFor();
assert.equal(await target.locator('.ql-editor').textContent(),'keep my draft');
await target.fill('.ql-editor','');await popup.click('#refresh');await popup.locator('#send:enabled').waitFor();await pick();
await popup.click('#send');await target.locator('[data-sent="Updated reply"]').waitFor();
console.log('stale preview, draft and send passed');
await source.click('[title="Minimize"]');await source.click('[title="Expand"]');
await source.selectOption('.aicont-target','deepseek');
let prompt='';source.once('dialog',async dialog=>{prompt=dialog.message();await dialog.dismiss()});
await source.click('.aicont-bounce-btn');assert.match(prompt,/4 messages/);await source.click('.aicont-btn');
await other.locator('[data-sent="Updated reply"]').waitFor();
await other.fill('textarea','');
await source.locator('[data-role=assistant]').evaluate(el=>{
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
assert.deepEqual(errors,[]);console.log('minimize, auto confirmation and shortcut passed');
}finally{await ctx.close()}
})().catch(e=>{console.error(e);process.exitCode=1});
