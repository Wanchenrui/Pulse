"use strict";
const groups={
  负载:['cpu','gpu','memory','commit'],
  温度:['cpuTemp','gpuTemp','vramTemp','disk1Temp','disk2Temp'],
  流畅度:['fps','low','p99','spikes','mediaFps','mediaP99'],
  网络:['down','up','ping','proxyPing'],
  磁盘:['disk1Read','disk1Write','disk2Read','disk2Write'],
  计算:['pCore','eCore','workerCores','dpc'],
  影音:['mediaFps','mediaP99','nvDec','nvEnc','down','fps','p99']
};
const domains=['处理器与计算','显卡与显存','内存与内核','帧率与卡顿','存储设备','网络与代理','音频与无线'];
const metricIds=[
  ['cpu','cpuTemp','pCore','eCore','cpuMHz','cpuPower','dpc','topCpu','workers','workerCores','workerMiB'],
  ['gpu','gpuTemp','gpuMHz','memMHz','vram','vramTemp','gpuPower','fan','fanRpm','nvEnc','nvDec'],
  ['memory','available','commit','pool','forecast'],
  ['fps','desktop','hz','low','p50','p95','p99','spikes','mediaFps','mediaP99'],
  ['disk1Temp','disk2Temp','disk1Read','disk1Write','disk2Read','disk2Write','disk1Ms','disk2Ms','disk1Queue','disk2Queue','disk1Ops','disk2Ops','disk1Life','disk2Life'],
  ['down','up','tun','tunUp','ping','jitter','loss','proxyPing','proxyJitter','proxyLoss'],
  ['audio','mic','battery']
];
const muted=new Set();
const keys=()=>Object.values(groups)[group].filter(includeMetric);
const frameNote='播放指标只统计播放应用的提交帧。视频原片帧率和最终显示帧率可能不同。';
const selectedPoint=()=>paused?Math.min(series.time.length-1,archive?.index??pin??series.time.length-1):-1;
const sampleAt=(index,id)=>series[id]?.[index];
const activeSample=()=>paused?selectedPoint():series.time.length-1;
const stepMs=()=>archive?.game?(archive.logged?5000:1000):archive?10000:range==='slow'?5000:1000;
const digits=id=>['p99','mediaP99','dpc','workerCores','disk1Ms','disk2Ms'].includes(id)?2:id==='spikes'&&stepMs()===1000?0:1;
const format=(id,value)=>!finite(value)?'—':num(value,digits(id))+' '+unit(id);
let markX=null, drawRequest=0, geometry=null, chartSignature='', eventsSig='', tooltipSample=-1;
function nearest(time){
  const ts=series.time;
  if(!ts.length)return -1;
  let k=0;
  for(let i=1;i<ts.length;i++)if(Math.abs(ts[i]-time)<Math.abs(ts[k]-time))k=i;
  return k;
}
function selectPoint(i){
  if(!series.time.length)return;
  if(!paused&&!archive)series=structuredClone(model.series);
  paused=true;
  pin=Math.max(0,Math.min(series.time.length-1,i));
  if(archive)archive.index=pin;
  markX=null;
  draw();
}
function pause(enable){
  if(enable){selectPoint(series.time.length-1);return}
  archive=null;pin=null;markX=null;paused=false;
  series=model.series;
  draw();
}
function changeGroup(i){
  group=i;
  muted.clear();
  domain=[0,0,3,5,4,0,1][i];
  $('#domain').value=domain;
  segment($('#groups'),Object.keys(groups),i,'data-group');
  markX=null;
  draw();
}
function css(name){return getComputedStyle(document.documentElement).getPropertyValue('--'+name).trim()}
function chartColors(){return [css('accent'),css('rail'),css('purple'),css('gold'),css('rose'),css('aqua'),css('lime')]}
function axisMax(id){
  const maximum=k=>Math.max(0,...(series[k]||[]).filter(finite));
  const v=['fps','low'].includes(id)?Math.max(maximum('fps'),maximum('low')):maximum(id);
  if(unit(id)==='%'&&id!=='dpc'||unit(id)==='°C')return Math.max(100,Math.ceil(v/10)*10);
  if(id==='spikes')return Math.max(1,Math.ceil(v));
  if(v<=0)return 1;
  const scale=10**Math.floor(Math.log10(v));
  return Math.ceil(v*1.05/scale*4)*scale/4;
}
function laneColor(c,base,alpha){
  c.strokeStyle=base;
  c.globalAlpha=alpha;
}
function fitCanvas(canvas,w,h,ratio){
  const width=Math.round(w*ratio),height=Math.round(h*ratio);
  if(canvas.width!==width)canvas.width=width;
  if(canvas.height!==height)canvas.height=height;
  const c=canvas.getContext('2d');
  c.setTransform(width/w,0,0,height/h,0,0);
  c.clearRect(0,0,w,h);
  return c;
}
function plotLines(canvas,w,h,ratio){
  const c=fitCanvas(canvas,w,h,ratio);
  const ids=keys(), times=series.time;
  const lane=(h-28)/ids.length, maxes=ids.map(axisMax);
  const colors=chartColors(), ink=css('secondary'), grid=css('line');
  const end=times.at(-1)||Date.now();
  const start=end-Math.max((times.length?end-times[0]:0),5*stepMs());
  const left=6,right=w-(w<360?36:48),x=t=>left+(t-start)/(end-start)*(right-left);
  const y=(j,v)=>(j+1)*lane-11-(lane-22)*Math.max(0,Math.min(v/maxes[j],1));
  const axisFont=(w<360?11:12)+'px "Segoe UI", "Microsoft YaHei UI", sans-serif';
  c.font=axisFont;
  c.lineWidth=1;c.fillStyle=ink;c.textBaseline='middle';
  const ticks=Math.max(1,Math.min(Math.floor((right-left)/99),6));
  for(let i=0;i<=ticks;i++){
    const X=left+(right-left)*i/ticks;
    laneColor(c,grid,i===ticks?1:.7);
    c.beginPath();c.moveTo(X,.5);c.lineTo(X,h-28);c.stroke();
    c.textAlign=i===0?'left':i===ticks?'right':'center';
    c.globalAlpha=1;
    c.fillText(clock(start+(end-start)*i/ticks),X,h-9);
  }
  const nice=v=>v>=10000?num(v/1000,1)+'k':num(v,v<1?3:1);
  ids.forEach((id,j)=>{
    const max=maxes[j],top=y(j,max),bottom=y(j,0),tone=colors[j];
    c.lineWidth=1;
    c.globalAlpha=1;c.fillStyle=ink;c.textAlign='right';
    c.fillText(nice(max),w-2,top+2);
    c.fillText('0',w-2,bottom-1);
    laneColor(c,grid,.65);
    c.beginPath();c.moveTo(left,bottom);c.lineTo(right,bottom);c.stroke();
    c.setLineDash([2,4]);
    c.beginPath();c.moveTo(left,y(j,max/2));c.lineTo(right,y(j,max/2));c.stroke();c.setLineDash([]);
    const values=series[id]||[];
    if(muted.has(id)||!values.some(finite)){
      c.globalAlpha=1;
      c.font='12px "Microsoft YaHei UI"';
      c.textAlign='left';c.fillStyle=ink;
      c.fillText(muted.has(id)?'已隐藏':id.startsWith('media')?'暂无播放提交样本':model.frameFields.includes(id)?'暂无前台呈帧样本':id==='cpuTemp'?'未获得可信温度':'暂无读数',left+10,(top+bottom)/2);
      c.font=axisFont;
      return;
    }
    const fill=c.createLinearGradient(0,top,0,bottom);
    fill.addColorStop(0,tone+'48');fill.addColorStop(1,tone+'04');
    c.globalAlpha=1;
    // Exact samples and open gaps. Never infer an interpolated peak, even
    // in a sparse 5-second timeline or a recording split by application focus.
    c.lineJoin='round';c.lineCap='round';c.lineWidth=1.65;c.strokeStyle=tone;
    const line=new Path2D(),area=new Path2D();
    let open=false,prev=-1;
    const endRun=()=>{
      if(open){area.lineTo(x(times[prev]),bottom);area.closePath();open=false}
    };
    for(let i=0;i<times.length;i++){
      const v=values[i];
      if(!finite(v)){endRun();continue}
      if(open&&(times[i]-times[prev]>stepMs()*1.85||times[i]<=times[prev]))endRun();
      const px=x(times[i]),py=y(j,v);
      if(!open){
        line.moveTo(px-.3,py);area.moveTo(px,bottom);open=true;
      }
      line.lineTo(px,py);area.lineTo(px,py);prev=i;
    }
    endRun();c.fillStyle=fill;c.fill(area);c.stroke(line);
    if(finite(values.at(-1))){
      const px=x(times.at(-1)),py=y(j,values.at(-1));
      c.beginPath();c.arc(px,py,5,0,Math.PI*2);c.fillStyle=tone+'25';c.fill();
      c.beginPath();c.arc(px,py,2.7,0,Math.PI*2);c.fillStyle=tone;c.fill();
    }
  });
  c.globalAlpha=1;
  return {w,h,left,right,start,end,x,y,colors,lane,ids};
}
function selectedAt(px){
  if(!geometry)return -1;
  const {left,right,start,end}=geometry;
  const pos=Math.max(0,Math.min((px-left)/(right-left),1));
  return nearest(start+pos*(end-start));
}
function crosshair(c,g,index){
  const t=series.time[index];
  if(!finite(t))return;
  const pos=g.x(t);
  c.lineWidth=1;c.strokeStyle=css('secondary');
  c.setLineDash([3,3]);c.beginPath();c.moveTo(pos,0);c.lineTo(pos,g.h-28);c.stroke();c.setLineDash([]);
  for(const [i,id] of g.ids.entries()){
    const v=sampleAt(index,id);
    if(muted.has(id)||!finite(v))continue;
    c.fillStyle=g.colors[i];c.strokeStyle=css('base');c.lineWidth=1.5;
    c.beginPath();c.arc(pos,g.y(i,v),4,0,Math.PI*2);c.fill();c.stroke();
  }
}
function overlay(){
  drawRequest=0;
  if(tab!==0||!geometry)return;
  const g=geometry, canvas=$('#cursor'),tip=$('#tip');
  const c=canvas.getContext('2d');
  const hover=markX!==null&&series.time.length, i=hover?selectedAt(markX):selectedPoint();
  if(tooltipSample===i&&tip.hidden===!hover)return;
  tooltipSample=i;
  c.clearRect(0,0,g.w,g.h);
  crosshair(c,g,i);
  tip.hidden=!hover;
  if(!hover)return;
  tip.innerHTML='<time>'+esc(clock(series.time[i],true))+'</time>'+g.ids.map((id,k)=>muted.has(id)?'':
    '<div><span style="color:'+g.colors[k]+'">'+esc(label(id))+'</span><b>'+esc(format(id,sampleAt(i,id)))+'</b></div>').join('');
  const px=g.x(series.time[i]),width=tip.offsetWidth;
  tip.style.left=Math.max(0,Math.min(g.w-width,px+width+14>g.w?px-width-10:px+10))+'px';
  tip.style.top=Math.max(4,(g.h-tip.offsetHeight)/2)+'px';
}
function queueOverlay(){
  if(!drawRequest)drawRequest=requestAnimationFrame(overlay);
}
function chart(force=false){
  if(!series||tab!==0)return;
  const canvas=$('#chart'),w=canvas.clientWidth,h=canvas.clientHeight;
  if(w<60||h<40)return;
  const ratio=Math.min(devicePixelRatio||1,3);
  const signature=[w,h,ratio,group,range,...muted,series.time[0],series.time.at(-1),series.time.length,
    model.frameTail,model.mediaTail,keys().join(','),archive?.stamp||archive?.game||'',document.documentElement.dataset.theme].join('|');
  if(force||chartSignature!==signature){
    chartSignature=signature;
    geometry=plotLines(canvas,w,h,ratio);
    fitCanvas($('#cursor'),w,h,ratio);
  }
  tooltipSample=-2;
  queueOverlay();
}
function downloadCanvas(canvas,file){
  canvas.toBlob(blob=>{
    if(!blob)return toast('无法导出图片');
    const url=URL.createObjectURL(blob),a=document.createElement('a');
    a.download=file;a.href=url;a.click();
    setTimeout(()=>URL.revokeObjectURL(url),15000);
  },'image/png');
}
function saveChart(){
  const index=activeSample(), stamp=series.time[index];
  if(!stamp)return toast('当前没有可导出的采样');
  const plot=document.createElement('canvas'), result=document.createElement('canvas');
  const w=1000,h=keys().length*86+28;
  const g=plotLines(plot,w-204,h,2);
  crosshair(plot.getContext('2d'),g,index);
  const c=fitCanvas(result,w,h+168,2);
  c.fillStyle=css('base');c.fillRect(0,0,w,h+168);
  c.fillStyle=css('accent');c.font='600 22px "Segoe UI", "Microsoft YaHei UI"';
  const title=archive?.game?'游戏回放':archive?'系统事件':paused?'暂停查看':'实时诊断';
  c.fillText('Pulse 4    /    '+title+'    /    '+Object.keys(groups)[group],28,42);
  c.textAlign='right';c.fillStyle=css('secondary');c.font='16px "Segoe UI"';
  c.fillText(new Date(stamp).toLocaleString('zh-CN',{hour12:false}),w-30,42);
  c.textAlign='left';
  g.ids.forEach((id,j)=>{
    c.fillStyle=g.colors[j];c.font='14px "Microsoft YaHei UI"';
    c.fillText(label(id),28,j*g.lane+98);
    c.fillStyle=css('primary');c.font='600 20px "Segoe UI", "Microsoft YaHei UI"';
    c.fillText(muted.has(id)?'已隐藏':format(id,sampleAt(index,id)),28,j*g.lane+128);
  });
  c.drawImage(plot,167,65,w-204,h);
  c.fillStyle=css('secondary');c.font='14px "Microsoft YaHei UI"';
  c.fillText($('#caption').textContent,28,h+104);
  c.fillText((group===2||group===6?frameNote+' ':'')+'各行使用独立纵轴，缺测时保留空白。'+(model.testing?' 此图来自验证会话。':''),28,h+134);
  downloadCanvas(result,'Pulse-'+Object.keys(groups)[group]+'-'+stamp+'.png');
}

function renderDetails(){
  const s=model.sample,a=aetherOf(),hist=$('#hist');
  hist.hidden=true;
  if(paused&&selectedPoint()>=0){
    const index=selectedPoint();
    $('#detailTitle').textContent='所选采样 · '+clock(series.time[index]);
    const power=series.gpuPowerStamp?.[index];
    const note=domain===1&&power>0?'功耗采集于 '+clock(power)+'.'+String(power%1000).padStart(3,'0')+'。 ':'';
    $('#detail').innerHTML=panel(metricIds[domain].filter(includeMetric).map(k=>{
      const v=sampleAt(index,k);
      const value=k==='mic'&&v===1?'静音':k==='mic'&&v===0?'未静音':format(k,v);
      return [label(k),value];
    }),note+'横线表示所选时刻没有可用记录。');
    return;
  }
  $('#detailTitle').textContent='当前指标明细';
  const m=(k,u=unit(k),n=1)=>finite(s[k])?num(s[k],n)+(u?' '+u:''):'—';
  const pair=(k,j,u)=>[num(s[k]),num(s[j])].join(' / ')+' '+u;
  const listed=ids=>ids.map(k=>[label(k),m(k)]);
  const notes=(...text)=>text.filter(Boolean).join('\n');
  let rows, note;
  switch(domain){
    case 0:
      rows=[['CPU 负载',m('cpu')],['封装温度',m('cpuTemp')],['性能核',m('pCore')],['能效核',m('eCore')],
        ['最高频率',m('cpuMHz','MHz',0)],['封装功耗',m('cpuPower')],['DPC 占用',m('dpc','%',2)],
        ['后台最高',(s.topCpu||'—')+' '+m('topCpuPct','%')],['计算进程',m('workers')],['合计负载',m('workerCores','核',2)],
        ['合计内存',m('workerMiB','MiB',0)],['P / E 频限',a.pCoreCapMHz||a.eCoreCapMHz?(a.pCoreCapMHz||'—')+' / '+(a.eCoreCapMHz||'—')+' MHz':'未限制']];
      note=notes([s.cpuSource,s.cpuClockSource].filter(Boolean).join(' · '),!s.cpuStamp?'当前无可信封装温度，温控只观察。':'');
      break;
    case 1:
      rows=[['GPU 负载',m('gpu')],['核心温度',m('gpuTemp')],['核心频率',m('gpuMHz')],['显存频率',m('memMHz')],
        ['显存占用',pair('vramUsed','vramTotal','GiB')],['显存结温',m('vramTemp')],['功耗',m('gpuPower')],
        ['风扇',m('fan')+' · '+m('fanRpm')],['视频编码',m('nvEnc')],['视频解码',m('nvDec')],
        ['播放提交',m('mediaFps')],['播放 P99',m('mediaP99','ms',2)],
        ['解码进程',s.activityReady?s.decodeProcessCount:'—'],['热降频',s.gpuThrottled?'已检测到':'未检测到']];
      note=notes([s.gpuSource,s.gpuActivitySource].filter(Boolean).join(' · '),
        s.gpuPowerAgeMs>=0?'功耗采集时间比本轮采样早约 '+s.gpuPowerAgeMs+' ms。':'',
        s.gpuLimit?'时钟限制 '+s.gpuLimit+(finite(s.gpuLimitMask)?' · 0x'+s.gpuLimitMask.toString(16):''):'',
        s.vramTop?'显存首位 '+s.vramTop:'',s.videoEvidence);
      break;
    case 2:
      rows=[['物理内存',m('memory')],['可用 / 总量',pair('available','total','GiB')],['提交比例',m('commit')],
        ['已提交 / 上限',pair('committed','limit','GiB')],['非分页池',m('pool')],
        ['提交速率',finite(a.commitVelocity)?num(a.commitVelocity,3)+' %/s':'—'],
        ['预计至 95%',m('forecast')],['内存优先级调整',a.shieldedCount+' 项']];
      note=s.growthTop||'只有在提交量较高且持续增长时才显示预测。';
      break;
    case 3:
      rows=[['前台来源',s.frameSource||'—'],['显示器刷新率',m('hz')],['前台提交',m('fps')],['桌面合成',m('desktop')],
        ['1% Low',m('low')],['P50 / P95',num(a.p50,2)+' / '+num(a.p95,2)+' ms'],['前台 P99',m('p99','ms',2)],
        ['播放提交',m('mediaFps')],['播放 P99',m('mediaP99','ms',2)],
        ['卡顿程度',s.frameCount>=10?num(a.phiStutter,3):'—'],['帧间隔样本',s.frameCount],['微卡顿',s.frameCount>=10?s.spikes+' 次':'—'],
        ['加载判定',a.isLoadingScreen?'可能在加载':'未检测到'],['样本质量',evidenceNames[a.evidence]||a.evidence]];
      note=notes([s.backend,s.videoEvidence,s.mediaPresenterPid>0?'播放提交进程 PID '+s.mediaPresenterPid:''].filter(Boolean).join(' · '),
        frameNote+'前台与播放独立统计。1% Low 需要至少 100 个有效帧间隔。');
      hist.hidden=false;
      if(!s.bins?.length||s.frameCount<10)hist.innerHTML='<p class="text">等待连续的应用帧间隔样本。</p>';
      else{
        const max=Math.max(...s.bins,1);
        hist.innerHTML='<h3>帧间隔分布 · 毫秒</h3><div class="bars">'+s.bins.map((v,i)=>
          '<div>'+esc(v)+'<i style="height:'+Math.round(48*v/max)+'px"></i>'+['≤4.2','≤6.95','≤8.34','≤12','≤16.67','≤33.34','更慢'][i]+'</div>').join('')+'</div>';
      }
      break;
    case 4:
      rows=[1,2].filter(diskPresent).flatMap(i=>{
        const k='disk'+i,d=diskName(i);
        return [[d+' 温度',m(k+'Temp')],[d+' 探头 2 / 3',pair(k+'Probe2',k+'Probe3','°C')],
          [d+' 读 / 写',pair(k+'Read',k+'Write','MiB/s')],[d+' 响应',m(k+'Ms','ms',2)],[d+' 队列',m(k+'Queue','',2)],
          [d+' IOPS',m(k+'Ops','')],[d+' 剩余寿命',m(k+'Life')],[d+' 警告掩码',finite(s[k+'Mask'])?'0x'+s[k+'Mask'].toString(16):'—']];
      });
      note=notes(s.diskSource,s.disk1Name,diskPresent(2)&&s.disk2Name)||'暂未获取磁盘读数。';
      break;
    case 5:
      rows=[...listed(['down','up']),['虚拟下行',m('tunDown','KiB/s')],['虚拟上行',m('tunUp')],...listed(['ping','proxyPing']),
        ['A 抖动 / 丢失',m('jitter')+' / '+m('loss')],['B 抖动 / 丢失',m('proxyJitter')+' / '+m('proxyLoss')]];
      note=notes(s.tun||'未检测到虚拟链路',s.pingSource||'网络探测默认关闭，可在悬浮条页面配置。',s.netSource,s.netTop);
      break;
    case 6:
      rows=[['输出音量',m('volume','%')],['输出静音',s.audioMuted===1?'是':s.audioMuted===0?'否':'未知'],
        ['麦克风',s.micMuted===1?'静音':s.micMuted===0?'未静音':'未知'],['输出峰值',m('audioPeak','%')],['设备电量',m('battery')],
        ['充电',s.charging?'充电中':'—'],['活跃音频会话',s.activityReady?s.audioSessionCount:'—'],
        ['音频中断 · 累计',s.audioEventsAvailable?s.audioGlitches+' 次':'未采集']];
      note=notes(s.audio||'暂未获取默认输出设备',s.wireless,'麦克风显示默认输入设备的静音状态，应用内状态可能不同。');
      break;
  }
  $('#detail').innerHTML=panel(rows,note);
}
function eventName(e){
  if(e.source?.includes('WHEA'))return e.id===17?'PCIe 已纠正错误':'硬件事件';
  return ({41:'异常关机',6008:'异常关机',1001:'系统错误报告',4101:'显示驱动恢复',2004:'资源耗尽'})[e.id]||'存储事件';
}
function eventList(){
  const events=model.events||[],sig=(events[0]?.record||0)+'-'+events.length;
  if(eventsSig===sig)return;
  eventsSig=sig;
  $('#events').innerHTML=events.map((e,i)=>{
    const extra=e.device?'设备 '+e.device+' · PCI '+e.bus+' · 状态 '+e.status+'\n下挂设备 '+(e.children||'未知')+'。仅凭根端口记录无法定位故障部件。':'';
    return '<button class="event" data-event="'+i+'" title="回看事件前后记录"><span><strong>'+esc(eventName(e))+'</strong><time>'+
      clock(e.time,true)+'</time></span><small>'+esc(e.source)+' · '+esc(e.id)+(e.stopCode?' · '+esc(e.stopCode):'')+
      '</small>'+(extra?'<small>'+esc(extra)+'</small>':'')+'<i>'+icon('arrow')+'</i></button>';
  }).join('')||'<div class="empty">'+icon('activity',28)+'<p>近期未读取到相关系统事件</p></div>';
}
function coreChart(){
  const a=model.aether,s=model.sample;
  const names=a.classes||[], counts=a.loads||[];
  if(!a.hasFast||!counts.length){$('#cores').innerHTML='<p class="small">正在读取处理器负载</p>';return}
  const classes=[...new Set(names)].sort((a,b)=>b-a);
  const rows=classes.map((value,j)=>{
    const ids=names.flatMap((v,i)=>v===value?[i]:[]);
    const mode=classes.length===1?'CPU':j===0?'P 核':j===classes.length-1?'E 核':'核心';
    const load=classes.length===1?s.cpu:j===0?s.pCore:j===classes.length-1?s.eCore:null;
    return '<div class="core-row"><span>'+mode+'</span><div class="heat" aria-label="'+mode+'逻辑处理器">'+ids.map(i=>{
      const v=counts[i],parked=a.parked?.[i]===1;
      const alpha=parked?.07:finite(v)?.14+.86*Math.min(1,v/100):.07;
      return '<i style="opacity:'+alpha.toFixed(2)+'" title="CPU '+i+' · '+(parked?'已停放':num(v)+'%')+'"></i>';
    }).join('')+'</div><strong>'+num(load,0)+(finite(load)?'%':'')+'</strong></div>';
  });
  $('#cores').innerHTML=rows.join('');
}
function liveHeading(){
  const s=model.sample,a=aetherOf();
  $('#scene').textContent=s.sceneName||scenes[s.scene]||'识别中';
  const hud=({avoiding:'悬浮条已避让',peek:'临时查看中',hidden:'悬浮条已隐藏',
    visible:s.overlayProtected?'悬浮条可见':''})[model.overlayState];
  $('#profileName').textContent=(saved.profiles[model.page]?.name||'')+'布局'+(hud?' · '+hud:'');
  const warn=s.severity>0||s.brainAlert>0;
  $('#health').hidden=!warn&&!paused;
  $('#health').classList.toggle('warn',warn);
  $('#health').innerHTML=warn?icon('warning')+'<b>'+(paused?'实时 · ':'')+esc(s.severity?s.warning:s.brainStatus)+'</b><span>'+esc(s.severity?s.detail:s.brainDetail)+'</span>':
    paused?icon('inspect')+'<span>正在回看历史数据。右侧调度状态和系统事件保持实时更新。</span>':'';
  $('#authority').textContent=a.paused?'已暂停':authorityNames[a.authority]||a.authority;
  $('#intent').textContent=a.paused?'已暂停让路':s.brainStatus||s.learningStage||'观察中';
  $('#why').textContent=s.learningReason||s.sceneReason||s.brainDetail||'等待有效采样。';
  $('#stage').textContent=saved.brain.learning?'学习 · '+(s.learningStage||'观察中'):'学习已关闭';
  $('#learnedCount').textContent='有效窗口 '+(s.learnedWindows||0)+' · 反馈 '+(s.negativeFeedback||0);
  $('#outcome').textContent=!saved.brain.learning?'不积累行为样本，不升级干预强度。':
    s.learningOutcome||'等待条件稳定的对照数据。';
  $('#playback').hidden=group!==2&&group!==6;
  if(!$('#playback').hidden){
    $('#mediaPid').textContent=s.mediaPresenterPid>0?'播放提交 PID '+s.mediaPresenterPid:'暂无播放提交';
    $('#playEvidence').textContent=s.videoEvidence||(s.videoActive?'检测到视频活动':'等待解码或音频活动。');
    const sessions=s.activityReady?'音频会话 '+s.audioSessionCount:'会话未采集';
    const interruptions=s.audioEventsAvailable?'累计中断 '+s.audioGlitches+' 次':'中断未采集';
    $('#audioStats').textContent=sessions+' · '+interruptions;
  }
  coreChart();
  renderAetherStrip();
  $('#foot').textContent=['本机采样 '+model.tick+' 次','悬浮条工作集 '+num(model.ws/1048576)+' MiB',
    '采样线程均值 '+num(model.cpuMs,2)+' ms','悬浮条第 2 代回收 '+model.gen2+' 次',
    a.osBuild?'Windows '+(a.isWin11?'11':'10')+' · '+a.osBuild:'',model.errorText?'最近异常 '+model.errorText:''].filter(Boolean).join('     /     ');
}
function gameSummary(){
  const times=series.time,index=selectedPoint();
  const stat=(id,kind='max')=>{
    const v=series[id]?.filter(finite).sort((a,b)=>a-b)||[];
    const n=v.length;
    if(!n)return '—';
    const result=kind==='median'?(v[n>>1]+v[(n-1)>>1])/2:kind==='min'?v[0]:v.at(-1);
    return num(result,2)+' '+unit(id);
  };
  const peaks=[];
  times.map((_,i)=>i).filter(i=>finite(series.p99?.[i])).sort((a,b)=>series.p99[b]-series.p99[a]).some(i=>{
    if(peaks.every(k=>Math.abs(times[i]-times[k])>=5000))peaks.push(i);
    return peaks.length===3;
  });
  const buttons=peaks.map(i=>'<button data-peak="'+i+'" class="'+(i===index?'sel':'')+'">'+clock(times[i])+' · '+num(series.p99[i],2)+' ms</button>').join('');
  $('#timestamp').textContent='选中 '+clock(times[index],true);
  $('#caption').textContent=(archive.logged?'本地记录':archive.restored?'最近保存':'内存记录')+' · 约 '+(archive.logged?5:1)+' 秒一个样本 · 共 '+times.length+' 点';
  $('#archiveNote').innerHTML='<div class="row"><h2>游戏回放 · P99 较高的时段</h2><div class="segment">'+buttons+'</div></div>'+
    panel([['帧率中位数',stat('fps','median')],['1% Low 中位数',stat('low','median')],['最高 P99',stat('p99')],['最低 1% Low',stat('low','min')],
      ['所选 CPU / GPU 温度',format('cpuTemp',sampleAt(index,'cpuTemp'))+' / '+format('gpuTemp',sampleAt(index,'gpuTemp'))],
      ['所选 DPC',format('dpc',sampleAt(index,'dpc'))],...[1,2].filter(diskPresent).map(i=>[diskName(i)+' 响应',format('disk'+i+'Ms',sampleAt(index,'disk'+i+'Ms'))])],
    '点击时间对照温度、负载和磁盘。每个样本统计最近一段的提交间隔，窗口会重叠。汇总只反映采样分布，无法确定卡顿原因。');
}
function archiveSummary(){
  const ids=['cpuTemp','gpuTemp','vramTemp','disk1Temp','disk2Temp','dpc','commit'].filter(includeMetric);
  const stats=ids.map(k=>{
    const values=archive.series[k]?.slice(0,60).filter(finite);
    return [label(k),values?.length?format(k,Math.max(...values)):'—'];
  });
  $('#archiveNote').innerHTML='<h2>事件前 10 分钟 · 各项最高采样值</h2>'+panel(stats,
    '每 10 秒保留最后一个可用读数，短时峰值可能没有记录。异常关机事件的写入时刻可能晚于实际故障。');
  $('#timestamp').textContent='事件 '+clock(archive.stamp,true)+' · 选中 '+clock(series.time[selectedPoint()]);
  $('#caption').textContent=archive.source+'记录 · 事前 10 分钟至事后 3 分钟';
}

function draw(){
  if(!model||tab!==0)return;
  const ids=keys(),times=series.time,colors=chartColors();
  liveHeading();
  const tracks=$('#tracks');
  const sig=[group,document.documentElement.dataset.theme,...ids.map(label)].join('|');
  if(ids.every(id=>muted.has(id)))muted.clear();
  if(tracks.dataset.sig!==sig){
    tracks.dataset.sig=sig;
    $('.plot').classList.toggle('extended',ids.length>=6);
    $('.plot').style.setProperty('--rows',ids.length);
    tracks.innerHTML=ids.map((id,i)=>'<button class="track" data-track="'+i+'" style="--tone:'+colors[i]+'"><span>'+esc(label(id))+
      '</span><strong></strong><small>'+esc(unit(id))+'</small></button>').join('');
  }
  $$('.track').forEach((b,i)=>{
    const id=ids[i],disabled=muted.has(id);
    b.classList.toggle('off',disabled);
    b.setAttribute('aria-pressed',String(!disabled));
    b.title=(disabled?'显示':'隐藏')+'这条趋势';
    const v=sampleAt(activeSample(),id);
    const reading=num(v,digits(id));
    b.classList.toggle('compact',reading.length>5||reading.length>3&&unit(id).length>3);
    b.children[1].textContent=reading;
    b.children[2].hidden=!finite(v);
  });
  $('#pause').innerHTML=paused?icon('play')+'继续实时':icon('pause')+'暂停查看';
  $('#pause').disabled=!times.length;
  $('#saveChart').disabled=!times.length;
  $('#timestamp').textContent=times.length?(paused?'选中 ':'采样 ')+clock(times[activeSample()]):'等待采样';
  $('#caption').textContent=paused?'← → 切换采样 · Esc 退出回看':'悬停读数，单击锁定 · '+times.length+' 个采样';
  $('#archiveNote').hidden=!archive;
  if(archive?.game)gameSummary();
  else if(archive)archiveSummary();
  $('#axis').textContent='各行使用独立纵轴，缺测留空。'+(stepMs()===5000&&!archive?'图中每 5 秒取平均值。':'')+
    (group===2||group===6?frameNote:'');
  const scale=$('#scale');
  scale.disabled=!!archive||switching;
  const option=scale.selectedOptions[0];
  if(!option.dataset.base)option.dataset.base=option.text;
  option.text=archive?(archive.game?'游戏 · 约 '+(archive.logged?5:1)+' 秒':'事件 · 10 秒'):option.dataset.base;
  chart();details();eventList();
}
async function replayGame(){
  const run=await api('lastgame');
  if(!run.samples||!run.series?.time?.length)return toast('尚无游戏样本。等待前台游戏连续提交帧后再试。');
  if(tab!==0)return;
  archive=run;series=run.series;
  const i=series.p99?.reduce((best,v,k)=>finite(v)&&(!finite(series.p99[best])||v>series.p99[best])?k:best,0)??0;
  archive.index=pin=i;
  paused=true;
  changeGroup(2);
}
async function replayEvent(index){
  const e=model.events[index];
  if(!e)return;
  if(archive||!series.time.length||e.time<series.time[0]||e.time>series.time.at(-1)){
    const run=await api('replay '+e.record);
    if(!run.samples||!run.series?.time?.length)return toast('事件附近没有保存可用的硬件数据');
    if(tab!==0)return;
    archive=run;series=run.series;archive.index=pin=nearest(e.time);paused=true;
    changeGroup(1);
  }else selectPoint(nearest(e.time));
  $('#scope').scrollIntoView({block:'center'});
}
$('#chart').addEventListener('pointermove',e=>{markX=e.offsetX;queueOverlay()});
$('#chart').addEventListener('pointerleave',()=>{markX=null;queueOverlay()});
$('#chart').addEventListener('click',e=>selectPoint(selectedAt(e.offsetX)));
document.addEventListener('keydown',e=>{
  // Pause, group and event buttons can own focus while a point is pinned.
  if(tab!==0||!model||(!paused&&e.target!==$('#chart'))||e.defaultPrevented||
     e.altKey||e.ctrlKey||e.metaKey||e.isComposing||$('#confirm').open||
     e.target.closest('input,select,textarea,[contenteditable]'))return;
  if(e.key==='Escape'){e.preventDefault();pause(false)}
  if(e.key==='ArrowLeft'||e.key==='ArrowRight'){
    e.preventDefault();selectPoint(activeSample()+(e.key==='ArrowLeft'?-1:1));
  }
});
$('#scale').addEventListener('change',changeScale);
$('#domain').addEventListener('change',e=>{domain=+e.target.value;details()});
$('#live').addEventListener('click',async e=>{
  const b=e.target.closest('button');
  if(!b||!model||b.disabled)return;
  const d=b.dataset;
  try{
    if(d.group!=null)changeGroup(+d.group);
    if(d.track!=null){
      const id=keys()[+d.track];
      if(muted.has(id))muted.delete(id);
      else if(muted.size<keys().length-1)muted.add(id);
      else return toast('请至少保留一条趋势');
      draw();
    }
    if(d.peak!=null&&archive?.game)selectPoint(+d.peak);
    if(d.event!=null)await replayEvent(+d.event);
    if(b.id==='lastgame')await replayGame();
    if(b.id==='saveChart')saveChart();
    if(b.id==='pause')pause(!paused);
  }catch(error){toast(error.message)}
});
new ResizeObserver(()=>chart()).observe($('#scope'));
window.addEventListener('resize',()=>chart());
