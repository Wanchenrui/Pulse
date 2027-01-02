"use strict";
const $=s=>document.querySelector(s), $$=s=>[...document.querySelectorAll(s)];
const esc=v=>String(v??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const finite=v=>typeof v==='number'&&Number.isFinite(v);
const num=(v,n=1)=>finite(v)?String(Number(v.toFixed(n))):'—';
const clock=(t,date=false)=>{const d=new Date(t);return !finite(d.getTime())?'—':(date?String(d.getMonth()+1).padStart(2,'0')+'/'+String(d.getDate()).padStart(2,'0')+'  ':'')+d.toTimeString().slice(0,8)};
const scenes={Daily:'日常',Competitive:'竞技游戏',HeavyGame:'大型游戏',Media:'影音',Compute:'计算',Idle:'空闲'};
const authorityNames={Observer:'仅观察',Candidate:'等待确认',Recovering:'恢复中',Active:'自动执行',Releasing:'撤回中',Blocked:'只读'};
const evidenceNames={Valid:'有效',Insufficient:'样本不足',DeliveryDelayed:'投递延迟',EventLoss:'事件丢失',ForegroundChanged:'前台切换',FrameCapTransition:'帧限切换',SuspectedLoading:'可能在加载',WindowTruncated:'采样中断'};
const themes={'obsidian-glass':'深海','porcelain-light':'白瓷','tactical-oled':'熄灯'};
const themeId=v=>Object.hasOwn(themes,v)?v:['nano','crt'].includes(v)?'tactical-oled':'obsidian-glass';
const hasOwn=(x,k)=>Object.prototype.hasOwnProperty.call(x,k);
// Live refreshes can touch hundreds of fields. Preserve selected text and
// accessibility nodes, and leave unchanged controls alone between samples.
function setText(el,value){
  const next=String(value??'');
  if(el.textContent===next)return;
  if(el.firstChild?.nodeType===3&&el.firstChild===el.lastChild)el.firstChild.data=next;
  else el.textContent=next;
}
function setAttr(el,name,value){
  const next=String(value);
  if(el.getAttribute(name)!==next)el.setAttribute(name,next);
}
function setHidden(el,hidden){
  if(el.hidden!==hidden)el.hidden=hidden;
}
// A draft in another window can outlive its copy of the applied settings.
// Telemetry stays useful, but that copy no longer describes the active policy.
const settingsStale=()=>model?.revision>saved?.revision||$('#conflict').hidden===false;

let model, config, saved, labels, liveSample, liveAether, series, archive=null;
let page=0, tab=0, group=0, domain=0, selected=0, pin=null, paused=false, dirty=false, saving=false;
let connected=false, stopped=false, syncing=false, key='', popupTimer, history=[], logAt=0;
let streamController, streamTimer, streamWatch, streamSequence=0, reconnects=0, range='fast', switching=false;
const pageId=crypto.randomUUID().replaceAll('-','');
let pageSequence=0;
let token=location.hash.slice(1);
window.history.replaceState(null,'','/');

const paths={
  star:'m12 2 3 6.5 7 .9-5.2 5 1.3 7L12 18l-6.1 3.4 1.3-7-5.2-5 7-.9Z',
  help:'M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0ZM9 9a3 3 0 0 1 6 0c0 2-3 2-3 5m0 3h.01',
  cpu:'M6 6h12v12H6ZM9 2v4m6-4v4M9 18v4m6-4v4M2 9h4m-4 6h4m12-6h4m-4 6h4M10 10h4v4h-4Z',
  gpu:'M2 5h20v12H2ZM7 17v3m4-3v3m4-3v3M6 11h.1M10 11h.1M19 11a3 3 0 1 1-6 0 3 3 0 1 1 6 0',
  memory:'M2 6h20v12H2ZM6 10v3m4-3v3m4-3v3m4-3v3M5 18v2m4-2v2m6-2v2m4-2v2',
  shield:'M12 2 3.5 5.5V11c0 5.8 4.2 9 8.5 11 4.3-2 8.5-5.2 8.5-11V5.5ZM8.5 12l2.4 2.4L16 9',
  auto:'M12 3 9.5 9.5 3 12l6.5 2.5L12 21l2.5-6.5L21 12l-6.5-2.5ZM19 2v4m-2-2h4',
  monitor:'M2 4h20v13H2ZM12 17v4m-5 0h10',
  info:'M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0ZM12 11v5m0-9h.01',
  compare:'M3 8h17l-3-3m4 11H4l3 3',
  waveform:'M2 12h4l3-8 5 16 3-10 2 2h3',
  theme:'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0ZM12 3v18',
  left:'M15 6 9 12l6 6',right:'M9 6l6 6-6 6',
  history:'M3 12a9 9 0 1 0 3-6.7L3 8m0-5v5h5m4-1v5l3 2',
  download:'M12 3v12m-5-5 5 5 5-5M4 15v4a1 1 0 0 0 1 1h14a1 1 0 0 0 1-1v-4',
  pause:'M8 5v14M16 5v14', play:'M7 4 20 12 7 20Z', plus:'M5 12h14M12 5v14', cross:'m6 6 12 12M18 6 6 18',
  activity:'M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Zm2 5h10M7 12h10M7 16h6',
  pin:'M8 3h8l-1 7 4 4H5l4-4-1-7Zm4 11v7',
  arrow:'M4 12h15m-6-6 6 6-6 6', external:'M13 4h7v7m0-7L9 15m0-10H5a1 1 0 0 0-1 1v13a1 1 0 0 0 1 1h13a1 1 0 0 0 1-1v-4',
  undo:'M9 5 3 11l6 6m-6-6h11c5 0 7 3 7 8',
  refresh:'M20 6v5h-5m5 0a8 8 0 0 0-14-4M4 18v-5h5m-5 0a8 8 0 0 0 14 4',
  check:'m4 12 5 5L20 6', up:'m6 14 6-6 6 6', down:'m6 10 6 6 6-6', handle:'M9 5h.1M15 5h.1M9 12h.1M15 12h.1M9 19h.1M15 19h.1',
  warning:'m11 4-9 15h20L13 4a1 1 0 0 0-2 0ZM12 9v4m0 3h.01', inspect:'M2 12h4l3-7 5 14 3-7h5',
  eye:'M2 12q10-15 20 0-10 15-20 0Zm13 0a3 3 0 1 0-6 0 3 3 0 1 0 6 0Z',
  table:'M3 5h18v14H3ZM3 10h18M9 10v9M15 10v9',
  sliders:'M4 6h7m4 0h5M4 12h3m4 0h9M4 18h11m4 0h1M13 4v4M9 10v4M17 16v4',
  search:'M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14Zm5 12 4 4',
  sort:'m7 9 5-5 5 5m0 6-5 5-5-5',
  copy:'M9 9h10v11H9ZM5 15H4V4h11v1'
};
const icon=(id,size=16)=>'<svg aria-hidden="true" viewBox="0 0 24 24" width="'+size+'" height="'+size+'" fill="none" stroke="currentColor" stroke-width="'+(id==='handle'?3:id==='pause'?3:1.8)+'" stroke-linecap="round" stroke-linejoin="round"><path d="'+paths[id]+'"/></svg>';
const diskSuffix={Temp:'温度',Read:'读取',Write:'写入',Ms:'响应',Queue:'队列',Ops:'IOPS',Life:'寿命',Probe2:'探头 2',Probe3:'探头 3'};
let frozenDisks=null;
function diskSample(){
  return paused&&!archive&&frozenDisks||model.sample;
}
function diskName(i){
  // Old recordings have no drive mapping. Never assign today's volume letters.
  return (!archive&&diskSample()['disk'+i+'Label']||'盘 '+i);
}
function diskPresent(i){
  const sample=diskSample();
  if(!archive&&sample.diskCount>0)return i<=sample.diskCount;
  return ['Temp','Read','Write','Ms','Ops','Life'].some(suffix=>{
    const id='disk'+i+suffix;
    return !archive&&finite(sample[id])||series[id]?.some(finite);
  });
}
function includeMetric(id){
  const m=/^disk([12])/.exec(id);
  return !m||diskPresent(+m[1])||m[1]==='1'&&!diskPresent(2);
}
function label(id){
  const m=/^disk([12])(.+)$/.exec(id);
  if(m&&diskSuffix[m[2]])return diskName(+m[1])+' '+diskSuffix[m[2]];
  return {memory:'物理内存',available:'可用内存',drives:'磁盘温度',fps:'前台提交',p99:'前台 P99',mediaFps:'播放提交',mediaP99:'播放 P99',
    spikes:'长帧',phiStutter:'卡顿程度',commit:'内存提交',pCore:'性能核',eCore:'能效核'}[id]||labels[id]?.split('|')[0]||id;
}
const unit=id=>{const u=labels[id]?.split('|')[1]||'';return u==='fps'?'FPS':u};
const options=(o,v)=>Object.entries(o).map(([k,t])=>'<option value="'+esc(k)+'" '+(String(v)===k?'selected':'')+'>'+esc(t)+'</option>').join('');
const field=(title,control)=>'<label class="field"><span>'+esc(title)+'</span>'+control+'</label>';
const select=(path,opts,val,title='')=>'<select '+(title?'aria-label="'+esc(title)+'"':'')+' data-path="'+path+'">'+options(opts,val)+'</select>';
const input=(path,val,type='text',extra='')=>'<input data-path="'+path+'" type="'+type+'" value="'+esc(val)+'" '+extra+'>';
const check=(path,title,enabled,help='',disabled=false)=>'<label class="switch"><span><b>'+esc(title)+'</b>'+(help?'<small>'+esc(help)+'</small>':'')+'</span><input role="switch" type="checkbox" data-path="'+path+'" '+(enabled?'checked':'')+(disabled?' disabled':'')+'></label>';
const panel=(pairs,note='')=>'<dl class="values">'+pairs.map(([k,v,at])=>'<div><dt>'+esc(k)+(at?'<time>'+esc(at)+'</time>':'')+'</dt><dd>'+esc(v)+'</dd></div>').join('')+'</dl>'+(note?'<p class="text">'+esc(note)+'</p>':'');
function updateValues(el,pairs,note=''){
  const list=el.firstElementChild,rows=list?.children;
  if(!list?.matches('dl.values')||rows.length!==pairs.length||!!list.nextElementSibling!==!!note||
      pairs.some(([label,,at],i)=>{
        const dt=rows[i].firstElementChild;
        return dt.firstChild?.textContent!==label||!!dt.lastElementChild!==!!at;
      })){
    el.innerHTML=panel(pairs,note);
    return;
  }
  pairs.forEach(([,value,at],i)=>{
    const row=rows[i];
    setText(row.lastElementChild,value);
    if(at)setText(row.firstElementChild.lastElementChild,at);
  });
  if(note)setText(list.nextElementSibling,note);
}
function segment(el,names,active,attr){
  el.innerHTML=names.map((t,i)=>'<button '+attr+'="'+i+'" aria-pressed="'+(active===i)+'" class="'+(active===i?'sel':'')+'">'+esc(t)+'</button>').join('');
}
function aetherOf(src){
  const m=src||model,s=m?.sample||{},a=m?.aether||{};
  return {
    authority:a.authority||s.authority||'Observer',
    workload:a.workload||s.scene||'Daily',
    thermalStage:a.thermalStage??s.thermalGrade??0,
    paused:a.paused??s.paused??false,
    packingCount:a.packingCount??s.packingCount??0,
    pendingCount:a.pendingCount??s.pendingCount??0,
    verify:(a.verifying??s.verifying)?'核验 '+(a.verifiedBlocks??s.verifiedBlocks??0)+'/47':(a.waitingBaseline??s.waitingBaseline)?'等待稳定基线':'暂无对照核验',
    healedCount:a.healedCount??s.healedCount??0,
    antiHijackCount:a.antiHijackCount??s.antiHijackCount??0,
    shieldedCount:a.shieldedCount??s.shieldedCount??0,
    governorActive:!!(a.governorActive??s.governorActive??false),
    governorRatePct:a.governorRatePct>0?a.governorRatePct:(s.governorRatePct>0?s.governorRatePct:100),
    spilloverActive:!!(a.spilloverActive??s.spilloverActive),
    pCoreCapMHz:a.pCoreCapMHz??s.pCoreCapMHz??0,
    eCoreCapMHz:a.eCoreCapMHz??s.eCoreCapMHz??0,
    commitVelocity:finite(a.commitVelocity)?a.commitVelocity:s.commitVelocity,
    p50:finite(a.p50)?a.p50:s.p50,p95:finite(a.p95)?a.p95:s.p95,
    phiStutter:finite(a.phiStutter)?a.phiStutter:s.phiStutter,
    isLoadingScreen:!!(a.isLoadingScreen??s.isLoadingScreen),
    evidence:a.evidence||(s.frameCount>=10?'Valid':'Insufficient'),
    osBuild:a.osBuild||0,isWin11:!!a.isWin11,
    topTargetName:a.topTargetName||s.target||''
  };
}
function ensureHorizon(c){
  c.horizon=Object.assign({pinned:false,ceilingKiss:true,topEdgeWheel:true,singleKeyPeek:true,peekKey:'ScrollLock',capsuleSeconds:4},c.horizon||{});
  c.brain=Object.assign({daily:true,learning:true,gameMemory:true,allowJobAssignment:false,whitelist:[],rules:[]},c.brain||{});
  for(const p of c.profiles??[]){p.pillLeft??='cpu';p.pillRight??='gpu'}
  return c;
}
function renderAetherStrip(){
  const a=aetherOf();
  const row=(title,value)=>'<div><span>'+esc(title)+'</span><strong>'+esc(value)+'</strong></div>';
  const strip=$('#aetherStrip');
  // Keep both counts separately labeled. Their units are processes.
  const html=row('CPU 让路',a.packingCount+' 项')+row('内存保护',a.shieldedCount+' 项')+
    row('作业限速',a.governorActive?a.governorRatePct+'%':'未限速');
  if(strip.innerHTML!==html)strip.innerHTML=html;
}
function details(){renderDetails()}
// Keep the measured temperature visible independently of permission to act.
// The sampler owns source validation and freshness, even when viewing a fixed chart.
function packageReading(s,stage){
  const known=finite(s.cpuTemp)&&s.cpuTemp>=1&&s.cpuTemp<=125;
  const verified=known&&finite(s.cpuStamp)&&s.cpuStamp>0&&s.packageVerified===true;
  const value=known?num(s.cpuTemp)+' °C':'—';
  const source=s.cpuSource?.trim()||(known?'温度来源未标明':'未收到封装温度读数');
  const status=settingsStale()?(verified?'温控读数 G'+stage+' · 配置待同步':'温控配置待同步'):
    !saved.brain.thermal?'自动温控已关':verified?'温控判断 G'+stage:
    stage>0?'G'+stage+' 待复核':'温控只读';
  return {value,verified,source,status};
}
function cause(){
  const s=liveSample||model.sample,a=aetherOf({sample:s,aether:liveAether||model.aether});
  $('#undo').textContent=a.paused?'恢复让路检查':'撤销让路并暂停 30 分钟';
  $('#auditSummary').textContent='最近 '+history.length+' 条 · CPU 让路 '+a.packingCount+' · 反抢占 '+a.antiHijackCount+' · 内存 '+a.shieldedCount+' · 待恢复 '+a.pendingCount;
  const text=[authorityNames[a.authority]||a.authority,packageReading(s,a.thermalStage).status,
    '优先级修复 '+a.healedCount,a.verify,a.governorActive?'作业限速 '+a.governorRatePct+'%':'未限速',
    a.spilloverActive?'借用空闲性能核':'常规分核'];
  const memo=s.competitionReason||s.learningReason||s.brainStatus;
  const summary=[['现场',s.sceneReason],['判断',memo],['复核',s.learningOutcome]];
  const seen=new Set();
  const describe=([label,value])=>{
    if(!value||seen.has(value))return '';
    seen.add(value);
    return '<div'+(label==='判断'?' class="judgment"':'')+'><dt>'+esc(label)+'</dt><dd>'+esc(value)+'</dd></div>';
  };
  const lines=summary.map(describe).join('');
  const detail=[...new Set([s.learningReason,s.brainDetail])].filter(v=>v&&![...seen].some(m=>m.includes(v))).map(esc).join('<br>');
  const body='<h2>'+esc(s.sceneName||'正在取样')+'</h2><dl class="reason-lines">'+lines+'</dl>'+
    '<div class="tags">'+text.map(t=>'<span>'+esc(t)+'</span>').join('')+'</div>';
  const root=$('#reason');
  if(!root.querySelector?.('details')){
    root.innerHTML='<div class="cause-body">'+body+'</div><details class="reason-extra" '+(detail?'':'hidden')+'><summary>详细判断</summary><p class="text">'+detail+'</p></details>';
  }else{
    const area=root.querySelector('.cause-body');
    if(area.innerHTML!==body)area.innerHTML=body;
    const block=root.querySelector('details');
    block.hidden=!detail;
    const more=block.querySelector('p');
    if(more.innerHTML!==detail)more.innerHTML=detail;
  }
}
async function audit(){ await refreshAudit(true) }

async function api(cmd){
  let res;
  if(cmd==='hide'||cmd==='wake')cmd+=' '+pageId+' '+(++pageSequence);
  try{
    res=await fetch('/api',{method:'POST',body:(key?key+' ':'')+cmd,cache:'no-store',
      keepalive:cmd.startsWith('viewprefs '),signal:AbortSignal.timeout(9000)});
  }catch{throw Error('未收到本机控制台的响应')}
  if(!res.ok)throw Error('本地会话已失效，请从托盘重新打开');
  const result=await res.json();
  if(result?.error)throw Error(result.error);
  return result;
}
function toast(message){
  clearTimeout(popupTimer);
  $('#toast').textContent=message;
  $('#toast').hidden=false;
  popupTimer=setTimeout(()=>$('#toast').hidden=true,3800);
}
function syncSampleLabels(){
  const live=connected?'实时':'上次采样';
  $('.decision .now-mark').textContent=live;
  $('.room-title h2').textContent=connected?'当前内存余量':'上次采样的内存余量';
  $('#memoryRoom').setAttribute('aria-label',live+'内存余量');
  $('#vitalStrip').setAttribute('aria-label',connected?'当前实时状态，定格时仍会更新':'上次采样，已断开连接');
  $('#proBrainPanel').setAttribute('aria-label','调度引擎'+live+'遥测');
  $('#cores').setAttribute('aria-label','各逻辑处理器的'+live+'负载');
}
function fault(e){
  const wasConnected=connected;
  connected=false;
  if(wasConnected){StudioView.interrupt();StudioGuide.connectionChanged()}
  setText($('#error span'),e.message||'暂时无法连接本机控制台');
  setHidden($('#error'),false);
  setText($('#state'),'连接中断');
  $('.status').classList.add('disconnected');
  document.documentElement.dataset.offline='true';
  syncSampleLabels();
  if(!model){
    $('header').inert=true;
    $('#retry').focus();
  }
  if(model&&saved){
    if(tab===0)draw();
    if(tab===2)showTemperatureSource();
  }
}
function online(){
  reconnects=0;
  if(!connected){
    connected=true;syncSampleLabels();StudioGuide.connectionChanged();
    if(tab===0&&paused&&$('#pause').dataset.offline==='true')draw();
  }
  setHidden($('#error'),true);
  $('.status').classList.remove('disconnected');
  delete document.documentElement.dataset.offline;
  const state=model.demo?'模拟体验':(model.testing?'验证 · ':'')+(model.sample.locked?'节能':'采样中');
  if($('#state').textContent!==state)$('#state').textContent=state;
}
function ask(message,title='确认修改',verb='确认应用'){
  const d=$('#confirm');
  $('#title').textContent=title;
  $('#prompt').textContent=message;
  $('button[value="yes"]').textContent=verb;
  d.returnValue='';
  d.showModal();
  return new Promise(resolve=>d.onclose=()=>resolve(d.returnValue==='yes'));
}
// A single viewport crossfade includes the canvases. No per-row transitions,
// animated sensor ticks or timed repaints when an OS preference changes.
let appearanceTransition=null,appearanceGeneration=0;
function paperMode(night,manual=false){
  const root=document.documentElement;
  const generation=++appearanceGeneration;
  appearanceTransition?.skipTransition();
  appearanceTransition=null;
  const apply=()=>{
    if(generation!==appearanceGeneration)return;
    // Hover transitions must not leave buttons in the old palette when the
    // chart is captured. Release the temporary override after the next paint.
    if(root.dataset.night!==undefined&&root.dataset.night!==String(night))root.dataset.swapping='';
    if(root.hasAttribute('data-swapping')){
      requestAnimationFrame(()=>requestAnimationFrame(()=>{
        if(generation===appearanceGeneration)delete root.dataset.swapping;
      }));
    }
    root.dataset.night=String(night);
    setAttr($('#paper'),'aria-pressed',night);
    setText($('#paper span'),night?'日间':'夜间');
    if(model&&tab===0&&$('#groups').childElementCount)chart(true);
    if(trialDialog.open&&trialResult)paintTrial();
  };
  const animate=manual&&document.startViewTransition&&!document.hidden&&
    root.dataset.night!==undefined&&root.dataset.night!==String(night)&&root.dataset.reduced!=='true'&&
    matchMedia('(prefers-reduced-motion:no-preference) and (forced-colors:none)').matches;
  if(!animate){apply();return}
  let transition;
  try{transition=document.startViewTransition(apply)}catch{apply();return}
  appearanceTransition=transition;
  // Rapid toggles cancel the snapshot, not the requested appearance.
  transition.ready.catch(()=>{});
  transition.finished.finally(()=>{
    if(appearanceTransition===transition)appearanceTransition=null;
  });
}
function focusHeading(){
  const heading=$('main>section:not([hidden]) h1');
  if(heading){
    window.scrollTo(0,0);
    heading.focus({preventScroll:true});
  }
}
$('.skip-link').addEventListener('click',e=>{
  e.preventDefault();
  if($('main').inert){$('#retry').focus();return}
  focusHeading();
});

function draftChanges(){
  const items=[];
  const names={
    brain:'调度',dryRun:'仅模拟',games:'游戏',media:'影音',daily:'日常操作',learning:'本机学习',thermal:'自动温控',
    qosHealer:'修复前台优先级',antiHijack:'处理后台抢占',memoryShield:'内存保护',gameMemory:'游戏中调整内存优先级',spillover:'借用性能核',jobGovernor:'作业组限速',
    allowJobAssignment:'允许加入作业组',whitelist:'长期豁免',page:'常用布局',monitor:'显示器',dockOffset:'水平位置',
    auto:'按场景切换',dodge:'自动收起',logging:'本地记录',gamePassThrough:'同屏隐藏',fullGpu:'完整显卡诊断',lite:'轻量绘制',
    reduceMotion:'减少动态效果',direct:'线路 A',proxy:'线路 B',dock:'停靠位置',horizon:'悬浮条',topEdgeWheel:'滚轮切换',
    peekKey:'速览按键',singleKeyPeek:'按住速览',ceilingKiss:'停留展开',pinned:'固定展开',name:'布局名称',theme:'配色',
    pillLeft:'收起左栏',pillRight:'收起右栏',
    cut:'展开圆角',opacity:'底色不透明度',refraction:'边线深浅',scenes:'场景',id:'名称',style:'显示方式',width:'宽度',seconds:'秒数',
    enabled:'启用',scene:'场景',metric:'指标',threshold:'触发值',release:'恢复值',releaseSeconds:'恢复等待',action:'动作'
  };
  function value(x,k){
    if(x===undefined)return '无';
    if(typeof x==='boolean')return x?'开':'关';
    if(Array.isArray(x))return x.map(v=>k==='scenes'?scenes[v]||v:v).join('、')||'空';
    if(k==='theme')return themes[themeId(x)];
    if(k==='pillLeft'||k==='pillRight')return pillName(x);
    if(k==='page')return config.profiles[x]?.name||x;
    if(k==='monitor')return x?'副屏 '+x:'主屏';
    if(k==='style')return styles[x]||x;
    if(k==='dock')return ({top:'贴顶',bottom:'贴底',float:'拖动位置',taskbar:'任务栏上方'})[x]||x;
    if((k==='id'&&hasOwn(labels,x))||k==='metric')return label(x);
    if(k==='action')return ({alert:'提醒',yield:'让路',cool:'降温'})[x]||x;
    if(k==='scene')return scenes[x]||'任意活动场景';
    if(['cut','opacity','refraction'].includes(k))return x<0?'主题默认':formatMaterial(k,x);
    if(typeof x==='object')return x.style?label(x.id)+' / '+styles[x.style]:x.id||'空';
    return x===''?'空':x;
  }
  function collect(a,b,where='',k=''){
    if(JSON.stringify(a)===JSON.stringify(b))return;
    if(['slots','profiles','rules'].includes(k)){
      for(let i=0;i<Math.max(a.length,b.length);i++){
        const title=k==='profiles'?'布局「'+(a[i]||b[i]).name+'」':where+' / '+(k==='slots'?'显示项 ':'规则 ')+(i+1);
        collect(a[i],b[i],title);
      }
    }else if(a&&b&&typeof a==='object'&&!Array.isArray(a)){
      for(const field of new Set([...Object.keys(a),...Object.keys(b)])){
        if(field==='revision')continue;
        if(k==='brain'&&field==='dryRun'){
          const mode=dry=>dry?'只记录建议':'允许调整';
          if(a.dryRun!==b.dryRun)items.push([where+' / 执行方式',mode(a.dryRun),mode(b.dryRun)]);
          continue;
        }
        const name=['profiles','rules','slots'].includes(field)?'':names[field]||field;
        collect(a[field],b[field],[where,name].filter(Boolean).join(' / '),field);
      }
    }else items.push([where,value(a,k),value(b,k)]);
  }
  collect(saved,config);
  return items;
}
$('#draft').addEventListener('click',()=>{
  $('#edits').innerHTML=draftChanges().map(([name,old,next])=>
    '<div><b>'+esc(name)+'</b><span>'+esc(old)+'</span><i aria-hidden="true">→</i><strong>'+esc(next)+'</strong></div>').join('');
  $('#changeset').showModal();
});
function mark(){
  dirty=JSON.stringify(config)!==JSON.stringify(saved);
  $('#draft').hidden=!dirty;
  $('#draft').disabled=saving;
  $('.save-actions').classList.toggle('dirty',dirty);
  if(dirty)$('#draft').textContent='核对修改 ('+draftChanges().length+')';
  $('#save').disabled=!dirty||saving;
  $('#save').textContent=saving?'应用中…':dirty?'应用修改':'已同步';
  $('#discard').hidden=!dirty;
  $('#discard').disabled=saving;
}
function syncTheme(){
  const id=themeId(saved.profiles[model.page]?.theme);
  const root=document.documentElement;
  root.dataset.theme=id;
  root.dataset.reduced=String(saved.reduceMotion);
}
function refreshForms(){
  mark();
  syncTheme();
  if(tab===1)workshop();
  if(tab===2)rules();
}
function adopt(raw){
  config=ensureHorizon(raw);saved=structuredClone(config);
  $('#conflict').hidden=true;
  refreshForms();
}
async function save(){
  if(!dirty||saving)return;
  if(!$('#conflict').hidden)return toast('请先处理其他窗口的修改');
  // A discarded draft can still have stale controls on a hidden tab.
  // Validate the visible controls here. App.Save validates the entire draft.
  const bad=$('main > section:not([hidden]) [data-path]:invalid');
  if(bad){bad.reportValidity();return}
  const notes=[];
  const next=config.brain, prev=saved.brain;
  if(!next.dryRun&&(prev.dryRun||JSON.stringify(next)!==JSON.stringify(prev)))
    notes.push('应用后，Pulse 可以按勾选的规则调整后台优先级和温控策略。');
  const gameMemoryOn=c=>!c.dryRun&&c.games&&c.memoryShield&&c.gameMemory;
  if(gameMemoryOn(next)&&!gameMemoryOn(prev))
    notes.push('游戏运行稳定、物理内存持续紧张且磁盘空闲时，可调低一个长期闲置进程的页面优先级。Windows 决定何时回收物理页。');
  if(next.jobGovernor&&next.allowJobAssignment&&(!prev.allowJobAssignment||!prev.jobGovernor||prev.dryRun&&!next.dryRun||!prev.learning&&next.learning))
    notes.push('应用后允许把后台进程加入作业组。解除限速后，进程仍会留在作业组，直到该进程退出。');
  if((config.direct&&config.direct!==saved.direct)||(config.proxy&&config.proxy!==saved.proxy))
    notes.push('将约每 3 秒向填写的目标发送一次探测。请确认目标允许测速。');
  if(model.demo)notes.splice(0,notes.length,'改动只在这次模拟体验中生效。关闭后会还原示例，系统设置不会改变。');
  if(notes.length&&!(await ask(notes.join('\n\n'),model.demo?'应用到模拟体验':'确认修改')))return;
  saving=true;mark();$('main').inert=true;
  try{
    const result=await api('save '+JSON.stringify(config));
    model.revision=result.revision;
    adopt(result);
    toast(model.demo?'已应用到本次模拟体验':'已保存并应用');
  }catch(e){
    toast(e.message);
    if(/重新载入|其他页面|冲突/.test(e.message))showConflict();
  }finally{saving=false;$('main').inert=false;mark()}
}
function showConflict(){
  if(!$('#conflict').hidden)return;
  $('#conflict').hidden=false;
  if(tab===1){layoutStatus();syncPillControls();syncPillPin();preview()}
  if(tab===2)showTemperatureSource();
}
async function checkConfig(){
  if(syncing||saving||model.revision<=saved.revision)return;
  if(dirty){showConflict();return}
  syncing=true;
  try{
    const fresh=await api('config');
    if(!dirty&&!saving&&fresh.revision>saved.revision)adopt(fresh);
    else if(fresh.revision>saved.revision)showConflict();
  }catch(e){toast(e.message)}
  finally{syncing=false}
}
// Preserve independent edits. Treat reordered component/rule lists as units,
// so a tray edit can never silently move a change onto the wrong component.
async function reconcile(merge){
  if(saving||syncing)return;
  if(!merge&&!await ask('当前未应用的修改将丢失。','载入最新配置','放弃草稿'))return;
  syncing=true;
  try{
    const fresh=ensureHorizon(await api('config'));
    if(!merge){adopt(fresh);return}
    const eq=(a,b)=>JSON.stringify(a)===JSON.stringify(b);
    const conflicts=[];
    function combine(base,mine,theirs,k=''){
      if(eq(base,mine)||eq(mine,theirs))return theirs;
      if(eq(base,theirs))return mine;
      if(k==='profiles'&&mine.length===theirs.length)return mine.map((p,i)=>combine(base[i],p,theirs[i]));
      if(mine&&theirs&&typeof mine==='object'&&!Array.isArray(mine)){
        const result=Object.fromEntries(Object.keys(theirs).map(key=>[key,combine(base[key],mine[key],theirs[key],key)]));
        // Separate windows may select the same reading for opposite sides.
        // Keep the draft pair together only if a field-wise merge duplicates it.
        if(hasOwn(result,'pillLeft')&&result.pillLeft===result.pillRight){
          conflicts.push('收起双栏');
          result.pillLeft=mine.pillLeft;
          result.pillRight=mine.pillRight;
        }
        return result;
      }
      conflicts.push(k);
      return mine;
    }
    const combined=combine(saved,config,fresh);
    const duplicate=conflicts.includes('收起双栏')?'合并后左右栏会重复，将保留草稿中的这一对读数。':'';
    if(conflicts.length&&!await ask('有 '+conflicts.length+' 项被同时更改。'+duplicate+'继续会把草稿里的这些设置放回编辑区，仍需核对后点“应用修改”。','保留冲突项的草稿值','保留并核对'))return;
    saved=fresh;
    config=structuredClone(combined);
    $('#conflict').hidden=true;
    refreshForms();
    toast('已合并，请核对后应用');
  }catch(e){toast(e.message)}
  finally{syncing=false}
}

function go(i,focus=true){
  if(i===tab){if(focus)focusHeading();return}
  if((i===1||i===2)&&updateInProgress())return toast('更新中。可在“版本更新”取消下载，或等安装完成后再修改设置。');
  if(tab===0){replaySerial++;markX=null;scrub=null;if(archive)pause(false)}
  if(tab===3)evidenceChoice(false);
  tab=i;
  $('#toast').hidden=true;
  $$('main > section').forEach((el,n)=>el.hidden=n!==i);
  $$('nav button').forEach((el,n)=>{
    el.classList.toggle('active',n===i);
    if(n===i)el.setAttribute('aria-current','page');else el.removeAttribute('aria-current');
  });
  window.scrollTo(0,0);
  if(i===0&&!StudioView.tick())draw();
  document.title=(model.demo?'Pulse 模拟体验':'Pulse')+'   /   '+$('nav .active').textContent;
  if(i===1)workshop();
  if(i===2)rules();
  if(i===3){$('#seeFeedback').hidden=true;cause();audit()}
  if(i===4)readVersion();
  // Retain the rail's keyboard position on direct navigation. A link or
  // command that hides the invoking control needs a new focus destination.
  if(focus)focusHeading();
  $('#pageStatus').textContent=focus?'':'已打开 '+$('nav .active').textContent;
}
let updateView=0;
function requestedPage(ticket){
  if($('dialog[open]')||!ticket||ticket===updateView||document.hidden||saving||$('#confirm').open||dragging>=0)return;
  updateView=ticket;
  if(tab===4)readVersion();else go(4,false);
  api('viewed '+ticket).catch(()=>{if(updateView===ticket)updateView=0});
}
function appendRows(tail){
  const dest=model.series;
  const fields=['time','gpuPowerStamp',...model.columns,'signals','room'];
  if(range!=='slow')fields.push('cpuPowerStamp','cpuPowerWindowMs','cpuPowerSource');
  for(const [k,id] of fields.entries()){
    if(id==='gpuPowerStamp'&&range==='slow')continue;
    if(tail.reset||!dest[id])dest[id]=[];
    for(const row of tail.rows)dest[id].push(row[k]);
    if(dest[id].length>300)dest[id].splice(0,dest[id].length-300);
  }
  const invalid=dest.time.length-tail.frameTail;
  if(invalid>0)for(const id of model.frameFields)dest[id]?.fill(null,0,invalid);
  // A background player can survive a foreground switch, and conversely.
  const invalidMedia=dest.time.length-tail.mediaTail;
  if(invalidMedia>0)for(const id of ['mediaFps','mediaP99'])dest[id]?.fill(null,0,invalidMedia);
}
function accept(update){
  if(update.error)throw Error(update.error);
  const current=model.page,waitingForFirstSample=!model.tick;
  if(update.rows)appendRows(update);
  // The stream sends only changed properties after the first snapshot.
  // A cleared alarm arrives as an explicit null, like any other lost reading.
  Object.assign(model.sample,update.sample);
  Object.assign(model.aether,update.aether);
  for(const [name,value] of Object.entries(update))
    if(!['rows','reset','sample','aether'].includes(name))model[name]=value;
  liveSample=model.sample;liveAether=model.aether;
  if(!paused&&!archive)series=model.series;
  if(current!==model.page){
    syncTheme();
    if(tab===1)layoutStatus();
  }
  online();checkConfig();requestedPage(update.updateView);
  if(document.hidden)return;
  if(waitingForFirstSample&&model.tick>0&&tab===4&&!versionPending&&!updateInProgress())readVersion();
  if(tab===0){
    if(paused){liveHeading();eventList()}
    else if(!StudioView.tick())draw();
  }
  if(tab===1&&dragging<0)preview();
  if(tab===2)showTemperatureSource();
  if(tab===3){cause();if(Date.now()-logAt>5000)refreshAudit(false)}
  setFeedback();
}
function stopStream(){
  streamSequence++;
  clearTimeout(streamTimer);
  clearTimeout(streamWatch);
  streamController?.abort();
}
async function connect(){
  if(stopped||switching||!model)return;
  stopStream();
  const generation=streamSequence;
  const control=new AbortController();
  streamController=control;
  const arm=()=>{
    clearTimeout(streamWatch);
    streamWatch=setTimeout(()=>{if(!document.hidden)control.abort()},8000);
  };
  try{
    arm();
    // POST keeps the per-tab capability out of URLs and referrers.
    const response=await fetch('/api/stream',{method:'POST',cache:'no-store',signal:control.signal,
      body:key+' stream '+range+' '+(model.cursor||0)+' '+(model.eventId||0)+' '+pageId+' '+(++pageSequence)});
    if(stopped||generation!==streamSequence)return;
    if(response.status===429){
      clearTimeout(streamWatch);
      fault(new Error('已有 4 个页面在监看，请关闭一个页面后重新连接。'));
      return;
    }
    if(!response.ok||!response.body)throw Error('控制台已断开，请从托盘重新打开');
    if(document.hidden)api('hide').catch(()=>{});
    const reader=response.body.getReader(),decoder=new TextDecoder();
    let pending='';
    for(;;){
      const chunk=await reader.read();
      if(stopped||generation!==streamSequence)return;
      if(chunk.done)throw Error('控制台已停止，等待连接');
      arm();
      pending+=decoder.decode(chunk.value,{stream:true});
      let end;
      while((end=pending.indexOf('\n\n'))!==-1){
        const packet=pending.slice(0,end);
        pending=pending.slice(end+2);
        if(packet.startsWith('data: '))accept(JSON.parse(packet.slice(6)));
      }
    }
  }catch(e){
    if(stopped||generation!==streamSequence)return;
    clearTimeout(streamWatch);
    const installing=versionInfo?.state==='installing';
    const retry=reconnects<5&&!installing&&!document.hidden;
    const message=installing?'正在安装。请在重启后从托盘重新打开控制台。':
      retry?'连接中断，正在尝试恢复…':model?.demo?'演示连接中断，请重试或重新打开模拟体验。':'连接已中断，请重试或从托盘重新打开控制台。';
    fault(new Error(message));
    if(retry)streamTimer=setTimeout(connect,Math.min(8000,500*2**reconnects++));
  }
}
async function changeScale(){
  if(switching||archive)return;
  replaySerial++;
  const next=$('#scale').value;
  switching=true;
  $('#scale').disabled=true;
  stopStream();
  try{
    const data=await api(next);
    range=next;
    clearMeasure();anchor=null;markX=null;paused=false;pin=null;archive=null;frozenDisks=null;
    accept(data);
  }catch(e){$('#scale').value=range;toast(e.message)}
  finally{switching=false;$('#scale').disabled=false;connect()}
}
async function init(){
  try{
    if(token){
      key=(await api('hello '+token)).key;
      token='';
      try{sessionStorage.setItem('pulse-session',key)}catch{}
    }else if(!key){
      try{key=sessionStorage.getItem('pulse-session')||''}catch{}
    }
    if(!key)throw Error('请从 Pulse 托盘打开控制台');
    model=await api('init');
    if(model.demo){
      document.title='Pulse 模拟体验   /   监看';
      $('.status').title='仅演示合成数据，操作不改变系统设置';
      $('#updates .heading .small').textContent='模拟体验 · 仅使用本地合成数据';
      $('#edition .row .small').textContent='操作只在演示中生效';
      $('#checkUpdate').hidden=true;
      $('#edition [data-open="1"] small').textContent='可排列读数并比较布局。模拟体验只显示预览，关闭后还原示例。';
    }
    liveSample=model.sample;liveAether=model.aether;labels=model.labels;
    series=model.series;page=model.page;
    adopt(model.config);
    StudioView.init(model.view);
    segment($('#groups'),Object.keys(groups),window.customMetricIds?-1:group,'data-group');
    $('#domain').innerHTML=options(domains,domain);
    $('main').inert=false;$('main').dataset.ready='true';$('header').inert=false;
    online();PulseResearch.init();draw();setFeedback();requestedPage(model.updateView);connect();
  }catch(e){fault(e)}
}

window.addEventListener('DOMContentLoaded',()=>{
  // Keep keyboard focus and programmatic navigation below both sticky notices.
  new ResizeObserver(([entry])=>document.documentElement.style.setProperty('--notice-size',entry.contentRect.height+'px')).observe($('#notices'));
  $$('[data-icon]').forEach(el=>el.innerHTML=icon(el.dataset.icon));
  init();
});
window.addEventListener('beforeunload',e=>{
  if(dirty){e.preventDefault();e.returnValue=''}
});
window.addEventListener('pagehide',()=>{
  stopped=true;stopStream();
  if(key)navigator.sendBeacon('/api',key+' detach '+pageId);
});
window.addEventListener('pageshow',e=>{if(e.persisted){stopped=false;connect()}});
document.addEventListener('visibilitychange',()=>{
  if(!key||stopped)return;
  if(document.hidden){StudioView.interrupt();api('hide').catch(()=>{});return}
  api('wake').then(()=>{if(!connected)connect()}).catch(()=>connect());
  if(tab===4||updateInProgress())readVersion();
});
document.addEventListener('keydown',e=>{
  if(e.defaultPrevented||e.isComposing||e.keyCode===229)return;
  // Alt+1…5 opens a page directly. Digits alone stay free for charts and
  // fields, and nothing fires while a dialog or an input method is active.
  if(!e.ctrlKey&&!e.metaKey&&model&&!saving&&!$('dialog[open]')&&
     !e.target.closest?.('input,textarea,select,[contenteditable]')){
    if(e.altKey&&!e.shiftKey&&/^[1-5]$/.test(e.key)){
      e.preventDefault();if(!e.repeat)go(+e.key-1);return;
    }
    if(!e.altKey&&['?','？'].includes(e.key)){
      e.preventDefault();if(!e.repeat)$('#measureKeys').click();return;
    }
  }
  if((e.ctrlKey||e.metaKey)&&e.key.toLowerCase()==='s'&&!e.altKey){
    e.preventDefault();
    if(config&&dirty&&!$('dialog[open]'))save();
  }
});
document.addEventListener('click',async e=>{
  const el=e.target.closest('button');
  if(!el||el.disabled)return;
  if(el.id==='retry'){
    reconnects=0;
    if(model){connect();if(tab===4||updateInProgress())readVersion()}
    else init();
    return;
  }
  if(!model)return;
  if(el.dataset.tab!=null){go(+el.dataset.tab,false);return}
  if(el.dataset.open!=null){go(+el.dataset.open);return}
  if(el.id==='save'){await save();return}
  if(el.id==='discard'){
    if(await ask('放弃本次尚未应用的全部修改？','撤销修改','放弃修改')){
      if($('#conflict').hidden){config=structuredClone(saved);refreshForms();toast('已撤销未应用的修改')}
      else try{adopt(await api('config'))}catch(e){toast(e.message)}
    }
    return;
  }
  if(el.id==='merge'||el.id==='reload'){await reconcile(el.id==='merge');return}
});
