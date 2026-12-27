"use strict";
const $=s=>document.querySelector(s), $$=s=>[...document.querySelectorAll(s)];
const esc=v=>String(v??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const finite=v=>typeof v==='number'&&Number.isFinite(v);
const num=(v,n=1)=>finite(v)?String(Number(v.toFixed(n))):'—';
const clock=(t,date=false)=>{const d=new Date(t);return !finite(d.getTime())?'—':(date?String(d.getMonth()+1).padStart(2,'0')+'/'+String(d.getDate()).padStart(2,'0')+'  ':'')+d.toTimeString().slice(0,8)};
const scenes={Daily:'日常',Competitive:'竞技游戏',HeavyGame:'大型游戏',Media:'影音',Compute:'计算',Idle:'空闲'};
const authorityNames={Observer:'仅观察',Candidate:'等待确认',Recovering:'恢复中',Active:'自动执行',Releasing:'撤回中',Blocked:'只读'};
const evidenceNames={Valid:'有效',Insufficient:'样本不足',DeliveryDelayed:'投递延迟',EventLoss:'事件丢失',ForegroundChanged:'前台切换',FrameCapTransition:'帧限切换',SuspectedLoading:'可能在加载',WindowTruncated:'采样中断'};
const themes={'obsidian-glass':'曜石','porcelain-light':'瓷白','tactical-oled':'纯黑'};
const themeId=v=>Object.hasOwn(themes,v)?v:['nano','crt'].includes(v)?'tactical-oled':'obsidian-glass';
const hasOwn=(x,k)=>Object.prototype.hasOwnProperty.call(x,k);

let model, config, saved, labels, liveSample, liveAether, series, archive=null;
let page=0, tab=0, group=0, domain=0, selected=0, pin=null, paused=false, dirty=false, saving=false;
let connected=false, stopped=false, syncing=false, key='', popupTimer, history=[], logAt=0;
let streamController, streamTimer, streamWatch, streamSequence=0, reconnects=0, range='fast', switching=false;
const pageId=crypto.randomUUID().replaceAll('-','');
let token=location.hash.slice(1);
window.history.replaceState(null,'','/');

const paths={
  scope:'M4 4h16q2 0 2 2v12q0 2-2 2H4q-2 0-2-2V6q0-2 2-2ZM5 12h3l2-5 4 10 2-5h3',
  hud:'M4 4h16a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2Zm-2 6h20M6 7h2m3 0h4',
  sliders:'M4 6h4m5 0h7M4 12h10m4 0h2M4 18h3m5 0h8M12 6a2 2 0 1 1-4 0 2 2 0 0 1 4 0Zm6 6a2 2 0 1 1-4 0 2 2 0 0 1 4 0Zm-7 6a2 2 0 1 1-4 0 2 2 0 0 1 4 0Z',
  history:'M3 12a9 9 0 1 0 3-6.7L3 8m0-5v5h5m4-1v5l3 2',
  box:'M12 3 3 8v9l9 5 9-5V8l-9-5Zm-9 5 9 5 9-5m-9 5v9M7.5 5.5l9 5',
  pulse:'M2 12h5l3-9 4 18 3-9h5',
  game:'M8 5h8c3 0 4 3 5 7l1 5c.5 3-3 4-5 1l-2-2H9l-2 2c-2 3-5.5 2-5-1l1-5c1-4 2-7 5-7Zm0 3v5m-2.5-2.5h5M15 12h.3M18 9h.3',
  download:'M12 3v12m-5-5 5 5 5-5M4 15v4a1 1 0 0 0 1 1h14a1 1 0 0 0 1-1v-4',
  pause:'M8 5v14M16 5v14', play:'M7 4 20 12 7 20Z', plus:'M5 12h14M12 5v14', cross:'m6 6 12 12M18 6 6 18',
  brain:'M12 5c-3-5-9 0-7 4-4 2-3 7 0 8-1 4 5 6 7 2 2 4 8 2 7-2 3-1 4-6 0-8 2-4-4-9-7-4Zm0 0v14M5 9c0 1 1 2 3 2m11-2c0 1-1 2-3 2M5 17c0-1 1-2 3-2m11 2c0-1-1-2-3-2',
  activity:'M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Zm2 5h10M7 12h10M7 16h6',
  shield:'m12 2 8 3v7c0 4-3 7-8 10-5-3-8-6-8-10V5l8-3Zm-4 10 3 3 5-6',
  pin:'M8 3h8l-1 7 4 4H5l4-4-1-7Zm4 11v7',
  arrow:'M4 12h15m-6-6 6 6-6 6', external:'M13 4h7v7m0-7L9 15m0-10H5a1 1 0 0 0-1 1v13a1 1 0 0 0 1 1h13a1 1 0 0 0 1-1v-4',
  undo:'M9 5 3 11l6 6m-6-6h11c5 0 7 3 7 8',
  refresh:'M20 6v5h-5m5 0a8 8 0 0 0-14-4M4 18v-5h5m-5 0a8 8 0 0 0 14 4',
  check:'m4 12 5 5L20 6', up:'m6 14 6-6 6 6', down:'m6 10 6 6 6-6', handle:'M9 5h.1M15 5h.1M9 12h.1M15 12h.1M9 19h.1M15 19h.1',
  warning:'m11 4-9 15h20L13 4a1 1 0 0 0-2 0ZM12 9v4m0 3h.01', inspect:'M3 10h18m-9-7v14m-4 4h8',
  eye:'M2 12q10-15 20 0-10 15-20 0Zm13 0a3 3 0 1 0-6 0 3 3 0 1 0 6 0Z'
};
const icon=(id,size=16)=>'<svg aria-hidden="true" viewBox="0 0 24 24" width="'+size+'" height="'+size+'" fill="none" stroke="currentColor" stroke-width="'+(id==='handle'?3:id==='pause'?3:1.8)+'" stroke-linecap="round" stroke-linejoin="round"><path d="'+paths[id]+'"/></svg>';
const diskSuffix={Temp:'温度',Read:'读取',Write:'写入',Ms:'响应',Queue:'队列',Ops:'IOPS',Life:'寿命',Probe2:'探头 2',Probe3:'探头 3'};
function diskName(i){
  // Old recordings have no drive mapping. Never assign today's volume letters.
  return (!archive&&model.sample['disk'+i+'Label']||'盘 '+i);
}
function diskPresent(i){
  const sample=model.sample;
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
  return {drives:'磁盘温度',fps:'前台提交',p99:'前台 P99',mediaFps:'播放提交',mediaP99:'播放 P99',
    spikes:'微卡顿',phiStutter:'卡顿程度',commit:'内存提交',pCore:'性能核',eCore:'能效核'}[id]||labels[id]?.split('|')[0]||id;
}
const unit=id=>labels[id]?.split('|')[1]||'';
const options=(o,v)=>Object.entries(o).map(([k,t])=>'<option value="'+esc(k)+'" '+(String(v)===k?'selected':'')+'>'+esc(t)+'</option>').join('');
const field=(title,control)=>'<label class="field"><span>'+esc(title)+'</span>'+control+'</label>';
const select=(path,opts,val,title='')=>'<select '+(title?'aria-label="'+esc(title)+'"':'')+' data-path="'+path+'">'+options(opts,val)+'</select>';
const input=(path,val,type='text',extra='')=>'<input data-path="'+path+'" type="'+type+'" value="'+esc(val)+'" '+extra+'>';
const check=(path,title,enabled,help='',disabled=false)=>'<label class="switch"><span><b>'+esc(title)+'</b>'+(help?'<small>'+esc(help)+'</small>':'')+'</span><input role="switch" type="checkbox" data-path="'+path+'" '+(enabled?'checked':'')+(disabled?' disabled':'')+'></label>';
const panel=(pairs,note='')=>'<dl class="values">'+pairs.map(([k,v])=>'<div><dt>'+esc(k)+'</dt><dd>'+esc(v)+'</dd></div>').join('')+'</dl>'+(note?'<p class="text">'+esc(note)+'</p>':'');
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
  c.brain=Object.assign({daily:true,learning:true,allowJobAssignment:false,whitelist:[],rules:[]},c.brain||{});
  return c;
}
function renderAetherStrip(){
  const a=aetherOf();
  $('#aetherStrip').innerHTML='<div><span>CPU 让路 / 内存保护</span><strong>'+esc(a.packingCount)+' / '+esc(a.shieldedCount)+'</strong></div>'+
    '<div><span>后台限速</span><strong>'+esc(a.governorActive?a.governorRatePct+'%':'未限速')+'</strong></div>';
}
function details(){renderDetails()}
function cause(){
  const s=liveSample||model.sample,a=aetherOf({sample:s,aether:liveAether||model.aether});
  $('#undo').textContent=a.paused?'恢复让路检查':'撤销让路并暂停 30 分钟';
  $('#auditSummary').textContent='最近 '+history.length+' 条 · CPU 让路 '+a.packingCount+' · 反抢占 '+a.antiHijackCount+' · 内存 '+a.shieldedCount+' · 待恢复 '+a.pendingCount;
  const text=[authorityNames[a.authority]||a.authority,'温控 G'+a.thermalStage,
    '优先级修复 '+a.healedCount,a.verify,a.governorActive?'作业限速 '+a.governorRatePct+'%':'未限速',
    a.spilloverActive?'借用空闲性能核':'常规分核'];
  $('#reason').innerHTML='<h2>'+esc(s.sceneName)+' · '+esc(s.brainStatus||s.learningStage||'观察中')+'</h2>'+
    '<p class="text">'+[s.sceneReason,s.brainDetail,s.learningReason,s.learningOutcome].filter(Boolean).map(esc).join('<br>')+'</p>'+
    '<div class="tags">'+text.map(t=>'<span>'+esc(t)+'</span>').join('')+'</div>';
}
async function audit(){ await refreshAudit(true) }

async function api(cmd){
  let res;
  try{
    res=await fetch('/api',{method:'POST',body:(key?key+' ':'')+cmd,cache:'no-store',signal:AbortSignal.timeout(9000)});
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
function fault(e){
  connected=false;
  $('#error span').textContent=e.message||'暂时无法连接本机控制台';
  $('#error').hidden=false;
  $('#state').textContent='连接中断';
  $('.status').classList.add('disconnected');
}
function online(){
  reconnects=0;
  connected=true;
  $('#error').hidden=true;
  $('.status').classList.remove('disconnected');
  $('#state').textContent=(model.testing?'验证 · ':'')+(model.sample.locked?'节能':'本机在线');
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
function mark(){
  dirty=JSON.stringify(config)!==JSON.stringify(saved);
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
  const colors=model.themes[id];
  for(const name of ['base','accent','rail','primary','secondary','critical'])
    root.style.setProperty('--'+name,colors[name]);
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
    notes.push('自动执行已开启。符合条件时，Pulse 可调整后台任务的优先级和你允许的温控策略。');
  if(next.jobGovernor&&next.allowJobAssignment&&(!prev.allowJobAssignment||!prev.jobGovernor||prev.dryRun&&!next.dryRun))
    notes.push('已允许把后台进程加入作业组。解除限速后，进程仍会留在作业组，直到该进程退出。');
  if((config.direct&&config.direct!==saved.direct)||(config.proxy&&config.proxy!==saved.proxy))
    notes.push('将约每 3 秒向填写的目标发送一次探测。请确认目标允许测速。');
  if(notes.length&&!(await ask(notes.join('\n\n'))))return;
  saving=true;mark();$('main').inert=true;
  try{
    const result=await api('save '+JSON.stringify(config));
    model.revision=result.revision;
    adopt(result);
    toast('已保存并应用');
  }catch(e){
    toast(e.message);
    if(/重新载入|其他页面|冲突/.test(e.message))$('#conflict').hidden=false;
  }finally{saving=false;$('main').inert=false;mark()}
}
async function checkConfig(){
  if(syncing||saving||model.revision<=saved.revision)return;
  if(dirty){$('#conflict').hidden=false;return}
  syncing=true;
  try{
    const fresh=await api('config');
    if(!dirty&&!saving&&fresh.revision>saved.revision)adopt(fresh);
    else if(fresh.revision>saved.revision)$('#conflict').hidden=false;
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
        return Object.fromEntries(Object.keys(theirs).map(key=>[key,combine(base[key],mine[key],theirs[key],key)]));
      }
      conflicts.push(k);
      return mine;
    }
    const combined=combine(saved,config,fresh);
    if(conflicts.length&&!await ask('有 '+conflicts.length+' 项被同时更改。继续会把草稿里的这些设置放回编辑区，仍需核对后点“应用修改”。','保留冲突项的草稿值','保留并核对'))return;
    saved=fresh;
    config=structuredClone(combined);
    $('#conflict').hidden=true;
    refreshForms();
    toast('已合并，请核对后应用');
  }catch(e){toast(e.message)}
  finally{syncing=false}
}

function go(i){
  if(i===tab)return;
  if((i===1||i===2)&&updateInProgress())return toast('更新中。可在“版本更新”取消下载，或等安装完成后再修改设置。');
  if(tab===0&&paused)pause(false);
  tab=i;
  $('#toast').hidden=true;
  $$('main > section').forEach((el,n)=>el.hidden=n!==i);
  $$('nav button').forEach((el,n)=>{
    el.classList.toggle('active',n===i);
    if(n===i)el.setAttribute('aria-current','page');else el.removeAttribute('aria-current');
  });
  window.scrollTo(0,0);
  if(i===0)draw();
  if(i===1)workshop();
  if(i===2)rules();
  if(i===3){cause();audit()}
  if(i===4)readVersion();
}
let updateView=0;
function requestedPage(ticket){
  if(!ticket||ticket===updateView||document.hidden||saving||$('#confirm').open||dragging>=0)return;
  updateView=ticket;
  if(tab===4)readVersion();else go(4);
  api('viewed '+ticket).catch(()=>{if(updateView===ticket)updateView=0});
}
function appendRows(tail){
  const dest=model.series;
  const fields=['time','gpuPowerStamp',...model.columns];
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
    if(!paused)draw();
    else {liveHeading();eventList()}
  }
  if(tab===1&&dragging<0)preview();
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
      body:key+' stream '+range+' '+(model.cursor||0)+' '+(model.eventId||0)+' '+pageId});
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
      retry?'连接中断，正在尝试恢复…':'连接已中断，请重试或从托盘重新打开控制台。';
    fault(new Error(message));
    if(retry)streamTimer=setTimeout(connect,Math.min(8000,500*2**reconnects++));
  }
}
async function changeScale(){
  if(switching||archive)return;
  const next=$('#scale').value;
  switching=true;
  $('#scale').disabled=true;
  stopStream();
  try{
    const data=await api(next);
    range=next;
    paused=false;pin=null;archive=null;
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
    liveSample=model.sample;liveAether=model.aether;labels=model.labels;
    series=model.series;page=model.page;
    adopt(model.config);
    segment($('#groups'),Object.keys(groups),0,'data-group');
    $('#domain').innerHTML=options(domains,domain);
    $('main').inert=false;
    online();draw();setFeedback();requestedPage(model.updateView);connect();
  }catch(e){fault(e)}
}

window.addEventListener('DOMContentLoaded',()=>{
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
  if(document.hidden){api('hide').catch(()=>{});return}
  api('wake').then(()=>{if(!connected)connect()}).catch(()=>connect());
  if(tab===4||updateInProgress())readVersion();
});
document.addEventListener('keydown',e=>{
  if((e.ctrlKey||e.metaKey)&&e.key.toLowerCase()==='s'&&!e.altKey){
    e.preventDefault();
    if(config&&dirty&&!$('#confirm').open)save();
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
  if(el.dataset.tab!=null){go(+el.dataset.tab);return}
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
