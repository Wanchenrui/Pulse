"use strict";
const groups={
  负载:['cpu','gpu','memory','commit'],
  温度:['cpuTemp','gpuTemp','vramTemp','disk1Temp','disk2Temp'],
  流畅度:['fps','low','p99','spikes','mediaFps','mediaP99'],
  网络:['down','up','ping','proxyPing'],
  磁盘:['disk1Read','disk1Write','disk2Read','disk2Write'],
  计算:['pCore','eCore','workerCores','dpc'],
  影音:['mediaFps','mediaP99','nvDec','nvEnc','down','fps','p99'],
  内存:['memory','commit','available','pool']
};
const domains=['处理器与计算','显卡与显存','内存与内核','帧率与卡顿','存储设备','网络与代理','音频与无线'];
const metricIds=[
  ['cpu','cpuTemp','pCore','eCore','cpuMHz','cpuPower','dpc','topCpu','workers','workerCores','workerMiB'],
  ['gpu','gpuTemp','gpuMHz','memMHz','vram','vramTemp','gpuPower','fan','fanRpm','nvEnc','nvDec'],
  ['memory','available','commit','pool','forecast'],
  ['fps','desktop','hz','low','p50','p95','p99','phiStutter','spikes','mediaFps','mediaP99'],
  ['disk1Temp','disk2Temp','disk1Read','disk1Write','disk2Read','disk2Write','disk1Ms','disk2Ms','disk1Queue','disk2Queue','disk1Ops','disk2Ops','disk1Life','disk2Life','disk1Probe2','disk1Probe3','disk2Probe2','disk2Probe3','drives'],
  ['down','up','tun','tunUp','ping','jitter','loss','proxyPing','proxyJitter','proxyLoss'],
  ['audio','mic','battery']
];
const muted=new Set();
const eventReplay=()=>!!archive&&!archive.game;
function trackCandidates(){
  // A drive can disappear while a custom view is open. Keep its explicit
  // channels as gaps instead of falling through to a zero-row graph.
  if(window.customMetricIds?.length>=2)return window.customMetricIds;
  // A homogeneous CPU has no P/E rows. Keep its actual overall usage;
  // explicit channel selections and earlier readings always keep their IDs.
  if(group===5&&!archive&&series?.cpu?.some(finite)&&!series.pCore?.some(finite)&&!series.eCore?.some(finite)&&
     model.aether?.classes?.length&&model.aether.classes.every(c=>c===model.aether.classes[0]))
    return ['cpu','workerCores','dpc'];
  return Object.values(groups)[group].filter(includeMetric);
}
function keys(){
  const all=trackCandidates();
  if(!eventReplay())return all;
  const available=all.filter(id=>series[id]?.some(finite));
  return available.length?available:all;
}
// One physical disk can have up to 26 drive letters. Use its original slot
// in narrow labels only. Baselines and saved files still use label().
function longDrive(id){
  const slot=id.startsWith('disk1')?1:id.startsWith('disk2')?2:0;
  return slot&&diskName(slot).length>9?slot:0;
}
function chartLabel(id){
  const slot=longDrive(id);
  return slot?'盘 '+slot+' '+diskSuffix[id.slice(5)]:label(id);
}
function driveNote(ids){
  if(!ids.some(longDrive))return '';
  return [...new Set(ids.map(longDrive))].filter(Boolean).sort().map(n=>'盘 '+n+' 对应 '+diskName(n)+'。').join('');
}
// The recorded event is a point. A ten-second grid cell is an interval.
// Keep both separate from the actual time of each available field.
function recorderTime(i,withDate=false){
  const t=series.time[i];
  if(!eventReplay())return clock(t,withDate);
  return clock(t-5000,withDate)+'–'+clock(t+5000);
}
function rowClock(id,i){
  if(!eventReplay())return '';
  const delta=archive.offsetMs?.[id]?.[i];
  if(!(Number.isInteger(delta)&&delta>=0&&delta<10000))return '';
  const t=series.time[i]-5000+delta;
  return clock(t)+'.'+String(delta%1000).padStart(3,'0');
}
function eventCell(){
  const j=series.time.findIndex(t=>archive.stamp>=t-5000&&archive.stamp<t+5000);
  return j<0?nearest(archive.stamp):j;
}
const frameNote='播放指标只统计播放应用的提交帧。视频原片帧率和最终显示帧率可能不同。';
// Use the producer's explicit state. No permission inference from zero FPS.
function frameSourceLimited(){
  return !!model&&!model.sample.foregroundFrames&&
    /受限|ETW 停止|无法打开/.test(model.sample.backend||'');
}
function frameSourceNote(){
  return frameSourceLimited()?'帧采集受限，当前无法读取前台帧间隔。':'';
}
const selectedPoint=()=>paused?Math.min(series.time.length-1,archive?.index??pin??series.time.length-1):-1;
const sampleAt=(index,id)=>series[id]?.[index];
const activeSample=()=>paused?selectedPoint():series.time.length-1;
const stepMs=()=>archive?.game?(archive.cadence??(archive.logged?5000:1000)):archive?10000:range==='slow'?5000:1000;
// The normal recording cadence supplies the gap budget. Median intervals
// describe the observed distribution but can shrink during an alarm burst.
const gapStep=()=>archive?.game?(archive.logged?5000:1000):stepMs();
function hasGap(i,previous=i-1){
  const dt=series.time[i]-series.time[previous];
  return !!(series.signals?.[i]&(1<<21))||!(dt>0&&dt<=gapStep()*1.85);
}
function countGaps(lo,hi){
  let count=0;
  for(let i=lo+1;i<=hi;i++)if(hasGap(i))count++;
  return count;
}
function gameCadence(times){
  // Daily history switches to a shorter interval during alarms. One
  // isolated point cannot establish the sampling period.
  const gaps=times.slice(1).map((t,i)=>t-times[i]).filter(v=>finite(v)&&v>0).sort((a,b)=>a-b);
  const n=gaps.length;
  return n?(gaps[n>>1]+gaps[(n-1)>>1])/2:null;
}
const gameStepText=()=>archive?.cadence?'间隔中位数 '+num(archive.cadence/1000,2)+' 秒':'仅一个点';
const digits=id=>id==='phiStutter'?3:['p50','p95','p99','mediaP99','dpc','workerCores','disk1Ms','disk2Ms'].includes(id)?2:id==='spikes'&&stepMs()===1000?0:1;
const readingText=(id,value,precision=digits(id))=>{
  if(!finite(value))return '—';
  if(id==='commit'&&value<95&&Number(num(value,precision))===95)return '<95';
  if((id==='phiStutter'||id==='dpc')&&value>0&&value<.5*10**-precision)return '<'+10**-precision;
  return num(value,precision);
};
const format=(id,value)=>!finite(value)?'—':(readingText(id,value)+' '+unit(id)).trimEnd();
let markX=null, drawRequest=0, geometry=null, chartSignature='', eventsSig='', tooltipSample=-1;
function nearest(time){
  const ts=series.time;
  if(!ts.length)return -1;
  let k=0;
  for(let i=1;i<ts.length;i++)if(Math.abs(ts[i]-time)<Math.abs(ts[k]-time))k=i;
  return k;
}
let replaySerial=0;
function capturePlot(){
  // Freeze hardware identities as well as numeric samples. The next live
  // tick may already point to another physical drive in the same slot.
  const {diskCount,disk1Label,disk2Label}=model.sample;
  return {series:structuredClone(model.series),disks:{diskCount,disk1Label,disk2Label}};
}
function selectPoint(i,reveal=false,snapshot=null){
  if(!(snapshot?.series||series).time.length||!Number.isInteger(i)||i<0&&reveal)return;
  if(reveal&&fitPoint(i)!==i)measureBounds=null;
  replaySerial++;
  if(!paused&&!archive){
    const frozen=snapshot||capturePlot();
    series=frozen.series;frozenDisks=frozen.disks;
  }
  paused=true;
  pin=fitPoint(i);
  if(archive)archive.index=pin;
  markX=null;
  draw();
}
function pause(enable){
  if(enable){if(!series.time.length)return toast('等待第一条采样后再定格');selectPoint(series.time.length-1);return}
  replaySerial++;frozenDisks=null;
  clearMeasure();anchor=null;archive=null;pin=null;markX=null;paused=false;
  series=model.series;
  draw();
}
function changeGroup(i,manual=false){
  if(manual){replaySerial++;StudioView.manual()}
  group=i;
  if(window.customMetricIds){window.customMetricIds=null;window.PulseResearch?.syncCustomButton?.()}
  const focused=document.activeElement?.hasAttribute('data-group');
  muted.clear();
  domain=[0,0,3,5,4,0,1,2][i];
  $('#domain').value=domain;
  segment($('#groups'),Object.keys(groups),i,'data-group');
  markX=null;
  draw();
  if(focused)$('#groups [aria-pressed=true]').focus({preventScroll:true});
}
function css(name){return getComputedStyle(document.documentElement).getPropertyValue('--'+name).trim()}
function chartTones(){
  const track={cpu:1,pCore:1,cpuTemp:1,gpu:2,gpuTemp:2,eCore:2,memory:3,commit:4,
    available:2,pool:1,fps:1,low:2,p99:4,spikes:3,mediaFps:2,mediaP99:3,down:1,up:2,
    workerCores:3,dpc:4,nvDec:4,nvEnc:1};
  return keys().map((id,i)=>'trace'+(track[id]||i%4+1));
}
function chartColors(){return chartTones().map(css)}
// Labels lie on wall-clock boundaries. An unequal sample cadence changes
// point spacing, never the clock. Short views still get a whole-second label.
function ruler(c,left,right,start,end,top,bottom,axis,ink,grid){
  const span=Math.max(1,end-start),width=right-left;
  const wanted=c.measureText('00:00:00').width+23;
  const n=Math.max(1,Math.floor(width/wanted));
  // A narrow plot often has just one wall-clock tick. Mark the extent of
  // the displayed interval instead. The grid stays aligned to the clock.
  const endpoints=n<3&&span>=1000;
  const steps=[1,2,5,10,15,30,60,120,300,600,900,1800,3600,7200,10800,21600,43200,86400];
  const step=steps.find(d=>1000*d*n>=span)||Math.ceil(span/(3600000*n))*3600;
  const parts=step<=2?step===1?5:4:step%6===0?6:5;
  const inc=1000*step/parts;
  const first=Math.ceil(start/inc),last=Math.floor(end/inc);
  const marks=[];
  let lastRight=-Infinity;
  c.save();
  c.textBaseline='middle';
  for(let i=first;i<=last;i++){
    const t=i*inc,X=left+width*(t-start)/span,major=i%parts===0;
    c.fillStyle=grid;c.globalAlpha=major?.66:.19;
    c.fillRect(X,top,major?1:.7,bottom-top);
    c.fillStyle=ink;c.globalAlpha=major?1:.52;
    c.fillRect(X,bottom,1,major?6:3);
    if(!major)continue;
    marks.push(X);
    if(endpoints)continue;
    const time=clock(t),w=c.measureText(time).width;
    const cx=Math.max(left+w/2,Math.min(right-w/2,X));
    if(cx-w/2<lastRight+9)continue;
    c.textAlign='center';c.fillText(time,cx,axis,Math.max(1,width));
    lastRight=cx+w/2;
  }
  if(endpoints){
    const finish=clock(end),space=width-c.measureText(finish).width-8;
    let begin=clock(start);
    if(c.measureText(begin).width>space)begin=intervalClock(-span).split('.')[0];
    c.globalAlpha=1;c.fillStyle=ink;
    if(c.measureText(begin).width<=space){
      c.textAlign='left';c.fillText(begin,left,axis);
      c.fillRect(left,bottom,1,5);
    }
    c.textAlign='right';c.fillText(finish,right,axis,Math.max(1,width));
    c.fillRect(right-1,bottom,1,5);
  }else if(!marks.length){
    c.globalAlpha=1;c.fillStyle=ink;c.textAlign='right';
    c.fillText(clock(end),right,axis,Math.max(1,width));
  }
  c.restore();
  return marks;
}
let localAxis=false;
function axisSpan(id){
  const upper=axisMax(id);
  if(!localAxis)return [0,upper];
  const [from,to]=frameLimits();
  // FPS and 1% Low retain a common baseline even under magnification.
  const rows=(['fps','low'].includes(id)?['fps','low']:[id])
    .flatMap(k=>(series[k]||[]).slice(from,to+1).filter(finite));
  if(!rows.length)return [0,upper];
  const low=Math.min(...rows),high=Math.max(...rows);
  const resolution=id==='dpc'||id==='workerCores'?.05:unit(id)==='%'||unit(id)==='°C'?1:10**-digits(id);
  const headroom=Math.max(resolution,(high-low)*.12,Math.abs(high)*.012);
  const step=10**Math.floor(Math.log10(headroom));
  const base=Math.max(0,Math.floor((low-headroom)/step)*step);
  const top=Math.ceil((high+headroom)/step)*step;
  return [base,unit(id)==='%'&&high<=100?Math.min(100,top):top];
}
$('#fitScale').onclick=()=>{
  localAxis=!localAxis;
  $('#fitScale').setAttribute('aria-pressed',String(localAxis));
  $('#fitScale').title=localAxis?'恢复从零起算的纵轴':'按每一行可见的最低、最高读数缩放纵轴';
  draw();
};
function axisMax(id){
  const [start,end]=frameLimits();
  const maximum=k=>Math.max(0,...(series[k]||[]).slice(start,end+1).filter(finite));
  const v=['fps','low'].includes(id)?Math.max(maximum('fps'),maximum('low')):maximum(id);
  if(unit(id)==='%'&&id!=='dpc'||unit(id)==='°C')return Math.max(100,Math.ceil(v/10)*10);
  if(id==='spikes')return Math.max(1,Math.ceil(v));
  if(v<=0)return 1;
  const scale=10**Math.floor(Math.log10(v));
  return Math.ceil(v*1.05/scale*4)*scale/4;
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
// A is an index into the frozen copy, never into the advancing ring.
let anchor=null, scrub=null, lastRead=-2;
const signed=(n,d)=>{const v=Number(n.toFixed(d));return (v>0?'+':'')+v};
function intervalClock(ms){
  const value=Math.round(Math.abs(ms)/10);
  return (ms<0?'−':ms>0?'+':'')+Math.floor(value/6000)+':'+String(Math.floor(value/100)%60).padStart(2,'0')+'.'+String(value%100).padStart(2,'0');
}
function difference(index,id){
  const a=sampleAt(anchor,id),b=sampleAt(index,id);
  if(!finite(a)||!finite(b))return '—';
  const d=b-a,small=(id==='dpc'||id==='phiStutter')&&d!==0&&Math.abs(d)<.5*10**-digits(id);
  const text=small?(d>0?'+':'−')+Math.abs(d).toExponential(1):signed(d,digits(id));
  return text+' '+(unit(id)==='%'?'百分点':unit(id));
}
function extreme(id){
  const low=['low','available','forecast','battery'].includes(id),values=series[id]||[];
  let index=-1;
  const [from,to]=frameLimits();
  for(let i=from;i<=to;i++){
    if(finite(values[i])&&(index<0||(low?values[i]<=values[index]:values[i]>=values[index])))index=i;
  }
  return {index,low};
}
function readChannels(i){
  if(lastRead===i)return;
  lastRead=i;
  readSignal(i);
  const g=geometry;
  if(!g)return;
  $$('.track').forEach((b,j)=>{
    const id=g.ids[j],v=sampleAt(i,id),reading=readingText(id,v);
    b.classList.toggle('compact',reading.length>5||reading.length>3&&unit(id).length>3);
    setText(b.children[1],reading);
    setHidden(b.children[2],!finite(v));
    const ext=$('#extrema').children[j];
    if(anchor!==null&&ext){
      const value=difference(i,id),split=value.indexOf(' '),line=ext.lastElementChild;
      if(split<0)line.textContent=value;
      else {
        const suffix=document.createElement('small');
        suffix.textContent=value.slice(split+1);
        line.replaceChildren(value.slice(0,split+1),suffix);
      }
      ext.title='A　'+format(id,sampleAt(anchor,id))+'　B　'+format(id,v);
    }
  });
  if(anchor!==null){
    $('#compareNote').textContent='A  '+recorderTime(anchor)+'   ⇄   B  '+recorderTime(i)+
      '    '+intervalClock(series.time[i]-series.time[anchor]);
  }
}
function showExtremes(ids){
  const box=$('#extrema');
  if(!box.children.length||box.dataset.ids!==ids.join(',')||box.dataset.mode!==String(anchor!==null)){
    box.dataset.ids=ids.join(',');
    box.dataset.mode=String(anchor!==null);
    box.innerHTML=ids.map(()=>anchor===null?
      '<button class="extreme"><span></span><b></b></button>':
      '<div class="extreme delta"><span>B − A</span><b></b></div>').join('');
  }
  if(anchor!==null)return;
  ids.forEach((id,j)=>{
    const el=box.children[j],{index,low}=extreme(id),tag=low?'最低':'最高';
    const v=sampleAt(index,id);
    setText(el.firstElementChild,tag+(index<0?'':' ↗'));
    setText(el.lastElementChild,readingText(id,v));
    setAttr(el,'data-jump',j);
    setAttr(el,'data-stamp',index<0?'':series.time[index]);
    if(el.disabled!==(index<0))el.disabled=index<0;
    setAttr(el,'title',index<0?'该段没有可用读数':'跳到 '+(rowClock(id,index)||recorderTime(index))+'　'+format(id,v));
    setAttr(el,'aria-label',label(id)+' '+el.firstElementChild.textContent+' '+format(id,v));
  });
}
function plotLines(canvas,w,h,ratio){
  const c=fitCanvas(canvas,w,h,ratio);
  const ids=keys(),times=series.time;
  const lane=(h-28)/ids.length,spans=ids.map(axisSpan);
  const colors=chartColors(),ink=css('dim'),grid=css('grid');
  const [from,to]=frameLimits();
  const end=times[to]||Date.now();
  const start=end-Math.max((times.length?end-times[from]:0),measureBounds?1:5*stepMs());
  const left=5,right=w-(w<360?32:localAxis?47:39),x=t=>left+(t-start)/(end-start)*(right-left);
  const y=(j,v)=>(j+1)*lane-10-(lane-20)*Math.max(0,Math.min((v-spans[j][0])/(spans[j][1]-spans[j][0]),1));
  const axisFont=(w<360?10.5:11.5)+'px '+css('digits');
  c.font=axisFont;
  c.lineWidth=1;c.fillStyle=ink;c.textBaseline='middle';
  const marks=ruler(c,left,right,start,end,1,h-28,h-9,ink,grid);
  const nice=v=>v>=10000?num(v/1000,1)+'k':num(v,v<1?3:2);
  ids.forEach((id,j)=>{
    const [min,max]=spans[j],top=y(j,max),bottom=y(j,min),tone=colors[j];
    c.globalAlpha=1;c.fillStyle=ink;c.textAlign='right';
    c.fillText(nice(max),w-1,top+3,w-right-4);
    c.fillText(nice(min),w-1,bottom-2,w-right-4);
    c.fillStyle=grid;
    c.globalAlpha=.51;c.fillRect(left,bottom,right-left,1);
    c.globalAlpha=.30;c.fillRect(left,top,right-left,.8);
    c.fillStyle=ink;
    for(const px of marks)c.fillRect(px-2.5,y(j,(max+min)/2),5,.85);
    const values=series[id]||[];
    if(muted.has(id)||!values.slice(from,to+1).some(finite)){
      c.globalAlpha=1;c.font='13px '+css('face');
      c.textAlign='left';c.fillStyle=ink;
      const probe=['ping','jitter','loss'].includes(id)?'direct':['proxyPing','proxyJitter','proxyLoss'].includes(id)?'proxy':null;
      const missing=muted.has(id)?'曲线已隐藏':!paused&&probe&&!saved[probe]?'探测未开启':
        !paused&&model.frameFields.includes(id)&&frameSourceLimited()?'帧采集受限':id.startsWith('media')?'未采到播放帧':
        model.frameFields.includes(id)?'未采到前台帧':id==='cpuTemp'?'无可信温度':id==='forecast'?'暂无预测':'缺测';
      c.fillText(missing,left+8,(top+bottom)/2,right-left-12);c.font=axisFont;
      return;
    }
    // Close each contiguous section separately. A missing reading must
    // leave a hole in the fill as well as in the line.
    const line=new Path2D(),area=new Path2D();
    let open=false,prev=-1;
    const close=()=>{
      if(open){area.lineTo(x(times[prev]),bottom);area.closePath();open=false}
    };
    for(let i=from;i<=to;i++){
      const v=values[i];
      if(!finite(v)){close();continue}
      if(open&&hasGap(i,prev))close();
      const px=x(times[i]),py=y(j,v);
      if(!open){line.moveTo(px-.5,py);area.moveTo(px,bottom);open=true}
      line.lineTo(px,py);area.lineTo(px,py);prev=i;
    }
    close();
    const grad=c.createLinearGradient(0,top,0,bottom);
    grad.addColorStop(0,tone);
    grad.addColorStop(1,'rgba(0,0,0,0)');
    c.fillStyle=grad;c.globalAlpha=.17;c.fill(area);
    if(id==='commit'&&min<=95&&max>=95){
      c.setLineDash([3,5]);c.lineWidth=1;c.strokeStyle=css('trace1');
      c.globalAlpha=max>=90&&values.slice(from,to+1).some(n=>finite(n)&&n>=90)?.85:.28;
      c.beginPath();c.moveTo(left,y(j,95));c.lineTo(right,y(j,95));c.stroke();c.setLineDash([]);
    }
    c.strokeStyle=tone;c.globalAlpha=1;c.lineJoin='round';c.lineCap='round';c.lineWidth=1.9;c.stroke(line);
    if(finite(values[to])){
      const ey=y(j,values[to]);
      c.fillStyle=tone;c.globalAlpha=.24;c.beginPath();c.arc(right,ey,6.5,0,2*Math.PI);c.fill();
      c.globalAlpha=1;c.beginPath();c.arc(right,ey,3.3,0,2*Math.PI);c.fill();
    }
  });
  c.globalAlpha=1;
  const eventX=eventReplay()&&archive.stamp>=start&&archive.stamp<=end?x(archive.stamp):null;
  if(eventX!==null){
    c.save();c.lineWidth=1.4;c.strokeStyle=c.fillStyle=css('trace4');
    c.setLineDash([2,4]);c.beginPath();c.moveTo(eventX,2);c.lineTo(eventX,h-28);c.stroke();
    c.translate(eventX,h-27);c.rotate(Math.PI/4);c.fillRect(-3.4,-3.4,6.8,6.8);c.restore();
  }
  return {w,h,left,right,start,end,x,y,colors,lane,ids,spans,marks,eventX};
}
function selectedAt(px){
  if(!geometry)return -1;
  const {left,right,start,end}=geometry;
  const pos=Math.max(0,Math.min((px-left)/(right-left),1));
  return fitPoint(nearest(start+pos*(end-start)));
}
function crosshair(c,g,index){
  const t=series.time[index];
  if(!finite(t))return;
  const pos=g.x(t),fixed=anchor===null?null:g.x(series.time[anchor]);
  c.save();
  // A and B belong to the frozen buffer. Zoom may put either point outside
  // the viewport. Clip the selection to the plot, never to the axis labels.
  c.beginPath();c.rect(0,0,g.right+6,g.h-27);c.clip();
  if(fixed!==null){
    c.globalAlpha=.09;c.fillStyle=css('pointer');
    c.fillRect(fixed,0,pos-fixed,g.h-28);
    c.globalAlpha=1;
    if(fixed>=g.left&&fixed<=g.right){
      c.setLineDash([4,3]);c.strokeStyle=css('phosphor');c.lineWidth=1.4;
      c.beginPath();c.moveTo(fixed,0);c.lineTo(fixed,g.h-28);c.stroke();c.setLineDash([]);
    }
  }
  if(pos>=g.left&&pos<=g.right){
    c.lineWidth=1.25;c.strokeStyle=css('pointer');
    c.beginPath();c.moveTo(pos,0);c.lineTo(pos,g.h-28);c.stroke();
    c.fillStyle=c.strokeStyle;
    c.beginPath();c.moveTo(pos-5,0);c.lineTo(pos+5,0);c.lineTo(pos,6);c.fill();
  }
  for(const [i,id] of g.ids.entries()){
    const v=sampleAt(index,id);
    if(muted.has(id)||!finite(v)||pos<g.left||pos>g.right)continue;
    c.fillStyle=g.colors[i];c.strokeStyle=css('screen');c.lineWidth=1.75;
    c.beginPath();c.arc(pos,g.y(i,v),4.2,0,Math.PI*2);c.fill();c.stroke();
  }
  if(fixed!==null){
    // Labels remain attached to their own x positions even when B precedes
    // A or both references land on the same sample.
    c.textAlign='center';c.textBaseline='middle';c.font='bold 11.5px '+css('digits');
    const tag=(name,x,fill,low)=>{
      if(x<g.left||x>g.right)return;
      const cx=Math.max(10,Math.min(g.right-3,x)),top=low?g.h-46:0;
      c.fillStyle=fill;
      c.beginPath();c.roundRect(cx-8.5,top,17,16,4);c.fill();
      c.fillStyle=css('screen');c.fillText(name,cx,top+8.5);
    };
    tag('A',fixed,css('phosphor'),Math.abs(fixed-pos)<20);
    tag('B',pos,css('pointer'),false);
  }
  c.restore();
}
function overlay(){
  drawRequest=0;
  if(tab!==0||!geometry)return;
  const g=geometry,canvas=$('#cursor'),tip=$('#tip');
  const c=canvas.getContext('2d');
  const hover=!paused&&markX!==null&&series.time.length>0;
  const i=hover?selectedAt(markX):selectedPoint();
  if(!paused){
    setText($('#readMode'),!connected?'上次采样':hover?'游标':range==='slow'?'5 秒均值':'实时');
    setText($('#timestamp'),series.time.length?clock(series.time[hover?i:activeSample()]):'等待采样');
  }
  if(tooltipSample===i&&tip.hidden===!hover)return;
  tooltipSample=i;
  c.clearRect(0,0,g.w,g.h);
  crosshair(c,g,i);
  readChannels(i<0?activeSample():i);
  setHidden(tip,!hover);
  if(!hover)return;
  tip.textContent=clock(series.time[i]);
  tip.style.left=Math.max(0,Math.min(g.w-tip.offsetWidth,g.x(series.time[i])-tip.offsetWidth/2))+'px';
}

function queueOverlay(){
  if(!drawRequest)drawRequest=requestAnimationFrame(overlay);
}
function chart(force=false){
  if(!series||tab!==0)return;
  const canvas=$('#chart'),w=canvas.clientWidth,h=canvas.clientHeight;
  if(w<60||h<40)return;
  const ratio=Math.min(devicePixelRatio||1,3);
  const signature=[w,h,ratio,group,range,localAxis,...muted,series.time[0],series.time.at(-1),series.time.length,
    paused?'pin':model.frameTail,paused?'pin':model.mediaTail,keys().join(','),archive?.stamp||archive?.game||'',document.documentElement.dataset.theme,
    document.documentElement.dataset.night,measureBounds?.join('-'),series.signals?.at(-1)].join('|');
  if(force||chartSignature!==signature){
    chartSignature=signature;
    geometry=plotLines(canvas,w,h,ratio);
    fitCanvas($('#cursor'),w,h,ratio);
    showSignals(geometry);
  }
  tooltipSample=-2;lastRead=-2;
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
  const mask=series.signals?.[index];
  const [first,last]=frameLimits();
  const band=signalAvailable(first,last);
  const mark=roomMarks();
  const measured=anchor===null?[]:g.ids.filter(id=>!muted.has(id));
  const height=h+168+(band?70:0)+(mark?31:0)+(measured.length?81+33*measured.length:0);
  const c=fitCanvas(result,w,height,2);
  c.fillStyle=css('screen');c.fillRect(0,0,w,height);
  c.save();c.translate(28,22);
  c.strokeStyle=css('trace1');c.lineWidth=2.8;c.lineJoin='round';c.lineCap='round';
  c.stroke(new Path2D('M2 14H7L11 4H15L19 20L23 12H24'));
  c.fillStyle=css('trace1');c.beginPath();c.arc(29,12,2.45,0,2*Math.PI);c.fill();
  c.restore();
  c.fillStyle=css('phosphor');
  c.save();c.translate(70,23);c.scale(.78,.78);
  c.strokeStyle=css('phosphor');c.lineJoin='round';c.lineWidth=3.75;
  c.stroke(new Path2D($('.brand .word path').getAttribute('d')));c.restore();
  c.font='600 20px '+css('face');
  const title=archive?.game?'游戏回放':archive?'系统事件':paused?'定格读数':'监看';
  const groupTitle=Array.isArray(window.customMetricIds)&&window.customMetricIds.length>=2?'自选曲线':Object.keys(groups)[group];
  const stampNote=model.testing?(model.sample.sceneName?.includes('模拟数据')?'　模拟数据':'　验证会话'):'';
  c.fillText(groupTitle+'　'+title+stampNote,170,42);
  c.textAlign='right';c.fillStyle=css('dim');c.font='16px '+css('digits');
  c.fillText(eventReplay()?recorderTime(index,true)+'     事件 '+clock(archive.stamp):new Date(stamp).toLocaleString('zh-CN',{hour12:false}),w-30,42,w-475);
  c.textAlign='left';
  g.ids.forEach((id,j)=>{
    c.fillStyle=g.colors[j];c.font='14px '+css('face');
    c.fillText(label(id),28,j*g.lane+98,130);
    c.fillStyle=css('phosphor');c.font='500 20px '+css('digits')+', '+css('face');
    c.fillText(muted.has(id)?'已隐藏':format(id,sampleAt(index,id)),28,j*g.lane+128,130);
    if(anchor!==null&&!muted.has(id)){
      c.fillStyle=css('dim');c.font='13px '+css('face');
      c.fillText(difference(index,id),28,j*g.lane+145,130);
    }
  });
  c.drawImage(plot,167,65,w-204,h);
  let bottom=h+65;
  if(band){
    c.save();c.translate(167,bottom+9);
    drawSignalBand(c,g,g.w,24,[]);
    if(signalValid(mask)&&index===fitPoint(index)){c.fillStyle=css('pointer');c.fillRect(g.x(stamp)-.6,0,1.2,24)}
    c.restore();
    c.fillStyle=css('dim');c.font='14px '+css('face');
    c.fillText('调度与预警',28,bottom+27);
    const state=signalValid(mask)?[signalTime(index),...signalLabels(mask)]:[signalTime(index),'未记录状态'];
    c.fillStyle=css('phosphor');c.fillText(state.join('　'),28,bottom+56,w-58);
    bottom+=70;
  }
  if(mark){
    c.fillStyle=css('phosphor');c.font='15px '+css('face');
    c.fillText([mark.title,mark.first,mark.last,mark.least].filter(Boolean).join('　　'),28,bottom+24,w-58);
    bottom+=31;
  }
  c.fillStyle=css('dim');c.font='14px '+css('face');
  const source=archive?.game?(archive.logged?'本地记录':archive.restored?'最近保存':'内存记录'):archive?'事件记录':'监看';
  const guide=source+(archive?.game?'　'+gameStepText():eventReplay()?'　每 10 秒各项末次读数':range==='slow'?'　5 秒均值':'　约每 '+stepMs()/1000+' 秒')+'　'+(last-first+1)+' 点';
  c.fillText('图中　'+guide+'　'+clock(series.time[first],true)+' – '+clock(series.time[last],true),28,bottom+32,w-58);
  if(measured.length){
    const lo=Math.min(anchor,index),hi=Math.max(anchor,index),gaps=countGaps(lo,hi);
    const outside=[anchor!==fitPoint(anchor)?'A':'',index!==fitPoint(index)?'B':''].filter(Boolean);
    const caption='选区　'+(hi-lo+1)+' 点'+(gaps?' · 中断 '+gaps+' 处':'')+
      (outside.length?' · '+outside.join('、')+' 在图外':'')+'　　B − A　　'+$('#compareNote').textContent;
    bottom+=23;
    c.fillText(caption,28,bottom+32,w-58);
    const columns=[28,275,376,523,635,744,852,970];
    const row=(values,y,head=false)=>{
      c.fillStyle=css('grid');c.fillRect(28,y-21,w-58,1);
      c.fillStyle=css(head?'dim':'phosphor');
      for(let j=0;j<values.length;j++){
        c.font=(head?'13px ':j===0?'14px ':'16px ')+(head||j===0?css('face'):css('digits')+', '+css('face'));
        c.textAlign=j===0?'left':'right';
        c.fillText(values[j],columns[j],y,j===0?154:j===3?135:96);
      }
    };
    bottom+=69;
    row(['区间读数','A','B','变化','最低','中位数','最高','有效采样'],bottom,true);
    for(const id of measured){
      const v=intervalStats(id,lo,hi),reading=i=>i<0?'—':readingText(id,sampleAt(i,id));
      bottom+=33;
      row([label(id)+'  '+unit(id),reading(anchor),reading(index),difference(index,id),
        reading(v.lo),readingText(id,v.median),reading(v.hi),v.n+' / '+(hi-lo+1)],bottom);
    }
    c.textAlign='left';bottom-=11;
  }
  c.font='14px '+css('face');c.fillStyle=css('dim');
  c.fillText((g.ids.some(k=>model.frameFields.includes(k)||k.startsWith('media'))?frameNote+' ':'')+(localAxis?'纵轴仅显示局部范围。':'各行刻度独立。')+'缺测时保留空白。',28,bottom+67,w-58);
  downloadCanvas(result,'Pulse-'+groupTitle+'-'+stamp+'.png');
}

function cpuPowerNote(watts,origin,stamp,windowMs,frozen=false){
  if(!finite(watts))return frozen?'':origin||'暂无封装功耗读数';
  if(frozen&&!origin)return '';
  const timing=stamp>0?clock(stamp)+'.'+String(stamp%1000).padStart(3,'0'):'';
  const span=windowMs>0?windowMs+' ms 均值':'';
  return [origin||'来源未标明',span,timing].filter(Boolean).join(' · ');
}

function renderDetails(){
  const s=model.sample,a=aetherOf(),hist=$('#hist');
  setHidden(hist,true);
  if(paused&&selectedPoint()>=0){
    const index=selectedPoint();
    $('#detailTitle').textContent=(eventReplay()?'所选时段':!archive&&range==='slow'?'5 秒均值':'所选采样')+' · '+recorderTime(index);
    const power=series.gpuPowerStamp?.[index];
    const cpu=domain===0?cpuPowerNote(series.cpuPower?.[index],series.cpuPowerSource?.[index],
      series.cpuPowerStamp?.[index],series.cpuPowerWindowMs?.[index],true):'';
    const note=cpu?'封装功耗　'+cpu+'。 ':domain===1&&power>0?'功耗采集于 '+clock(power)+'.'+String(power%1000).padStart(3,'0')+'。 ':'';
    const metrics=metricIds[domain].filter(includeMetric);
    const readings=metrics.map(k=>{
      const v=sampleAt(index,k);
      const value=k==='mic'&&v===1?'静音':k==='mic'&&v===0?'未静音':
        k==='forecast'&&v===0&&series.commit?.[index]>=95?'已达到':format(k,v);
      return [chartLabel(k),value,rowClock(k,index)];
    });
    if(domain===2)readings.splice(3,0,['距提交上限',roomText(series.room?.[index]),finite(series.room?.[index])?rowClock('commit',index):'']);
    const stamp=domain===2&&!rowClock('commit',index)&&Number.isFinite(series.commitStamp?.[index])?
      '提交比例和余量采于 '+clock(series.commitStamp[index])+'。':'';
    const missing=readings.some(([,v])=>v==='—')?'横线表示所选时刻没有可用记录。':'';
    const at=eventReplay()&&readings.some(([,v,t])=>t)?'名称下方是该项最后一条有效记录的时间。':'';
    updateValues($('#detail'),readings,driveNote(metrics)+at+note+stamp+missing);
    return;
  }
  setText($('#detailTitle'),connected?'实时读数':'上次采样');
  // Use the chart's value for this same instant only. Slow rows are
  // averages and should never overwrite a live reading in the table.
  const same=range==='fast'&&series.time.length>0&&series.time.at(-1)===s.time;
  const read=k=>same&&Array.isArray(series[k])?series[k].at(-1):s[k];
  const m=(k,u=unit(k),n=digits(k))=>finite(read(k))?readingText(k,read(k),n)+(u?' '+u:''):'—';
  const pair=(k,j,u)=>[num(read(k)),num(read(j))].join(' / ')+' '+u;
  const listed=ids=>ids.map(k=>[label(k),m(k)]);
  const notes=(...text)=>text.filter(Boolean).join('\n');
  let rows, note;
  switch(domain){
    case 0:{
      const temp=packageReading(s,a.thermalStage);
      rows=[['CPU 负载',m('cpu')],['CPU 封装温度',temp.value],['性能核',m('pCore')],['能效核',m('eCore')],
        ['最高频率',m('cpuMHz','MHz',0)],['封装功耗',m('cpuPower')],['DPC 占用',m('dpc','%',2)],
        ['后台最高',(s.topCpu||'—')+' '+m('topCpuPct','%')],['计算进程',m('workers')],['合计负载',m('workerCores','核',2)],
        ['合计内存',m('workerMiB','MiB',0)],['P / E 频限',a.pCoreCapMHz||a.eCoreCapMHz?(a.pCoreCapMHz||'—')+' / '+(a.eCoreCapMHz||'—')+' MHz':'未限制']];
      note=notes('温度　'+temp.source,'功耗　'+cpuPowerNote(s.cpuPower,s.cpuPowerSource,s.cpuPowerStamp,s.cpuPowerWindowMs),
        s.cpuClockSource?'频率　'+s.cpuClockSource:'');
      break;
    }
    case 1:
      rows=[['GPU 负载',m('gpu')],['核心温度',m('gpuTemp')],['核心频率',m('gpuMHz')],['显存频率',m('memMHz')],
        ['显存占用',pair('vramUsed','vramTotal','GiB')],['显存结温',m('vramTemp')],['功耗',m('gpuPower')],
        ['风扇',m('fan')+' · '+m('fanRpm')],['视频编码',m('nvEnc')],['视频解码',m('nvDec')],
        ['播放提交',m('mediaFps')],['播放 P99',m('mediaP99','ms',2)],
        ['解码进程',s.activityReady?s.decodeProcessCount:'—'],['热降频',s.gpuThrottled?'已检测到':s.gpuThrottleObserved||finite(s.gpuLimitMask)?'未检测到':'未采集']];
      note=notes([s.gpuSource,s.gpuActivitySource].filter(Boolean).join(' · '),
        s.gpuPowerAgeMs>=0?'功耗采集时间比本轮采样早约 '+s.gpuPowerAgeMs+' ms。':'',
        s.gpuLimit?'时钟限制 '+s.gpuLimit+(finite(s.gpuLimitMask)?' · 0x'+s.gpuLimitMask.toString(16):''):'',
        s.vramTop?'显存首位 '+s.vramTop:'',s.videoEvidence);
      break;
    case 2:
      rows=[['物理内存',m('memory')],['可用 / 总量',pair('available','total','GiB')],['提交比例',m('commit')],
        ['已提交 / 上限',pair('committed','limit','GiB')],['非分页池',m('pool')],
        ['提交变化（平滑）',finite(a.commitVelocity)&&s.limit>0?num(a.commitVelocity*s.limit*10.24,1)+' MiB/s':'—'],
        ['距提交上限',finite(s.limit)&&finite(s.committed)?roomText(Math.max(0,s.limit-s.committed),'可提交'):'—'],
        ['预计至 95%',s.commit>=95?'已达到':s.forecast>0?'约 '+m('forecast'):s.forecastHeld?'近期有回落':'—'],
        ['估算所用增速',s.forecast>0&&s.forecastRate>0&&s.limit>0?num(s.forecastRate*s.limit*10.24,1)+' MiB/s':'—'],
        ['内存优先级调整',a.shieldedCount+' 项']];
      note=notes(s.growthTop,s.forecastSpan>0&&s.forecast>0?(s.forecastSpan<=8?'用最近 '+s.forecastSpan+' 次采样估算。':'用最近约 '+s.forecastSpan+' 秒的读数估算。')+'分配速度改变，预计时间也会改变。':
        s.commit>=95?'提交量已达到 95%。请及时保存工作。':s.forecastHeld?'提交量又在上升。此前曾在这个水平附近回落，暂不估计到达时间。':
        '提交量持续增长且增速稳定时，才估计到达 95% 的时间。');
      break;
    case 3:{
      // The fast engine and the visible sample may refer to different windows.
      const current=s.foregroundFrames&&model.aether.currentFrames!==false;
      const expired=s.foregroundFrames&&!current;
      const enough=current&&s.frameCount>=10;
      const quality=model.aether.frameQuality||a.evidence;
      rows=[['前台来源',s.frameSource||'—'],['显示器刷新率',m('hz')],['前台提交',current?m('fps'):'—'],['桌面合成',m('desktop')],
        ['1% Low',current&&s.frameCount>=100?m('low'):'—'],['P50 / P95',enough?num(s.p50,2)+' / '+num(s.p95,2)+' ms':'—'],['前台 P99',enough?m('p99','ms',2):'—'],
        ['播放提交',m('mediaFps')],['播放 P99',m('mediaP99','ms',2)],
        ['卡顿程度',enough?readingText('phiStutter',s.phiStutter):'—'],['帧间隔样本',current?s.frameCount:'—'],['长帧',enough?s.spikes+' 次':'—'],
        ['加载判定',current?(s.isLoadingScreen?'可能在加载':'未检测到'):'—'],['样本质量',expired?'前台帧已失效':evidenceNames[quality]||quality||'—']];
      note=notes([s.backend,s.videoEvidence,s.mediaPresenterPid>0?'播放提交进程 PID '+s.mediaPresenterPid:''].filter(Boolean).join(' · '),
        frameNote+'前台与播放独立统计。1% Low 需要至少 100 个有效帧间隔。长帧同时超过 16.67 ms 和当前中位间隔的 2.5 倍。');
      hist.hidden=false;
      if(!enough||!s.bins?.length)hist.innerHTML='<p class="text">'+
        (frameSourceNote()||'等待连续的应用帧间隔样本。')+'</p>';
      else{
        const max=Math.max(...s.bins,1);
        hist.innerHTML='<h3>帧间隔分布 · 毫秒</h3><div class="bars">'+s.bins.map((v,i)=>
          '<div>'+esc(v)+'<i style="height:'+Math.round(48*v/max)+'px"></i>'+['≤4.2','≤6.95','≤8.34','≤12','≤16.67','≤33.34','更慢'][i]+'</div>').join('')+'</div>';
      }
      break;
    }
    case 4:{
      const present=[1,2].filter(diskPresent);
      rows=present.flatMap(i=>{
        const k='disk'+i,d=longDrive(k)?'盘 '+i:diskName(i);
        return [[d+' 温度',m(k+'Temp')],[d+' 探头 2 / 3',pair(k+'Probe2',k+'Probe3','°C')],
          [d+' 读 / 写',pair(k+'Read',k+'Write','MiB/s')],[d+' 响应',m(k+'Ms','ms',2)],[d+' 队列',m(k+'Queue','',2)],
          [d+' IOPS',m(k+'Ops','')],[d+' 剩余寿命',m(k+'Life')],[d+' 警告掩码',finite(s[k+'Mask'])?'0x'+s[k+'Mask'].toString(16):'—']];
      });
      note=notes(driveNote(present.map(n=>'disk'+n)),s.diskSource,s.disk1Name,present.includes(2)&&s.disk2Name)||'暂未获取磁盘读数。';
      break;
    }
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
  updateValues($('#detail'),rows,note);
}
function eventName(e){
  if(e.source?.includes('WHEA'))return e.id===17?'PCIe 已纠正错误':'硬件事件';
  return ({41:'异常关机',6008:'异常关机',1001:'系统错误报告',4101:'显示驱动恢复',2004:'资源耗尽'})[e.id]||'存储事件';
}
function eventList(){
  const events=model.events||[],sig=events.map(e=>e.record+'-'+e.time).join('|')||'none';
  if(eventsSig===sig)return;
  eventsSig=sig;
  const expanded=new Set($$('#events details[open]').map(el=>el.dataset.family));
  const batches=[];
  // Only collapse adjacent identical reports. Every time still links to
  // its own event record and may have a different hardware history.
  for(const [i,e] of events.entries()){
    const family=JSON.stringify([e.source,e.id,e.device,e.bus,e.status,e.children,e.stopCode]);
    if(!i||family!==batches.at(-1).family)batches.push({family,ids:[]});
    batches.at(-1).ids.push(i);
  }
  $('#events').innerHTML=batches.map(({family,ids})=>{
    const [i,...older]=ids,e=events[i];
    const extra=e.device?'设备 '+e.device+' · PCI '+e.bus+' · 状态 '+e.status+
      '\n下挂设备 '+(e.children||'未知')+'。仅凭根端口记录无法定位故障部件。':'';
    const head='<button class="event" data-event="'+i+'" title="回看事件前后记录"><span><strong>'+esc(eventName(e))+'</strong><time>'+
      clock(e.time,true)+'</time></span><small>'+esc(e.source)+' · '+esc(e.id)+(e.stopCode?' · '+esc(e.stopCode):'')+
      '</small>'+(extra?'<small>'+esc(extra)+'</small>':'')+'<i>'+icon('arrow')+'</i></button>';
    if(!older.length)return head;
    const list=older.map(j=>'<button class="plain" data-event="'+j+'"><time>'+clock(events[j].time,true)+'</time>'+icon('arrow',13)+'</button>').join('');
    return head+'<details data-family="'+esc(family)+'" '+(expanded.has(family)?'open':'')+'><summary>此前还有 '+older.length+
      ' 条相同记录</summary><div>'+list+'</div></details>';
  }).join('')||'<div class="empty">'+icon('activity',23)+'<p>近 7 天未读到相关系统事件</p></div>';
}
let coreFocus=-1,coreHover=-1,coreLock=-1,coreAction=-1;
const processorBox=$('#cores'),readCore=$('#coreRead'),followCore=$('#followCore');
function showCore(){
  const a=model.aether;
  setHidden(readCore,!a.hasFast||!a.loads?.length);
  if(readCore.hidden)return;
  // When the follow action receives focus or a pointer the proposed
  // logical processor stays put, even if the next sample has a new peak.
  const chosen=coreHover>=0?coreHover:coreFocus>=0?coreFocus:coreLock;
  const peak=a.loads.reduce((k,v,i)=>a.parked?.[i]!==1&&finite(v)&&(k<0||v>a.loads[k])?i:k,-1);
  const id=coreAction>=0&&coreAction<a.loads.length?coreAction:chosen>=0?chosen:peak;
  const watched=processorBox.querySelector('.watched');
  const target=chosen>=0||coreAction>=0?processorBox.querySelector('[data-core="'+id+'"]'):null;
  if(watched!==target){watched?.classList.remove('watched');target?.classList.add('watched')}
  setHidden(followCore,id<0);
  const text=readCore.querySelector('span');
  if(id<0){setText(text,'当前没有可用读数');return}
  const v=a.loads[id],parked=a.parked?.[id]===1;
  const locked=coreLock===id;
  setText(text,(chosen<0&&peak===id?'最高　':'')+'CPU '+id+'　'+(parked?'已停放':finite(v)?num(v,0)+'%':'暂无读数'));
  setAttr(followCore,'data-target',id);
  setText(followCore,locked?'取消跟踪':'跟踪 CPU '+id);
  setAttr(followCore,'aria-pressed',locked);
  setAttr(followCore,'aria-label',(locked?'取消跟踪':'跟踪')+' CPU '+id+'（逻辑处理器）');
}
function toggleCore(id){
  if(!model.aether.hasFast||!(id>=0&&id<model.aether.loads.length))return;
  coreLock=coreLock===id?-1:id;
  processorBox.querySelectorAll('[data-core]').forEach(c=>c.setAttribute('aria-pressed',String(coreLock===+c.dataset.core)));
  showCore();
}
const holdCore=()=>{if(!followCore.hidden){coreAction=+followCore.dataset.target;showCore()}};
const releaseCore=()=>{coreAction=-1;showCore()};
followCore.addEventListener('pointerenter',holdCore);
followCore.addEventListener('pointerleave',()=>{if(!followCore.matches(':focus-visible'))releaseCore()});
followCore.addEventListener('focus',holdCore);
followCore.addEventListener('blur',releaseCore);
followCore.addEventListener('click',()=>toggleCore(+followCore.dataset.target));
function coreChart(){
  const a=model.aether,s=model.sample;
  const names=a.classes||[],counts=a.loads||[];
  if(!a.hasFast||!counts.length){
    if(processorBox.dataset.signature!=='waiting'){
      processorBox.dataset.signature='waiting';
      processorBox.innerHTML='<p class="small">正在读取处理器负载</p>';
    }
    coreAction=coreHover=coreFocus=coreLock=-1;setHidden(readCore,true);return;
  }
  const classes=[...new Set(names)].sort((a,b)=>b-a);
  const signature=names.join(',');
  if(processorBox.dataset.signature!==signature){
    coreAction=coreHover=coreFocus=coreLock=-1;
    processorBox.dataset.signature=signature;
    processorBox.innerHTML=classes.map((value,j)=>{
      const ids=names.flatMap((v,i)=>v===value?[i]:[]);
      const mode=classes.length===1?'CPU':j===0?'P 核':j===classes.length-1?'E 核':'核心';
      return '<div class="core-row"><span>'+mode+'</span><div class="heat" role="group" aria-label="'+mode+'逻辑处理器">'+ids.map(i=>
        '<button data-core="'+i+'" tabindex="'+(i===ids[0]?'0':'-1')+'" aria-pressed="false"></button>'
      ).join('')+'</div><strong></strong></div>';
    }).join('');
  }
  processorBox.querySelectorAll('.core-row strong').forEach((r,j)=>{
    const load=classes.length===1?s.cpu:j===0?s.pCore:j===classes.length-1?s.eCore:null;
    setText(r,num(load,0)+(finite(load)?'%':''));
  });
  processorBox.querySelectorAll('[data-core]').forEach(el=>{
    const i=+el.dataset.core,v=counts[i],parked=a.parked?.[i]===1;
    const pct=parked||!finite(v)?0:Math.max(0,Math.min(100,v));
    el.classList.toggle('parked',parked);
    el.classList.toggle('unknown',!parked&&!finite(v));
    el.style.setProperty('--load',pct+'%');
    setAttr(el,'aria-label','CPU '+i+'，'+(parked?'已停放':finite(v)?num(v,0)+'%':'缺测')+'。左右键切换，单击跟踪。');
  });
  showCore();
}
processorBox.addEventListener('pointerover',e=>{
  if(e.pointerType==='touch')return;
  coreHover=+(e.target.closest('[data-core]')?.dataset.core??-1);showCore();
});
processorBox.addEventListener('pointerleave',()=>{coreHover=-1;showCore()});
processorBox.addEventListener('focusin',e=>{
  if(e.target.matches('[data-core]:focus-visible')){coreFocus=+e.target.dataset.core;showCore()}
});
processorBox.addEventListener('focusout',()=>{coreFocus=-1;showCore()});
processorBox.addEventListener('click',e=>{
  const el=e.target.closest('[data-core]');
  if(!el)return;
  toggleCore(+el.dataset.core);
});
processorBox.addEventListener('keydown',e=>{
  if(!e.target.matches('[data-core]')||!['ArrowLeft','ArrowRight','Home','End'].includes(e.key))return;
  e.preventDefault();coreHover=-1;
  const row=[...e.target.parentElement.children];
  const i=e.key==='Home'?0:e.key==='End'?row.length-1:Math.min(row.length-1,Math.max(0,row.indexOf(e.target)+(e.key==='ArrowLeft'?-1:1)));
  row.forEach((el,k)=>el.tabIndex=k===i?0:-1);row[i].focus();
});
let alarmKey='';
function liveHeading(){
  const s=model.sample,a=aetherOf();
  memoryReadout();
  const scene=s.sceneName||scenes[s.scene]||'正在识别';
  setText($('#scene'),archive?.game?'游戏回放':archive?'事件回看':paused?'定格读数':scene);
  const hud=model.demo?'悬浮条预览':({avoiding:'悬浮条已避让',peek:'临时查看中',hidden:'悬浮条已隐藏',
    visible:s.overlayProtected?'悬浮条可见':''})[model.overlayState];
  setHidden($('#profileName'),paused);
  const profile=settingsStale()?'布局待同步':'布局「'+(saved.profiles[model.page]?.name||'未命名')+'」';
  setText($('#profileName'),profile+(hud?' · '+hud:''));
  setHidden($('#health'),!paused);
  setText($('#health'),(connected?'速览与调度仍为实时':'速览与调度为上次采样')+' · '+scene);
  const warn=s.severity>0||s.brainAlert>0,health=$('#alarm');
  setHidden(health,!warn);
  const sensor=s.severity>0&&s.severity>=(s.brainAlert||0);
  const alarm=(sensor?s.warning:s.brainStatus)?.trim()||'查看预警',detail=sensor?s.detail:s.brainDetail;
  const jump=/内存|提交量|内核池/.test(alarm)?7:/温|热|CPU未更新|GPU未更新/.test(alarm)?1:
    /磁盘|硬盘|延迟|停滞|繁忙/.test(alarm)?4:/驱动负载/.test(alarm)?5:null;
  const stamp=connected?(paused?'实时　':''):'上次采样　';
  const reset=paused?(connected?'返回实时并':'退出定格并'):'';
  // Values inside a continuing warning change every second. Announce a new
  // condition, severity or connection state once, leaving the details readable.
  const severity=sensor?s.severity:s.brainAlert;
  const category=sensor?alarm:alarm.replace(/^(限速|CPU 让路|反抢占|内存保护) \d+%?$/,'$1');
  const alert=warn?[connected,sensor,severity,category].join('|'):'';
  if(alert!==alarmKey){
    alarmKey=alert;
    $('#alarmStatus').textContent=warn?stamp+alarm+(detail?'。'+detail:''):'';
  }
  const note=warn?'<b>'+stamp+esc(alarm)+'</b><span>'+esc(detail)+'</span>'+
    (jump!==null?'<button data-alert="'+jump+'">'+reset+'看'+Object.keys(groups)[jump]+'曲线 '+icon('arrow')+'</button>':'')+
    (jump===7?'<button data-charge aria-haspopup="dialog">'+(paused?'看当前进程':'按程序看')+icon('arrow')+'</button>':''):
    '';
  if(health.dataset.note!==note){
    // Leave the alarm action mounted across changing readings so the next
    // sample cannot swallow a click between pointerdown and pointerup.
    health.dataset.note=note;
    if(warn&&health.querySelector('button')?.dataset.alert===String(jump)){
      setText(health.querySelector('b'),stamp+alarm);
      setText(health.querySelector('span'),detail||'');
      setText(health.querySelector('button').firstChild,reset+'看'+Object.keys(groups)[jump]+'曲线 ');
      if(jump===7)setText(health.querySelector('[data-charge]').firstChild,paused?'看当前进程':'按程序看');
    }else health.innerHTML=note;
  }
  setText($('#authority'),a.paused?'暂停中':a.authority==='Active'?'自动':authorityNames[a.authority]||a.authority);
  const temp=packageReading(s,a.thermalStage);
  setText($('#thermalLine strong'),temp.value);
  setText($('#thermalLine .row>span:last-child'),temp.status);
  setText($('#thermalLine .small'),temp.source);
  renderDecision(s,a);
  setHidden($('#playback'),window.customMetricIds?!window.customMetricIds.some(id=>id.startsWith('media')):group!==2&&group!==6);
  if(!$('#playback').hidden){
    setText($('#mediaPid'),s.mediaPresenterPid>0?'播放提交 PID '+s.mediaPresenterPid:'暂无播放提交');
    setText($('#playEvidence'),s.videoEvidence||(s.videoActive?'检测到视频活动':'等待解码或音频活动。'));
    const sessions=s.activityReady?'音频会话 '+s.audioSessionCount:'会话未采集';
    const interruptions=s.audioEventsAvailable?'累计中断 '+s.audioGlitches+' 次':'中断未采集';
    setText($('#audioStats'),sessions+' · '+interruptions);
  }
  coreChart();
  renderAetherStrip();
  window.PulseResearch?.updateVitals?.();
  window.PulseResearch?.updateProBrain?.();
  setText($('#foot'),model.demo?'模拟体验　/　本地合成样本 '+model.tick+' 次　/　不采集本机硬件数据　/　关闭后还原示例布局与调度设置':
    ['本机采样 '+model.tick+' 次','悬浮条工作集 '+num(model.ws/1048576)+' MiB',
    '采样线程均值 '+num(model.cpuMs,2)+' ms','悬浮条第 2 代回收 '+model.gen2+' 次',
    a.osBuild?'Windows '+(a.isWin11?'11':'10')+' · '+a.osBuild:'',model.errorText?'最近异常 '+model.errorText:''].filter(Boolean).join('     /     '));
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
  const buttons=peaks.map(i=>'<button data-peak="'+i+'" class="'+(i===index?'sel':'')+'" aria-description="查看该时刻的 P99 帧间隔">'+clock(times[i])+' · '+num(series.p99[i],2)+' ms</button>').join('');
  $('#timestamp').textContent=clock(times[index],true);
  $('#caption').textContent=(archive.logged?'本地记录':archive.restored?'最近保存':'内存记录')+' · '+gameStepText()+' · 共 '+times.length+' 点'+
    (archive.skippedSingles?' · 已跳过 '+archive.skippedSingles+' 个较新的孤立采样':'');
  const jump=(key,attribute,caption,maximum=false)=>{
    const k=series[key]?.reduce((best,v,i)=>finite(v)&&(best<0||(maximum?v>series[key][best]:v<series[key][best]))?i:best,-1)??-1;
    if(k<0)return '';
    const value=key==='room'?roomText(series[key][k]):format(key,series[key][k]);
    return '<button data-'+attribute+'="'+k+'" class="plain '+(k===index?'sel':'')+'">'+caption+
      '<b>'+esc(value)+'</b><time>'+clock(times[k])+'</time>'+icon('arrow')+'</button>';
  };
  $('#archiveNote').innerHTML='<div class="row"><h2>'+(times.length>1?'游戏回放 · P99 较高的时段':'只有一个采样，无法判断趋势')+'</h2><div class="segment">'+buttons+'</div></div>'+
    (times.length>1?'<div class="game-jumps">'+jump('low','low-peak','1% Low 最低')+jump('commit','commit-peak','提交比例最高',true)+jump('room','room-peak','可提交最少')+'</div>':'')+
    panel([['帧率中位数',stat('fps','median')],['1% Low 中位数',stat('low','median')],['所选 P99',format('p99',sampleAt(index,'p99'))],['所选 1% Low',format('low',sampleAt(index,'low'))],
      ['所选物理可用',roomText(sampleAt(index,'available'))],['所选提交余量',roomText(sampleAt(index,'room'))],
      ['所选 CPU / GPU 温度',format('cpuTemp',sampleAt(index,'cpuTemp'))+' / '+format('gpuTemp',sampleAt(index,'gpuTemp'))],
      ['所选 DPC',format('dpc',sampleAt(index,'dpc'))],...[1,2].filter(diskPresent).map(i=>[diskName(i)+' 响应',format('disk'+i+'Ms',sampleAt(index,'disk'+i+'Ms'))])],
    '点击时间对照温度、负载和磁盘。每个样本统计最近一段的提交间隔，窗口会重叠。汇总只反映采样分布，无法确定卡顿原因。');
}
function archiveSummary(){
  const ids=['cpuTemp','gpuTemp','vramTemp','disk1Temp','disk2Temp','dpc','commit'].filter(includeMetric);
  const stats=ids.flatMap(k=>{
    const a=series[k];
    if(!a)return [];
    let index=-1;
    for(let j=0;j<Math.min(a.length,60);j++)if(finite(a[j])&&(index<0||a[j]>=a[index]))index=j;
    if(index<0)return [];
    const stamp=rowClock(k,index)||recorderTime(index);
    return ['<button class="plain" data-prior="'+index+'" data-metric="'+k+'"><span>'+esc(label(k))+'</span>'+
      '<strong>'+esc(format(k,a[index]))+'</strong><time>'+esc(stamp)+'</time>'+icon('arrow',14)+'</button>'];
  });
  const active=selectedPoint(), near=eventCell()===active;
  const hidden=trackCandidates().filter(id=>!keys().includes(id));
  $('#emptyTracks').textContent=hidden.length?'整段缺测　'+hidden.map(label).join('、'):'每 10 秒取各项末次读数';
  $('#eventJump time').textContent='事件写入 '+clock(archive.stamp,true);
  $('#eventJump span').textContent=near?'已选中':'回到事件 ↗';
  $('#eventJump').disabled=near;
  $('#archiveNote').innerHTML='<h2>事件所在时段之前的 10 分钟</h2>'+
    (stats.length?'<div class="prior-peaks">'+stats.join('')+'</div><p class="text">点最高读数，查看所在时段。每格各取最后一个有效值，可能遗漏短时峰值。':
      '<p class="text">这十分钟里没有可用的温度、DPC 或内存提交记录。')+'异常关机记录可能晚于实际故障。</p>';
  $('#timestamp').textContent=recorderTime(active);
  $('#timestamp').title=recorderTime(active,true);
  $('#caption').textContent=archive.source+'记录。曲线标在每格中点，菱形标出事件写入时间。';
}

const touchPlot=matchMedia('(pointer:coarse)');
function draw(){
  if(!model||tab!==0)return;
  const ids=keys(),times=series.time;
  liveHeading();
  const tracks=$('#tracks');
  const sig=[group,...ids.map(label)].join('|');
  for(const id of muted)if(!ids.includes(id))muted.delete(id);
  if(ids.every(id=>muted.has(id)))muted.clear();
  if(tracks.dataset.sig!==sig){
    const tones=chartTones();
    tracks.dataset.sig=sig;
    $('.plot').classList.toggle('extended',ids.length>=6);
    $('.plot').style.setProperty('--rows',ids.length);
    tracks.innerHTML=ids.map((id,i)=>'<button class="track" data-track="'+i+'" style="--tone:var(--'+tones[i]+')"><span>'+esc(chartLabel(id))+
      '</span><strong></strong><small>'+esc(unit(id))+'</small></button>').join('');
  }
  $$('.track').forEach((b,i)=>{
    const id=ids[i],disabled=muted.has(id);
    b.classList.toggle('off',disabled);
    setAttr(b,'aria-pressed',!disabled);
    setAttr(b,'title',(disabled?'显示':'隐藏')+'这条趋势'+(longDrive(id)?' · '+label(id):''));
    const v=sampleAt(activeSample(),id);
    const reading=readingText(id,v);
    b.classList.toggle('compact',reading.length>5||reading.length>3&&unit(id).length>3);
    setText(b.children[1],reading);
    setHidden(b.children[2],!finite(v));
  });
  showExtremes(ids);
  if($('#pause').dataset.mode!==String(paused)||$('#pause').dataset.offline!==String(!connected)){
    $('#pause').dataset.offline=String(!connected);
    placeCurrentMemory();StudioView.updateFollow();
    $('#pause').dataset.mode=String(paused);
    $('#pause').innerHTML=paused?icon('play')+(connected?'回到实时':'退出定格'):icon('pause')+'定格';
  }
  setText($('#readMode'),paused?(eventReplay()?'时段':archive?'回看':'定格'):!connected?'上次采样':range==='slow'?'5 秒均值':'实时');
  const [from,to]=frameLimits();
  const outside=activeSample()!==fitPoint(activeSample());
  $('#back').disabled=activeSample()<=(outside?0:from);
  const atEnd=activeSample()>=(outside?times.length-1:to);
  if($('#forward').disabled!==atEnd)$('#forward').disabled=atEnd;
  $('#reference').disabled=times.length<2;
  setText($('#reference'),anchor===null?'两点比较':'取消比较');
  setAttr($('#reference'),'aria-pressed',anchor!==null);
  setHidden($('#compareNote'),anchor===null);
  $('#pause').disabled=!times.length;
  $('#saveChart').disabled=$('#exportCsv').disabled=$('#showSamples').disabled=!times.length;
  setHidden($('#eventReference'),!eventReplay());
  $('.recorder').classList.toggle('event-mode',eventReplay());
  $('#timestamp').removeAttribute('title');
  setText($('#timestamp'),times.length?clock(times[activeSample()]):'等待采样');
  setHidden($('#archiveNote'),!archive);
  if(archive?.game)gameSummary();
  else if(archive)archiveSummary();
  let caption=archive?$('#caption').textContent:
    touchPlot.matches?(paused?'点左右箭头逐次移动，或拖动曲线选点':'轻点曲线定格，点「两点比较」标记起点'):
    paused?'方向键逐点移动，Esc '+(connected?'回到实时':'退出定格'):'单击定格，Shift 拖动选区';
  if(anchor!==null)caption='选择 B 点，点上方时间交换 A、B。';
  const mapping=driveNote(ids);
  setText($('#caption'),caption+(mapping?'　'+mapping:''));
  const showFrames=ids.some(k=>model.frameFields.includes(k)||k.startsWith('media'));
  const frameHelp=showFrames?(!paused&&frameSourceLimited()?'帧采集受限。':'')+frameNote:'';
  setText($('#axis'),(stepMs()===5000&&!archive?'每 5 秒取均值。':'')+
    (localAxis?'纵轴已放大，请看右侧上下限。':'')+
    (frameHelp||(localAxis?'':ids.includes('commit')?'虚线标出提交量 95%，缺测处断开。':'各行刻度独立，缺测处断开。')));
  const scale=$('#scale');
  scale.disabled=!!archive||switching;
  const option=scale.selectedOptions[0];
  if(!option.dataset.base)option.dataset.base=option.text;
  setText(option,archive?(archive.game?'游戏 · '+(archive.cadence?num(archive.cadence/1000,2)+' 秒':'单点'):'事件 · 10 秒'):option.dataset.base);
  showInterval();showRoomMarks();showWindowSummary();chart();details();eventList();
  if(geometry&&geometry.ids.join(',')===ids.join(','))readChannels(activeSample());
}
async function requestReplay(command){
  if(switching)return null;
  const ticket=++replaySerial;
  try{
    const run=await api(command);
    // A newer dialog already describes the current selection. Never replace
    // the trace behind it or reverse the meaning of its pause/resume action.
    return ticket===replaySerial&&tab===0&&!switching&&!$('dialog[open]')?run:null;
  }catch(e){if(ticket===replaySerial)throw e;return null}
}
async function replayGame(){
  const run=await requestReplay('lastgame');
  if(!run)return;
  if(!run.samples||!run.series?.time?.length)return toast('尚无游戏样本。等待前台游戏连续提交帧后再试。');
  if(tab!==0)return;
  clearMeasure();chartSignature='';anchor=null;archive=run;series=run.series;
  archive.cadence=gameCadence(series.time);
  const i=series.p99?.reduce((best,v,k)=>finite(v)&&(!finite(series.p99[best])||v>series.p99[best])?k:best,0)??0;
  archive.index=pin=i;
  paused=true;
  changeGroup(2);focusChart();
}
$('#eventJump').onclick=()=>{
  if(!eventReplay())return;
  const i=eventCell(),[lo,hi]=frameLimits();
  if(i<lo||i>hi)measureBounds=null;
  selectPoint(i);focusChart();
};
async function replayEvent(index){
  const e=model.events[index];
  if(!e)return;
  const times=series.time;
  let local=-1;
  if(!archive&&times.length&&e.time>=times[0]&&e.time<=(times.at(-1)+(range==='slow'?4999:0))){
    if(range==='slow')local=times.findLastIndex(t=>e.time>=t&&e.time<t+5000);
    else{
      const i=nearest(e.time);
      if(i>=0&&Math.abs(times[i]-e.time)<=1250)local=i;
    }
  }
  // A point merely lying between the first and last stamp might be deep
  // inside a suspension. Prefer the event recording over an unrelated tick.
  if(local<0){
    const run=await requestReplay('replay '+e.record);
    if(!run)return;
    if(!run.samples||!run.series?.time?.length)return toast('事件附近没有保存可用的硬件数据');
    if(tab!==0)return;
    clearMeasure();chartSignature='';anchor=null;archive=run;series=run.series;archive.index=pin=eventCell();paused=true;
    changeGroup(1);
  }else selectPoint(local,true);
  focusChart();
}
const preciseClock=(t,date=false)=>clock(t,date)+'.'+String(new Date(t).getMilliseconds()).padStart(3,'0');
// The monitoring and rule trial tables share keyboard and paging behavior,
// never the source data. Row positions are relative to the current filter.
function pagedSamples(prefix,rowHtml,layoutColumns,focusColumn){
  const element=name=>$('#'+prefix+name),table=element('Table'),scroll=element('Scroll'),dialog=table.closest('dialog');
  const body=table.tBodies[0],pages=element('Page'),back=element('Back'),forward=element('Forward'),size=20;
  let rows=[],aligned=0;
  function alignRow(){
    const target=body.querySelector('button[tabindex="0"]')?.closest('tr'),head=table.tHead.offsetHeight;
    const room=scroll.clientHeight-head;
    const inset=target&&room>=target.offsetHeight*2?(room-target.offsetHeight)/2:0;
    scroll.scrollTop=target?target.offsetTop-head-inset:0;
    aligned=scroll.scrollTop;
  }
  function showPage(n,focus=n*size){
    const count=rows.length,first=n*size,end=Math.min(count,first+size);
    const pressed=document.activeElement;
    pages.value=String(n);
    back.disabled=n===0;forward.disabled=end===count;
    pages.parentElement.hidden=count<=size;
    if((pressed===back||pressed===forward)&&pressed.disabled)pages.focus({preventScroll:true});
    element('Count').textContent=(count?'第 '+(first+1)+'–'+end+' / ':'共 ')+count+' 条';
    table.setAttribute('aria-rowcount',String(count+1));
    body.innerHTML=rows.slice(first,end).map((r,j)=>rowHtml(r,first+j,focus)).join('');
    layoutColumns?.();
    alignRow();
  }
  pages.onchange=()=>showPage(+pages.value);
  back.onclick=()=>showPage(+pages.value-1);
  forward.onclick=()=>showPage(+pages.value+1);
  table.addEventListener('focusin',e=>{
    const button=e.target,row=button.hasAttribute('data-position');
    if(row){
      const previous=body.querySelector('button[tabindex="0"]');
      if(previous)previous.tabIndex=-1;
      button.tabIndex=0;
    }
    // Browser tab navigation can stop as soon as one pixel of a button is
    // visible, or put it behind a sticky cell. Reveal the full target.
    requestAnimationFrame(()=>{
      if(!dialog.open||document.activeElement!==button||!button.matches(':focus-visible'))return;
      const frame=scroll.getBoundingClientRect(),pinned=table.tHead.rows[0].cells[0].getBoundingClientRect();
      const rect=button.getBoundingClientRect();
      if(row){
        if(rect.top<pinned.bottom+2)scroll.scrollTop+=Math.floor(rect.top-pinned.bottom-2);
        else if(rect.bottom>frame.top+scroll.clientHeight-2)scroll.scrollTop+=Math.ceil(rect.bottom-frame.top-scroll.clientHeight+2);
        if(!focusColumn&&rect.left<frame.left)scroll.scrollLeft=0;
      }else focusColumn?.(button.closest('th').cellIndex-1);
      const bounds=dialog.getBoundingClientRect(),current=button.getBoundingClientRect();
      if(current.top<bounds.top||current.bottom>bounds.bottom)scroll.scrollIntoView({block:'nearest'});
    });
  });
  body.onkeydown=e=>{
    if(e.isComposing||e.ctrlKey||e.altKey||e.metaKey)return;
    const current=+e.target.dataset.position;
    const next={ArrowUp:current-1,ArrowDown:current+1,PageUp:current-size,PageDown:current+size,Home:0,End:rows.length-1}[e.key];
    if(!Number.isInteger(next))return;
    e.preventDefault();
    const position=Math.max(0,Math.min(next,rows.length-1)),page=Math.floor(position/size);
    if(page!==+pages.value)showPage(page,position);
    body.querySelector('[data-position="'+position+'"]').focus({preventScroll:true});
  };
  return {
    show(items,target){
      rows=items;
      const total=Math.ceil(rows.length/size);
      pages.innerHTML=Array.from({length:total},(_,i)=>'<option value="'+i+'">'+(i+1)+' / '+total+'</option>').join('');
      showPage(Math.floor(target/size),target);
    },
    resize(){
      // Keep the target visible when rows grow, but respect a manual pan.
      const keep=body.contains(document.activeElement)||Math.abs(aligned-scroll.scrollTop)<1;
      layoutColumns();
      if(keep)alignRow();
    },
    clear(){rows=[];body.replaceChildren();pages.replaceChildren()}
  };
}
// Rows belong to the chart at the moment the dialog opened. Never rebuild
// them on a live tick or treat wall-clock time as a unique ring identifier.
const openSamples=(()=>{
  const dialog=$('#sampleInspector'),table=$('#sampleTable'),scroll=$('#sampleScroll');
  const scope=$('#sampleScope'),filter=$('#sampleFilter'),pager=pagedSamples('sample',rowHtml,layoutColumns,focusColumn);
  const columns=$('#sampleColumns'),prev=$('#samplePrevCol'),next=$('#sampleNextCol');
  let view=null,resizeFrame=0;
  // Navigation is indexed by the first visible non-time column. Keep this
  // index across page changes even if a new set of numbers has other widths.
  function showColumns(index,pan=true,announce=false){
    if(!view?.step)return;
    const {step,slots,total}=view;
    const first=Math.max(0,Math.min(total-slots,index)),end=first+slots;
    if(pan)scroll.scrollLeft=first*step;
    if(!pan&&first===view.first)return;
    view.first=first;
    const range=(first+1)+(slots>1?'–'+end:'');
    $('#sampleColumnsShown').textContent=range+' / '+total+' 列';
    for(const [b,edge] of [[prev,first===0],[next,end===total]]){
      b.setAttribute('aria-disabled',String(edge));
      b.tabIndex=edge?-1:0;
    }
    if(announce){
      const cells=Array.from(table.tHead.rows[0].cells).slice(first+1,end+1);
      $('#sampleColumnRead').textContent='第 '+range+' 列，共 '+total+' 列。'+cells.map(c=>c.textContent).join('、');
    }
  }
  function focusColumn(i){
    if(!view?.step||i<0)return;
    if(i<view.first)showColumns(i);
    else if(i>=view.first+view.slots)showColumns(i-view.slots+1);
  }
  function layoutColumns(){
    if(!dialog.open||!view)return;
    const width=scroll.clientWidth,total=table.tHead.rows[0].cells.length-1;
    const font=parseFloat(getComputedStyle(table).fontSize);
    const active=document.activeElement;
    delete table.dataset.paged;
    scroll.style.removeProperty('--sample-pin');
    view.step=0;
    // Leave natural widths intact on roomy screens. If the table overflows,
    // allocate whole columns in the space remaining beside the sticky time.
    if(total&&table.offsetWidth>width+1){
      const pin=Math.min(Math.round(font*8.6),Math.floor(width*.47));
      const slots=Math.max(1,Math.min(total,Math.floor((width-pin)/(font*10.8))));
      const step=(width-pin)/slots;
      scroll.style.setProperty('--sample-pin',pin+'px');
      table.style.setProperty('--sample-width',(pin+step*total)+'px');
      table.dataset.paged='';
      if(slots<total)Object.assign(view,{step,slots,total});
    }
    if(!view.step&&columns.contains(active))scroll.focus({preventScroll:true});
    columns.hidden=!view.step;
    scroll.setAttribute('aria-describedby',view.step?'sampleGuide sampleColumnHint':'sampleGuide');
    showColumns(view.first);
    if(table.tHead.contains(active))focusColumn(active.closest('th').cellIndex-1);
    view.width=width;view.height=scroll.clientHeight;view.tableWidth=table.offsetWidth;view.font=font;
  }
  const columnResize=new ResizeObserver(()=>{
    if(!view||!dialog.open||resizeFrame)return;
    resizeFrame=requestAnimationFrame(()=>{
      resizeFrame=0;
      if(view&&dialog.open&&(view.width!==scroll.clientWidth||view.height!==scroll.clientHeight||
        view.tableWidth!==table.offsetWidth||view.font!==parseFloat(getComputedStyle(table).fontSize)))pager.resize();
    });
  });
  scroll.addEventListener('scroll',()=>{
    if(view?.step)showColumns(Math.round(scroll.scrollLeft/view.step),false);
  },{passive:true});
  prev.onclick=next.onclick=e=>{
    const button=e.currentTarget;
    if(button.getAttribute('aria-disabled')!=='true')showColumns(view.first+(button===prev?-1:1),true,true);
  };
  columns.onkeydown=scroll.onkeydown=e=>{
    if(!view?.step||e.isComposing||e.ctrlKey||e.metaKey||e.altKey||e.shiftKey||!['ArrowLeft','ArrowRight'].includes(e.key))return;
    e.preventDefault();
    const delta=e.key==='ArrowLeft'?-1:1,cell=e.target.closest('thead th');
    if(!cell){showColumns(view.first+delta,true,true);return}
    const target=table.tHead.rows[0].cells[cell.cellIndex+delta];
    if(!target)return;
    focusColumn(target.cellIndex-1);
    (target.querySelector('button')||target).focus({preventScroll:true});
  };
  function cellNote(id,i){
    const at=eventReplay()?rowClock(id,i)||(id==='commit'&&finite(series.commitStamp?.[i])?preciseClock(series.commitStamp[i]):''):'';
    const power=id==='cpuPower'?cpuPowerNote(series.cpuPower[i],series.cpuPowerSource?.[i],series.cpuPowerStamp?.[i],series.cpuPowerWindowMs?.[i],true):
      id==='gpuPower'&&series.gpuPowerStamp?.[i]>0?'传感器 '+preciseClock(series.gpuPowerStamp[i]):'';
    return at&&power?'记录 '+at+' · '+power:at||power;
  }
  function signalDelta({last,mask}){
    const diff=last^mask,parts=[];
    if(diff&7)parts.push(previousDecision[last&7]+' → '+previousDecision[mask&7]);
    const scene=v=>signalScenes[(v>>18)&7]||'场景未记录';
    if(diff&(7<<18))parts.push(scene(last)+' → '+scene(mask));
    const changed=v=>signalFlags.filter(([bit])=>v&(1<<bit)).map(([,name])=>name).join('、');
    const added=changed(diff&mask),removed=changed(diff&last);
    if(added)parts.push('新增标记 '+added);
    if(removed)parts.push('不再标记 '+removed);
    return parts.join(' · ');
  }
  function rowInfo(t,i,ids){
    const mask=series.signals?.[i],last=series.signals?.[i-1],valid=signalValid(mask);
    const gap=i>0?hasGap(i):valid&&!!(mask&(1<<21));
    const change=!gap&&valid&&signalValid(last)&&last!==mask;
    const values=ids.map(id=>sampleAt(i,id));
    const notes=ids.map((id,j)=>finite(values[j])?cellNote(id,i):'');
    const marker=anchor===null?(i===selectedPoint()?'已选':''):
      [i===anchor?'A':'',i===activeSample()?'B':''].filter(Boolean).join('、');
    const signal=valid?signalLabels(mask).join(' · '):'未记录';
    const at=eventReplay()&&finite(series.commitStamp?.[i])?preciseClock(series.commitStamp[i]):'';
    const more=valid?[at,document.documentElement.dataset.pro==='true'?signalHex(mask):''].filter(Boolean).join(' · '):'';
    return {i,t,gap,change,marker,values,notes,missing:values.some(v=>!finite(v)),signal,more,mask,last};
  }
  function rowHtml(row,position,focus){
    const {i,t,marker,gap,values,notes}=row;
    const stamp=view.event?t-5000:t,when=view.event||view.slow?clock(stamp):preciseClock(stamp).replace('.','<wbr>.');
    const day=view.crossDate?'<small>'+clock(stamp,true).slice(0,5)+'</small>':'';
    const point='<button type="button" data-sample="'+i+'" data-position="'+position+'" tabindex="'+(position===focus?0:-1)+
      '" title="'+view.action+'"><time>'+day+when+'</time>'+(marker?'<b>'+marker+'</b>':'')+'</button>';
    const cells=values.map((v,j)=>finite(v)?'<td>'+v+(notes[j]?'<small>'+esc(notes[j])+'</small>':'')+'</td>':
      '<td><span aria-hidden="true">—</span><span class="sr-only">缺测</span></td>');
    const change=filter.value==='change'?'<small>'+esc(signalDelta(row))+'</small>':'';
    const status=view.signals?'<td class="sample-signal">'+esc(row.signal)+change+(row.more?'<small>'+esc(row.more)+'</small>':'')+'</td>':'';
    return '<tr aria-rowindex="'+(position+2)+'"'+(marker?' data-marker="'+marker+'"':'')+'><th scope="row">'+point+
      (gap?'<small class="sample-note">采样中断</small>':'')+'</th>'+cells.join('')+status+'</tr>';
  }
  function refresh(keepPosition){
    const [lo,hi]=scope.value==='selection'?view.selection:view.window;
    const start=view.all[lo].t-(view.event?5000:0),end=view.all[hi].t+(view.event||view.slow?5000:0);
    view.crossDate=new Date(start).toDateString()!==new Date(end).toDateString();
    $('#sampleRange').textContent=(scope.hidden?'可见窗口 · ':'')+clock(start,true)+' – '+clock(end,view.crossDate);
    const {sort,dir}=view;
    // Missing values come last in both directions. Preserve the original
    // sample identity and gap flags through sorting and filtering.
    const mode=filter.value;
    view.rows=view.all.slice(lo,hi+1).filter(r=>mode==='all'||r[mode]&&(mode!=='change'||r.i>lo)).sort((a,b)=>{
      const x=sort<0?a.t:a.values[sort],y=sort<0?b.t:b.values[sort];
      return finite(x)&&finite(y)?(x-y)*dir:Number(finite(y))-Number(finite(x));
    });
    for(const b of table.querySelectorAll('[data-sort]')){
      const sorted=+b.dataset.sort===sort;
      if(sorted)b.parentElement.setAttribute('aria-sort',dir===1?'ascending':'descending');
      else b.parentElement.removeAttribute('aria-sort');
      b.lastElementChild.innerHTML=icon(sorted?(dir===1?'up':'down'):'sort',14);
      b.title=[view.fullNames[+b.dataset.sort],sorted&&dir===1?'降序排列':'升序排列'].filter(Boolean).join(' · ');
    }
    $('#sampleEmpty').hidden=view.rows.length>0;
    const target=keepPosition?Math.max(0,view.rows.findIndex(r=>r.i===view.point)):0;
    pager.show(view.rows,target);
  }
  function open(){
    if(tab!==0||!model||$('dialog[open]'))return;
    if(switching)return toast('正在切换时间范围，稍后再试');
    if(!series.time.length)return toast('等待第一条采样后再打开数据表');
    const ids=keys().filter(id=>!muted.has(id)),point=activeSample();
    const event=eventReplay(),slow=!archive&&range==='slow',signals=signalAvailable(0,series.time.length-1);
    const selection=anchor===null?null:[Math.min(anchor,point),Math.max(anchor,point)];
    const action=selection?'把 B 移到此处':'在曲线中定格此处';
    view={window:frameLimits(),selection,point,signals,event,slow,action,first:0,sort:-1,dir:paused?1:-1,fullNames:ids.map(label),
      serial:replaySerial,archive,range,snapshot:paused?null:capturePlot(),all:series.time.map((t,i)=>rowInfo(t,i,ids))};
    const source=PulseResearch.sampleSource().name;
    $('#sampleSource').textContent=source.replace('实时缓存',paused?'定格':connected?'打开时的快照':'断开前的快照')+' · '+ids.length+' 项';
    scope.hidden=!selection;scope.value=selection?'selection':'window';
    filter.value='all';filter.querySelector('[value="change"]').disabled=!signals;
    const names=[event||slow?'时段起点':'采样时间',...ids.map(id=>chartLabel(id)+(unit(id)?' ('+unit(id)+')':''))];
    table.tHead.innerHTML='<tr aria-rowindex="1">'+names.map((name,i)=>'<th scope="col"><button type="button" data-sort="'+(i-1)+
      '"><span>'+esc(name)+'</span><i aria-hidden="true"></i></button></th>').join('')+
      (signals?'<th scope="col" class="sample-signal" tabindex="-1">场景与状态</th>':'')+'</tr>';
    const note=event?'各项取 10 秒内末次有效值，数值下方为记录时间。':slow?'场景和调度取末次，标记保留 5 秒内出现过的状态。':'';
    $('#sampleGuide').textContent=driveNote(ids)+note+'横线表示缺测。点列名排序，点时间'+(selection?'移动 B 点':'在图中定格')+'。键盘可用 ↑↓ 选行，Enter 定位。';
    $('#sampleError').hidden=true;
    dialog.showModal();dialog.scrollTop=scroll.scrollLeft=0;
    refresh(true);
    columnResize.observe(scroll);columnResize.observe(table);
  }
  $('#showSamples').onclick=open;
  scope.onchange=filter.onchange=()=>refresh(true);
  table.onclick=e=>{
    const b=e.target.closest('button');
    if(!b)return;
    if(b.hasAttribute('data-sort')){
      const column=+b.dataset.sort;
      view.dir=column===view.sort?-view.dir:1;
      view.sort=column;refresh(false);return;
    }
    // A pending replay can complete after the dialog opens. Do not move
    // its cursor using the old recording's row index.
    if(switching||tab!==0||view.serial!==replaySerial||view.archive!==archive||view.range!==range){
      $('#sampleError').textContent='曲线来源已变化，请重新打开数据表。';
      $('#sampleError').hidden=false;return;
    }
    const snapshot=view.snapshot;
    dialog.close();selectPoint(+b.dataset.sample,true,snapshot);focusChart();
  };
  dialog.addEventListener('close',()=>{
    if(dialog.open)return;
    columnResize.disconnect();cancelAnimationFrame(resizeFrame);resizeFrame=0;
    columns.hidden=true;$('#sampleColumnRead').textContent='';
    view=null;pager.clear();table.tHead.replaceChildren();
  });
  return open;
})();
const traceCanvas=$('#chart');
// Keep both the selected curve and its controls in reach. Scrolling to
// the group headings alone can leave every curve outside a short viewport.
function focusChart(){
  const rect=traceCanvas.getBoundingClientRect(),bar=$('header');
  const top=(getComputedStyle(bar).position==='sticky'?bar.getBoundingClientRect().bottom:0)+
    $('#notices').offsetHeight+10;
  const bottom=innerHeight-($('.save-actions.dirty')?.offsetHeight||0)-10;
  if(rect.top<top||rect.top>top+(bottom-top)*.46||rect.bottom>bottom){
    const groupTop=$('.selectors').getBoundingClientRect().top;
    const tools=$('.transport').getBoundingClientRect().top;
    const target=rect.bottom-groupTop<=bottom-top?groupTop:bottom-top>260?tools:rect.top;
    window.scrollBy(0,target-top);
  }
  traceCanvas.focus({preventScroll:true});
}
const posOf=e=>e.clientX-traceCanvas.getBoundingClientRect().left;
traceCanvas.addEventListener('pointerdown',e=>{
  if(!e.isPrimary||e.button!==0||!series?.time.length||switching)return;
  scrub={id:e.pointerId,x:posOf(e),moved:false};
  if(e.shiftKey){
    anchor=selectedAt(scrub.x);
    selectPoint(anchor);
  }
  traceCanvas.setPointerCapture(e.pointerId);
});
traceCanvas.addEventListener('pointermove',e=>{
  if(!e.isPrimary||switching)return;
  markX=posOf(e);
  if(scrub&&scrub.id===e.pointerId){
    if(Math.abs(markX-scrub.x)>3)scrub.moved=true;
    if(scrub.moved){
      const i=selectedAt(markX);
      if(!paused||activeSample()!==i)selectPoint(i);
    }
  }
  queueOverlay();
});
traceCanvas.addEventListener('pointerup',e=>{
  if(scrub?.id!==e.pointerId)return;
  scrub=null;
  selectPoint(selectedAt(posOf(e)));
});
traceCanvas.addEventListener('lostpointercapture',()=>{scrub=null});
traceCanvas.addEventListener('pointerleave',()=>{markX=null;queueOverlay()});
function stepPoint(delta){
  const current=activeSample();
  // A zoom can temporarily hide B. A single keyboard step must advance from
  // B itself, never from the opposite side of the visible range.
  if(current!==fitPoint(current))measureBounds=null;
  selectPoint(current+delta);
}
let wheelGesture=null;
function zoomTime(ratio,inward,pivot){
  const ts=series.time,last=ts.length-1,[from,to]=frameLimits();
  if(last<2||!inward&&!measureBounds||inward&&to-from<=2)return;
  const duration=ts[to]-ts[from],total=ts[last]-ts[0];
  if(!(duration>0&&total>0))return;
  pivot??=nearest(ts[from]+duration*ratio);
  // Use real elapsed time. A wheel burst keeps the initially targeted sample
  // even when a long gap forces the plotted endpoints to snap inwards.
  const width=Math.min(total,duration*(inward?.72:1/.72));
  const start=Math.max(ts[inward?from:0],Math.min(ts[inward?to:last]-width,ts[pivot]-width*ratio));
  let lo=nearest(start),hi=nearest(start+width);
  if(inward){
    lo=Math.max(lo,from);hi=Math.min(hi,to);
    while(lo<pivot&&ts[lo]<start)lo++;
    while(hi>pivot&&ts[hi]>start+width)hi--;
    if(hi-lo<2){
      lo=Math.max(from,Math.min(to-2,pivot-Math.round(2*ratio)));hi=lo+2;
    }
    if(lo===from&&hi===to){if(pivot!==hi&&(ratio<.5||pivot===lo))hi--;else lo++}
  }else{
    lo=Math.min(lo,from);hi=Math.max(hi,to);
    // Nearest endpoints can discard most of the extra time when one
    // endpoint is inside a gap. Recover it on the denser side first.
    if(ts[hi]-ts[lo]<width){
      let left=lo,right=hi;
      while(left>0&&ts[hi]-ts[left]<width)left--;
      while(right<last&&ts[right]-ts[lo]<width)right++;
      const leftSpan=ts[hi]-ts[left],rightSpan=ts[right]-ts[lo];
      if(leftSpan<width&&rightSpan<width){lo=left;hi=right}
      else if(rightSpan<width||leftSpan>=width&&(leftSpan<rightSpan||leftSpan===rightSpan&&ratio>=.5))lo=left;
      else hi=right;
    }
  }
  measureBounds=lo===0&&hi===last?null:[lo,hi];
  if(anchor===null&&activeSample()!==fitPoint(activeSample())){
    pin=fitPoint(pivot);
    if(archive)archive.index=pin;
  }
  markX=null;draw();
}
traceCanvas.addEventListener('wheel',e=>{
  if((!e.ctrlKey&&!e.altKey)||!e.deltaY||!geometry||!series?.time.length||switching||series.time.length<3)return;
  e.preventDefault();
  if(!measureBounds&&e.deltaY>0)return;
  const x=posOf(e),ratio=Math.max(0,Math.min(1,(x-geometry.left)/(geometry.right-geometry.left)));
  const last=wheelGesture;
  const same=last&&paused&&last.time===series.time[last.pivot]&&last.serial===replaySerial&&last.bounds===measureBounds&&
    Math.abs(x-last.x)<=2&&e.timeStamp>=last.at&&e.timeStamp-last.at<=350;
  const pivot=same?last.pivot:selectedAt(x);
  if(!paused)selectPoint(pivot);
  zoomTime(ratio,e.deltaY<0,pivot);
  wheelGesture={time:series.time[pivot],serial:replaySerial,bounds:measureBounds,x,at:e.timeStamp,pivot};
},{passive:false});
traceCanvas.addEventListener('keydown',e=>{
  if(e.isComposing||e.keyCode===229||e.altKey||e.ctrlKey||e.metaKey||switching)return;
  if(e.key===' '){e.preventDefault();if(!e.repeat)pause(!paused)}
  if(e.key==='Home'||e.key==='End'){e.preventDefault();selectPoint(e.key==='Home'?0:series.time.length-1)}
});
document.addEventListener('keydown',e=>{
  // Pause, group and event buttons can own focus while a point is pinned.
  if(tab!==0||!model||(!paused&&e.target!==$('#chart'))||e.defaultPrevented||
     e.altKey||e.ctrlKey||e.metaKey||e.isComposing||e.keyCode===229||$('dialog[open]')||switching||
     e.target===document||e.target.closest('input,select,textarea,[contenteditable]'))return;
  if(e.key==='Escape'){
    e.preventDefault();
    const disappears=e.target.closest('#interval,#archiveNote,#eventReference,#magnify,#compareNote');
    pause(false);
    if(disappears)traceCanvas.focus();
    return;
  }
  if(e.target.closest('#interval'))return;
  if(e.key==='ArrowLeft'||e.key==='ArrowRight'){
    e.preventDefault();stepPoint((e.key==='ArrowLeft'?-1:1)*(e.shiftKey?10:1));
  }
});
$('#scale').addEventListener('change',changeScale);
$('#domain').addEventListener('change',e=>{domain=+e.target.value;details()});
// A peak can change between pointerdown and click. Store the timestamp,
// not a ring index which will advance on the next streamed sample.
const jumpIntent=new WeakMap();
for(const type of ['pointerdown','keydown']){
  $('#extrema').addEventListener(type,e=>{
    const button=e.target.closest('[data-jump]');
    if(!button||button.disabled||type==='pointerdown'&&(!e.isPrimary||e.button!==0))return;
    if(type==='keydown'&&(e.repeat||![' ','Enter'].includes(e.key)))return;
    jumpIntent.set(button,Number(button.dataset.stamp));
  });
}
$('#extrema').addEventListener('pointercancel',e=>{
  const button=e.target.closest('[data-jump]');
  if(button)jumpIntent.delete(button);
});
$('#live').addEventListener('click',async e=>{
  const b=e.target.closest('button');
  if(!b||!model||b.disabled)return;
  const d=b.dataset;
  try{
    if(d.charge!=null){openCharges();return}
    if(d.alert!=null){if(paused)pause(false);changeGroup(+d.alert,true);focusChart();return}
    if(d.group!=null)changeGroup(+d.group,true);
    if(d.jump!=null){
      const id=keys()[+d.jump],i=jumpIntent.has(b)?series.time.indexOf(jumpIntent.get(b)):extreme(id).index;
      jumpIntent.delete(b);
      if(i>=0&&i===fitPoint(i)&&finite(sampleAt(i,id))){muted.delete(id);selectPoint(i)}
      else toast('该采样已不在当前窗口内，请重新选择');
    }
    if(b.id==='back'||b.id==='forward')stepPoint(b.id==='back'?-1:1);
    if(b.id==='compareNote'&&anchor!==null){
      const previous=anchor;anchor=activeSample();selectPoint(previous,true);
    }
    if(b.id==='reference'){
      if(anchor!==null){clearMeasure();anchor=null;draw()}
      else{
        anchor=activeSample();selectPoint(anchor);
        traceCanvas.focus({preventScroll:true});
      }
    }
    if(d.track!=null){
      const id=keys()[+d.track];
      if(muted.has(id))muted.delete(id);
      else if(muted.size<keys().length-1)muted.add(id);
      else return toast('请至少保留一条趋势');
      draw();
    }
    if((d.peak!=null||d.roomPeak!=null||d.lowPeak!=null||d.commitPeak!=null)&&archive?.game){
      const target=Number(d.roomPeak??d.commitPeak??d.lowPeak??d.peak);
      if(measureBounds&&fitPoint(target)!==target)clearMeasure();
      changeGroup(d.roomPeak!=null||d.commitPeak!=null?7:2);
      selectPoint(target);
      focusChart();
    }
    if(d.prior!=null&&eventReplay()){
      const target=+d.prior,k=d.metric;
      if(measureBounds&&fitPoint(target)!==target)clearMeasure();
      const next=k==='dpc'?5:k==='commit'?7:1;
      changeGroup(next);
      if(k==='gpuTemp'||k==='vramTemp')domain=1;
      if(k.startsWith('disk'))domain=4;
      $('#domain').value=domain;
      selectPoint(target);
      focusChart();
    }
    if(d.event!=null)await replayEvent(+d.event);
    if(b.id==='lastgame')await replayGame();
    if(b.id==='saveChart')saveChart();
    if(b.id==='pause')pause(!paused);
  }catch(error){toast(error.message)}
});
new ResizeObserver(()=>chart()).observe($('#scope'));
window.addEventListener('resize',()=>chart());
