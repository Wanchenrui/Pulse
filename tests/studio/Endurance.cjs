'use strict';
// Optional repeated-use check on an isolated demo instance. Keep no element
// handles to discarded panels. A retained Playwright handle would itself keep
// its whole subtree and all of its event listeners alive during forced GC.
const assert=require('node:assert/strict');
const fs=require('node:fs'),path=require('node:path');
const {setTimeout:delay}=require('node:timers/promises');
module.exports=async function endurance({p,stage,failures}){
  const previous=p.viewportSize();
  const log=path.join(stage,'cycles.json');
  const cdp=await p.context().newCDPSession(p);
  await cdp.send('Performance.enable');
  const results=[],baseline=await p.evaluate(()=>JSON.stringify(saved));
  const start=Date.now();
  async function capture(n){
    await delay(420);
    await cdp.send('HeapProfiler.collectGarbage');
    const heap=await cdp.send('Runtime.getHeapUsage');
    const perf=(await cdp.send('Performance.getMetrics')).metrics, counters=await cdp.send('Memory.getDOMCounters');
    const current=await p.evaluate(()=>({
      tick:model.tick, rows:series.time.length, total:document.querySelectorAll('*').length,
      sane:connected&&model.testing&&model.demo&&!paused&&!dirty&&tab===0&&!$('dialog[open]')&&
        !$('#error:not([hidden])')&&series.time.length===300&&series.time.every((t,i,a)=>!i||a[i-1]<t),
      saved:JSON.stringify(saved)
    }));
    assert(current.sane,'unexpected view or incomplete sampling window');assert.equal(current.saved,baseline);delete current.saved;
    const details={};
    for(const m of perf)if(['TaskDuration','ScriptDuration','LayoutDuration','RecalcStyleDuration','LayoutCount','RecalcStyleCount','JSHeapUsedSize'].includes(m.name))details[m.name]=m.value;
    results.push({n,elapsedMs:Date.now()-start,...current,...counters,usedBytes:heap.usedSize,...details});
    fs.writeFileSync(log,JSON.stringify(results,null,2));
    if(n%4===0)console.log('Round',n,current.tick,counters.nodes,counters.jsEventListeners,Math.round(heap.usedSize/1024),'KiB',failures.length,'issues');
  }
  const press=k=>p.keyboard.press(k),click=s=>p.click(s),tab=n=>click('nav [data-tab="'+n+'"]');
  async function cycle(n){
    await p.setViewportSize({width:1440,height:940});
    await click('#vitalHealth');await click('#guideRefresh');await press('Escape');
    await click('#measureKeys');await press('Escape');
    await click('#showSamples');await click('#sampleTable [data-sort="0"]');await press('Escape');
    await click('#proToggle');await click('#recentWindow');
    await p.locator('.pair-open').first().waitFor();
    await click('.corr-item[data-cell="1"]');await click('.pair-open');
    await p.locator('#pairPin').first().waitFor();
    await p.locator('#pairStep').focus();
    await press('Home');await press('ArrowRight');
    if(await p.locator('#pairSensitive').isEnabled())await click('#pairSensitive');
    await press('Escape');await click('#decodeSignal');await press('Escape');
    await press('Escape');await click('#proToggle');
    await click('#customTracksBtn');await click('[data-research-preset="thermal"]');await press('Escape');
    await press('Control+k');await p.fill('#cmdInput','内存');await press('Escape');
    await tab(1);await p.locator('#preview [data-slot]').first().waitFor();
    await click('[data-profile="0"]');await click('[data-starter="minimal"]');
    if(!await p.locator('#savedPreview').isVisible())await click('#compareLayout');
    await click('#slotUndo');assert(!await p.evaluate(()=>dirty));
    await tab(2);await click('[data-policy-preset="esports"]');await click('#undoPreset');
    await click('#tryRules');await p.locator('#trial[aria-busy="false"] #trialChart').waitFor();
    await click('#trialSamples summary');await p.locator('#trialTable tbody tr').first().waitFor();await press('Escape');
    await tab(3);await p.locator('#log summary').first().waitFor();
    await click('#jumpLog');await p.fill('#search','模拟');await p.fill('#search','');
    await tab(0);
    await click('[data-group="0"]');
    if(n%2===0)await p.setViewportSize({width:390,height:844});else await p.setViewportSize({width:960,height:710});
    await delay(350);
    assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'page overflow');
    await p.setViewportSize({width:1440,height:940});
    await p.mouse.move(3,3);
    await p.evaluate(()=>scrollTo(0,0));
    await delay(1000);
    assert(await p.evaluate(()=>!$('#guideFacts dt,#sampleTable tbody tr,#trialTable tbody tr')),
      'closed guides and tables retained their rows');
  }
  try{
    await cycle(-1);await capture(0);
    for(let i=1;i<=24;i++){
      const t0=Date.now();
      await cycle(i);
      await delay(Math.max(75,15000-(Date.now()-t0)));
      await capture(i);
      assert.deepEqual(failures,[]);
    }

    const warm=results[4],last=results.at(-1),tickChange=last.tick-results[0].tick;
    const stats={cycles:24,elapsedMs:Date.now()-start,tickChange,errors:failures.length,
      first:results[0],warm,last,
      listenerDelta:last.jsEventListeners-warm.jsEventListeners,
      nodeDelta:last.nodes-warm.nodes,
      heapDelta:last.usedBytes-warm.usedBytes};
    fs.writeFileSync(path.join(stage,'endurance.json'),JSON.stringify(stats,null,2));
    assert(tickChange>=330,'sample stream stalled');
    assert(last.documents===warm.documents,'document count grew');
    assert(stats.listenerDelta<10,'event listener growth after warm-up');
    assert(stats.nodeDelta<1000,'unexpected retained node growth after warm-up');
    assert(stats.heapDelta<4*1024*1024,'unexpected retained JS heap growth after warm-up');
    console.log('PASS  24 full navigation cycles, '+tickChange+' ticks. Listener delta '+
      stats.listenerDelta+', node delta '+stats.nodeDelta+', JS heap delta '+stats.heapDelta+' B');
  }finally{
    await cdp.detach();
    if(previous)await p.setViewportSize(previous);
  }
};
