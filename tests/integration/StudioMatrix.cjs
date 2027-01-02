'use strict';
// A separate synthetic session. Do not record a real desktop, application names,
// launch fragments or user preferences in a visual regression baseline.
const {chromium}=require('playwright');
const assert=require('node:assert/strict');
const fs=require('node:fs'),path=require('node:path');
const dir=process.argv[2];
assert(process.argv.includes('--fixture')&&fs.existsSync(path.join(dir,'StudioFixture.dll')));
const marker=name=>path.join(dir,'test-data',name);
const widths=[320,360,390,540,720,768,980,1024,1250,1440];
const rows=[],errors=[];
async function main(){
  const url=fs.readFileSync(marker('test-url'),'utf8').trim();
  assert(/^http:\/\/127\.0\.0\.1:\d+\/#[a-fA-F0-9]{64}$/.test(url));
  const browser=await chromium.launch({channel:'msedge',headless:true,args:[
    '--disable-gpu','--disable-extensions','--disable-background-networking','--mute-audio'
  ]});
  const p=await browser.newPage({locale:'zh-CN',viewport:{width:1440,height:960},deviceScaleFactor:1.25});
  const cdp=await p.context().newCDPSession(p);
  p.setDefaultTimeout(8000);
  p.on('pageerror',e=>errors.push(e.message));
  p.on('request',r=>{
    if(r.url().startsWith('http')&&new URL(r.url()).origin!==new URL(url).origin)errors.push('Offsite request');
    if(r.method()==='POST'&&/^(save|stutter|undo|resume|protect|checkupdate|upgrade|resetlearn)$/.test(r.postData()?.split(' ')[1]))
      errors.push('Unexpected write');
  });
  // Send real touch events through Edge's hit testing. A .click() on a
  // locator would not reveal an overlapping label, rail or stale tap target.
  async function tap(id){
    const point=await p.evaluate(async id=>{
      const e=document.getElementById(id);
      e.scrollIntoView({block:'center',inline:'nearest',behavior:'instant'});
      await new Promise(requestAnimationFrame);
      const r=e.getBoundingClientRect();
      const x=Math.round(r.left+r.width/2),y=Math.round(r.top+r.height/2);
      return {x,y,clear:e.contains(document.elementFromPoint(x,y)),disabled:!!e.disabled,
        expected:id==='signals'?selectedAt((x-r.left)*geometry.w/r.width):null};
    },id);
    assert(point.clear&&!point.disabled,'Tap unavailable: '+id);
    await cdp.send('Input.dispatchTouchEvent',{type:'touchStart',touchPoints:[{x:point.x,y:point.y}]});
    await cdp.send('Input.dispatchTouchEvent',{type:'touchEnd',touchPoints:[]});
    await p.evaluate(()=>new Promise(requestAnimationFrame));
    return point.expected;
  }
  async function touchTrace(){
    const first=await tap('signals');
    const sample=()=>p.evaluate(()=>paused?activeSample():-1);
    assert.equal(await sample(),first,'Ribbon tap and plot use the same horizontal scale');
    await tap('back');
    assert.equal(await sample(),first-1,'Tap previous sample');
    await tap('forward');
    assert.equal(await sample(),first,'Tap next sample');
    const edge=await p.evaluate(()=>signalEdges.find(i=>i>activeSample())??signalEdges[0]);
    await tap('nextEdge');
    assert.equal(await sample(),edge,'Tap next state change');
    await tap('pause');
    assert.equal(await sample(),-1,'Tap resume');
    rows.at(-1).touch={first,edge,taps:5};
  }
  async function capture(name,touch=false,large=false){
    await p.evaluate(async()=>{
      window.scrollTo(0,0);
      await new Promise(requestAnimationFrame);
      await Promise.allSettled(document.getAnimations().filter(a=>a.effect?.getComputedTiming().endTime<=500).map(a=>a.finished));
      await new Promise(requestAnimationFrame);
    });
    const state=await p.evaluate(()=>{
      const targets=['#back','#forward','#signals','#nextEdge','#followScene','#reference','#pause'];
      const visible=targets.map(s=>document.querySelector(s)).filter(e=>e?.offsetWidth);
      const sizes=Object.fromEntries(visible.map(e=>[e.id,[e.offsetWidth,e.offsetHeight]]));
      const boxes=[...document.querySelectorAll('.transport button,#ribbonLabel,#nextEdge,.selectors button,nav button,#live .heading button')];
      const clipped=boxes.filter(el=>el.offsetWidth&&(el.scrollWidth>el.clientWidth+1||el.scrollHeight>el.clientHeight+1))
        .map(el=>el.id||el.textContent);
      return {width:innerWidth,height:innerHeight,ratio:devicePixelRatio,coarse:matchMedia('(pointer:coarse)').matches,
        night:document.documentElement.dataset.night==='true',scrollWidth:document.documentElement.scrollWidth,
        ribbonFont:getComputedStyle(document.querySelector('#ribbonLabel')).fontSize,sizes,clipped};
    });
    const issues=[];
    if(state.scrollWidth>state.width)issues.push('page overflow');
    if(state.ratio!==1.25||state.coarse!==touch)issues.push('emulation');
    if(state.clipped.length)issues.push('control text overflow');
    if(touch){
      for(const [id,[w,h]] of Object.entries(state.sizes)){
        if(w<40||h<40)issues.push(id+' below 40 CSS px');
      }
    }
    rows.push({name,large,...state,issues});
    await p.screenshot({path:path.join(dir,name+'.png'),fullPage:true});
    console.log(name,issues.length?issues.join(', '):'PASS');
  }
  try{
    await p.goto(url);
    await p.waitForFunction(()=>model?.testing&&connected&&tab===4);
    fs.writeFileSync(marker('first-sample'),'ready');
    // The fixture preloads 1,500 observations before the first live one.
    // The initial stream can also deliver a partial ring during that loop.
    await p.waitForFunction(()=>model.tick>=1501&&series.time.length===300);
    await p.click('nav [data-tab="0"]');
    await p.waitForFunction(()=>signalEdges.length>3);
    // Keep the same measurements for the two appearances and all widths.
    await p.evaluate(()=>api('hide'));
    for(const mode of ['light','dark']){
      await p.emulateMedia({colorScheme:mode});
      await p.waitForFunction(dark=>document.documentElement.dataset.night===String(dark),mode==='dark');
      for(const width of widths){
        await p.setViewportSize({width,height:width<721?812:960});
        await capture(mode+'-'+width);
      }
    }
    await cdp.send('Emulation.setTouchEmulationEnabled',{enabled:true,maxTouchPoints:5});
    await p.emulateMedia({reducedMotion:'reduce',colorScheme:'light'});
    for(const width of [320,390,540,720]){
      await p.setViewportSize({width,height:812});
      // Text-only stress test: enlarge the graph controls without scaling
      // their containing boxes. Snapshot sizes first to avoid compounding.
      await p.evaluate(()=>{
        const nodes=[...document.querySelectorAll('.selectors button,.selectors select,.transport button,#readMode,#timestamp,#ribbonLabel,#nextEdge,#ribbonInfo')];
        const scaled=nodes.map(e=>parseFloat(getComputedStyle(e).fontSize)*1.5);
        nodes.forEach((e,i)=>e.style.fontSize=scaled[i]+'px');
        chart(true);
      });
      await capture('touch-text150-'+width,true,true);
      await touchTrace();
      await p.evaluate(()=>{
        for(const e of document.querySelectorAll('.selectors [style],.transport [style],#ribbonLabel,#nextEdge,#ribbonInfo'))e.style.removeProperty('font-size');
      });
    }
    assert.equal(await p.evaluate(()=>dirty),false);
    await p.evaluate(()=>api('wake'));
  }finally{
    fs.writeFileSync(path.join(dir,'matrix.json'),JSON.stringify({edge:browser.version(),rows,errors},null,2));
    await p.goto('about:blank').catch(()=>{});
    await browser.close();
  }
  assert.deepEqual(errors,[]);
  assert.equal(rows.filter(r=>r.issues.length).length,0,'See matrix.json for layout or target-size failures');
}
main().catch(e=>{console.error(String(e).replace(/[a-f0-9]{64}/gi,'(redacted)'));process.exitCode=1});
