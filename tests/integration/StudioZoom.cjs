'use strict';
// No installed extension, user profile, site access or device emulation.
// A temporary MV3 worker uses Edge's native tab zoom for this fixture only.
const {chromium}=require('playwright');
const assert=require('node:assert/strict');
const fs=require('node:fs'),path=require('node:path');
const dir=process.argv[2];
assert(process.argv.includes('--fixture')&&fs.existsSync(path.join(dir,'StudioFixture.dll')));
const marker=name=>path.join(dir,'test-data',name);
const report={rows:[],errors:[]};
async function main(){
  const url=fs.readFileSync(marker('test-url'),'utf8').trim();
  assert(/^http:\/\/127\.0\.0\.1:\d+\/#[a-fA-F0-9]{64}$/.test(url));
  const ext=fs.mkdtempSync(path.join(dir,'zoom-'));
  fs.writeFileSync(path.join(ext,'manifest.json'),JSON.stringify({
    name:'Pulse fixture zoom',version:'1.0',manifest_version:3,background:{service_worker:'zoom.js'}
  }));
  fs.writeFileSync(path.join(ext,'zoom.js'),'chrome.runtime.onInstalled.addListener(()=>{});');
  const ctx=await chromium.launchPersistentContext('',{
    channel:'msedge',headless:true,locale:'zh-CN',viewport:null,ignoreDefaultArgs:['--disable-extensions'],
    args:['--disable-gpu','--disable-background-networking','--mute-audio','--window-size=1440,960',
      '--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1',
      '--load-extension='+ext,'--disable-extensions-except='+ext]
  });
  const p=ctx.pages()[0];
  p.setDefaultTimeout(7000);
  const cdp=await ctx.newCDPSession(p);
  report.edge=(await cdp.send('Browser.getVersion')).product;
  p.on('pageerror',()=>report.errors.push('Page error'));
  await p.route(/^https?:/,route=>{
    const r=route.request();
    if(new URL(r.url()).origin!==new URL(url).origin||
       r.method()==='POST'&&/^(save|stutter|undo|resume|protect|checkupdate|upgrade|resetlearn)$/.test(r.postData()?.split(' ')[1])){
      report.errors.push('Offsite request or write command');return route.abort();
    }
    return route.continue();
  });
  const settle=()=>p.evaluate(()=>new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r))));
  try{
    const match=w=>w.url().startsWith('chrome-extension://')&&w.url().endsWith('/zoom.js');
    const worker=ctx.serviceWorkers().find(match)||await ctx.waitForEvent('serviceworker',{predicate:match,timeout:8000});
    await p.goto(url);
    await p.waitForFunction(()=>connected&&model?.testing&&tab===4);
    fs.writeFileSync(marker('first-sample'),'ready');
    await p.waitForFunction(()=>model.tick>=1501&&series.time.length===300);
    await p.click('nav [data-tab="0"]');await p.evaluate(()=>api('hide'));
    const base=report.base=await p.evaluate(()=>({width:innerWidth,height:innerHeight,ratio:devicePixelRatio}));
    for(const percent of [100,125,150,200,250,300,400]){
      const zoom=await worker.evaluate(async percent=>{
        const tabs=await chrome.tabs.query({active:true,lastFocusedWindow:true});
        if(tabs.length!==1)throw new Error('Expected one active test tab');
        await chrome.tabs.setZoom(tabs[0].id,percent/100);
        return chrome.tabs.getZoom(tabs[0].id);
      },percent);
      assert(Math.abs(zoom-percent/100)<.001);
      await p.waitForFunction(({base,zoom})=>Math.abs(innerWidth-base.width/zoom)<2&&
        Math.abs(innerHeight-base.height/zoom)<2&&Math.abs(devicePixelRatio-base.ratio*zoom)<.02,{base,zoom});
      for(const colorScheme of ['light','dark']){
        await p.emulateMedia({colorScheme,reducedMotion:'reduce'});
        await p.waitForFunction(d=>document.documentElement.dataset.night===String(d),colorScheme==='dark');
        await p.evaluate(()=>scrollTo(0,0));await settle();
        const name='zoom-'+percent+'-'+colorScheme;
        const state=await p.evaluate(()=>({
          width:innerWidth,height:innerHeight,ratio:devicePixelRatio,scrollWidth:document.documentElement.scrollWidth,
          clipped:$$('nav button,.transport button,.selectors button,#live .heading button').filter(b=>b.offsetWidth&&
            (b.scrollWidth>b.clientWidth+1||b.scrollHeight>b.clientHeight+1)).map(b=>b.id||b.textContent.trim())
        }));
        report.rows.push({name,zoom,...state});
        if(state.scrollWidth>state.width+1||state.clipped.length)report.errors.push(name+' overflow');
        // A page screenshot may use a crop in CSS pixels even after native
        // zoom. Capture the unscaled browser surface and verify its dimensions.
        const shot=await cdp.send('Page.captureScreenshot',{format:'png',fromSurface:true,captureBeyondViewport:false});
        const png=Buffer.from(shot.data,'base64');
        assert(Math.abs(png.readUInt32BE(16)-base.width*base.ratio)<2&&
          Math.abs(png.readUInt32BE(20)-base.height*base.ratio)<2,'Screenshot crop at '+percent+'%');
        fs.writeFileSync(path.join(dir,name+'.png'),png);
        console.log(name,state.width+'x'+state.height,state.clipped.join(','));
      }
      await p.keyboard.press('Control+k');await p.fill('#cmdInput','P99');
      await p.waitForSelector('#cmdOption0');await settle();
      const visible=await p.evaluate(()=>['#cmdInput','#cmdOption0'].every(s=>{
        const el=$(s),r=el.getBoundingClientRect();
        return el.contains(document.elementFromPoint(r.x+r.width/2,r.y+r.height/2));
      }));
      if(!visible)report.errors.push('Command list at '+percent+'%');
      await p.keyboard.press('Escape');
      await p.click('#customTracksBtn');await p.locator('#customTracks[open]').waitFor();
      await p.click('[data-research-preset="stutter"]');
      await p.locator('#customMetricPicker [data-pick-metric]:visible').first().focus();
      await settle();
      const picker=await p.evaluate(()=>{
        const d=$('#customTracks'),b=document.activeElement,r=b.getBoundingClientRect();
        return d.scrollWidth<=d.clientWidth+1&&b.hasAttribute('data-pick-metric')&&
          b.contains(document.elementFromPoint(r.x+r.width/2,r.y+r.height/2));
      });
      if(!picker)report.errors.push('Keyboard focus under sticky picker controls at '+percent+'%');
      await p.locator('#applyCustomTracks').click({trial:true});
      await p.keyboard.press('Escape');
      await p.click('#showSamples');await p.click('#sampleTable [data-sort="0"]');await p.keyboard.press('Escape');
      for(const n of [1,2,3,4,0]){
        await p.click('nav [data-tab="'+n+'"]');await settle();
        if(!await p.evaluate(n=>tab===n&&document.documentElement.scrollWidth<=innerWidth+1,n))
          report.errors.push('Page '+n+' at '+percent+'%');
        if(n===2){
          await p.click('[data-policy-preset="esports"]');
          const visibleHeight=await p.evaluate(()=>innerHeight-$('.save-actions').offsetHeight-
            (getComputedStyle($('header')).position==='sticky'?$('header').offsetHeight:0));
          if(visibleHeight<130)report.errors.push('Insufficient space above the draft bar at '+percent+'%');
          await p.click('#undoPreset');
        }
      }
    }
    assert(!await p.evaluate(()=>dirty));
    await p.evaluate(()=>api('wake'));
  }finally{
    fs.writeFileSync(path.join(dir,'zoom.json'),JSON.stringify(report,null,2));
    await ctx.close();
  }
  assert.deepEqual(report.errors,[]);
}
main().catch(e=>{console.error(String(e).replace(/[a-f0-9]{64}/gi,'(redacted)'));process.exitCode=1});
