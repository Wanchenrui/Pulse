'use strict';
// StudioFixture only. Use the same Edge page, request log, contrast scanner and
// checks as Studio.cjs. Local simulations below restore every modified stream.
const fs=require('node:fs'),path=require('node:path');
module.exports=async function experience({p,ok,shot,clickTab,commands,dir}){
  const resize=(width,height=895)=>p.setViewportSize({width,height});
  const click=s=>p.click(s),key=k=>p.keyboard.press(k),see=s=>p.locator(s).isVisible();
  const pressed=s=>p.locator(s).getAttribute('aria-pressed').then(v=>v==='true');
  const check=async(fn,desc)=>ok(await p.evaluate(fn),desc);
  const cleanShot=async name=>{
    await p.evaluate(()=>{$('#toast').hidden=true;scrollTo(0,0)});
    await shot(name);
  };
  const csv=async selector=>{
    const [download]=await Promise.all([p.waitForEvent('download'),click(selector)]);
    const text=fs.readFileSync(await download.path(),'utf8');
    ok(text.charCodeAt(0)===0xfeff&&download.suggestedFilename().endsWith('.csv'),'UTF-8 BOM and CSV download for '+selector);
    return text.slice(1).split('\r\n');
  };
  const syncView=async()=>{
    await p.waitForFunction(async()=>{
      const a=(await api('init')).view,b=StudioView.options;
      return a&&Object.keys(b).every(k=>JSON.stringify(a[k])===JSON.stringify(b[k]));
    },null,{polling:160});
  };
  const start=commands.length,original=await p.evaluate(()=>JSON.stringify(saved));
  const stateFile=path.join(dir,'test-data','studio-view.json');
  const viewport=p.viewportSize();
  await clickTab(0);
  await resize(1440,960);
  await p.waitForFunction(()=>model.testing&&model.tick>0&&connected&&series.time.length>=100);
  await check(()=>!dirty&&group===0&&!paused&&range==='fast'&&$('#vitalStrip').childElementCount===4&&
    $$('#vitalStrip .spark path').length===3,'daily view has four live cards and three real trend insets');
  await cleanShot('studio-daily');
  for(const colorScheme of ['light','dark']){
    await p.emulateMedia({forcedColors:'active',colorScheme});
    await check(()=>{
      const tones=$$('.heat [data-core]:first-child').map(e=>getComputedStyle(e,'::before'));
      return tones.length===2&&tones.every(t=>t.backgroundColor===tones[0].backgroundColor&&t.forcedColorAdjust==='none');
    },'P and E core bars share system contrast in '+colorScheme+' forced colors');
  }
  await p.emulateMedia({forcedColors:'none',colorScheme:'light'});
  await click('#vitalCpu');
  await check(()=>keys().slice(0,2).join()==='cpu,cpuTemp'&&domain===0&&!dirty,'CPU overview selects sampled companion channels without a layout change');
  await click('#vitalGpu');
  await check(()=>keys().includes('gpu')&&keys().includes('p99')&&domain===1,'GPU card follows the matching foreground frame stream');
  await click('#vitalMem');
  await check(()=>group===7&&!window.customMetricIds&&domain===2,'memory card opens both independent kinds of headroom');
  await click('[data-group="0"]');
  await check(()=>{
    const {sample,aether}=model,old=connected;
    try{
      model.sample={...sample,cpu:0,cpuTemp:null,gpu:0,gpuTemp:null,available:0,committed:31.9999,limit:32,
        throttled:true,gpuThrottled:true};
      PulseResearch.updateVitals();
      const cards=$('#vitalStrip').innerText;
      const valid=cards.includes('热降频')&&$('#vitalCpu .vital-value').innerText==='0%'&&
        !$('#vitalCpu .vital-value').innerText.includes('°C')&&!$('#vitalMem .vital-value').innerText.includes('—');
      fault(new Error('fixture'));
      return valid&&$('#readMode').innerText==='上次采样'&&$('#vitalHealth').innerText.includes('连接中断');
    }finally{model.sample=sample;model.aether=aether;if(old)online();draw()}
  },'zero, missing temperatures, thermal throttling and last-known readings are distinct');
  await check(()=>{
    const s=model.sample;
    try{
      selectPoint(78);
      model.sample={...s,severity:2,warning:'测试预警',detail:'fixture'};
      fault(new Error('fixture'));
      const preserved=pin===78&&$('#health').textContent.includes('上次采样')&&$('#alarm').innerText.includes('上次采样')&&
        $('#vitalStrip').getAttribute('aria-label').includes('断开')&&$('.room-title').innerText.includes('上次采样')&&
        $('#pause').innerText.includes('退出定格');
      online();
      return preserved&&pin===78&&$('#health').textContent.includes('实时')&&$('#pause').innerText.includes('回到实时');
    }finally{model.sample=s;online();pause(false)}
  },'disconnection during a frozen alert labels stale readings and preserves the selection through reconnection');
  await check(()=>{
    const s=model.sample,a=model.aether,original=model.series,d=domain;
    try{
      const gpu=[...metricIds[1],...groups['流畅度']];
      model.sample={...s,gpu:null,gpuTemp:null,gpuLimitMask:null,gpuThrottleObserved:false,gpuThrottled:false,
        foregroundFrames:false,backend:'ETW 受限 (5)'};
      series=model.series={...original,...Object.fromEntries(gpu.map(id=>[id,original.time.map(()=>null)]))};
      $('#vitalGpu').click();domain=1;renderDetails();
      const known=group===0&&!window.customMetricIds&&$('#toast').textContent.includes('受限')&&
        $('#detail').innerText.includes('未采集')&&!$('#detail').innerText.includes('未检测到');
      changeGroup(6);
      if(!$('#axis').textContent.includes('受限')||!$('#axis').textContent.includes('视频原片'))return false;
      model.sample.gpuThrottleObserved=true;domain=1;renderDetails();
      return known&&$('#detail').innerText.includes('未检测到');
    }finally{model.sample=s;model.aether=a;series=model.series=original;domain=d;$('#toast').hidden=true;changeGroup(0)}
  },'a missing GPU and unobserved throttle flags do not create an empty chart or a false all-clear');
  await check(()=>{
    const original=series,a=model.aether,c=saved;
    try{
      series={...series,pCore:[],eCore:[],up:[],down:[],ping:[],proxyPing:[]};
      model.aether={...a,classes:a.classes.map(()=>1)};
      saved={...saved,direct:'',proxy:''};
      changeGroup(5);
      const homogeneous=keys().join()==='cpu,workerCores,dpc';
      changeGroup(3);
      return homogeneous&&$('#momentTitle').textContent.includes('暂无网络流量')&&$('#momentDetail').textContent.includes('探测已关闭');
    }finally{series=original;model.aether=a;saved=c;changeGroup(0)}
  },'a single core class keeps CPU load visible and empty network data explains disabled probes');
  await click('#followScene');
  await check(()=>group===6&&!dirty&&StudioView.options.followScene,'automatic mode starts on the current media scene');
  await check(()=>{
    const s=model.sample;
    try{
      $('#followScene').focus();markX=null;
      const feed=(scene,age)=>{
        model.sample={...s,scene,time:s.time+age,locked:false};StudioView.tick();
        return group;
      };
      const stable=[feed('Competitive',0),feed('Competitive',3000),feed('Daily',4000),
        feed('Competitive',5000),feed('Competitive',8000),feed('Competitive',9999),feed('Competitive',10000)];
      if(stable.join()!=='6,6,6,6,6,6,2')return false;
      selectPoint(75);
      if([feed('Compute',11000),feed('Compute',13500),feed('Compute',16000)].some(g=>g!==2))return false;
      pause(false);markX=5;
      if(feed('Compute',17000)!==2)return false;
      markX=null;
      return feed('Compute',18000)===5;
    }finally{model.sample=s;markX=null;if(paused)pause(false);draw()}
  },'scene changes require five stable seconds and defer to a frozen or hovered plot');
  await click('[data-group="0"]');
  ok(!await pressed('#followScene'),'manual channel choices turn off scene following');
  await check(()=>{
    const {sample,aether,series:r}=model;
    try{
      $('#followScene').focus();markX=null;
      model.sample={...sample,scene:'Competitive',foregroundFrames:false,mediaFps:null,frameCount:0,backend:'ETW 受限 (5)'};
      model.aether={...aether,currentFrames:false};
      series=model.series={...r,...Object.fromEntries(groups['流畅度'].map(k=>[k,r.time.map(()=>null)]))};
      StudioView.setFollow(true);draw();
      if(group!==0||!$('#vitalGpu .vital-sub').innerText.includes('帧采集受限'))return false;
      model.sample.foregroundFrames=true;model.aether.currentFrames=true;
      series.fps[series.time.length-1]=240;
      for(let n=0;n<6;n++){
        model.sample.time+=1000;StudioView.tick();
        if(n<5&&group!==0)return false;
      }
      return group===2&&!frameSourceLimited();
    }finally{model.sample=sample;model.aether=aether;series=model.series=r;changeGroup(0,true)}
  },'when ETW is restricted a game keeps readable hardware channels until valid frame data returns and stays stable');
  await check(()=>{
    const s=model.sample;
    try{
      model.sample={...s,locked:true,severity:0,brainAlert:0,warning:''};
      PulseResearch.updateVitals();
      return $('#vitalHealth').innerText.includes('暂停常规采样');
    }finally{model.sample=s;PulseResearch.updateVitals()}
  },'the locked screen takes priority over routine advice');
  await check(()=>{
    const channels=window.customMetricIds,original=series;
    try{
      window.customMetricIds=['battery','forecast'];
      series={...original,battery:original.time.map((_,i)=>i===75?13:93),forecast:original.time.map((_,i)=>i===76?22:360)};
      draw();
      return $('#momentTitle').innerText.includes('最低 13')&&$('#extrema').innerText.includes('22')&&
        $$('#extrema [data-jump]').every(e=>e.innerText.includes('最低'));
    }finally{window.customMetricIds=channels;series=original;draw()}
  },'battery and time-to-limit highlight the low end of each channel');
  for(const control of ['pointer','keyboard']){
    const result=await p.evaluate(control=>{
      selectPoint(100);
      const btn=$('#extrema [data-jump="0"]');
      const spot=Number(btn.dataset.stamp);
      const next=series.time.findIndex(t=>t!==spot);
      try{
        btn.dispatchEvent(control==='pointer'?new PointerEvent('pointerdown',{isPrimary:true,bubbles:true}):
          new KeyboardEvent('keydown',{key:' ',bubbles:true}));
        series.cpu[next]=100;draw();
        const changed=btn.dataset.stamp!==String(spot);
        btn.click();
        return changed&&series.time[activeSample()]===spot;
      }finally{pause(false)}
    },control);
    ok(result,'peak jump keeps the pressed timestamp when a higher point arrives during '+control+' activation');
  }
  await click('#inspectMoment');
  await check(()=>paused&&activeSample()>=0&&series!==model.series&&anchor===null,'summary takes a read-only snapshot at the advertised moment');
  await key('Escape');
  await click('#recentWindow');
  await check(()=>paused&&anchor!==null&&activeSample()>anchor&&series.time.at(-1)-series.time[anchor]<=30000&&
    series.time.at(-1)-series.time[anchor-1]>30000&&!$('#interval').hidden&&!$('.pro-stats').open,
    '30 second shortcut selects existing samples and keeps advanced statistics folded in daily mode');
  const frozen=await p.evaluate(()=>[model.tick,series.time[anchor],series.time[pin],$('#chart').getBoundingClientRect().top]);
  await p.waitForFunction(t=>model.tick>t,frozen[0]);
  ok(await p.evaluate(([,a,b,y])=>series.time[anchor]===a&&series.time[pin]===b&&
    Math.abs($('#chart').getBoundingClientRect().top-y)<1&&model.series.time.at(-1)>b,frozen),
    'SSE advances while both timestamps and the frozen plot remain stationary');
  await click('#proToggle');
  await p.waitForSelector('#interval .corr-item');
  await check(()=>$('#proBrainPanel').getBoundingClientRect().bottom<$('#chart').getBoundingClientRect().top&&
    $('#proQuality').innerText.includes('帧间隔')&&$('#proBrainPanel').innerText.includes('ln Λ')&&
    $$('.corr-item').length===16&&$$('.stat-card').length===4,'research reveals current telemetry, 4 channel distributions and the full 4×4 matrix');
  await click('#proHelp');ok((await p.locator('#telemetryHelp').innerText()).includes('16.67'),'frame cutoff and likelihood explanations available in place');
  await key('Escape');
  await click('#decodeSignal');
  await check(()=>$$('#signalGrid [data-flag]').length===20&&$('#signalContext').innerText.includes('调度')&&
    $('#signalTimestamp').innerText.includes('0x')&&$('#signalGrid [data-flag="11"]').classList.contains('on'),
    'signal inspector includes bit groups and all twenty independent flags');
  await cleanShot('signal-decoder');await key('Escape');
  await check(()=>{
    const b=$('#decodeSignal'),i=activeSample(),word=series.signals[i],stamp=signalTime(i);
    try{
      b.focus();
      b.dispatchEvent(new KeyboardEvent('keydown',{key:' ',bubbles:true}));
      series.signals[i]^=1<<11;
      readSignal(i);
      b.click();
      return $('#signalTimestamp').textContent===stamp+' · '+signalHex(word)&&
        $('#signalGrid [data-flag="11"]').classList.contains('on')===!!(word&(1<<11));
    }finally{$('#signalDetails').close();series.signals[i]=word;readSignal(i)}
  },'signal inspector shows the mask and time that were visible at the start of a press');
  await click('[data-analysis="pin"]');
  const baseLabel=await p.locator('.baseline-info b').innerText();
  ok(baseLabel==='基线'&&await see('[data-analysis="view"]'),'pin a local descriptive baseline without writing settings');
  await p.evaluate(()=>{anchor=72;selectPoint(114)});
  await check(()=>$('.baseline-info').innerText.includes('差值')&&$('.stat-value small').title.includes('百分点'),
    'baseline remains a snapshot across selections with percent changes labelled in points');
  await click('[data-analysis="view"]');
  await check(()=>$('.baseline-info').innerText.includes('基线原值'),'toggle between reference values and differences');
  await click('[data-analysis="view"]');
  const beforePair=await p.evaluate(()=>activeSample());
  await p.locator('.corr-item').nth(1).focus();
  await key('ArrowDown');await key('ArrowRight');
  ok(await p.evaluate(i=>activeSample()===i&&document.activeElement.matches('.corr-item')&&
    document.activeElement.getAttribute('aria-selected')==='true',beforePair),'matrix navigation does not move the chart cursor');
  await cleanShot('studio-research');
  const selectedCsv=await csv('[data-analysis="export"]');
  ok(selectedCsv.length===44&&selectedCsv[0].includes('SignalMask,SampleKind')&&
    selectedCsv[1].split(',')[0]===await p.evaluate(()=>new Date(series.time[anchor]).toISOString())&&
    selectedCsv.at(-1).split(',')[0]===await p.evaluate(()=>new Date(series.time[pin]).toISOString()),
    'selected CSV exports both inclusive ends and the original timestamps');
  await click('#magnify');
  const fullCsv=await csv('#exportCsv');
  ok(fullCsv.length===44&&fullCsv[0].split(',').length>selectedCsv[0].split(',').length+20&&
    fullCsv[0].includes('GpuPowerSensorISO'),'research window CSV includes off-panel signals while honoring zoom');
  await click('#magnify');
  await click('[data-analysis="clear"]');
  ok(!await see('.baseline-info'),'clear a baseline without changing the A–B selection');
  await key('Escape');
  await check(()=>!paused&&document.activeElement===$('#chart'),'Escape from a disappearing analysis control restores chart focus');

  await require('./StudioPairs.cjs')({p,check,ok,click,key,cleanShot,csv,resize});

  await check(()=>{
    const sample=model.sample,plane=model.aether,scale=range,d=domain;
    try{
      range='slow';domain=3;
      model.sample={...sample,fps:567.89,frameCount:180,foregroundFrames:true,p50:4,p95:10,p99:12,phiStutter:.00008};
      model.aether={...plane,p50:22,p95:34,phiStutter:.5,currentFrames:true,frameQuality:'Valid'};
      renderDetails();PulseResearch.updateProBrain();
      const sane=$('[data-pro="tail"]').textContent==='3×'&&$('[data-pro="phi"]').textContent==='<0.001'&&
        $('#detail').innerText.includes('4 / 10 ms')&&readingText('dpc',.0002)==='<0.01'&&readingText('dpc',0)==='0';
      model.aether.currentFrames=false;model.aether.frameQuality='ForegroundChanged';
      renderDetails();PulseResearch.updateProBrain();PulseResearch.updateVitals();
      const detail=$('#detail').innerText;
      return sane&&$('#proQuality').innerText.includes('前台帧已失效')&&$('[data-pro="tail"]').innerText==='—'&&
        detail.includes('前台帧已失效')&&!detail.includes('4 / 10 ms')&&!detail.includes('567.9')&&
        !$('#vitalGpu').innerText.includes('568 FPS')&&!$('#hist .bars');
    }finally{model.sample=sample;model.aether=plane;range=scale;domain=d;draw()}
  },'one sample supplies both quantiles, small nonzero values survive, expired foreground frames leave the histogram and details');
  await check(()=>{
    const original=model.sample;
    try{
      model.sample={...original,diskCount:2,disk1Label:'C:',disk2Label:'E:'};
      changeGroup(4);selectPoint(50);
      model.sample={...original,diskCount:1,disk1Label:'D:',disk2Label:''};
      draw();
      const preserved=keys().includes('disk2Read')&&label('disk2Read').startsWith('E:')&&label('disk1Read').startsWith('C:');
      pause(false);
      return preserved&&!keys().includes('disk2Read')&&label('disk1Read').startsWith('D:');
    }finally{model.sample=original;pause(false);changeGroup(0)}
  },'disk hotplug cannot rename a frozen drive or remove its trace');
  await check(()=>{
    selectPoint(34);anchor=20;
    try{
      const ts=series.time,t0=ts[0];
      for(let k=0;k<ts.length;k++)ts[k]=t0+Math.min(k,145)*1000+Math.max(0,k-145)*5000;
      archive={game:true,cadence:gameCadence(ts),series,index:34,samples:ts.length};draw();
      const scroll=(amount,ratio)=>{
        const x=geometry.left+(geometry.right-geometry.left)*ratio;
        const wheel=new WheelEvent('wheel',{deltaY:amount,ctrlKey:true,cancelable:true,
          clientX:$('#chart').getBoundingClientRect().left+x});
        $('#chart').dispatchEvent(wheel);
        return wheel.defaultPrevented;
      };
      const ratio=.74,centre=()=>geometry.start+ratio*(geometry.end-geometry.start),before=centre();
      if(!scroll(-120,ratio)||Math.abs(centre()-before)>5000||anchor!==20||activeSample()!==34||
        !measureBounds||fitPoint(34)===34||!$('#momentDetail').innerText.includes('图外'))return false;
      stepPoint(-1);
      if(activeSample()!==33||measureBounds)return false;
      for(let i=0;i<32;i++)scroll(-60,.67);
      if(frameLimits()[1]-frameLimits()[0]!==2)return false;
      for(let i=0;i<40;i++)scroll(120,.67);
      return measureBounds===null&&activeSample()===33&&anchor===20;
    }finally{pause(false)}
  },'Ctrl-wheel follows elapsed time across mixed cadences, keeps pins, allows one-step exit and reverses to full span');
  for(const gap of [0,61000]){
    const result=await p.evaluate(gap=>{
      for(const ratio of [.01,.03,.05,.1,.15,.25,.333,.5,.667,.75,.9,.95,.97,.99]){
        selectPoint(1);
        try{
          const ts=series.time,t=ts[0];
          for(let i=0;i<ts.length;i++)ts[i]=t+i*1000+(i>=50?gap:0);
          draw();
          const wheel=(deltaY)=>{
            const c=$('#chart'),clientX=c.getBoundingClientRect().left+geometry.left+ratio*(geometry.right-geometry.left);
            const w=new WheelEvent('wheel',{clientX,ctrlKey:true,cancelable:true,deltaY});
            c.dispatchEvent(w);
            return w.defaultPrevented;
          };
          const x=Math.trunc($('#chart').getBoundingClientRect().left+geometry.left+ratio*(geometry.right-geometry.left))-
            $('#chart').getBoundingClientRect().left;
          const pivot=selectedAt(x);
          selectPoint(pivot);
          for(let n=0;n<24&&frameLimits()[1]-frameLimits()[0]>2;n++){
            if(!wheel(-100)||fitPoint(pivot)!==pivot||activeSample()!==pivot)return false;
          }
          if(frameLimits()[1]-frameLimits()[0]!==2)return false;
          for(let n=0;n<24&&measureBounds;n++)wheel(100);
          if(measureBounds||activeSample()!==pivot)return false;
        }finally{pause(false)}
      }
      return true;
    },gap);
    ok(result,'fourteen continuous wheel gestures preserve their original samples and restore the full range, gap '+gap+' ms');
  }
  await check(async()=>{
    const events=model.events,original=api;
    try{
      selectPoint(200);measureBounds=[150,230];
      model.events=[{time:series.time[20]}];
      await replayEvent(0);
      if(activeSample()!==20||measureBounds)return false;
      let respond;
      api=cmd=>cmd==='lastgame'?new Promise(resolve=>{respond=resolve}):original(cmd);
      const late=replayGame();
      selectPoint(45);
      respond({samples:series.time.length,series,game:true});
      await late;
      return activeSample()===45&&!archive;
    }finally{api=original;model.events=events;pause(false)}
  },'out-of-view event navigation reveals its actual position and a late replay cannot overwrite a newer selection');
  await p.selectOption('#scale','slow');
  await p.waitForFunction(()=>range==='slow'&&!switching);
  await check(()=>{
    const t=model.series.time;
    try{
      model.series.time=[10000,15000,25000];
      const find=n=>nearLog(new Date(n).toISOString());
      return find(9999)===-1&&find(10000)===0&&find(14999)===0&&find(15000)===1&&
        find(20000)===-1&&find(24999)===-1&&find(25000)===2;
    }finally{model.series.time=t}
  },'slow log links use half-open five-second intervals and leave a missing bucket empty');
  await click('#recentWindow');
  await check(()=>pin-anchor===5&&series.time[pin]-series.time[anchor]===25000&&
    $('#interval').innerText.includes('5 秒均值'),'a 30 second view covers exactly six consecutive five-second buckets');
  await click('#decodeSignal');
  ok((await p.locator('#signalNote').innerText()).includes('最后一个样本'),'five-second flags distinguish final state from any occurrence');
  await key('Escape');await key('Escape');
  await p.selectOption('#scale','fast');
  await p.waitForFunction(()=>range==='fast'&&!switching);
  await click('#customTracksBtn');await click('#clearTracks');
  ok(await p.locator('#applyCustomTracks').isDisabled()&&await p.locator('#metricSearch').evaluate(e=>e===document.activeElement),
    'clearing all channels keeps focus on search and disables an empty graph');
  await p.fill('#metricSearch','p99 ms');
  await check(()=>$$('[data-pick-metric]:not([hidden])').every(b=>/p99/i.test(b.dataset.pickMetric))&&
    $('#noMetrics').hidden&&$('[data-pick-metric="p99"]').hidden===false,'picker matches all terms across IDs, labels and units');
  await click('[data-pick-metric="p99"]');
  ok(await p.locator('#applyCustomTracks').isDisabled(),'one selected channel is below the minimum');
  await p.fill('#metricSearch','no-such-channel');
  ok(await see('#noMetrics'),'empty metric search is distinct from an empty selection');
  await p.fill('#metricSearch','');await click('#onlyAvailable');
  await check(()=>$$('[data-pick-metric]:not([hidden])').length>1&&
    $$('[data-pick-metric]:not([hidden])').every(b=>b.dataset.sampled==='true'),'available-only picker keeps channels with a real value in the visible range');
  await click('[data-research-preset="stutter"]');
  await check(()=>$$('[data-chosen]').length===6&&$('[data-pick-metric="cpuTemp"]').getAttribute('aria-disabled')==='true',
    'stutter preset selects six distinct metrics and blocks a seventh');
  await cleanShot('studio-picker');
  for(const [w,h] of [[320,568],[360,840],[390,866],[650,700],[980,840]]){
    await resize(w,h);
    await p.evaluate(()=>{const d=$('#customTracks');d.scrollTop=0;$('#customMetricPicker').scrollTop=0});
    await p.waitForFunction(()=>!document.getAnimations().some(a=>a.effect?.getComputedTiming().endTime<=500));
    ok(await p.evaluate(()=>{
      const d=$('#customTracks'),bounds=d.getBoundingClientRect(),list=$('#customMetricPicker').getBoundingClientRect();
      const end=$$('.custom-foot button').at(-1).getBoundingClientRect();
      return d.scrollWidth<=d.clientWidth+1&&$('#customTracksTitle').getBoundingClientRect().top>=bounds.top-1&&
        Math.max(...$$('[data-chosen]').map(b=>b.getBoundingClientRect().bottom))<=list.top+1&&end.bottom<=bounds.bottom+1&&
        $('#customMetricPicker').clientWidth+1>=$('#customMetricPicker').scrollWidth;
    }),'picker order, heading, list and actions never overlap at '+w+'×'+h);
    if(w===360)await cleanShot('picker-360');
  }
  await resize(1440,960);
  await p.locator('[data-chosen="fps"] [data-choice="right"]').press('Alt+ArrowRight');
  await check(()=>$('#chosenTracks [data-chosen]').dataset.chosen==='low'&&
    document.activeElement.closest('[data-chosen]').dataset.chosen==='fps','Alt+arrow reorders a channel and retains its focus');
  await p.locator('[data-chosen="fps"] [data-choice="left"]').press('Enter');
  await key('Enter');
  await check(()=>$$('[data-chosen]').length===6&&$('#chosenTracks [data-chosen]').dataset.chosen==='fps'&&
    document.activeElement.dataset.choice==='left'&&document.activeElement.getAttribute('aria-disabled')==='true',
    'a repeated key at a reorder boundary cannot remove a channel');
  await key('Alt+ArrowRight');
  await click('#rememberTracks');await click('#applyCustomTracks');
  await check(()=>keys().join()==='low,fps,p99,dpc,cpu,gpu'&&$$('.track').length===6&&
    !$('#groups [aria-pressed="true"]')&&!dirty,'custom lanes are applied in the selected order with no conflicting group');
  await click('#paper');await syncView();
  await cleanShot('studio-night');
  const view=JSON.parse(fs.readFileSync(stateFile,'utf8'));
  ok(view.research&&view.restoreTracks&&view.appearance==='dark'&&!view.followScene&&view.tracks.length===6&&
    !Object.hasOwn(view,'brain'),'presentation choices persist separately from scheduler settings');
  const invalid=await p.evaluate(async()=>{
    const bad=[{tracks:['cpu']},{tracks:['cpu','cpu']},{tracks:['clock','cpu']},{appearance:'pink'},
      {backdrop:'file'},{restoreTracks:true,followScene:true,tracks:['cpu','gpu']},{config:{}},{tracks:['cpu','gpu','p99','fps','p50','p95','low']}];
    for(const v of bad){try{await api('viewprefs '+JSON.stringify(v));return false}catch(e){if(!e.message.includes('无效'))return false}}
    return true;
  });
  ok(invalid&&JSON.stringify(JSON.parse(fs.readFileSync(stateFile,'utf8')))===JSON.stringify(view),
    'invalid, duplicate or unknown presentation fields cannot replace a valid preference file');
  const originalBytes=fs.readFileSync(stateFile);
  try{
    fs.writeFileSync(stateFile,'{bad');
    const malformed=await p.evaluate(async()=>!(await api('init')).view);
    fs.writeFileSync(stateFile,' '.repeat(2049));
    ok(malformed&&await p.evaluate(async()=>!(await api('init')).view),'malformed and oversized display files fall back to defaults without losing monitoring');
  }finally{fs.writeFileSync(stateFile,originalBytes)}
  await p.reload();await p.waitForFunction(()=>connected&&!!model?.tick&&!!$('.track'));
  await check(()=>document.documentElement.dataset.night==='true'&&document.documentElement.dataset.pro==='true'&&
    keys().join()==='low,fps,p99,dpc,cpu,gpu','new document restores theme, research state and ordered channels');
  await click('#customTracksBtn');await click('#resetCustomTracks');
  await click('#followPaper');await p.emulateMedia({colorScheme:'dark'});
  await p.waitForFunction(()=>document.documentElement.dataset.night==='true');
  await p.emulateMedia({colorScheme:'light'});
  await p.waitForFunction(()=>document.documentElement.dataset.night==='false');
  await check(()=>StudioView.options.appearance==='system'&&!window.customMetricIds&&!StudioView.options.restoreTracks,
    'system appearance tracks OS changes and restoring standard groups clears auto-restore');
  await click('#proToggle');await click('[data-group="0"]');

  await key('Control+k');
  await check(()=>$('#commandPalette').open&&document.activeElement.id==='cmdInput'&&
    $('#cmdInput').getAttribute('aria-activedescendant')==='cmdOption0','Ctrl+K focuses a labelled command list');
  await key('ArrowUp');
  await check(()=>$('#cmdList .cmd-item:last-child').getAttribute('aria-selected')==='true'&&
    $('#cmdInput').getAttribute('aria-activedescendant')===$('#cmdList .cmd-item:last-child').id,
    'command selection wraps and follows accessible active option');
  await p.fill('#cmdInput','p99');
  await check(()=>{
    $('#cmdInput').dispatchEvent(new KeyboardEvent('keydown',{bubbles:true,key:'Enter',isComposing:true}));
    return $('#commandPalette').open&&$('#cmdList').innerText.includes('P99');
  },'IME confirmation never executes the first command');
  await cleanShot('studio-command');
  await key('Enter');
  await check(()=>$('#customTracks').open&&/p99/i.test($('#metricSearch').value),'metric commands open the picker at the matching ID');
  await key('Control+k');
  ok(!await see('#commandPalette')&&await see('#customTracks'),'command palette never stacks above another dialog');
  await key('Escape');
  await key('Control+k');await p.fill('#cmdInput','报告刚才卡了');await key('Enter');
  ok(await see('#confirm')&&(await p.locator('#prompt').innerText()).includes('暂停 30 分钟'),'a consequential command explains the rollback before dispatch');
  await click('#confirm button[value="cancel"]');
  ok(!commands.slice(start).includes('stutter'),'cancelling a report and inspecting past samples never report stutter');
  await key('Control+k');await p.fill('#cmdInput','P99');await key('Escape');
  ok(!await see('#commandPalette'),'a single Escape closes the palette even if its search field has text');
  await resize(360,640);
  await key('Control+k');await p.fill('#cmdInput','搜索调度明细');await key('Enter');
  await p.waitForFunction(()=>tab===3&&!auditPending&&history.length>0);
  await check(()=>{
    const r=$('#search').getBoundingClientRect();
    return r.top>=$('header').getBoundingClientRect().bottom&&r.bottom<innerHeight&&document.activeElement===$('#search');
  },'first search remains on screen after the async feedback panel loads on mobile');
  await resize(1440,960);
  await clickTab(2);
  await check(()=>{
    const a=model.aether;
    try{
      model.aether={...a,authority:'Blocked'};showTemperatureSource();
      return $('#policyMode').innerText.includes('当前只读保护')&&$('#policyMode').innerText.includes('设置');
    }finally{model.aether=a;showTemperatureSource()}
  },'the policy page distinguishes currently blocked execution from a saved preference');
  const oldBrain=await p.evaluate(()=>JSON.stringify(config.brain));
  await click('#comparePolicy');
  ok(await see('#policyCompare')&&await p.locator('#policyCompare tbody tr').count()>=10,
    'all adjustable preset fields are comparable before a choice');
  const choice=await p.evaluate(()=>policyPresets.find(p=>p.id!=='observe'&&policyDiff(config.brain,p.cfg).length).id);
  await click('[data-policy-preset="'+choice+'"]');
  await check(()=>dirty&&$('#policyPresets [aria-pressed="true"]')&&$('#comparePolicy').getAttribute('aria-expanded')==='true'&&
    ['jobGovernor','allowJobAssignment','rules','exemptions'].every(k=>JSON.stringify(config.brain[k])===JSON.stringify(saved.brain[k])),
    'preset is a reversible draft that leaves rule and job authorizations intact');
  await cleanShot('studio-presets');
  await click('#undoPreset');
  ok(await p.evaluate(b=>!dirty&&JSON.stringify(config.brain)===b,oldBrain),'undoing an entire strategy restores the original draft');
  await clickTab(1);await p.waitForSelector('#preview [data-slot]');
  await click('[data-profile="0"]');
  const oldSlots=await p.evaluate(()=>JSON.stringify(config.profiles[page].slots));
  await click('[data-backdrop-mode="dark"]');
  await check(()=>StudioView.backdrop()==='dark'&&!dirty&&$('.preview-stage').dataset.backdrop==='dark',
    'preview wallpaper does not alter the layout or native theme');
  await click('[data-starter="minimal"]');
  await check(()=>dirty&&config.profiles[page].slots.length===4&&!$('#slotUndo').disabled,
    'the minimal template is a four-reading draft with its own edit history');
  await click('#compareLayout');
  await check(()=>!$('#savedPreview').hidden&&!!$('#savedPreview canvas')&&$('#compareLayout').getAttribute('aria-expanded')==='true',
    'an applied-versus-draft comparison renders on the same preview stage');
  await cleanShot('studio-layout');
  await p.locator('#preview [data-slot="0"]').press('Alt+ArrowRight');
  await check(()=>config.profiles[page].slots[1].id==='guard'&&selected===1,'preview keyboard sorting retains the selected slot');
  await click('#slotUndo');await click('#slotRedo');
  await check(()=>config.profiles[page].slots[1].id==='guard','redo restores a keyboard move');
  await click('#slotUndo');await click('#slotUndo');
  ok(await p.evaluate(savedSlots=>!dirty&&JSON.stringify(config.profiles[page].slots)===savedSlots,oldSlots),
    'two undos remove the move and the template without editing other pages');
  await click('[data-backdrop-mode="system"]');
  await clickTab(3);await p.waitForSelector('#log summary');
  await check(async()=>{
    const before=model.aether,undo=$('#undo'),originalApi=api;
    const calls=[];
    try{
      api=async cmd=>{calls.push(cmd);return {}};
      model.aether={...before,paused:false};liveAether=model.aether;cause();
      undo.dispatchEvent(new PointerEvent('pointerdown',{button:0,isPrimary:true,bubbles:true}));
      model.aether.paused=true;cause();undo.click();
      return !calls.includes('resume')&&!calls.includes('undo')&&$('#toast').textContent.includes('状态已变化');
    }finally{api=originalApi;liveAether=model.aether=before;cause()}
  },'a pause-state change during a press cannot dispatch the reverse scheduler command');
  await click('#jumpLog');
  await check(()=>document.activeElement===$('#search'),'record shortcut focuses the filter below feedback replay');
  await p.selectOption('#auditPeriod','30');await p.selectOption('#auditScene','Media');
  await p.fill('#search','SAMPLE-worker 音频');
  await check(()=>$$('#log details:not([hidden])').length===1&&$('#auditPills [data-audit-pill="targets"] b').textContent==='1'&&
    history[+$('#log details:not([hidden]) [data-exempt]').dataset.exempt].target==='sample-worker.exe',
    'combined keyword, time and scene filters preserve action binding and update the counts');
  await click('[data-audit-pill="targets"]');
  await check(()=>$('#filter').value==='targets'&&$('#matchCount').innerText.startsWith('1 /'),'type chips and dropdown stay synchronized');
  await p.evaluate(()=>{
    // Never write into the system clipboard, even in the synthetic test.
    Object.defineProperty(navigator,'clipboard',{configurable:true,value:{
      writeText:async text=>{window.fixtureClipboard=text}
    }});
    $('#log details:not([hidden])').open=true;
  });
  const copy='#log details:not([hidden]) [data-copy-audit]';
  try{
    await click(copy);
    await check(()=>fixtureClipboard.includes('模拟')&&!fixtureClipboard.includes('.exe')&&!fixtureClipboard.includes('算力竞争'),
      'default copy excludes names and the full free-form diagnostic');
    await click('#includeEvidence');await click(copy);
    await check(()=>fixtureClipboard.includes('sample-worker.exe')&&fixtureClipboard.includes('算力竞争'),
      'explicit opt-in adds process name and original diagnostic text');
    await p.evaluate(()=>{navigator.clipboard.writeText=async()=>{throw Error('fixture denied')}});
    await click(copy);
    await check(()=>$('#copyFallback').open&&$('#copyText').selectionEnd===$('#copyText').value.length&&
      $('#copyText').value.includes('sample-worker.exe'),'denied clipboard access offers a selected text fallback');
    await key('Escape');await click('#includeEvidence');
  }finally{await p.evaluate(()=>{delete navigator.clipboard;delete window.fixtureClipboard})}
  await click('#clearFilter');
  await check(()=>!$('#auditScene').value&&$('#auditPeriod').value==='0'&&$$('#log details:not([hidden])').length===history.length,
    'clear removes every active condition');
  await p.evaluate(()=>{$('#log [data-review-log]').closest('details').open=true});
  await click('#log [data-review-log="0"]');await click('#reviewPrev');await click('#reviewNext');
  await check(()=>$('#reviewIndex').innerText.includes('13 / 15')&&!$('#reviewSample').disabled,'log entry links to its own fifteen-second replay with single-step controls');
  const feedbackCsv=await csv('#reviewCsv');
  ok(feedbackCsv.length===16&&feedbackCsv[1].split(',')[1]==='14500'&&feedbackCsv[4].split(',')[2]===''&&
    feedbackCsv.at(-1).split(',')[1]==='500'&&feedbackCsv.every(line=>!line.includes('.exe')),
    'feedback export preserves age, missing P99 and its own sample count without process data');
  await check(()=>{
    const items=history,row=$('#log [data-copy-audit="1"]').closest('details');
    const time=$('#reviewPick').value,point=$('#reviewSample').value;
    try{
      row.open=true;row.querySelector('[data-copy-audit]').focus({preventScroll:true});
      updateLog([{...items[0],time:new Date(Date.parse(items[0].time)+1000).toISOString()},...items],false);
      return $('#reviewPick').value===time&&$('#reviewSample').value===point&&row.open&&
        document.activeElement===row.querySelector('[data-copy-audit="2"]')&&!$('#latestReview').hidden;
    }finally{updateLog(items,false)}
  },'a newly arriving trace preserves the inspected feedback, selected second, open detail and keyboard focus');
  await cleanShot('studio-records');
  await resize(360,640);
  await click('#log [data-review-log="0"]');
  await check(()=>{
    const r=$('#reviewSample').getBoundingClientRect();
    return r.top>=$('header').getBoundingClientRect().bottom&&r.bottom<innerHeight;
  },'feedback deeplink visibly focuses the selected sample on a narrow screen');
  await click('#includeEvidence');
  await click('#log [data-locate="0"]');
  await check(()=>{
    const r=$('#chart').getBoundingClientRect();
    return tab===0&&paused&&r.top<innerHeight*.5&&r.bottom>innerHeight*.4&&
      !$('#includeEvidence').checked&&$('#log [data-copy-audit]').textContent.includes('复制摘要');
  },'returning to a trace brings the timeline into view and clears inclusion of sensitive text');
  await key('Escape');
  for(const [w,h] of [[981,320],[1093,320],[1251,320],[1440,320],[981,538],[1024,576],[1260,635]]){
    await resize(w,h);
    ok(await p.evaluate(()=>['#proToggle','#paper','#followPaper'].every(s=>{
      const r=$(s).getBoundingClientRect();return r.top>=0&&r.bottom<=innerHeight;
    })),'display and research controls stay reachable at '+w+'×'+h);
  }
  await clickTab(0);
  await syncView();
  ok((await p.evaluate(()=>JSON.stringify(saved)))===original&&await p.evaluate(()=>!dirty)&&
    !commands.slice(start).some(c=>['save','undo','resume','stutter','protect','resetlearn','upgrade','checkupdate'].includes(c)),
    'the new experience issued no scheduler, updater or layout commands');
  await p.setViewportSize(viewport);
};

