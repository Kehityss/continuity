// Regression: Chrome leaves the old tab DOM in place across an extension reload.
const {chromium} = require('playwright');
const path = require('node:path');
const assert = require('node:assert/strict');

(async () => {
  const dir = path.resolve(process.argv[2] || 'extension');
  const ctx = await chromium.launchPersistentContext('', {
    channel:'chromium', headless:true,
    args:['--disable-extensions-except='+dir, '--load-extension='+dir],
  });
  try {
    ctx.setDefaultTimeout(8000);
    await ctx.route(/^https?:/, route => route.fulfill({
      contentType:'text/html', body:'<textarea id="chat-input">Preserve draft</textarea>'
    }));
    const worker = ctx.serviceWorkers()[0] || await ctx.waitForEvent('serviceworker');
    const page = ctx.pages()[0];
    const client = await ctx.newCDPSession(page);
    const errors = [];
    client.on('Runtime.exceptionThrown', ({exceptionDetails:e}) => {
      errors.push(e.exception?.description || e.text);
    });
    await client.send('Runtime.enable');
    await page.goto('https://chat.deepseek.com/');
    const bar = page.locator('#aicont-relay');
    await bar.waitFor();
    await page.reload();
    await bar.waitFor();
    await bar.locator('button[title^="Hide"]').click();
    await bar.waitFor({state:'detached'});
    await page.reload();
    await bar.waitFor();
    const popup=await ctx.newPage();
    await popup.goto(worker.url().replace('background.js','popup.html'));
    const toggle=popup.locator('#overlay-enabled');
    await popup.locator('#overlay-enabled:enabled').waitFor();
    assert.equal(await toggle.isChecked(),true);
    await toggle.click();
    await bar.waitFor({state:'detached'});
    await page.reload();
    await popup.reload();
    await popup.locator('#overlay-enabled:enabled').waitFor();
    assert.equal(await toggle.isChecked(),false);
    assert.equal(await bar.count(),0);
    await toggle.click();
    await bar.waitFor();
    assert.equal(await bar.count(),1);
    await worker.evaluate(()=>chrome.storage.local.set({aicont_overlay:{deepseek:false}}));
    await bar.waitFor({state:'detached'});
    await worker.evaluate(()=>chrome.storage.local.remove('aicont_overlay'));
    await bar.waitFor();
    await popup.close();
    assert.deepEqual(errors, []);
    console.log('PASS temporary close, persistent master switch, site preferences and automatic restoration');
    const grip = bar.locator('.aicont-grip');
    await grip.dispatchEvent('pointerdown', {clientX:30,clientY:30});
    const restarted = new Promise(resolve => worker.once('close', resolve));
    await worker.evaluate(() => { setTimeout(() => chrome.runtime.reload(), 20); });
    await restarted;
    await page.evaluate(() => document.dispatchEvent(new PointerEvent('pointerup')));
    await bar.locator('button[title^="Hide"]').click();
    await bar.waitFor({state:'detached'});
    assert.equal(await page.locator('textarea').inputValue(),'Preserve draft');
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(resolve)));
    assert.deepEqual(errors, []);
    console.log('PASS reload during drag, close on stale tab, draft preserved, no uncaught errors');
  } finally {
    await ctx.close();
  }
})().catch(error=>{ console.error(error); process.exitCode=1; });
