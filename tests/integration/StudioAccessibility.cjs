'use strict';
// Standalone synthetic session. Exercise real Edge keyboard navigation and
// inspect its accessibility tree. This does not run a desktop screen reader.
const assert=require('node:assert/strict');
const fs=require('node:fs'),path=require('node:path');
const {chromium}=require('playwright');
const {AxeBuilder}=require('@axe-core/playwright');
const dir=process.argv[2];
assert(dir&&process.argv.includes('--fixture')&&fs.existsSync(path.join(dir,'StudioFixture.dll')),
  'StudioAccessibility requires an isolated --fixture session');
const marker=name=>path.join(dir,'test-data',name);
const report={profiles:[],errors:[]};
// Never serialize browser exceptions, request bodies, node text, tokenized
// URLs or a full AX tree. Selectors are only used to localize axe findings.
const clean=s=>String(s).replace(/https?:\/\/\S+/gi,'(url)').replace(/[a-f0-9]{64}/gi,'(redacted)').slice(0,180);
let step='startup';
function issue(reason){
  if(report.errors.length<24)report.errors.push({step,reason:clean(reason)});
}
const check=(ok,reason)=>{if(!ok)issue(reason)};

async function exercise(p,cdp,theme,touch){
  const name=theme+(touch?'-touch':'-desktop'),started=Date.now();
  const viewport=touch?{width:360,height:640}:{width:1366,height:912};
  const profile={name,...viewport,states:[],dialogs:0,tabStops:0,headings:0,guideActions:0,violations:0};
  report.profiles.push(profile);
  step=name;
  await cdp.send('Emulation.setTouchEmulationEnabled',{enabled:touch,maxTouchPoints:5});
  await p.setViewportSize(viewport);
  await p.emulateMedia({colorScheme:theme});
  await p.waitForFunction(dark=>document.documentElement.dataset.night===String(dark),theme==='dark');
  check(await p.evaluate(()=>matchMedia('(pointer:coarse)').matches)===touch,'Pointer emulation');
  const key=k=>p.keyboard.press(k);
  const settle=()=>p.evaluate(async()=>{
    await new Promise(requestAnimationFrame);
    const transitions=document.getAnimations().filter(a=>a.effect?.getComputedTiming().endTime<=500);
    await Promise.allSettled(transitions.map(a=>a.finished));
    await new Promise(requestAnimationFrame);
  });
  const focusIs=sel=>p.evaluate(s=>document.activeElement.matches(s),sel);
  async function activate(selector){
    const target=p.locator(selector).first();
    await target.waitFor({state:'visible'});
    await target.focus();
    assert(await focusIs(selector),'Trigger could not receive focus');
    await key('Enter');
  }
  async function page(n){
    await activate('nav [data-tab="'+n+'"]');
    await p.waitForFunction(n=>connected&&tab===n&&!document.querySelector('dialog[open]'),n);
    if(n===3)await p.waitForFunction(()=>!auditPending&&history.length>=2);
    await settle();
  }
  // Traverse the complete focus order in both directions. Native
  // dialogs can pass through Edge's chrome. Page controls must stay inert.
  async function traverse(scope){
    const handle=await p.evaluateHandle(s=>{
      const root=s?document.querySelector(s):document.body;
      const items=[...root.querySelectorAll('button,a[href],input,select,textarea,[tabindex],summary')].filter(e=>
        e.tabIndex>=0&&!e.disabled&&!e.closest('[hidden],[inert]')&&e.checkVisibility({visibilityProperty:true}));
      return {items,first:document.activeElement,root};
    },scope);
    const count=await handle.evaluate(r=>r.items.length),seen=new Set();
    const visit=async k=>{
      await key(k);
      const point=await handle.evaluate(async({items,first,root})=>{
        const e=document.activeElement;
        if(e===document.body)return {chrome:!document.hasFocus(),body:true};
        const visible=()=>{
          const r=e.getBoundingClientRect();
          const x=r.width>innerWidth?(Math.max(0,r.left)+Math.min(innerWidth,r.right))/2:r.left+r.width/2;
          const y=r.height>innerHeight?(Math.max(0,r.top)+Math.min(innerHeight,r.bottom))/2:r.top+r.height/2;
          return r.width&&r.height&&e.contains(document.elementFromPoint(x,y));
        };
        // Some scroll regions reveal the focused button on the next frame.
        if(!visible())await new Promise(done=>requestAnimationFrame(()=>requestAnimationFrame(done)));
        return {index:items.indexOf(e),returned:e===first,inside:root.contains(e),visible:!!visible()};
      });
      if(point.body){check(point.chrome,'Focus fell back to body');return false}
      check(point.inside&&point.visible,k+' hidden or out-of-scope focus at stop '+point.index);
      if(point.index>=0)seen.add(point.index);
      return point.returned;
    };
    try{
      for(const k of ['Tab','Shift+Tab']){
        seen.clear();
        let returned=false;
        for(let i=0;i<count+8&&!returned;i++)returned=await visit(k);
        check(returned&&seen.size===count,k+' reached '+seen.size+' of '+count+' stops');
      }
      profile.tabStops+=count;
      return count;
    }finally{await handle.dispose()}
  }
  async function scan(id,scope='',cycle=false){
    step=name+'/'+id;
    await settle();
    const axe=new AxeBuilder({page:p});
    if(scope)axe.include(scope);
    const result=await axe.analyze();
    report.axe=result.testEngine.version;
    const row={id,passes:result.passes.length};
    profile.states.push(row);
    profile.violations+=result.violations.length;
    if(result.incomplete.length)row.review=Object.fromEntries(result.incomplete.map(r=>[r.id,r.nodes.length]));
    for(const r of result.violations)issue(r.id+' ('+r.nodes.length+') '+r.nodes[0]?.target.join(' '));
    const {nodes}=await cdp.send('Accessibility.getFullAXTree');
    const ax=nodes.filter(n=>!n.ignored);
    const prop=(n,k)=>n.properties?.find(v=>v.name===k)?.value?.value;
    const interactive=['button','checkbox','combobox','textbox','searchbox','slider','link','switch'];
    check(!ax.some(n=>prop(n,'focusable')&&!n.name?.value&&interactive.includes(n.role?.value)),'Unnamed control');
    if(scope){
      check(ax.some(n=>prop(n,'modal')&&n.name?.value&&['dialog','alertdialog'].includes(n.role?.value)),
        'Missing named modal');
      if(id==='trial'||id==='sampleInspector')
        check(ax.some(n=>n.role?.value==='table'&&n.name?.value)&&ax.some(n=>n.role?.value==='rowheader'),
          'Missing named data table or row header');
    }else if(cycle){
      const title=await p.locator('nav [aria-current="page"]').innerText();
      check(ax.some(n=>n.role?.value==='status'&&prop(n,'live')==='polite'&&prop(n,'atomic')&&
        ax.some(c=>c.parentId===n.nodeId&&c.name?.value==='已打开 '+title.trim())),'Missing polite navigation status');
    }
    check(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'Horizontal page overflow');
    if(cycle)row.tabStops=await traverse(scope);
  }
  async function dialog(id,selector,ready){
    step=name+'/'+id;
    await activate(selector);
    const scope='#'+id;
    await p.waitForSelector(scope+'[open]');
    check(await focusIs(scope+' *'),'Initial focus outside dialog');
    if(ready)await ready();
    await scan(id,scope,true);
    await key('Escape');await p.waitForSelector(scope,{state:'hidden'});
    check(await focusIs(selector),'Escape did not restore trigger');
    profile.dialogs++;
  }
  async function heading(n){
    await settle();
    check(await p.evaluate(n=>tab===n&&document.activeElement.matches('main section:not([hidden]) h1')&&
      !document.querySelector('#pageStatus').textContent,n),'Expected focused heading without duplicate announcement');
    profile.headings++;
  }
  async function tabTo(selector){
    for(let i=0;i<16;i++){
      if(await focusIs(selector))return;
      await key('Tab');
    }
    throw Error('Unreachable guide action');
  }
  await page(0);
  if(await p.locator('#proToggle').getAttribute('aria-pressed')==='true')await activate('#proToggle');
  await activate('[data-group="0"]');
  for(const [n,id] of ['live','workshop','rules','audit','updates'].entries()){
    await page(n);
    await scan(id,'',true);
  }
  step=name+'/navigation';
  await page(0);
  for(const n of [2,3,4,5,1]){await key('Alt+'+n);await heading(n-1)}
  await key('Control+k');await p.fill('#cmdInput','决策记录');await key('Enter');await heading(3);
  await page(0);
  await dialog('shortcuts','#measureKeys');
  await activate('#vitalHealth');await p.waitForSelector('#guideNow:not([hidden])');
  await scan('guide-now','#shortcuts');
  await activate('[data-guide="keyList"]');await scan('guide-keys','#shortcuts');
  await key('Escape');
  await dialog('commandPalette','#cmdTrigger');
  await dialog('customTracks','#customTracksBtn');
  await dialog('memoryHelp','#memoryNote');
  await dialog('charge','#byProgram',()=>p.waitForSelector('#chargeTable:not([hidden])'));
  await dialog('sampleInspector','#showSamples',()=>p.waitForSelector('#sampleTable tbody tr'));
  await activate('#proToggle');await p.waitForSelector('#proHelp');
  await scan('research');
  await dialog('telemetryHelp','#proHelp');
  await dialog('signalDetails','#decodeSignal');
  await activate('#recentWindow');await p.waitForSelector('.pro-stats');
  if(!await p.locator('.pro-stats').evaluate(e=>e.open))await activate('.pro-stats summary');
  await scan('research-interval');
  await dialog('pairInspector','.pair-open');
  await key('Escape');
  await page(2);
  await dialog('trial','#tryRules',async()=>{
    await p.waitForFunction(()=>trialResult&&trialDialog.getAttribute('aria-busy')!=='true');
    await activate('#trialSamples summary');
    await p.waitForSelector('#trialTable tbody [aria-current]');
  });
  await dialog('confirm','#resetLearning');
  await activate('#newRule');await activate('[data-dry="false"]');await activate('#comparePolicy');
  await scan('rules-comparison');
  await dialog('changeset','#draft');
  await activate('#discard');await activate('#confirm [value="yes"]');await p.waitForFunction(()=>!dirty);
  if(await p.locator('#comparePolicy').getAttribute('aria-expanded')==='true')await activate('#comparePolicy');
  await page(3);
  // Force the denial branch without ever touching the platform clipboard.
  await p.evaluate(()=>{
    Object.defineProperty(navigator,'clipboard',{configurable:true,value:{writeText:async()=>{throw Error('denied')}}});
    document.querySelector('#log details').open=true;
  });
  await dialog('copyFallback','#log details:first-child [data-copy-audit]');
  await p.evaluate(()=>{delete navigator.clipboard});
  await p.fill('#search','音频');await key('Enter');
  await activate('#log details:not([hidden]) [data-same-target]');
  await scan('audit-target');await activate('#clearFilter');
  const known=new Set(profile.states.map(s=>s.id));
  for(const id of await p.locator('dialog').evaluateAll(els=>els.map(e=>e.id)))check(known.has(id),'Unscanned dialog '+id);
  for(const [action,n,destination] of [
    ['recent',0,'canvas'],['memory',0,'#charge *'],['layout',1,'#pillLeft'],['trial',2,'#trial *'],
    ['custom',0,'#customTracks *'],['policy',2,'h1'],['audit',3,'h1'],['inspect',0,'canvas']
  ]){
    step=name+'/guide-'+action;
    await page(0);
    await key('Shift+Slash');await p.waitForSelector('#shortcuts[open]');
    check(await focusIs('[data-guide=guideStart]'),'Guide initial focus');
    if(['policy','audit','inspect'].includes(action)){
      await tabTo('[data-guide=guideNow]');await key('Enter');
      if(action==='inspect'){await tabTo('#guideRefresh');await key('Enter')}
    }
    await tabTo('[data-guide-action="'+action+'"]');await key('Enter');await settle();
    check(await p.evaluate(n=>tab===n,n)&&await focusIs(destination),'Incorrect guide destination');
    if(action==='recent'||await p.locator('dialog[open]').count())await key('Escape');
    profile.guideActions++;
  }
  check(await p.evaluate(()=>!dirty&&!document.querySelector('dialog[open]')),'Unfinished draft or dialog');
  profile.seconds=+((Date.now()-started)/1000).toFixed(1);
  console.log(name,profile.states.length,'scans,',profile.dialogs,'dialogs,',profile.tabStops,'Tab stops,',profile.seconds,'seconds');
}

// Forced colors can replace a parent surface while leaving a transparent
// canvas and custom SVG ink alone. Exercise both mismatched theme pairs.
async function forcedColors(p,cdp){
  report.forcedColors=[];
  await cdp.send('Emulation.setTouchEmulationEnabled',{enabled:false});
  await p.setViewportSize({width:1366,height:912});
  const key=k=>p.keyboard.press(k);
  async function activate(sel){await p.locator(sel).first().focus();await key('Enter')}
  for(const scheme of ['light','dark']){
    step='forced-colors/'+scheme;
    const result={scheme,focusChecks:0};
    report.forcedColors.push(result);
    await cdp.send('Emulation.setEmulatedMedia',{media:'screen',features:[
      {name:'prefers-color-scheme',value:scheme},{name:'forced-colors',value:'active'},
      {name:'prefers-reduced-motion',value:'reduce'},{name:'prefers-reduced-transparency',value:'reduce'}
    ]});
    await key('Alt+1');
    await p.waitForFunction(dark=>tab===0&&document.documentElement.dataset.night===String(dark),scheme==='dark');
    if(await p.locator('#proToggle').getAttribute('aria-pressed')!=='true')await activate('#proToggle');
    await activate('[data-group="0"]');
    await activate('#paper');
    await p.waitForFunction(dark=>document.documentElement.dataset.night===String(dark),scheme==='light');
    const visible=await p.evaluate(()=>{
      const style=e=>getComputedStyle(document.querySelector(e));
      const swatch=document.createElement('span');
      swatch.style.cssText='forced-color-adjust:none;background:var(--screen);color:CanvasText';
      document.body.append(swatch);
      const expected=getComputedStyle(swatch);
      const ok=matchMedia('(forced-colors:active)').matches&&!appearanceTransition&&
        style('.recorder').backgroundColor===expected.backgroundColor&&
        style('.recorder').forcedColorAdjust==='none'&&style('.brand .word').color===expected.color;
      swatch.remove();
      return ok;
    });
    check(visible,'Transparent chart or mismatched wordmark in forced colors');
    async function ring(selector){
      const target=p.locator(selector).first();
      await target.focus();await key('Shift+Tab');await key('Tab');
      const distinct=await target.evaluate(el=>{
        const read=()=>{const s=getComputedStyle(el);return s.outline+' '+s.outlineOffset};
        const focus=read(),visible=el.matches(':focus-visible')&&getComputedStyle(el).outlineStyle!=='none';
        el.blur();
        return visible&&focus!==read();
      });
      check(distinct,'Focus indistinguishable from selection on '+selector);
      result.focusChecks++;
    }
    for(const sel of ['nav .active','#proToggle','#groups [aria-pressed=true]','#tracks .track'])await ring(sel);
    await key('Control+k');await ring('#cmdInput');await key('Escape');
    await activate('#customTracksBtn');await ring('#metricSearch');await key('Escape');
    await activate('#recentWindow');await p.waitForSelector('.pro-stats');
    if(!await p.locator('.pro-stats').evaluate(e=>e.open))await activate('.pro-stats summary');
    await ring('.corr-item[tabindex="0"]');await key('Escape');
    await key('Alt+3');await ring('#rules [data-dry][aria-pressed=true]');
    await activate('#followPaper');
    console.log(step,result.focusChecks,'focus checks');
  }
}

async function main(){
  const url=fs.readFileSync(marker('test-url'),'utf8').trim();
  assert(/^http:\/\/127\.0\.0\.1:\d+\/#[a-fA-F0-9]{64}$/.test(url),'Invalid synthetic session');
  const origin=new URL(url).origin;
  const browser=await chromium.launch({channel:'msedge',headless:true,timeout:12000,args:[
    '--disable-gpu','--disable-extensions','--disable-background-networking','--mute-audio'
  ]});
  report.edge=browser.version();
  const timer=setTimeout(()=>{issue('Fixture time budget exceeded');browser.close().catch(()=>{})},255000);
  try{
    const context=await browser.newContext({locale:'zh-CN',deviceScaleFactor:1.25,colorScheme:'light'});
    const p=await context.newPage(),cdp=await context.newCDPSession(p);
    await cdp.send('Accessibility.enable');
    p.setDefaultTimeout(8000);
    p.on('pageerror',()=>issue('Page script error'));
    await p.route(/^https?:/,route=>{
      const r=route.request();
      if(new URL(r.url()).origin!==origin){issue('Offsite request');return route.abort()}
      if(r.method()==='POST'&&/^(save|stutter|undo|resume|protect|checkupdate|upgrade|resetlearn)$/.test(r.postData()?.split(' ')[1])){
        issue('Unexpected write command');return route.abort();
      }
      return route.continue();
    });
    await p.goto(url);
    await p.waitForFunction(()=>model?.testing&&connected&&tab===4);
    fs.writeFileSync(marker('first-sample'),'ready');
    await p.waitForFunction(()=>model.tick>=1501&&series.time.length===300);
    for(const touch of [false,true])for(const theme of ['light','dark'])await exercise(p,cdp,theme,touch);
    await forcedColors(p,cdp);
    await p.goto('about:blank');
  }catch(e){
    issue(e.name==='TimeoutError'?'Timed out':e.name==='AssertionError'?e.message:'Browser exercise failed');
  }finally{
    clearTimeout(timer);
    await browser.close();
    fs.writeFileSync(path.join(dir,'accessibility.json'),JSON.stringify(report,null,2));
  }
  assert(!report.errors.length,'See accessibility.json for accessibility or keyboard failures');
}
main().catch(e=>{console.error(clean(e));process.exitCode=1});
