// Run through VerifyStudio.ps1 in a disposable --test directory.
const {chromium}=require('playwright');
const fs=require('fs'),path=require('path'),assert=require('assert');
const dir=process.argv[2];
assert(dir&&fs.existsSync(dir),'Pass a temporary test directory');
(async()=>{
 const browser=await chromium.launch({channel:'msedge',headless:true,args:['--disable-gpu','--disable-extensions','--disable-background-networking','--no-first-run','--no-default-browser-check','--mute-audio']});
 const p=await browser.newPage({viewport:{width:1260,height:850},locale:'zh-CN',acceptDownloads:true,deviceScaleFactor:1.25});
 p.setDefaultTimeout(7000);
 let checks=0;
 const ok=(condition,msg)=>{assert(condition,msg);checks++;console.log('PASS',msg)};
 const errors=[];p.on('pageerror',e=>{errors.push(e.message);console.log(e.message)});p.on('console',m=>{if(m.type()==='error'){console.log(m.text());if(/<path>|attribute d|svg/i.test(m.text()))errors.push(m.text())}});
 const reads=[];
 const shot=async name=>{
   await p.evaluate(async()=>{
     scrollTo(0,0);
     await new Promise(requestAnimationFrame);
     const short=document.getAnimations().filter(a=>a.effect?.getComputedTiming().endTime<=500);
     await Promise.allSettled(short.map(a=>a.finished));
     await new Promise(requestAnimationFrame);
   });
   const modal=await p.locator('dialog[open]').count();
   await p.screenshot({path:path.join(dir,name+'.png'),fullPage:!modal});
   if(name!=='fail'&&process.argv.includes('--fixture')){
     const contrast=await p.evaluate(require('./Legibility.cjs'));
     reads.push({name,contrast});
     fs.writeFileSync(path.join(dir,'readability.json'),JSON.stringify(reads));
   }
 };
 const width=async()=>await p.evaluate(()=>document.documentElement.scrollWidth)
 const exportPNG=async(name,selector="#saveChart")=>{
  const download=p.waitForEvent('download');await p.click(selector);
  const d=await download;const out=path.join(dir,name+'.png');await d.saveAs(out);
  ok(fs.statSync(out).size>8000&&fs.readFileSync(out).subarray(1,4).toString()==='PNG','PNG export '+name)
 };
 try{
  const url=fs.readFileSync(dir+'/test-data/test-url','utf8').trim();
  assert(/^http:\/\/127\.0\.0\.1:\d+\/#(?:[a-fA-F0-9]{64})$/.test(url),'test controller must be on loopback');
  const fixture=process.argv.includes('--fixture'), commands=[], offsite=[];
  const config=()=>JSON.parse(fs.readFileSync(path.join(dir,'test-data','layout.json'),'utf8').replace(/^\uFEFF/,''));
  const waitText=async(sel,t)=>p.waitForFunction(([selector,text])=>document.querySelector(selector)?.innerText.includes(text),[sel,t]);
  const clickTab=async n=>p.click('nav [data-tab="'+n+'"]');
  const confirm=async yes=>p.click('#confirm [value="'+(yes?'yes':'cancel')+'"]');
  const save=async()=>{await p.click('#save');await waitText('#save','已同步')};
  const source=new URL(url).origin;
  p.on('request',r=>{
    if(r.url().startsWith('http')&&new URL(r.url()).origin!==source)offsite.push(new URL(r.url()).hostname);
    if(r.method()==='POST')commands.push((r.postData()||'').startsWith('hello ')?'hello':(r.postData()||'').split(' ')[1]);
  });
  const cdp=await p.context().newCDPSession(p);
  await cdp.send('Network.enable');
  const wire={transferred:0,uncompressed:0,packets:0};
  let stream='',encoding='',contentType='';
  cdp.on('Network.responseReceived',({requestId,response})=>{
    if(response.url.endsWith('/api/stream')){
      stream=requestId;contentType=response.mimeType;
      encoding=Object.entries(response.headers).find(([k])=>k.toLowerCase()==='content-encoding')?.[1];
    }
  });
  cdp.on('Network.dataReceived',e=>{
    if(stream&&e.requestId===stream){
      wire.transferred+=e.encodedDataLength;wire.uncompressed+=e.dataLength;
      if(e.dataLength)wire.packets++;
    }
  });
  await p.goto(url);
  if(fixture){
    await p.waitForSelector('#updates:visible');
    await p.waitForFunction(()=>versionInfo?.state==='available'&&!versionPending);
    ok(await p.evaluate(()=>model.tick===0&&versionInfo.canInstall===false&&
        !document.querySelector('#checkUpdate').disabled&&document.querySelector('#installUpdate').disabled),
      'before first sample version checks are available while installation stays disabled');
    await p.evaluate(()=>installUpdate());
    ok(!await p.locator('#confirm').isVisible(),'disabled install cannot show a confirmation');
    fs.writeFileSync(path.join(dir,'test-data','first-sample'),'ready');
    await p.waitForFunction(()=>model.tick>=1501&&versionInfo?.canInstall===true&&!versionPending);
    ok(!await p.locator('#installUpdate').isDisabled(),'first sample enables installation without reopening the page');
    ok(await p.evaluate(()=>{
      const current=versionInfo,{canInstall,...legacy}=current;
      try{
        showVersion(legacy);
        const enabled=!document.querySelector('#installUpdate').disabled;
        showVersion({...legacy,enabled:false});
        return enabled&&document.querySelector('#installUpdate').disabled;
      }finally{showVersion(current)}
    }),'earlier version payloads fall back to the enabled flag');
    ok(!commands.includes('checkupdate')&&!commands.includes('upgrade'),'tray opens a new controller at the version page without automatic downloads');
    await clickTab(0);
  }
  await p.waitForSelector('.track');
  await waitText('#state','验证');
  ok(await p.evaluate(()=>model.testing&&location.hash===''),'authenticated local test page, one-time launch fragment removed');
  await p.waitForFunction(()=>model.series.time.length>0&&connected);
  await p.waitForTimeout(1350);
  ok(contentType==='text/event-stream'&&encoding==='gzip','single compressed telemetry stream');
  await shot('overview');
  if(fixture){
    ok(await p.evaluate(()=>{
      const s=model.sample,values=document.querySelectorAll('#detail dd'),line=document.querySelector('#thermalLine');
      return s.packageVerified&&s.cpuStamp>0&&s.cpuSource==='Intel DTS · PawnIO'&&
        values[0].textContent.includes('%')&&values[1].textContent===num(s.cpuTemp)+' °C'&&
        line.querySelector('strong').textContent===values[1].textContent&&line.textContent.includes(s.cpuSource)&&
        document.querySelector('#detail').textContent.includes('CPU 封装温度');
    }),'live package temperature and its source stay separate from CPU load');
    ok(await p.evaluate(()=>{
      const sample=model.sample,plane=model.aether,thermal=saved.brain.thermal;
      const line=()=>document.querySelector('#thermalLine').textContent;
      try{
        model.aether={...plane,thermalStage:0};
        saved.brain.thermal=false;liveHeading();
        if(!line().includes('自动温控已关')||!line().includes(sample.cpuSource)||!line().includes('°C'))return false;
        saved.brain.thermal=true;
        model.sample={...sample,cpuSource:'温度传感器暂时不可用',cpuTemp:null,cpuStamp:0,packageVerified:false};
        liveHeading();renderDetails();
        if(!line().includes(model.sample.cpuSource)||line().includes('G0')||line().includes('°C')||
          document.querySelectorAll('#detail dd')[1].textContent!=='—')return false;
        model.aether.thermalStage=3;liveHeading();
        return line().includes('G3 待复核')&&!line().includes(sample.cpuSource);
      }finally{model.sample=sample;model.aether=plane;saved.brain.thermal=thermal;liveHeading();renderDetails()}
    }),'sensor loss shows its reason, preserves a pending level and never invents G0 or a zero reading');
    await clickTab(1);await p.waitForSelector('#preview .rendered');await shot('design');
    await clickTab(2);await shot('policy');
    ok(await p.evaluate(()=>{
      const sample=model.sample,plane=model.aether,thermal=saved.brain.thermal;
      const status=()=>document.querySelector('#tempSource').textContent;
      const marked=()=>document.querySelector('#stages .stage.current');
      try{
        model.aether={...plane,thermalStage:0};
        saved.brain.thermal=true;showTemperatureSource();
        if(!status().includes('Intel DTS · PawnIO')||!status().includes('G0')||!marked())return false;
        model.sample={...sample,cpuSource:'HWiNFO SM2 · DTS'};showTemperatureSource();
        if(!status().includes(model.sample.cpuSource)||!marked())return false;
        model.sample.cpuStamp=0;showTemperatureSource();
        if(!status().includes('°C')||status().includes('G0')||marked())return false;
        model.sample={...sample,packageVerified:false};showTemperatureSource();
        if(!status().includes('温控只读')||marked())return false;
        model.sample=sample;saved.brain.thermal=false;showTemperatureSource();
        return status().includes('自动温控已关')&&status().includes(sample.cpuSource)&&!marked();
      }finally{model.sample=sample;model.aether=plane;saved.brain.thermal=thermal;showTemperatureSource()}
    }),'temperature may be observed without marking a control stage, and each verified source is identified');
    await clickTab(0);
  }
  const streamStart=performance.now(),tick=await p.evaluate(()=>model.tick),start={...wire};
  const secondsWanted=Number(process.argv.find(v=>v.startsWith('--measure='))?.slice(10))||6;
  await p.waitForTimeout(secondsWanted*1000+150);
  const seconds=(performance.now()-streamStart)/1000;
  const amount={seconds,packets:wire.packets-start.packets,decodedBytes:wire.uncompressed-start.uncompressed,
    transferBytes:wire.transferred-start.transferred,bytesPerSecond:Math.round((wire.transferred-start.transferred)/seconds)};
  console.log('Observed Edge SSE deltas',JSON.stringify(amount));
  fs.writeFileSync(path.join(dir,'transfers.json'),JSON.stringify(amount,null,2));
  ok(amount.packets>2&&amount.decodedBytes>0&&amount.decodedBytes/seconds<10000,'no full history retransmission on ticks');
  ok(await p.evaluate(t=>model.tick>t&&series.time.length<=300&&Object.values(series).every(row=>row.length===series.time.length),tick),
     'incremental samples remain aligned and bounded');
  ok(commands.filter(c=>c==='init').length===1&&!commands.includes('live')&&!commands.includes('fast'),'no one-second full-sample polling');
  if(fixture){
    ok(await p.evaluate(()=>series.cpuPowerStamp.length===300&&series.time.every((t,i)=>
        series.cpuPowerStamp[i]===t-200&&series.cpuPowerWindowMs[i]===1000&&series.cpuPowerSource[i]==='模拟封装功耗')&&
        model.sample.cpuPowerStamp===model.sample.time-200&&$('#vitalCpu').title.includes('1000 ms 均值')),
      'package watt measurements keep their original end, duration and source across init and compressed deltas');
    ok(amount.transferBytes>0&&amount.bytesPerSecond<1024,'compressed synthetic telemetry remains under 1 KiB/s');
    await p.evaluate(()=>api('hide'));
    await p.waitForTimeout(1100);
    const inactiveTick=await p.evaluate(()=>model.tick);
    await p.waitForTimeout(2150);
    ok(await p.evaluate(t=>model.tick===t,inactiveTick),'hidden page suspends telemetry, retaining heartbeat only');
    await p.evaluate(()=>api('wake'));
    await p.waitForFunction(t=>model.tick>t,inactiveTick);
    ok(await p.evaluate(()=>model.series.time.length===300&&model.series.time.every((t,i,v)=>!i||t>v[i-1])),
      'wake reconciles all missing rows without duplication');
    ok(await p.evaluate(()=>{
      const prior=model.series;
      try{
        const savedCpu=prior.cpu.at(-1);
        model.series=structuredClone(prior);
        appendRows({rows:[],frameTail:0});
        return model.series.cpu.at(-1)===savedCpu&&model.series.fps.every(v=>v===null);
      }finally{model.series=prior}
    }),'changing frame source invalidates frame history without dropping CPU data');
  }
  if(fixture){
    await p.click('#pause');
    await p.keyboard.press('ArrowLeft');
    ok(await p.evaluate(()=>{
      const current=domain,before=model.sample.cpuPowerSource;
      try{
        domain=0;model.sample.cpuPowerSource='当前来源不应进入定格';renderDetails();
        const stamp=series.cpuPowerStamp[pin],note=$('#detail').textContent;
        return note.includes('模拟封装功耗')&&note.includes('1000 ms 均值')&&note.includes(clock(stamp))&&
          !note.includes(model.sample.cpuPowerSource);
      }finally{domain=current;model.sample.cpuPowerSource=before;renderDetails()}
    }),'frozen CPU panel uses the selected energy interval, never a later live source');
    ok(await p.evaluate(()=>paused&&pin===series.time.length-2),'keyboard follows a replay opened by the pause button');
    await p.click('[data-group="1"]');await p.keyboard.press('ArrowRight');
    ok(await p.evaluate(()=>paused&&pin===series.time.length-1),'keyboard remains usable after changing replay lanes');
    await p.locator('#domain').focus();await p.keyboard.press('ArrowLeft');
    ok(await p.evaluate(()=>pin===series.time.length-1),'replay does not hijack a focused select control');
    await p.click('[data-group="0"]');await p.keyboard.press('Escape');
    ok(await p.evaluate(()=>!paused&&!archive),'Escape returns to live after leaving the chart');
  }
  if(fixture){
    await p.click('#vitalCpu');
    ok(await p.evaluate(()=>keys().includes('cpuPower')&&keys().includes('cpuTemp')&&keys().includes('pCore')&&keys().includes('eCore')),
      'the processor card includes package watts while keeping both core classes');
    await p.keyboard.press('Control+k');await p.fill('#cmdInput','rapl');await p.keyboard.press('Enter');
    ok(await p.evaluate(()=>keys().includes('cpuPower')&&keys().includes('gpuPower')&&domain===0),
      'thermal and wattage comparison is directly searchable');
    await p.keyboard.press('Control+k');await p.fill('#cmdInput','简洁双栏');await p.keyboard.press('Enter');
    ok(await p.evaluate(()=>tab===1&&document.activeElement===$('#pillLeft')&&!dirty),
      'compact HUD command focuses the left reading without edits');
    await clickTab(0);await p.click('[data-group="0"]');
  }
  const chart=p.locator('#chart');
  if(fixture){
    ok(await p.evaluate(()=>{
      const es=model.events;
      try{
        model.events=[es[0],{...es[0],record:997,time:es[0].time-10000},es[1]];
        eventList();
        return document.querySelectorAll('#events .event').length===2&&
          document.querySelector('#events details button').dataset.event==='1'&&
          document.querySelectorAll('#events [data-event]').length===3;
      }finally{model.events=es;eventList()}
    }),'identical successive hardware messages fold without losing replay links');
    await p.click('#paper');
    await p.waitForFunction(()=>document.documentElement.dataset.night==='true');
    ok(await p.evaluate(()=>document.documentElement.dataset.night==='true'&&!dirty),'surround can change independently of HUD drafts');
    await shot('night');await p.click('#paper');
    await p.evaluate(()=>appearanceTransition?.finished);
    await p.evaluate(()=>{
      const src=model.sample;
      const restore={severity:src.severity,warning:src.warning,detail:src.detail};
      try{
        Object.assign(src,{severity:2,warning:'内存紧张',detail:'合成预警'});
        liveHeading();document.querySelector('#alarm button').click();
      }finally{Object.assign(src,restore);liveHeading()}
    });
    ok(await p.evaluate(()=>group===7&&domain===2&&keys().join()==='memory,commit,available,pool'),'memory alarm links to commit, physical memory, free capacity and kernel pool');
    ok(await p.evaluate(()=>{
      const s=model.sample,copy={...s};
      const title=()=>document.querySelector('#alarm b')?.textContent;
      try{
        Object.assign(s,{severity:1,warning:'内存偏高',detail:'正在观察',brainAlert:2,brainStatus:'恢复待核验',brainDetail:'未完成恢复'});
        liveHeading();
        if(title()!=='恢复待核验'||document.querySelector('#alarm [data-charge]'))return false;
        s.brainStatus=' ';liveHeading();
        if(title()!=='查看预警'||document.querySelector('#alarm [data-charge]'))return false;
        Object.assign(s,{severity:2,warning:'内存紧张',brainStatus:'恢复待核验'});liveHeading();
        const read=document.querySelector('#alarm [data-charge]');
        if(title()!=='内存紧张'||!read)return false;
        Object.assign(s,{severity:3,warning:'内存告急',detail:'请立即保存工作'});liveHeading();
        return title()==='内存告急'&&read===document.querySelector('#alarm [data-charge]');
      }finally{Object.assign(s,copy);liveHeading()}
    }),'a stronger scheduler alert takes priority and the memory shortcut survives changing readings');
    ok(await p.evaluate(()=>{
      const s=model.sample,copy={...s},old=saved.profiles[model.page].name;
      try{
        saved.profiles[model.page].name='草稿布局';
        Object.assign(s,{forecast:null,forecastHeld:true,commit:92,committed:46,limit:50});
        liveHeading();renderDetails();
        const hint=document.getElementById('roomHint');
        if(hint.hidden||!hint.textContent.includes('1.5 GiB')||!hint.textContent.includes('暂不')||
           !document.querySelector('#detail').textContent.includes('近期有回落')||
           !document.querySelector('#profileName').textContent.includes('布局「草稿布局」'))return false;
        Object.assign(s,{forecastHeld:false,forecast:8,forecastRate:.375});
        memoryReadout();renderDetails();
        if(hint.hidden||!hint.textContent.includes('8 秒')||
           !document.querySelector('#detail').textContent.includes('192 MiB/s'))return false;
        Object.assign(s,{commit:94.99987,limit:44,committed:41.7999428,forecast:1});
        memoryReadout();
        if(hint.dataset.reached!=='false'||!hint.textContent.includes('<1 MiB'))return false;
        Object.assign(s,{commit:95.01,forecast:0});
        memoryReadout();return hint.dataset.reached==='true'&&hint.textContent.includes('请先保存');
      }finally{Object.assign(s,copy);saved.profiles[model.page].name=old;liveHeading();renderDetails()}
    }),'separate repeated rises, near-term estimate and measured crossing without duplicating profile suffix');
    ok(await p.evaluate(()=>{
      const s=model.sample,copy={...s};
      const read=()=>{memoryReadout();return document.querySelector('[data-room="commit"] b').textContent};
      try{
        accept({sample:{severity:3,warning:'内存告急',capsuleMemory:['可提交','450','MiB']},aether:{}});
        if(read()!=='450 MiB')return false;
        accept({sample:{time:s.time+1},aether:{}});
        if(read()!=='450 MiB'||s.gpu!==copy.gpu||s.limit!==copy.limit)return false;
        accept({sample:{capsuleMemory:['可提交','420','MiB']},aether:{}});
        if(s.severity!==3||read()!=='420 MiB')return false;
        accept({sample:{warning:'恢复观察',capsuleMemory:null},aether:{}});
        return s.capsuleMemory===null&&s.severity===3&&read()!=='420 MiB';
      }finally{accept({sample:copy,aether:{}});delete s.capsuleMemory;memoryReadout()}
    }),'partial samples keep the precise critical balance, update only the label and explicitly clear on recovery');
    ok(await p.evaluate(()=>!document.querySelector('[data-room="commit"] b').textContent.includes('450 MiB')&&
      Math.abs(parseFloat(document.querySelector('[data-room="commit"] b').textContent)-(model.sample.limit-model.sample.committed))<.011),
      'the next normal telemetry sample removes critical-only fields and restores the current balance');
    ok(await p.evaluate(()=>interpretMask(8192|256).includes('同屏保护')&&!interpretMask(8192|256).some(t=>t.includes('已避让'))),
      'a protected playback path does not imply that the bar is hidden on this screen');
    ok(await p.evaluate(()=>['前台帧已失效','帧事件迟到','帧记录不全','正在加载'].every((text,i)=>
      interpretMask(1<<(22+i)).includes(text)&&!interpretMask(0).includes(text))),
      'the four frame context marks are independently readable without claiming a cause');
    // Use the same top-of-document view as the later pastroom screenshot.
    // The preceding alert intentionally scrolls to reveal the linked chart.
    await p.evaluate(()=>scrollTo(0,0));
    const position=()=>p.evaluate(()=>({y:$('#chart').getBoundingClientRect().top,scroll:scrollY}));
    const {y,scroll}=await position();
    await p.click('#extrema [data-jump="2"]');
    const frozenAt=await position();
    ok(Math.abs(y-frozenAt.y)<1&&Math.abs(scroll-frozenAt.scroll)<1,
      'freezing a visible peak neither moves the chart nor scrolls the document');
    ok(await p.evaluate(()=>paused&&series.available[pin]===Math.min(...series.available.filter(finite))),'free capacity targets minimum, not peak');
    ok(await p.evaluate(()=>series.room.length===series.time.length&&roomMarks().last.includes('450 MiB')&&
       document.querySelector('#detail').textContent.includes('450 MiB')&&
       !document.querySelector('[data-room="commit"] b').textContent.includes('450 MiB')),
       'the minimum has a historical 450 MiB commit balance while live readings continue');
    await chart.press('ArrowRight');
    await p.click('#leastRoom');
    ok(await p.evaluate(()=>series.room[pin]===450/1024&&
       document.querySelector('#leastRoom').disabled&&
       document.querySelector('#detail').textContent.includes('已达到')&&
       document.querySelector('#ribbonInfo').textContent.includes('95%')),'locate the minimum and the corresponding threshold observation');
    await shot('pastroom');
    await p.evaluate(()=>{
      const s=model.sample,copy={...s};
      try{
        Object.assign(s,{severity:3,warning:'内存告急',detail:'请立即保存工作'});liveHeading();
        document.querySelector('#alarm [data-charge]').click();
      }finally{Object.assign(s,copy);liveHeading()}
    });
    await p.waitForSelector('#charge[open] tbody td');await p.keyboard.press('Escape');
    await p.waitForFunction(()=>!chargeSnapshot&&!chargeDialog.open);
    ok(await p.evaluate(()=>paused&&series.room[pin]===450/1024&&!chargeSnapshot),
      'a live memory inquiry from a warning leaves the selected historical second intact');
    await p.click('[data-group="0"]');
    await p.click('#extrema [data-jump="0"]');
    ok(await p.evaluate(()=>paused&&series.cpu[pin]===Math.max(...series.cpu.filter(finite))),'peak navigation selects the original sample');
    await p.click('#reference');
    const a=await p.evaluate(()=>pin);
    await chart.press('Home');
    if(!a)await chart.press('End');
    ok(await p.evaluate(a=>anchor===a&&pin!==a&&document.querySelector('.delta b').textContent===difference(pin,'cpu')&&
       difference(pin,'cpu').includes('百分点'),a),'stored A, movable B and percentage-point deltas agree');
    const b=await p.evaluate(()=>pin);
    await p.click('#compareNote');
    ok(await p.evaluate(([a,b])=>anchor===b&&pin===a,[a,b]),'A and B can exchange roles');
    await p.click('[data-group="1"]');
    ok(await p.evaluate(([a,b])=>anchor===b&&pin===a&&paused,[a,b]),'both points persist across lane changes');
    ok(await p.evaluate(()=>{const keep=series.cpuTemp[anchor];try{
      series.cpuTemp[anchor]=null;return difference(pin,'cpuTemp')==='—';
    }finally{series.cpuTemp[anchor]=keep}}),'comparison never treats missing points as zero');
    await p.click('[data-group="0"]');
    const bounds=await chart.boundingBox();
    ok(Math.abs(y-bounds.y)<1,'no vertical chart jump on freeze at desktop width ('+y+' → '+bounds.y+')');
    await p.mouse.move(bounds.x+20,bounds.y+28);await p.mouse.down();
    await p.mouse.move(bounds.x+bounds.width*.62,bounds.y+32,{steps:10});await p.mouse.up();
    ok(await p.evaluate(()=>paused&&Math.abs(pin-selectedAt(geometry.w*.62))<=1),'drag scrubs the pinned sequence at the original time scale');
    const keep=await p.evaluate(()=>[anchor,pin]);
    await p.mouse.move(bounds.x+15,bounds.y+10);
    ok(await p.evaluate(([a,b])=>anchor===a&&pin===b&&document.querySelector('.track strong').textContent===num(series.cpu[pin]),keep),'passive hover cannot replace a pinned readout');
    await shot('compare');await exportPNG('comparison');
    await chart.press('Escape');
    ok(await p.evaluate(()=>!paused&&anchor===null&&series===model.series),'Escape releases both cursors and restores the live ring');
    await p.mouse.move(1,1);
    await p.click('#measureKeys');await p.waitForSelector('#shortcuts[open]');
    if(await p.locator('[data-guide="keyList"]').count())await p.click('[data-guide="keyList"]');
    ok((await p.innerText('#shortcuts')).includes('Shift'),'panning and keyboard reference available without leaving live view');
    await p.keyboard.press('Escape');
    await p.click('#byProgram');await p.waitForSelector('#charge[open] tbody td');
    ok(await p.evaluate(()=>document.querySelector('#chargePeriod').textContent.includes('6 / 38 组')&&
      document.querySelector('#chargePeriod').textContent.includes('60.1 秒')&&
      document.querySelector('#chargePeriod').getBoundingClientRect().bottom<=document.querySelector('#chargeTable table').getBoundingClientRect().top),
      'ranking coverage and comparison interval precede the first program');
    ok(await p.evaluate(()=>!('charges' in model.sample)&&chargeSnapshot.groups===38&&
      document.querySelector('#chargeRead strong').textContent.includes('16.21 GiB')&&
      document.querySelector('#charge tbody bdi').textContent==='simulation.exe'&&
      document.querySelector('#charge tbody tr td:last-child').textContent.includes('−126.4')&&
      document.querySelector('#charge tbody tr td:first-child small').textContent==='前台'),
      'private commit is requested separately with group totals, signed changes and the foreground mark');
    ok(await p.evaluate(()=>!document.querySelector('#chargeMachine').hidden&&
      document.querySelector('#chargeRead strong').textContent.includes('9.57 GiB')&&
      document.querySelector('#chargeTotals').textContent.includes('21 GiB')&&
      document.querySelector('#chargeCare').textContent.includes('只记录建议')&&
      !document.querySelector('#machineDetails').open),
      'current session resident bytes, all-session commit and read-only care state have separate labels');
    await p.click('#chargeMatch summary');
    // The native disclosure changes .open before its content becomes visible.
    await waitText('#chargeMatch','2 分 8 秒');
    ok(await p.evaluate(()=>{
      const box=document.querySelector('#chargeMatch'),t=box.innerText;
      return box.open&&t.includes('最近一局')&&t.includes('2.25 GiB')&&t.includes(clock(chargeSnapshot.care.match.time))&&
        t.includes('6 GiB')&&t.includes('96.4%')&&t.includes('累计')&&t.includes('2 分 8 秒')&&
        t.includes('0 次')&&t.includes('378 MiB')&&t.includes('1.25 GiB')&&!t.includes('持续');
    }),'recent match pairs the physical low point with its margin, commit, cumulative time and actual adjustments');
    await shot('chargeMatch');
    ok(await p.evaluate(()=>{
      const snap=chargeSnapshot,box=document.querySelector('#chargeMatch');
      try{
        const match={...snap.care.match,live:true,time:Date.now(),leagueUiMiB:0,browserMiB:'NaN',actions:1,lowSeconds:0};
        chargeSnapshot={...snap,care:{...snap.care,match}};displayCharge();
        if(!box.innerText.includes('本局')||!box.innerText.includes('1 次')||!box.innerText.includes('0 秒')||
           /Chrome|英雄联盟|NaN/.test(box.textContent))return false;
        match.time-=1800001;displayCharge();
        return box.hidden&&!box.open&&!box.querySelector('summary').textContent&&!box.querySelector('dl').textContent&&
          !chargeSnapshot.care.match;
      }finally{chargeSnapshot=snap;displayCharge()}
    }),'live match hides unobserved resident groups and releases expired measurements after thirty minutes');
    await p.click('[data-rank="residentMiB"]');
    ok(await p.evaluate(()=>document.querySelector('#charge tbody bdi').textContent==='browser.exe'&&
      document.querySelector('#charge tbody td:nth-child(4)').textContent.includes('3.06 GiB')&&
      document.querySelector('#charge [aria-sort] button').dataset.rank==='residentMiB'),
      'private resident, commit and growth can have different leaders');
    await p.click('#machineDetails summary');
    ok(await p.evaluate(()=>document.querySelector('#machineDetails').open&&
      document.querySelector('#machineDetails summary').textContent.includes('219 个进程')&&
      document.querySelector('#machineDetails dl').textContent.includes('12 GiB')&&
      document.querySelector('#machineDetails dl').textContent.includes('768 MiB')&&
      document.querySelector('#machineDetails dl').textContent.includes('96 MiB')&&
      document.querySelector('#machineDetails dl').textContent.includes('1.3 MiB')),
      'machine breakdown includes the resident total, WSL subset, system page tables and observed sample drift');
    await shot('chargeCounters');
    await p.click('#machineDetails summary');
    ok(await p.evaluate(()=>{
      const snap=chargeSnapshot;
      try{
        chargeSnapshot={...snap,periodMs:0,rows:[{...snap.rows[0],residentMiB:'NaN'},snap.rows[1]],
          machine:{...snap.machine,gapMiB:'NaN',pageTableMiB:null,wslMiB:0},
          care:{state:'观察中',detail:'仅作对照',target:'<b>idle</b>.exe',beforeMiB:900,nowMiB:820,seconds:17}};
        displayCharge();
        const care=document.querySelector('#chargeCare');
        if(document.querySelector('#charge tbody bdi').textContent!=='browser.exe'||
           document.querySelector('#charge tbody tr:last-child td:nth-child(4)').textContent!=='—'||
           document.querySelector('#chargeTotals div:last-child dd').textContent!=='—'||
           !document.querySelector('#machineDetails dl').textContent.includes('0 MiB')||
           /NaN/.test(document.querySelector('#charge').textContent)||care.querySelector('b')||
           !care.textContent.includes('<b>idle</b>.exe')||!care.textContent.includes('900 MiB → 820 MiB')||
           !care.textContent.includes('17 秒'))return false;
        chargeSnapshot.care={state:'已恢复',beforeMiB:900,nowMiB:'NaN',seconds:21};
        displayCharge();
        return !care.textContent.includes('idle')&&!care.textContent.includes('900')&&!care.textContent.includes('→');
      }finally{chargeSnapshot=snap;displayCharge()}
    }),'missing counters stay unknown, zero survives and a care comparison requires two measurements');
    await p.click('[data-rank="change"]');
    ok((await p.locator('#charge tbody bdi').first().textContent())==='worker.exe'&&
       (await p.locator('#charge [aria-sort]').textContent()).includes('净增'),
       'a smaller growing group sorts ahead of a larger stable group');
    await shot('charge');
    const chargeScreen=p.viewportSize();
    await p.setViewportSize({width:360,height:740});
    await shot('charge360');
    ok(await p.evaluate(()=>{
      const box=document.getElementById('charge');
      return box.scrollWidth<=box.clientWidth+1&&box.getBoundingClientRect().right<=innerWidth&&
          box.querySelector('#chargeRead strong span').getClientRects().length===1&&
          box.querySelector('#refreshCharge').getBoundingClientRect().bottom<=innerHeight&&
          [...box.querySelectorAll('td,th')].every(el=>el.scrollWidth<=el.clientWidth+2);
    }),'the private commit table fits a 360 px viewport without clipping program names or units');
    await p.setViewportSize(chargeScreen);
    ok(await p.evaluate(()=>{
      const snap=chargeSnapshot;
      try{
        chargeSnapshot={time:snap.time,groups:1,sessionMiB:1,periodMs:0,rows:[{miB:1,change:2,count:1,name:'<b>echo</b>.exe'}]};
        displayCharge();
        return document.querySelector('#charge tbody bdi').textContent==='<b>echo</b>.exe'&&
           document.querySelector('#charge tbody tr td:last-child').textContent==='—'&&
           document.querySelector('#chargeMachine').hidden&&document.querySelector('#chargeCare').hidden&&
           document.querySelector('#charge [data-rank="residentMiB"]').disabled&&
           document.querySelector('#charge [data-rank="change"]').disabled;
      }finally{chargeSnapshot=snap;displayCharge()}
    }),'unknown growth is not zero and a local image name always remains text');
    const oldCharge=await p.evaluate(()=>chargeSnapshot.time);
    await p.click('#refreshCharge');
    await p.waitForFunction(stamp=>chargeSnapshot?.time>stamp,oldCharge);
    await p.keyboard.press('Escape');
    await p.waitForFunction(()=>chargeSnapshot===null);
    ok(await p.evaluate(()=>!document.querySelector('#charge tbody').textContent&&
      !document.querySelector('#chargeCare').textContent&&!document.querySelector('#chargeTotals').textContent&&!dirty),
      'closing the read-only table releases program labels and leaves settings alone');
    await p.click('#memoryNote');await p.waitForSelector('#memoryHelp[open]');
    ok((await p.innerText('#memoryFigures')).includes('提交上限')&&
      await p.evaluate(()=>Math.abs(model.sample.limit-model.sample.committed-parseFloat(document.querySelector('[data-room="commit"] b').textContent))<.011),
      'physical availability and commit headroom have independent readings');
    await p.click('#goMemory');await p.click('[data-group="0"]');await p.evaluate(()=>scrollTo(0,0));
    const f=await chart.boundingBox();
    const xy=u=>[f.x+u*f.width,f.y+f.height*.3];
    await p.keyboard.down('Shift');await p.mouse.move(...xy(.22));await p.mouse.down();
    await p.mouse.move(...xy(.68),{steps:12});await p.mouse.up();await p.keyboard.up('Shift');
    ok(await p.evaluate(()=>paused&&anchor!==null&&pin-anchor>=120&&pin-anchor<=165&&
       document.querySelectorAll('#interval tbody tr').length===keys().length),'Shift drag freezes an interval and computes per-track statistics');
    ok(await p.evaluate(()=>{
      const {lo,hi,n,median}=intervalStats('cpu',anchor,pin);
      const order=series.cpu.slice(anchor,pin+1).sort((a,b)=>a-b);
      const m=order.length;
      return n===m&&order[0]===series.cpu[lo]&&order.at(-1)===series.cpu[hi]&&
        median===(order[Math.floor((m-1)/2)]+order[Math.floor(m/2)])/2;
    }),'interval median and extremes agree with the frozen raw samples');
    const extent=await p.evaluate(()=>[anchor,pin]);
    await p.click('#magnify');
    ok(await p.evaluate(([a,b])=>frameLimits()[0]===a&&frameLimits()[1]===b&&selectedAt(0)===a&&selectedAt(geometry.w)===b,extent),
       'horizontal zoom maps pointer endpoints to the two marks');
    await chart.press('Home');await chart.press('ArrowLeft');
    ok(await p.evaluate(()=>pin===measureBounds[0]),'keyboard scrubbing respects zoom bounds');
    await chart.press('End');await p.click('#fitScale');
    ok(await p.evaluate(()=>localAxis&&geometry.spans[0][0]>0&&geometry.spans.every(([lo,hi],j)=>
       series[geometry.ids[j]].slice(anchor,pin+1).every(v=>!finite(v)||v>=lo&&v<=hi))),
       'each local scale contains every visible sample');
    ok(await p.evaluate(()=>[...document.querySelectorAll('.delta b small')].every(el=>el.textContent!=='百分点'||
      (el.offsetHeight<24&&el.scrollWidth<=el.parentElement.parentElement.clientWidth+2))),'percentage point suffix fits as one unit');
    await shot('measure');
    await p.click('[data-room="commit"]');
    ok(await p.evaluate(([a,b])=>group===7&&domain===2&&paused&&anchor===a&&pin===b&&localAxis&&measureBounds[0]===a&&measureBounds[1]===b,extent),
      'the memory shortcut changes the metric without discarding A, B, zoom or the freeze');
    await p.click('[data-group="0"]');await p.evaluate(()=>scrollTo(0,0));
    await p.click('#fitScale');await p.click('#magnify');
    ok(await p.evaluate(([a,b])=>measureBounds===null&&anchor===a&&pin===b&&!localAxis,extent),'restoring both scales leaves the marks untouched');
    const jump=await p.locator('[data-moment]').first().getAttribute('data-moment');
    await p.locator('[data-moment]').first().click();
    ok(await p.evaluate(j=>pin===+j,jump),'interval extreme places B at the matching observation');
    await chart.press('Escape');await p.evaluate(()=>scrollTo(0,0));
    ok(await p.evaluate(()=>series.signals.length===series.time.length&&signalEdges.length>3&&!document.querySelector('#ribbon').hidden),
      'state changes and telemetry consume the same time base');
    await p.click('#nextEdge');ok(await p.evaluate(()=>paused&&signalEdges.includes(pin)),'jump to a recorded state change');
    await chart.press('Escape');
    await p.hover('#followCore');
    const displayed=await p.evaluate(()=>+document.getElementById('followCore').dataset.target);
    const then=await p.evaluate(()=>model.tick);
    await p.waitForFunction(k=>model.tick>k,then);
    await p.click('#followCore');await p.mouse.move(1,1);
    ok(await p.evaluate(id=>id>=0&&id===coreLock&&document.querySelector('#followCore').textContent==='取消跟踪',displayed),
       'wide follow action pins the proposed processor across a tick');
    await p.click('#followCore');await p.mouse.move(1,1);
    ok(await p.evaluate(()=>coreLock===-1&&[...document.querySelectorAll('.heat')].every(h=>{
      const a=h.children;for(let j=1;j<a.length;j++)if(a[j].getBoundingClientRect().left-a[j-1].getBoundingClientRect().right>.5)return false;
      return true;
    })),'the same action releases the processor, and there are no gaps between small targets');
    ok(await p.evaluate(()=>{
      const sample=model.sample,src=series.cpu,i=series.time.length-1,cpu=sample.cpu,t=sample.time,v=src[i];
      try{
        sample.cpu=38.151;sample.time=series.time[i];src[i]=38.15;draw();
        return document.querySelector('.track strong').textContent+' %'===document.querySelector('#detail dd').textContent;
      }finally{sample.cpu=cpu;sample.time=t;src[i]=v;draw()}
    }),'the track and table round the same instant from the same series');
    await p.click('#cores [data-core="2"]');await p.mouse.move(1,1);
    await p.waitForFunction(()=>document.querySelector('#coreRead').textContent.includes('CPU 2'));
    const cpuTurn=await p.evaluate(()=>model.tick);
    await p.waitForFunction(k=>model.tick>k,cpuTurn);
    ok(await p.evaluate(()=>coreLock===2&&document.querySelector('[data-core="2"]').getAttribute('aria-pressed')==='true'&&
       document.querySelector('#coreRead').textContent.includes('CPU 2')),'core selection survives a live update');
    await p.locator('[data-core="2"]').press('ArrowRight');
    ok(await p.evaluate(()=>document.activeElement.dataset.core==='3'&&coreLock===2),'keyboard inspects neighbor without replacing selected processor');
    await p.click('[data-core="2"]');await p.mouse.move(1,1);
  }
  await p.evaluate(()=>{
    window.canvasResets=0;
    const observer=new MutationObserver(records=>window.canvasResets+=records.length);
    [document.querySelector('#chart'),document.querySelector('#cursor')].forEach(c=>observer.observe(c,{attributes:true,attributeFilter:['width','height']}));
  });
  const box=await chart.boundingBox();
  await p.mouse.move(box.x+30,box.y+55);
  await p.mouse.move(box.x+box.width-30,box.y+70,{steps:28});
  await p.waitForSelector('#tip:visible');
  ok(await p.evaluate(()=>window.canvasResets===0),'pointer movement does not reallocate either canvas backing store');
  for(let i=0;i<7;i++)await p.click('[data-group="'+i+'"]');
  await shot('media');
  ok(await p.evaluate(()=>['nvDec','nvEnc','mediaFps','mediaP99','fps','p99','down'].every(id=>geometry.ids.includes(id))
    &&document.querySelector('#axis').textContent.includes('视频原片')),'separate playback, foreground and decoder lanes with attribution limits');
  if(fixture){
    ok(await p.evaluate(()=>series.mediaFps.at(-1)<70&&series.fps.at(-1)>200&&series.mediaP99.at(-1)>series.p99.at(-1)),
      'background playback does not overwrite foreground metrics');
    ok(await p.evaluate(()=>{
      const shown=model.overlayState;
      try{
        if(!model.sample.overlayProtected||shown!=='visible'||!document.querySelector('#profileName').textContent.includes('悬浮条可见'))return false;
        for(const [key,label] of [['avoiding','悬浮条已避让'],['hidden','悬浮条已隐藏'],['peek','临时查看中']]){
          model.overlayState=key;liveHeading();
          if(!document.querySelector('#profileName').textContent.includes(label))return false;
        }
        return true;
      }finally{model.overlayState=shown;liveHeading();}
    }),'HUD visibility follows this display, including peek and manual hiding');
    ok(await p.evaluate(()=>{
      const prior=model.series;
      try{
        model.series=structuredClone(prior);
        appendRows({rows:[],frameTail:300,mediaTail:0});
        return model.series.mediaFps.every(v=>v===null)&&model.series.fps.at(-1)===prior.fps.at(-1);
      }finally{model.series=prior}
    }),'new media stream invalidates only playback history');
    fs.writeFileSync(path.join(dir,'test-data','pause-media'),'pause');
    await p.waitForFunction(()=>model.sample.mediaPresenterPid===0);
    ok(await p.evaluate(()=>series.mediaFps.at(-1)===null&&series.fps.at(-1)>200&&document.querySelector('.track strong').textContent==='—'),
       'missing playback reports a gap without borrowing foreground frames');
    fs.writeFileSync(path.join(dir,'test-data','switch-media'),'switch');
    await p.waitForFunction(()=>model.sample.mediaPresenterPid===1004);
    ok(await p.evaluate(()=>model.mediaTail<=3&&series.mediaP99.at(-1)>14&&series.mediaFps[0]===null&&series.fps[0]>200
        &&document.querySelector('#mediaPid').textContent.includes('1004')),
      'real ring invalidation and delta transport preserve foreground on media PID change');
    await p.click('[data-group="4"]');
    ok(await p.evaluate(()=>{
      const s=model.sample, saved={...s};
      try{
        s.diskCount=1;s.disk1Label='Z';draw();
        return keys().join(',')==='disk1Read,disk1Write'&&document.querySelector('#tracks').textContent.includes('Z 读取')
          &&slotData({id:'drives',seconds:60},126).name==='Z 盘';
      }finally{Object.assign(s,saved);draw()}
    }),'single-disk mapping uses current volume and omits nonexistent secondary disk');
    await p.click('[data-group="6"]');
  }
  await p.selectOption('#scale','slow');await p.waitForFunction(()=>!switching&&range==='slow');
  ok(await p.evaluate(()=>!('cpuPowerStamp' in series)&&!('cpuPowerWindowMs' in series)&&!('cpuPowerSource' in series)),
     'a five-second average is never given a single hardware interval');
  ok(await p.evaluate(()=>document.querySelector('#readMode').textContent==='5 秒均值'&&document.querySelector('#detailTitle').textContent==='实时读数'),
    'five-second means and live readings are visibly distinct');
  await p.waitForFunction(()=>model.series.time.length>0);
  await p.click('#pause');
  if(fixture)ok(await p.evaluate(()=>series.signals.length===series.time.length&&series.signals.some(v=>v&512)),
    'slow ring retains short audio events within a five-second bucket');
  const pausedAt=await p.locator('#timestamp').innerText();
  await p.waitForTimeout(1200);
  ok(await p.evaluate(()=>paused&&series!==model.series)&&pausedAt===await p.locator('#timestamp').innerText(),'pause freezes history while live telemetry continues');
  await p.click('#pause');
  await p.selectOption('#scale','fast');await p.waitForFunction(()=>range==='fast'&&!switching);
  for(let i=0;i<7;i++)await p.selectOption('#domain',String(i));
  ok((await p.locator('#detail').innerText()).includes('音量'),'seven detail groups');
  if(!fixture){
    await p.click('#byProgram');
    await p.waitForSelector('#charge[open] tbody td',{timeout:17000});
    ok(await p.evaluate(()=>!('charges' in model.sample)&&chargeSnapshot.sessionMiB>0&&
      chargeSnapshot.rows.length>0&&chargeSnapshot.rows.length<=15&&
      chargeSnapshot.rows.every(r=>typeof r.name==='string'&&r.name.length>0&&r.miB>=0&&r.count>0)&&
      chargeSnapshot.rows.reduce((total,r)=>total+r.miB,0)<=chargeSnapshot.sessionMiB+.02),
      'session totals and bounded private commit table survive native sampler, desktop and controller');
    const counts=await p.evaluate(()=>({
      time:chargeSnapshot.time,sessionMiB:chargeSnapshot.sessionMiB,residentMiB:chargeSnapshot.residentMiB,
      machine:chargeSnapshot.machine,care:chargeSnapshot.care?.state,
      resident:chargeSnapshot.rows.every(r=>r.residentMiB>=0&&Number.isFinite(r.residentMiB))
    }));
    ok(counts.resident&&counts.residentMiB>0&&counts.care&&counts.machine?.processes>0&&
      counts.machine.privateMiB>0&&counts.machine.totalMiB>0&&counts.machine.residentMiB>0&&
      (counts.machine.gapMiB===null||Math.abs(counts.machine.totalMiB-counts.machine.privateMiB-counts.machine.gapMiB)<.003),
      'live machine counters, exact arithmetic, care and private resident fields survive the native bridge');
    fs.writeFileSync(path.join(dir,'machine.json'),JSON.stringify(counts,null,2));
    await p.keyboard.press('Escape');await p.waitForFunction(()=>chargeSnapshot===null);
  }
  if(fixture){
    await p.locator('.event').first().click();
    await p.waitForSelector('#archiveNote:visible');
    ok((await p.locator('#archiveNote').innerText()).includes('CPU 温度'),'hardware incident replay');
    ok(await p.evaluate(()=>eventReplay()&&pin===60&&series.time[pin]===Math.floor(archive.stamp/10000)*10000+5000&&
      document.querySelector('#timestamp').textContent===recorderTime(pin)&&recorderTime(pin).includes('–')&&
      document.querySelector('#eventJump time').textContent.includes(clock(archive.stamp))&&
      document.querySelector('#detailTitle').textContent.includes('时段')&&
      document.querySelector('#detail').textContent.includes('.100')&&document.querySelector('#detail').textContent.includes('.300')&&
      geometry.eventX===geometry.x(archive.stamp)&&keys().join(',')==='cpuTemp,gpuTemp'&&
      document.getElementById('emptyTracks').textContent.includes('显存结温')),
      'event time, per-metric timestamps and the 10-second display cell stay distinct with missing tracks disclosed');
    await p.click('#back');await p.click('#eventJump');
    ok(await p.evaluate(()=>activeSample()===60&&document.getElementById('eventJump').disabled),
      'event mark returns to its half-open cell instead of nearest midpoint');
    await shot('incident');
    await p.click('[data-prior][data-metric="dpc"]');
    ok(await p.evaluate(()=>activeSample()===59&&group===5&&domain===0&&series.dpc[59]>8&&
       document.querySelector('#detail').textContent.includes('8.8')),
       'pre-event DPC peak opens the right reading and track');
    await p.click('#eventJump');await p.click('[data-prior][data-metric="gpuTemp"]');
    ok(await p.evaluate(()=>group===1&&domain===1&&activeSample()<60&&
      series.gpuTemp[activeSample()]===Math.max(...series.gpuTemp.slice(0,60))),
      'pre-event GPU peak selects the GPU table without crossing into the event cell');
    const eventViewport=p.viewportSize();
    await p.setViewportSize({width:360,height:760});
    await p.click('#eventJump');await p.click('#reference');
    await p.click('#back');
    ok(await width()<=360&&await p.evaluate(()=>anchor===60&&pin===59&&document.querySelector('#compareNote').textContent.includes('–')),
      'both intervals fit at 360 px, including the event row');
    await shot('incident360');await p.setViewportSize(eventViewport);
    await p.click('#pause');
    ok(await p.evaluate(()=>!eventReplay()&&!paused&&document.querySelector('#memoryRoom').nextElementSibling.matches('#live>.columns')),
       'live memory readings return above the current details');
  }
  await p.click('#lastgame');await p.waitForSelector('[data-peak]');
  const caption=await p.locator('#caption').innerText();
  ok(/内存记录|本地记录|最近保存/.test(caption),'gameplay provenance');
  ok((await p.locator('#archiveNote').innerText()).includes('1% Low 中位数'),'gameplay summary includes 1% low');
  ok((await p.locator('#scale option:checked').innerText()).includes('游戏'),'game replay shows its sampling interval');
  ok((await p.locator('#health').innerText()).includes('实时'),'live status separated from historical sample');
  await shot('game');
  if(fixture){
    ok(await p.evaluate(()=>series.p99.every((ms,i)=>!finite(ms)||series.low[i]*ms<=1001)&&
        series.p99.indexOf(Math.max(...series.p99))!==series.low.indexOf(Math.min(...series.low))&&
        series.low.indexOf(Math.min(...series.low))!==series.commit.indexOf(Math.max(...series.commit))),
        'one interval stream yields consistent P99 and 1% Low, with distinct timing and memory peaks');
    ok(await p.evaluate(()=>gameCadence([1000,4000,7000,10000,15000])===3000&&
        gameCadence([1000])===null&&gameCadence([2000,3000,6000])===2000&&
        !document.getElementById('ribbon').hidden),'replay uses observed intervals and saved markers');
    ok(await p.evaluate(()=>document.querySelector('#memoryRoom').previousElementSibling.matches('#live>.columns')&&
      document.querySelector('#memoryRoom h2').textContent.includes('当前')&&document.querySelector('#byProgram').textContent.includes('当前')),
      'current process access follows all historical readings in a replay');
    await p.click('[data-room-peak]');
    ok(await p.evaluate(()=>group===7&&series.room[activeSample()]===450/1024&&
        document.querySelector('#archiveNote').textContent.includes('2.25 GiB')&&
        document.querySelector('#roomAtCursor').textContent.includes('450 MiB')),
        'game replay locates headroom and physical availability at the same instant');
    await p.click('[data-low-peak]');
    ok(await p.evaluate(()=>group===2&&series.low[pin]===Math.min(...series.low.filter(finite))),
       'jump directly from the memory track to the lowest valid 1% low');
    await p.click('[data-commit-peak]');
    ok(await p.evaluate(()=>group===7&&series.commit[pin]===Math.max(...series.commit.filter(finite))),
       'game commit peak remains independently selectable');
    await p.click('[data-peak]');
    ok(await p.evaluate(()=>group===2&&series.p99[pin]===Math.max(...series.p99.filter(finite))),
       'highest P99 reopens the correct frame track after inspecting memory');
  }
  const lastX=Math.floor((await chart.boundingBox()).width)-12;
  await chart.click({position:{x:lastX,y:100}});
  const lastStamp=await p.locator('#timestamp').innerText();
  await chart.click({position:{x:7,y:100}});
  const firstStamp=await p.locator('#timestamp').innerText();
  ok(firstStamp!==lastStamp,'clicking either end selects distinct samples');
  await chart.press('ArrowRight');
  ok(firstStamp!==await p.locator('#timestamp').innerText(),'right arrow advances selected sample');
  const picked=await p.locator('#timestamp').innerText();
  await p.click('[data-group="1"]');
  ok(picked===await p.locator('#timestamp').innerText(),'shared timestamp across temperature and frame data');
  await p.click('[data-group="2"]');
  ok(await p.evaluate(()=>geometry.ids.join(',')==='fps,low,p99,spikes,mediaFps,mediaP99'&&geometry.y(0,0)<geometry.y(1,0)
      &&geometry.y(1,0)<geometry.y(2,0)&&geometry.y(2,0)<geometry.y(3,0)&&unit('p99')==='ms'&&unit('spikes')==='次'&&unit('mediaP99')==='ms'&&unit('mediaFps').toLowerCase()==='fps'),
    'independent physical axes for FPS, P99 and spikes');
  await exportPNG('chart');
  ok(picked===await p.locator('#timestamp').innerText(),'export preserves pinned point');
  await chart.press('Escape');
  ok(!await p.locator('#archiveNote').isVisible()&&!await p.locator('#scale').isDisabled(),'Escape returns to live view');
  await p.click('#lastgame');await p.waitForSelector('[data-peak]');
  await clickTab(3);
  ok((await p.locator('#scale option:checked').innerText()).includes('分钟'),'live range restored after leaving replay');
  await p.click('#undo');await waitText('#undo','恢复让路');
  ok(true,'manual pause reaches engine');
  await p.click('#undo');await waitText('#undo','撤销让路');
  ok(true,'manual resume reaches engine');
  await clickTab(0);
  await p.click('#report');
  await p.waitForFunction(()=>aetherOf().paused);
  ok(true,'negative feedback requests rollback and pause');
  if(fixture){
    ok(await p.evaluate(()=>document.querySelector('#target').textContent.includes('sample-worker.exe')&&
      /^[a-f0-9]{32}$/i.test(model.sample.learningTargetId)),'name displayed with an episode-specific confirmation handle');
    await p.click('#protect');await confirm(false);
    ok(!commands.includes('protect'),'cancel exemption without submitting');
    const mismatch=await p.evaluate(async()=>{
      try{await api('protect '+('0'.repeat(32)));return false}
      catch(e){return e.message.includes('已变化')}
    });
    ok(mismatch,'stale episode cannot protect another task');
    await p.click('#protect');await confirm(true);
    await p.waitForFunction(()=>!model.sample.learningTarget);
    ok(await p.locator('#protect').isDisabled(),'new exemption requires a concrete target');
  }
  await clickTab(3);
  await p.waitForSelector('#review:not([hidden])',{timeout:15000});
  ok(await p.locator('#reviewSample').isVisible() && (await p.locator('#reviewCount').innerText()).includes('条采样'),
    'feedback replay reached browser');
  if(fixture){
    ok((await p.locator('#reviewPeaks').textContent()).includes('1150.8 ms') &&
        (await p.locator('#reviewPlot .review-interval').count())===2,'one long interval visible alongside low P99 values');
    ok(await p.evaluate(()=>document.querySelectorAll('.gap-lane .review-interval').length===2&&
      !document.querySelector('.gap-lane i')&&document.querySelector('#reviewGapAt').textContent.includes('0.42 秒')&&
      document.querySelector('#reviewGapAt').textContent.includes('1150.8 ms')),
      'longest individual gaps have their own time lanes and label the offset to the nearest sample');
    await p.click('#reviewPeaks button:nth-child(2)');
    ok((await p.locator('#reviewAt').innerText()).includes('6.5'),'foreground peak selects the nearest observation');
    ok(await p.evaluate(()=>document.querySelector('#reviewGapAt').textContent.includes('前 90 ms')),
       'the closest foreground sample precedes the end of the gap');
    await p.locator('#reviewSample').press('ArrowRight');
    ok(await p.locator('#reviewGapAt').isHidden(),'manual movement clears the gap relation');
    ok((await p.locator('#reviewAt').innerText()).includes('5.5'),'replay keyboard changes the sample');
    await p.locator('.review-rail').first().click({position:{x:2,y:5}});
    ok((await p.locator('#reviewAt').innerText()).includes('14.5'),'replay pointer respects the time axis');
    await p.selectOption('#reviewPick',{index:1});
    ok((await p.locator('#reviewReadout').textContent()).includes('缺测') && await p.locator('#reviewSample').isDisabled()
      && !(await p.locator('#reviewPeaks').textContent()).includes('1150.8'),'one sample does not borrow earlier timing or audio');
    await p.selectOption('#reviewPick',{index:0});
    await p.locator('#reviewPlot [data-stream="前台"]').press('Enter');
    ok(await p.evaluate(()=>document.querySelector('#reviewPeaks [data-stream="前台"]').getAttribute('aria-pressed')==='true'&&
        document.querySelector('#reviewGapAt').textContent.includes('前 90 ms')),
        'keyboard gap marker and the corresponding peak remain synchronized');
    await p.click('#reviewPeaks [data-stream="播放"]');
    await shot('feedback');
    await p.click('#reason summary');
    const beforeAudit=await p.evaluate(()=>model.tick);
    await p.waitForFunction(k=>model.tick>k,beforeAudit);
    ok(await p.locator('.reason-extra').evaluate(d=>d.open),'live audit refresh leaves the disclosure open');
    await p.click('#log [data-locate="0"]');
    ok(await p.evaluate(()=>tab===0&&paused&&Math.abs(series.time[pin]-Date.parse(history[0].time))<=1250),
      'audit can locate an actual nearby observation');
    await chart.press('Escape');await clickTab(3);await p.waitForSelector('#review:not([hidden])');
    await p.selectOption('#filter','targets');await p.fill('#search','SAMPLE-worker');
    ok(await p.evaluate(()=>{
      const rows=[...document.querySelectorAll('#log details:not([hidden])')];
      return rows.length===1&&history[+rows[0].querySelector('[data-exempt]').dataset.exempt].target==='sample-worker.exe';
    }),'filters preserve the original exemption target and ignore case');
    await p.fill('#search','no-such-entry');
    ok(await p.locator('#noMatch').isVisible(),'empty search is distinct from no decisions');
    await p.click('#clearFilter');
    ok(await p.evaluate(()=>document.querySelectorAll('#log details:not([hidden])').length===history.length),'clearing filters restores every item');
  }
  if(!fixture){
    await p.waitForFunction(()=>document.querySelector('#log').textContent.includes('卡顿时段回看'),null,{timeout:15000});
    const evidence=await p.locator('#log details').filter({hasText:'卡顿时段回看'}).first().textContent();
    ok(evidence.includes('反馈前 15 秒')&&evidence.includes('播放帧时间')&&evidence.includes('悬浮条回报')&&
       evidence.includes('音频中断')&&!evidence.includes('.exe'),'feedback context reaches the native decision log without an application name');
  }
  await p.click('#undo');await waitText('#undo','撤销让路');
  await clickTab(1);await p.waitForSelector('#preview .rendered');
  const previous=config();
  ok((await p.locator('[data-path=monitor] option').count())>=1,'monitor selection');
  await p.click('[data-profile="0"]');await p.waitForSelector('#preview .rendered');
  if(fixture){
    const dodge=p.locator('[data-path="dodge"]'),fixed=p.locator('[data-path="horizon.pinned"]');
    const dodgeBefore=await dodge.isChecked();
    await fixed.check();
    ok(await dodge.isDisabled()&&await dodge.isChecked()===dodgeBefore&&
       await dodge.evaluate(el=>el.closest('label').textContent.includes('未固定展开时生效'))&&
       await fixed.evaluate(el=>el===document.activeElement),'pinning suspends collapse, preserves its choice and keeps keyboard focus');
    await fixed.uncheck();
    ok(await dodge.isEnabled()&&await dodge.isChecked()===dodgeBefore,'unpinning restores the exact collapse choice');
    await p.fill('[data-path="profiles.0.name"]','新名称');
    await p.click('[data-profile="1"]');
    ok(await p.evaluate(()=>page===1&&config.profiles[0].name==='新名称'),'renaming a layout does not eat the next profile click');
    await p.click('[data-profile="0"]');
    const radius=p.locator('[data-path="profiles.0.cut"]');
    await radius.press('Home');await radius.press('ArrowRight');
    await p.click('#themes [aria-pressed=true]');
    ok(await p.evaluate(()=>config.profiles[0].cut===1),'clicking the selected theme preserves custom material values');
    const priorWrites=commands.filter(c=>c==='save').length;
    await p.click('#draft');
    ok(await p.evaluate(()=>document.querySelector('#edits').textContent.includes('新名称')&&document.querySelector('#edits').textContent.includes('1 DIP')),
       'draft review exposes name and geometry changes');
    await p.keyboard.press('Escape');
    ok(commands.filter(c=>c==='save').length===priorWrites,'reviewing changes never applies them');
    await p.click('#resetMat');
    ok(await p.evaluate(()=>config.profiles[0].cut===-1),'the explicit material reset still works');
    await p.click('#discard');await confirm(true);await waitText('#save','已同步');
  }
  await shot('workshop');
  await p.selectOption('#pillLeft','cpuPower');
  await p.selectOption('#pillRight','cpuTemp');
  ok(await p.evaluate(()=>config.profiles[page].pillLeft==='cpuPower'&&config.profiles[page].pillRight==='cpuTemp'&&
    JSON.stringify(config.profiles[page].slots)===JSON.stringify(saved.profiles[page].slots)&&dirty)&&
    JSON.stringify(previous)===JSON.stringify(config()),
    'compact power and temperature are a draft independent of expanded slots and the on-disk settings');
  await p.click('#pillSwap');
  await p.waitForFunction(()=>$('#pillLeft').value==='cpuTemp'&&$('#pillRight').value==='cpuPower');
  await shot('compact-power');
  for(const id of ['obsidian-glass','porcelain-light','tactical-oled']){
    await p.click('#themes button[data-theme="'+id+'"]');await p.waitForSelector('#preview .'+id+'.rendered');
    ok(await p.evaluate(()=>{
      const c=document.querySelector('#preview canvas');
      return c.height>=48&&c.width>=600&&c.getContext('2d').getImageData(Math.floor(c.width/2),20,1,1).data[3]>80;
    }),'client-side HUD preview '+id);
  }
  await exportPNG('preview','#savePreview');
  ok(!commands.includes('proof')&&!commands.includes('preview'),'preview and export never request native readback');
  await p.click('#themes button[data-theme="porcelain-light"]');
  await p.click('#add');await p.locator('.slot.active select').first().selectOption('gpuPower');
  await p.locator('.slot.active [data-move="-1"]').click();
  await p.dragAndDrop('#preview [data-slot="1"]','#preview [data-slot="3"]');
  const canPin=await p.locator('#useProfile').isEnabled();
  if(canPin)await p.click('#useProfile');
  if(fixture&&canPin)ok(await p.locator('#useProfile').isDisabled()&&
    (await p.locator('#useProfile').textContent()).includes('待应用此布局'),'pending layout announces the draft');
  await save();
  if(fixture){
    await p.waitForFunction(()=>document.querySelector('#useProfile:disabled')?.textContent.includes('正在使用')&&config.auto===false&&page===0);
    await p.click('[data-profile="1"]');
    ok(await p.locator('#useProfile').isEnabled(),'another layout can replace a pinned one');
    await p.click('[data-profile="0"]');
  }
  const edited=config();
  ok(edited.profiles[0].pillLeft==='cpuTemp'&&edited.profiles[0].pillRight==='cpuPower'&&
    edited.profiles.slice(1).every((v,i)=>v.pillLeft===(previous.profiles[i+1].pillLeft??'cpu')&&
      v.pillRight===(previous.profiles[i+1].pillRight??'gpu'))&&
    await p.evaluate(async()=>{
      const result=(await api('init')).config;
      return result.profiles[0].pillLeft==='cpuTemp'&&result.profiles[0].pillRight==='cpuPower'&&
        result.revision===config.revision;
    }),'compact readings survive native validation, saving and an independent readback for the edited profile only');
  ok(edited.profiles[0].slots.length===previous.profiles[0].slots.length+1&&edited.profiles[0].theme==='porcelain-light'&&
    edited.profiles[0].slots[3].id===previous.profiles[0].slots[1].id,'native configuration matches drag order and theme');
  await p.waitForFunction(()=>document.documentElement.dataset.theme==='porcelain-light');
  await clickTab(0);await shot('light');
  await clickTab(2);
  {
    const trialSnapshot=JSON.stringify(config());
    const savesAtEntry=commands.filter(c=>c==='save').length;
    const settled=async()=>p.waitForFunction(()=>trialDialog.open&&trialDialog.getAttribute('aria-busy')==='false'&&trialResult?.serial>0);
    await p.click('#tryRules');await settled();
    ok(await p.evaluate(()=>trialResult.points.length>0&&trialResult.points.length<=300&&trialDraft.dryRun&&!dirty),
      'real trial endpoint captures at most 300 readings without creating a draft');
    const firstSerial=await p.evaluate(()=>trialSerial);
    await p.selectOption('#trialFields [data-param=metric]','cpu');
    for(const [k,v] of [['threshold',38],['release',30],['seconds',2],['releaseSeconds',5]])
      await p.fill('#trialFields [data-param='+k+']',String(v));
    await settled();
    ok(await p.evaluate(s=>trialResult.metric==='cpu'&&trialSerial===s&&trialDraft.threshold===38&&trialDraft.release===30,firstSerial),
      'parameter edits use the very same frozen snapshot');
    if(fixture){
      ok(await p.evaluate(()=>trialResult.opens>=2&&trialResult.closes>=1&&
        document.querySelectorAll('[data-hit]').length===trialResult.opens+trialResult.closes),
        'trigger and release times each point to one transition');
      await p.locator('[data-hit].end').first().click();
      ok(await p.evaluate(()=>trialResult.points[trialAt][4]&&document.querySelector('#trialCursor').textContent.includes('解除')),
        'release target sets the matching cursor');
      await p.locator('#trialChart').press('Home');await p.locator('#trialChart').press('ArrowRight');
      ok(await p.evaluate(()=>trialAt===1),'trial cursor responds to Home and arrows');
      await shot('trial');
      const pos=async()=>p.evaluate(()=>{
        const c=document.querySelector('#trialChart').getBoundingClientRect();
        return [c.x+45,c.y+trialPlot.y(trialDraft.threshold)];
      });
      let [x,y]=await pos();
      const trialCount=commands.filter(c=>c==='trial').length;
      await p.mouse.move(x,y);await p.mouse.down();await p.mouse.move(x,y-17,{steps:6});
      ok(await p.evaluate(()=>!!trialDrag&&trialDraft.threshold>38&&document.querySelector('#useTrial').disabled)&&
        commands.filter(c=>c==='trial').length===trialCount,'drag previews the boundary without sending intermediate requests');
      await p.keyboard.press('Escape');await p.mouse.up();
      ok(await p.evaluate(()=>trialDialog.open&&!trialDrag&&trialDraft.threshold===38&&!document.querySelector('#useTrial').disabled),
        'Escape cancels a boundary drag without discarding the trial');
      [x,y]=await pos();await p.mouse.move(x,y);await p.mouse.down();
      await p.mouse.move(x,y-11,{steps:6});await p.mouse.up();await settled();
      ok(await p.evaluate(s=>trialDraft.threshold>38&&trialDraft.release===30&&trialSerial===s&&!dirty,firstSerial)&&
        commands.filter(c=>c==='trial').length===trialCount+1,'release recalculates once and leaves the opposite threshold alone');
    }
    await p.fill('#trialFields [data-param=threshold]','23');await waitText('#trialRead','回退阈值');
    ok(await p.locator('#useTrial').isDisabled(),'invalid trial cannot be copied to the draft');
    await p.fill('#trialFields [data-param=threshold]','38');await settled();
    await p.click('#refreshTrial');await settled();
    ok(await p.evaluate(s=>trialSerial!==s,firstSerial),'explicit refresh allocates a different snapshot');
    await p.click('#useTrial');await p.waitForSelector('#trial',{state:'hidden'});
    ok(await p.evaluate(()=>dirty&&config.brain.rules[0].dryRun&&config.brain.rules[0].metric==='cpu'&&
      config.brain.rules[0].threshold===38&&saved.brain.rules.length===0)&&JSON.stringify(config())===trialSnapshot&&
      commands.filter(c=>c==='save').length===savesAtEntry,'trial is copied to a dry-run draft without any settings write');
    await p.click('[data-trial="0"]');await settled();await p.fill('#trialFields [data-param=threshold]','41');
    await p.keyboard.press('Escape');
    ok(await p.evaluate(()=>config.brain.rules[0].threshold===38),'closing an edited trial preserves the original draft');
    await p.click('#discard');await confirm(true);await waitText('#save','已同步');
    const gameMemory=p.locator('[data-path="brain.gameMemory"]');
    ok(await gameMemory.isChecked()&&await gameMemory.isDisabled()&&
      await p.evaluate(()=>ensureHorizon({brain:{}}).brain.gameMemory&&!ensureHorizon({brain:{gameMemory:false}}).brain.gameMemory),
      'legacy profiles default to game memory care while read-only mode blocks it and explicit opt-out survives');
    await p.click('[data-dry=false]');
    ok(!await gameMemory.isDisabled(),'game memory care is selectable when all three prerequisites are on');
    await gameMemory.uncheck();
    for(const control of ['games','memoryShield']){
      const required=p.locator('[data-path="brain.'+control+'"]');
      await required.click();
      ok(await gameMemory.isDisabled()&&!await gameMemory.isChecked(),'disabling '+control+' preserves game memory opt-out');
      await required.click();
    }
    await gameMemory.check();
    await p.click('#save');await waitText('#prompt','页面优先级');await confirm(false);
    ok(JSON.stringify(config())===trialSnapshot,'automatic mode remains off when its confirmation is cancelled');
    await p.click('#discard');await confirm(true);await waitText('#save','已同步');
    await p.click('[data-dry=false]');await gameMemory.uncheck();await p.click('[data-dry=true]');
    await save();
    ok(config().brain.dryRun&&config().brain.gameMemory===false&&
      await gameMemory.isDisabled()&&!await gameMemory.isChecked(),
      'individual game memory choice round trips through the server without enabling automatic execution');
  }
  await p.click('#newRule');await shot('rules');
  await p.fill('[data-path="brain.rules.0.threshold"]','50');
  await p.click('#save');await waitText('#toast','回退阈值');
  ok(!await p.locator('#save').isDisabled(),'invalid hysteresis preserves draft');
  await p.fill('[data-path="brain.rules.0.threshold"]','82');await save();
  ok(config().brain.rules[0].dryRun,'new custom rules default to dry run');
  if(fixture){
    const before=config();
    await p.fill('[data-path="brain.rules.0.id"]','');
    await clickTab(1);
    await p.click('#save');await waitText('#toast','规则名称');
    ok(config().revision===before.revision,'hidden tab draft still validated by the server');
    await p.click('#discard');await confirm(true);await waitText('#save','已同步');
    await p.locator('[data-path="reduceMotion"]').click();
    const saveCount=commands.filter(c=>c==='save').length;
    await p.evaluate(()=>{
      const original=api;
      api=cmd=>{
        if(!cmd.startsWith('save '))return original(cmd);
        api=original;
        return new Promise(resolve=>{window.finishSave=()=>resolve(original(cmd))});
      };
    });
    await p.click('#save');await p.keyboard.press('Control+s');
    ok(await p.evaluate(()=>saving&&document.querySelector('main').inert&&document.querySelector('#save').disabled),
      'a pending save blocks overlapping keyboard and pointer edits');
    await p.evaluate(()=>window.finishSave());await waitText('#save','已同步');
    ok(commands.filter(c=>c==='save').length===saveCount+1,'one server write after a slow save');
    ok(config().reduceMotion!==before.reduceMotion&&config().brain.rules[0].id===before.brain.rules[0].id,
      'discarded invalid controls on hidden tab never block a later save');
    await clickTab(2);
  }
  await p.fill('#whitelist','sample worker.exe, test.exe');
  await save();
  ok(config().brain.whitelist.join('|')==='sample worker.exe|test.exe','whitelist retains spaces in executable names');
  const job=p.locator('[data-path="brain.jobGovernor"]');
  ok(!await job.isChecked(),'job membership requires explicit opt-in');
  await job.check();await p.click('#save');await waitText('#prompt','作业组');await confirm(false);
  ok(config().brain.allowJobAssignment===false,'irreversible membership warning can be cancelled');
  await p.click('#discard');await confirm(true);await waitText('#save','已同步');
  ok(!await job.isChecked(),'discard restores saved switches');
  if(fixture){
    const baseline=JSON.stringify(config());
    await p.click('#resetLearning');await waitText('#prompt','负反馈');await confirm(false);
    await p.waitForSelector('#confirm',{state:'hidden'});
    ok(!commands.includes('resetlearn'),'no reset on first cancellation');
    await p.click('#resetLearning');await confirm(true);await waitText('#prompt','无法撤销');await confirm(false);
    await p.waitForSelector('#confirm',{state:'hidden'});
    ok(!commands.includes('resetlearn'),'no reset on second cancellation');
    await p.click('#resetLearning');await confirm(true);await waitText('#prompt','无法撤销');await confirm(true);
    await waitText('#toast','已提交重置请求');
    await p.waitForFunction(()=>model.sample.learnedWindows===0);
    ok(commands.filter(c=>c==='resetlearn').length===1&&await p.evaluate(()=>model.sample.negativeFeedback===1)
      &&JSON.stringify(config())===baseline,'reset submitted once, preserving feedback and all settings in fixture');
  }
  await clickTab(3);
  await p.waitForSelector('#log summary');await shot('audit');
  if(fixture){
    await clickTab(1);
    await p.fill('[data-path="profiles.0.name"]','草稿布局');
    await p.evaluate(async()=>{
      const c=await api('config');c.horizon.pinned=!c.horizon.pinned;await api('save '+JSON.stringify(c));
    });
    await p.waitForSelector('#conflict:visible');
    ok(await p.evaluate(()=>$('#layoutStatus').innerText.includes('待同步')&&$('#compareLayout').textContent.includes('原设置')&&
      !$('#useProfile').innerText.includes('正在使用')),'another window’s edits cannot be described as this window’s applied layout');
    await clickTab(0);await p.click('#vitalHealth');
    ok(await p.evaluate(()=>$('#guideFacts').innerText.includes('配置待同步')&&!$('#guideFacts').innerText.includes('已应用「')&&
      !$('#guideFacts').innerText.includes('自动温控已关')&&$('#profileName').textContent.includes('待同步')),
      'an outdated draft cannot claim the applied policy or thermal switch in an explanation');
    await p.keyboard.press('Escape');await clickTab(1);
    await p.click('#merge');await p.waitForSelector('#conflict',{state:'hidden'});await save();
    ok(config().profiles[0].name==='草稿布局'&&config().horizon.pinned===true,'three-way merge preserves a separate tray edit');
    await p.fill('[data-path="profiles.0.name"]','本地未应用');
    await p.evaluate(async()=>{
      const c=await api('config');c.profiles[0].name='另一窗口';await api('save '+JSON.stringify(c));
    });
    await p.waitForSelector('#conflict:visible');
    await p.click('#reload');await confirm(false);await p.waitForSelector('#confirm',{state:'hidden'});
    ok(await p.evaluate(()=>dirty&&config.profiles[0].name==='本地未应用'&&!$('#conflict').hidden),
      'cancelling a reload leaves the local edit and the conflict visible');
    await p.click('#reload');await confirm(true);await p.waitForSelector('#conflict',{state:'hidden'});
    ok(await p.evaluate(()=>!dirty&&config.profiles[0].name==='另一窗口'&&saved.profiles[0].name==='另一窗口'&&
      !$('#layoutStatus').textContent.includes('待同步')),'confirmed reload discards only the local draft and displays current settings');
  }
  if(fixture){
    fs.writeFileSync(path.join(dir,'test-data','open-updates'),'tray');
    await p.waitForSelector('#updates:visible');
    ok(commands.filter(c=>c==='hello').length===1,'tray navigates an existing controller without a second connection');
  }else await clickTab(4);
  await p.waitForFunction(()=>versionInfo!==null&&!versionPending);
  ok(!commands.includes('checkupdate')&&!commands.includes('upgrade'),'version page reads local state without initiating network activity');
  if(fixture){
    await p.click('#checkUpdate');await p.waitForSelector('#installUpdate:visible');
    ok((await p.locator('#releaseNotes').innerText()).includes('<测试文本>'),'version notes treated as plain text');
    // Do not save an apparent release announcement for the simulated update.
    await p.click('#installUpdate');await confirm(false);
    ok(!commands.includes('upgrade'),'update cancellation respects user choice');
    const mismatch=await p.evaluate(async()=>{
      try{await api('upgrade 4.0.1');return false}
      catch(e){return e.message.includes('已经变化')}
    });
    ok(mismatch,'stale version confirmation rejected before starting simulated update');
    const previousInstalls=commands.filter(c=>c==='upgrade').length;
    await p.click('#installUpdate');await confirm(true);
    await p.waitForSelector('#downloadStatus:visible');
    await p.waitForFunction(()=>document.querySelector('#progress').value>0);
    ok(commands.filter(c=>c==='upgrade').length===previousInstalls+1,'one install request and progress in simulated updater');
    await clickTab(1);
    ok(await p.locator('#updates').isVisible(),'a pending restart cannot strand new settings drafts');
    // Hold one stale read until after a real cancel request reaches the simulator.
    await p.evaluate(()=>{
      const original=api,stale=versionInfo;
      api=cmd=>{
        if(cmd!=='version')return original(cmd);
        api=original;
        return new Promise(resolve=>{window.lateReply=()=>resolve(stale)});
      };
      window.slowPoll=readVersion();
    });
    ok(await p.locator('#cancelUpdate').isEnabled(),'slow progress reads leave cancellation clickable');
    await p.click('#cancelUpdate');
    await p.waitForFunction(()=>versionInfo.state==='available'&&!versionPending);
    await p.evaluate(async()=>{window.lateReply();await window.slowPoll});
    ok(await p.evaluate(()=>versionInfo.state==='available')&&commands.filter(c=>c==='cancelupdate').length===1,
      'a late progress reply never restores a cancelled transfer');
    ok(await p.locator('#cancelUpdate').isHidden()&&await p.locator('#installUpdate').isEnabled(),'cancel during transfer permits an explicit retry');
    await p.click('#installUpdate');await confirm(true);
    await p.waitForFunction(()=>versionInfo.state==='downloading'&&!versionPending);
    const streamCount=commands.filter(c=>c==='stream').length;
    await p.evaluate(async()=>{
      const original=api;
      try{
        api=cmd=>cmd==='version'?Promise.reject(Error('模拟一次中断')):original(cmd);
        await readVersion();
        streamController.abort();
      }finally{api=original}
    });
    await p.waitForFunction(()=>connected&&versionInfo.state==='error');
    ok(commands.filter(c=>c==='stream').length>streamCount&&commands.filter(c=>c==='upgrade').length===previousInstalls+2,
      'a failed status read and dropped telemetry recover without a second install request');
    ok((await p.locator('#updateMessage').innerText()).includes('未更改'),'simulated update failure keeps current version visible');
    const checksBeforeRetry=commands.filter(c=>c==='checkupdate').length;
    await p.evaluate(async()=>{
      const original=api;
      try{
        api=cmd=>cmd==='version'?Promise.reject(Error('模拟持续中断')):original(cmd);
        for(let i=0;i<5;i++)await readVersion();
      }finally{api=original}
    });
    await p.click('#refreshVersion');await p.waitForFunction(()=>!versionPending&&versionFailures===0);
    ok(commands.filter(c=>c==='checkupdate').length===checksBeforeRetry&&commands.filter(c=>c==='upgrade').length===previousInstalls+2,
      'manual recovery reads local status only after retries are exhausted');
  }
  await p.reload();await p.waitForSelector('.track');
  ok(await p.evaluate(()=>model.testing&&connected),'refresh resumes local session with the per-tab key');
  if(fixture)await require('./StudioExperience.cjs')({p,ok,shot,clickTab,commands,dir});
  for(const w of [1600,1260,1050,820,780,420,390,360,320]){
    await p.setViewportSize({width:w,height:844});
    for(let i=0;i<5;i++){
      await clickTab(i);const actual=await width();
      if(actual>w||w===390&&i<2)await shot('w'+w+'t'+i);
      ok(actual<=w,'fit '+w+' tab '+i+' actual '+actual);
      if(fixture&&i===0){
        const spill=await p.evaluate(()=>{
          const issues=[];
          for(const [j,name] of Object.keys(groups).entries()){
            changeGroup(j);
            for(const el of document.querySelectorAll('.track')){
              if(el.scrollHeight>el.clientHeight+1||el.scrollWidth>el.clientWidth+1)issues.push(name+' '+el.innerText);
            }
          }
          changeGroup(0);
          return issues;
        });
        ok(spill.length===0,'trend labels and units fit all eight groups at '+w+' px '+spill.join(' / '));
      }
    }
  }
  ok(!offsite.length,'no external browser requests');
  ok(!errors.length,'no script errors');
  if(fixture){
    const styles=reads.flatMap(r=>r.contrast);
    const bad=styles.flatMap(s=>s.issues);
    const total=styles.reduce((n,s)=>n+s.count,0);
    ok(styles.length>=28&&total>500&&!bad.length,'day/night solid text and plot colours, '+total+' samples '+JSON.stringify(bad.slice(0,5)));
  }
 }catch(e){
   console.log('FAIL',String(e).replace(/[A-Fa-f0-9]{64}/g,'(redacted)'));
   await shot('fail');process.exitCode=1;
 }finally{
   console.log('Count',checks);
   await p.evaluate(()=>{if(typeof dirty!=='undefined')dirty=false}).catch(()=>{});
   await p.goto('about:blank');await browser.close();
 }
})()
