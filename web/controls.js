"use strict";
const thresholds={
  cpu:['CPU 负载 %',85,60],cpuTemp:['CPU 温度 °C',82,74],workerCores:['计算负载 · 核',4,2],
  dpc:['DPC 占用 %',8,4],low:['1% Low · FPS',120,150],p50:['帧时间 P50 · ms',12,8],
  p95:['帧时间 P95 · ms',15,10],p99:['帧时间 P99 · ms',18,12],phiStutter:['卡顿程度 · 0–1',.05,.02],
  commit:['内存提交 %',90,80],pool:['非分页池 MiB',2048,1700],forecast:['至提交 95% · 秒',180,240]
};
function rules(){
  const c=config.brain;
  $('#policyMode').textContent=c.dryRun?'模拟模式':'允许自动执行';
  $('#policy').innerHTML=
    '<div class="panel mode">'+check('brain.dryRun','全局模拟',c.dryRun,
      c.dryRun?'仅记录建议，不执行新的进程或电源调整。':'符合条件时允许执行。单独设为「仅模拟」的规则仍只记录建议。')+
      check('brain.learning','本机学习',c.learning,
      c.learning?'只采纳可比较的观察窗口，用于调整后续介入强度。':'不再积累行为样本，也不会升级为强干预。')+'</div>'+
    '<div class="columns policy-columns"><div class="panel"><h2>保护场景</h2>'+
      check('brain.games','游戏',c.games,'识别前台游戏，只有出现竞争时才考虑让路。')+
      check('brain.media','影音与直播',c.media,'保护播放进程，结合解码和音频活动判断竞争。')+
      check('brain.daily','日常操作',c.daily,'同时确认前台卡顿与 CPU 竞争时，才尝试轻度让路。')+
      check('brain.thermal','分级控温',c.thermal,'只使用可信封装温度和热降频信号。')+
      '<h3>始终豁免</h3><label class="wide"><span>按程序文件名匹配，用逗号分隔</span>'+
      '<input aria-label="豁免程序" id="whitelist" value="'+esc(c.whitelist.join(', '))+'" placeholder="示例：editor.exe, render worker.exe"></label>'+
      '<p class="text">不填写路径。这里的豁免持续生效，直到你移除程序名。实时诊断中的「豁免目标」只保护同一路径的程序 30 天。</p></div>'+
    '<div class="panel"><h2>允许的调整</h2>'+
      check('brain.qosHealer','修复前台优先级',c.qosHealer,'检查意外的节能或优先级降级。')+
      check('brain.antiHijack','处理后台抢占',c.antiHijack,'限制符合安全条件的异常高优先级任务。')+
      check('brain.memoryShield','内存保护',c.memoryShield,'持续高压且没有影音和游戏时，才考虑降低长期闲置任务的内存优先级。')+
      check('brain.spillover','借用空闲性能核',c.spillover,'有余量时让后台计算使用空闲的性能核。')+
      check('brain.jobGovernor','作业组限速',c.jobGovernor&&c.allowJobAssignment,
         '只有学习结果支持、竞争仍持续时才启用，限速下限 35%。'+(!c.learning?'需先开启本机学习。':''),!c.learning)+
      '<p class="caution">'+icon('warning')+'解除限速后，已加入作业组的进程仍会留在组内，直至进程退出。</p></div></div>';
  const metrics=Object.fromEntries(Object.entries(thresholds).map(([id,row])=>[id,row[0]]));
  const applicable={Any:'任意活动场景',...Object.fromEntries(Object.entries(scenes).filter(([k])=>k!=='Idle'))};
  $('#flows').innerHTML=c.rules.map((r,i)=>{
    const base='brain.rules.'+i+'.',low=['low','forecast'].includes(r.metric);
    const number=(path,val,extra)=>input(base+path,val,'number',extra+' required');
    return '<div class="panel flow"><div class="row">'+field('规则名称',input(base+'id',r.id,'text','maxlength="32" required'))+
      '<div class="actions">'+check(base+'enabled','启用',r.enabled)+check(base+'dryRun','仅模拟',r.dryRun)+
      '<button data-delete="'+i+'">移除</button></div></div>'+
      '<div class="rule-grid">'+field('生效场景',select(base+'scene',applicable,r.scene))+
        field('指标',select(base+'metric',metrics,r.metric))+
        field(low?'低至':'达到',number('threshold',r.threshold,'step="any" min="0"'))+
        field('持续时间 · 秒',number('seconds',r.seconds,'min="1" max="300"'))+
        field('执行动作',select(base+'action',{alert:'本地提醒',yield:'请求后台让路',cool:'请求降温（需 ≥82°C）'},r.action))+
        '<div class="rule-note">'+(r.dryRun||c.dryRun?'只记录建议':'通过安全检查后执行')+'</div>'+
        field(low?'回升至':'回落至',number('release',r.release,'step="any" min="0"'))+
        field('恢复等待 · 秒',number('releaseSeconds',r.releaseSeconds,'min="5" max="900"'))+'</div></div>';
  }).join('')||'<div class="panel empty"><p>当前使用内置规则。可从右上角添加一条模拟规则，再到决策记录查看命中情况。</p></div>';
  $('#newRule').disabled=c.rules.length>=12;
  $('#stages').innerHTML=[
    ['正常','不额外限制频率。温度源失联时不会因此升级保护，已生效的高温保护会等待可信读数。'],
    ['轻度降温','封装达到 80°C，或后台繁忙、已达 75°C 且预测达到 82°C。'],
    ['中度降温','达到 85°C 持续 4 秒，或满足高温预测条件，或自定义降温请求生效且达到 82°C。'],
    ['强力降温','达到 88°C 持续 4 秒或单次达到 91°C。'],
    ['应急保护','单次达到 94°C、连续两次达到 90°C 或检测到热降频时，可请求暂停睿频。持续降温后再恢复。']
  ].map(([name,text],i)=>'<div class="stage"><strong>G'+i+'</strong><b>'+name+'</b><p>'+text+'</p></div>').join('');
}
function setFeedback(){
  const s=model.sample,id=s.learningTargetId||'',t=/^[a-f\d]{32}$/i.test(id)?s.learningTarget||'':'';
  $('#target').textContent=t?'近期调整 · '+t:'暂无可豁免的近期调度对象';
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
let auditPending=false;
async function refreshAudit(force){
  if(auditPending)return;
  auditPending=true;
  logAt=Date.now();
  try{
    const stamp=history.length?new Date(history[0].time).getTime():0;
    const items=await api(force?'audit':'audit '+stamp);
    if(items.unchanged)return;
    const expanded=new Set($$('#log details[open]').map(d=>d.dataset.time));
    history=items;cause();feedbackReview.update(items);
    const point=p=>['low','p99','cpuTemp','dpc'].map((k,i)=>['1% Low ','P99 ','CPU ','DPC '][i]+format(k,p?.[k])).join(' · ');
    $('#log').innerHTML=history.map((entry,i)=>{
      const open=expanded.has(entry.time)||!expanded.size&&force&&i===0;
      const name=entry.target||'';
      return '<details data-time="'+esc(entry.time)+'" '+(open?'open':'')+'><summary><time>'+clock(entry.time,true)+
        '</time><span class="badge '+(entry.dryRun?'dry':'')+'">'+(entry.dryRun?'模拟':'记录')+'</span><b>'+esc(entry.action)+'</b>'+
        '<span>'+esc(entry.result)+'</span>'+icon('down')+'</summary><div class="evidence">'+
        '<p>'+esc(scenes[entry.scene]||entry.scene)+' · <span title="'+esc(entry.rule)+'">'+ruleGroup(entry.rule)+'</span>'+(name?' · '+esc(name):'')+'</p>'+
        (entry.evidence||[]).map(note=>'<p>'+esc(note)+'</p>').join('')+
        (entry.before?'<p>调整前　'+esc(point(entry.before))+'</p>':'')+(entry.after?'<p>复核时　'+esc(point(entry.after))+'</p>':'')+
        (/^[^\\/:*?"<>|]+\.exe$/i.test(name)?'<button data-exempt="'+i+'">始终豁免 '+esc(name)+'</button>':'')+
        '</div></details>';
    }).join('')||'<div class="empty">'+icon('history',26)+'<p>暂无决策记录。等待场景变化后再查看。</p></div>';
  }catch(e){toast(e.message)}
  finally{auditPending=false}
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
  const selector=report?'[data-report]':'[data-protect]';
  const controls=$$(selector);
  controls.forEach(el=>{el.disabled=true;el.dataset.busy='1'});
  try{
    await api(report?'stutter':'protect '+id);
    toast(report?'正在撤回让路并暂停 30 分钟，可在「决策记录」回看近期采样。':'已提交 '+target+' 的豁免请求。');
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
  obj[last]=v;
  if(el.type==='range')el.nextElementSibling.value=formatMaterial(last,v);
  if(last==='peekKey')config.horizon.singleKeyPeek=v!=='None';
  if(last==='page')config.auto=false;
  if(tab===1&&last==='name'){
    // A change on blur can run between mouse-down and mouse-up. Replacing
    // the profile buttons there loses the very click that ended the edit.
    $('#profiles [data-profile="'+page+'"]').textContent=v;
    $('[data-path="page"]').options[page].text=v;
  }
  if(last==='jobGovernor')config.brain.allowJobAssignment=v;
  if(last==='metric'&&thresholds[v])[,obj.threshold,obj.release]=thresholds[v];
  mark();
  if(tab===1)preview();
});
document.addEventListener('change',e=>{
  if(!config||saving)return;
  const el=e.target;
  if(el.dataset.scene){
    config.profiles.forEach((p,i)=>{
      p.scenes=p.scenes.filter(s=>s!==el.dataset.scene);
      if(i===page&&el.checked)p.scenes.push(el.dataset.scene);
    });
    mark();return;
  }
  if(!el.dataset.path)return;
  const name=el.dataset.path.split('.').at(-1);
  if(tab===2&&['dryRun','metric','learning'].includes(name))rules();
  if(tab===1&&['page','dock','monitor'].includes(name))workshop();
});
document.addEventListener('click',async e=>{
  const el=e.target.closest('button');
  if(!el||!model||el.disabled)return;
  const d=el.dataset;
  if(hasOwn(d,'report')||hasOwn(d,'protect')){await feedback(el);return}
  if(d.delete!=null){config.brain.rules.splice(+d.delete,1);rules();mark();return}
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
      let i=1;
      while(config.brain.rules.some(r=>r.id==='温度提醒'+i))i++;
      config.brain.rules.push({id:'温度提醒'+i,enabled:true,dryRun:true,scene:'Any',metric:'cpuTemp',
        threshold:82,release:74,action:'alert',seconds:5,releaseSeconds:30});
      rules();mark();$$('.flow').at(-1).scrollIntoView({block:'nearest'});break;
    }
    case 'refresh':await audit();break;
    case 'undo':{
      el.disabled=true;
      try{
        await api(aetherOf().paused?'resume':'undo');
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
  const hint=available&&!canInstall?(!model.tick?'等待监控就绪后即可安装。':'当前会话无法安装更新。'):'';
  $('#updateMessage').textContent=[info.message||'点击“检查更新”获取版本信息。',hint].filter(Boolean).join('　');
  $('#updateMessage').classList.toggle('warn',info.state==='error');
  $('#checkUpdate').disabled=!info.enabled||busy;
  $('#installUpdate').hidden=!available;
  $('#cancelUpdate').hidden=info.state!=='downloading';
  $('#installUpdate').disabled=!canInstall;
  $('#releaseTitle').textContent='版本说明'+(info.latest&&info.state!=='idle'?' · v'+String(info.latest).replace(/^v/,''):'');
  const notes=info.notes||(info.enabled?'这里只在你主动检查时访问 GitHub。':'此环境未启用在线更新。');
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
