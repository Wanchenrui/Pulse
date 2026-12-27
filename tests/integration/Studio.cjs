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
 const errors=[];p.on('pageerror',e=>{errors.push(e.message);console.log(e.message)});p.on('console',m=>{if(m.type()==='error')console.log(m.text())});
 const shot=async name=>{await p.evaluate(()=>scrollTo(0,0));await p.waitForTimeout(80);await p.screenshot({path:path.join(dir,name+'.png'),fullPage:true})};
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
    await p.waitForFunction(()=>model.tick>0&&versionInfo?.canInstall===true&&!versionPending);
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
    await clickTab(1);await p.waitForSelector('#preview .rendered');await shot('design');
    await clickTab(2);await shot('policy');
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
    ok(await p.evaluate(()=>paused&&pin===series.time.length-2),'keyboard follows a replay opened by the pause button');
    await p.click('[data-group="1"]');await p.keyboard.press('ArrowRight');
    ok(await p.evaluate(()=>paused&&pin===series.time.length-1),'keyboard remains usable after changing replay lanes');
    await p.locator('#domain').focus();await p.keyboard.press('ArrowLeft');
    ok(await p.evaluate(()=>pin===series.time.length-1),'replay does not hijack a focused select control');
    await p.click('[data-group="0"]');await p.keyboard.press('Escape');
    ok(await p.evaluate(()=>!paused&&!archive),'Escape returns to live after leaving the chart');
  }
  const chart=p.locator('#chart');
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
  await p.waitForFunction(()=>model.series.time.length>0);
  await p.click('#pause');
  const pausedAt=await p.locator('#timestamp').innerText();
  await p.waitForTimeout(1200);
  ok(await p.evaluate(()=>paused&&series!==model.series)&&pausedAt===await p.locator('#timestamp').innerText(),'pause freezes history while live telemetry continues');
  await p.click('#pause');
  await p.selectOption('#scale','fast');await p.waitForFunction(()=>range==='fast'&&!switching);
  for(let i=0;i<7;i++)await p.selectOption('#domain',String(i));
  ok((await p.locator('#detail').innerText()).includes('音量'),'seven detail groups');
  if(fixture){
    await p.locator('.event').first().click();
    await p.waitForSelector('#archiveNote:visible');
    ok((await p.locator('#archiveNote').innerText()).includes('CPU 温度'),'hardware incident replay');
    await shot('incident');await p.click('#pause');
  }
  await p.click('#lastgame');await p.waitForSelector('[data-peak]');
  const caption=await p.locator('#caption').innerText();
  ok(/内存记录|本地记录|最近保存/.test(caption),'gameplay provenance');
  ok((await p.locator('#archiveNote').innerText()).includes('1% Low 中位数'),'gameplay summary includes 1% low');
  ok((await p.locator('#scale option:checked').innerText()).includes('游戏'),'game replay shows its sampling interval');
  ok((await p.locator('#health').innerText()).includes('实时'),'live status separated from historical sample');
  await shot('game');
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
    await p.click('#reviewPeaks button:nth-child(2)');
    ok((await p.locator('#reviewAt').innerText()).includes('6.5'),'foreground peak selects the nearest observation');
    await p.locator('#reviewSample').press('ArrowRight');
    ok((await p.locator('#reviewAt').innerText()).includes('5.5'),'replay keyboard changes the sample');
    await p.locator('.review-rail').first().click({position:{x:2,y:5}});
    ok((await p.locator('#reviewAt').innerText()).includes('14.5'),'replay pointer respects the time axis');
    await p.selectOption('#reviewPick',{index:1});
    ok((await p.locator('#reviewReadout').textContent()).includes('缺测') && await p.locator('#reviewSample').isDisabled()
      && !(await p.locator('#reviewPeaks').textContent()).includes('1150.8'),'one sample does not borrow earlier timing or audio');
    await p.selectOption('#reviewPick',{index:0});
    await shot('feedback');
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
    await p.fill('[data-path="profiles.0.name"]','新名称');
    await p.click('[data-profile="1"]');
    ok(await p.evaluate(()=>page===1&&config.profiles[0].name==='新名称'),'renaming a layout does not eat the next profile click');
    await p.click('[data-profile="0"]');
    const radius=p.locator('[data-path="profiles.0.cut"]');
    await radius.press('Home');await radius.press('ArrowRight');
    await p.click('#themes [aria-pressed=true]');
    ok(await p.evaluate(()=>config.profiles[0].cut===1),'clicking the selected theme preserves custom material values');
    await p.click('#resetMat');
    ok(await p.evaluate(()=>config.profiles[0].cut===-1),'the explicit material reset still works');
    await p.click('#discard');await confirm(true);await waitText('#save','已同步');
  }
  await shot('workshop');
  for(const id of ['obsidian-glass','porcelain-light','tactical-oled']){
    await p.click('[data-theme="'+id+'"]');await p.waitForSelector('#preview .'+id+'.rendered');
    ok(await p.evaluate(()=>{
      const c=document.querySelector('#preview canvas');
      return c.height>=48&&c.width>=600&&c.getContext('2d').getImageData(Math.floor(c.width/2),20,1,1).data[3]>80;
    }),'client-side HUD preview '+id);
  }
  await exportPNG('preview','#savePreview');
  ok(!commands.includes('proof')&&!commands.includes('preview'),'preview and export never request native readback');
  await p.click('[data-theme="porcelain-light"]');
  await p.click('#add');await p.locator('.slot.active select').first().selectOption('gpuPower');
  await p.locator('.slot.active [data-move="-1"]').click();
  await p.dragAndDrop('#preview [data-slot="1"]','#preview [data-slot="3"]');
  await p.click('#useProfile');
  await save();
  const edited=config();
  ok(edited.profiles[0].slots.length===previous.profiles[0].slots.length+1&&edited.profiles[0].theme==='porcelain-light'&&
    edited.profiles[0].slots[3].id===previous.profiles[0].slots[1].id,'native configuration matches drag order and theme');
  await p.waitForFunction(()=>document.documentElement.dataset.theme==='porcelain-light');
  await clickTab(0);await shot('light');
  await clickTab(2);await p.click('#newRule');await shot('rules');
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
    await p.click('#merge');await p.waitForSelector('#conflict',{state:'hidden'});await save();
    ok(config().profiles[0].name==='草稿布局'&&config().horizon.pinned===true,'three-way merge preserves a separate tray edit');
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
  for(const w of [1260,1050,820,780,420,390,360]){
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
        ok(spill.length===0,'trend labels and units fit all seven groups at '+w+' px '+spill.join(' / '));
      }
    }
  }
  ok(!offsite.length,'no external browser requests');
  ok(!errors.length,'no script errors');
 }catch(e){
   console.log('FAIL',String(e).replace(/[A-Fa-f0-9]{64}/g,'(redacted)'));
   await shot('fail');process.exitCode=1;
 }finally{
   console.log('Count',checks);
   await p.evaluate(()=>{if(typeof dirty!=='undefined')dirty=false}).catch(()=>{});
   await p.goto('about:blank');await browser.close();
 }
})()
