"use strict";
const thresholds={
  cpu:['CPU 负载 %',85,60],cpuTemp:['CPU 封装温度 °C',82,74],workerCores:['计算负载 · 核',4,2],
  dpc:['DPC 占用 %',8,4],low:['1% Low · FPS',120,150],p50:['帧时间 P50 · ms',12,8],
  p95:['帧时间 P95 · ms',15,10],p99:['帧时间 P99 · ms',18,12],phiStutter:['卡顿程度 · 0–1',.05,.02],
  commit:['内存提交 %',90,80],pool:['非分页池 MiB',2048,1700],forecast:['至提交 95% · 秒',180,240]
};
// Use the same allow-list for matching, comparing and writing a preset.
// In particular, a legacy jobGovernor=true is never permission to bind a job.
const policyFields={
  dryRun:'执行方式',daily:'日常操作',games:'前台游戏',media:'影音与直播',thermal:'自动温控',
  learning:'本机学习',qosHealer:'修复前台优先级',antiHijack:'限制后台抢占',
  memoryShield:'缓解内存压力',gameMemory:'游戏内存优先级',spillover:'借用空闲性能核'
};
const policyDefaults={dryRun:false,games:true,media:true,daily:true,learning:true,thermal:false,
  qosHealer:true,antiHijack:true,memoryShield:true,gameMemory:true,spillover:true};
const policyPresets=[
  {id:'observe',name:'静默观察',short:'观察',desc:'只记建议，暂停调整和学习采样。',
    path:'M2 12Q12 -3 22 12Q12 27 2 12ZM15 12a3 3 0 1 1-6 0 3 3 0 1 1 6 0Z',
    cfg:{...policyDefaults,dryRun:true,gameMemory:false}},
  {id:'balanced',name:'无感日常护航',short:'日常',desc:'日常让路，后台可借用空闲性能核。',
    path:'M12 2 4 5v6q0 7 8 11 8-4 8-11V5ZM8 12l3 3 5-6',cfg:policyDefaults},
  {id:'esports',name:'游戏竞技低延迟',short:'竞技',desc:'保护游戏与影音，关闭日常让路。',
    path:'M4 8Q5 5 8 5h8q3 0 4 3l2 9q0 4-4 2l-3-3H9l-3 3q-4 2-4-2ZM6 11h4M8 9v4M15 12h.3M17 10h.3',
    cfg:{...policyDefaults,daily:false,spillover:false}},
  {id:'cool',name:'安静低温保护',short:'低温',desc:'核验封装温度后按需分档降温。',
    path:'M9 13V5a3 3 0 1 1 6 0v8a5 5 0 1 1-6 0ZM12 10v7M18 6h3M18 10h2',
    cfg:{...policyDefaults,thermal:true,spillover:false}}
];
const policyModeName=d=>d?'只记录建议':'允许调整';
const policyDiff=(a,b)=>Object.keys(policyFields).filter(k=>a[k]!==b[k]);
const policyValue=(c,k)=>k==='dryRun'?(c[k]?'只记录':'可调整'):c[k]?'开':'关';
// Entries belong to this draft. Save, discard and merge create a new object.
// A later manual edit to a switch wins over any pending preset undo.
const policyUndo=new WeakMap();
function keepPolicyEdit(k){
  const stack=policyUndo.get(config.brain);
  if(!stack)return;
  for(const entry of stack)delete entry.old[k];
  while(stack.length&&!Object.keys(stack.at(-1).old).length)stack.pop();
}
function editPreset(id){
  const c=config.brain,stack=policyUndo.get(c)||[];
  const p=policyPresets.find(p=>p.id===id);
  let message;
  if(p){
    const diff=policyDiff(c,p.cfg);
    if(!diff.length)return toast('这套预设与当前选项一致');
    stack.push({name:p.name,old:Object.fromEntries(diff.map(k=>[k,c[k]]))});
    if(stack.length>20)stack.shift();
    policyUndo.set(c,stack);
    for(const k of diff)c[k]=p.cfg[k];
    message='已将「'+p.name+'」的 '+diff.length+' 项变化写入草稿';
  }else if(id==='undo'&&stack.length){
    const entry=stack.pop();
    Object.assign(c,entry.old);
    while(stack.length&&!Object.keys(stack.at(-1).old).length)stack.pop();
    message='已撤回「'+entry.name+'」，保留其他编辑';
  }else return;
  rules();mark();toast(message);
  const target=p?'[data-policy-preset="'+p.id+'"]':stack.length?'#undoPreset':'#comparePolicy';
  $(target).focus({preventScroll:true});
}
function policyTools(){
  const expanded=$('#comparePolicy')?.getAttribute('aria-expanded')==='true';
  const picked=$('#policyTarget')?.value||'balanced';
  return '<div id="policyPresets" role="group" aria-label="一键策略预设">'+
    policyPresets.map(p=>'<button type="button" class="preset-card" data-policy-preset="'+p.id+'">'+
      '<strong><svg aria-hidden="true" viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="'+p.path+'"/></svg>'+
      esc(p.name)+'</strong><small>'+esc(p.desc)+'</small><span class="preset-fact"></span></button>').join('')+'</div>'+
    '<div class="policy-guide"><button id="comparePolicy" class="plain" aria-expanded="'+expanded+'" aria-controls="policyCompare">'+
      icon('table')+'逐项对比'+icon('down',14)+'</button><span id="presetSummary" class="small" role="status"></span>'+
      '<button type="button" id="undoPreset" class="plain" hidden>'+icon('undo',15)+'撤回预设</button></div>'+
    '<div class="panel" id="policyCompare" '+(expanded?'':'hidden')+'>'+
      '<label class="preset-target">对照预设<select id="policyTarget">'+
      options(Object.fromEntries(policyPresets.map(p=>[p.id,p.name])),picked)+'</select></label>'+
      '<table></table>'+
      '<p class="small">标记表示与编辑中的选项不同。预设保留作业组授权、自定义规则和豁免名单。勾选的功能仍受执行方式、传感器和安全条件限制。</p></div>'+
    '<p id="policyImpact" class="caution" role="status" hidden></p>';
}
function syncPolicyTools(){
  const c=config.brain,changed=policyDiff(c,saved.brain),last=policyUndo.get(c)?.at(-1);
  const match=policyPresets.find(p=>!policyDiff(c,p.cfg).length);
  for(const p of policyPresets){
    const button=$('[data-policy-preset="'+p.id+'"]'),diff=policyDiff(c,p.cfg);
    button.setAttribute('aria-pressed',String(!diff.length));
    button.title=diff.length?diff.map(k=>policyFields[k]+' '+policyValue(c,k)+' → '+policyValue(p.cfg,k)).join('\n'):'与编辑中的设置一致';
    button.querySelector('.preset-fact').textContent=policyModeName(p.cfg.dryRun)+' · '+
      (diff.length?'会改 '+diff.length+' 项':changed.length?'草稿匹配':'当前匹配');
  }
  $('#presetSummary').textContent=(changed.length?'预设项改动 '+changed.length+' 处':'当前')+' · '+
    (match?match.name:'自定义组合')+'　选择预设只改草稿';
  const undo=$('#undoPreset');
  undo.hidden=!last;
  if(last)undo.title='撤回「'+last.name+'」，保留之后手动修改的选项';
  for(const el of $$('#policy [data-path]')){
    const k=el.dataset.path.slice(6);
    el.closest('.switch')?.classList.toggle('policy-changed',changed.includes(k));
  }
  const compare=$('#policyCompare');
  if(compare.hidden)return;
  const cols=[['已应用',saved.brain],['编辑中',c],...policyPresets.map(p=>[p.short,p.cfg,p.id])];
  const col=id=>id&&id!==$('#policyTarget').value?' class="other-preset"':'';
  compare.querySelector('table').innerHTML='<caption class="sr-only">预设与编辑中选项的区别</caption><thead><tr><th scope="col">设置项</th>'+
    cols.map(([name,,id])=>'<th scope="col"'+col(id)+'>'+esc(name)+'</th>').join('')+'</tr></thead><tbody>'+
    Object.entries(policyFields).map(([k,name])=>'<tr><th scope="row">'+esc(name)+'</th>'+
      cols.map(([,source,id])=>'<td'+col(id)+'>'+(source[k]!==c[k]?'<b><span class="sr-only">不同，</span>'+policyValue(source,k)+'</b>':
        policyValue(source,k))+'</td>').join('')+'</tr>').join('')+'</tbody>';
}
function ruleStatus(r){
  const low=r.metric==='low'||r.metric==='forecast';
  if(low?r.release<=r.threshold:r.release>=r.threshold)return low?'回退阈值应更高':'回退阈值应更低';
  if(!r.enabled)return '已停用';
  if(r.dryRun||config.brain.dryRun)return '只记录建议';
  if(r.action==='cool'&&!config.brain.thermal)return '需开启自动温控';
  return r.action==='alert'?'触发后本机提醒':'通过安全检查后执行';
}
function policyImpact(temp){
  const box=$('#policyImpact'),c=config.brain,before=saved.brain;
  if(!box)return;
  const notes=[];
  if(!c.dryRun){
    const active=c.rules.filter(r=>r.enabled&&!r.dryRun).length;
    if(before.dryRun&&active)notes.push('允许调整后，'+active+' 条非模拟规则也会参与执行。');
    if(c.learning&&c.jobGovernor&&c.allowJobAssignment&&(before.dryRun||!before.learning||!before.jobGovernor||!before.allowJobAssignment))
      notes.push('已勾选作业组限速。加入作业组的进程需退出才能脱离。');
    if(c.thermal&&!temp.verified)notes.push('封装温度尚未核验，暂时不能据此启用降温。');
  }
  const text=notes.join(' ');
  if(box.textContent!==text)box.textContent=text;
  box.hidden=!text;
}
function showTemperatureSource(){
  const s=model.sample,a=aetherOf(),t=a.thermalStage;
  const original=policyModeName(saved.brain.dryRun),draft=policyModeName(config.brain.dryRun);
  const exception=!connected?'连接中断':a.authority==='Blocked'?'当前只读保护':a.pendingCount||a.authority==='Recovering'?'正在恢复':
    a.paused?'让路已暂停':a.authority==='Releasing'?'正在撤回':'';
  const badge=original!==draft?original+' → '+draft+'（草稿）':(exception?'设置 · ':'已应用 · ')+original;
  const mode=(exception?exception+'　':'')+badge;
  if($('#policyMode').textContent!==mode)$('#policyMode').textContent=mode;
  const temp=packageReading(s,t);
  policyImpact(temp);
  $('#tempSource').textContent='CPU 封装温度 '+temp.value+'　'+temp.source+'　'+temp.status+(saved.brain.dryRun?' · 只记录建议':'');
  $$('#stages .stage').forEach((e,i)=>e.classList.toggle('current',temp.verified&&saved.brain.thermal&&t===i));
  const status=$('#guardMode');
  if(status)status.textContent=saved.brain.dryRun?'只记录建议':authorityNames[aetherOf().authority]||'等待核验';
}
function rules(){
  const focus=document.activeElement?.dataset.path;
  const c=config.brain;
  const memoryNeeds=[c.dryRun&&'允许调整',!c.games&&'前台游戏',!c.memoryShield&&'缓解物理内存压力'].filter(Boolean);
  const mode=policyModeName;
  $('#policy').innerHTML=policyTools()+
    '<div class="panel mode"><div class="scope-mode"><div class="row"><b>执行方式</b>'+
      '<div class="policy-choice" role="group" aria-label="执行方式">'+
      [true,false].map(d=>'<button data-dry="'+d+'" aria-pressed="'+(d===c.dryRun)+'">'+mode(d)+'</button>').join('')+'</div></div>'+
      '<p class="small">'+(c.dryRun?'记录会触发的动作，不发起新的进程或电源调整。':'按下方勾选的范围调整。设为模拟的单条规则仍然只记日志。')+'</p></div>'+
      check('brain.learning','本机学习',c.learning,
      !c.learning?'保留旧样本，停止增加样本与升级干预。':c.dryRun?'偏好已开启。只记录建议时不累积行为样本。':'按相似负载分组，分别记录正常运行和让路时的表现。')+'</div>'+
    '<div class="columns policy-columns"><div class="panel"><h2>何时介入</h2>'+
      check('brain.games','前台游戏',c.games,'遇到慢帧或性能核持续繁忙时，检查哪些后台任务在争用 CPU。')+
      check('brain.media','影音与直播',c.media,'保护播放、录制和音频进程，分别判断前台与播放帧。')+
      check('brain.daily','日常操作',c.daily,'前台卡顿和 CPU 竞争同时出现，只尝试轻度让路。')+
      check('brain.thermal','自动温控',c.thermal,'核实 CPU 封装温度和硬件过热状态后，按下方五档判断。关闭后仍显示温度和预警。')+
      '<h3>始终豁免</h3><label class="wide"><span>程序文件名，多个名称用逗号隔开</span>'+
      '<input aria-label="豁免程序" id="whitelist" value="'+esc(c.whitelist.join(', '))+'" placeholder="editor.exe, render worker.exe"></label>'+
      '<p class="text">这里保护所有同名程序。监看页的 30 天豁免只匹配当时的程序路径。</p></div>'+
    '<div class="panel"><h2>可以做什么</h2>'+
      check('brain.qosHealer','修复前台优先级',c.qosHealer,'检查前台程序是否意外进入节能模式或被降级。')+
      check('brain.antiHijack','限制后台抢占',c.antiHijack,'核实身份和资源占用后，调低异常偏高的进程优先级。')+
      check('brain.memoryShield','缓解物理内存压力',c.memoryShield,'可用内存持续偏低、磁盘空闲时，一次只调低一个闲置进程的新页面优先级。已有页面由 Windows 按需回收。')+
      check('brain.gameMemory','游戏中调整内存优先级',c.gameMemory,
        '保护游戏、语音和浏览器。等画面稳定，只考虑长期闲置且仍在新增页面的后台进程。'+
        (memoryNeeds.length?'需先启用「'+memoryNeeds.join('」、「')+'」。':'这项调整不能直接减少内存提交量。'),!!memoryNeeds.length)+
      check('brain.spillover','借用空闲性能核',c.spillover,'前台有余量时，允许后台计算用一部分性能核。')+
      check('brain.jobGovernor','作业组限速',c.jobGovernor&&c.allowJobAssignment,
         '仅在有学习依据且竞争持续时启用。保留至少 35% 的 CPU 配额。'+(!c.learning?'需先开启本机学习。':''),!c.learning)+
      '<p class="caution">'+icon('warning')+'解除限速后，进程仍在作业组中，直到它自行退出。</p></div></div>';
  const metrics=Object.fromEntries(Object.entries(thresholds).map(([id,row])=>[id,row[0]]));
  const applicable={Any:'任意活动场景',...Object.fromEntries(Object.entries(scenes).filter(([k])=>k!=='Idle'))};
  $('#flows').innerHTML=c.rules.map((r,i)=>{
    const base='brain.rules.'+i+'.',low=['low','forecast'].includes(r.metric);
    const number=(path,val,extra)=>input(base+path,val,'number',extra+' required');
    return '<div class="panel flow"><div class="row">'+field('规则名称',input(base+'id',r.id,'text','maxlength="32" required'))+
      '<div class="actions">'+check(base+'enabled','启用',r.enabled)+check(base+'dryRun','仅模拟',r.dryRun)+
      '<button data-trial="'+i+'" aria-haspopup="dialog">试算</button><button data-delete="'+i+'">移除</button></div></div>'+
      '<div class="rule-grid">'+field('生效场景',select(base+'scene',applicable,r.scene))+
        field('指标',select(base+'metric',metrics,r.metric))+
        field(low?'低至':'达到',number('threshold',r.threshold,'step="any" min="0"'))+
        field('持续时间 · 秒',number('seconds',r.seconds,'min="1" max="300"'))+
        field('执行动作',select(base+'action',{alert:'本地提醒',yield:'请求后台让路',cool:'请求降温（需 ≥82°C）'},r.action))+
        '<div class="rule-note" role="status">'+ruleStatus(r)+'</div>'+
        field(low?'回升至':'回落至',number('release',r.release,'step="any" min="0"'))+
        field('恢复等待 · 秒',number('releaseSeconds',r.releaseSeconds,'min="5" max="900"'))+'</div></div>';
  }).join('')||'<div class="panel empty"><p>还没有自定义规则。可先用本机刚才的读数试算。</p><button class="plain" id="emptyTrial">选择指标试算'+icon('arrow')+'</button></div>';
  $('#newRule').disabled=$('#tryRules').disabled=c.rules.length>=12;
  $('#stages').innerHTML=[
    ['不限制','不额外限频。传感器失联时不因缺测升级，已生效的高温保护会等可信读数恢复。'],
    ['轻度降温','封装达到 80 °C。后台繁忙、封装已达 75 °C 且预计升至 82 °C 时也会触发。','≤ 74 °C 连续 30 秒'],
    ['中度降温','85 °C 持续 4 秒。后台繁忙、已达 75 °C 且预计升至 88 °C，或降温规则命中且已达 82 °C 时也会触发。','≤ 74 °C 连续 60 秒'],
    ['强力降温','88 °C 持续 4 秒，或单次达到 91 °C。','≤ 73 °C 连续 2 分钟'],
    ['应急保护','单次达到 94 °C、两次独立读数达到 90 °C，或检测到热降频，可请求暂停睿频。','至少保护 3 分钟，≤ 72 °C 连续 2 分钟。延长保护时条件更严。']
  ].map(([name,text,release],i)=>'<div class="stage"><strong>G'+i+'</strong><b>'+name+'</b><p>'+text+'</p>'+
    (release?'<small><span>解除</span>'+release+'</small>':'<small>仅显示温控判断，实际频限见监看页。</small>')+'</div>').join('');
  syncPolicyTools();
  showTemperatureSource();
  if(focus)$('#rules [data-path="'+CSS.escape(focus)+'"]')?.focus({preventScroll:true});
}
function setFeedback(){
  const ready=model.tick>0;
  const note=ready?'记录前 15 秒的可用采样，撤回让路并暂停 30 分钟。':'尚无采样，仍可撤回让路并暂停 30 分钟。';
  for(const button of $$('[data-report]'))if(button.title!==note)button.title=note;
  for(const [el,msg] of [[$('#reportHint'),note],[$('#auditReportHint'),'点「刚才卡了」'+note]]){
    if(el.textContent!==msg)el.textContent=msg;
  }
  const s=model.sample,id=s.learningTargetId||'',t=/^[a-f\d]{32}$/i.test(id)?s.learningTarget||'':'';
  $('#target').textContent=t?'最近调整　'+t:'近期没有可豁免的程序';
  $('.protect-line').hidden=!t;
  $$('[data-protect]').forEach(el=>{
    el.disabled=!t||el.dataset.busy==='1';
    el.title=t?'豁免 '+t+' 的当前路径 30 天':'当前没有可豁免的调度对象';
    el.setAttribute('aria-label',el.title);
    el.dataset.target=t;el.dataset.targetId=id;
  });
}
const ruleGroup=code=>{
  for(const [prefix,label] of [['USER_CONTEXT','反馈回看'],['USER_','用户操作'],['MEM','内存保护'],
    ['POWER','电源控制'],['THERMAL','温控'],['GUARD','保护条件'],['JOB','作业组限速'],['GOV','限速检查'],
    ['LEASE','调整恢复'],['WAL','恢复记录'],['SCENE','场景识别'],['LEARN','本机学习'],['VERIFY','效果复核'],
    ['SPRT','效果复核'],['QOS','前台优先级'],['SPILLOVER','临时调整'],['YIELD','计算让路'],['ANTI_HIJACK','抢占保护']]){
    if(typeof code==='string'&&code.startsWith(prefix))return label;
  }
  return '调度记录';
};
// Query, period and scene constrain the same history. Keep entries in their
// original order so actions always refer to the item the user inspected.
const logTypes=[
  ['all','全部',()=>true],['focus','排除场景切换',e=>e.rule!=='SCENE'],
  ['targets','目标程序',e=>!!e.target],['mem','内存',e=>e.rule?.startsWith('MEM')],
  ['manual','手动与反馈',e=>e.rule?.startsWith('USER_')],['dry','模拟',e=>e.dryRun],
  ['review','卡顿回看',e=>feedbackReview.valid(e)],['thermal','温控',e=>e.rule?.startsWith('THERMAL')],
  ['recover','恢复',e=>/^(LEASE|WAL)/.test(e.rule)],
  ['check','学习与复核',e=>/^(LEARN|VERIFY|SPRT)/.test(e.rule)]
];
const logTypeMap=Object.fromEntries(logTypes.map(([k,,f])=>[k,f]));
const logPills=$('#auditPills');
for(const [k,label] of logTypes){
  if(!$('#filter option[value="'+k+'"]'))$('#filter').add(new Option(label,k));
  if(k==='focus')continue;
  const b=document.createElement('button');
  b.type='button';b.dataset.auditPill=k;b.append(label,document.createElement('b'));
  logPills.append(b);
}
for(const [key,title] of Object.entries(scenes))$('#auditScene').add(new Option(title,key));
function filterAudit(){
  const words=$('#search').value.trim().toLocaleLowerCase().split(/\s+/).filter(Boolean);
  const mode=$('#filter').value,scene=$('#auditScene').value,minutes=Number($('#auditPeriod').value);
  const ref=model?.sample?.time||Date.now();
  const counts=Object.fromEntries(logTypes.map(([k])=>[k,0]));
  const rows=$$('#log details');
  for(let i=0;i<rows.length;i++){
    const row=rows[i],entry=history[i],time=Date.parse(entry.time);
    const applicable=(!scene||scene===entry.scene)&&(!minutes||finite(time)&&time>=ref-minutes*60000&&time<=ref+3000)&&
      words.every(word=>row.searchText.includes(word));
    if(applicable)for(const [k,,test] of logTypes)if(test(entry))counts[k]++;
    row.hidden=!applicable||!logTypeMap[mode](entry);
  }
  const total=counts[mode];
  $('#clearFilter').hidden=!words.length&&mode==='all'&&!scene&&!minutes;
  $('#noMatch').hidden=total>0||!history.length;
  const text=total+' / '+history.length;
  if($('#matchCount').textContent!==text)$('#matchCount').textContent=text;
  for(const b of logPills.children){
    const k=b.dataset.auditPill,active=mode===k;
    b.hidden=k!=='all'&&!active&&!counts[k];
    b.setAttribute('aria-pressed',String(active));
    b.lastElementChild.textContent=counts[k];
  }
  logPills.hidden=!history.length;
}
logPills.addEventListener('click',e=>{
  const b=e.target.closest('[data-audit-pill]');
  if(!b)return;
  $('#filter').value=b.dataset.auditPill;filterAudit();
});
let revealLog=null;
function findRecords(){
  if(tab!==3)go(3);
  $('.log-tools').scrollIntoView({block:'start'});
  const search=$('#search');
  search.focus({preventScroll:true});
  revealLog?.abort();
  if(!auditPending)return;
  const job=revealLog=new AbortController();
  // The asynchronous feedback panel may appear above the search. Honour a
  // subsequent pointer/scroll instead of pulling the reader back to the box.
  for(const type of ['pointerdown','wheel','touchstart'])
    window.addEventListener(type,()=>job.abort(),{signal:job.signal,passive:true});

}
$('#jumpLog').onclick=findRecords;
$('#search').addEventListener('input',filterAudit);
for(const id of ['#filter','#auditPeriod','#auditScene'])$(id).addEventListener('change',filterAudit);
$('#clearFilter').addEventListener('click',()=>{
  $('#search').value='';$('#filter').value='all';$('#auditPeriod').value='0';$('#auditScene').value='';
  filterAudit();$('#search').focus();
});

// Link only to an actual nearby observation in the live ring. When a
// recording expires between rendering and pressing the button, leave the
// user's existing selection in place.
function nearLog(timestamp){
  const ms=Date.parse(timestamp),t=model.series.time;
  if(!finite(ms)||!t.length)return -1;
  if(range==='slow'){
    // Timestamped at the start, each completed bucket is [start,start+5 s).
    for(let i=t.length-1;i>=0;i--)if(ms>=t[i]&&ms<t[i]+5000)return i;
    return -1;
  }
  if(ms<t[0]-500||ms>t.at(-1)+1000)return -1;
  let best=0;
  const distance=i=>Math.abs(t[i]-ms);
  for(let i=1;i<t.length;i++)if(distance(i)<distance(best))best=i;
  if(distance(best)>1250)return -1;
  return best;
}
function showRecord(entry){
  if(!entry||switching)return;
  const pos=nearLog(entry.time);
  if(pos<0)return toast('这一刻的读数已不在当前曲线范围内。');
  const id=entry.rule||'';
  const index=id.startsWith('MEM')?7:id.startsWith('THERMAL')?1:entry.scene==='Media'?6:
    ['Competitive','HeavyGame'].includes(entry.scene)?2:id.startsWith('SCENE')?0:5;
  clearMeasure();anchor=null;archive=null;paused=false;pin=null;series=model.series;
  go(0);changeGroup(index);selectPoint(pos);
  focusChart();
  toast('已定位到 '+clock(series.time[pos])+(range==='slow'?' 开始的 5 秒区间。':' 附近的采样。'));
}
function recordPoint(point){
  return ['low','p99','cpuTemp','dpc'].map((k,i)=>['1% Low ','P99 ','CPU ','DPC '][i]+format(k,point?.[k])).join(' · ');
}
function makeLogItem(entry){
  const row=document.createElement('details'),name=entry.target||'';
  row.dataset.time=entry.time;
  row.searchText=[entry.rule,entry.action,entry.result,name,scenes[entry.scene],entry.scene,
    clock(entry.time,true),ruleGroup(entry.rule),...(entry.evidence||[])].join(' ').toLocaleLowerCase();
  row.innerHTML='<summary><time>'+clock(entry.time,true)+
    '</time><span class="badge '+(entry.dryRun?'dry':'')+'">'+(entry.dryRun?'模拟':'记录')+'</span><b>'+esc(entry.action)+'</b>'+
    '<span>'+esc(entry.result)+'</span>'+icon('down')+'</summary><div class="evidence">'+
    '<p>'+esc(scenes[entry.scene]||entry.scene)+' · <span title="'+esc(entry.rule)+'">'+ruleGroup(entry.rule)+'</span>'+(name?' · '+esc(name):'')+'</p>'+
    (entry.evidence||[]).map(note=>'<p>'+esc(note)+'</p>').join('')+
    (entry.before?'<p>调整前　'+esc(recordPoint(entry.before))+'</p>':'')+(entry.after?'<p>复核时　'+esc(recordPoint(entry.after))+'</p>':'')+
    (feedbackReview.valid(entry)?'<button type="button" data-review-log>'+icon('history',14)+'回看反馈前 15 秒</button>':'')+
    '<button type="button" class="log-locate" title="回到监看，替换当前定格" hidden>'+icon('inspect')+'<span></span></button>'+
    (/^[^\\/:*?"<>|]+\.exe$/i.test(name)?'<button type="button" data-exempt>始终豁免 '+esc(name)+'</button>':'')+
    '<button type="button" data-copy-audit>'+icon('copy',14)+'复制摘要</button></div>';
  return row;
}
function locateButton(row,i){
  const button=row.querySelector('.log-locate'),pointId=nearLog(history[i].time);
  button.hidden=pointId<0;
  if(pointId<0){button.removeAttribute('data-locate');return}
  button.dataset.locate=i;
  button.querySelector('span').textContent='看 '+clock(model.series.time[pointId])+' 附近的曲线';
}
function updateLog(items,force){
  // Reuse the original nodes even when a new trace arrives. Rebuilding an
  // open disclosure can move focus while a user is copying or exempting.
  const log=$('#log'),old=new Map();
  for(const row of log.querySelectorAll('details')){
    if(!old.has(row.traceKey))old.set(row.traceKey,[]);
    old.get(row.traceKey).push(row);
  }
  const first=!history.length;
  history=items;cause();feedbackReview.update(items);
  if(!items.length){
    log.innerHTML='<div class="empty">'+icon('history',26)+'<p>暂无决策记录。等待场景变化后再查看。</p></div>';
    filterAudit();return;
  }
  log.querySelector('.empty')?.remove();
  for(let i=0;i<items.length;i++){
    const entry=items[i],key=JSON.stringify(entry);
    const row=old.get(key)?.shift()||makeLogItem(entry);
    row.traceKey=key;
    if(!i&&first&&force)row.open=true;
    for(const name of ['copyAudit','exempt','reviewLog']){
      const el=row.querySelector('[data-'+name.replace(/[A-Z]/g,x=>'-'+x.toLowerCase())+']');
      if(el)el.dataset[name]=i;
    }
    locateButton(row,i);
    const before=log.children[i];
    if(before!==row){
      if(row.parentNode===log&&log.moveBefore)log.moveBefore(row,before||null);
      else log.insertBefore(row,before||null);
    }
  }
  for(const rows of old.values())for(const row of rows)row.remove();
  evidenceChoice($('#includeEvidence').checked);
  filterAudit();
}
function evidenceChoice(enabled){
  $('#includeEvidence').checked=enabled;
  for(const button of $$('#log [data-copy-audit]')){
    button.lastChild.textContent=enabled?'复制含原文摘要':'复制摘要';
  }
}
$('#includeEvidence').onchange=e=>evidenceChoice(e.currentTarget.checked);
function recordSummary(entry,full){
  // The default deliberately includes only fixed labels and numeric values.
  // Process names may also occur in free-form evidence and result strings.
  const lines=[clock(entry.time,true)+' · '+(entry.dryRun?'模拟':'记录')+' · '+
    (hasOwn(scenes,entry.scene)?scenes[entry.scene]:'未知场景')+' · '+ruleGroup(entry.rule)];
  if(entry.before)lines.push('调整前　'+recordPoint(entry.before));
  if(entry.after)lines.push('复核时　'+recordPoint(entry.after));
  if(feedbackReview.valid(entry))lines.push(...feedbackReview.summary(entry));
  if(full)lines.push('动作　'+entry.action,...(entry.target?['目标　'+entry.target]:[]),
    '结果　'+entry.result,...(entry.evidence||[]).map(x=>'依据　'+x));
  return lines.join('\n');
}
async function copyRecord(entry){
  if(!entry)return;
  const full=$('#includeEvidence').checked,summary=recordSummary(entry,full);
  try{
    await navigator.clipboard.writeText(summary);
    toast(full?'已复制摘要，含记录原文':'已复制摘要，已略去程序名和原文');
  }catch{
    const dialog=$('#copyFallback');
    $('#copyText').value=summary;
    if(!$('dialog[open]')){dialog.showModal();$('#copyText').select()}
    else toast('暂时无法写入剪贴板');
  }
}
let auditPending=false;
async function refreshAudit(force){
  if(auditPending)return;
  auditPending=true;logAt=Date.now();
  try{
    const stamp=history.length?new Date(history[0].time).getTime():0;
    const items=await api(force?'audit':'audit '+stamp);
    if(items.unchanged){
      $$('#log details').forEach(locateButton);
      if($('#auditPeriod').value!=='0')filterAudit();
      return;
    }
    updateLog(items,force);
  }catch(e){toast(e.message)}
  finally{
    auditPending=false;
    if(revealLog){
      if(!revealLog.signal.aborted&&tab===3&&document.activeElement===$('#search'))
        $('.log-tools').scrollIntoView({block:'start'});
      revealLog.abort();revealLog=null;
    }
  }
}

async function resetLearning(button){
  if(saving||dirty)return toast('请先应用或撤销草稿，再重置学习记录。');
  if(!await ask('将清除性能基线、调度效果、学习窗口计数和进程升级依据，并结束正在复核的后台让路。\n\n保留你的设置、豁免、负反馈、暂停状态、冷却限制、风险记录、审计历史及温控保护。','重置学习记录','继续核对'))return;
  if(!await ask('此操作无法撤销。确认后，Pulse 将丢弃已学到的性能数据。如果本机学习仍然开启，后续将从头积累。','确认永久清除学习数据','确认重置'))return;
  button.disabled=true;
  try{await api('resetlearn');toast('已提交重置请求')}
  catch(e){toast(e.message)}
  finally{setTimeout(()=>button.disabled=false,1500)}
}
async function feedback(button){
  const report=hasOwn(button.dataset,'report'),target=button.dataset.target,id=button.dataset.targetId;
  if(!report&&(!target||!await ask('未来 30 天，Pulse 会跳过同一路径下的 '+target+'。','豁免近期调度对象','豁免 30 天')))return;
  if(!report&&id!==model.sample.learningTargetId)return toast('调度对象已变化，请核对后重新操作。');
  const selector=report?'[data-report]':'[data-protect]',hadSamples=model.tick>0;
  const controls=$$(selector);
  controls.forEach(el=>{el.disabled=true;el.dataset.busy='1'});
  try{
    await api(report?'stutter':'protect '+id);
    if(report&&hadSamples){feedbackReview.expectNew();$('#seeFeedback').hidden=false;}
    const note=hadSamples?'可到「记录」查看可用采样。':'报告时尚无可回看采样。';
    toast(report?'已请求撤回让路并暂停 30 分钟。'+note:'已提交 '+target+' 的豁免请求。');
    if(tab===3)setTimeout(()=>refreshAudit(true),900);
  }catch(e){toast(e.message)}
  finally{setTimeout(()=>{
    controls.forEach(el=>{el.disabled=false;el.dataset.busy='0'});
    setFeedback();
  },1500)}
}
document.addEventListener('input',e=>{
  if(!config||saving)return;
  const el=e.target;
  if(el.id==='whitelist'){
    config.brain.whitelist=el.value.split(/[,，;；\n]+/).map(v=>v.trim()).filter(Boolean);mark();return;
  }
  if(!el.dataset.path)return;
  const parts=el.dataset.path.split('.'),last=parts.pop();
  const obj=parts.reduce((v,k)=>v[k],config);
  const v=el.type==='checkbox'?el.checked:typeof obj[last]==='number'?Number(el.value):el.value;
  const prior=obj[last];
  if(obj===config.brain&&prior!==v&&hasOwn(policyFields,last))keepPolicyEdit(last);
  obj[last]=v;
  if(el.type==='range')el.nextElementSibling.value=formatMaterial(last,v);
  if(last==='peekKey')config.horizon.singleKeyPeek=v!=='None';
  if(last==='page')config.auto=false;
  if(tab===1&&last==='name'){
    // A change on blur can run between mouse-down and mouse-up. Replacing
    // the profile buttons there loses the very click that ended the edit.
    $('#profiles [data-profile="'+page+'"]').textContent=v;
    $('[data-path="page"]').options[page].text=v;
    sceneSummary();
  }
  if(last==='jobGovernor')config.brain.allowJobAssignment=v;
  if(last==='metric'&&thresholds[v]){
    [,obj.threshold,obj.release]=thresholds[v];
    const base=ruleNames[prior];
    if(base&&obj.id.startsWith(base)&&/^\d+$/.test(obj.id.slice(base.length))&&
       !saved.brain.rules.some(r=>r.id===obj.id))obj.id=freshRule(v).id;
  }
  mark();
  if(tab===1){
    if(el.closest('#slots,#probes'))syncSlotTools();
    else if(el.closest('#materials'))updateLayoutCompare();
    preview();
  }
  if(tab===2&&el.closest('.flow')){
    el.closest('.flow').querySelector('.rule-note').textContent=ruleStatus(obj);
    if(last==='enabled')policyImpact(packageReading(model.sample,aetherOf().thermalStage));
  }
});
document.addEventListener('change',e=>{
  if(!config||saving)return;
  const el=e.target;
  if(el.id==='policyTarget'){syncPolicyTools();return}
  if(el.dataset.scene){
    config.profiles.forEach((p,i)=>{
      p.scenes=p.scenes.filter(s=>s!==el.dataset.scene);
      if(i===page&&el.checked)p.scenes.push(el.dataset.scene);
      // Scene membership is a set. Toggling a scene off and back should
      // not leave a phantom reorder in the draft or trigger a conflict.
      const original=saved.profiles[i].scenes;
      if(p.scenes.length===original.length&&original.every(s=>p.scenes.includes(s)))p.scenes=[...original];
    });
    sceneSummary();mark();return;
  }
  if(!el.dataset.path)return;
  const name=el.dataset.path.split('.').at(-1);
  if(tab===2&&['dryRun','metric','learning','games','memoryShield','thermal'].includes(name))rules();
  else if(tab===2&&el.closest('#policy')){syncPolicyTools();policyImpact(packageReading(model.sample,aetherOf().thermalStage))}
  if(tab===1&&['page','dock','monitor'].includes(name))workshop();
});
// Pause/resume share a live button. Bind the requested action at press time:
// a tray command arriving before keyup/pointerup must not reverse the intent.
const undoAction=$('#undo');
let pressIntent=null;
function recordIntent(){pressIntent=aetherOf().paused?'resume':'undo'}
undoAction.addEventListener('pointerdown',e=>{if(e.isPrimary&&e.button===0)recordIntent()});
undoAction.addEventListener('pointercancel',()=>pressIntent=null);
undoAction.addEventListener('blur',()=>pressIntent=null);
undoAction.addEventListener('keydown',e=>{
  if(e.key!==' '&&e.key!=='Enter')return;
  if(e.repeat){e.preventDefault();return}
  recordIntent();
});
document.addEventListener('click',async e=>{
  const el=e.target.closest('button');
  if(!el||!model||el.disabled)return;
  const d=el.dataset;
  if(hasOwn(d,'report')||hasOwn(d,'protect')){await feedback(el);return}
  if((d.policyPreset||el.id==='undoPreset')&&!saving){editPreset(d.policyPreset||'undo');return}
  if(el.id==='comparePolicy'){
    const cmp=$('#policyCompare');
    cmp.hidden=!cmp.hidden;
    el.setAttribute('aria-expanded',String(!cmp.hidden));
    syncPolicyTools();
    return;
  }
  if(d.copyAudit!=null){await copyRecord(history[+d.copyAudit]);return}
  if(d.reviewLog!=null){feedbackReview.show(history[+d.reviewLog]);return}
  if(d.dry!=null&&!saving){
    if(config.brain.dryRun!==(d.dry==='true'))keepPolicyEdit('dryRun');
    config.brain.dryRun=d.dry==='true';rules();mark();
    $('#rules [data-dry][aria-pressed=true]').focus({preventScroll:true});return;
  }
  if(d.trial!=null){openTrial(+d.trial);return}
  if(el.id==='tryRules'||el.id==='emptyTrial'){openTrial(-1);return}
  if(d.delete!=null){config.brain.rules.splice(+d.delete,1);rules();mark();return}
  if(d.locate!=null){showRecord(history[+d.locate]);return}
  if(d.exempt!=null){
    if(updateInProgress())return toast('更新中。请等安装完成或取消下载后再修改豁免名单。');
    if(dirty)return toast('请先处理未应用的修改，再添加豁免');
    const exe=history[+d.exempt]?.target;
    if(!exe)return;
    if(config.brain.whitelist.some(v=>v.toLowerCase()===exe.toLowerCase()))return toast('此程序已在豁免名单内');
    if(!await ask('所有名为 '+exe+' 的程序都会持续豁免，直到你手动移除。','加入常驻豁免名单','加入名单'))return;
    config.brain.whitelist.push(exe);mark();await save();return;
  }
  switch(el.id){
    case 'newRule':{
      const haveTemp=packageReading(model.sample,aetherOf().thermalStage).verified;
      const metric=haveTemp?'cpuTemp':'commit';
      config.brain.rules.push(freshRule(metric));
      rules();mark();$$('.flow').at(-1).scrollIntoView({block:'nearest'});break;
    }
    case 'tourTrial':go(2);if(tab===2)openTrial(-1);break;
    case 'refresh':await audit();break;
    case 'undo':{
      const intended=pressIntent,command=aetherOf().paused?'resume':'undo';
      pressIntent=null;
      if(intended&&intended!==command){
        toast('暂停状态已变化，请核对当前操作后再点一次');
        break;
      }
      el.disabled=true;
      try{
        await api(command);
        toast('已提交，请查看调度状态');
        await new Promise(ok=>setTimeout(ok,800));await audit();
      }catch(error){toast(error.message)}
      finally{el.disabled=false}
      break;
    }
    case 'resetLearning':await resetLearning(el);break;
    case 'refreshVersion':await readVersion();break;
    case 'checkUpdate':await readVersion('checkupdate');break;
    case 'installUpdate':await installUpdate();break;
    case 'cancelUpdate':await readVersion('cancelupdate');break;
  }
});

let versionInfo=null,versionTimer=0,versionPending='',versionSequence=0,versionFailures=0,awaitingUpgrade=false;
function updateInProgress(){
  return awaitingUpgrade||['downloading','installing'].includes(versionInfo?.state);
}
function installAllowed(info){
  return !!(info?.enabled&&(info.canInstall??info.enabled)&&info.state==='available'&&info.latest);
}
function showVersion(info){
  const leftInstaller=versionInfo?.state==='installing'&&info.state!=='installing';
  versionInfo=info;
  if(leftInstaller&&!connected&&!document.hidden)connect();
  versionFailures=0;awaitingUpgrade=false;
  $('#refreshVersion').hidden=true;
  const busy=['checking','downloading','installing'].includes(info.state);
  const available=info.state==='available'&&!!info.latest;
  const canInstall=installAllowed(info);
  $('#currentVersion').textContent='当前 v'+String(info.current||'—').replace(/^v/,'');
  $('#newVersion').hidden=!available;
  $('#newVersion').textContent=available?'→　v'+String(info.latest).replace(/^v/,''):'';
  $('#tourTrial').disabled=updateInProgress();
  $('#releaseSheet').hidden=!(info.notes||info.url||available);
  const hint=available&&!canInstall?(!model.tick?'等待监控就绪后即可安装。':'当前会话无法安装更新。'):'';
  $('#updateMessage').textContent=[info.message||'点击“检查更新”获取版本信息。',hint].filter(Boolean).join('　');
  $('#updateMessage').classList.toggle('warn',info.state==='error');
  $('#checkUpdate').disabled=!info.enabled||busy;
  $('#installUpdate').hidden=!available;
  $('#cancelUpdate').hidden=info.state!=='downloading';
  $('#installUpdate').disabled=!canInstall;
  $('#releaseTitle').textContent='版本说明'+(info.latest&&info.state!=='idle'?' · v'+String(info.latest).replace(/^v/,''):'');
  const notes=info.notes||(available?'此版本没有附上说明。':'');
  if($('#releaseNotes').textContent!==notes)$('#releaseNotes').textContent=notes;
  try{
    const url=new URL(info.url);
    if(url.protocol!=='https:'||url.host!=='github.com'||url.username||url.password||
      !/^\/Wanchenrui\/Pulse\/releases(?:\/tag\/[\w.-]+)?\/?$/i.test(url.pathname))throw Error();
    $('#releaseLink').href=url.href;$('#releaseLink').hidden=false;
  }catch{$('#releaseLink').hidden=true;$('#releaseLink').removeAttribute('href')}
  $('#downloadStatus').hidden=!busy;
  const progress=$('#progress'),amount=Math.max(0,Math.min(100,info.progress||0));
  if(info.state==='checking'||amount<=0)progress.removeAttribute('value');
  else progress.value=amount;
  $('#downloadStatus span').textContent=info.state==='checking'?'检查中':amount>0?amount+'%':'准备中';
  clearTimeout(versionTimer);
  if(busy&&!document.hidden&&(tab===4||updateInProgress()))versionTimer=setTimeout(()=>readVersion(),750);
}
async function readVersion(cmd='version'){
  const cancel=cmd==='cancelupdate',upgrade=cmd.startsWith('upgrade ');
  // A confirmed action can overtake a slow, read-only status request. Never
  // replay a command, and never let a late status overwrite the newer reply.
  if(stopped||versionPending&&!((cancel||upgrade)&&versionPending==='version'))return;
  if(cancel&&versionInfo?.state!=='downloading')return;
  const waitingForFirstSample=!model.tick,request=++versionSequence;
  clearTimeout(versionTimer);versionPending=cmd;
  if(upgrade)awaitingUpgrade=true;
  $('#cancelUpdate').disabled=cancel;
  $('#refreshVersion').disabled=$('#checkUpdate').disabled=$('#installUpdate').disabled=true;
  try{
    const info=await api(cmd);
    if(request===versionSequence)showVersion(info);
  }catch(e){
    if(request!==versionSequence)return;
    const retry=++versionFailures<=4&&!document.hidden&&(tab===4||updateInProgress());
    const reason=cancel?'暂未确认取消，请核对下载进度。':
      versionInfo?.state==='installing'?'安装期间连接中断。重启后请从托盘重新打开控制台。':
      updateInProgress()?'暂时无法读取下载状态。':e.message;
    $('#updateMessage').textContent=reason+(retry?' 正在尝试恢复…':'');
    $('#updateMessage').classList.add('warn');
    $('#refreshVersion').hidden=retry;
    $('#checkUpdate').disabled=true;
    $('#installUpdate').hidden=true;
    if(retry)versionTimer=setTimeout(()=>readVersion(),750*2**(versionFailures-1));
  }finally{
    if(request===versionSequence){
      versionPending='';
      $('#cancelUpdate').disabled=$('#refreshVersion').disabled=false;
      // A first sample may arrive while a pre-start response is in flight.
      if(waitingForFirstSample&&model.tick>0&&tab===4&&!document.hidden&&!updateInProgress()&&!versionFailures)readVersion();
    }
  }
}
async function installUpdate(){
  if(!installAllowed(versionInfo)||versionPending||versionFailures||updateInProgress())return;
  if(dirty||saving)return toast('请先应用或撤销草稿，再更新。');
  const target=versionInfo.latest;
  const ok=await ask('确认从 GitHub 下载并安装 '+target+'？\n\nPulse 会短暂退出并重启，当前控制台连接可能中断。请避开游戏或直播的关键时段。',
    '更新 Pulse','下载并重启');
  if(ok&&installAllowed(versionInfo)&&versionInfo.latest===target&&!dirty)await readVersion('upgrade '+target);
}
