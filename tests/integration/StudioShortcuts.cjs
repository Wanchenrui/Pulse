'use strict';
// Only the disposable fixture may write or intentionally corrupt view choices.
const fs=require('node:fs'),path=require('node:path');
module.exports=async function shortcuts({p,check,ok,click,key,cleanShot,resize,clickTab,dir,syncView}){
  const prior=await p.evaluate(()=>structuredClone(StudioView.options)),size=p.viewportSize();
  const file=path.join(dir,'test-data','studio-view.json');
  const restore=async view=>{
    await p.evaluate(opts=>StudioView.persist(opts),view);
    await syncView();
  };
  const reload=async()=>{
    await p.reload();
    await p.waitForFunction(()=>connected&&model?.tick>=1501&&$('.track'));
    await clickTab(0);
  };
  const command=async query=>{
    await key('Control+k');await p.fill('#cmdInput',query);await key('Enter');
  };
  const favorite=async()=>{
    await click('#favoriteTracks');
    await p.waitForFunction(()=>!$('#favoriteTracks').hasAttribute('aria-busy'));
  };
  await resize(1340,900);
  await clickTab(0);
  await check(()=>model.testing&&!dirty&&!paused&&!$('dialog[open]'),'shortcut scenarios start without an active edit or replay');
  await restore({...prior,favoriteTracks:[],recentCommands:[],followScene:false,restoreTracks:false});
  await clickTab(1);
  await check(()=>document.activeElement===$('nav .active')&&$('#pageStatus').textContent.includes('悬浮条'),
    'rail navigation keeps its keyboard position and announces the page');
  for(const n of [3,4,5,2,1]){
    await key('Alt+'+n);
    ok(await p.evaluate(i=>tab===i-1&&document.activeElement===$('main>section:not([hidden]) h1')&&
      !$('#pageStatus').textContent&&scrollY<2,n),'Alt+'+n+' opens and focuses the visible page heading once');
  }
  await check(()=>{
    for(const args of [{key:'5',altKey:true,isComposing:true},{key:'k',ctrlKey:true,keyCode:229},{key:'?',isComposing:true}])
      document.activeElement.dispatchEvent(new KeyboardEvent('keydown',{...args,bubbles:true,cancelable:true}));
    return tab===0&&!$('dialog[open]');
  },'composition and legacy IME key events cannot open pages or dialogs');
  await p.focus('#scale');await key('Alt+3');await key('Shift+Slash');
  await check(()=>tab===0&&!$('dialog[open]')&&document.activeElement===$('#scale'),'typing and input focus take priority over page shortcuts');
  await p.focus('#chart');await key('Shift+Slash');await key('Alt+4');
  await check(()=>tab===0&&$('#shortcuts').open&&!$('#guideStart').hidden&&document.activeElement.dataset.guide==='guideStart',
    'question mark opens help with focus inside it, and an open dialog blocks Alt navigation');
  await cleanShot('studio-guide');
  await click('[data-guide="keyList"]');
  await check(()=>!$('#keyList').hidden&&$('#keyList').innerText.includes('Alt')&&$('#guideStart').hidden,'help includes the current page keys');
  await key('Escape');
  await check(()=>!$('#shortcuts').open&&document.activeElement.id==='chart','dismissing help restores the chart');
  await click('#vitalHealth');
  await check(()=>{
    const facts=$('#guideFacts').textContent,stamp=$('#guideStamp').textContent;
    const current=saved.brain.dryRun?'只记录建议':'允许调整',old=config.brain.dryRun;
    try{
      config.brain.dryRun=!saved.brain.dryRun;
      $('#guideRefresh').click();
      const mode=$('#guideFacts').textContent.includes('已应用「'+current+'」');
      fault(new Error('fixture'));
      const offline=$('#guideStamp').textContent.includes('已断开')&&$('#guideInspect').disabled;
      online();
      const stale=$('#guideStamp').textContent.includes('已重连')&&$('#guideInspect').disabled;
      $('#guideRefresh').click();
      return mode&&offline&&stale&&stamp.includes('验证快照')&&facts.includes('CPU 封装温度')&&
        !$('#guideInspect').disabled&&!$('#guideStamp').textContent.includes('已重连');
    }finally{config.brain.dryRun=old;online()}
  },'explanation uses the applied settings, marks an offline snapshot and requires refresh after a reconnect');
  await check(async()=>{
    const before=$('#guideFacts').innerHTML,time=$('#guideStamp').textContent;
    const start=model.tick;
    for(let i=0;i<50&&start===model.tick;i++)await new Promise(r=>setTimeout(r,65));
    return start!==model.tick&&before===$('#guideFacts').innerHTML&&time===$('#guideStamp').textContent;
  },'a live tick does not replace text while reading an explanation');
  await cleanShot('studio-explain');
  await click('[data-guide-action="audit"]');
  await check(()=>tab===3&&document.activeElement===$('main>section:not([hidden]) h1'),
    'guide deep link to the decision log focuses its heading');
  await click('#measureKeys');await click('[data-guide-action="recent"]');
  await check(()=>tab===0&&paused&&anchor!=null&&pin>anchor&&document.activeElement.id==='chart'&&!dirty,
    'read-only guide shortcut opens the recent interval without reporting a problem');
  await click('#vitalHealth');
  await check(()=>$('#guideInspect').innerText.includes('退出回看'),'a shortcut that leaves a frozen interval says so explicitly');
  await click('#guideInspect');
  await check(()=>!paused&&anchor===null&&document.activeElement.id==='chart'&&!dirty,'inspection returns to the suggested live channels');

  await check(()=>{
    const {sample,series:r,aether}=model;
    try{
      const none=r.time.map(()=>null),aged=none.slice(),recent=none.slice(),flags=r.time.map(()=>0);
      aged[0]=110;recent[recent.length-2]=40;
      model.aether={...aether,currentFrames:true};
      model.sample={...sample,foregroundFrames:true};
      model.series={...r,fps:aged,low:none,p99:none,spikes:none,mediaFps:none,mediaP99:none,nvDec:none,nvEnc:none,signals:flags};
      const old=StudioView.sceneGroup('HeavyGame')===0&&StudioView.sceneGroup('Media')===0;
      model.series.fps=recent;
      const active=StudioView.sceneGroup('Competitive')===2;
      flags[flags.length-1]=1<<21;
      return old&&active&&StudioView.sceneGroup('Competitive')===0;
    }finally{model.sample=sample;model.series=r;model.aether=aether}
  },'old frames, downloads alone or samples before a gap cannot switch to a misleading chart');
  await click('#followScene');await click('#pause');
  await check(()=>!$('#followHint').hidden&&$('#followHint').innerText.includes('暂缓')&&!dirty,
    'follow mode explains suspension during inspection');
  await click('#pause');
  await check(()=>{
    const s=model.sample;
    try{
      changeGroup(0);markX=null;$('#chart').focus();
      for(const dt of [0,2000,4000,6000]){
        model.sample={...s,scene:'Media',time:s.time+dt,locked:false};
        StudioView.tick();
      }
      return group===6&&document.activeElement===$('#chart');
    }finally{model.sample=s}
  },'keyboard focus on a stationary chart does not suspend scene following after leaving a freeze');
  await click('[data-group="0"]');
  await check(()=>$('#followHint').hidden&&!StudioView.options.followScene&&!dirty,'manual chart choices end automatic grouping');
  await command('自动跟随场景');
  await check(()=>StudioView.options.followScene&&document.activeElement===$('#followScene')&&!dirty,
    'a follow command from a group button does not return focus to a control blocking the next scene');
  await click('[data-group="0"]');
  await check(async()=>{
    const apiBefore=api,game=await api('lastgame');
    try{
      let release;
      api=cmd=>cmd==='lastgame'?new Promise(resolve=>release=resolve):apiBefore(cmd);
      const loading=replayGame();
      $('#cmdTrigger').click();$('#cmdInput').value='定格当前读数';$('#cmdInput').dispatchEvent(new Event('input'));
      release(game);await loading;
      return !archive&&!paused&&$('#cmdOption0').textContent.includes('定格当前读数');
    }finally{api=apiBefore;$('#commandPalette').close()}
  },'a late game replay cannot change the active trace or reverse a visible command behind a dialog');
  await check(()=>{
    const sample=model.sample,ids=keys().join();
    try{
      model.sample={...sample,disk1Label:'C',disk2Label:'F',diskCount:2};
      $('#customTracksBtn').click();$('#clearTracks').click();
      $('[data-pick-metric="disk1Read"]').click();$('[data-pick-metric="disk2Read"]').click();
      model.sample={...model.sample,disk1Label:'J',disk2Label:'Z'};
      $('#applyCustomTracks').click();
      const rebound=$('#customTracks').open&&$('#customCount').innerText.includes('盘符已更新')&&
        $('#chosenTracks').innerText.includes('J')&&$('#chosenTracks').innerText.includes('Z')&&keys().join()===ids;
      model.sample.diskCount=1;model.sample.disk2Label='';
      $('#favoriteTracks').click();
      return rebound&&$('#favoriteTracks').disabled&&$('#applyCustomTracks').disabled&&
        $('#chosenTracks').innerText.includes('不可用')&&!StudioView.options.favoriteTracks.length;
    }finally{$('#customTracks').close();model.sample=sample;draw()}
  },'reassigned or detached drives require review before applying or saving the displayed selection');

  await command('悬浮条工坊');
  await check(()=>tab===1&&document.activeElement===$('#workshop h1'),'a command transfers focus from a closed palette to the new heading');
  await command('监看主页');await command('调度策略');await command('决策记录');await command('p99');
  await check(()=>$('#customTracks').open&&$('#metricSearch').value==='p99','metric search opens a focused picker');
  await key('Escape');await command('监看主页');await syncView();
  const expected=['live','metric:p99','logs','policy'];
  ok(JSON.stringify(JSON.parse(fs.readFileSync(file,'utf8')).recentCommands)===JSON.stringify(expected),
    'the four most recent distinct IDs are persisted in use order');
  await key('Control+k');await p.fill('#cmdInput','private_query.exe');await key('Escape');
  await command('报告刚才卡了');await click('#confirm button[value="cancel"]');
  await syncView();
  const stored=fs.readFileSync(file,'utf8');
  ok(!stored.includes('private_query')&&JSON.stringify(JSON.parse(stored).recentCommands)===JSON.stringify(expected),
    'cancelled feedback and search text never become a recent command');
  await click('#customTracksBtn');
  for(const id of ['stutter','thermal','hybrid']){
    await click('[data-research-preset="'+id+'"]');await favorite();
  }
  await click('[data-research-preset="storage"]');await favorite();
  await check(()=>StudioView.options.favoriteTracks.length===3&&$('#customCount').innerText.includes('3 组')&&!dirty,
    'three ordered favorites can be saved, a fourth never overwrites an existing set');
  await click('[data-favorite="0"]');await resize(320,812);
  await check(()=>{
    const d=$('#customTracks'),apply=$('#applyCustomTracks'),r=d.getBoundingClientRect();
    return d.scrollWidth<=d.clientWidth+1&&(getComputedStyle(d).overflowY==='auto'||apply.getBoundingClientRect().bottom<=r.bottom)&&
      $$('#chosenTracks [data-chosen]').length===6&&$('#favoriteTracks').getAttribute('aria-pressed')==='true';
  },'at 320 px the picker with six selected metrics and three favorites can reach Apply');
  await cleanShot('studio-favorites-320');
  await resize(1340,900);await cleanShot('studio-favorites');
  await key('Escape');await syncView();await reload();
  await key('Control+k');
  await check(()=>$$('#cmdList button').slice(0,4).every(b=>b.innerText.includes('最近使用'))&&
    $('#cmdOption0').textContent.includes('监看主页')&&$('#cmdOption1').textContent.includes('P99')&&
    !$('#cmdOption4').textContent.includes('最近使用'),'fresh document resolves the saved shortcuts, including the metric ID');
  await cleanShot('studio-recent');
  const mode=fs.statSync(file).mode;
  try{
    fs.chmodSync(file,0o444);
    await click('#clearRecent');
    await p.waitForFunction(()=>!$('#clearRecent').hasAttribute('aria-busy'));
    await check(()=>!$('#clearRecent').hidden&&$('#cmdCount').textContent.includes('失败')&&
      StudioView.options.recentCommands.length===4&&$('#cmdOption0').textContent.includes('最近使用'),
      'a read-only view file cannot report a successful clear or lose the last confirmed commands');
  }finally{fs.chmodSync(file,mode)}
  await click('#clearRecent');await syncView();
  await check(()=>$('#clearRecent').hidden&&!$('#cmdList').textContent.includes('最近使用')&&document.activeElement.id==='cmdInput'&&
    !StudioView.options.recentCommands.length,'clearing recents returns keyboard control to search');
  await p.fill('#cmdInput','收藏组合 1');await key('Enter');
  await check(()=>$('#customTracks').open&&!StudioView.options.recentCommands.length&&
    $$('#chosenTracks [data-chosen]').map(e=>e.dataset.chosen).join()==='fps,low,p99,dpc,cpu,gpu',
    'choosing a saved set previews it in its original order without auto-applying or storing a mutable position');
  await favorite();await click('#applyCustomTracks');await syncView();
  await check(()=>keys().join()==='fps,low,p99,dpc,cpu,gpu'&&StudioView.options.favoriteTracks.length===2&&
    !StudioView.options.recentCommands.length&&!dirty,'removing a favorite preserves the current selection and other favorites');
  const bytes=fs.readFileSync(file);
  await check(async()=>{
    const invalid=[{favoriteTracks:null},{favoriteTracks:[null]},{favoriteTracks:[['cpu','cpu']]},
      {favoriteTracks:[['cpu','gpu'],['cpu','gpu']]},{favoriteTracks:[['cpu','a.exe']]},
      {recentCommands:['save']},{recentCommands:['policy','policy']},{recentCommands:['metric:guard']},
      {recentCommands:['group:8']},{recentCommands:[null]},{recentCommands:['live','policy','logs','layout','updates']},
      {rememberCommand:'save'},{rememberCommand:'stutter'},{rememberCommand:'policy',recentCommands:[]},
      {addFavorite:['cpu','cpu']},{removeFavorite:['cpu',null]},{addFavorite:['cpu','gpu'],favoriteTracks:[]},
      {followScene:'yes'},{appearance:[]},{research:null}];
    for(const data of invalid)try{await api('viewprefs '+JSON.stringify(data));return false}catch(e){if(!e.message.includes('无效'))return false}
    return true;
  },'server rejects malformed favorites, duplicate or non-presentation commands and out-of-range groups');
  ok(fs.readFileSync(file).equals(bytes),'a rejected change leaves the last valid preference file intact');
  await restore({...prior,appearance:'light',favoriteTracks:[],recentCommands:[],followScene:false,restoreTracks:false});
  await click('#customTracksBtn');
  await check(async()=>{
    const original=api;
    try{
      api=async cmd=>{
        if(cmd.startsWith('viewprefs '))throw new Error('fixture write denied');
        if(cmd==='init')return {view:null};
        return original(cmd);
      };
      $('#favoriteTracks').click();
      await StudioView.settled();await Promise.resolve();
      return !StudioView.options.favoriteTracks.length&&$('#favoriteTracks').getAttribute('aria-pressed')==='false'&&
        $('#customCount').textContent.includes('未写入');
    }finally{api=original}
  },'a failed first save with no readable file leaves the favorite ready to retry');
  await key('Escape');
  const [other]=await Promise.all([p.waitForEvent('popup'),p.evaluate(()=>!!window.open('/','_blank'))]);
  try{
    await other.locator('main[data-ready="true"]').waitFor();
    await other.waitForFunction(()=>connected&&model?.testing&&model.tick>=1501);
    await other.evaluate(()=>StudioView.persist({favoriteTracks:[['cpu','gpu']],appearance:'dark'}));
    await command('监看主页');
    await p.evaluate(()=>StudioView.settled());
    await check(async()=>{
      const saved=(await api('init')).view;
      return saved.recentCommands.join()==='live'&&saved.appearance==='dark'&&saved.favoriteTracks[0].join()==='cpu,gpu';
    },'a shortcut from an older tab preserves another tab’s color and new favorite');
    for(const change of [{rememberCommand:'logs'},{recentCommands:[]}]){
      await other.evaluate(fields=>StudioView.persist({},fields),change);
      await command('监看主页');await p.evaluate(()=>StudioView.settled());
      const expected=change.rememberCommand?'live,logs':'live';
      ok(JSON.parse(fs.readFileSync(file,'utf8')).recentCommands.join()===expected,
        'repeating the same command accounts for another tab’s '+(change.rememberCommand?'newer command':'cleared list'));
    }
    await other.evaluate(()=>StudioView.persist({favoriteTracks:[['cpu','gpu'],['fps','low']]},{addFavorite:['fps','low']}));
    await p.evaluate(()=>StudioView.persist({favoriteTracks:[]},{removeFavorite:['cpu','gpu']}));
    await check(async()=>{
      const view=(await api('init')).view;
      return view.favoriteTracks.length===1&&view.favoriteTracks[0].join()==='fps,low'&&view.recentCommands.join()==='live';
    },'cross-tab removal resolves an ordered set, never a stale favorite position');
    await p.evaluate(()=>StudioView.persist({favoriteTracks:[['cpu','gpu'],['fps','low'],['gpu','cpu']]}));
    await other.evaluate(()=>StudioView.persist({},{removeFavorite:['cpu','gpu']}));
    await click('#customTracksBtn');await click('[data-research-preset="thermal"]');await favorite();
    await check(()=>StudioView.options.favoriteTracks.length===3&&
      !StudioView.options.favoriteTracks.some(ids=>ids.join()==='cpu,gpu')&&
      $('#favoriteTracks').getAttribute('aria-pressed')==='true',
      'an older, full picker can save into a slot released from another page');
    await key('Escape');
    await require('./StudioWindows.cjs')({p,other,ok});
  }finally{await other.close()}
  await restore(prior);await resize(size.width,size.height);await reload();
};
