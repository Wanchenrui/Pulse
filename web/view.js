"use strict";
// The controller chooses a new port on every launch. View preferences belong
// to this installation, never to a scheduler draft or a recorded time series.
const StudioView=(()=>{
  const system=matchMedia('(prefers-color-scheme: dark)');
  const options={backdrop:'system',appearance:'system',research:false,followScene:false,restoreTracks:false,tracks:[],
    favoriteTracks:[],recentCommands:[]};
  let savingView=null,legacy=null,observed='',since=0,last=0,stable=false;
  const pending=[];
  let confirmed={recentCommands:[],favoriteTracks:[]};
  const layoutFor={Daily:0,Idle:0,Media:6,Compute:5,Competitive:2,HeavyGame:2};
  function sceneGroup(scene){
    const normal=hasOwn(layoutFor,scene)?layoutFor[scene]:0;
    if(!normal)return 0;
    // A frame from a previous foreground app or an unrelated download
    // must not make an empty game / playback view look appropriate.
    const s=model.sample,r=model.series;
    const recent=id=>{
      const row=r[id];
      if(!row)return false;
      for(let i=r.time.length-1;i>=Math.max(0,r.time.length-3);i--){
        if(finite(row[i]))return true;
        if(i&&((r.signals?.[i]&(1<<21))||r.time[i]-r.time[i-1]>(range==='slow'?9250:1850)))break;
      }
      return false;
    };
    if(normal===2&&(!s.foregroundFrames||model.aether.currentFrames===false||!['fps','low','p99','spikes'].some(recent)))return 0;
    if(normal===6&&!['mediaFps','mediaP99','nvDec','nvEnc'].some(recent))return 0;
    if(normal===5&&!['cpu','workerCores','pCore','eCore','dpc'].some(recent))return 0;
    return normal;
  }
  function init(view){
    if(view){Object.assign(options,view);confirmed=view}
    else if(!model.demo){
      // Import only display choices from old pages on the same origin.
      try{
        const old=localStorage.getItem('pulse-night'),pro=localStorage.getItem('pulse-pro');
        if(old!==null)options.appearance=old==='true'?'dark':'light';
        options.research=pro==='true';
        legacy={};
        if(old!==null)legacy.appearance=options.appearance;
        if(pro!==null)legacy.research=options.research;
        const list=JSON.parse(localStorage.getItem('pulse-custom-tracks')||'[]');
        if(Array.isArray(list))options.tracks=[...new Set(list.filter(k=>metricIds.some(a=>a.includes(k))))].slice(0,6);
        if(options.tracks.length<2)options.tracks=[];
        else legacy.tracks=options.tracks;
      }catch{}
    }
    applyAppearance();
    const restored=options.tracks.filter(k=>hasOwn(labels,k)&&metricIds.some(list=>list.includes(k)));
    if(options.restoreTracks&&restored.length>=2)window.customMetricIds=restored;
    if(options.followScene&&model.tick&&!model.sample.locked&&hasOwn(layoutFor,model.sample.scene))group=sceneGroup(model.sample.scene);
    domain=window.customMetricIds?Math.max(0,metricIds.findIndex(list=>list.includes(window.customMetricIds[0]))):[0,0,3,5,4,0,1,2][group];
    updateFollow();
  }
  // An older tab can still be active. Never replace its unrelated settings,
  // and identify a favorite by its ordered channels rather than its position.
  function persist(changes,edit=changes){
    Object.assign(options,changes);
    const job={change:{...legacy,...edit},saved:false};
    pending.push(job);
    legacy=null;
    savingView??=Promise.resolve().then(flush);
    return savingView.then(()=>job.saved);
  }
  async function flush(){
    try{
      while(pending.length){
        const job=pending.shift(),change=job.change;
        try{
          confirmed=await api('viewprefs '+JSON.stringify(change));
          job.saved=true;
        }catch(e){
          // A locked file also makes init.view unavailable. Retain the last
          // confirmed lists, including an empty first-run list, in that case.
          if(change.addFavorite||change.removeFavorite||change.rememberCommand||change.recentCommands||change.favoriteTracks){
            try{confirmed=(await api('init')).view||confirmed}catch{}
          }
          if(!change.addFavorite||confirmed.favoriteTracks.length<3)
            toast('无法保存本次视图偏好，其他设置不受影响');
        }
        if(!pending.length){
          options.recentCommands=confirmed.recentCommands;
          if(JSON.stringify(options.favoriteTracks)!==JSON.stringify(confirmed.favoriteTracks)){
            options.favoriteTracks=confirmed.favoriteTracks;
            window.PulseResearch?.refreshFavorites?.(change.addFavorite||change.removeFavorite?'':'已同步其他窗口的收藏');
          }
        }
      }
    }finally{savingView=null}
  }
  // Do not lose a final quick command when the user closes or reloads the
  // controller. The in-flight request already uses fetch's keepalive option.
  window.addEventListener('pagehide',()=>{
    if(!key)return;
    while(pending.length&&navigator.sendBeacon('/api',key+' viewprefs '+JSON.stringify(pending[0].change)))pending.shift();
  });
  function applyAppearance(manual=false){
    const auto=options.appearance==='system';
    const night=auto?system.matches:options.appearance==='dark';
    paperMode(night,manual);
    const button=$('#paper');
    button.title=(auto?'正在跟随系统。':'')+'切换控制台明暗，不改变悬浮条配色';
    button.setAttribute('aria-label',(night?'日间':'夜间')+'，'+button.title);
    $('#followPaper').setAttribute('aria-pressed',String(auto));
  }
  function setAppearance(mode){
    if(!['light','dark','system'].includes(mode))return;
    persist({appearance:mode});
    applyAppearance(true);
  }
  system.addEventListener('change',()=>{if(options.appearance==='system')applyAppearance()});
  $('#paper').onclick=()=>setAppearance((options.appearance==='system'?system.matches:options.appearance==='dark')?'light':'dark');
  $('#followPaper').onclick=()=>setAppearance(options.appearance==='system'?
    (system.matches?'dark':'light'):'system');
  function updateFollow(){
    const b=$('#followScene'),hint=$('#followHint'),on=options.followScene;
    b.setAttribute('aria-pressed',String(on));
    hint.hidden=!on;
    const message=!on?'仅切换曲线，不改调度设置':!connected?'连接中断，暂缓跟随':paused?'定格期间暂缓跟随':
      '场景稳定 5 秒后切换曲线，手动选组可停止跟随';
    if(hint.textContent!==message)hint.textContent=message;
    b.title=(on?(paused?'定格期间暂缓切换。':'正在跟随场景。'):'按场景自动切换曲线。')+
      '游戏看流畅度，帧采集受限且暂无读数时看负载。影音看播放，计算看核心，日常看负载。手动选组后停止跟随。';
  }
  function interrupt(){
    observed='';since=last=0;stable=false;
  }
  function setFollow(on){
    interrupt();
    persist(on?{followScene:true,restoreTracks:false}:{followScene:false});
    updateFollow();
    if(on&&connected&&!paused&&!switching&&model.tick&&!model.sample.locked&&hasOwn(layoutFor,model.sample.scene))
      changeGroup(sceneGroup(model.sample.scene));
  }
  $('#followScene').onclick=()=>setFollow(!options.followScene);
  // Wait for consecutive, distinct observations. Never move a frozen graph,
  // interrupt a pointer gesture, or change the page behind an open dialog.
  function tick(){
    if(!options.followScene||!model.tick)return false;
    const s=model.sample,t=s.time;
    if(!connected||!finite(t)||!hasOwn(layoutFor,s.scene)||s.locked||document.hidden){
      interrupt();return false;
    }
    const next=sceneGroup(s.scene),signature=s.scene+'|'+next;
    if(observed!==signature||t<last||t-last>4000){observed=signature;since=t;stable=false}
    last=t;
    if(t-since>=5000)stable=true;
    if(!stable||paused||tab!==0||switching||scrub||markX!==null||$('dialog[open]')||
       document.activeElement?.closest('#groups,#tracks,#extrema'))return false;
    if(next===group&&!window.customMetricIds)return false;
    changeGroup(next);
    return true;
  }
  function manual(){
    if(options.followScene)setFollow(false);
  }
  const backdrop=()=>options.backdrop;
  function setBackdrop(mode){
    if(['system','dark','light'].includes(mode))persist({backdrop:mode});
  }
  return {backdrop,setBackdrop,init,persist,settled:()=>savingView,options,manual,setAppearance,setFollow,sceneGroup,updateFollow,tick,interrupt};
})();

// Read on demand. Holding a snapshot keeps the explanation stable while the
// reader explores it, even if the foreground workload changes every second.
const StudioGuide=(()=>{
  const dialog=$('#shortcuts');
  let suggested=0,stamp='';
  function connectionChanged(){
    if(!dialog.open||$('#guideNow').hidden||!stamp)return;
    $('#guideStamp').textContent=(connected?'已重连，请刷新解读':'已断开 · 上次采样')+'　'+stamp;
    if(document.activeElement===$('#guideInspect'))$('#guideRefresh').focus();
    $('#guideInspect').disabled=true;
  }
  function explain(){
    const s=model.sample,a=aetherOf(),ready=model.tick>0;
    stamp=ready?clock(s.time,true):'等待首次采样';
    // A candidate in --test mode may still receive actual hardware readings.
    const source=model.demo?'模拟快照':model.testing?'验证快照':'本机快照';
    $('#guideStamp').textContent=(connected?source:'已断开 · 上次采样')+'　'+stamp;
    const facts=[];
    function fact(title,description){facts.push('<div><dt>'+esc(title)+'</dt><dd>'+esc(description)+'</dd></div>')}
    const limit=packageReading(s,a.thermalStage);
    const scene=s.sceneName||scenes[s.scene]||'正在识别';
    if(ready){
      fact(scene,s.locked?'锁屏期间暂停常规采样。':s.sceneReason||'按前台活动识别场景。');
      const mode=saved.brain.dryRun?'只记录建议':'允许调整';
      const active=a.paused?'让路已暂停':authorityNames[a.authority]||'状态未确认';
      const counts=[a.packingCount&&'CPU 让路 '+a.packingCount+' 项',a.shieldedCount&&'内存保护 '+a.shieldedCount+' 项',
        a.antiHijackCount&&'反抢占 '+a.antiHijackCount+' 项',a.governorActive&&'作业限速 '+a.governorRatePct+'%',
        a.pendingCount&&'等待恢复 '+a.pendingCount+' 项'].filter(Boolean);
      const why=s.competitionReason||s.learningReason||s.brainStatus;
      const policy=settingsStale()?'配置待同步':!connected?'断开前的设置「'+mode+'」':
        saved.brain.dryRun&&a.authority==='Active'?'执行状态待核验':'已应用「'+mode+'」';
      fact(policy+' · '+active,[counts.join('，'),why].filter(Boolean).join('。')||'尚无调度判断记录。');
      if(s.severity>0||s.brainAlert>0){
        const sensor=s.severity>0&&s.severity>=(s.brainAlert||0);
        fact((sensor?s.warning:s.brainStatus)||'采样预警',(sensor?s.detail:s.brainDetail)||'可在记录页核对当时的状态。');
      }
      fact('CPU 封装温度 '+limit.value,limit.source+' · '+limit.status+'。'+
        (limit.verified?'温控等级表示判断结果，实际频率还受系统和硬件影响。':'缺少可用于自动温控的可信读数。'));
      if(frameSourceLimited())fact('帧采集受限','无法读取前台帧间隔。仍可查看处理器、显卡和内存负载。');
      else if(s.foregroundFrames&&model.aether.currentFrames!==false&&s.frameCount>0&&finite(s.fps)){
        fact('前台提交 '+num(s.fps,0)+' FPS','统计应用提交的帧间隔。'+
          (s.frameCount>=10&&finite(s.p99)?'P99 为 '+num(s.p99,2)+' ms，约 99% 的间隔不超过这个值。':'暂时没有足够的帧间隔计算 P99。'));
      }
    }else fact('还没有可用读数','收到第一条采样后，可刷新本页查看当时的调度状态。');
    // Never infer a fault from a missing sensor, or choose a historical point
    // for a live explanation. The shortcut is explicit about leaving a replay.
    suggested=(s.throttled||s.gpuThrottled||a.thermalStage>0)?1:
      s.commit>=95||finite(s.available)&&s.available<1.5?7:StudioView.sceneGroup(s.scene);
    const button=$('#guideInspect');
    button.textContent=(paused?'退出回看，':'')+'看'+Object.keys(groups)[suggested]+'曲线';
    button.disabled=!ready||switching||!connected;
    $('#guideFacts').innerHTML=facts.join('');
  }
  function chapter(id){
    for(const b of $$('[data-guide]')){
      const selected=b.dataset.guide===id;
      b.setAttribute('aria-pressed',String(selected));
      $('#'+b.dataset.guide).hidden=!selected;
    }
    if(id==='guideNow')explain();
    if(id==='guideStart'){
      const recent=$('[data-guide-action="recent"]');
      recent.querySelector('b').textContent=archive?'退出回看，查看最近 30 秒':'刚才有点卡，先看走势';
      recent.disabled=switching||!model.tick;
    }
    dialog.scrollTop=0;
  }
  function open(id='guideStart'){
    if(!model||saving||$('dialog[open]'))return;
    if(document.activeElement===document.body)$('#measureKeys').focus({preventScroll:true});
    chapter(id);dialog.showModal();
    $('[data-guide="'+id+'"]').focus({preventScroll:true});
  }
  $('#measureKeys').onclick=()=>open();
  $('#guideRefresh').onclick=explain;
  dialog.addEventListener('click',e=>{
    const b=e.target.closest('button');
    if(!b||b.disabled)return;
    if(b.dataset.guide){chapter(b.dataset.guide);return}
    const action=b.dataset.guideAction;
    if(!action)return;
    dialog.close();
    if(action==='policy'||action==='audit')return go(action==='policy'?2:3);
    if(action==='layout'){
      go(1);
      if(tab===1)$('#pillLeft').focus();
      return;
    }
    if(action==='trial'){
      go(2);
      if(tab===2)openTrial(-1);
      return;
    }
    if(action==='memory')return openCharges();
    if(action==='custom')return $('#customTracksBtn').click();
    if(tab!==0)go(0);
    if(action==='recent'){if(archive)pause(false);return recentWindow()}
    if(action==='inspect'){
      if(paused)pause(false);
      changeGroup(suggested,true);focusChart();
    }
  });
  dialog.addEventListener('close',()=>{
    if(!dialog.open){stamp='';$('#guideFacts').replaceChildren()}
  });
  return {open,connectionChanged};
})();
