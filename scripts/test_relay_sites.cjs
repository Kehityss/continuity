// Run with Node + Playwright Chromium. All site requests are intercepted.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const dir = require('node:path').resolve(process.argv[2] || 'extension');
const answer = 'Fixed the tab switch and preserved the current draft.';
const noise = '<pre>private code</pre><div role="log">command output</div><button>Copy</button>';
const fixture = {
  'app.devin.ai': '<div data-message-author="devin"><div class="prose-main">'+answer+noise+'</div></div>'+
    '<textarea placeholder="Type a command or search…"></textarea>'+
    '<div data-slate-editor="true" contenteditable="false"><span data-slate-placeholder>Tip: Hide or show the sidebar</span></div>'+
    '<button aria-label="Send" disabled>Send</button>',
  'chat.deepseek.com': '<div class="ds-virtual-list-visible-items"><div class="ds-message">'+
    '<div>Found 14 web pages</div><div class="ds-markdown ds-assistant-message-main-content">'+answer+noise+'</div><div>14 web pages</div></div>'+
    '<div>'+ '<button class="ds-button">Copy</button>'.repeat(7)+'</div></div>'+
    '<button class="ds-icon-button">History</button><div><textarea class="ds-scroll-area"></textarea>'+
    '<div role="button" class="ds-button ds-button--primary ds-button--circle">Send</div></div>',
  'gemini.google.com': '<user-query>old question</user-query><model-response><model-thoughts>private</model-thoughts>'+
    '<p>'+answer+'</p>'+noise+'</model-response><rich-textarea><div contenteditable="true" class="ql-editor"></div></rich-textarea>'+
    '<button class="mat-mdc-icon-button" aria-label="Send message">Send</button>',
  'chatgpt.com': '<div data-turn-key="t0"><div data-conversation-role="user">hi</div></div>'+
    '<div data-turn-key="t1"><div data-conversation-role="assistant"></div><span class="sr-only">ChatGPT said:</span>'+
    '<div data-testid="assistant-thought">private reasoning</div><div class="markdown prose"><p>'+answer+'</p>'+noise+'</div></div>'+
    '<form data-chatgpt-composer onsubmit="return false"><textarea style="display:none" id="prompt-textarea"></textarea>'+
    '<div class="ProseMirror" contenteditable="true" role="textbox"></div>'+
    '<button type="submit" data-testid="send-button">Send</button></form>'
};
(async()=>{
 const ctx=await chromium.launchPersistentContext('',{channel:'chromium',headless:true,
   args:['--disable-extensions-except='+dir,'--load-extension='+dir]});
 try {
  await ctx.route(/^https?:/,r=>r.fulfill({contentType:'text/html',body:fixture[new URL(r.request().url()).hostname]||''}));
  const worker=ctx.serviceWorkers()[0]||await ctx.waitForEvent('serviceworker');
  // Interface checks run with two open intercepted tabs and both page colors.
  const peer=await ctx.newPage();
  await peer.goto('https://app.devin.ai/');
  for(const [mode,width] of [['dark',720],['light',720],['light',360]]){
    const ui=await ctx.newPage();
    await ui.setViewportSize({width,height:360});
    await ui.goto('https://chat.deepseek.com/');
    const bar=ui.locator('#aicont-relay');
    await bar.waitFor({timeout:5000});
    await ui.evaluate(t=>{
      document.body.style.background=t==='dark'?'#121929':'#eff4fb';
      window.dispatchEvent(new Event('focus'));
    },mode);
    await bar.locator('.aicont-btn:enabled').waitFor({timeout:5000});
    assert.equal(await bar.getAttribute('data-theme'),mode);
    assert.equal(await bar.locator('.aicont-source').textContent(),'DeepSeek');
    assert.equal(await bar.locator('.aicont-details').isVisible(),false);
    assert.equal(await bar.evaluate(el=>el.scrollWidth<=el.clientWidth),true);
    const aligned=await bar.evaluate(el=>{
      const rect=s=>el.querySelector('.aicont-'+s).getBoundingClientRect();
      const [left,send,right,mode,status,copy]=['source','btn','target','bounce-btn','status','copy-btn'].map(rect);
      const bounds=el.getBoundingClientRect();
      const centered=r=>Math.abs(r.left+r.right-bounds.left-bounds.right)<1;
      return centered(send) && centered(status) && left.width===right.width &&
        left.left===mode.left && right.right===copy.right && mode.width===copy.width &&
        left.top===right.top && left.top===send.top && mode.top===copy.top;
    });
    assert.ok(aligned,'centered and aligned controls '+mode+' '+width);
    if(process.env.AICONT_RENDER) await bar.screenshot({path:'dist/web-'+mode+width+'.png'});
    await bar.locator('.aicont-more').click();
    assert.equal(await bar.locator('.aicont-check-btn').isVisible(),true);
    await bar.locator('[title=Minimize]').click();
    assert.equal(await bar.locator('.aicont-btn').isVisible(),false);
    await ui.close();
  }
  await peer.close();
  console.log('PASS glass layouts, compact tools and minimize');
  for (const [host] of Object.entries(fixture)) {
   const page=await ctx.newPage();
   await page.goto('https://'+host+'/');
   await page.locator('#aicont-relay').waitFor({timeout:6000});
   await page.evaluate(()=>{
    window.submissions=[];
    document.addEventListener('click',e=>{
      if(e.target.matches('button,[role=button]')) window.submissions.push(e.target.textContent);
    });
   });
   const message=(type,text)=>worker.evaluate(async ({host,type,text})=>{
      const [tab]=await chrome.tabs.query({url:'https://'+host+'/*'});
      const site={'app.devin.ai':'devin','gemini.google.com':'gemini','chat.deepseek.com':'deepseek','chatgpt.com':'chatgpt'}[host];
      return chrome.tabs.sendMessage(tab.id,{type,text,expectedSite:site,expectedUrl:tab.url});
   },{host,type,text});
   const paste=text=>message('aicont-paste',text);
   const preview=async()=> (await message('aicont-preview')).preview;
   assert.equal(await preview(),answer,host);
   const stale=await worker.evaluate(async host=>{
      const [tab]=await chrome.tabs.query({url:'https://'+host+'/*'});
      const ping=await chrome.tabs.sendMessage(tab.id,{type:'aicont-ping'});
      return chrome.tabs.sendMessage(tab.id,{type:'aicont-paste',text:'wrong conversation',
        expectedSite:ping.site,expectedUrl:tab.url+'old'});
   },host);
   assert.equal(stale.errorCode,'target_changed');
   assert.deepEqual(await page.evaluate(()=>window.submissions),[]);
   await page.evaluate(()=>{const stop=document.createElement('button');stop.ariaLabel='Stop generating';stop.textContent='Stop';document.body.append(stop)});
   assert.equal(await preview(),'');
   assert.equal((await paste('no send while busy')).ok,false);
   await page.locator('[aria-label="Stop generating"]').evaluate(el=>el.remove());
   if(host==='app.devin.ai'){
    assert.equal((await paste('never paste into search')).errorCode,'input_box_not_found');
    assert.equal(await page.locator('textarea').inputValue(),'');
    await page.evaluate(()=>{
      const el=document.querySelector('[data-slate-editor]');
      el.contentEditable='true';
      el.addEventListener('paste',e=>{
        e.preventDefault();
        el.replaceChildren(...e.clipboardData.getData('text/plain').split('\n').map(line=>{
          const child=document.createElement('div');child.dataset.slateNode='element';child.textContent=line;return child;
        }));
        document.querySelector('button[aria-label=Send]').disabled=false;
      });
    });
    const results=await Promise.all([paste('First line\nSecond line'),paste('must not submit twice')]);
    assert.deepEqual(results.map(r=>r.ok).sort(),[false,true]);
    assert.equal(await page.locator('textarea').inputValue(),'');
   } else {
    const response=await paste('One final answer');
    assert.equal(response.ok,true,host+' '+JSON.stringify(response));
   }
   assert.equal((await paste('do not overwrite')).errorCode,'unsent_draft');
   assert.deepEqual(await page.evaluate(()=>window.submissions),['Send']);
   console.log('PASS',host,'clean reply, busy guard, one submit, draft protected');
   await page.close();
  }

  const deepseek = await ctx.newPage();
  const gemini = await ctx.newPage();
  await Promise.all([
    deepseek.goto('https://chat.deepseek.com/'),
    gemini.goto('https://gemini.google.com/'),
  ]);
  await worker.evaluate(() => chrome.storage.local.set({auto_bounce_rounds:1,auto_bounce_delay_ms:0}));
  const geminiReply = 'Gemini reviewed the change and confirmed the draft stays intact.';
  const deepseekReply = 'DeepSeek checked the review and confirmed the round is finished.';
  for (const [page, selectors, reply] of [
    [gemini, ['.ql-editor', '[aria-label="Send message"]', 'model-response p'], geminiReply],
    [deepseek, ['textarea', '.ds-button--primary', '.ds-assistant-message-main-content'], deepseekReply],
  ]) {
    await page.evaluate(({selectors, reply}) => {
      const [input, send, response] = selectors.map(s => document.querySelector(s));
      window.received = [];
      send.addEventListener('click', () => {
        window.received.push(input.value ?? input.innerText);
        if ('value' in input) input.value = '';
        else input.replaceChildren();
        const stop = document.createElement('button');
        stop.setAttribute('aria-label', 'Stop generating');
        stop.textContent = 'Stop';
        document.body.append(stop);
        setTimeout(() => {
          response.textContent = reply;
          stop.remove();
        }, 650);
      });
    }, {selectors, reply});
  }
  await deepseek.locator('#aicont-target option[value=gemini]').waitFor({state:'attached'});
  await deepseek.locator('#aicont-target').selectOption('gemini');
  const confirmation = deepseek.waitForEvent('dialog').then(dialog => dialog.accept());
  await deepseek.locator('#aicont-auto').click();
  await confirmation;
  await deepseek.locator('#aicont-status').filter({hasText:'auto-bounce complete'}).waitFor({timeout:15000});
  assert.deepEqual(await gemini.evaluate(() => window.received), [answer]);
  assert.deepEqual(await deepseek.evaluate(() => window.received), [geminiReply]);
  console.log('PASS automatic DeepSeek → Gemini → DeepSeek round with verified final replies');
 } finally {await ctx.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
