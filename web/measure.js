"use strict";
// All positions refer to the frozen array. Zoom changes the visible time
// domain, never the sampled values or the two references.
let measureBounds=null, signalEdges=[], intervalId='';
function frameLimits(){
  return measureBounds||[0,series.time.length-1];
}
function fitPoint(i){
  const [a,b]=frameLimits();
  return Math.max(a,Math.min(b,i));
}
function clearMeasure(){measureBounds=null;intervalId=''}
function intervalStats(id,a,b){
  let lo=-1,hi=-1;
  const values=[];
  for(let k=a;k<=b;k++){
    const v=sampleAt(k,id);
    if(!finite(v))continue;
    if(lo<0||v<sampleAt(lo,id))lo=k;
    if(hi<0||v>sampleAt(hi,id))hi=k;
    values.push(v);
  }
  values.sort((a,b)=>a-b);
  const n=values.length;
  return {lo,hi,n,median:n?(values[n>>1]+values[(n-1)>>1])/2:null};
}
// This strip describes only recorded observations. The selection action never
// reports feedback, changes the scheduler or reads another source of history.
function insightMoment(){
  const ids=keys().filter(id=>!muted.has(id)),[from,to]=frameLimits();
  const find=(id,min=false)=>{
    let best=-1;
    if(!ids.includes(id))return best;
    for(let i=from;i<=to;i++){
      const v=sampleAt(i,id);
      if(finite(v)&&(best<0||(min?v<=sampleAt(best,id):v>=sampleAt(best,id))))best=i;
    }
    return best;
  };
  const commit=find('commit');
  const flags=series.signals?.[commit];
  // A float may round up at a threshold. The sampler compares the unrounded
  // double. Five-second flags can also describe one brief crossing.
  if(commit>=0&&sampleAt(commit,'commit')>=95&&(!Number.isInteger(flags)||(flags&32768))){
    const room=series.room?.[commit];
    return {index:commit,title:'内存提交曾达到 '+format('commit',sampleAt(commit,'commit')),
      detail:finite(room)?'当时可提交 '+roomText(room):'当时的可提交余量未记录'};
  }
  const priority=window.customMetricIds?['p99','mediaP99',...ids]:
    [['cpu','gpu'],['cpuTemp','gpuTemp'],['p99','low','mediaP99'],['ping','proxyPing','down'],[],
     ['workerCores','pCore'],['mediaP99','mediaFps','p99'],['available','commit']][group];
  for(const id of new Set([...priority,...ids])){
    const low=['low','available','forecast','battery'].includes(id);
    const i=find(id,low);
    if(i<0)continue;
    const {median}=intervalStats(id,from,to);
    const title=chartLabel(id)+(low?'最低 ':'峰值 ')+format(id,sampleAt(i,id));
    return {index:i,title,detail:'中位数 '+format(id,median)};
  }
  return null;
}
function showWindowSummary(){
  const panel=$('#windowSummary'),inspect=$('#inspectMoment'),recent=$('#recentWindow'),stats=$('#goInterval');
  const [from,to]=frameLimits(),selected=anchor!==null,b=activeSample();
  setHidden(panel,to<from);
  setHidden(recent,selected||archive!==null);
  recent.disabled=to<=from||switching;
  setHidden(stats,!selected||anchor===b);
  if(panel.hidden)return;
  let name='',detail='',showInspect=false;
  if(selected){
    const lo=Math.min(anchor,b),hi=Math.max(anchor,b),missing=[];
    if(fitPoint(anchor)!==anchor)missing.push('A');
    if(fitPoint(b)!==b)missing.push('B');
    name=anchor===b?'已标记 A 点':'A–B 选区 · '+(hi-lo+1)+(eventReplay()||!archive&&range==='slow'?' 个时段':' 个采样');
    detail=missing.length?missing.join('、')+' 在图外，可恢复完整范围':
      anchor===b?'在曲线上点选 B，或按方向键移动':clock(series.time[lo])+' – '+clock(series.time[hi])+(eventReplay()?' · 时段中点':'');
  }else if(paused){
    name=eventReplay()?'所选时段':archive?'游戏回放':'已定格';
    detail=recorderTime(b)+(measureBounds?' · 已缩放':'');
    if(!archive&&range==='slow')detail+=' 起的 5 秒均值';
  }else{
    const point=insightMoment();
    if(point&&to>from){
      name=point.title;
      detail=clock(series.time[point.index])+(range==='slow'?' 起的 5 秒均值':'')+' · '+point.detail;
      showInspect=true;
      setAttr(inspect,'data-stamp',series.time[point.index]);
      setAttr(inspect,'title','定格到 '+clock(series.time[point.index])+'，查看同一时刻的其他读数');
    }else{
      const limited=frameSourceLimited()&&keys().some(id=>model.frameFields.includes(id)||id.startsWith('media'));
      const available=Object.entries(groups).find(([,ids])=>ids.some(id=>series[id]?.some(finite)));
      name=to===from?'正在积累样本':limited?'帧采集受限':'本组暂时没有读数';
      detail=to===from?'至少两次采样后可以回看':available?'可以切换到「'+available[0]+'」查看已采集的读数':'等待传感器提供有效读数';
      if(to>from&&group===3&&!window.customMetricIds&&!settingsStale()&&!saved.direct&&!saved.proxy){
        name='暂无网络流量读数';detail='双路探测已关闭，可在「悬浮条」里配置线路。';
      }
    }
  }
  setHidden(inspect,!showInspect);
  setText($('#momentTitle'),name);setText($('#momentDetail'),detail);
}
function inspectStamp(t){
  const i=series.time.indexOf(t);
  if(i<0||switching)return toast('这一刻已不在当前窗口内');
  selectPoint(i);focusChart();
}
let pointerStamp=null;
$('#inspectMoment').onpointerdown=e=>{if(e.isPrimary&&e.button===0)pointerStamp=Number(e.currentTarget.dataset.stamp)};
$('#inspectMoment').onkeydown=e=>{if(!e.repeat&&[' ','Enter'].includes(e.key))pointerStamp=Number(e.currentTarget.dataset.stamp)};
$('#inspectMoment').onblur=()=>{pointerStamp=null};
$('#inspectMoment').onpointercancel=()=>{pointerStamp=null};
$('#inspectMoment').onclick=e=>{
  const t=pointerStamp??Number(e.currentTarget.dataset.stamp);
  pointerStamp=null;inspectStamp(t);
};
function recentWindow(){
  if(switching||archive)return toast('请先回到实时采样');
  const [from,to]=frameLimits(),times=series.time;
  const first=times[to]-30000+(range==='slow'?5000:0);
  let lo=to;
  while(lo>from&&times[lo-1]>=first)lo--;
  if(lo>=to)return toast('最近 30 秒内没有足够的采样');
  anchor=lo;selectPoint(to);
  focusChart();
}
// Keep the read-only shortcut next to the time controls where it fits.
const roomForRecent=matchMedia('(min-width: 535px)');
function placeRecent(){
  const button=$('#recentWindow');
  if(roomForRecent.matches)$('#reference').before(button);
  else $('#goInterval').before(button);
}
roomForRecent.addEventListener('change',placeRecent);placeRecent();
$('#recentWindow').onclick=recentWindow;
$('#goInterval').onclick=()=>{
  $('#interval').focus({preventScroll:true});
  $('#interval').scrollIntoView({block:'start'});
};

function showInterval(){
  const box=$('#interval'),zoom=$('#magnify'),b=activeSample();
  setHidden(box,anchor===null||!paused||b<0);
  setHidden(zoom,!measureBounds&&(box.hidden||Math.abs(b-anchor)<2));
  setText(zoom,measureBounds?'完整范围':'放大区间');
  setAttr(zoom,'title',measureBounds?'恢复整段时间范围，保留两点':'只看两点之间的曲线');
  if(box.hidden){intervalId='';return}
  const lo=Math.min(anchor,b),hi=Math.max(anchor,b),ids=keys().filter(id=>!muted.has(id));
  const key=[lo,hi,...ids.map(id=>id+'='+label(id)),series.time[lo],series.time[hi],range,archive?.stamp,!!archive?.game].join(':');
  if(intervalId===key)return;
  intervalId=key;
  const extremum=(id,i)=>i===-1?'—':'<button data-moment="'+i+'" title="把 B 放到 '+(rowClock(id,i)||recorderTime(i))+'">'+esc(readingText(id,sampleAt(i,id)))+'</button>';
  const rows=ids.map(id=>{
    const v=intervalStats(id,lo,hi);
    return '<tr><td title="'+esc(label(id))+'">'+esc(chartLabel(id))+' <small>'+esc(unit(id))+'</small></td><td>'+extremum(id,v.lo)+'</td>'+
      '<td>'+esc(readingText(id,v.median))+'</td><td>'+extremum(id,v.hi)+'</td><td>'+v.n+' / '+(hi-lo+1)+'</td></tr>';
  });
  const interruptions=countGaps(lo,hi);
  const span=eventReplay()?(hi-lo+1)+' 个时段 · 每段 10 秒':!archive&&range==='slow'?(hi-lo+1)+' 个时段 · 5 秒均值':num((series.time[hi]-series.time[lo])/1000,1)+' 秒　'+(hi-lo+1)+' 个采样';
  box.innerHTML='<div class="row"><h2>区间统计</h2><span class="small">'+span+
    (interruptions?'　中断 '+interruptions+' 处':'')+'</span></div>'+
    '<table aria-label="A、B 之间各条曲线的有效读数"><thead><tr><th>项目</th><th>最低</th><th>中位数</th><th>最高</th><th>有效采样</th></tr></thead><tbody>'+rows.join('')+'</tbody></table>'+
    '<div class="small">只统计已有读数。点最低或最高值，把 B 移到'+(eventReplay()?'对应时段':'那一秒')+'。</div>';
  window.PulseResearch?.appendIntervalStats?.(box,ids,lo,hi,interruptions);
}
$('#magnify').onclick=()=>{
  if(!paused||anchor===null&&!measureBounds)return;
  const b=activeSample();
  if(measureBounds)measureBounds=null;
  else if(Math.abs(b-anchor)>1)measureBounds=[Math.min(b,anchor),Math.max(b,anchor)];
  draw();$('#chart').focus({preventScroll:true});
};
$('#interval').onclick=e=>{
  const b=e.target.closest('[data-moment]');
  if(b&&anchor!==null){selectPoint(+b.dataset.moment,true);focusChart()}
};
const previousDecision=['状态未记录','未见持续竞争','条件未满足','核对竞争','条件已满足','计算让路中','等待复查','暂停或未启用'];
const signalScenes=['','日常','计算','影音','竞技游戏','大型游戏','空闲'];
const interpretMask=(mask,includeDecision=true)=>{
  const notices=[];
  if(mask&(1<<21))notices.push('采样有中断');
  if(mask&(1<<22))notices.push('前台帧已失效');
  if(mask&(1<<23))notices.push('帧事件迟到');
  if(mask&(1<<24))notices.push('帧记录不全');
  if(mask&(1<<25))notices.push('正在加载');
  if(mask&8)notices.push('CPU 让路');
  if(mask&16)notices.push('内存保护');
  if(mask&32)notices.push('处理抢占');
  if(mask&64)notices.push('作业限速');
  if(mask&128)notices.push('已暂停让路');
  if(mask&512)notices.push('音频中断');
  if(mask&1024)notices.push('温控请求');
  if(mask&4096)notices.push('复核中');
  if(mask&32768)notices.push('提交量 ≥ 95%');
  else if(mask&16384)notices.push('系统预警');
  if(mask&8192)notices.push('同屏保护');
  else if(mask&256)notices.push('有播放活动');
  if(includeDecision&&!(mask&248))notices.unshift(previousDecision[mask&7]);
  return notices;
};
const signalValid=mask=>Number.isInteger(mask)&&mask>=0&&mask<(1<<26);
function signalAvailable(from,to){
  const data=series.signals;
  if(!Array.isArray(data)||data.length!==series.time.length)return false;
  for(let i=from;i<=to;i++)if(signalValid(data[i]))return true;
  return false;
}
function signalLabels(mask){
  const scene=signalScenes[(mask>>18)&7];
  if(!archive&&range==='slow'){
    const last=[scene,previousDecision[mask&7]].filter(Boolean).join(' · ');
    const seen=interpretMask(mask,false);
    return ['末次 '+last,...(seen.length?['时段内曾出现',...seen]:[])];
  }
  return [scene,...interpretMask(mask)].filter(Boolean);
}
function showSignals(g){
  const available=signalAvailable(...frameLimits());
  setHidden($('#ribbon'),!available);
  setHidden($('#ribbonInfo'),!available);
  signalEdges=[];
  setHidden($('#ribbonLegend'),!available||document.documentElement.dataset.pro!=='true');
  if(!available)return;
  const canvas=$('#signals'),w=canvas.clientWidth,h=canvas.clientHeight;
  if(w<=0||h<=0)return;
  const c=fitCanvas(canvas,w,h,Math.min(devicePixelRatio||1,3));
  drawSignalBand(c,g,w,h,signalEdges);
  setText($('#ribbonLabel'),signalEdges.length?'状态变化 '+signalEdges.length:'调度');
  $('#nextEdge').disabled=signalEdges.length===0;
}
function drawSignalBand(c,g,w,h,edges){
  const data=series.signals;
  const [from,to]=frameLimits(),x=i=>g.x(series.time[i])*w/g.w;
  const dt=gapStep(), px=dt/(g.end-g.start)*(g.right-g.left)*w/g.w;
  const ocean=css('trace2'),warn=css('trace1'),ink=css('phosphor'),mute=css('grid'),corr=css('trace4');
  for(let i=from;i<=to;i++){
    const a=data[i];
    if(!signalValid(a))continue;
    const gap=i===from||hasGap(i);
    const start=x(i),width=i===to?1:Math.max(1,Math.min(1.7*px,x(i+1)-start));
    const change=!gap&&signalValid(data[i-1])&&data[i-1]!==a;
    if(change||(a&(512|(1<<21))))edges.push(i);
    // Thin baseline segments are intentionally broken across missing readings.
    c.fillStyle=mute;c.fillRect(start,h*.54,width,1);
    if(a&256||a&8192){c.fillStyle=ocean;c.fillRect(start,h*.64,width,2.5)}
    if((a&7)===3||(a&7)===4||a&4096){c.fillStyle=corr;c.fillRect(start,h*.35,width,3)}
    if(a&120){c.fillStyle=warn;c.fillRect(start,h*.19,width,7)}
    if(a&128){c.fillStyle=ink;c.fillRect(start,h*.19,width,2)}
    if(a&((1<<22)|(1<<23)|(1<<24)|(1<<25))){
      c.fillStyle=a&((1<<22)|(1<<24))?warn:corr;
      c.fillRect(start,h*.03,Math.max(2,width),2);
    }
    if(a&(512|16384|32768)){
      c.fillStyle=warn;
      c.fillRect(start-1,h*.78,Math.max(2,width),3);
    }
    if(change||gap||i===to){c.fillStyle=ink;c.fillRect(start-.5,h*.32,1,h*.43)}
  }
}
let shownSignal=null,signalIntent=null;
function readSignal(i){
  if($('#ribbon').hidden)return;
  const mask=series.signals?.[i],g=geometry;
  setHidden($('#needle'),!signalValid(mask)||i!==fitPoint(i));
  const decode=$('#decodeSignal');
  setHidden(decode,!signalValid(mask));
  const info=$('#ribbonInfo');
  if(decode.hidden){shownSignal=null;setText(info,'未记录状态');return}
  const caption=signalHex(mask)+' · 解读';
  if(decode.textContent!==caption)decode.textContent=caption;
  $('#needle').style.left=(100*g.x(series.time[i])/g.w)+'%';
  const label=signalTime(i),slow=!archive&&range==='slow';
  if(shownSignal?.mask===mask&&shownSignal.slow===slow&&info.firstElementChild){
    setText(info.firstElementChild,label);
  }else{
    const tone=v=>/中断|失效|不全|内存保护|CPU 让路|预警|限速|抢占|95%/.test(v)?'warn':/播放|同屏/.test(v)?'media':
      /核对|复核|已满足|迟到|加载/.test(v)?'check':'';
    info.innerHTML='<time>'+esc(label)+'</time>'+
      signalLabels(mask).map(v=>'<span class="'+tone(v)+'">'+esc(v)+'</span>').join('');
  }
  shownSignal={label,mask,slow,event:eventReplay()};
  const legend=$('#ribbonLegend');
  if(legend)setHidden(legend,document.documentElement.dataset.pro!=='true'||$('#ribbon').hidden);
}
// Low 3 bits and the scene field describe the last observation in a bucket.
// All other bits are ORed across the bucket by TelemetryBlackboard.Signal.
const signalFlags=[
  [3,'CPU 让路'],[4,'内存保护'],[5,'处理抢占'],[6,'作业限速'],[7,'暂停让路'],
  [8,'播放活动'],[9,'音频中断'],[10,'温控请求'],[11,'音频事件可用'],[12,'复核中'],
  [13,'同屏保护'],[14,'系统预警'],[15,'提交量 ≥ 95%'],[16,'游戏在前台'],[17,'执行权限已启用'],
  [21,'采样中断'],[22,'前台帧过期'],[23,'帧事件迟到'],[24,'帧记录不全'],[25,'加载画面']
];
const signalHex=mask=>'0x'+mask.toString(16).toUpperCase().padStart(7,'0');
function signalDetails(){
  const entry=signalIntent||shownSignal;
  signalIntent=null;
  if(!entry)return;
  const {label,mask,slow,event}=entry,d=$('#signalDetails');
  $('#signalTimestamp').textContent=label+' · '+signalHex(mask);
  $('#signalContext').textContent='场景 · '+(signalScenes[(mask>>18)&7]||'未记录')+
    '　调度 · '+previousDecision[mask&7];
  $('#signalGrid').innerHTML=signalFlags.map(([bit,name])=>{
    const seen=!!(mask&(1<<bit));
    return '<div data-flag="'+bit+'" class="'+(seen?'on':'')+'"><span><small>'+bit+'</small>'+name+
      '</span><b>'+(seen?'有':'—')+'</b></div>';
  }).join('');
  $('#signalNote').textContent=(slow?'5 秒均值下，场景和调度取最后一个样本。其他标志在这段时间内出现过就会标记。':
    event?'事件回放按 10 秒分格。各字段的实际取样时间可能不同。':'这是打开说明时的采样快照。')+
    '低 3 位记录调度，位 18–20 记录场景。横线表示未置位，不能据此推断传感器健康。';
  d.showModal();d.scrollTop=0;
}
// Store the displayed word and its label together. A new tick can arrive
// while a button is held down, including after the ring has wrapped.
const decodeButton=$('#decodeSignal');
decodeButton.addEventListener('pointerdown',e=>{if(e.isPrimary&&e.button===0)signalIntent=shownSignal});
decodeButton.addEventListener('keydown',e=>{if(!e.repeat&&[' ','Enter'].includes(e.key))signalIntent=shownSignal});
for(const type of ['blur','pointercancel'])decodeButton.addEventListener(type,()=>{signalIntent=null});
decodeButton.onclick=signalDetails;


function signalTime(i){
  if(archive&&!archive.game&&finite(series.commitStamp?.[i]))return clock(series.commitStamp[i])+' 取样';
  return recorderTime(i)+(!archive&&range==='slow'?' 起 5 秒':'');
}
$('#signals').addEventListener('click',e=>{
  if(!geometry||switching)return;
  const bounds=e.currentTarget.getBoundingClientRect();
  selectPoint(selectedAt((e.clientX-bounds.left)*geometry.w/bounds.width));
  $('#chart').focus({preventScroll:true});
});
$('#nextEdge').onclick=()=>{
  if(!signalEdges.length)return;
  selectPoint(paused?(signalEdges.find(i=>i>activeSample())??signalEdges[0]):signalEdges.at(-1));
};
function roomText(v,notice){
  const compact=model.sample?.capsuleMemory;
  if(notice&&model.sample?.severity===3&&model.sample?.warning==='内存告急'&&
    compact?.length===3&&compact[0]===notice)return compact[1]+' '+compact[2];
  if(!finite(v)||v<0)return '—';
  if(v<1/1024)return '<1 MiB';
  if(v<1)return num(v*1024,0)+' MiB';
  return num(v,2)+' GiB';
}
function roomMarks(){
  // Frozen samples carry the measured difference. Never substitute a new
  // commit limit or borrow a critical live label for a historical reading.
  if(!paused||!series.time.length||!keys().some(id=>['commit','available','memory'].includes(id)))return null;
  const b=activeSample(),a=anchor;
  if(b<0)return null;
  const from=a===null?frameLimits()[0]:Math.min(a,b);
  const to=a===null?frameLimits()[1]:Math.max(a,b);
  let min=-1;
  for(let i=from;i<=to;i++){
    const room=series.room?.[i];
    if(finite(room)&&room>=0&&(min<0||room<series.room[min]))min=i;
  }
  if(min<0&&!keys().includes('commit'))return null;
  const at=i=>roomText(series.room?.[i]);
  const title=(!archive&&range==='slow'?'5 秒平均余量':archive&&!archive.game?'记录中的提交余量':'距提交上限');
  return {title,first:a===null?'':'A　'+at(a),last:(a===null?clock(series.commitStamp?.[b]??series.time[b])+'　':'B　')+at(b),
    least:min<0?'':(a===null?'图中':'区间')+'最少 '+at(min),min};
}
function showRoomMarks(){
  const box=$('#roomAtCursor'),r=roomMarks();
  setHidden(box,!r);
  if(!r)return;
  const [title,a,b,jump]=box.children;
  title.textContent=r.title;
  a.textContent=r.first;b.textContent=r.last;
  jump.hidden=r.min<0;
  if(r.min>=0){
    const selected=r.min===activeSample();
    jump.disabled=selected;
    jump.textContent=selected?(anchor===null?'图中最低':'区间最低'):r.least+' ↗';
    jump.dataset.sample=r.min;
    jump.title=selected?'已选中提交余量最少的时刻':'定位到 '+clock(series.commitStamp?.[r.min]??series.time[r.min]);
  }
}
$('#leastRoom').onclick=e=>{
  const i=Number(e.currentTarget.dataset.sample);
  if(paused&&Number.isInteger(i)&&i>=0&&i<series.time.length){
    selectPoint(i,true);focusChart();
  }
};
function placeCurrentMemory(){
  const section=$('#memoryRoom'), details=$('#live>.columns'), next=paused?$('#foot'):details;
  if(section.nextElementSibling!==next)next.before(section);
  const button=$('#byProgram');
  button.firstChild.textContent=paused?'看当前进程':'按程序看';
  button.title='查看当前会话的私有提交量和近期变化';
}
function memoryReadout(){
  const s=model.sample;
  const space=finite(s.limit)&&s.limit>0&&finite(s.committed)&&s.committed>=0&&s.committed<=s.limit?s.limit-s.committed:null;
  for(const [id,v,n] of [['physical',s.available,s.total],['commit',space,s.limit]]){
    const b=$('[data-room="'+id+'"]');
    setText(b.querySelector('b'),roomText(v,id==='commit'?'可提交':'物理可用'));
    const meter=b.querySelector('.meter');
    setHidden(meter,!(finite(v)&&finite(n)&&n>0));
    if(!meter.hidden)meter.querySelector('i').style.width=100*Math.max(0,Math.min(1,v/n))+'%';
    b.classList.toggle('tight',finite(v)&&(id==='commit'?s.commit>=90:v<4));
    setAttr(b,'title',(finite(n)?'总量 '+num(n,2)+' GiB。':'')+(paused?'在所选时段查看内存曲线':'查看当前内存曲线'));
  }
  const hint=$('#roomHint');
  const available=finite(s.limit)&&s.limit>0&&finite(s.committed)&&finite(s.commit);
  const toThreshold=available?Math.max(0,.95*s.limit-s.committed):0;
  const reached=s.commit>=95;
  const projection=s.forecast>0&&s.forecast<180&&s.commit>=80;
  setHidden(hint,!available||!(s.forecastHeld||reached||projection));
  if(!hint.hidden){
    hint.dataset.reached=String(reached);
    const caption=s.forecastHeld?'近期曾在相近水平回落，暂不估算到达时间。':
      '若按当前速度增长，约 '+num(s.forecast,0)+' 秒后达到。';
    hint.textContent=reached?'已提交 '+num(s.commit,1)+'%，请先保存工作。可按程序查看占用和净增。':
      '距 95% 还有 '+roomText(toThreshold)+'。'+caption;
  }
  const help=$('#memoryHelp');
  if(help.open){
    const val=x=>finite(x)?num(x,2)+' GiB':'—';
    updateValues($('#memoryFigures'),[['物理总量',val(s.total)],['物理可用',roomText(s.available,'物理可用')],['已提交',val(s.committed)],
      ['提交上限',val(s.limit)],['距上限',roomText(space,'可提交')],['提交比例',finite(s.commit)?num(s.commit,1)+'%':'—']]);
  }
}
function memoryGroup(){
  if($('#memoryHelp').open)$('#memoryHelp').close();
  changeGroup(7,true);
  focusChart();
}
$('#memoryNote').onclick=()=>{$('#memoryHelp').showModal();memoryReadout()};
$$('[data-room],#goMemory').forEach(b=>b.onclick=memoryGroup);

// Request a bounded local snapshot only while this dialog is open. It is
// separate from the history buffer and never exported with the chart.
const chargeDialog=$('#charge');
let chargeSerial=0,chargeSnapshot=null,chargeRank='miB',chargeTimer=0;
// Missing counters can arrive as a named floating-point value ("NaN").
// Never coerce that, null or a missing field into a zero-sized reading.
const memorySize=n=>finite(n)&&n>=0;
function chargeSize(n,kind='size'){
  if(!finite(n)||kind==='size'&&n<0)return '—';
  const abs=Math.abs(n),gib=abs>=1024;
  const sign=n<0?'−':kind==='change'&&n>0?'+':'';
  const value=abs>0&&abs<.05?'&lt;0.1':num(gib?abs/1024:abs,gib?2:1);
  return '<span>'+sign+value+' <em>'+(gib?'GiB':'MiB')+'</em></span>';
}
function showMachineCharge(m){
  $('#chargeMachine').hidden=!m;
  const totals=$('#chargeTotals'),details=$('#machineDetails');
  const stamp=$('#machineDetails summary span'),counts=$('#machineDetails dl');
  if(!m){
    details.open=false;totals.replaceChildren();stamp.replaceChildren();counts.replaceChildren();return;
  }
  const item=(title,n,kind)=>'<div><dt>'+title+'</dt><dd>'+chargeSize(n,kind)+'</dd></div>';
  totals.innerHTML=item('整机提交',m.totalMiB)+item('全部进程私有提交',m.privateMiB)+item('差额',m.gapMiB,'gap');
  stamp.textContent=[finite(m.time)&&m.time>0&&clock(m.time)+' 取样',
    Number.isInteger(m.processes)&&m.processes>0&&m.processes+' 个进程'].filter(Boolean).join(' · ');
  counts.innerHTML=item('全部进程私有驻留',m.residentMiB)+item('取样期间提交量波动',m.driftMiB)+
    item('会话 0 私有提交',m.sessionZeroMiB)+item('其中 WSL',m.wslMiB)+
    item('分页池',m.pagedMiB)+item('非分页池',m.nonpagedMiB)+item('共享提交',m.sharedMiB)+
    item('差额扣除共享后',memorySize(m.gapMiB)&&memorySize(m.sharedMiB)&&m.gapMiB>=m.sharedMiB?
      m.gapMiB-m.sharedMiB:null)+item('系统页表',m.pageTableMiB)+item('页帧数据库',m.pfnMiB);
}
let matchExpiry=0;
function showGameReview(m){
  clearTimeout(matchExpiry);
  const box=$('#chargeMatch'),title=$('#chargeMatch summary span'),time=$('#chargeMatch time');
  const lines=$('#chargeMatch dl'),resident=$('#chargeMatch p');
  const age=finite(m?.time)?Date.now()-m.time:Infinity;
  box.hidden=age<0||age>=1800000;
  if(box.hidden){
    box.open=false;title.replaceChildren();time.replaceChildren();lines.replaceChildren();resident.replaceChildren();
    if(m&&chargeSnapshot?.care?.match===m)chargeSnapshot.care.match=null;
    return;
  }
  // A dialog left open must age out its cached game data even without a refresh.
  matchExpiry=setTimeout(()=>{if(chargeSnapshot?.care?.match===m)showGameReview(m)},1800000-age);
  const size=v=>memorySize(v)?chargeSize(v*1024):'—';
  const seconds=m.lowSeconds;
  const duration=!Number.isInteger(seconds)||seconds<0?'—':seconds<60?seconds+' 秒':
    Math.floor(seconds/60)+' 分'+(seconds%60?' '+seconds%60+' 秒':'');
  const stat=(label,value)=>'<div><dt>'+label+'</dt><dd>'+value+'</dd></div>';
  title.innerHTML=(m.live?'本局':'最近一局')+' · 可用物理内存最低 '+size(m.minAvailableGiB);
  time.textContent='前台采样截至 '+clock(m.time);
  lines.innerHTML=stat('最低时的介入线',size(m.marginGiB))+
    stat('当时的整机提交率',finite(m.commitPct)&&m.commitPct>=0&&m.commitPct<=100?num(m.commitPct,2)+'%':'—')+
    stat('低于各时点介入线累计',duration)+
    stat('调低页面优先级',Number.isInteger(m.actions)&&m.actions>=0?m.actions+' 次':'—');
  const league=finite(m.leagueUiMiB)&&m.leagueUiMiB>0,browsers=finite(m.browserMiB)&&m.browserMiB>0;
  resident.hidden=!league&&!browsers;
  resident.innerHTML=resident.hidden?'':'当时的私有驻留'+
    (league?' <span>英雄联盟客户端界面 '+chargeSize(m.leagueUiMiB)+'</span>':'')+
    (browsers?' <span>Chrome 和 Edge '+chargeSize(m.browserMiB)+'</span>':'')+
    '<br><small>'+(league?'客户端只计界面及渲染进程，排除主进程和游戏。':'')+'驻留量无法用来估算可释放量。</small>';
}
function showMemoryCare(c){
  showGameReview(c?.match);
  const box=$('#chargeCare');
  box.hidden=!c?.state;
  if(box.hidden){box.replaceChildren();return}
  const pair=memorySize(c.beforeMiB)&&memorySize(c.nowMiB);
  const elapsed=finite(c.seconds)&&c.seconds>=0?' · 间隔 '+num(c.seconds,1)+' 秒':'';
  box.innerHTML='<strong>内存保护 · '+esc(c.state)+'</strong>'+(c.target?' <bdi>'+esc(c.target)+'</bdi>':'')+
    (c.detail?' <span>'+esc(c.detail)+'</span>':'')+
    (pair?'<div>私有驻留 '+chargeSize(c.beforeMiB)+' → '+chargeSize(c.nowMiB)+elapsed+
      '。读数变化也可能来自程序自身或系统回收。</div>':'');
}
function displayCharge(){
  const frame=chargeSnapshot;
  if(!frame)return;
  const growth=finite(frame.periodMs)&&frame.periodMs>0;
  const resident=frame.rows.some(r=>memorySize(r.residentMiB));
  const available=key=>key==='change'?growth:key==='residentMiB'?resident:true;
  if(!available(chargeRank))chargeRank='miB';
  const value=(r,key)=>((key==='change'?finite:memorySize)(r[key])?r[key]:-Infinity);
  const rows=[...frame.rows].sort((a,b)=>value(b,chargeRank)-value(a,chargeRank)||
    value(b,'miB')-value(a,'miB')||a.name.localeCompare(b.name));
  const barKey=chargeRank==='residentMiB'?'residentMiB':'miB';
  const max=Math.max(.1,...rows.map(r=>value(r,barKey)));
  const sizeCell=(r,key)=>'<td>'+chargeSize(r[key])+(key===barKey&&memorySize(r[key])?
    '<i class="proportion" style="width:calc('+num(100*r[key]/max,2)+'% - 5px)"></i>':'')+'</td>';
  showMachineCharge(frame.machine);
  showMemoryCare(frame.care);
  $('#chargeRead strong').innerHTML='<span>本次登录</span><span>私有提交 '+chargeSize(frame.sessionMiB)+'</span>'+
    (resident||memorySize(frame.residentMiB)?'<span>私有驻留 '+chargeSize(frame.residentMiB)+'</span>':'');
  $('#chargeRead time').textContent=clock(frame.time)+' 取样'+(model.testing?' · 验证会话':'');
  $$('[data-rank]').forEach(b=>{
    if(b.dataset.rank===chargeRank)b.parentElement.setAttribute('aria-sort','descending');
    else b.parentElement.removeAttribute('aria-sort');
    b.disabled=!available(b.dataset.rank);
  });
  $('#chargeTable tbody').innerHTML=rows.map(r=>'<tr><td><bdi>'+esc(r.name)+'</bdi>'+(r.foreground?'<small>前台</small>':'')+'</td><td>'+esc(r.count)+'</td>'+
    sizeCell(r,'miB')+sizeCell(r,'residentMiB')+
    '<td class="'+(growth&&finite(r.change)?r.change>=.05?'hot':r.change<=-.05?'back':'':'')+'">'+(growth?chargeSize(r.change,'change'):'—')+'</td></tr>').join('');
  $('#chargePeriod').textContent='列出 '+rows.length+' / '+frame.groups+' 组'+
    (growth?'　·　净增与 '+num(frame.periodMs/1000,1)+' 秒前相比':'　·　还没有可对照的采样');
  const ranks=['私有提交',resident&&'私有驻留',growth&&'提交净增（仅正值）'].filter(Boolean);
  $('#chargeGuide').textContent=ranks.join('、')+(ranks.length>1?'各取前五，重复项合并。':'取前五。')+
    (resident?'':' 本次没有私有驻留读数。');
  $('#chargeTable').hidden=false;
}
async function fetchCharges(serial,attempt=0){
  if(serial!==chargeSerial||!chargeDialog.open)return;
  chargeDialog.setAttribute('aria-busy','true');
  $('#refreshCharge').disabled=true;
  $('#chargeStatus').textContent='正在等下一次进程采样…';
  let retry=false;
  try{
    const data=await api('charge');
    if(serial!==chargeSerial||!chargeDialog.open)return;
    if(!data?.rows?.length||data.time===chargeSnapshot?.time){
      if(attempt<12&&!document.hidden){
        retry=true;chargeTimer=setTimeout(()=>fetchCharges(serial,attempt+1),850);
      }else{
        $('#chargeStatus').textContent=chargeSnapshot?'还没有更新的读数，表中保留上次取样。':'还没读到本次会话的进程，请稍后重新取样。';
      }
      return;
    }
    chargeSnapshot=data;
    displayCharge();$('#chargeStatus').textContent='';
  }catch(e){
    if(serial===chargeSerial)$('#chargeStatus').textContent=e.message;
  }finally{
    if(serial===chargeSerial&&!retry){
      chargeDialog.setAttribute('aria-busy','false');
      $('#refreshCharge').disabled=false;
    }
  }
}
function openCharges(){
  if(chargeDialog.open)return;
  chargeDialog.showModal();fetchCharges(++chargeSerial);
}
$('#byProgram').onclick=openCharges;
$('#refreshCharge').onclick=()=>fetchCharges(++chargeSerial);
$$('[data-rank]').forEach(b=>b.onclick=()=>{chargeRank=b.dataset.rank;displayCharge()});
chargeDialog.addEventListener('close',()=>{
  chargeSerial++;clearTimeout(chargeTimer);chargeSnapshot=null;chargeRank='miB';
  showMachineCharge(null);showMemoryCare(null);
  $('#chargeTable').hidden=true;
  $('#chargeTable tbody').replaceChildren();
  $('#chargePeriod').textContent=$('#chargeGuide').textContent='';
  $('#chargeStatus').textContent=$('#chargeRead strong').textContent=$('#chargeRead time').textContent='';
});
function renderDecision(s,a){
  const stale=settingsStale();
  const note=s.competitionReason||s.learningReason||s.sceneReason||'等待下一次采样';
  const label={off:'让路已关闭',guarded:'暂不让路',watching:'核对持续时间',ready:'已满足竞争条件',
    active:'后台正在让路',cooldown:'等负载稳定',idle:'后台照常运行'};
  // A fresh count always overrides a proposed action. Simulation, a pending
  // recovery and a stale sample cannot be shown as a successful intervention.
  const hold=a.paused?'让路已暂停':a.authority==='Blocked'?'等待恢复核验':
    a.authority==='Recovering'?'正在恢复':s.locked?'已锁屏':a.authority!=='Active'?!stale&&saved.brain.dryRun?'不改动进程':'当前只读':'';
  const effect=a.pendingCount?'正在恢复进程':a.governorActive?'正在限制后台用量':a.packingCount?'后台正在让路':
    a.shieldedCount?'内存保护中':a.antiHijackCount?'已调整后台优先级':null;
  setText($('#intent'),!model.tick?'等待读数':effect||hold||label[s.competitionState]||s.brainStatus||'核对负载');
  setText($('#why'),!model.tick?'还没有完整的采样。':note);
  const time=$('#evidenceTime'),need=s.competitionRequiredMs;
  setHidden(time,s.competitionState!=='watching'||!(need>0));
  if(!time.hidden){
    time.querySelector('i').style.width=Math.min(100,100*s.competitionMs/need)+'%';
    time.querySelector('span').textContent=num(s.competitionMs/1000,1)+' / '+num(need/1000,1)+' s';
  }
  setText($('#stage'),stale?'学习记录':saved.brain.learning?'本机学习':'学习已关闭');
  setText($('#learnedCount'),'反馈 '+(s.negativeFeedback||0)+' 次');
  for(const [id,value] of [['#observed',s.baselineWindows],['#yielded',s.yieldWindows],['#packed',s.efficiencyWindows]]){
    const el=$(id),digits=num(value,0);
    if(el.dataset.count===digits)continue;
    el.dataset.count=digits;el.dataset.wide=String(digits.length>=5);
    el.textContent=digits;
    if(finite(value)){const u=document.createElement('small');u.textContent='段';el.append(u)}
  }
  setAttr($('#windows'),'title','各列为模型保留的有效样本段。累计收到 '+num(s.learnedWindows,0)+' 段，部分记录可能已过期。');
  const untested=s.yieldWindows===0&&s.efficiencyWindows===0;
  const pending=!!s.learningOutcome&&/失败|异常|无效|暂停|清除|保护|撤回|中断|回滚|放弃/.test(s.learningOutcome);
  setText($('#outcome'),stale?'学习设置待同步。':!saved.brain.learning?'保留旧记录，暂停学习。':
    pending?s.learningOutcome:untested?s.baselineWindows?'只有自然观测，尚无法比较让路效果。':
    a.authority==='Observer'?'观察模式下不学习调度效果。':'尚未积累可比较的样本。':
    s.learningOutcome||'已记录的前后变化可能受其他负载影响。');
}


// Drafts and trials never share a mutable rule. Reusing the frozen snapshot
// makes a change in the hit count attributable to the edit alone.
function trialValue(id,v,compact=false){
  if(!finite(v))return '未计入';
  if(id==='phiStutter')return String(v);
  const suffix=unit(id)||({cpu:'%',dpc:'%',commit:'%',cpuTemp:'°C',workerCores:'核',low:'FPS',p50:'ms',p95:'ms',p99:'ms',pool:'MiB',forecast:'s'}[id]||'');
  // Keep the cursor short unless rounding would cross a boundary or turn a
  // small reading into zero. The table always shows the exact received value.
  const rounded=compact?Number(v.toFixed(3)):v;
  const shorten=rounded!==v&&[0,trialDraft.threshold,trialDraft.release].every(k=>Math.sign(v-k)===Math.sign(rounded-k));
  return (shorten?'约 '+rounded:v)+(suffix==='%'?'':' ')+suffix;
}
const ruleNames={cpu:'处理器负载',cpuTemp:'封装温度',workerCores:'后台计算',dpc:'驱动占用',low:'低帧警报',
  p50:'帧间隔中位数',p95:'帧间隔P95',p99:'帧间隔P99',phiStutter:'慢帧比例',commit:'内存提交',pool:'非分页池',forecast:'提交量预警'};
function freshRule(metric){
  const base=ruleNames[metric]||'提醒';
  let i=1;
  while(config.brain.rules.some(r=>r.id===base+i))i++;
  const [,threshold,release]=thresholds[metric];
  return {id:base+i,enabled:true,dryRun:true,scene:'Any',metric,threshold,release,action:'alert',seconds:5,releaseSeconds:30};
}
const trialDialog=$('#trial');
const trialCanvas=$('#trialChart'),trialSamples=$('#trialSamples');
const metricCeiling={cpu:100,commit:100,cpuTemp:125,dpc:100,workerCores:256,low:2000,p50:60000,p95:60000,p99:60000,phiStutter:1,pool:1048576,forecast:86400};
let trialDrag=null;
let trialDry=true,trialDraft=null,trialSource='',trialIndex=-1,trialResult=null,trialSerial=0,trialRevision=0,trialTimer,trialAt=-1,trialPlot=null;
// RuleReplay owns a separate frozen ring. Its nulls combine repeats,
// ineligible samples and missing values. Only totals distinguish the causes.
function trialStage([,,phase,opened,closed,skipped]){
  const state=['未推进计时','未触发','触发计时','保持中','等待解除'][phase];
  const change=opened?'触发':closed?(phase===2?'解除 · 触发计时':'解除'):state;
  return (skipped?'此前漏采 · ':'')+change;
}
const trialRows=pagedSamples('trial',(row,i,focus)=>{
  const [t,v,,opened,closed]=row,name=esc(trialStage(row));
  return '<tr aria-rowindex="'+(i+2)+'"'+(i===trialAt?' aria-current="true"':'')+'><th scope="row">'+
    '<button type="button" data-position="'+i+'" tabindex="'+(focus===i?0:-1)+'" title="定位试算曲线">'+
    '<span>#'+(i+1)+'</span><time>'+preciseClock(t,trialResult.crossDate)+'</time></button></th>'+
    '<td>'+esc(trialValue(trialResult.metric,v))+'</td><td>'+(opened||closed?'<b>'+name+'</b>':name)+'</td></tr>';
});
function showTrialRows(){
  if(!trialSamples.open||trialSamples.hidden||!trialResult?.points.length){trialRows.clear();return}
  $('#trialMetric').textContent=ruleNames[trialResult.metric];
  $('#trialScroll').scrollLeft=0;
  trialRows.show(trialResult.points,trialAt);
}
trialSamples.ontoggle=showTrialRows;
function trialFields(){
  const r=trialDraft;
  const metrics=Object.fromEntries(Object.entries(thresholds).map(([id,row])=>[id,row[0]]));
  const scenesForRule={Any:'任意活动场景',...Object.fromEntries(Object.entries(scenes).filter(([k])=>k!=='Idle'))};
  const pick=(key,items)=>'<select data-param="'+key+'">'+options(items,r[key])+'</select>';
  const numbox=(key,attributes)=>'<input data-param="'+key+'" type="number" value="'+esc(r[key])+'" '+attributes+' required>';
  const low=['forecast','low'].includes(r.metric);
  $('#trialFields').innerHTML=field('指标',pick('metric',metrics))+field('场景',pick('scene',scenesForRule))+
    field(low?'触发 ≤':'触发 ≥',numbox('threshold','step="any" min="0"'))+field('触发等待 · 秒',numbox('seconds','step="1" min="1" max="300"'))+
    field(low?'解除 ≥':'解除 ≤',numbox('release','step="any" min="0"'))+field('解除等待 · 秒',numbox('releaseSeconds','step="1" min="5" max="900"'));
  $('#trialFields [data-param="seconds"]').setAttribute('aria-description','触发条件需连续满足的秒数');
  $('#trialFields [data-param="releaseSeconds"]').setAttribute('aria-description','解除条件需连续满足的秒数');
}
function openTrial(index){
  if(!config||saving)return;
  if(index<0&&config.brain.rules.length>=12)return toast('已满 12 条。可在已有规则中点「试算」。');
  const rule=index>=0?config.brain.rules[index]:freshRule('commit');
  if(!rule)return;
  trialDry=config.brain.dryRun;trialIndex=index;trialSource=JSON.stringify(config.brain.rules);
  trialDraft=structuredClone(rule);
  trialSerial=0;trialResult=null;trialAt=-1;trialPlot=null;trialDrag=null;
  trialSamples.open=false;
  $('#trialTitle').textContent=index<0?'试算规则':'试算「'+rule.id+'」';
  $('#trialHint').textContent='取最近的采样，最多 300 次。修改条件会沿用同一组记录。拖动横线或输入数字可调整阈值。'+
    (!rule.enabled?'本次假设规则已启用。':'')+'试算不改动进程或电源。';
  $('#useTrial').textContent=index<0?'添加模拟草稿':'用这些条件替换草稿';
  resetTrialView('正在取样…');
  trialFields();
  trialDialog.showModal();
  trialDialog.scrollTop=0;
  evaluateTrial(true);
}
function releaseTrialHeight(){
  trialDialog.style.removeProperty('min-height');
  window.visualViewport?.removeEventListener('resize',releaseTrialHeight);
}
function resetTrialView(note){
  releaseTrialHeight();
  trialResult=null;trialPlot=null;
  $('#trialSummary').textContent='';
  $('#trialCursor').textContent='';
  $('#trialRead').textContent=note;
  trialCanvas.hidden=trialSamples.hidden=$('#trialOrder').hidden=true;
  trialRows.clear();
  $('#useTrial').disabled=true;
}
function evaluateTrial(immediate){
  clearTimeout(trialTimer);
  const version=++trialRevision;
  // Hiding stale results would recenter the number fields under the pointer.
  // Hold their position across debounced edits, but let a new viewport win.
  if(trialResult&&!trialDialog.style.minHeight){
    const height=Math.min(trialDialog.offsetHeight,(window.visualViewport?.height||innerHeight)*.95);
    trialDialog.style.minHeight='min(95dvh, '+height+'px)';
    window.visualViewport?.addEventListener('resize',releaseTrialHeight,{once:true});
  }
  $('#useTrial').disabled=true;
  trialDialog.setAttribute('aria-busy','true');
  trialCanvas.setAttribute('aria-disabled','true');
  trialCanvas.setAttribute('aria-valuetext','正在试算');
  $('#trialCursor').textContent='正在试算…';
  trialSamples.hidden=$('#trialSummary').hidden=$('#trialOrder').hidden=true;
  trialRows.clear();
  trialTimer=setTimeout(async()=>{
    try{
      const invalid=$('#trialFields :invalid');
      if(invalid){resetTrialView('请检查标出的数字。');return}
      const rule={...trialDraft,enabled:true};
      const result=await api('trial '+trialSerial+' '+JSON.stringify({dryRun:trialDry,rules:[rule]}));
      if(trialRevision!==version||!trialDialog.open)return;
      const total=result.points.length;
      const preserve=trialSerial===result.serial&&trialAt>=0&&trialAt<total&&trialResult?.metric===rule.metric;
      result.metric=rule.metric;
      result.byOrder=result.points.some(([t],i)=>i>0&&t<=result.points[i-1][0]);
      const firstDay=total&&new Date(result.points[0][0]).toDateString();
      result.crossDate=result.points.some(([t])=>new Date(t).toDateString()!==firstDay);
      trialSerial=result.serial;
      trialResult=result;
      if(!preserve)trialAt=result.points.findIndex(p=>p[3]);
      if(trialAt<0)trialAt=result.points.length-1;
      $('#useTrial').disabled=false;
      $('#trialRead').innerHTML='<strong>触发 '+result.opens+' 次　解除 '+result.closes+' 次</strong>'+
        '<div class="trial-legend"><span>触发 '+esc(rule.threshold)+'</span><span>解除 '+esc(rule.release)+'</span><span>触发计时</span></div>';
      const stamps=total?(result.byOrder?'按采样顺序':clock(result.points[0][0],result.crossDate)+' — '+clock(result.points.at(-1)[0],result.crossDate)):'等待本机采样';
      const message=!total?'还没有记录。等几秒再点「重新取样」。':!result.applicable?'这段时间未进入所选活动场景。':
        !result.valid?(rule.metric==='cpuTemp'?'这段时间没有可信的 CPU 封装温度。':'这段时间没有可用于该规则的独立读数。'):
        result.atEnd?'到最后一次采样时仍未解除。':!result.opens?
          '连续满足触发条件最长 '+num(result.longest/1000,2)+' 秒，要求 '+rule.seconds+' 秒。':'到这段记录结束时，规则已解除。';
      const jumps=result.points.flatMap((p,i)=>p[3]||p[4]?['<button data-hit="'+i+'" class="'+(p[4]?'end':'start')+
        '" aria-label="'+(p[4]?'解除':'触发')+' '+preciseClock(p[0])+'，第 '+(i+1)+' 次">'+clock(p[0])+'</button>']:[]);
      $('#trialSummary').innerHTML='<div>'+esc(stamps)+'　有效 '+result.valid+' / '+total+' 次　'+esc(message)+'</div>'+
        (jumps.length?'<div class="trial-jump" role="group" aria-label="定位每次触发和解除的时刻">'+jumps.join('')+'</div>':'')+
        '<p>试算从未触发状态开始。'+(total>result.applicable?'不适用 '+(total-result.applicable)+' 次。':'')+
        (result.missing?'缺测 '+result.missing+' 次。':'')+(result.repeats?'重复读数 '+result.repeats+' 次，不推进计时。':'')+
        (result.skipped?'有 '+result.skipped+' 处漏采，已重新计时。':'')+
        (result.inhibited?'只读保护期间有 '+result.inhibited+' 次采样按模拟计时，切换时重新计时。':'')+
        '锁屏、空闲或离开所选场景会中止计时。实际让路和温控另有保护条件。</p>';
      $('#trialSummary').hidden=false;
      trialCanvas.hidden=trialSamples.hidden=!total;
      trialCanvas.removeAttribute('aria-disabled');
      trialCanvas.setAttribute('aria-valuemax',String(total||1));
      $('#trialOrder').hidden=!result.byOrder;
      $('#trialCursor').textContent='';
      paintTrial();
      showTrialRows();
    }catch(e){
      if(trialRevision===version&&trialDialog.open)resetTrialView(e.message);
    }finally{
      if(trialRevision===version){
        releaseTrialHeight();
        trialDialog.setAttribute('aria-busy','false');
      }
    }
  },immediate?0:170);
}
function paintTrial(){
  if(!trialDialog.open||!trialResult?.points.length||trialDialog.getAttribute('aria-busy')==='true'&&$('#useTrial').disabled)return;
  const rows=trialResult.points,r=trialDraft;
  const [t,v,,,closed]=rows[trialAt];
  if(!trialDrag){
    const read='第 '+(trialAt+1)+' / '+rows.length+' 次　'+preciseClock(t,trialResult.crossDate)+'　'+
      ruleNames[r.metric]+'　'+trialValue(r.metric,v,true)+'　'+trialStage(rows[trialAt]);
    if($('#trialCursor').textContent!==read){
      $('#trialCursor').textContent=read;
      trialCanvas.setAttribute('aria-valuenow',String(trialAt+1));
      trialCanvas.setAttribute('aria-valuetext',read);
    }
    const old=$('#trialSummary [aria-current]'),at=$('#trialSummary [data-hit="'+trialAt+'"]');
    if(old!==at){old?.removeAttribute('aria-current');at?.setAttribute('aria-current','true')}
    if(trialSamples.open){
      const marked=$('#trialTable [aria-current]'),current=$('#trialTable [data-position="'+trialAt+'"]')?.closest('tr');
      if(marked!==current){marked?.removeAttribute('aria-current');current?.setAttribute('aria-current','true')}
    }
  }
  const cv=trialCanvas,w=cv.clientWidth,h=cv.clientHeight;
  if(w<75||h<50)return;
  const c=fitCanvas(cv,w,h,Math.min(3,devicePixelRatio||1));
  let min=Math.min(r.threshold,r.release),max=Math.max(r.threshold,r.release);
  for(const p of rows)if(finite(p[1])){min=Math.min(min,p[1]);max=Math.max(max,p[1])}
  const padding=Math.max((max-min)*.1,.005);
  min=Math.max(0,min-padding);max+=padding;
  if(trialDrag){min=trialDrag.min;max=trialDrag.max}
  const left=8,right=w-(w>460?65:40),bottom=h-33,top=9;
  const start=rows[0][0],duration=Math.max(1000,rows.at(-1)[0]-start);
  // Wall-clock corrections never change rule order or timing. Keep every
  // point reachable and label an index axis if timestamps cease to increase.
  const byOrder=trialResult.byOrder;
  const x=i=>left+(right-left)*(byOrder?i/(rows.length-1):(rows[i][0]-start)/duration);
  const y=v=>bottom-(bottom-top)*(v-min)/(max-min);
  trialPlot={x,rows,min,max,y,top,bottom,right,handles:{}};
  c.fillStyle=css('screen');c.fillRect(0,0,w,h);
  c.globalAlpha=1;c.font='12px '+css('digits');
  if(byOrder){
    const marks=Math.max(1,Math.min(rows.length-1,Math.floor((right-left)/75)));
    c.save();c.textBaseline='middle';
    for(let j=0;j<=marks;j++){
      const index=Math.round((rows.length-1)*j/marks),px=x(index);
      c.fillStyle=css('grid');c.fillRect(px,top,1,bottom-top);
      c.fillStyle=css('sub');c.textAlign=j===0?'left':j===marks?'right':'center';
      c.fillText('#'+(index+1),px,h-10);
    }
    c.restore();
  }else ruler(c,left,right,start,start+duration,top,bottom,h-10,css('sub'),css('grid'));
  c.textBaseline='middle';
  for(const [v,col,style] of [[r.threshold,css('trace1'),[]],[r.release,css('trace2'),[5,3]]]){
    c.strokeStyle=col;c.lineWidth=1.4;c.setLineDash(style);
    c.beginPath();c.moveTo(left,y(v));c.lineTo(right,y(v));c.stroke();
    c.fillStyle=col;
    const close=Math.abs(y(r.threshold)-y(r.release))<17;
    const pos=close?(y(r.threshold)+y(r.release))/2+(v>Math.min(r.threshold,r.release)?-8:8):y(v);
    const labelY=Math.max(8,pos);
    trialPlot.handles[v===r.threshold?'threshold':'release']=labelY;
    c.fillText(String(v),right+7,labelY,w-right-9);
  }
  c.setLineDash([]);const path=new Path2D();let has=false;
  for(let i=0;i<rows.length;i++){
    const [t,v,phase,hit,ended]=rows[i],px=x(i);
    if(phase>1&&!trialDrag){
      c.fillStyle=phase===2?css('trace4'):phase===4?css('trace2'):css('trace1');
      const step=x(Math.min(rows.length-1,i+1))-px;
      c.fillRect(px,bottom+4,Math.min(Math.max(1,step),byOrder?6:Math.max(2,(right-left)*1800/duration)),hit?7:4);
    }
    if(!finite(v)){has=false;continue}
    const py=y(v);
    if(has&&!rows[i][5]&&t>rows[i-1][0]&&t-rows[i-1][0]<=3500)path.lineTo(px,py);
    else path.moveTo(px-.5,py);
    path.lineTo(px,py);has=true;

  }
  c.strokeStyle=css('ink');c.lineWidth=1.5;c.stroke(path);
  for(let i=0;i<rows.length;i++){
    const p=rows[i];
    if(trialDrag||!p[3]&&!p[4])continue;
    c.fillStyle=p[4]?css('screen'):css('trace1');c.strokeStyle=p[4]?css('trace2'):css('trace1');c.lineWidth=1.8;
    c.beginPath();c.arc(x(i),finite(p[1])?y(p[1]):bottom+5,p[4]?3.4:3,0,Math.PI*2);c.fill();c.stroke();
  }
  if(trialDrag){
    const key=trialDrag.key,v=trialDraft[key];
    $('#trialCursor').textContent=(key==='threshold'?'触发':'解除')+'　'+trialValue(r.metric,v)+'　松开后重新试算，Esc 取消';
    return;
  }
  c.fillStyle=css('pointer');c.fillRect(x(trialAt)-.5,2,1,h-23);
  if(finite(v)){
    c.strokeStyle=closed?css('trace2'):css('pointer');c.lineWidth=2;
    c.beginPath();c.arc(x(trialAt),y(v),6,0,Math.PI*2);c.stroke();
  }
}
$('#trialFields').addEventListener('input',e=>{
  const el=e.target,k=el.dataset.param;
  if(!k||!trialDraft)return;
  if(trialDrag)finishTrialDrag(false);
  trialDraft[k]=el.type==='number'?Number(el.value):el.value;
  if(k==='metric'){
    const [,threshold,release]=thresholds[el.value];
    Object.assign(trialDraft,{threshold,release});
    if(trialIndex<0)trialDraft.id=freshRule(el.value).id;
    trialFields();$('#trialFields [data-param="metric"]').focus();
  }
  evaluateTrial(false);
});
$('#refreshTrial').onclick=()=>{trialSerial=0;evaluateTrial(true)};
$('#useTrial').onclick=()=>{
  if(saving||trialDrag||!trialResult||!trialDraft||trialDialog.getAttribute('aria-busy')==='true')return;
  if(trialDry!==config.brain.dryRun||trialSource!==JSON.stringify(config.brain.rules)||!$('#conflict').hidden){
    toast('配置刚有变化，请关闭后重新试算。');
    $('#trialRead').textContent='配置刚有变化，请关闭后重新试算。';return;
  }
  const index=trialIndex<0?config.brain.rules.length:trialIndex;
  config.brain.rules[index]=structuredClone(trialDraft);
  trialDialog.close();
  rules();mark();
  const row=$$('.flow')[index];
  row?.scrollIntoView({block:'center'});
  row?.querySelector('[data-path$=".id"]')?.focus({preventScroll:true});
  toast('条件已写入草稿。核对后再应用。');
};
function nearThreshold(left,top){
  const position=k=>left>trialPlot.right?trialPlot.handles[k]:trialPlot.y(trialDraft[k]);
  const a=Math.abs(top-position('threshold')),b=Math.abs(top-position('release'));
  return Math.min(a,b)>8?'':a<=b?'threshold':'release';
}
function trialPointAt(x){
  let k=0;
  for(let i=1;i<trialPlot.rows.length;i++)if(Math.abs(trialPlot.x(i)-x)<Math.abs(trialPlot.x(k)-x))k=i;
  if(k!==trialAt){trialAt=k;paintTrial()}
}
trialCanvas.onpointerdown=e=>{
  if(!e.isPrimary||e.button!==0||trialDrag||!trialPlot||!trialResult||trialDialog.getAttribute('aria-busy')==='true')return;
  const box=trialCanvas.getBoundingClientRect();
  const key=nearThreshold(e.clientX-box.left,e.clientY-box.top);
  e.preventDefault();
  trialCanvas.focus({preventScroll:true});
  if(!key){trialPointAt(e.clientX-box.left);return}
  trialCanvas.setPointerCapture(e.pointerId);
  const {min,max,bottom,top}=trialPlot;
  trialDrag={key,id:e.pointerId,at:e.clientY,value:trialDraft[key],min,max,range:bottom-top};
  trialDialog.classList.add('adjusting');
  $('#useTrial').disabled=$('#refreshTrial').disabled=true;
  paintTrial();
};
trialCanvas.onpointermove=e=>{
  if(!trialPlot||!trialResult||trialDialog.getAttribute('aria-busy')==='true')return;
  const box=trialCanvas.getBoundingClientRect();
  const x=e.clientX-box.left;
  if(trialDrag){
    const {key,id,at,value,min,max,range}=trialDrag;
    if(id!==e.pointerId)return;
    if(Math.abs(e.clientY-at)<1&&trialDraft[key]===value)return;
    const r=trialDraft,other=key==='threshold'?r.release:r.threshold;
    const higher=(key==='threshold')!==['low','forecast'].includes(r.metric);
    const digits=r.metric==='phiStutter'?4:['dpc','workerCores','p50','p95','p99'].includes(r.metric)?2:1;
    const quantum=10**-digits;
    // Dragging one boundary never moves the other. Use an integral tick
    // grid for the pointer, keep manual numeric inputs at their full precision.
    const edge=higher?Math.floor(other/quantum+1e-9)+1:Math.ceil(other/quantum-1e-9)-1;
    const requested=Math.round(Math.max(min,Math.min(max,value+(at-e.clientY)*(max-min)/range))/quantum);
    const tick=higher?Math.max(requested,edge):Math.min(requested,edge);
    const target=Number(Math.max(0,Math.min(metricCeiling[r.metric],tick*quantum)).toFixed(digits));
    if((higher?target<=other:target>=other)||target===r[key])return;
    r[key]=target;
    $('#trialFields [data-param="'+key+'"]').value=target;
    paintTrial();return;
  }
  trialCanvas.style.cursor=nearThreshold(x,e.clientY-box.top)?'ns-resize':'crosshair';
  trialPointAt(x);
};
function finishTrialDrag(keep){
  if(!trialDrag)return;
  const {value,key,id}=trialDrag;
  trialDrag=null;
  if(trialCanvas.hasPointerCapture(id))trialCanvas.releasePointerCapture(id);
  trialDialog.classList.remove('adjusting');
  $('#refreshTrial').disabled=false;
  if(!trialDraft)return;
  if(keep&&trialDraft[key]!==value){evaluateTrial(true);return}
  trialDraft[key]=value;
  $('#trialFields [data-param="'+key+'"]').value=value;
  $('#useTrial').disabled=false;
  paintTrial();
}
trialCanvas.onpointerup=e=>{if(e.pointerId===trialDrag?.id)finishTrialDrag(true)};
trialCanvas.onlostpointercapture=trialCanvas.onpointercancel=e=>{if(e.pointerId===trialDrag?.id)finishTrialDrag(false)};
trialDialog.addEventListener('cancel',e=>{if(trialDrag){e.preventDefault();finishTrialDrag(false)}});
trialCanvas.onkeydown=e=>{
  if(trialDrag){if(e.key==='Escape'){e.preventDefault();finishTrialDrag(false)}return}
  if(!trialResult?.points.length||e.isComposing||e.ctrlKey||e.altKey||e.metaKey)return;
  const last=trialResult.points.length-1;
  const next={ArrowLeft:trialAt-1,ArrowDown:trialAt-1,ArrowRight:trialAt+1,ArrowUp:trialAt+1,
    Home:0,End:last,PageUp:trialAt+10,PageDown:trialAt-10}[e.key];
  if(!Number.isInteger(next))return;
  e.preventDefault();
  if(trialDialog.getAttribute('aria-busy')==='true')return;
  trialAt=Math.max(0,Math.min(last,next));
  paintTrial();
};
$('#trialSummary').onclick=$('#trialTable').onclick=e=>{
  if(trialDrag||!trialResult||trialDialog.getAttribute('aria-busy')==='true')return;
  const b=e.target.closest('[data-hit],[data-position]');
  if(!b)return;
  trialAt=Number(b.dataset.hit??b.dataset.position);
  paintTrial();trialCanvas.focus({preventScroll:true});
  $('.trial-view').scrollIntoView({block:'nearest'});
};
trialDialog.onclose=()=>{
  if(trialDialog.open)return;
  releaseTrialHeight();
  finishTrialDrag(false);trialRevision++;clearTimeout(trialTimer);trialDraft=trialResult=trialPlot=null;
  trialSamples.open=false;trialRows.clear();
};
new ResizeObserver(paintTrial).observe($('#trialChart'));

