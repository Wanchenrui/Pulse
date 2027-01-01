"use strict";
// The controller chooses a new port on every launch. View preferences belong
// to this installation, never to a scheduler draft or a recorded time series.
const StudioView=(()=>{
  const system=matchMedia('(prefers-color-scheme: dark)');
  const options={backdrop:'system',appearance:'system',research:false,followScene:false,restoreTracks:false,tracks:[]};
  let savingView=false,pending=null,observed='',since=0,last=0,stable=false;
  const layoutFor={Daily:0,Idle:0,Media:6,Compute:5,Competitive:2,HeavyGame:2};
  function sceneGroup(scene){
    const normal=layoutFor[scene];
    // Follow only a group with actual observations. Manual choices remain
    // available, even for a device that has yet to report its first sample.
    if(normal&&!Object.values(groups)[normal].some(k=>model.series[k]?.some(finite)))return 0;
    return normal;
  }
  function init(view){
    if(view)Object.assign(options,view);
    else if(!model.demo){
      // Import only display choices from old pages on the same origin.
      try{
        const old=localStorage.getItem('pulse-night');
        if(old!==null)options.appearance=old==='true'?'dark':'light';
        options.research=localStorage.getItem('pulse-pro')==='true';
        const list=JSON.parse(localStorage.getItem('pulse-custom-tracks')||'[]');
        if(Array.isArray(list))options.tracks=[...new Set(list.filter(k=>metricIds.some(a=>a.includes(k))))].slice(0,6);
        if(options.tracks.length<2)options.tracks=[];
      }catch{}
    }
    applyAppearance();
    const restored=options.tracks.filter(k=>hasOwn(labels,k)&&includeMetric(k));
    if(options.restoreTracks&&restored.length>=2)window.customMetricIds=restored;
    if(options.followScene&&model.tick&&hasOwn(layoutFor,model.sample.scene))group=sceneGroup(model.sample.scene);
    domain=window.customMetricIds?Math.max(0,metricIds.findIndex(list=>list.includes(window.customMetricIds[0]))):[0,0,3,5,4,0,1,2][group];
    updateFollow();
  }
  async function persist(changes){
    Object.assign(options,changes);
    pending=JSON.stringify(options);
    if(savingView)return;
    savingView=true;
    try{
      while(pending){
        const json=pending;pending=null;
        try{await api('viewprefs '+json)}
        catch{if(!pending)toast('本页已切换，暂时无法保存视图偏好')}
      }
    }finally{savingView=false}
  }
  function applyAppearance(){
    const auto=options.appearance==='system';
    paperMode(auto?system.matches:options.appearance==='dark');
    const button=$('#paper');
    button.title=(auto?'正在跟随系统。':'')+'切换控制台明暗，不改变悬浮条配色';
    button.setAttribute('aria-label',button.title);
    $('#followPaper').setAttribute('aria-pressed',String(auto));
  }
  function setAppearance(mode){
    if(!['light','dark','system'].includes(mode))return;
    persist({appearance:mode});
    applyAppearance();
  }
  system.addEventListener('change',()=>{if(options.appearance==='system')applyAppearance()});
  $('#paper').onclick=()=>setAppearance(document.documentElement.dataset.night==='true'?'light':'dark');
  $('#followPaper').onclick=()=>setAppearance(options.appearance==='system'?
    (system.matches?'dark':'light'):'system');
  function updateFollow(){
    const b=$('#followScene'),on=options.followScene;
    b.setAttribute('aria-pressed',String(on));
    b.title=(on?(paused?'定格期间暂缓切换。':'正在跟随场景。'):'按场景自动切换曲线。')+
      '游戏看流畅度，帧采集受限且暂无读数时看负载。影音看播放，计算看核心，日常看负载。手动选组后停止跟随。';
  }
  function setFollow(on){
    observed='';since=last=0;stable=false;
    persist(on?{followScene:true,restoreTracks:false}:{followScene:false});
    updateFollow();
    if(on&&!paused&&model.tick&&hasOwn(layoutFor,model.sample.scene))changeGroup(sceneGroup(model.sample.scene));
  }
  $('#followScene').onclick=()=>setFollow(!options.followScene);
  // Wait for consecutive, distinct observations. Never move a frozen graph,
  // interrupt a pointer gesture, or change the page behind an open dialog.
  function tick(){
    if(!options.followScene||!model.tick)return false;
    const s=model.sample,t=s.time;
    if(!finite(t)||!hasOwn(layoutFor,s.scene)||s.locked||document.hidden){
      observed='';stable=false;return false;
    }
    const next=sceneGroup(s.scene),signature=s.scene+'|'+next;
    if(observed!==signature||t<last||t-last>4000){observed=signature;since=t;stable=false}
    last=t;
    if(t-since>=5000)stable=true;
    if(!stable||paused||tab!==0||switching||scrub||markX!==null||$('dialog[open]')||
       document.activeElement?.closest('#groups,#tracks,#scope,#extrema'))return false;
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
  return {backdrop,setBackdrop,init,persist,options,manual,setAppearance,setFollow,updateFollow,tick};
})();
